using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Permissions;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Sales;

[Authorize(MyERPPermissions.DeliveryNotes.Default)]
public class DeliveryNoteAppService : ApplicationService, IDeliveryNoteAppService
{
    private readonly IRepository<DeliveryNote, Guid> _repository;
    private readonly IRepository<SalesOrder, Guid> _salesOrderRepository;
    private readonly IRepository<DocumentActivityLog, Guid> _activityLogRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly StockValuationService _valuationService;
    private readonly BinService _binService;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;
    private readonly AutoReorderService _autoReorderService;
    private readonly QualityInspectionEnforcementService _qiEnforcement;
    private readonly BatchExpiryValidationService _batchValidation;
    private readonly ItemTransactionValidationService _itemValidation;
    private readonly CreditLimitService _creditLimitService;
    private readonly SalesTeamService? _salesTeamService;
    private SalesTeamService SalesTeamService =>
        _salesTeamService ?? LazyServiceProvider.LazyGetRequiredService<SalesTeamService>();

    public DeliveryNoteAppService(
        IRepository<DeliveryNote, Guid> repository,
        IRepository<SalesOrder, Guid> salesOrderRepository,
        IRepository<DocumentActivityLog, Guid> activityLogRepository,
        IDocumentNumberGenerator numberGenerator,
        StockValuationService valuationService,
        BinService binService,
        DocumentPostingOrchestrator postingOrchestrator,
        AutoReorderService autoReorderService,
        QualityInspectionEnforcementService qiEnforcement,
        BatchExpiryValidationService batchValidation,
        ItemTransactionValidationService itemValidation,
        CreditLimitService creditLimitService,
        SalesTeamService? salesTeamService = null)
    {
        _salesTeamService = salesTeamService;
        _repository = repository;
        _salesOrderRepository = salesOrderRepository;
        _activityLogRepository = activityLogRepository;
        _numberGenerator = numberGenerator;
        _valuationService = valuationService;
        _binService = binService;
        _postingOrchestrator = postingOrchestrator;
        _autoReorderService = autoReorderService;
        _qiEnforcement = qiEnforcement;
        _batchValidation = batchValidation;
        _itemValidation = itemValidation;
        _creditLimitService = creditLimitService;
    }

    public async Task<DeliveryNoteDto> GetAsync(Guid id)
    {
        var dn = await _repository.GetAsync(id);
        var dto = ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(dn);

        // Resolve customer name
        var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Customer, Guid>>();
        var customer = await customerRepo.FindAsync(dn.CustomerId);
        if (customer != null)
            dto.CustomerName = customer.Name;

        await AttachSalesTeamAsync(dto);
        return dto;
    }

    public async Task<PagedResultDto<DeliveryNoteDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid)
                .WithData("detail", "From Date cannot be greater than To Date.");
        }

        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter; query = query.Where(x => x.DeliveryNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<Core.DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            query = query.Where(x => x.PostingDate >= fromDate);
        }

        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            query = query.Where(x => x.PostingDate < toDateExclusive);
        }

        var totalCount = query.Count();
        var sorted = SortingHelper.ApplySorting(query, input.Sorting,
            q => q.OrderByDescending(x => x.PostingDate),
            ("deliveryNumber", x => x.DeliveryNumber),
            ("postingDate", x => x.PostingDate),
            ("grandTotal", x => x.GrandTotal),
            ("status", x => x.Status));
        var list = sorted
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var dtos = list.Select(x => ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(x)).ToList();

        // Batch-resolve customer names
        var customerIds = list.Select(x => x.CustomerId).Distinct().ToList();
        var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Customer, Guid>>();
        var custQuery = await customerRepo.GetQueryableAsync();
        var customerNames = custQuery.Where(c => customerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name }).ToList()
            .ToDictionary(c => c.Id, c => c.Name);
        foreach (var dto in dtos)
            dto.CustomerName = customerNames.GetValueOrDefault(dto.CustomerId);

        return new PagedResultDto<DeliveryNoteDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Create)]
    public async Task<DeliveryNoteDto> CreateAsync(CreateDeliveryNoteDto input)
    {
        // Input validation
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));
        Check.NotDefaultOrNull<Guid>(input.CustomerId, nameof(input.CustomerId));
        Check.NotDefaultOrNull<Guid>(input.WarehouseId, nameof(input.WarehouseId));
        if (input.Items == null || input.Items.Count == 0)
            throw new Volo.Abp.BusinessException("MyERP:01007")
                .WithData("documentType", "Delivery Note");

        // Validate all items are active
        var itemIds = input.Items.Select(i => i.ItemId).ToList();
        await _itemValidation.ValidateItemsForTransactionAsync(itemIds);
        await _itemValidation.ValidateItemUomsForTransactionAsync(input.CompanyId, input.Items.Select(i => (i.ItemId, (string?)i.Uom)));

        // ERPNext validate_party_frozen_disabled: no delivery to a disabled customer
        var partyCustomer = await LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Customer, Guid>>().FindAsync(input.CustomerId);
        if (partyCustomer != null)
        {
            var partyValidation = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>();
            await partyValidation.ValidatePartyForTransactionAsync("Customer", isDisabled: !partyCustomer.IsActive, isFrozen: partyCustomer.IsFrozen, partyCustomer.Name, input.CompanyId);
            partyValidation.ValidateCustomerNotBlocked(partyCustomer.OnHold, partyCustomer.ReleaseDate, partyCustomer.Name, input.PostingDate);
        }

        var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Warehouse, Guid>>();
        var warehouse = await whRepo.FindAsync(input.WarehouseId);
        if (warehouse != null && warehouse.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("warehouseCompany", warehouse.CompanyId)
                .WithData("deliveryNoteCompany", input.CompanyId);
        }
        // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
        if (warehouse?.IsGroup == true)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Group warehouse '{warehouse.Name}' cannot be used in stock transactions.");
        }

        // Gotcha #233 & #710: Paired reference field validation for SO references
        if (input.Items.Any(i => i.SalesOrderItemId.HasValue) && !input.SalesOrderId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Delivery Note item references a Sales Order item, but no Sales Order is specified on the Delivery Note.");
        }

        if (input.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(input.SalesOrderId.Value);
            if (so != null)
            {
                if (so.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("salesOrderCompany", so.CompanyId)
                        .WithData("deliveryNoteCompany", input.CompanyId);
                }

                // ERPNext check_sales_order_on_hold_or_close: no delivery against a closed Sales Order (returns exempt).
                if (!input.IsReturn && so.Status == Core.DocumentStatus.Closed)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.LinkedSalesOrderClosed)
                        .WithData("salesOrderNumber", so.OrderNumber);
                }

                var soItemIds = so.Items.Select(i => i.Id).ToHashSet();
                var invalidSoItem = input.Items.FirstOrDefault(i => i.SalesOrderItemId.HasValue && !soItemIds.Contains(i.SalesOrderItemId.Value));
                if (invalidSoItem != null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Sales Order item {invalidSoItem.SalesOrderItemId} does not belong to Sales Order {input.SalesOrderId}.");
                }

                if (!input.IsReturn)
                {
                    var closedSoItemId = input.Items
                        .Where(i => i.SalesOrderItemId.HasValue)
                        .Select(i => i.SalesOrderItemId!.Value)
                        .FirstOrDefault(id => so.Items.Any(si => si.Id == id && si.IsClosed));
                    if (closedSoItemId != Guid.Empty)
                    {
                        var closedSoItem = so.Items.First(si => si.Id == closedSoItemId);
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Sales Order item '{closedSoItem.Description}' on Sales Order '{so.OrderNumber}' is closed.");
                    }
                }
            }
        }

        var linkedSoItemIds = input.Items
            .Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value)
            .Distinct()
            .ToList();
        if (linkedSoItemIds.Count > 0)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var soQuery = await soRepo.GetQueryableAsync();
            var crossCompanySo = soQuery
                .Where(so => so.Items.Any(i => linkedSoItemIds.Contains(i.Id)) && so.CompanyId != input.CompanyId)
                .FirstOrDefault();
            if (crossCompanySo != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("salesOrderCompany", crossCompanySo.CompanyId)
                    .WithData("deliveryNoteCompany", input.CompanyId);
            }
        }

        if (input.IsReturn && input.ReturnAgainstId.HasValue)
        {
            var returnAgainstDn = await _repository.FindAsync(input.ReturnAgainstId.Value);
            if (returnAgainstDn != null && returnAgainstDn.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("originalDeliveryNoteCompany", returnAgainstDn.CompanyId)
                    .WithData("deliveryNoteCompany", input.CompanyId);
            }
        }

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "DeliveryNote", input.CompanyId,
            itemIds: itemIds,
            customerIds: new[] { input.CustomerId },
            warehouseIds: new[] { input.WarehouseId });

        var deliveryNumber = await _numberGenerator.GenerateAsync("DeliveryNote", input.CompanyId);

        var dn = new DeliveryNote(
            GuidGenerator.Create(),
            input.CompanyId,
            input.CustomerId,
            input.WarehouseId,
            deliveryNumber,
            input.PostingDate,
            CurrentTenant.Id);

        dn.SalesOrderId = input.SalesOrderId;
        dn.PickListId = input.PickListId;
        dn.ContactPersonId = input.ContactPersonId;
        dn.ShippingContactPersonId = input.ShippingContactPersonId;
        dn.ShippingAddress = input.ShippingAddress;
        dn.Transporter = input.Transporter;
        dn.TrackingNumber = input.TrackingNumber;
        if (!string.IsNullOrWhiteSpace(input.CurrencyCode))
            dn.CurrencyCode = input.CurrencyCode.Trim().ToUpperInvariant();
        if (input.ExchangeRate.HasValue && input.ExchangeRate.Value > 0m)
            dn.ExchangeRate = input.ExchangeRate.Value;
        dn.IsReturn = input.IsReturn;
        dn.ReturnAgainstId = input.ReturnAgainstId;
        dn.Notes = input.Notes;

        // Auto-fill addresses, contacts, and FX from linked SO or customer
        if (input.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(input.SalesOrderId.Value);
            if (so != null)
            {
                dn.BillingAddressId = so.BillingAddressId;
                dn.ShippingAddressId = so.ShippingAddressId;
                dn.ContactPersonId ??= so.ContactPersonId;
                dn.ShippingContactPersonId ??= so.ShippingContactPersonId;
                if (string.IsNullOrWhiteSpace(input.CurrencyCode) && !string.IsNullOrWhiteSpace(so.CurrencyCode))
                    dn.CurrencyCode = so.CurrencyCode;
                if ((!input.ExchangeRate.HasValue || input.ExchangeRate.Value <= 0m) && so.ExchangeRate > 0m)
                    dn.ExchangeRate = so.ExchangeRate;
            }
        }
        else
        {
            var partyDefaults = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyDefaultsService>();
            var shipping = await partyDefaults.GetShippingAddressAsync("Customer", input.CustomerId);
            if (shipping != null) dn.ShippingAddressId = shipping.Id;
            var billing = await partyDefaults.GetPrimaryAddressAsync("Customer", input.CustomerId);
            if (billing != null) dn.BillingAddressId = billing.Id;
        }

        // Add items + resolve UOM conversion
        var uomService = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.UomConversionService>();
        var itemRepoForUom = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();

        DeliveryNote? originalDnForReturn = null;
        if (dn.IsReturn && dn.ReturnAgainstId.HasValue)
        {
            originalDnForReturn = await _repository.FindAsync(dn.ReturnAgainstId.Value);
            if (originalDnForReturn != null)
            {
                if (string.IsNullOrWhiteSpace(input.CurrencyCode) && !string.IsNullOrWhiteSpace(originalDnForReturn.CurrencyCode))
                    dn.CurrencyCode = originalDnForReturn.CurrencyCode;
                if ((!input.ExchangeRate.HasValue || input.ExchangeRate.Value <= 0m) && originalDnForReturn.ExchangeRate > 0m)
                    dn.ExchangeRate = originalDnForReturn.ExchangeRate;
            }
        }

        foreach (var item in input.Items)
        {
            var soItemId = item.SalesOrderItemId;
            if (!soItemId.HasValue && originalDnForReturn != null)
            {
                var origItem = originalDnForReturn.Items.FirstOrDefault(oi => oi.ItemId == item.ItemId);
                if (origItem?.SalesOrderItemId.HasValue == true)
                {
                    soItemId = origItem.SalesOrderItemId;
                }
            }

            var qty = dn.IsReturn ? -Math.Abs(item.Quantity) : item.Quantity;
            dn.AddItem(item.ItemId, item.Description, qty, item.UnitPrice,
                item.TaxAmount, item.Uom, soItemId, item.PickListItemId);
            var lastItem = dn.Items[^1];
            lastItem.SerialAndBatchBundleId = item.SerialAndBatchBundleId;
            lastItem.OriginalDeliveryNoteItemId = item.OriginalDeliveryNoteItemId;
            var itemEntity = await itemRepoForUom.FindAsync(item.ItemId);
            if (itemEntity != null)
            {
                lastItem.StockUom = itemEntity.Uom;
                if (item.ConversionFactor.HasValue && item.ConversionFactor.Value > 0)
                {
                    lastItem.ConversionFactor = item.ConversionFactor.Value;
                }
                else if (!string.Equals(lastItem.Uom, itemEntity.Uom, StringComparison.OrdinalIgnoreCase))
                {
                    lastItem.ConversionFactor = await uomService.GetConversionFactorAsync(
                        item.ItemId, lastItem.Uom, itemEntity.Uom);
                }
            }
        }

        await ValidateSerialAndBatchBundlesAsync(dn);

        await _repository.InsertAsync(dn, autoSave: true);

        if (input.SalesTeam != null && input.SalesTeam.Count > 0)
        {
            var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
                dn.Items.Select(i => (i.ItemId, i.LineTotal)), dn.ExchangeRate);
            var inputs = input.SalesTeam.Select(s => new SalesTeamAllocationInput
            {
                SalesPersonId = s.SalesPersonId,
                AllocatedPercentage = s.AllocatedPercentage,
                CommissionRate = s.CommissionRate
            });
            await SalesTeamService.SetSalesTeamAsync("DeliveryNote", dn.Id, eligibleAmount, inputs, dn.IsReturn, dn.ReturnAgainstId);
        }
        else if (dn.IsReturn && dn.ReturnAgainstId.HasValue)
        {
            var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
                dn.Items.Select(i => (i.ItemId, i.LineTotal)), dn.ExchangeRate);
            await SalesTeamService.CopySalesTeamFromSourceAsync("DeliveryNote", dn.ReturnAgainstId.Value, "DeliveryNote", dn.Id, eligibleAmount);
        }
        else if (dn.SalesOrderId.HasValue)
        {
            var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
                dn.Items.Select(i => (i.ItemId, i.LineTotal)), dn.ExchangeRate);
            await SalesTeamService.CopySalesTeamFromSourceAsync("SalesOrder", dn.SalesOrderId.Value, "DeliveryNote", dn.Id, eligibleAmount);
        }

        var dto = ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(dn);
        await AttachSalesTeamAsync(dto);
        return dto;
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Edit)]
    public async Task<DeliveryNoteDto> UpdateAsync(Guid id, CreateDeliveryNoteDto input)
    {
        if (input.Items == null || input.Items.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        var dn = await _repository.GetAsync(id);
        if (dn.Status != Core.DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft delivery notes can be edited");

        var effectiveWarehouseId = input.WarehouseId != Guid.Empty ? input.WarehouseId : dn.WarehouseId;
        var updateWhRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Warehouse, Guid>>();
        var warehouse = await updateWhRepo.FindAsync(effectiveWarehouseId);
        if (warehouse != null && warehouse.CompanyId != dn.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("warehouseCompany", warehouse.CompanyId)
                .WithData("deliveryNoteCompany", dn.CompanyId);
        }
        // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
        if (warehouse?.IsGroup == true)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Group warehouse '{warehouse.Name}' cannot be used in stock transactions.");
        }

        var soId = input.SalesOrderId ?? dn.SalesOrderId;

        // Gotcha #233 & #710: Paired reference field validation for SO references
        if (input.Items.Any(i => i.SalesOrderItemId.HasValue) && !soId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Delivery Note item references a Sales Order item, but no Sales Order is specified on the Delivery Note.");
        }

        if (soId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(soId.Value);
            if (so != null)
            {
                if (so.CompanyId != dn.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("salesOrderCompany", so.CompanyId)
                        .WithData("deliveryNoteCompany", dn.CompanyId);
                }

                // ERPNext check_sales_order_on_hold_or_close: no delivery against a closed Sales Order (returns exempt).
                if (!dn.IsReturn && so.Status == Core.DocumentStatus.Closed)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.LinkedSalesOrderClosed)
                        .WithData("salesOrderNumber", so.OrderNumber);
                }

                var soItemIds = so.Items.Select(i => i.Id).ToHashSet();
                var invalidSoItem = input.Items.FirstOrDefault(i => i.SalesOrderItemId.HasValue && !soItemIds.Contains(i.SalesOrderItemId.Value));
                if (invalidSoItem != null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Sales Order item {invalidSoItem.SalesOrderItemId} does not belong to Sales Order {soId}.");
                }
            }
        }

        var updateSoItemIds = input.Items
            .Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value)
            .Distinct()
            .ToList();
        if (updateSoItemIds.Count > 0)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var soQuery = await soRepo.GetQueryableAsync();
            var crossCompanySo = soQuery
                .Where(so => so.Items.Any(i => updateSoItemIds.Contains(i.Id)) && so.CompanyId != dn.CompanyId)
                .FirstOrDefault();
            if (crossCompanySo != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("salesOrderCompany", crossCompanySo.CompanyId)
                    .WithData("deliveryNoteCompany", dn.CompanyId);
            }
        }

        var returnAgainstId = input.ReturnAgainstId ?? dn.ReturnAgainstId;
        if ((input.IsReturn || dn.IsReturn) && returnAgainstId.HasValue)
        {
            var returnAgainstDn = await _repository.FindAsync(returnAgainstId.Value);
            if (returnAgainstDn != null && returnAgainstDn.CompanyId != dn.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("originalDeliveryNoteCompany", returnAgainstDn.CompanyId)
                    .WithData("deliveryNoteCompany", dn.CompanyId);
            }
        }

        var updateItemIds = input.Items.Select(i => i.ItemId).ToList();
        await _itemValidation.ValidateItemsForTransactionAsync(updateItemIds);
        await _itemValidation.ValidateItemUomsForTransactionAsync(dn.CompanyId, input.Items.Select(i => (i.ItemId, (string?)i.Uom)));

        var updateCompanyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await updateCompanyRestriction.ValidateTransactionCompanyAsync(
            "DeliveryNote", dn.CompanyId,
            itemIds: updateItemIds,
            customerIds: new[] { dn.CustomerId },
            warehouseIds: new[] { effectiveWarehouseId });

        dn.WarehouseId = effectiveWarehouseId;
        dn.PostingDate = input.PostingDate;
        dn.SalesOrderId = input.SalesOrderId;
        dn.PickListId = input.PickListId ?? dn.PickListId;
        dn.IsReturn = input.IsReturn;
        dn.ReturnAgainstId = input.ReturnAgainstId;
        dn.ContactPersonId = input.ContactPersonId;
        dn.ShippingContactPersonId = input.ShippingContactPersonId;
        dn.ShippingAddress = input.ShippingAddress;
        dn.Transporter = input.Transporter;
        dn.TrackingNumber = input.TrackingNumber;
        if (!string.IsNullOrWhiteSpace(input.CurrencyCode))
            dn.CurrencyCode = input.CurrencyCode.Trim().ToUpperInvariant();
        if (input.ExchangeRate.HasValue && input.ExchangeRate.Value > 0m)
            dn.ExchangeRate = input.ExchangeRate.Value;
        dn.Notes = input.Notes;

        dn.ClearItems();
        foreach (var item in input.Items)
        {
            var qty = dn.IsReturn ? -Math.Abs(item.Quantity) : item.Quantity;
            dn.AddItem(item.ItemId, item.Description, qty, item.UnitPrice, item.TaxAmount, item.Uom, item.SalesOrderItemId, item.PickListItemId);
            dn.Items[^1].SerialAndBatchBundleId = item.SerialAndBatchBundleId;
            dn.Items[^1].OriginalDeliveryNoteItemId = item.OriginalDeliveryNoteItemId;
        }

        await ValidateSerialAndBatchBundlesAsync(dn);

        await _repository.UpdateAsync(dn, autoSave: true);

        if (input.SalesTeam != null && input.SalesTeam.Count > 0)
        {
            var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
                dn.Items.Select(i => (i.ItemId, i.LineTotal)), dn.ExchangeRate);
            var inputs = input.SalesTeam.Select(s => new SalesTeamAllocationInput
            {
                SalesPersonId = s.SalesPersonId,
                AllocatedPercentage = s.AllocatedPercentage,
                CommissionRate = s.CommissionRate
            });
            await SalesTeamService.SetSalesTeamAsync("DeliveryNote", dn.Id, eligibleAmount, inputs, dn.IsReturn, dn.ReturnAgainstId);
        }

        var dto = ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(dn);
        await AttachSalesTeamAsync(dto);
        return dto;
    }

    private async Task ValidateSerialAndBatchBundlesAsync(DeliveryNote dn)
    {
        var sabbValidator = LazyServiceProvider?.LazyGetService<Inventory.DomainServices.SerialBatchBundleValidationService>();
        if (sabbValidator == null)
        {
            return;
        }

        await sabbValidator.ValidateBundleCompanyAsync(
            dn.CompanyId,
            dn.Items.Select(i => i.SerialAndBatchBundleId),
            expectedVoucherType: "DeliveryNote",
            expectedVoucherId: dn.Id);
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Submit)]
    public async Task<DeliveryNoteDto> SubmitAsync(Guid id)
    {
        var dn = await _repository.GetAsync(id);

        await ValidateSerialAndBatchBundlesAsync(dn);

        var customer = await LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Customer, Guid>>().FindAsync(dn.CustomerId);
        if (customer != null)
        {
            var partyValidation = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>();
            await partyValidation.ValidatePartyForTransactionAsync("Customer", isDisabled: !customer.IsActive, isFrozen: customer.IsFrozen, customer.Name, dn.CompanyId);
            partyValidation.ValidateCustomerNotBlocked(customer.OnHold, customer.ReleaseDate, customer.Name, dn.PostingDate);
        }

        // Authorization control: high-value transaction approval check
        var authControl = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.AuthorizationControlService>();
        var userRoles = (CurrentUser.Roles ?? Array.Empty<string>()).ToArray();
        await authControl.ValidateApprovingAuthorityAsync(
            "DeliveryNote", dn.CompanyId,
            CurrentUser.Id ?? Guid.Empty, userRoles, dn.GrandTotal);

        // Enforce Quality Inspection requirement (per item flags)
        var itemIds = dn.Items.Select(i => i.ItemId).ToArray();
        await _qiEnforcement.ValidateForDeliveryNoteAsync(dn.Id, itemIds, dn.TenantId);

        // Validate batch expiry (block expired batches on stock-out)
        // Per batch-serial-number rules: Sales Returns (positive qty on DN) are exempt —
        // a customer returning expired goods must be accepted back into stock.
        if (!dn.IsReturn)
        {
            var batchItems = dn.Items
                .Where(i => i.BatchId.HasValue)
                .Select(i => new BatchValidationItem(i.ItemId, i.BatchId, i.Description))
                .ToList();
            if (batchItems.Any())
            {
                await _batchValidation.ValidateForStockOutAsync(batchItems, dn.PostingDate);
            }
        }

        // Mandatory SO linkage (Selling Settings or Customer flag)
        if (!dn.IsReturn)
        {
            // ERPNext DeliveryNote.so_required reads Selling Settings only; the customer flag
            // only exempts Sales Invoices.
            var soRequired = await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Selling.SoRequired);
            if (soRequired)
            {
                var unlinkedItem = dn.Items.FirstOrDefault(i => !i.SalesOrderItemId.HasValue && !dn.SalesOrderId.HasValue);
                if (unlinkedItem != null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.SalesOrderLinkRequired)
                        .WithData("itemDescription", unlinkedItem.Description);
                }
            }
        }

        // Credit limit enforcement at DN submit (ERPNext commit b462209445: applies to standalone and SO-linked non-return DNs)
        if (!dn.IsReturn)
        {
            var dnUserRoles = (CurrentUser.Roles ?? Array.Empty<string>()).ToArray();
            var dnBaseTotal = dn.GrandTotal * (dn.ExchangeRate > 0 ? dn.ExchangeRate : 1m);
            var linkedSoIds = dn.SalesOrderId.HasValue ? new[] { dn.SalesOrderId.Value } : null;
            var linkedSoItemIds = dn.Items
                .Where(i => i.SalesOrderItemId.HasValue)
                .Select(i => i.SalesOrderItemId!.Value)
                .Distinct()
                .ToList();
            await _creditLimitService.ValidateCreditLimitAsync(
                dn.CustomerId, dnBaseTotal, dn.CompanyId, dnUserRoles,
                isAtSalesOrder: false,
                linkedSalesOrderIds: linkedSoIds,
                linkedSalesOrderItemIds: linkedSoItemIds.Count > 0 ? linkedSoItemIds : null,
                isDeliveryNote: true);
        }

        // Selling price validation (ERPNext validate_selling_price: commits ed42be1c15 & 8cd5a12107)
        if (!dn.IsReturn && await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Selling.ValidateSellingPrice))
        {
            var custRepoForPrice = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var customerForPrice = await custRepoForPrice.FindAsync(dn.CustomerId);
            var isInternalCustomer = customerForPrice?.RepresentsCompanyId.HasValue ?? false;
            var isInternalTransfer = isInternalCustomer && customerForPrice!.RepresentsCompanyId == dn.CompanyId;
            var valuationSvc = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockValuationService>();
            var itemRepoForPrice = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
            var prRepoForPrice = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.PurchaseReceipt, Guid>>();
            var piRepoForPrice = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var dnPriceLines = dn.Items
                .Select(i => new SalesInvoiceManager.SellingPriceLineCheck(
                    i.ItemId, i.UnitPrice, i.Description, i.ConversionFactor, i.WarehouseId ?? dn.WarehouseId))
                .ToList();
            await SalesInvoiceManager.ValidateDocumentSellingPriceAsync(
                dn.CompanyId,
                dn.IsReturn,
                isInternalTransfer,
                isInternalCustomer,
                dn.ExchangeRate,
                dnPriceLines,
                valuationSvc,
                itemRepoForPrice,
                prRepoForPrice,
                piRepoForPrice);
        }

        // Over-delivery validation + SO status guard (domain service)
        if (!dn.IsReturn && dn.SalesOrderId.HasValue)
        {
            var dnManager = LazyServiceProvider.LazyGetRequiredService<DeliveryNoteManager>();
            await dnManager.ValidateAgainstSalesOrderAsync(dn);

            // Maintain same rate throughout the sales cycle (Selling Settings)
            if (await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Selling.MaintainSameRate))
            {
                var so = await _salesOrderRepository.GetAsync(dn.SalesOrderId.Value);
                var rateAction = await SettingProvider.GetOrNullAsync(MyERP.Settings.MyERPSettings.Selling.MaintainSameRateAction) ?? "Stop";
                var overrideRole = await SettingProvider.GetOrNullAsync(MyERP.Settings.MyERPSettings.Selling.RoleToOverrideStopAction);
                var canOverride = !string.IsNullOrEmpty(overrideRole)
                    && (CurrentUser.Roles ?? Array.Empty<string>()).Contains(overrideRole);

                var rateLines = dn.Items
                    .Where(i => so.Items.Any(soi => soi.ItemId == i.ItemId))
                    .Select(i => (i.Description,
                        i.UnitPrice,
                        so.Items.First(soi => soi.ItemId == i.ItemId).UnitPrice,
                        "Sales Order"));

                var transactionValidation = LazyServiceProvider
                    .LazyGetRequiredService<MyERP.Core.DomainServices.TransactionValidationService>();
                transactionValidation.ValidateMaintainSameRate(rateLines, rateAction, canOverride);
            }
        }

        if (dn.IsReturn)
        {
            var dnManager = LazyServiceProvider.LazyGetRequiredService<DeliveryNoteManager>();
            await dnManager.ValidateReturnAsync(dn);
        }

        // Refuse more returned stock than the Putaway Rule of its warehouse has space for
        if (dn.IsReturn)
        {
            var returnMovements = await MyERP.Inventory.DomainServices.PutawayMovementBuilder.ForSalesReturnAsync(
                dn.Items.Select(i => new MyERP.Inventory.DomainServices.SalesReturnRow(
                    i.ItemId, i.WarehouseId ?? dn.WarehouseId, i.Quantity, i.StockQty)),
                LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>());
            await LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.PutawayService>()
                .ValidatePutawayCapacityAsync(dn.CompanyId, returnMovements);
        }

        dn.Submit();

        if (dn.IsReturn)
        {
            if (dn.ReturnAgainstId.HasValue)
            {
                // Per ERPNext PR #58953 / commit be8208e7cb & PR #58869 / commit f864333afa: update original DN returned_qty & recalculate billing
                var originalDn = await _repository.FindAsync(dn.ReturnAgainstId.Value);
                if (originalDn != null)
                {
                    foreach (var returnItem in dn.Items)
                    {
                        var origItem = originalDn.Items.FirstOrDefault(i =>
                            (returnItem.OriginalDeliveryNoteItemId.HasValue && i.Id == returnItem.OriginalDeliveryNoteItemId.Value) ||
                            (!returnItem.OriginalDeliveryNoteItemId.HasValue && returnItem.SalesOrderItemId.HasValue && i.SalesOrderItemId == returnItem.SalesOrderItemId) ||
                            (!returnItem.OriginalDeliveryNoteItemId.HasValue && !returnItem.SalesOrderItemId.HasValue && i.ItemId == returnItem.ItemId));
                        if (origItem != null)
                        {
                            var returnFactor = returnItem.ConversionFactor > 0 ? returnItem.ConversionFactor : 1m;
                            var origFactor = origItem.ConversionFactor > 0 ? origItem.ConversionFactor : 1m;
                            var returnedInOrigUom = (Math.Abs(returnItem.Quantity) * returnFactor) / origFactor;

                            origItem.ReturnedQty += returnedInOrigUom;
                        }
                    }
                    originalDn.UpdateBillingStatus();
                    await _repository.UpdateAsync(originalDn, autoSave: true);
                }
            }

            // RETURN: Stock comes BACK to warehouse (positive SLE, positive Bin)
            var returnItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var returnBundleService = LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();
            var returnItemIds = dn.Items.Select(i => i.ItemId).Distinct();
            var returnBundleItemIds = await returnBundleService.GetBundleItemIdsAsync(returnItemIds, isReturn: true);
            DeliveryNote? origDnForRates = dn.ReturnAgainstId.HasValue ? await _repository.FindAsync(dn.ReturnAgainstId.Value) : null;

            foreach (var item in dn.Items)
            {
                if (returnBundleItemIds.Contains(item.ItemId))
                {
                    // Decompose returned product bundle into components (allowing disabled bundles per PR #62149 / commit ffcf97c223)
                    Guid? returnBundleVersionId = null;
                    Dictionary<Guid, decimal>? componentStockQtyPerUnit = null;
                    if (origDnForRates?.SalesOrderId.HasValue == true && item.SalesOrderItemId.HasValue)
                    {
                        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
                        var origSo = await soRepo.FindAsync(origDnForRates.SalesOrderId.Value);
                        var origSoItem = origSo?.Items.FirstOrDefault(i => i.Id == item.SalesOrderItemId.Value);
                        returnBundleVersionId = origSoItem?.ProductBundleId;

                        // Per ERPNext PR #65053 (commit 7edd914d84) & PR #65000:
                        // evaluate returned bundle components at the qty the returned document packed
                        if (origDnForRates.PickListId.HasValue)
                        {
                            var plRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.PickList, Guid>>();
                            if (plRepo != null)
                            {
                                var pl = await plRepo.FindAsync(origDnForRates.PickListId.Value);
                                var origDnItem = origDnForRates.Items.FirstOrDefault(i =>
                                    (item.SalesOrderItemId.HasValue && i.SalesOrderItemId == item.SalesOrderItemId.Value)
                                    || i.ItemId == item.ItemId);
                                var sourceRowId = origDnItem?.SalesOrderItemId ?? item.SalesOrderItemId;
                                var matchingPicks = pl?.Items.Where(p =>
                                    (sourceRowId.HasValue && p.SourceDocumentItemId == sourceRowId.Value) ||
                                    (origDnItem?.PickListItemId.HasValue == true && p.Id == origDnItem.PickListItemId.Value)).ToList();
                                var origQty = origDnItem?.Quantity ?? (origSoItem?.Quantity ?? 1m);
                                if (matchingPicks != null && matchingPicks.Count > 0 && origQty > 0)
                                {
                                    componentStockQtyPerUnit = matchingPicks
                                        .GroupBy(p => p.ItemId)
                                        .ToDictionary(
                                            g => g.Key,
                                            g => Math.Round(g.Sum(p => p.StockQty > 0 ? p.StockQty : p.Qty) / origQty, 4));
                                }
                            }
                        }
                    }

                    List<Inventory.Entities.StockLedgerEntry>? origDnSles = null;
                    var returnedQtyByWhItem = new Dictionary<(Guid ItemId, Guid WarehouseId), decimal>();
                    if (origDnForRates != null)
                    {
                        var sleRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>();
                        if (sleRepo != null)
                        {
                            var sleQuery = await sleRepo.GetQueryableAsync();
                            origDnSles = sleQuery
                                .Where(s => s.VoucherType == "DeliveryNote" && s.VoucherId == origDnForRates.Id && !s.IsCancelled && s.QuantityChange < 0)
                                .ToList();

                            var priorReturnDnIds = (await _repository.GetQueryableAsync())
                                .Where(r => r.ReturnAgainstId == origDnForRates.Id
                                         && r.Id != dn.Id
                                         && r.IsReturn
                                         && r.Status != Core.DocumentStatus.Draft
                                         && r.Status != Core.DocumentStatus.Cancelled)
                                .Select(r => r.Id)
                                .ToList();
                            if (priorReturnDnIds.Count > 0)
                            {
                                var priorRetSles = sleQuery
                                    .Where(s => s.VoucherType == "DeliveryNote"
                                             && s.VoucherId.HasValue
                                             && priorReturnDnIds.Contains(s.VoucherId.Value)
                                             && !s.IsCancelled
                                             && s.QuantityChange > 0)
                                    .ToList();
                                foreach (var g in priorRetSles.GroupBy(s => (s.ItemId, s.WarehouseId)))
                                {
                                    returnedQtyByWhItem[g.Key] = g.Sum(s => s.QuantityChange);
                                }
                            }

                            if (componentStockQtyPerUnit == null)
                            {
                                var origDnItem = origDnForRates.Items.FirstOrDefault(i =>
                                    (item.SalesOrderItemId.HasValue && i.SalesOrderItemId == item.SalesOrderItemId.Value)
                                    || i.ItemId == item.ItemId);
                                var origQty = origDnItem?.Quantity ?? 1m;
                                if (origDnSles.Count > 0 && origQty > 0)
                                {
                                    componentStockQtyPerUnit = origDnSles
                                        .GroupBy(s => s.ItemId)
                                        .ToDictionary(g => g.Key, g => Math.Round(g.Sum(s => Math.Abs(s.QuantityChange)) / origQty, 4));
                                }
                            }
                        }
                    }

                    var components = await returnBundleService.DecomposeAsync(
                        item.ItemId, item.Quantity, item.UnitPrice, isReturn: true,
                        productBundleId: returnBundleVersionId,
                        componentStockQtyPerUnit: componentStockQtyPerUnit);
                    var origParentDnItem = origDnForRates?.Items.FirstOrDefault(i =>
                        (item.SalesOrderItemId.HasValue && i.SalesOrderItemId == item.SalesOrderItemId.Value)
                        || i.ItemId == item.ItemId);
                    foreach (var comp in components)
                    {
                        var compEntity = await returnItemRepo.FindAsync(comp.ComponentItemId);
                        if (compEntity != null && !compEntity.MaintainStock)
                            continue;

                        var compReturnWarehouseId = item.WarehouseId ?? dn.WarehouseId;
                        var compReturnStockQty = Math.Abs(comp.Qty);

                        var fallbackBalance = await _valuationService.GetCurrentBalanceAsync(comp.ComponentItemId, compReturnWarehouseId);
                        var fallbackRate = fallbackBalance.ValuationRate > 0
                            ? fallbackBalance.ValuationRate
                            : (compEntity?.StandardBuyingPrice ?? 0m);

                        var deliveredWhSlices = (origDnSles ?? Enumerable.Empty<Inventory.Entities.StockLedgerEntry>())
                            .Where(s => s.ItemId == comp.ComponentItemId
                                     && (!origParentDnItem?.Id.Equals(Guid.Empty) == true && (!s.VoucherDetailNo.HasValue || s.VoucherDetailNo == origParentDnItem!.Id)))
                            .GroupBy(s => (s.WarehouseId, s.BatchId))
                            .Select(g => (
                                g.Key.WarehouseId,
                                DeliveredQty: g.Sum(s => Math.Abs(s.QuantityChange)),
                                ReturnedQty: returnedQtyByWhItem.GetValueOrDefault((comp.ComponentItemId, g.Key.WarehouseId), 0m),
                                Rate: g.Select(s => s.OutgoingRate > 0 ? s.OutgoingRate : s.ValuationRate).FirstOrDefault(r => r > 0),
                                g.Key.BatchId))
                            .ToList();

                        var returnSlices = ProductBundleDecompositionService.AllocateReturnedComponentSlices(
                            compReturnStockQty, compReturnWarehouseId, fallbackRate, deliveredWhSlices);

                        foreach (var rSlice in returnSlices)
                        {
                            await _valuationService.CreateLedgerEntryAsync(
                                dn.CompanyId, comp.ComponentItemId, rSlice.WarehouseId,
                                dn.PostingDate, rSlice.Qty, rSlice.Rate,
                                voucherType: "DeliveryNote", voucherId: dn.Id,
                                tenantId: dn.TenantId, batchId: rSlice.BatchId,
                                voucherDetailNo: item.Id);

                            await _binService.ApplyStockMovementAsync(
                                comp.ComponentItemId, rSlice.WarehouseId,
                                rSlice.Qty, rSlice.Qty * rSlice.Rate, dn.TenantId);
                        }
                    }
                    continue;
                }

                // Skip non-stock items
                var itemEntity = await returnItemRepo.FindAsync(item.ItemId);
                if (itemEntity != null && !itemEntity.MaintainStock)
                    continue;

                var returnWarehouseId = item.WarehouseId ?? dn.WarehouseId;
                // Use StockQty for SLE (returns in stock UOM)
                var returnStockQty = Math.Abs(item.StockQty);

                // Per ERPNext PR #60614 (commit 86a28694b9 & 0f0c78053a):
                // A return linked to original delivery uses original delivery incoming rate.
                // A standalone return uses current warehouse valuation rate (fallback to item valuation rate / standard buying price).
                decimal incomingRate = 0m;
                if (origDnForRates != null)
                {
                    var origItem = origDnForRates.Items.FirstOrDefault(i =>
                        (item.SalesOrderItemId.HasValue && i.SalesOrderItemId == item.SalesOrderItemId) ||
                        (!item.SalesOrderItemId.HasValue && i.ItemId == item.ItemId));
                    if (origItem != null && origItem.ValuationRate > 0)
                    {
                        incomingRate = origItem.ValuationRate;
                    }
                }

                if (incomingRate <= 0)
                {
                    var balance = await _valuationService.GetCurrentBalanceAsync(item.ItemId, returnWarehouseId);
                    incomingRate = balance.ValuationRate > 0
                        ? balance.ValuationRate
                        : (itemEntity?.StandardBuyingPrice ?? 0m);
                }

                item.ValuationRate = incomingRate;

                await _valuationService.CreateLedgerEntryAsync(
                    dn.CompanyId, item.ItemId, returnWarehouseId,
                    dn.PostingDate, returnStockQty, incomingRate,
                    voucherType: "DeliveryNote", voucherId: dn.Id,
                    tenantId: dn.TenantId, batchId: item.BatchId);

                await _binService.ApplyStockMovementAsync(
                    item.ItemId, returnWarehouseId,
                    returnStockQty, returnStockQty * incomingRate, dn.TenantId);
                // No reserved qty release on returns — stock wasn't reserved for a return
            }

            // Negative on a return: the posting rules turn a negative amount around (DR Stock, CR COGS).
            // A positive total would post the return as a second delivery and double the cost of sales.
            dn.StockCostTotal = await GetCostOfSalesAsync(dn.Id);

            // Reverse GL: per-warehouse SLE accounts (and gated on EnablePerpetualInventory)
            await _postingOrchestrator.PostCostOfSalesFromLedgerAsync(dn, dn.DeliveryNumber);

            // Reduce linked SO DeliveredQty (return reverses prior delivery — with concurrency retry)
            if (dn.SalesOrderId.HasValue)
            {
                await UpdateSoFulfillmentWithRetryAsync(dn.SalesOrderId.Value, dn.Items, isReversal: false, isReturn: true);
            }

            // Per ERPNext PR #60607: recalculate settled returns before auto-creating a Credit Note.
            // If the original DN has not been invoiced (or all returned items were settled by full return),
            // skip creating a redundant standalone Credit Note.
            if (dn.ReturnAgainstId.HasValue)
            {
                await _repository.UpdateAsync(dn, autoSave: true);
                var billingStatusService = LazyServiceProvider?.LazyGetService<DeliveryNoteBillingStatusService>();
                if (billingStatusService != null)
                {
                    await billingStatusService.RecalculateSettledReturnsAsync(dn.ReturnAgainstId.Value);
                    var refreshed = await _repository.FindAsync(dn.Id);
                    if (refreshed != null)
                    {
                        foreach (var item in dn.Items)
                        {
                            var r = refreshed.Items.FirstOrDefault(x => x.Id == item.Id);
                            if (r != null) item.SettledQty = r.SettledQty;
                        }
                    }
                }
            }

            // Per ERPNext delivery_note.py & PR #60607: submitting a Return Delivery Note only reverses
            // stock/COGS, updates SO/DN returned qty, and recalculates settled returns. Credit Notes are
            // created explicitly via DocumentConversionAppService.ConvertDeliveryNoteToSalesInvoiceAsync
            // (never auto-created on DN submit, which caused ghost/double Credit Notes and blocked
            // standalone return cancellations).
        }
        else
        {
            // NORMAL DELIVERY: Stock goes OUT (negative SLE, negative Bin)
            // Product Bundle decomposition: bundle items deliver COMPONENT stock, not parent
            var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
            var bundleService = LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();

            // Stock Reservation Entry warehouse validation — must run BEFORE the stock-out loop
            // below, since it resolves/corrects item.WarehouseId and everything after this point
            // (SLE, Bin, and the SRE consumption further down) reads that field. Per ERPNext
            // validate_against_stock_reservation_entries: auto-set from the reserved warehouse
            // when the DN item's own warehouse is unset; hard error when it's set but doesn't
            // match any reservation for that item — delivering from the wrong warehouse would
            // otherwise silently strand the reservation (ConsumeOnDeliveryAsync filters by
            // warehouse, so a mismatched delivery consumes nothing).
            if (dn.SalesOrderId.HasValue)
            {
                var sreManagerForWarehouse = LazyServiceProvider.LazyGetRequiredService<StockReservationManager>();
                foreach (var item in dn.Items)
                {
                    var resolvedWarehouseId = await sreManagerForWarehouse.ValidateOrResolveWarehouseAsync(
                        item.ItemId, dn.SalesOrderId.Value, item.WarehouseId ?? dn.WarehouseId);
                    if (resolvedWarehouseId.HasValue)
                    {
                        item.WarehouseId = resolvedWarehouseId;
                    }
                }
            }

            // Identify which DN items are bundles
            var allItemIds = dn.Items.Select(i => i.ItemId).Distinct();
            var bundleItemIds = await bundleService.GetBundleItemIdsAsync(allItemIds, isReturn: dn.IsReturn);

            SalesOrder? soForReservation = dn.SalesOrderId.HasValue
                ? await _salesOrderRepository.FindAsync(dn.SalesOrderId.Value)
                : null;
            var deliveredOrderQtyBySoItemId = new Dictionary<Guid, decimal>();

            // Packing Slip completeness gate: once ANY submitted Packing Slip exists for this
            // DN, every non-bundle item must be fully packed before the DN can submit. Per
            // ERPNext: "once you start packing, you must pack EVERYTHING." Product Bundle items
            // are exempt — they're treated as already-packed since they expand into packed
            // items, not tracked the same way a standalone DN item's PackedQty is.
            var packingSlipRepoForGate = LazyServiceProvider
                .LazyGetRequiredService<IRepository<Sales.Entities.PackingSlip, Guid>>();
            var packingSlipGateQuery = await packingSlipRepoForGate.GetQueryableAsync();
            var hasSubmittedPackingSlip = packingSlipGateQuery.Any(ps =>
                ps.DeliveryNoteId == dn.Id && ps.Status == Core.DocumentStatus.Submitted);
            if (hasSubmittedPackingSlip)
            {
                var underPackedItem = dn.Items.FirstOrDefault(i =>
                    !bundleItemIds.Contains(i.ItemId) && i.PackedQty < Math.Abs(i.Quantity));
                if (underPackedItem != null)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DeliveryNoteNotFullyPacked)
                        .WithData("itemDescription", underPackedItem.Description)
                        .WithData("packedQty", underPackedItem.PackedQty)
                        .WithData("qty", underPackedItem.Quantity);
                }
            }

            foreach (var item in dn.Items)
            {
                if (bundleItemIds.Contains(item.ItemId))
                {
                    // Bundle item: decompose into components and deliver each component
                    Guid? bundleVersionId = null;
                    Dictionary<Guid, decimal>? componentStockQtyPerUnit = null;
                    List<Inventory.Entities.PickListItem>? bundleMatchingPicks = null;
                    if (dn.SalesOrderId.HasValue && item.SalesOrderItemId.HasValue)
                    {
                        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
                        var so = await soRepo.FindAsync(dn.SalesOrderId.Value);
                        var soItem = so?.Items.FirstOrDefault(i => i.Id == item.SalesOrderItemId.Value);
                        bundleVersionId = soItem?.ProductBundleId;

                        // Per ERPNext PR #65001 / commit 710a59f031: deliver product bundle components at the qty the Sales Order packed
                        if (dn.PickListId.HasValue)
                        {
                            var plRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.PickList, Guid>>();
                            if (plRepo != null)
                            {
                                var pl = await plRepo.FindAsync(dn.PickListId.Value);
                                var matchingPicks = pl?.Items.Where(p => p.SourceDocumentItemId == item.SalesOrderItemId.Value).ToList();
                                if (matchingPicks != null && matchingPicks.Count > 0 && soItem != null && soItem.Quantity > 0)
                                {
                                    bundleMatchingPicks = matchingPicks;
                                    componentStockQtyPerUnit = matchingPicks
                                        .GroupBy(p => p.ItemId)
                                        .ToDictionary(
                                            g => g.Key,
                                            g => Math.Round(g.Sum(p => p.StockQty > 0 ? p.StockQty : p.Qty) / soItem.Quantity, 4));
                                }
                            }
                        }

                        // Fallback to latest pick list matching order line if PickListId was not directly set on DN
                        if (componentStockQtyPerUnit == null)
                        {
                            var plRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.PickList, Guid>>();
                            if (plRepo != null)
                            {
                                var plQuery = await plRepo.GetQueryableAsync();
                                var matchingPl = plQuery
                                    .Where(pl => pl.Items.Any(p => p.SourceDocumentItemId == item.SalesOrderItemId.Value && p.StockQty > 0))
                                    .OrderByDescending(pl => pl.CreationTime)
                                    .FirstOrDefault();
                                if (matchingPl != null)
                                {
                                    var matchingPicks = matchingPl.Items.Where(p => p.SourceDocumentItemId == item.SalesOrderItemId.Value).ToList();
                                    if (matchingPicks.Count > 0 && soItem != null && soItem.Quantity > 0)
                                    {
                                        bundleMatchingPicks = matchingPicks;
                                        componentStockQtyPerUnit = matchingPicks
                                            .GroupBy(p => p.ItemId)
                                            .ToDictionary(
                                                g => g.Key,
                                                g => Math.Round(g.Sum(p => p.StockQty > 0 ? p.StockQty : p.Qty) / soItem.Quantity, 4));
                                    }
                                }
                            }
                        }
                    }

                    var components = await bundleService.DecomposeAsync(
                        item.ItemId, item.Quantity, item.UnitPrice,
                        productBundleId: bundleVersionId,
                        componentStockQtyPerUnit: componentStockQtyPerUnit);

                    // Per ERPNext PR #66296 (commit afff59541c): deliver picked bundle components from each Pick List warehouse.
                    decimal bundleCostTotal = 0;
                    decimal bundleReservationRatio = 1m;
                    if (soForReservation != null && item.SalesOrderItemId.HasValue && item.StockQty > 0m)
                    {
                        var matchedSoItem = soForReservation.Items.FirstOrDefault(i => i.Id == item.SalesOrderItemId.Value);
                        if (matchedSoItem != null)
                        {
                            var dnFactor = item.ConversionFactor > 0m ? item.ConversionFactor : 1m;
                            var soFactor = matchedSoItem.ConversionFactor > 0m ? matchedSoItem.ConversionFactor : 1m;
                            var orderQtyDelta = (Math.Abs(item.Quantity) * dnFactor) / soFactor;
                            var priorDelta = deliveredOrderQtyBySoItemId.GetValueOrDefault(matchedSoItem.Id);
                            var releaseSoStockQty = matchedSoItem.CalculateReservationReleaseForDelivery(
                                orderQtyDelta, matchedSoItem.DeliveredQty + priorDelta);
                            deliveredOrderQtyBySoItemId[matchedSoItem.Id] = priorDelta + orderQtyDelta;
                            bundleReservationRatio = Math.Clamp(releaseSoStockQty / item.StockQty, 0m, 1m);
                        }
                    }

                    var fallbackCompWhId = item.WarehouseId ?? dn.WarehouseId;
                    foreach (var comp in components)
                    {
                        var compEntity = await itemRepo.FindAsync(comp.ComponentItemId);
                        if (compEntity != null && !compEntity.MaintainStock)
                            continue;

                        var compPickRows = bundleMatchingPicks?
                            .Where(p => p.ItemId == comp.ComponentItemId
                                && (!comp.ProductBundleItemId.HasValue || !p.ProductBundleItemId.HasValue || p.ProductBundleItemId == comp.ProductBundleItemId))
                            .Select(p => (p.WarehouseId, p.StockQty > 0 ? p.StockQty : p.Qty, p.DeliveredQty, p.BatchId))
                            .ToList() ?? [];

                        var slices = ProductBundleDecompositionService.AllocatePickedComponentSlices(
                            comp.Qty, fallbackCompWhId, compPickRows);

                        foreach (var slice in slices)
                        {
                            var compBalance = await _valuationService.GetCurrentBalanceAsync(comp.ComponentItemId, slice.WarehouseId);
                            var compValuationRate = compBalance.ValuationRate;

                            var compSle = await _valuationService.CreateLedgerEntryAsync(
                                dn.CompanyId, comp.ComponentItemId, slice.WarehouseId,
                                dn.PostingDate, -slice.Qty, compValuationRate,
                                voucherType: "DeliveryNote", voucherId: dn.Id,
                                tenantId: dn.TenantId, batchId: slice.BatchId,
                                voucherDetailNo: item.Id);
                            bundleCostTotal -= compSle.StockValueDifference;

                            await _binService.ApplyStockMovementAsync(
                                comp.ComponentItemId, slice.WarehouseId,
                                -slice.Qty, compSle.StockValueDifference, dn.TenantId);

                            var compReleaseQty = Math.Round(slice.Qty * bundleReservationRatio, 4);
                            if (compReleaseQty > 0m)
                            {
                                await _binService.UpdateReservedQtyAsync(
                                    comp.ComponentItemId, slice.WarehouseId, -compReleaseQty, dn.TenantId);
                            }

                            if (dn.SalesOrderId.HasValue)
                            {
                                var sreManager = LazyServiceProvider.LazyGetRequiredService<StockReservationManager>();
                                await sreManager.ConsumeOnDeliveryAsync(
                                    comp.ComponentItemId, slice.WarehouseId, slice.Qty, dn.SalesOrderId, slice.BatchId);
                            }
                        }
                    }

                    // Valuation for bundle = what its components took off the stock ledger
                    item.ValuationRate = item.Quantity > 0 ? bundleCostTotal / item.Quantity : 0;
                }
                else
                {
                    // Regular item: stock operations on the item itself
                    var itemEntity = await itemRepo.FindAsync(item.ItemId);
                    if (itemEntity != null && !itemEntity.MaintainStock)
                        continue;

                    // Per ERPNext: each DN item can have its own warehouse
                    var itemWarehouseId = item.WarehouseId ?? dn.WarehouseId;

                    var balance = await _valuationService.GetCurrentBalanceAsync(item.ItemId, itemWarehouseId);

                    var sle = await _valuationService.CreateLedgerEntryAsync(
                        dn.CompanyId, item.ItemId, itemWarehouseId,
                        dn.PostingDate, -item.StockQty, balance.ValuationRate,
                        voucherType: "DeliveryNote", voucherId: dn.Id,
                        tenantId: dn.TenantId, batchId: item.BatchId);
                    // What the ledger took off, not the average before it: under FIFO the two differ,
                    // and a return or cancellation brings the goods back at this rate.
                    item.ValuationRate = item.StockQty != 0m ? -sle.StockValueDifference / item.StockQty : 0m;

                    await _binService.ApplyStockMovementAsync(
                        item.ItemId, itemWarehouseId,
                        -item.StockQty, sle.StockValueDifference, dn.TenantId);

                    var releaseReservedQty = item.StockQty;
                    if (soForReservation != null && item.SalesOrderItemId.HasValue)
                    {
                        var matchedSoItem = soForReservation.Items.FirstOrDefault(i => i.Id == item.SalesOrderItemId.Value);
                        if (matchedSoItem != null)
                        {
                            var dnFactor = item.ConversionFactor > 0m ? item.ConversionFactor : 1m;
                            var soFactor = matchedSoItem.ConversionFactor > 0m ? matchedSoItem.ConversionFactor : 1m;
                            var orderQtyDelta = (Math.Abs(item.Quantity) * dnFactor) / soFactor;
                            var priorDelta = deliveredOrderQtyBySoItemId.GetValueOrDefault(matchedSoItem.Id);
                            releaseReservedQty = matchedSoItem.CalculateReservationReleaseForDelivery(
                                orderQtyDelta, matchedSoItem.DeliveredQty + priorDelta);
                            deliveredOrderQtyBySoItemId[matchedSoItem.Id] = priorDelta + orderQtyDelta;
                        }
                    }

                    if (releaseReservedQty > 0m)
                    {
                        await _binService.UpdateReservedQtyAsync(
                            item.ItemId, itemWarehouseId, -releaseReservedQty, dn.TenantId);
                    }
                }
            }

            // Per ERPNext: GL entry uses actual consumed stock cost, NOT selling price
            dn.StockCostTotal = await GetCostOfSalesAsync(dn.Id);

            // Consume Stock Reservation Entries (FIFO by creation date)
            // Per ERPNext: update_stock_reservation_entries on DN submit
            // Updates SRE.DeliveredQty for each item+warehouse
            if (dn.SalesOrderId.HasValue)
            {
                var sreManager = LazyServiceProvider.LazyGetRequiredService<StockReservationManager>();
                foreach (var item in dn.Items)
                {
                    var itemEntity = await itemRepo.FindAsync(item.ItemId);
                    if (itemEntity == null || !itemEntity.MaintainStock) continue;

                    await sreManager.ConsumeOnDeliveryAsync(
                        item.ItemId, item.WarehouseId ?? dn.WarehouseId, item.StockQty, dn.SalesOrderId, item.BatchId);
                }
            }

            // GL posting (perpetual inventory): per-warehouse SLE accounts (and gated on EnablePerpetualInventory)
            await _postingOrchestrator.PostCostOfSalesFromLedgerAsync(dn, dn.DeliveryNumber);

            // Update linked Sales Order fulfillment tracking (with concurrency retry)
            if (dn.SalesOrderId.HasValue)
            {
                await UpdateSoFulfillmentWithRetryAsync(dn.SalesOrderId.Value, dn.Items, isReversal: false);

                // Update Delivery Schedule entries (record progressive delivery)
                await UpdateDeliveryScheduleAsync(dn.SalesOrderId.Value, dn.Items);
            }

            // Update linked Pick List delivery tracking (per ERPNext status updater & commit e3c6082498: DN Item + decomposed bundles -> Pick List Item delivered_qty)
            await SyncPickListDeliveryQtyAsync(dn, isCancel: false);

            // Check auto-reorder for items that had stock reduced
            foreach (var item in dn.Items)
            {
                var mrId = await _autoReorderService.CheckSingleItemAsync(
                    item.ItemId, dn.WarehouseId, dn.CompanyId, dn.TenantId);

                // Notify when auto-reorder creates a Material Request
                if (mrId.HasValue && CurrentUser.Id.HasValue)
                {
                    try
                    {
                        var notifSvc = LazyServiceProvider
                            .LazyGetRequiredService<Notification.DomainServices.BusinessNotificationService>();
                        await notifSvc.NotifyAutoReorderAsync(
                            CurrentUser.Id.Value, item.Description, item.Quantity, mrId.Value, dn.TenantId);
                    }
                    catch (Exception ex) { Logger.LogWarning(ex, "Auto-reorder notification failed"); }
                }
            }

            // Low-stock alert for procurement staff, distinct from AutoReorderService above (which
            // auto-creates a Material Request) — StockAlertNotificationService had zero callers
            // anywhere despite its own doc comment saying it should fire here (DN submit).
            var stockAlert = LazyServiceProvider
                .LazyGetRequiredService<Inventory.DomainServices.StockAlertNotificationService>();
            await stockAlert.CheckMultipleAndNotifyAsync(
                dn.Items.Select(i => i.ItemId), dn.WarehouseId, dn.CompanyId, dn.TenantId);
        }

        await _repository.UpdateAsync(dn, autoSave: true);

        await RecalculateSettledReturnsAfterDnChangeAsync(dn);

        // Audit trail
        await _activityLogRepository.InsertAsync(new DocumentActivityLog(
            GuidGenerator.Create(), "DeliveryNote", dn.Id, "Submitted",
            dn.CompanyId, dn.DeliveryNumber, "Draft", "Submitted",
            CurrentUser.Id, tenantId: dn.TenantId));

        var freshDn = await _repository.FindAsync(dn.Id) ?? dn;
        return ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(freshDn);
    }

    /// <summary>What the note took out of stock according to the ledger; negative for a return.</summary>
    private async Task<decimal> GetCostOfSalesAsync(Guid deliveryNoteId)
    {
        var ledger = await LazyServiceProvider
            .LazyGetRequiredService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>()
            .GetListAsync(s => s.VoucherType == "DeliveryNote" && s.VoucherId == deliveryNoteId && !s.IsCancelled);
        return -ledger.Sum(s => s.StockValueDifference);
    }

    private async Task RecalculateSettledReturnsAfterDnChangeAsync(DeliveryNote dn)
    {
        var billingStatusService = LazyServiceProvider?.LazyGetService<DeliveryNoteBillingStatusService>();
        if (billingStatusService == null)
        {
            return;
        }

        if (dn.IsReturn && dn.ReturnAgainstId.HasValue)
        {
            await billingStatusService.RecalculateSettledReturnsAsync(dn.ReturnAgainstId.Value);
        }

        var soItemIds = dn.Items
            .Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value)
            .Distinct()
            .ToList();
        if (soItemIds.Count > 0)
        {
            await billingStatusService.RecalculateSettledReturnsForSalesOrderItemsAsync(soItemIds);
        }
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Cancel)]
    public async Task<DeliveryNoteDto> CancelAsync(Guid id)
    {
        var dn = await _repository.GetAsync(id);

        // Validate posting period is not frozen/closed
        await _postingOrchestrator.ValidatePostingPeriodAsync(dn.CompanyId, dn.PostingDate, "DeliveryNote");

        // Repost Guard: cannot cancel while an active valuation repost is in progress (gotcha #6183)
        var repostGuard = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockRepostGuardService>();
        await repostGuard.ValidateCanCancelVoucherAsync("DeliveryNote", dn.Id);

        // Guard: cannot cancel if submitted Sales Invoices are linked to this DN's items.
        // Matched via SalesInvoiceItem.DeliveryNoteItemId — the real, direct DN→SI link (per
        // ERPNext check_next_docstatus: "SI Item WHERE delivery_note = self.name"). Matching via
        // a shared SalesOrderItemId instead (the previous check) was wrong two ways: a false
        // positive when two different DNs partially deliver the same SO item and only one is
        // billed, and a false negative for any SI billed directly from a DN with no SO in the
        // chain at all (SalesOrderItemId null on both sides, so the shared-SO-item match never
        // fires even though a real SI→DN link exists).
        var dnItemIds = dn.Items.Select(di => di.Id).ToHashSet();
        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
        var siQuery = await siRepo.GetQueryableAsync();
        var hasSubmittedSI = siQuery.Any(si =>
            si.Items.Any(i => i.DeliveryNoteItemId.HasValue && dnItemIds.Contains(i.DeliveryNoteItemId.Value))
            && si.Status != Core.DocumentStatus.Draft
            && si.Status != Core.DocumentStatus.Cancelled);
        if (hasSubmittedSI)
        {
            throw new Volo.Abp.BusinessException("MyERP:01010")
                .WithData("documentType", "Delivery Note")
                .WithData("dependent", "Sales Invoice");
        }

        // Guard: cannot cancel if a submitted Installation Note references this DN.
        // Per ERPNext check_next_docstatus: "Installation Note Item WHERE prevdoc_docname =
        // self.name AND docstatus = 1" — a parent-level link (Installation Note doesn't row-link
        // like SI does), so this checks InstallationNote.DeliveryNoteId directly.
        var installationNoteRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<Sales.Entities.InstallationNote, Guid>>();
        var installationNoteQuery = await installationNoteRepo.GetQueryableAsync();
        var hasSubmittedInstallationNote = installationNoteQuery.Any(iNote =>
            iNote.DeliveryNoteId == dn.Id
            && iNote.Status != Core.DocumentStatus.Draft
            && iNote.Status != Core.DocumentStatus.Cancelled);
        if (hasSubmittedInstallationNote)
        {
            throw new Volo.Abp.BusinessException("MyERP:01010")
                .WithData("documentType", "Delivery Note")
                .WithData("dependent", "Installation Note");
        }

        dn.Cancel();

        // Cancel/clean up linked Packing Slips (per ERPNext packing.py cancel_packing_slips, gotcha #6238)
        var packingSlipRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<Sales.Entities.PackingSlip, Guid>>();
        var packingSlipQuery = await packingSlipRepo.GetQueryableAsync();
        var linkedPackingSlips = packingSlipQuery
            .Where(ps => ps.DeliveryNoteId == dn.Id && ps.Status != Core.DocumentStatus.Cancelled)
            .ToList();
        foreach (var ps in linkedPackingSlips)
        {
            if (ps.Status == Core.DocumentStatus.Draft)
            {
                await packingSlipRepo.DeleteAsync(ps, autoSave: true);
            }
            else if (ps.Status == Core.DocumentStatus.Submitted)
            {
                ps.Cancel();
                await packingSlipRepo.UpdateAsync(ps, autoSave: true);
            }
        }

        // Reverse the posted GL Journal Entry (DR COGS / CR Stock on submit)
        await _postingOrchestrator.ReverseGlForDocumentAsync("DeliveryNote", dn.Id);

        // Reverse SLE + Bin for each item (in stock UOM), at the same cost basis and
        // warehouse Submit posted at — not the sale price / header warehouse (round-76 fix:
        // reversing at UnitPrice instead of the persisted ValuationRate corrupted the
        // warehouse's moving-average valuation rate on every cancelled DN).
        var bundleService = LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();
        var bundleItemIds = await bundleService.GetBundleItemIdsAsync(dn.Items.Select(i => i.ItemId).ToList());
        var cancelItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        var cancelSleRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>();
        var postedDnSles = cancelSleRepo != null
            ? (await cancelSleRepo.GetQueryableAsync())
                .Where(s => s.VoucherType == "DeliveryNote" && s.VoucherId == dn.Id && !s.IsCancelled)
                .ToList()
            : new List<Inventory.Entities.StockLedgerEntry>();

        SalesOrder? soForCancelReservation = dn.SalesOrderId.HasValue
            ? await _salesOrderRepository.FindAsync(dn.SalesOrderId.Value)
            : null;
        var cancelledOrderQtyBySoItemId = new Dictionary<Guid, decimal>();

        foreach (var item in dn.Items)
        {
            decimal? cancelRestoreSoStockQty = null;
            if (!dn.IsReturn && soForCancelReservation != null && item.SalesOrderItemId.HasValue)
            {
                var matchedSoItem = soForCancelReservation.Items.FirstOrDefault(i => i.Id == item.SalesOrderItemId.Value);
                if (matchedSoItem != null)
                {
                    var dnFactor = item.ConversionFactor > 0m ? item.ConversionFactor : 1m;
                    var soFactor = matchedSoItem.ConversionFactor > 0m ? matchedSoItem.ConversionFactor : 1m;
                    var orderQtyDelta = (Math.Abs(item.Quantity) * dnFactor) / soFactor;
                    var priorCancelled = cancelledOrderQtyBySoItemId.GetValueOrDefault(matchedSoItem.Id);
                    cancelRestoreSoStockQty = matchedSoItem.CalculateReservationRestoreForDeliveryCancel(
                        orderQtyDelta, Math.Max(0m, matchedSoItem.DeliveredQty - priorCancelled));
                    cancelledOrderQtyBySoItemId[matchedSoItem.Id] = priorCancelled + orderQtyDelta;
                }
            }

            if (bundleItemIds.Contains(item.ItemId))
            {
                var bundleCancelRatio = cancelRestoreSoStockQty.HasValue && item.StockQty > 0m
                    ? Math.Clamp(cancelRestoreSoStockQty.Value / item.StockQty, 0m, 1m)
                    : 1m;
                // Product Bundle: reverse components at the exact warehouses posted on submit
                var components = await bundleService.DecomposeAsync(item.ItemId, item.Quantity, item.UnitPrice, isReturn: dn.IsReturn);
                foreach (var comp in components)
                {
                    var compEntity = await cancelItemRepo.FindAsync(comp.ComponentItemId);
                    if (compEntity != null && !compEntity.MaintainStock)
                        continue;

                    var matchingSles = postedDnSles
                        .Where(s => s.ItemId == comp.ComponentItemId
                                 && (!s.VoucherDetailNo.HasValue || s.VoucherDetailNo == item.Id))
                        .ToList();

                    if (matchingSles.Count > 0)
                    {
                        foreach (var sle in matchingSles)
                        {
                            var revQty = -sle.QuantityChange;
                            var compValuationRate = sle.OutgoingRate > 0 ? sle.OutgoingRate : sle.ValuationRate;
                            if (compValuationRate <= 0)
                            {
                                compValuationRate = (await _valuationService.GetCurrentBalanceAsync(comp.ComponentItemId, sle.WarehouseId)).ValuationRate;
                            }

                            await _valuationService.CreateLedgerEntryAsync(
                                dn.CompanyId, comp.ComponentItemId, sle.WarehouseId,
                                dn.PostingDate, revQty, compValuationRate,
                                voucherType: "DeliveryNote", voucherId: dn.Id,
                                tenantId: dn.TenantId, batchId: sle.BatchId,
                                voucherDetailNo: item.Id);

                            await _binService.ApplyStockMovementAsync(
                                comp.ComponentItemId, sle.WarehouseId,
                                revQty, revQty * compValuationRate, dn.TenantId);

                            if (!dn.IsReturn)
                            {
                                var restoreCompQty = Math.Round(Math.Abs(sle.QuantityChange) * bundleCancelRatio, 4);
                                if (restoreCompQty > 0m)
                                {
                                    await _binService.UpdateReservedQtyAsync(
                                        comp.ComponentItemId, sle.WarehouseId, restoreCompQty, dn.TenantId);
                                }

                                var sreManager = LazyServiceProvider
                                    .LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
                                await sreManager.RestoreOnCancelDeliveryAsync(
                                    comp.ComponentItemId, sle.WarehouseId, Math.Abs(sle.QuantityChange), dn.SalesOrderId, sle.BatchId);
                            }
                        }
                    }
                    else
                    {
                        var compBalance = await _valuationService.GetCurrentBalanceAsync(comp.ComponentItemId, dn.WarehouseId);
                        var compValuationRate = compBalance.ValuationRate;
                        var compQtyChange = dn.IsReturn ? -Math.Abs(comp.Qty) : Math.Abs(comp.Qty);

                        await _valuationService.CreateLedgerEntryAsync(
                            dn.CompanyId, comp.ComponentItemId, dn.WarehouseId,
                            dn.PostingDate, compQtyChange, compValuationRate,
                            voucherType: "DeliveryNote", voucherId: dn.Id,
                            tenantId: dn.TenantId);

                        await _binService.ApplyStockMovementAsync(
                            comp.ComponentItemId, dn.WarehouseId,
                            compQtyChange, compQtyChange * compValuationRate, dn.TenantId);

                        if (!dn.IsReturn)
                        {
                            var restoreCompQty = Math.Round(comp.Qty * bundleCancelRatio, 4);
                            if (restoreCompQty > 0m)
                            {
                                await _binService.UpdateReservedQtyAsync(
                                    comp.ComponentItemId, dn.WarehouseId, restoreCompQty, dn.TenantId);
                            }

                            var sreManager = LazyServiceProvider
                                .LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
                            await sreManager.RestoreOnCancelDeliveryAsync(
                                comp.ComponentItemId, dn.WarehouseId, comp.Qty, dn.SalesOrderId);
                        }
                    }
                }
            }
            else
            {
                // Regular item: stock operations on the item itself
                // Mirror Submit's skip: a non-stock item never got an SLE/Bin posting to reverse.
                var itemEntity = await cancelItemRepo.FindAsync(item.ItemId);
                if (itemEntity != null && !itemEntity.MaintainStock)
                    continue;

                var stockQtyChange = dn.IsReturn ? -Math.Abs(item.StockQty) : Math.Abs(item.StockQty);
                var itemWarehouseId = item.WarehouseId ?? dn.WarehouseId;

                var reversalSle = await _valuationService.CreateLedgerEntryAsync(
                    dn.CompanyId, item.ItemId, itemWarehouseId,
                    dn.PostingDate, stockQtyChange, item.ValuationRate,
                    voucherType: "DeliveryNote", voucherId: dn.Id,
                    tenantId: dn.TenantId, batchId: item.BatchId);

                await _binService.ApplyStockMovementAsync(
                    item.ItemId, itemWarehouseId,
                    stockQtyChange, reversalSle.StockValueDifference, dn.TenantId);

                if (!dn.IsReturn)
                {
                    var restoreQty = cancelRestoreSoStockQty ?? Math.Abs(item.StockQty);
                    if (restoreQty > 0m)
                    {
                        await _binService.UpdateReservedQtyAsync(
                            item.ItemId, itemWarehouseId, restoreQty, dn.TenantId);
                    }

                    // Restore StockReservationEntry DeliveredQty (per ERPNext PR #58613 / commit 7ecfa6b356)
                    var sreManager = LazyServiceProvider
                        .LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
                    await sreManager.RestoreOnCancelDeliveryAsync(
                        item.ItemId, itemWarehouseId, Math.Abs(item.StockQty), dn.SalesOrderId, item.BatchId);
                }
            }
        }

        // The entry was reversed above; this books whatever the stock ledger did not give back.
        await _postingOrchestrator.PostCostOfSalesFromLedgerAsync(dn, dn.DeliveryNumber);

        // Reverse linked Sales Order fulfillment tracking
        if (dn.SalesOrderId.HasValue)
        {
            await UpdateSoFulfillmentWithRetryAsync(dn.SalesOrderId.Value, dn.Items, isReversal: true, isReturn: dn.IsReturn);
            await ReverseDeliveryScheduleAsync(dn.SalesOrderId.Value, dn.Items);
        }

        // Update linked Pick List delivery tracking (Gotcha #427 & commit e3c6082498: decrement DeliveredQty on cancel for plain and bundle rows)
        await SyncPickListDeliveryQtyAsync(dn, isCancel: true);

        // Per ERPNext PR #58953 / commit be8208e7cb & PR #58869 / commit f864333afa: revert original DN returned_qty & recalculate billing when return is cancelled
        if (dn.IsReturn && dn.ReturnAgainstId.HasValue)
        {
            var originalDn = await _repository.FindAsync(dn.ReturnAgainstId.Value);
            if (originalDn != null)
            {
                foreach (var returnItem in dn.Items)
                {
                    var origItem = originalDn.Items.FirstOrDefault(i =>
                        (returnItem.OriginalDeliveryNoteItemId.HasValue && i.Id == returnItem.OriginalDeliveryNoteItemId.Value) ||
                        (!returnItem.OriginalDeliveryNoteItemId.HasValue && returnItem.SalesOrderItemId.HasValue && i.SalesOrderItemId == returnItem.SalesOrderItemId) ||
                        (!returnItem.OriginalDeliveryNoteItemId.HasValue && !returnItem.SalesOrderItemId.HasValue && i.ItemId == returnItem.ItemId));
                    if (origItem != null)
                    {
                        var returnFactor = returnItem.ConversionFactor > 0 ? returnItem.ConversionFactor : 1m;
                        var origFactor = origItem.ConversionFactor > 0 ? origItem.ConversionFactor : 1m;
                        var returnedInOrigUom = (Math.Abs(returnItem.Quantity) * returnFactor) / origFactor;

                        origItem.ReturnedQty = Math.Max(0, origItem.ReturnedQty - returnedInOrigUom);
                    }
                }
                originalDn.UpdateBillingStatus();
                await _repository.UpdateAsync(originalDn, autoSave: true);
            }
        }

        await _repository.UpdateAsync(dn, autoSave: true);

        await RecalculateSettledReturnsAfterDnChangeAsync(dn);

        // Audit trail
        await _activityLogRepository.InsertAsync(new DocumentActivityLog(
            GuidGenerator.Create(), "DeliveryNote", dn.Id, "Cancelled",
            dn.CompanyId, dn.DeliveryNumber, "Submitted", "Cancelled",
            CurrentUser.Id, tenantId: dn.TenantId));

        return ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(dn);
    }

    /// <summary>
    /// Amend a cancelled Delivery Note — creates a new draft copy.
    /// </summary>
    [Authorize(MyERPPermissions.DeliveryNotes.Create)]
    public async Task<DeliveryNoteDto> AmendAsync(Guid id)
    {
        var original = await _repository.GetAsync(id);
        var amendService = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.DocumentAmendmentService>();

        amendService.ValidateCanAmend(original.Status);
        var newNumber = amendService.GenerateAmendedNumber(original.DeliveryNumber, original.AmendmentIndex + 1);

        var amended = new DeliveryNote(
            GuidGenerator.Create(), original.CompanyId, original.CustomerId,
            original.WarehouseId, newNumber, DateTime.UtcNow.Date, original.TenantId ?? CurrentTenant.Id);

        amended.AmendedFromId = original.Id;
        amended.AmendmentIndex = original.AmendmentIndex + 1;
        amended.BranchId = original.BranchId;
        amended.SalesOrderId = original.SalesOrderId;
        amended.PickListId = original.PickListId;
        amended.CurrencyCode = original.CurrencyCode;
        amended.ExchangeRate = original.ExchangeRate;
        amended.BillingAddressId = original.BillingAddressId;
        amended.ShippingAddressId = original.ShippingAddressId;
        amended.ShippingAddress = original.ShippingAddress;
        amended.ContactPersonId = original.ContactPersonId;
        amended.ShippingContactPersonId = original.ShippingContactPersonId;
        amended.Transporter = original.Transporter;
        amended.TrackingNumber = original.TrackingNumber;
        amended.IsReturn = original.IsReturn;
        amended.ReturnAgainstId = original.ReturnAgainstId;
        amended.Notes = original.Notes;

        foreach (var item in original.Items)
        {
            amended.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom, item.SalesOrderItemId);
            var added = amended.Items[^1];
            added.WarehouseId = item.WarehouseId;
            added.StockUom = item.StockUom;
            added.ConversionFactor = item.ConversionFactor;
            added.BatchId = item.BatchId;
            added.SerialNoId = item.SerialNoId;
            added.PickListItemId = item.PickListItemId;
            added.OriginalDeliveryNoteItemId = item.OriginalDeliveryNoteItemId;
        }

        await _repository.InsertAsync(amended, autoSave: true);
        return ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(amended);
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Edit)]
    public async Task<DeliveryNoteDto> CloseAsync(Guid id)
    {
        var dn = await _repository.GetAsync(id);
        dn.Close();
        await _repository.UpdateAsync(dn, autoSave: true);
        return ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(dn);
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Edit)]
    public async Task<DeliveryNoteDto> ReopenAsync(Guid id)
    {
        var dn = await _repository.GetAsync(id);
        dn.Reopen();
        await _repository.UpdateAsync(dn, autoSave: true);
        return ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(dn);
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Edit)]
    public async Task<DeliveryNoteDto> CloseItemAsync(Guid id, Guid itemId)
    {
        var dn = await _repository.GetAsync(id);
        var item = dn.Items.FirstOrDefault(i => i.Id == itemId);
        if (item == null)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ItemNotFound);

        dn.CloseItem(itemId);
        await _repository.UpdateAsync(dn, autoSave: true);
        return ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(dn);
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Edit)]
    public async Task<DeliveryNoteDto> ReopenItemAsync(Guid id, Guid itemId)
    {
        var dn = await _repository.GetAsync(id);
        var item = dn.Items.FirstOrDefault(i => i.Id == itemId);
        if (item == null)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ItemNotFound);

        dn.ReopenItem(itemId);
        await _repository.UpdateAsync(dn, autoSave: true);
        return ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(dn);
    }

    private async Task UpdateSoFulfillmentWithRetryAsync(
        Guid salesOrderId,
        IReadOnlyCollection<DeliveryNoteItem> dnItems,
        bool isReversal,
        bool isReturn = false)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                var so = await _salesOrderRepository.GetAsync(salesOrderId);
                foreach (var dnItem in dnItems)
                {
                    if (!dnItem.SalesOrderItemId.HasValue) continue;
                    var soItem = so.Items.FirstOrDefault(i => i.Id == dnItem.SalesOrderItemId.Value);
                    if (soItem == null) continue;

                    var dnFactor = dnItem.ConversionFactor > 0 ? dnItem.ConversionFactor : 1m;
                    var soFactor = soItem.ConversionFactor > 0 ? soItem.ConversionFactor : 1m;
                    var qty = (Math.Abs(dnItem.Quantity) * dnFactor) / soFactor;

                    if (isReturn)
                    {
                        if (isReversal) // cancelling a return DN
                        {
                            soItem.ReturnedQty = Math.Max(0, soItem.ReturnedQty - qty);
                            soItem.DeliveredQty += qty;
                        }
                        else // posting a return DN
                        {
                            soItem.ReturnedQty += qty;
                            soItem.DeliveredQty = Math.Max(0, soItem.DeliveredQty - qty);
                        }
                    }
                    else
                    {
                        if (isReversal) // cancelling a regular DN
                        {
                            soItem.DeliveredQty = Math.Max(0, soItem.DeliveredQty - qty);
                        }
                        else // posting a regular DN
                        {
                            soItem.DeliveredQty += qty;
                        }
                    }
                }
                so.UpdateFulfillmentStatus();
                await _salesOrderRepository.UpdateAsync(so, autoSave: true);
                return;
            }
            catch (Volo.Abp.Data.AbpDbConcurrencyException) when (attempt < 3)
            {
                Logger.LogWarning("Concurrency conflict updating SO {SoId} DeliveredQty (attempt {Attempt}/3)", salesOrderId, attempt);
                await Task.Delay(attempt * 10);
            }
        }
    }

    /// <summary>
    /// Updates Delivery Schedule entries to record progressive delivery against scheduled dates.
    /// Per ERPNext: uses FIFO allocation (earliest scheduled date filled first).
    /// Per gotcha #108: frequency-based split deliveries with whole-number enforcement.
    /// </summary>
    private async Task UpdateDeliveryScheduleAsync(Guid salesOrderId, IReadOnlyCollection<DeliveryNoteItem> dnItems)
    {
        var scheduleRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<DeliveryScheduleEntry, Guid>>();

        var scheduleQueryable = await scheduleRepo.GetQueryableAsync();
        var scheduleEntries = scheduleQueryable
            .Where(e => e.SalesOrderId == salesOrderId)
            .OrderBy(e => e.ScheduledDate)
            .ToList();

        if (!scheduleEntries.Any()) return;

        // FIFO allocation: allocate delivered qty to earliest pending schedule entries
        foreach (var dnItem in dnItems)
        {
            if (!dnItem.SalesOrderItemId.HasValue) continue;

            var itemSchedules = scheduleEntries
                .Where(e => e.SalesOrderItemId == dnItem.SalesOrderItemId.Value && !e.IsFullyDelivered)
                .ToList();

            var remainingToAllocate = Math.Abs(dnItem.Quantity);

            foreach (var schedule in itemSchedules)
            {
                if (remainingToAllocate <= 0) break;

                var allocatable = Math.Min(remainingToAllocate, schedule.PendingQty);
                schedule.RecordDelivery(allocatable);
                remainingToAllocate -= allocatable;
            }
        }

        // Persist updated schedule entries
        foreach (var entry in scheduleEntries.Where(e => e.DeliveredQty > 0))
        {
            await scheduleRepo.UpdateAsync(entry);
        }
    }

    /// <summary>
    /// Reverses delivery schedule entries on DN cancellation.
    /// Uses LIFO for reversal: reduces DeliveredQty on latest-date entries first,
    /// which is the inverse of the FIFO allocation used during delivery.
    /// </summary>
    private async Task ReverseDeliveryScheduleAsync(Guid salesOrderId, IReadOnlyCollection<DeliveryNoteItem> dnItems)
    {
        var scheduleRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<DeliveryScheduleEntry, Guid>>();

        var scheduleQueryable = await scheduleRepo.GetQueryableAsync();
        var scheduleEntries = scheduleQueryable
            .Where(e => e.SalesOrderId == salesOrderId)
            .OrderByDescending(e => e.ScheduledDate) // LIFO: latest first for reversal
            .ToList();

        if (!scheduleEntries.Any()) return;

        var modified = new HashSet<Guid>();

        foreach (var dnItem in dnItems)
        {
            if (!dnItem.SalesOrderItemId.HasValue) continue;

            var itemSchedules = scheduleEntries
                .Where(e => e.SalesOrderItemId == dnItem.SalesOrderItemId.Value && e.DeliveredQty > 0)
                .ToList();

            var remainingToReverse = Math.Abs(dnItem.Quantity);

            foreach (var schedule in itemSchedules)
            {
                if (remainingToReverse <= 0) break;

                var reversible = Math.Min(remainingToReverse, schedule.DeliveredQty);
                schedule.DeliveredQty = Math.Max(0, schedule.DeliveredQty - reversible);
                remainingToReverse -= reversible;
                modified.Add(schedule.Id);
            }
        }

        foreach (var entry in scheduleEntries.Where(e => modified.Contains(e.Id)))
        {
            await scheduleRepo.UpdateAsync(entry);
        }
    }

    [Authorize(MyERPPermissions.DeliveryNotes.Submit)]
    public async Task<BulkOperationResultDto> BulkSubmitAsync(List<Guid> ids)
    {
        var results = new BulkOperationResultDto();
        foreach (var id in ids)
        {
            try
            {
                await SubmitAsync(id);
                results.Succeeded++;
            }
            catch (Exception ex)
            {
                results.Failed++;
                results.Errors.Add(new BulkOperationError { Id = id, Message = ex.Message });
            }
        }
        return results;
    }

    /// <summary>
    /// Recalculates billing status and PerBilled of Delivery Notes left open by returns.
    /// Per ERPNext PR #58953 / patch recalculate_returned_delivery_note_billing_status:
    /// Returning the uninvoiced qty of a Delivery Note recalculates the original Delivery Note's
    /// billing status so completed notes become Completed (100%) and unbilled notes stay To Bill (0%).
    /// </summary>
    [Authorize(MyERPPermissions.DeliveryNotes.Default)]
    public async Task<int> RecalculateReturnedDeliveryNotesBillingStatusAsync()
    {
        var query = await _repository.GetQueryableAsync();
        var candidateDns = query
            .Where(dn => dn.Status == Core.DocumentStatus.Submitted
                      && !dn.IsReturn
                      && dn.Items.Any(i => i.ReturnedQty > 0))
            .ToList();

        var updatedCount = 0;
        foreach (var dn in candidateDns)
        {
            dn.UpdateBillingStatus();
            await _repository.UpdateAsync(dn, autoSave: true);
            updatedCount++;
        }

        return updatedCount;
    }
[Authorize(MyERPPermissions.DeliveryNotes.Edit)]
    public async Task<DeliveryNoteDto> UpdateSalesTeamAsync(Guid id, List<SalesTeamAllocationInputDto> input)
    {
        var dn = await _repository.GetAsync(id);
        if (dn.Status == Core.DocumentStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot update sales team on a cancelled Delivery Note.");
        }

        var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
            dn.Items.Select(i => (i.ItemId, i.LineTotal)), dn.ExchangeRate);
        var inputs = input.Select(s => new SalesTeamAllocationInput
        {
            SalesPersonId = s.SalesPersonId,
            AllocatedPercentage = s.AllocatedPercentage,
            CommissionRate = s.CommissionRate
        });
        await SalesTeamService.SetSalesTeamAsync("DeliveryNote", dn.Id, eligibleAmount, inputs, dn.IsReturn, dn.ReturnAgainstId);

        var dto = ObjectMapper.Map<DeliveryNote, DeliveryNoteDto>(dn);
        await AttachSalesTeamAsync(dto);
        return dto;
    }

    private async Task AttachSalesTeamAsync(DeliveryNoteDto dto)
    {
        var teamRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesTeamEntry, Guid>>();
        var teamQuery = await teamRepo.GetQueryableAsync();
        var entries = teamQuery.Where(e => e.ParentType == "DeliveryNote" && e.ParentId == dto.Id).ToList();
        if (entries.Count == 0) return;

        var spRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesPerson, Guid>>();
        var spQuery = await spRepo.GetQueryableAsync();
        var spIds = entries.Select(e => e.SalesPersonId).Distinct().ToList();
        var spNames = spQuery.Where(sp => spIds.Contains(sp.Id))
            .Select(sp => new { sp.Id, sp.Name }).ToList()
            .ToDictionary(sp => sp.Id, sp => sp.Name);

        dto.SalesTeam = entries.Select(e => new SalesTeamEntryDto
        {
            SalesPersonId = e.SalesPersonId,
            SalesPersonName = spNames.GetValueOrDefault(e.SalesPersonId),
            AllocatedPercentage = e.AllocatedPercentage,
            AllocatedAmount = e.AllocatedAmount,
            CommissionRate = e.CommissionRate,
            Incentives = e.Incentives,
        }).ToList();
        dto.TotalCommission = entries.Sum(e => e.Incentives);
    }

    private async Task SyncPickListDeliveryQtyAsync(DeliveryNote dn, bool isCancel)
    {
        if (dn.IsReturn) return;

        var itemsWithPickList = dn.Items.Where(i => i.PickListItemId.HasValue).ToList();
        var bundleCandidates = dn.PickListId.HasValue
            ? dn.Items.Where(i => !i.PickListItemId.HasValue && i.SalesOrderItemId.HasValue).ToList()
            : new List<DeliveryNoteItem>();

        if (itemsWithPickList.Count == 0 && bundleCandidates.Count == 0)
            return;

        var plRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.PickList, Guid>>();
        var plQuery = await plRepo.WithDetailsAsync(p => p.Items);
        var pickListItemIds = itemsWithPickList.Select(i => i.PickListItemId!.Value).ToHashSet();
        var targetPickListId = dn.PickListId;

        var pickLists = plQuery
            .Where(p => (targetPickListId.HasValue && p.Id == targetPickListId.Value)
                     || p.Items.Any(pi => pickListItemIds.Contains(pi.Id)))
            .ToList();

        if (pickLists.Count == 0)
            return;

        SalesOrder? linkedSo = null;
        if (bundleCandidates.Count > 0 && dn.SalesOrderId.HasValue)
        {
            linkedSo = await _salesOrderRepository.FindAsync(dn.SalesOrderId.Value);
        }

        var bundleService = bundleCandidates.Count > 0
            ? LazyServiceProvider.LazyGetService<ProductBundleDecompositionService>()
            : null;

        foreach (var pl in pickLists)
        {
            var modified = false;

            foreach (var item in itemsWithPickList)
            {
                var plItem = pl.Items.FirstOrDefault(pi => pi.Id == item.PickListItemId!.Value);
                if (plItem != null)
                {
                    var stockQty = Math.Abs(item.StockQty);
                    if (isCancel)
                        plItem.RevertDelivery(stockQty);
                    else
                        plItem.RecordDelivery(stockQty);
                    modified = true;
                }
            }

            if (targetPickListId.HasValue && pl.Id == targetPickListId.Value && bundleService != null)
            {
                foreach (var bundleDnItem in bundleCandidates)
                {
                    var soItem = linkedSo?.Items.FirstOrDefault(si => si.Id == bundleDnItem.SalesOrderItemId!.Value);
                    var isBundle = (soItem?.ProductBundleId.HasValue ?? false)
                        || await bundleService.IsBundleItemAsync(bundleDnItem.ItemId, isReturn: isCancel);
                    if (!isBundle)
                        continue;

                    var components = await bundleService.DecomposeAsync(
                        bundleDnItem.ItemId,
                        Math.Abs(bundleDnItem.Quantity),
                        bundleDnItem.UnitPrice,
                        bundleDnItem.WarehouseId ?? dn.WarehouseId,
                        bundleDnItem.SalesOrderItemId,
                        isReturn: isCancel,
                        productBundleId: soItem?.ProductBundleId);

                    foreach (var comp in components)
                    {
                        var remaining = Math.Abs(comp.Qty);
                        // Per ERPNext PR #65116 (commit 3dedfaee04): match by ProductBundleItemId for repeated components in a bundle
                        var matchingRows = pl.Items
                            .Where(pi => pi.SourceDocumentItemId == bundleDnItem.SalesOrderItemId
                                      && pi.ItemId == comp.ComponentItemId
                                      && (!comp.ProductBundleItemId.HasValue || !pi.ProductBundleItemId.HasValue || pi.ProductBundleItemId == comp.ProductBundleItemId))
                            .ToList();
                        if (matchingRows.Count == 0)
                            continue;

                        if (isCancel)
                        {
                            foreach (var row in matchingRows)
                            {
                                if (remaining <= 0) break;
                                var toRevert = Math.Min(remaining, row.DeliveredQty);
                                if (toRevert > 0)
                                {
                                    row.RevertDelivery(toRevert);
                                    remaining -= toRevert;
                                    modified = true;
                                }
                            }
                        }
                        else
                        {
                            foreach (var row in matchingRows)
                            {
                                if (remaining <= 0) break;
                                var available = Math.Max(0m, row.Qty - row.DeliveredQty);
                                var toRecord = Math.Min(remaining, available);
                                if (toRecord > 0)
                                {
                                    row.RecordDelivery(toRecord);
                                    remaining -= toRecord;
                                    modified = true;
                                }
                            }
                            if (remaining > 0)
                            {
                                matchingRows[^1].RecordDelivery(remaining);
                                modified = true;
                            }
                        }
                    }
                }
            }

            if (modified)
            {
                await plRepo.UpdateAsync(pl, autoSave: true);
            }
        }
    }
}
