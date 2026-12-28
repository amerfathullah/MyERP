using System;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Permissions;
using MyERP.Projects.Entities;
using MyERP.Purchasing;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Sales;
using MyERP.Settings;
using MyERP.Shared;
using MyERP.Workflow.DomainServices;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Sales;

[Authorize(MyERPPermissions.SalesOrders.Default)]
public class SalesOrderAppService : ApplicationService, ISalesOrderAppService
{
    private readonly IRepository<SalesOrder, Guid> _repository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly BinService _binService;
    private readonly ApprovalWorkflowManager _approvalManager;
    private readonly PricingRuleApplicationService _pricingRuleService;
    private readonly ItemTransactionValidationService _itemValidation;
    private readonly ChildItemUpdateService _childItemUpdateService;
    private readonly SalesTeamService? _salesTeamService;
    private SalesTeamService SalesTeamService =>
        _salesTeamService ?? LazyServiceProvider.LazyGetRequiredService<SalesTeamService>();

    public SalesOrderAppService(
        IRepository<SalesOrder, Guid> repository,
        IRepository<Customer, Guid> customerRepository,
        IDocumentNumberGenerator numberGenerator,
        BinService binService,
        ApprovalWorkflowManager approvalManager,
        PricingRuleApplicationService pricingRuleService,
        ItemTransactionValidationService itemValidation,
        ChildItemUpdateService childItemUpdateService,
        SalesTeamService? salesTeamService = null)
    {
        _salesTeamService = salesTeamService;
        _repository = repository;
        _customerRepository = customerRepository;
        _numberGenerator = numberGenerator;
        _binService = binService;
        _approvalManager = approvalManager;
        _pricingRuleService = pricingRuleService;
        _itemValidation = itemValidation;
        _childItemUpdateService = childItemUpdateService;
    }

    private async Task<string?> ResolveCustomerNameAsync(Guid customerId)
    {
        var customer = await _customerRepository.FindAsync(customerId);
        return customer?.Name;
    }

    private async Task ResolveFulfillmentDatesAsync(SalesOrderDto dto, Guid orderId)
    {
        try
        {
            var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.DeliveryNote, Guid>>();
            var dnQuery = await dnRepo.GetQueryableAsync();
            var dnDates = dnQuery
                .Where(dn => dn.SalesOrderId == orderId && dn.Status != Core.DocumentStatus.Cancelled && !dn.IsReturn)
                .Select(dn => dn.PostingDate)
                .ToList();
            if (dnDates.Count > 0)
            {
                dto.FirstDeliveryDate = dnDates.Min();
                dto.LastDeliveryDate = dnDates.Max();
            }

            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            var siQuery = await siRepo.GetQueryableAsync();
            var soItemIds = dto.Items.Select(i => i.Id).ToHashSet();
            var billedInvoices = siQuery
                .Where(si => si.Status != Core.DocumentStatus.Cancelled && !si.IsReturn)
                .Where(si => si.Items.Any(item => item.SalesOrderItemId != null && soItemIds.Contains(item.SalesOrderItemId!.Value)))
                .OrderBy(si => si.IssueDate)
                .Select(si => si.IssueDate)
                .ToList();
            if (billedInvoices.Count > 0) dto.FirstBilledDate = billedInvoices.First();

            var peRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.PaymentEntry, Guid>>();
            var peQuery = await peRepo.GetQueryableAsync();
            var paymentDate = peQuery
                .Where(pe => pe.AgainstOrderId == orderId && pe.AgainstOrderType == "SalesOrder"
                    && pe.Status == Core.DocumentStatus.Posted)
                .OrderBy(pe => pe.PostingDate)
                .Select(pe => pe.PostingDate)
                .FirstOrDefault();
            if (paymentDate != default) dto.FirstPaymentDate = paymentDate;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to resolve fulfillment dates for SO {OrderId}", orderId);
        }
    }

    private async Task SaveSalesTeamAsync(SalesOrder order, List<SalesTeamAllocationInputDto>? salesTeam)
    {
        if (salesTeam == null || salesTeam.Count == 0) return;

        foreach (var s in salesTeam)
        {
            SalesOrder.ValidateCommissionRateBounds(s.CommissionRate);
        }

        var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
            order.Items.Select(i => (i.ItemId, i.LineTotal)), order.ExchangeRate);
        var inputs = salesTeam.Select(s => new SalesTeamAllocationInput
        {
            SalesPersonId = s.SalesPersonId,
            AllocatedPercentage = s.AllocatedPercentage,
            CommissionRate = s.CommissionRate
        });
        await SalesTeamService.SetSalesTeamAsync("SalesOrder", order.Id, eligibleAmount, inputs);
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<SalesOrderDto> UpdateSalesTeamAsync(Guid id, List<SalesTeamAllocationInputDto> input)
    {
        var order = await _repository.GetAsync(id);
        if (order.Status == Core.DocumentStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot update sales team on a cancelled Sales Order.");
        }

        var safeInput = input ?? new List<SalesTeamAllocationInputDto>();
        foreach (var s in safeInput)
        {
            SalesOrder.ValidateCommissionRateBounds(s.CommissionRate);
        }

        var eligibleAmount = await SalesTeamService.CalculateEligibleAmountAsync(
            order.Items.Select(i => (i.ItemId, i.LineTotal)), order.ExchangeRate);
        var inputs = safeInput.Select(s => new SalesTeamAllocationInput
        {
            SalesPersonId = s.SalesPersonId,
            AllocatedPercentage = s.AllocatedPercentage,
            CommissionRate = s.CommissionRate
        });
        await SalesTeamService.SetSalesTeamAsync("SalesOrder", order.Id, eligibleAmount, inputs);

        var dto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(order);
        await AttachSalesTeamAsync(dto);
        return dto;
    }

    private async Task AttachSalesTeamAsync(SalesOrderDto dto)
    {
        var teamRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesTeamEntry, Guid>>();
        var teamQuery = await teamRepo.GetQueryableAsync();
        var entries = teamQuery.Where(e => e.ParentType == "SalesOrder" && e.ParentId == dto.Id).ToList();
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
    }

    private async Task PopulateOverDeliveryStateAsync(SalesOrderDto dto, SalesOrder order)
    {
        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Company, Guid>>();
        var company = await companyRepo.GetAsync(order.CompanyId);
        var allowancePct = company.OverDeliveryReceiptAllowance;

        var uomRepo = LazyServiceProvider.LazyGetService<IRepository<Uom, Guid>>();
        Dictionary<string, bool> wholeUoms = new(StringComparer.OrdinalIgnoreCase);
        if (uomRepo != null)
        {
            var uomNames = order.Items.Select(i => i.Uom).Distinct().ToList();
            var uomQuery = await uomRepo.GetQueryableAsync();
            wholeUoms = uomQuery
                .Where(u => uomNames.Contains(u.Name))
                .Select(u => new { u.Name, u.MustBeWholeNumber })
                .ToDictionary(u => u.Name, u => u.MustBeWholeNumber, StringComparer.OrdinalIgnoreCase);
        }

        dto.HasOverDeliverableRows = order.HasOverDeliverableRows(allowancePct, wholeUoms);

        foreach (var itemDto in dto.Items)
        {
            var entityItem = order.Items.FirstOrDefault(i => i.Id == itemDto.Id);
            if (entityItem != null)
            {
                var isWhole = wholeUoms.GetValueOrDefault(entityItem.Uom, false);
                itemDto.MaxDeliverableQty = entityItem.GetMaxDeliverableQty(allowancePct, isWhole);
            }
        }
    }

    public async Task<SalesOrderDto> GetAsync(Guid id)
    {
        var order = await _repository.GetAsync(id);
        var dto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(order);
        dto.CustomerName = await ResolveCustomerNameAsync(order.CustomerId);
        dto.AdvancePaid = order.AdvancePaid;
        dto.PerAdvancePaid = order.PerAdvancePaid;
        await ResolveFulfillmentDatesAsync(dto, id);
        await AttachSalesTeamAsync(dto);
        await PopulateOverDeliveryStateAsync(dto, order);
        await PopulateInterCompanyStateAsync(dto, order);
        return dto;
    }

    private async Task PopulateInterCompanyStateAsync(SalesOrderDto dto, SalesOrder order)
    {
        var customer = await _customerRepository.FindAsync(order.CustomerId);
        dto.IsInternalCustomer = customer?.RepresentsCompanyId.HasValue ?? false;

        var (canViewCounterpart, canCreateCounterpart) = await Core.InterCompanyPermissionHelper.GetCounterpartPermissionsAsync(
            AuthorizationService,
            MyERPPermissions.PurchaseOrders.Default,
            MyERPPermissions.PurchaseOrders.Create);

        var interCompanyService = LazyServiceProvider.LazyGetService<Core.DomainServices.InterCompanyTransactionService>();
        if (interCompanyService == null)
        {
            if (!canViewCounterpart)
            {
                dto.InterCompanyPurchaseOrderId = null;
                dto.InterCompanyPurchaseOrderNumber = null;
                dto.InterCompanyCompanyName = null;
            }
            return;
        }

        var (isMadeFromCounterpart, orderedByItem, linkedPo) = await interCompanyService.AnalyzeSalesOrderInterCompanyStateAsync(order);
        if (linkedPo != null && canViewCounterpart)
        {
            dto.InterCompanyPurchaseOrderId = linkedPo.Id;
            dto.InterCompanyPurchaseOrderNumber = linkedPo.OrderNumber;
            var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.Company, Guid>>();
            var company = await companyRepo.FindAsync(linkedPo.CompanyId);
            dto.InterCompanyCompanyName = company?.Name;
        }
        else if (!canViewCounterpart)
        {
            dto.InterCompanyPurchaseOrderId = null;
            dto.InterCompanyPurchaseOrderNumber = null;
            dto.InterCompanyCompanyName = null;
        }

        var isSubmittedActive = order.Status != Core.DocumentStatus.Draft
            && order.Status != Core.DocumentStatus.Cancelled
            && order.Status != Core.DocumentStatus.Closed;
        var hasPendingQty = order.Items.Any(i =>
        {
            if (i.IsClosed) return false;
            var cf = i.ConversionFactor > 0 ? i.ConversionFactor : 1m;
            return Math.Round((i.StockQty - orderedByItem.GetValueOrDefault(i.Id)) / cf, 4) > 0;
        });

        dto.CanCreateInterCompanyPurchaseOrder = canCreateCounterpart
            && isSubmittedActive
            && dto.IsInternalCustomer
            && !isMadeFromCounterpart
            && hasPendingQty;
    }

    /// <summary>
    /// Creates an inter-company Purchase Order in the customer's represented company
    /// for remaining non-closed item quantities (ERPNext PR #66964).
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<Purchasing.PurchaseOrderDto> CreateInterCompanyPurchaseOrderAsync(Guid id)
    {
        var order = await _repository.GetAsync(id);
        if (order.Status == Core.DocumentStatus.Draft || order.Status == Core.DocumentStatus.Cancelled || order.Status == Core.DocumentStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion)
                .WithData("documentType", "SalesOrder");
        }

        var customer = await _customerRepository.GetAsync(order.CustomerId);
        if (!customer.RepresentsCompanyId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InterCompanyPartyMismatch)
                .WithData("customer", customer.Name);
        }

        var interCompanyService = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.InterCompanyTransactionService>();
        var poId = await interCompanyService.CreatePurchaseOrderFromSalesOrderAsync(
            order,
            async (type, companyId) => await _numberGenerator.GenerateAsync(type, companyId),
            order.TenantId);

        if (!poId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "No pending quantities or matching internal supplier found for inter-company Purchase Order creation.");
        }

        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
        var createdPo = await poRepo.GetAsync(poId.Value);
        return ObjectMapper.Map<Purchasing.Entities.PurchaseOrder, Purchasing.PurchaseOrderDto>(createdPo);
    }

    public async Task<PagedResultDto<SalesOrderDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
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
            var filter = input.Filter; query = query.Where(x => x.OrderNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<Core.DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            query = query.Where(x => x.OrderDate >= fromDate);
        }

        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            query = query.Where(x => x.OrderDate < toDateExclusive);
        }

        var totalCount = query.Count();
        // Per ERPNext PR #59010 / commit 5dfd21cce6: list billable sales orders oldest first
        Func<IQueryable<SalesOrder>, IOrderedQueryable<SalesOrder>> defaultSort =
            input.Status?.Equals("ToBill", StringComparison.OrdinalIgnoreCase) == true
                ? q => q.OrderBy(x => x.OrderDate).ThenBy(x => x.CreationTime)
                : q => q.OrderByDescending(x => x.OrderDate);

        var sorted = SortingHelper.ApplySorting(query, input.Sorting,
            defaultSort,
            ("orderNumber", x => x.OrderNumber),
            ("orderDate", x => x.OrderDate),
            ("grandTotal", x => x.GrandTotal),
            ("status", x => x.Status));
        var orders = sorted
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var customerIds = orders.Select(o => o.CustomerId).Distinct().ToArray();
        var customers = (await _customerRepository.GetQueryableAsync())
            .Where(c => customerIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name })
            .ToDictionary(c => c.Id, c => c.Name);

        var dtos = new List<SalesOrderDto>();
        foreach (var o in orders)
        {
            var dto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(o);
            dto.CustomerName = customers.GetValueOrDefault(o.CustomerId);
            dtos.Add(dto);
        }

        return new PagedResultDto<SalesOrderDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.SalesOrders.Create)]
    public async Task<SalesOrderDto> CreateAsync(CreateSalesOrderDto input)
    {
        // Input validation
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));
        Check.NotDefaultOrNull<Guid>(input.CustomerId, nameof(input.CustomerId));
        if (input.Items == null || input.Items.Count == 0)
            throw new Volo.Abp.BusinessException("MyERP:01007")
                .WithData("documentType", "Sales Order");

        // Validate all items are active before creating the order
        var itemIds = input.Items.Select(i => i.ItemId).ToArray();
        await _itemValidation.ValidateItemsForTransactionAsync(itemIds);
        await _itemValidation.ValidateItemUomsForTransactionAsync(input.CompanyId, input.Items.Select(i => (i.ItemId, (string?)i.Uom)));

        await ValidateCompanyBoundariesAsync(input, input.CompanyId);

        var customerForStatus = await _customerRepository.GetAsync(input.CustomerId);
        var partyValidation = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>();
        await partyValidation.ValidatePartyForTransactionAsync("Customer", isDisabled: !customerForStatus.IsActive, isFrozen: customerForStatus.IsFrozen, customerForStatus.Name, input.CompanyId);
        partyValidation.ValidateCustomerNotBlocked(customerForStatus.OnHold, customerForStatus.ReleaseDate, customerForStatus.Name, input.OrderDate);

        var orderNumber = await _numberGenerator.GenerateAsync("SalesOrder", input.CompanyId);

        var order = new SalesOrder(
            GuidGenerator.Create(),
            input.CompanyId,
            input.CustomerId,
            orderNumber,
            input.OrderDate);

        order.DeliveryDate = input.DeliveryDate;
        order.CustomerPoNumber = input.CustomerPoNumber;
        order.ContactPersonId = input.ContactPersonId;
        order.ShippingContactPersonId = input.ShippingContactPersonId;
        order.CurrencyCode = !string.IsNullOrWhiteSpace(input.CurrencyCode)
            ? input.CurrencyCode.Trim().ToUpperInvariant()
            : "MYR";
        if (input.ExchangeRate.HasValue && input.ExchangeRate.Value > 0m)
            order.ExchangeRate = input.ExchangeRate.Value;
        var termsResolution = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.TermsResolutionService>();
        var (sellingTermsId, sellingTerms) = await termsResolution.ResolveSellingTermsAsync(
            order.Status, order.CompanyId, input.TermsAndConditionsId, input.Terms);
        order.TermsAndConditionsId = sellingTermsId;
        order.Terms = sellingTerms;
        order.Notes = input.Notes;
        order.CostCenterId = input.CostCenterId;
        order.ProjectId = input.ProjectId;
        order.SalesPartnerId = input.SalesPartnerId;
        order.CommissionRate = input.CommissionRate;
        order.TotalCommission = input.TotalCommission;
        if (order.ProjectId.HasValue)
        {
            var projectValidation = LazyServiceProvider
                .LazyGetRequiredService<MyERP.Core.DomainServices.TransactionValidationService>();
            await projectValidation.ValidateProjectCustomerAsync(order.ProjectId, order.CustomerId);
        }

        // Per ERPNext: Price List defaults from the customer's own default when not given explicitly, if active (commit fd492100b0).
        order.PriceListId = input.PriceListId;
        if (!order.PriceListId.HasValue)
        {
            var customer = await _customerRepository.FindAsync(input.CustomerId);
            if (customer?.DefaultPriceListId.HasValue == true)
            {
                var plRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PriceList, Guid>>();
                var pl = await plRepo.FindAsync(customer.DefaultPriceListId.Value);
                if (pl != null && pl.IsActive)
                {
                    order.PriceListId = pl.Id;
                }
            }
        }

        var transactionValidation = LazyServiceProvider.LazyGetRequiredService<TransactionValidationService>();
        await transactionValidation.ValidatePriceListAsync(order.PriceListId);


        // Auto-fill addresses from customer master
        var partyDefaults = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyDefaultsService>();
        var billingAddress = await partyDefaults.GetPrimaryAddressAsync("Customer", input.CustomerId);
        if (billingAddress != null) order.BillingAddressId = billingAddress.Id;
        var shippingAddress = await partyDefaults.GetShippingAddressAsync("Customer", input.CustomerId);
        if (shippingAddress != null) order.ShippingAddressId = shippingAddress.Id;

        if (input.QuotationId.HasValue)
        {
            var quotationRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
            var quotation = await quotationRepo.GetAsync(input.QuotationId.Value);
            if (quotation.Status != Core.DocumentStatus.Submitted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion)
                    .WithData("documentType", "Quotation")
                    .WithData("documentNumber", quotation.QuotationNumber);
            }
            // Per ERPNext PR #59378 (commit 4f1f676b24): block sales order against inactive or lost quotation
            if (!quotation.IsActive)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot create Sales Order against an inactive Quotation version.");
            }
            if (quotation.Status == Core.DocumentStatus.Rejected)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot create Sales Order against a lost Quotation.");
            }
            if (quotation.IsExpired)
            {
                var allowExpired = await SettingProvider.GetOrNullAsync(MyERPSettings.Selling.AllowSalesOrderCreationForExpiredQuotation);
                if (allowExpired != "true")
                {
                    throw new BusinessException(MyERPDomainErrorCodes.QuotationExpired)
                        .WithData("quotationNumber", quotation.QuotationNumber)
                        .WithData("validUntil", quotation.ValidUntil?.ToString("yyyy-MM-dd") ?? "");
                }
            }
            order.QuotationId = input.QuotationId;
        }

        var bundleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.ProductBundle, Guid>>();
        var activeBundles = (await bundleRepo.GetQueryableAsync())
            .Where(b => itemIds.Contains(b.ItemId) && b.IsActive && !b.IsDisabled)
            .ToList();
        var activeBundleMap = activeBundles.GroupBy(b => b.ItemId).ToDictionary(g => g.Key, g => g.First().Id);

        foreach (var item in input.Items)
        {
            var bundleId = item.ProductBundleId ?? (activeBundleMap.TryGetValue(item.ItemId, out var bId) ? bId : (Guid?)null);
            order.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom, item.DeliveryDate, item.QuotationItemId, bundleId);
            if (item.WarehouseId.HasValue)
                order.Items[^1].WarehouseId = item.WarehouseId;
            ApplyDropShip(order.Items[^1], item);
            if (item.BlanketOrderId.HasValue)
                order.Items[^1].BlanketOrderId = item.BlanketOrderId;
        }

        order.ValidateDeliveryDates();

        // Resolve UOM conversion factors for stock qty calculation & service items skip delivery
        var skipDnForService = (await SettingProvider.GetOrNullAsync(MyERPSettings.Selling.SkipDeliveryNoteForServiceItems)) == "true";
        var uomService = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.UomConversionService>();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        foreach (var soItem in order.Items)
        {
            var itemEntity = await itemRepo.FindAsync(soItem.ItemId);
            if (itemEntity != null)
            {
                soItem.StockUom = itemEntity.Uom;
                if (!string.Equals(soItem.Uom, itemEntity.Uom, StringComparison.OrdinalIgnoreCase))
                {
                    soItem.ConversionFactor = await uomService.GetConversionFactorAsync(
                        soItem.ItemId, soItem.Uom, itemEntity.Uom);
                }
                if (skipDnForService && !itemEntity.MaintainStock)
                {
                    soItem.SkipDelivery = true;
                }
            }
        }

        // Apply pricing rules (auto-discount based on configured rules)
        var pricingContexts = order.Items.Select(i => new PricingRuleContext
        {
            ItemId = i.ItemId,
            ItemName = i.Description,
            Qty = i.Quantity,
            Rate = i.UnitPrice,
        }).ToList();

        if (pricingContexts.Any())
        {
            await _pricingRuleService.ApplyToItemsAsync(
                pricingContexts, order.OrderDate, "Selling",
                order.CustomerId, order.CompanyId);

            // Update item rates with discounted rates where applicable
            var anyPricingRuleUpdated = false;
            for (int idx = 0; idx < order.Items.Count; idx++)
            {
                var ctx = pricingContexts[idx];
                if (ctx.DiscountedRate > 0 && ctx.DiscountedRate != ctx.Rate)
                {
                    order.Items[idx].UnitPrice = ctx.DiscountedRate;
                    anyPricingRuleUpdated = true;
                }
            }
            if (anyPricingRuleUpdated)
            {
                order.RecalculateTotals();
            }
        }

        // Apply shipping rule if applicable (adds shipping charge to order)
        var shippingRuleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ShippingRule, Guid>>();
        var exchangeRate = order.ExchangeRate > 0m ? order.ExchangeRate : 1m;
        var netTotal = order.Items.Sum(i => i.LineTotal);
        var baseNetTotal = Math.Round(netTotal * exchangeRate, 2, MidpointRounding.AwayFromZero);

        if (input.ShippingRuleId.HasValue && input.ShippingRuleId.Value != Guid.Empty)
        {
            var explicitRule = await shippingRuleRepo.GetAsync(input.ShippingRuleId.Value);
            explicitRule.ValidateApplicableForDocument(ShippingRuleType.Selling);
            if (!explicitRule.IsEnabled)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Shipping Rule '{explicitRule.Label}' is disabled.");
            }
            if (explicitRule.CompanyId.HasValue && explicitRule.CompanyId.Value != order.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("documentCompany", order.CompanyId);
            }
            if (string.IsNullOrEmpty(input.ShippingCountry) || explicitRule.AppliesToCountry(input.ShippingCountry))
            {
                var value = explicitRule.CalculationMode == ShippingCalculationMode.BasedOnNetWeight
                    ? await ComputeOrderNetWeightAsync(order, itemRepo)
                    : baseNetTotal;
                order.ShippingCharge = explicitRule.CalculateInDocumentCurrency(value, exchangeRate);
            }
        }
        else
        {
            var shippingRules = (await shippingRuleRepo.GetListAsync())
                .Where(r => r.RuleType == ShippingRuleType.Selling
                            && r.IsEnabled
                            && (!r.CompanyId.HasValue || r.CompanyId == order.CompanyId))
                .OrderBy(r => r.Label)
                .ToList();

            if (shippingRules.Any())
            {
                decimal? cachedNetWeight = null;
                foreach (var rule in shippingRules)
                {
                    if (!string.IsNullOrEmpty(input.ShippingCountry) && !rule.AppliesToCountry(input.ShippingCountry))
                        continue;

                    decimal value;
                    if (rule.CalculationMode == ShippingCalculationMode.BasedOnNetWeight)
                    {
                        cachedNetWeight ??= await ComputeOrderNetWeightAsync(order, itemRepo);
                        value = cachedNetWeight.Value;
                    }
                    else
                    {
                        value = baseNetTotal;
                    }

                    try
                    {
                        var shippingCharge = rule.CalculateInDocumentCurrency(value, exchangeRate);
                        if (shippingCharge > 0)
                        {
                            order.ShippingCharge = shippingCharge;
                            break; // First matching rule wins
                        }
                    }
                    catch (BusinessException ex) when (ex.Code == "MyERP:03007")
                    {
                        // Value outside this rule's tier bands — try next applicable rule
                    }
                }
            }
        }

        // Apply coupon code discount if provided
        if (!string.IsNullOrWhiteSpace(input.CouponCode))
        {
            var couponService = LazyServiceProvider.LazyGetRequiredService<CouponCodeAppService>();
            var pricingRuleId = await couponService.ValidateAndApplyAsync(
                input.CouponCode, input.CustomerId, input.OrderDate);
            var pricingRuleRepo = LazyServiceProvider.LazyGetService<IRepository<PricingRule, Guid>>();
            var couponRule = pricingRuleRepo != null ? await pricingRuleRepo.FindAsync(pricingRuleId) : null;
            if (couponRule != null && order.Items.Count > 0)
            {
                var updatedPrices = CouponCode.CalculateDiscountedUnitPrices(
                    couponRule,
                    order.Items.Select(i => (i.ItemId, i.Quantity, i.UnitPrice)).ToList());
                for (int idx = 0; idx < order.Items.Count; idx++)
                {
                    order.Items[idx].UnitPrice = updatedPrices[idx];
                }
                order.RecalculateTotals();
            }
            order.CouponCode = input.CouponCode.Trim().ToUpperInvariant();
            order.Notes = string.IsNullOrEmpty(order.Notes)
                ? $"Coupon: {order.CouponCode}"
                : $"{order.Notes} | Coupon: {order.CouponCode}";
        }

        await _repository.InsertAsync(order, autoSave: true);

        // Resolve per-item stock availability for warehouse visibility
        var dto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(order);
        dto.CustomerName = await ResolveCustomerNameAsync(order.CustomerId);
        try
        {
            var binQuery = await LazyServiceProvider
                .LazyGetRequiredService<IRepository<Inventory.Entities.Bin, Guid>>()
                .GetQueryableAsync();
            foreach (var itemDto in dto.Items)
            {
                var warehouseId = order.Items.FirstOrDefault(i => i.Id == itemDto.Id)?.WarehouseId;
                decimal available;
                if (warehouseId.HasValue)
                {
                    available = binQuery
                        .Where(b => b.ItemId == itemDto.ItemId && b.WarehouseId == warehouseId.Value)
                        .Select(b => b.ActualQty - b.ReservedQty)
                        .FirstOrDefault();
                }
                else
                {
                    available = binQuery
                        .Where(b => b.ItemId == itemDto.ItemId)
                        .Sum(b => b.ActualQty - b.ReservedQty);
                }
                itemDto.AvailableQty = available;
                itemDto.IsInsufficientStock = itemDto.Quantity > available;
            }
        }
        catch (Exception ex) { Logger.LogWarning(ex, "Stock availability check failed for SO {Id}", order.Id); }
        try
        {
            var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
            var siQuery = await siRepo.GetQueryableAsync();
            var today = DateTime.UtcNow.Date;
            var overdueInvoices = siQuery
                .Where(si => si.CustomerId == input.CustomerId
                    && si.CompanyId == input.CompanyId
                    && si.Status == Core.DocumentStatus.Posted
                    && !si.IsReturn
                    && (si.GrandTotal - si.AmountPaid - si.WriteOffAmount - si.TotalAdvance - si.LoyaltyRedemptionAmount) > 0
                    && si.DueDate.HasValue
                    && si.DueDate.Value < today)
                .Select(si => new
                {
                    Outstanding = si.GrandTotal - si.AmountPaid - si.WriteOffAmount - si.TotalAdvance - si.LoyaltyRedemptionAmount,
                    si.ExchangeRate,
                })
                .ToList();

            if (overdueInvoices.Count > 0)
            {
                var totalOverdue = overdueInvoices.Sum(si =>
                    si.Outstanding * (si.ExchangeRate > 0 ? si.ExchangeRate : 1m));

                dto.OverdueWarning = $"This customer has {overdueInvoices.Count} overdue invoice(s) totalling {totalOverdue:N2}. Please follow up on outstanding payments.";
            }
        }
        catch (Exception ex) { Logger.LogWarning(ex, "Overdue warning check failed for customer {Id}", input.CustomerId); }

        dto.QuotationOverflowWarnings = await BuildQuotationOverflowWarningsAsync(order, isDraft: true);

        await SaveSalesTeamAsync(order, input.SalesTeam);
        await AttachSalesTeamAsync(dto);

        return dto;
    }

    [Authorize(MyERPPermissions.SalesOrders.Submit)]
    public async Task<SalesOrderDto> SubmitAsync(Guid id)
    {
        var order = await _repository.GetAsync(id);

        // Duplicate customer PO number check — per ERPNext validate_po(): a customer's PO
        // number should map to exactly one SO unless the multiple-POs setting is enabled.
        if (!string.IsNullOrWhiteSpace(order.CustomerPoNumber))
        {
            var allowMultiplePOs = await SettingProvider.IsTrueAsync(
                MyERP.Settings.MyERPSettings.Selling.AllowAgainstMultiplePurchaseOrders);
            if (!allowMultiplePOs)
            {
                var duplicateQuery = await _repository.GetQueryableAsync();
                var duplicate = duplicateQuery.FirstOrDefault(so =>
                    so.Id != order.Id
                    && so.CustomerId == order.CustomerId
                    && so.CustomerPoNumber == order.CustomerPoNumber
                    && so.Status != Core.DocumentStatus.Draft
                    && so.Status != Core.DocumentStatus.Cancelled);
                if (duplicate != null)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DuplicateCustomerPoNumber)
                        .WithData("poNumber", order.CustomerPoNumber)
                        .WithData("existingOrderNumber", duplicate.OrderNumber);
                }
            }
        }

        // Authorization control: high-value transaction approval check
        // Per ERPNext: Authorization Rules check based on GrandTotal/Discount
        var authControl = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.AuthorizationControlService>();
        var userRoles = (CurrentUser.Roles ?? Array.Empty<string>()).ToArray();
        await authControl.ValidateApprovingAuthorityAsync(
            "SalesOrder", order.CompanyId,
            CurrentUser.Id ?? Guid.Empty, userRoles, order.GrandTotal);

        // Check approval workflow — block submit if approval is pending
        var isFullyApproved = await _approvalManager.IsFullyApprovedAsync("SalesOrder", order.Id);
        if (!isFullyApproved)
        {
            // Initiate approval if not already done
            var needsApproval = await _approvalManager.InitiateApprovalAsync(
                "SalesOrder", order.Id, CurrentUser.Id ?? Guid.Empty,
                order.GrandTotal, order.CompanyId, order.TenantId);

            if (needsApproval)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ApprovalPending)
                    .WithData("documentType", "Sales Order")
                    .WithData("documentId", order.Id);
            }
        }

        var validationService = LazyServiceProvider
            .LazyGetRequiredService<MyERP.Core.DomainServices.TransactionValidationService>();
        await validationService.ValidatePriceListAsync(order.PriceListId);

        var customer = await _customerRepository.GetAsync(order.CustomerId);
        var partyValidation = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>();
        await partyValidation.ValidatePartyForTransactionAsync("Customer", isDisabled: !customer.IsActive, isFrozen: customer.IsFrozen, customer.Name, order.CompanyId);
        partyValidation.ValidateCustomerNotBlocked(customer.OnHold, customer.ReleaseDate, customer.Name, order.OrderDate);

        order.Submit();

        // Project must belong to the order's customer (prevents billing/costing
        // against a different customer's project) — same rule as Sales Invoice.
        if (order.ProjectId.HasValue)
        {
            await validationService.ValidateProjectCustomerAsync(order.ProjectId, order.CustomerId);
        }

        // Credit limit check — per DO-NOT: "must also enforce at SO, DN and SI submit"
        // isAtSalesOrder=true: honors Customer.BypassCreditLimitCheckAtSalesOrder, an SO-only
        // bypass — DN/SI submit still enforce the limit for such a customer regardless.
        var creditLimitService = LazyServiceProvider
            .LazyGetRequiredService<CreditLimitService>();
        var orderBaseTotal = order.GrandTotal * (order.ExchangeRate > 0 ? order.ExchangeRate : 1m);
        await creditLimitService.ValidateCreditLimitAsync(
            order.CustomerId, orderBaseTotal, order.CompanyId, userRoles, isAtSalesOrder: true);

        // Selling price validation (ERPNext validate_selling_price: commits ed42be1c15 & 8cd5a12107)
        if (await SettingProvider.IsTrueAsync(MyERP.Settings.MyERPSettings.Selling.ValidateSellingPrice))
        {
            var isInternalCustomer = customer.RepresentsCompanyId.HasValue;
            var isInternalTransfer = isInternalCustomer && customer.RepresentsCompanyId == order.CompanyId;
            var valuationService = LazyServiceProvider.LazyGetRequiredService<StockValuationService>();
            var itemRepoForPrice = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
            var prRepoForPrice = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.PurchaseReceipt, Guid>>();
            var piRepoForPrice = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var soPriceLines = order.Items
                .Select(i => new SalesInvoiceManager.SellingPriceLineCheck(
                    i.ItemId, i.UnitPrice, i.Description, i.ConversionFactor, i.WarehouseId))
                .ToList();
            await SalesInvoiceManager.ValidateDocumentSellingPriceAsync(
                order.CompanyId,
                isReturn: false,
                isInternalTransfer,
                isInternalCustomer,
                order.ExchangeRate,
                soPriceLines,
                valuationService,
                itemRepoForPrice,
                prRepoForPrice,
                piRepoForPrice);
        }

        // Reserve stock for each SO item (increases Bin.ReservedQty → reduces projected qty)
        // Product Bundles: reserve COMPONENT items, not the parent bundle item
        // Drop-ship items: SKIP stock reservation entirely (no warehouse involvement)
        var bundleService = LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();
        var soItemIds = order.Items.Select(i => i.ItemId).Distinct();
        var bundleItemIds = await bundleService.GetBundleItemIdsAsync(soItemIds);
        var dropShipItemIds = DropShipService.GetDropShipItemIds(order);

        foreach (var item in order.Items)
        {
            // Skip drop-ship items — they bypass warehouse entirely
            if (item.DeliveredBySupplier) continue;
            if (!item.WarehouseId.HasValue) continue;

            if (bundleItemIds.Contains(item.ItemId))
            {
                // Bundle item: reserve each component × order qty (in stock UOM)
                var components = await bundleService.DecomposeAsync(
                    item.ItemId, item.StockQty, item.UnitPrice);
                foreach (var comp in components)
                {
                    await _binService.UpdateReservedQtyAsync(
                        comp.ComponentItemId, item.WarehouseId.Value, comp.Qty, order.TenantId);
                }
            }
            else
            {
                await _binService.UpdateReservedQtyAsync(
                    item.ItemId, item.WarehouseId.Value, item.StockQty, order.TenantId);
            }
        }

        // Deduct consumed qty from any linked Blanket Order allocations
        await ConsumeBlanketOrdersAsync(order);

        // Auto-create Purchase Orders for drop-ship items
        if (DropShipService.HasDropShipItems(order))
        {
            var dropShipSvc = LazyServiceProvider.LazyGetRequiredService<DropShipService>();
            await dropShipSvc.CreateDropShipPurchaseOrdersAsync(order,
                async (type, companyId) => await _numberGenerator.GenerateAsync(type, companyId));
        }

        // Inter-company: auto-create PO in target company when customer represents another company
        try
        {
            var interCompanyService = LazyServiceProvider
                .LazyGetRequiredService<MyERP.Core.DomainServices.InterCompanyTransactionService>();
            await interCompanyService.CreatePurchaseOrderFromSalesOrderAsync(
                order,
                async (type, companyId) => await _numberGenerator.GenerateAsync(type, companyId),
                order.TenantId);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Inter-company PO creation failed for SO {OrderId}", order.Id);
        }

        // Update linked Quotation status and item ordered quantities (PR #52822)
        if (order.QuotationId.HasValue)
        {
            var quotationRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
            var quotation = await quotationRepo.FindAsync(order.QuotationId.Value);
            if (quotation != null)
            {
                // Per ERPNext PR #59378 (commit 4f1f676b24): block submitting sales order against inactive or lost quotation
                if (!quotation.IsActive)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Cannot submit Sales Order against an inactive Quotation version.");
                }
                if (quotation.Status == Core.DocumentStatus.Rejected)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Cannot submit Sales Order against a lost Quotation.");
                }

                quotation.ConvertedToSalesOrderId = order.Id;
                foreach (var soItem in order.Items)
                {
                    var qItem = soItem.QuotationItemId.HasValue
                        ? quotation.Items.FirstOrDefault(i => i.Id == soItem.QuotationItemId.Value)
                        : quotation.Items.FirstOrDefault(i => i.ItemId == soItem.ItemId);
                    if (qItem != null)
                    {
                        // Per ERPNext PR #58603 (commit c755e24731): tracks ordered qty in stock UOM
                        qItem.OrderedQty += soItem.StockQty;
                    }
                }
                await quotationRepo.UpdateAsync(quotation, autoSave: true);

                // Per ERPNext sales_order.py update_prevdoc_status(): cascade to Opportunity status
                if (quotation.OpportunityId.HasValue)
                {
                    var oppRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Opportunity, Guid>>();
                    var opp = await oppRepo.FindAsync(quotation.OpportunityId.Value);
                    if (opp != null && opp.Status is CRM.OpportunityStatus.Open or CRM.OpportunityStatus.Quotation or CRM.OpportunityStatus.Replied)
                    {
                        opp.Convert();
                        await oppRepo.UpdateAsync(opp, autoSave: true);
                    }
                }
            }
        }

        await _repository.UpdateAsync(order, autoSave: true);
        var submitDto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(order);
        submitDto.CustomerName = await ResolveCustomerNameAsync(order.CustomerId);
        return submitDto;
    }

    [Authorize(MyERPPermissions.SalesOrders.Submit)]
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

    [Authorize(MyERPPermissions.SalesOrders.Cancel)]
    public async Task<SalesOrderDto> CancelAsync(Guid id)
    {
        var order = await _repository.GetAsync(id);

        // Guard: cannot cancel with submitted dependents (domain service)
        var soManager = LazyServiceProvider.LazyGetRequiredService<SalesOrderManager>();
        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.DeliveryNote, Guid>>();
        var siRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesInvoice, Guid>>();
        await soManager.ValidateCanCancelAsync(order, dnRepo, siRepo);

        order.Cancel();

        if (!string.IsNullOrWhiteSpace(order.CouponCode))
        {
            var couponServiceCancel = LazyServiceProvider.LazyGetRequiredService<CouponCodeAppService>();
            await couponServiceCancel.ReverseUsageAsync(order.CouponCode);
        }

        // Release consumed Blanket Order allocations (reverse of submit)
        await ReleaseBlanketOrdersAsync(order);

        // Cancel any Stock Reservation Entries raised against this order (Bin release handled separately below)
        var cancelReservationManager = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
        await cancelReservationManager.CancelReservationsForOrderAsync(order.Id);

        // Release reserved stock (reverse of submit — bundles release components)
        var cancelBundleService = LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();
        var cancelItemIds = order.Items.Select(i => i.ItemId).Distinct();
        var cancelBundleIds = await cancelBundleService.GetBundleItemIdsAsync(cancelItemIds);

        foreach (var item in order.Items)
        {
            if (item.DeliveredBySupplier) continue;
            var pendingQty = item.PendingReservedDeliveryQty;
            if (pendingQty <= 0 || !item.WarehouseId.HasValue) continue;

            var pendingStockQty = pendingQty * item.ConversionFactor;

            if (cancelBundleIds.Contains(item.ItemId))
            {
                var components = await cancelBundleService.DecomposeAsync(
                    item.ItemId, pendingStockQty, item.UnitPrice);
                foreach (var comp in components)
                {
                    await _binService.UpdateReservedQtyAsync(
                        comp.ComponentItemId, item.WarehouseId.Value, -comp.Qty, order.TenantId);
                }
            }
            else
            {
                await _binService.UpdateReservedQtyAsync(
                    item.ItemId, item.WarehouseId.Value, -pendingStockQty, order.TenantId);
            }
        }

        // Reverse linked Quotation item ordered quantities (PR #52822)
        if (order.QuotationId.HasValue)
        {
            var quotationRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
            var quotation = await quotationRepo.FindAsync(order.QuotationId.Value);
            if (quotation != null)
            {
                foreach (var soItem in order.Items)
                {
                    var qItem = soItem.QuotationItemId.HasValue
                        ? quotation.Items.FirstOrDefault(i => i.Id == soItem.QuotationItemId.Value)
                        : quotation.Items.FirstOrDefault(i => i.ItemId == soItem.ItemId);
                    if (qItem != null)
                    {
                        // Per ERPNext PR #58603 (commit c755e24731): tracks ordered qty in stock UOM
                        qItem.OrderedQty = Math.Max(0, qItem.OrderedQty - soItem.StockQty);
                    }
                }
                if (quotation.Items.All(i => i.OrderedQty <= 0))
                {
                    quotation.ConvertedToSalesOrderId = null;
                }
                await quotationRepo.UpdateAsync(quotation, autoSave: true);

                // Per ERPNext sales_order.py update_prevdoc_status(): revert Opportunity if no other submitted SOs
                if (quotation.OpportunityId.HasValue)
                {
                    var soQuery = await _repository.GetQueryableAsync();
                    var hasOtherSubmittedSo = soQuery.Any(so =>
                        so.Id != order.Id
                        && so.QuotationId == quotation.Id
                        && so.Status != Core.DocumentStatus.Draft
                        && so.Status != Core.DocumentStatus.Cancelled);

                    if (!hasOtherSubmittedSo)
                    {
                        var oppRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Opportunity, Guid>>();
                        var opp = await oppRepo.FindAsync(quotation.OpportunityId.Value);
                        if (opp != null && opp.Status == CRM.OpportunityStatus.Converted)
                        {
                            opp.RevertToQuotation();
                            await oppRepo.UpdateAsync(opp, autoSave: true);
                        }
                    }
                }
            }
        }

        // Per ERPNext PR #59120 (commit ded6df3614): unlink any Purchase Orders created against this Sales Order
        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
        var poQuery = await poRepo.GetQueryableAsync();
        var linkedPos = poQuery.Where(po => po.InterCompanySalesOrderId == order.Id && po.Status != Core.DocumentStatus.Cancelled).ToList();
        foreach (var linkedPo in linkedPos)
        {
            linkedPo.InterCompanySalesOrderId = null;
            await poRepo.UpdateAsync(linkedPo, autoSave: true);
        }

        // Per ERPNext PR #59120: reset ordered_qty when a cancelled Sales Order is unlinked from its Purchase Orders
        foreach (var item in order.Items)
        {
            item.OrderedQty = 0;
        }

        await _repository.UpdateAsync(order, autoSave: true);
        var cancelDto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(order);
        cancelDto.CustomerName = await ResolveCustomerNameAsync(order.CustomerId);
        return cancelDto;
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<SalesOrderDto> CloseAsync(Guid id)
    {
        var order = await _repository.GetAsync(id);

        // Per ERPNext commit b8154bedb4: closing must not strand reserved stock; user must unreserve deliberately first (like row close).
        var closeReservationManager = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
        if (await closeReservationManager.HasReservedStockAsync(order.Id))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Sales Order {order.OrderNumber} has reserved stock. Unreserve it before closing.");
        }

        order.Close();

        // Trim/close any fully-consumed Stock Reservation Entries on this order
        await closeReservationManager.CancelReservationsForOrderAsync(order.Id);

        // Release remaining reserved stock for undelivered items (short-close)
        // Bundle-aware: release component items for bundles, skip drop-ship items
        var closeBundleService = LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();
        var closeItemIds = order.Items.Select(i => i.ItemId).Distinct();
        var closeBundleIds = await closeBundleService.GetBundleItemIdsAsync(closeItemIds);

        foreach (var item in order.Items)
        {
            if (item.DeliveredBySupplier) continue; // drop-ship: no stock to release
            var pendingQty = item.PendingReservedDeliveryQty;
            if (pendingQty <= 0 || !item.WarehouseId.HasValue) continue;

            // Convert pending qty to stock UOM for Bin release
            var pendingStockQty = pendingQty * item.ConversionFactor;

            if (closeBundleIds.Contains(item.ItemId))
            {
                var components = await closeBundleService.DecomposeAsync(
                    item.ItemId, pendingStockQty, item.UnitPrice);
                foreach (var comp in components)
                {
                    await _binService.UpdateReservedQtyAsync(
                        comp.ComponentItemId, item.WarehouseId.Value, -comp.Qty, order.TenantId);
                }
            }
            else
            {
                await _binService.UpdateReservedQtyAsync(
                    item.ItemId, item.WarehouseId.Value, -pendingStockQty, order.TenantId);
            }
        }

        // Per ERPNext PR #67504 & DO-NOT: closing Sales Order closes linked submitted open Subcontracting Inward Orders
        // (skipping Draft/Completed/Closed/Cancelled so Draft SCIOs cannot throw InvalidStatusTransition).
        var scioRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.SubcontractingInwardOrder, Guid>>();
        var scioQuery = await scioRepo.GetQueryableAsync();
        var linkedScioList = scioQuery
            .Where(s => s.SalesOrderId == id &&
                        s.Status != Purchasing.SubcontractingInwardOrderStatus.Draft &&
                        s.Status != Purchasing.SubcontractingInwardOrderStatus.Cancelled &&
                        s.Status != Purchasing.SubcontractingInwardOrderStatus.Closed &&
                        s.Status != Purchasing.SubcontractingInwardOrderStatus.Completed)
            .ToList();
        foreach (var scio in linkedScioList)
        {
            scio.Close();
            await scioRepo.UpdateAsync(scio);
        }

        // Release Blanket Order allocation for undelivered quantities (PR #54593)
        await ReleaseBlanketOrdersOnCloseAsync(order);

        await _repository.UpdateAsync(order, autoSave: true);
        var closeDto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(order);
        closeDto.CustomerName = await ResolveCustomerNameAsync(order.CustomerId);
        return closeDto;
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<SalesOrderDto> ReopenAsync(Guid id)
    {
        var order = await _repository.GetAsync(id);
        order.Reopen();

        // Credit limit re-check on reopen — per ERPNext SO Status Service: the limit may have
        // been reduced, or other invoices consumed the available credit, since this order was
        // closed. Without this, reopening bypasses the same check SubmitAsync enforces.
        var reopenCreditLimitService = LazyServiceProvider.LazyGetRequiredService<CreditLimitService>();
        var reopenUserRoles = (CurrentUser.Roles ?? Array.Empty<string>()).ToArray();
        var reopenOrderBaseTotal = order.GrandTotal * (order.ExchangeRate > 0 ? order.ExchangeRate : 1m);
        await reopenCreditLimitService.ValidateCreditLimitAsync(
            order.CustomerId, reopenOrderBaseTotal, order.CompanyId, reopenUserRoles, isAtSalesOrder: true);

        // Re-reserve stock for pending delivery items (bundle-aware)
        var reopenBundleService = LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();
        var reopenItemIds = order.Items.Select(i => i.ItemId).Distinct();
        var reopenBundleIds = await reopenBundleService.GetBundleItemIdsAsync(reopenItemIds);

        foreach (var item in order.Items)
        {
            if (item.DeliveredBySupplier) continue; // drop-ship: no stock to reserve
            var pendingQty = item.PendingReservedDeliveryQty;
            if (pendingQty <= 0 || !item.WarehouseId.HasValue) continue;

            // Convert pending qty to stock UOM for Bin reservation
            var pendingStockQty = pendingQty * item.ConversionFactor;

            if (reopenBundleIds.Contains(item.ItemId))
            {
                var components = await reopenBundleService.DecomposeAsync(
                    item.ItemId, pendingStockQty, item.UnitPrice);
                foreach (var comp in components)
                {
                    await _binService.UpdateReservedQtyAsync(
                        comp.ComponentItemId, item.WarehouseId.Value, comp.Qty, order.TenantId);
                }
            }
            else
            {
                await _binService.UpdateReservedQtyAsync(
                    item.ItemId, item.WarehouseId.Value, pendingStockQty, order.TenantId);
            }
        }

        // Re-record Blanket Order allocation for pending delivery quantities (PR #54593)
        await ConsumeBlanketOrdersOnReopenAsync(order);

        await _repository.UpdateAsync(order, autoSave: true);
        var reopenDto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(order);
        reopenDto.CustomerName = await ResolveCustomerNameAsync(order.CustomerId);
        return reopenDto;
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<SalesOrderDto> CloseItemAsync(Guid id, Guid itemId)
    {
        var order = await _repository.GetAsync(id);
        var item = order.Items.FirstOrDefault(i => i.Id == itemId);
        if (item == null)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ItemNotFound);

        // Reserved stock must be released deliberately before a row is closed (per ERPNext PR #57596)
        var sreManager = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
        var hasReserved = await sreManager.HasReservedStockForItemAsync(order.Id, item.Id);
        if (hasReserved)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Item {item.Description} has reserved stock. Unreserve it before closing the row.");
        }

        var pendingQty = item.PendingDeliveryQty;
        var pendingReservedQty = item.PendingReservedDeliveryQty;
        order.CloseItem(itemId);

        // Release reserved stock for closed item
        if (pendingReservedQty > 0 && item.WarehouseId.HasValue && !item.DeliveredBySupplier)
        {
            var pendingReservedStockQty = pendingReservedQty * item.ConversionFactor;
            await _binService.UpdateReservedQtyAsync(
                item.ItemId, item.WarehouseId.Value, -pendingReservedStockQty, order.TenantId);
        }

        // Release Blanket Order allocation for closed item (PR #54593)
        if (item.BlanketOrderId.HasValue && pendingQty > 0)
        {
            var pendingStockQty = pendingQty * item.ConversionFactor;
            var boRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
            var bo = await boRepo.FindAsync(item.BlanketOrderId.Value);
            if (bo != null)
            {
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.UnrecordOrder(pendingStockQty);
                await boRepo.UpdateAsync(bo);
            }
        }

        await _repository.UpdateAsync(order, autoSave: true);
        var dto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(order);
        dto.CustomerName = await ResolveCustomerNameAsync(order.CustomerId);
        return dto;
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<SalesOrderDto> ReopenItemAsync(Guid id, Guid itemId)
    {
        var order = await _repository.GetAsync(id);
        var item = order.Items.FirstOrDefault(i => i.Id == itemId);
        if (item == null)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ItemNotFound);

        order.ReopenItem(itemId);

        // Re-reserve stock for reopened item
        var pendingReservedQty = item.PendingReservedDeliveryQty;
        if (pendingReservedQty > 0 && item.WarehouseId.HasValue && !item.DeliveredBySupplier)
        {
            var pendingReservedStockQty = pendingReservedQty * item.ConversionFactor;
            await _binService.UpdateReservedQtyAsync(
                item.ItemId, item.WarehouseId.Value, pendingReservedStockQty, order.TenantId);
        }

        // Re-record Blanket Order allocation for reopened item (PR #54593)
        if (item.BlanketOrderId.HasValue && item.PendingDeliveryQty > 0)
        {
            var pendingStockQty = item.PendingDeliveryQty * item.ConversionFactor;
            var allowancePct = await SettingProvider.GetAsync(
                MyERP.Settings.MyERPSettings.Selling.BlanketOrderAllowance, 0m);
            var boRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
            var bo = await boRepo.FindAsync(item.BlanketOrderId.Value);
            if (bo != null)
            {
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.RecordOrder(pendingStockQty, allowancePct);
                await boRepo.UpdateAsync(bo);
            }
        }

        await _repository.UpdateAsync(order, autoSave: true);
        var dto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(order);
        dto.CustomerName = await ResolveCustomerNameAsync(order.CustomerId);
        return dto;
    }

    /// <summary>
    /// Copies the drop-ship flag/supplier onto a new SO line. ERPNext validate_drop_ship:
    /// a line delivered by the supplier must name that supplier.
    /// </summary>
    private static void ApplyDropShip(SalesOrderItem line, CreateSalesOrderItemDto input)
    {
        if (!input.DeliveredBySupplier)
            return;
        if (!input.SupplierId.HasValue)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Set Supplier for drop-ship item {input.Description}.");
        line.DeliveredBySupplier = true;
        line.SupplierId = input.SupplierId;
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<SalesOrderDto> UpdateAsync(Guid id, CreateSalesOrderDto input)
    {
        var order = await _repository.GetAsync(id);
        if (order.Status != Core.DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft sales orders can be edited");

        if (input.CompanyId != Guid.Empty && input.CompanyId != order.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("entityCompany", order.CompanyId)
                .WithData("inputCompany", input.CompanyId);
        }

        if (input.Items == null || input.Items.Count == 0)
            throw new Volo.Abp.BusinessException("MyERP:01007")
                .WithData("documentType", "Sales Order");

        var updateItemIds = input.Items.Select(i => i.ItemId).ToArray();
        await _itemValidation.ValidateItemsForTransactionAsync(updateItemIds);
        await _itemValidation.ValidateItemUomsForTransactionAsync(order.CompanyId, input.Items.Select(i => (i.ItemId, (string?)i.Uom)));

        var customerForStatus = await _customerRepository.GetAsync(input.CustomerId);
        var partyValidation = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.PartyValidationService>();
        await partyValidation.ValidatePartyForTransactionAsync("Customer", isDisabled: !customerForStatus.IsActive, isFrozen: customerForStatus.IsFrozen, customerForStatus.Name, input.CompanyId);
        partyValidation.ValidateCustomerNotBlocked(customerForStatus.OnHold, customerForStatus.ReleaseDate, customerForStatus.Name, input.OrderDate);

        await ValidateCompanyBoundariesAsync(input, order.CompanyId);

        var customerChanged = order.CustomerId != input.CustomerId;
        order.OrderDate = input.OrderDate;
        order.DeliveryDate = input.DeliveryDate;
        order.CustomerId = input.CustomerId;
        order.CustomerPoNumber = input.CustomerPoNumber;
        order.ContactPersonId = input.ContactPersonId;
        order.ShippingContactPersonId = input.ShippingContactPersonId;
        order.CurrencyCode = !string.IsNullOrWhiteSpace(input.CurrencyCode)
            ? input.CurrencyCode.Trim().ToUpperInvariant()
            : order.CurrencyCode;
        if (input.ExchangeRate.HasValue && input.ExchangeRate.Value > 0m)
            order.ExchangeRate = input.ExchangeRate.Value;

        // Per ERPNext commit a5cc569789: refresh party default addresses when customer changes on draft update
        if (customerChanged)
        {
            var partyDefaults = LazyServiceProvider.LazyGetService<Core.DomainServices.PartyDefaultsService>();
            if (partyDefaults != null)
            {
                var billingAddress = await partyDefaults.GetPrimaryAddressAsync("Customer", input.CustomerId);
                order.BillingAddressId = billingAddress?.Id;
                var shippingAddress = await partyDefaults.GetShippingAddressAsync("Customer", input.CustomerId);
                order.ShippingAddressId = shippingAddress?.Id;
            }
        }
        var updateTermsResolution = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.TermsResolutionService>();
        var effectiveTermsInput = MyERP.Core.DomainServices.TermsResolutionService.ClearStaleTerms(
            order.TermsAndConditionsId, order.Terms, input.TermsAndConditionsId, input.Terms);
        var (updSellingTermsId, updSellingTerms) = await updateTermsResolution.ResolveSellingTermsAsync(
            order.Status, order.CompanyId, input.TermsAndConditionsId, effectiveTermsInput);
        order.TermsAndConditionsId = updSellingTermsId;
        order.Terms = updSellingTerms;
        order.Notes = input.Notes;
        order.CostCenterId = input.CostCenterId;
        order.ProjectId = input.ProjectId;
        order.PriceListId = input.PriceListId;
        order.QuotationId = input.QuotationId;

        var updateValidation = LazyServiceProvider.LazyGetRequiredService<TransactionValidationService>();
        await updateValidation.ValidatePriceListAsync(order.PriceListId);
        if (order.ProjectId.HasValue)
        {
            await updateValidation.ValidateProjectCustomerAsync(order.ProjectId, order.CustomerId);
        }

        // Replace items
        order.ClearItems();
        var updateSkipDnForService = (await SettingProvider.GetOrNullAsync(MyERPSettings.Selling.SkipDeliveryNoteForServiceItems)) == "true";
        var updateUomService = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.UomConversionService>();
        var updateItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        foreach (var item in input.Items)
        {
            order.AddItem(item.ItemId, item.Description, item.Quantity, item.UnitPrice, item.TaxAmount, item.Uom, item.DeliveryDate, item.QuotationItemId);
            var lastSoItem = order.Items[^1];
            if (item.WarehouseId.HasValue)
                lastSoItem.WarehouseId = item.WarehouseId;
            ApplyDropShip(lastSoItem, item);
            if (item.BlanketOrderId.HasValue)
                lastSoItem.BlanketOrderId = item.BlanketOrderId;

            var itemEntity = await updateItemRepo.FindAsync(item.ItemId);
            if (itemEntity != null)
            {
                lastSoItem.StockUom = itemEntity.Uom;
                if (!string.Equals(lastSoItem.Uom, itemEntity.Uom, StringComparison.OrdinalIgnoreCase))
                {
                    lastSoItem.ConversionFactor = await updateUomService.GetConversionFactorAsync(
                        lastSoItem.ItemId, lastSoItem.Uom, itemEntity.Uom);
                }
                if (updateSkipDnForService && !itemEntity.MaintainStock)
                {
                    lastSoItem.SkipDelivery = true;
                }
            }
        }

        order.ValidateDeliveryDates();

        // Clean up existing delivery schedules when order items are replaced (ERPNext commit 904af45200 / 15dce72d1d)
        var scheduleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<DeliveryScheduleEntry, Guid>>();
        await scheduleRepo.DeleteAsync(e => e.SalesOrderId == id);

        await _repository.UpdateAsync(order, autoSave: true);
        var dto = ObjectMapper.Map<SalesOrder, SalesOrderDto>(order);
        dto.CustomerName = await ResolveCustomerNameAsync(order.CustomerId);
        dto.QuotationOverflowWarnings = await BuildQuotationOverflowWarningsAsync(order, isDraft: true);
        return dto;
    }

    private async Task ValidateCompanyBoundariesAsync(CreateSalesOrderDto input, Guid companyId)
    {
        if (input.CostCenterId.HasValue)
        {
            var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenter, Guid>>();
            var cc = await ccRepo.FindAsync(input.CostCenterId.Value);
            if (cc != null && cc.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("costCenterCompany", cc.CompanyId)
                    .WithData("salesOrderCompany", companyId);
            }
            if (cc?.IsGroup == true)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
            }
        }

        if (input.ProjectId.HasValue)
        {
            var projectRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
            var project = await projectRepo.FindAsync(input.ProjectId.Value);
            if (project != null && project.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("projectCompany", project.CompanyId)
                    .WithData("salesOrderCompany", companyId);
            }
            if (project != null && project.CustomerId.HasValue && project.CustomerId.Value != input.CustomerId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ProjectCustomerMismatch)
                    .WithData("projectName", project.ProjectName)
                    .WithData("customerId", input.CustomerId)
                    .WithData("projectCustomerId", project.CustomerId.Value);
            }
        }

        if (input.QuotationId.HasValue)
        {
            var quotationRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
            var quotation = await quotationRepo.FindAsync(input.QuotationId.Value);
            if (quotation != null && quotation.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("quotationCompany", quotation.CompanyId)
                    .WithData("salesOrderCompany", companyId);
            }
        }

        var warehouseIds = input.Items
            .Where(i => i.WarehouseId.HasValue)
            .Select(i => i.WarehouseId!.Value)
            .Distinct()
            .ToList();
        if (warehouseIds.Count > 0)
        {
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
            var warehouses = await whRepo.GetListAsync(w => warehouseIds.Contains(w.Id));
            var whMismatch = warehouses.FirstOrDefault(w => w.CompanyId != companyId);
            if (whMismatch != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("warehouseCompany", whMismatch.CompanyId)
                    .WithData("salesOrderCompany", companyId);
            }
            // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
            var groupWarehouse = warehouses.FirstOrDefault(w => w.IsGroup);
            if (groupWarehouse != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group warehouse '{groupWarehouse.Name}' cannot be used in stock transactions.");
            }
        }

        var linkedQuotationItemIds = input.Items
            .Where(i => i.QuotationItemId.HasValue)
            .Select(i => i.QuotationItemId!.Value)
            .Distinct()
            .ToList();
        if (linkedQuotationItemIds.Count > 0)
        {
            var quotationRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
            var quotationQuery = await quotationRepo.GetQueryableAsync();
            var crossCompanyQuotation = quotationQuery
                .Where(q => q.Items.Any(i => linkedQuotationItemIds.Contains(i.Id)) && q.CompanyId != companyId)
                .FirstOrDefault();
            if (crossCompanyQuotation != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("quotationCompany", crossCompanyQuotation.CompanyId)
                    .WithData("salesOrderCompany", companyId);
            }
        }

        var linkedBlanketOrderIds = input.Items
            .Where(i => i.BlanketOrderId.HasValue)
            .Select(i => i.BlanketOrderId!.Value)
            .Distinct()
            .ToList();
        if (linkedBlanketOrderIds.Count > 0)
        {
            var boRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
            var blanketOrders = await boRepo.GetListAsync(b => linkedBlanketOrderIds.Contains(b.Id));
            var boMap = blanketOrders.ToDictionary(b => b.Id);
            foreach (var boId in linkedBlanketOrderIds)
            {
                if (!boMap.TryGetValue(boId, out var bo))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Blanket Order {boId} was not found.");
                }

                if (bo.CompanyId != companyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("blanketOrderCompany", bo.CompanyId)
                        .WithData("salesOrderCompany", companyId);
                }

                bo.ValidateOrderItems(
                    input.OrderDate,
                    "Selling",
                    input.CustomerId,
                    input.Items.Where(i => i.BlanketOrderId == bo.Id).Select(i => i.ItemId));
            }
        }

        var itemIds = input.Items.Select(i => i.ItemId).Distinct().ToList();
        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "SalesOrder",
            companyId,
            itemIds: itemIds,
            customerIds: new[] { input.CustomerId },
            warehouseIds: warehouseIds.Count > 0 ? warehouseIds : null);
    }

    /// <summary>
    /// Deducts SO item qty from its linked Blanket Order's allocation (per line, via
    /// BlanketOrderItem.RecordOrder — validated against Qty × (1 + allowance%)).
    /// Allowance comes from MyERP.Selling.BlanketOrderAllowance (company-wide, matches
    /// the setting already surfaced in Selling Settings but never consumed until now).
    /// </summary>
    private async Task ConsumeBlanketOrdersAsync(SalesOrder order)
    {
        var linkedItems = order.Items.Where(i => i.BlanketOrderId.HasValue).ToList();
        if (linkedItems.Count == 0) return;

        var allowancePct = await SettingProvider.GetAsync(
            MyERP.Settings.MyERPSettings.Selling.BlanketOrderAllowance, 0m);
        var boRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();

        foreach (var group in linkedItems.GroupBy(i => i.BlanketOrderId!.Value))
        {
            var bo = await boRepository.FindAsync(group.Key);
            if (bo == null) continue;
            bo.ValidateOrderItems(order.OrderDate, "Selling", order.CustomerId, group.Select(i => i.ItemId));
            foreach (var item in group)
            {
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.RecordOrder(item.StockQty, allowancePct);
            }
            await boRepository.UpdateAsync(bo);
        }
    }

    /// <summary>Reverses ConsumeBlanketOrdersAsync's deduction (called from CancelAsync).</summary>
    private async Task ReleaseBlanketOrdersAsync(SalesOrder order)
    {
        var linkedItems = order.Items.Where(i => i.BlanketOrderId.HasValue).ToList();
        if (linkedItems.Count == 0) return;

        var boRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();

        foreach (var group in linkedItems.GroupBy(i => i.BlanketOrderId!.Value))
        {
            var bo = await boRepository.FindAsync(group.Key);
            if (bo == null) continue;
            foreach (var item in group)
            {
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.UnrecordOrder(item.StockQty);
            }
            await boRepository.UpdateAsync(bo);
        }
    }

    /// <summary>Releases Blanket Order allocation for undelivered quantities when an order is closed (PR #54593).</summary>
    private async Task ReleaseBlanketOrdersOnCloseAsync(SalesOrder order)
    {
        var linkedItems = order.Items.Where(i => i.BlanketOrderId.HasValue && i.PendingDeliveryQty > 0).ToList();
        if (linkedItems.Count == 0) return;

        var boRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
        foreach (var group in linkedItems.GroupBy(i => i.BlanketOrderId!.Value))
        {
            var bo = await boRepository.FindAsync(group.Key);
            if (bo == null) continue;
            foreach (var item in group)
            {
                var pendingStockQty = item.PendingDeliveryQty * item.ConversionFactor;
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.UnrecordOrder(pendingStockQty);
            }
            await boRepository.UpdateAsync(bo);
        }
    }

    /// <summary>Re-records Blanket Order allocation for pending delivery quantities when an order is reopened (PR #54593).</summary>
    private async Task ConsumeBlanketOrdersOnReopenAsync(SalesOrder order)
    {
        var linkedItems = order.Items.Where(i => i.BlanketOrderId.HasValue && i.PendingDeliveryQty > 0).ToList();
        if (linkedItems.Count == 0) return;

        var allowancePct = await SettingProvider.GetAsync(
            MyERP.Settings.MyERPSettings.Selling.BlanketOrderAllowance, 0m);
        var boRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
        foreach (var group in linkedItems.GroupBy(i => i.BlanketOrderId!.Value))
        {
            var bo = await boRepository.FindAsync(group.Key);
            if (bo == null) continue;
            foreach (var item in group)
            {
                var pendingStockQty = item.PendingDeliveryQty * item.ConversionFactor;
                var boItem = bo.Items.FirstOrDefault(i => i.ItemId == item.ItemId);
                boItem?.RecordOrder(pendingStockQty, allowancePct);
            }
            await boRepository.UpdateAsync(bo);
        }
    }

    [Authorize(MyERPPermissions.SalesOrders.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var order = await _repository.GetAsync(id);
        if (order.Status != Core.DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft sales orders can be deleted");

        // Clean up linked delivery schedule entries (ERPNext PR #62058 / commit 904af45200)
        var scheduleRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<DeliveryScheduleEntry, Guid>>();
        await scheduleRepo.DeleteAsync(e => e.SalesOrderId == id);

        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Gets delivery schedule entries for a sales order.
    /// Per ERPNext SO delivery schedule: planned delivery windows with qty tracking.
    /// </summary>
    [Authorize(MyERPPermissions.SalesOrders.Default)]
    public async Task<List<DeliveryScheduleEntryDto>> GetDeliveryScheduleAsync(Guid orderId)
    {
        var scheduleRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<DeliveryScheduleEntry, Guid>>();
        var queryable = await scheduleRepo.GetQueryableAsync();
        var entries = queryable
            .Where(e => e.SalesOrderId == orderId)
            .OrderBy(e => e.ScheduledDate)
            .ToList();

        return entries.Select(e => new DeliveryScheduleEntryDto
        {
            Id = e.Id,
            SalesOrderItemId = e.SalesOrderItemId,
            ScheduledDate = e.ScheduledDate,
            ScheduledQty = e.ScheduledQty,
            DeliveredQty = e.DeliveredQty,
            PendingQty = e.PendingQty,
            IsFullyDelivered = e.IsFullyDelivered,
        }).ToList();
    }

    /// <summary>
    /// Generates delivery schedule entries for a sales order item by splitting qty across dates.
    /// Per ERPNext gotcha #108: SO Delivery Schedule splits by frequency.
    /// </summary>
    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<List<DeliveryScheduleEntryDto>> GenerateDeliveryScheduleAsync(
        Guid orderId, Guid itemId, string frequency)
    {
        var order = await _repository.GetAsync(orderId);
        var item = order.Items.FirstOrDefault(i => i.Id == itemId);
        if (item == null)
            throw new Volo.Abp.BusinessException("MyERP:01007")
                .WithData("detail", "Item not found on this order");

        if (!Enum.TryParse<MyERP.Sales.DomainServices.DeliveryFrequency>(frequency, true, out var freq))
            freq = MyERP.Sales.DomainServices.DeliveryFrequency.Monthly;

        var scheduleRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<DeliveryScheduleEntry, Guid>>();

        // Delete existing schedule entries for this item first (ERPNext commit 904af45200 / 15dce72d1d)
        await scheduleRepo.DeleteAsync(e => e.SalesOrderId == orderId && e.SalesOrderItemId == itemId);

        var scheduleService = LazyServiceProvider
            .LazyGetRequiredService<DeliveryScheduleService>();
        var entries = scheduleService.GenerateSchedule(
            orderId, itemId, item.Quantity,
            order.OrderDate, order.DeliveryDate ?? order.OrderDate.AddMonths(3),
            freq);

        foreach (var entry in entries)
            await scheduleRepo.InsertAsync(entry);

        return entries.Select(e => new DeliveryScheduleEntryDto
        {
            Id = e.Id,
            SalesOrderItemId = e.SalesOrderItemId,
            ScheduledDate = e.ScheduledDate,
            ScheduledQty = e.ScheduledQty,
            DeliveredQty = e.DeliveredQty,
            PendingQty = e.PendingQty,
            IsFullyDelivered = e.IsFullyDelivered,
        }).ToList();
    }

    /// <summary>
    /// Returns all payment entries linked to this sales order (advance payments).
    /// Per ERPNext: PE with AgainstOrderType=SalesOrder and matching AgainstOrderId.
    /// </summary>
    public async Task<List<OrderPaymentDto>> GetOrderPaymentsAsync(Guid orderId)
    {
        var peRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<Accounting.Entities.PaymentEntry, Guid>>();
        var queryable = await peRepo.GetQueryableAsync();
        var payments = queryable
            .Where(pe => pe.AgainstOrderType == "SalesOrder" && pe.AgainstOrderId == orderId)
            .OrderByDescending(pe => pe.PostingDate)
            .ToList();

        return payments.Select(pe => new OrderPaymentDto
        {
            PaymentEntryId = pe.Id,
            PaymentNumber = pe.PaymentNumber ?? pe.Id.ToString()[..8],
            PostingDate = pe.PostingDate,
            PaidAmount = pe.PaidAmount,
            PaymentType = pe.PaymentType.ToString(),
            ReferenceNumber = pe.ReferenceNumber,
            Status = pe.Status.ToString(),
        }).ToList();
    }

    /// <summary>
    /// Updates qty/rate on submitted SO items (post-submit editing per ERPNext update_child_qty_rate).
    /// Guards: qty cannot go below DeliveredQty, rate cannot go below billed amount per unit.
    /// Adjusts Bin.ReservedQty for qty changes in stock UOM.
    /// </summary>
    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<UpdateOrderItemsResultDto> UpdateItemsAsync(Guid id, UpdateOrderItemsDto input)
    {
        var so = await _repository.GetAsync(id);

        // Per ERPNext PR #59832: reject Draft, Cancelled, Closed, and OnHold orders
        _childItemUpdateService.ValidateOrderStatusForItemUpdate(so.Status, "Sales Order", so.OrderNumber);

        // Per ERPNext PR #69227: reject any item row IDs that do not belong to this order
        var itemsToUpdate = input.Items ?? new List<UpdateOrderItemDto>();
        var requestedRowIds = itemsToUpdate
            .Select(i => i.ItemId)
            .Concat(input.RemovedItemIds ?? Enumerable.Empty<Guid>());
        _childItemUpdateService.ValidateRowsBelongToParent(so.Items.Select(i => i.Id), requestedRowIds, "Sales Order", so.OrderNumber);

        var previousGrandTotal = so.GrandTotal;
        var warnings = new List<string>();
        var updatedCount = 0;
        var quotationItemDeltas = new List<(Guid? QuotationItemId, Guid ItemId, decimal DeltaStockQty)>();

        // Check for issued Proforma Invoices on deleted items (PR #59401 / commit 3e5da36b59)
        if (input.RemovedItemIds != null && input.RemovedItemIds.Count > 0)
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ProformaInvoice, Guid>>();
            var piItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ProformaInvoiceItem, Guid>>();

            var piQuery = await piRepo.GetQueryableAsync();
            var piItemQuery = await piItemRepo.GetQueryableAsync();

            var issuedProformedSoItemIds = (from pi in piQuery
                                           join item in piItemQuery on pi.Id equals item.ProformaInvoiceId
                                           where pi.Status == ProformaInvoiceStatus.Issued
                                                 && input.RemovedItemIds.Contains(item.SalesOrderItemId)
                                           select item.SalesOrderItemId).Distinct().ToList();

            if (issuedProformedSoItemIds.Count > 0)
            {
                var blockedSoItem = so.Items.FirstOrDefault(i => issuedProformedSoItemIds.Contains(i.Id));
                var itemName = blockedSoItem?.Description ?? "item";
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot delete item '{itemName}' which has an issued Proforma Invoice.");
            }
        }

        // Per ERPNext PR #61634: check active Stock Reservation Entries for this order
        var sreRepoForUpdate = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.StockReservationEntry, Guid>>();
        var reservedByDetailId = new Dictionary<Guid, decimal>();
        if (sreRepoForUpdate != null)
        {
            var sreList = (await sreRepoForUpdate.GetQueryableAsync())
                .Where(r => r.VoucherId == so.Id && r.Status == Core.DocumentStatus.Submitted && r.VoucherDetailId.HasValue)
                .ToList();
            reservedByDetailId = sreList
                .GroupBy(r => r.VoucherDetailId!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(r => r.AvailableQty));
        }

        // Per ERPNext commits 14a3847119, 01c271e467, 11bdd53d53:
        // Block deleting a Sales Order row if it (or any packed item from a Product Bundle row) is ordered on a non-cancelled Purchase Order.
        var linkedPoBySoRowId = new Dictionary<Guid, string>();
        if (input.RemovedItemIds != null && input.RemovedItemIds.Count > 0)
        {
            var removedSet = input.RemovedItemIds.ToHashSet();
            var poRepoForDelete = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
            if (poRepoForDelete != null)
            {
                var poQuery = await poRepoForDelete.WithDetailsAsync(p => p.Items);
                if (poQuery == null)
                {
                    poQuery = await poRepoForDelete.GetQueryableAsync();
                }

                if (poQuery != null)
                {
                    var linkedPos = poQuery
                        .Where(p => p.Status != Core.DocumentStatus.Cancelled
                            && (p.InterCompanySalesOrderId == so.Id
                                || p.Items.Any(pi => pi.SalesOrderId == so.Id
                                    || (pi.SalesOrderItemId.HasValue && removedSet.Contains(pi.SalesOrderItemId.Value)))))
                        .ToList();

                    if (linkedPos.Count > 0)
                    {
                        var bundleService = LazyServiceProvider.LazyGetService<DomainServices.ProductBundleDecompositionService>();
                        var bundleComponentsByRowId = new Dictionary<Guid, HashSet<Guid>>();
                        foreach (var candidateRow in so.Items.Where(i => removedSet.Contains(i.Id)))
                        {
                            if (bundleService != null && (candidateRow.ProductBundleId.HasValue || await bundleService.IsBundleItemAsync(candidateRow.ItemId)))
                            {
                                var comps = await bundleService.DecomposeAsync(
                                    candidateRow.ItemId, candidateRow.Quantity, candidateRow.UnitPrice,
                                    candidateRow.WarehouseId, candidateRow.Id, productBundleId: candidateRow.ProductBundleId);
                                if (comps != null && comps.Count > 0)
                                {
                                    bundleComponentsByRowId[candidateRow.Id] = comps.Select(c => c.ComponentItemId).ToHashSet();
                                }
                            }
                        }

                        foreach (var candidateRow in so.Items.Where(i => removedSet.Contains(i.Id)))
                        {
                            bundleComponentsByRowId.TryGetValue(candidateRow.Id, out var packedComponentIds);
                            var matchingPo = linkedPos.FirstOrDefault(p =>
                                p.Items.Any(pi =>
                                    pi.SalesOrderItemId == candidateRow.Id
                                    || ((pi.SalesOrderId == so.Id || p.InterCompanySalesOrderId == so.Id)
                                        && (pi.ItemId == candidateRow.ItemId
                                            || (packedComponentIds != null && packedComponentIds.Contains(pi.ItemId))))));

                            if (matchingPo != null)
                            {
                                linkedPoBySoRowId[candidateRow.Id] = matchingPo.OrderNumber;
                            }
                        }
                    }
                }
            }
        }

        foreach (var removeId in input.RemovedItemIds ?? Enumerable.Empty<Guid>())
        {
            var soItemToRemove = so.Items.FirstOrDefault(i => i.Id == removeId);
            if (soItemToRemove == null)
            {
                warnings.Add($"Item row {removeId} not found on this order — skipped.");
                continue;
            }

            var hasReservedStock = reservedByDetailId.GetValueOrDefault(soItemToRemove.Id) > 0;
            linkedPoBySoRowId.TryGetValue(soItemToRemove.Id, out var linkedPoNumber);
            _childItemUpdateService.ValidateSalesOrderItemDeletion(soItemToRemove, hasReservedStock, linkedPoNumber);

            if (soItemToRemove.WarehouseId.HasValue && !soItemToRemove.DeliveredBySupplier)
            {
                var pendingReservedStock = soItemToRemove.PendingReservedDeliveryQty * soItemToRemove.ConversionFactor;
                if (pendingReservedStock > 0m)
                {
                    await _binService.UpdateReservedQtyAsync(
                        soItemToRemove.ItemId, soItemToRemove.WarehouseId.Value, -pendingReservedStock, so.TenantId);
                }
            }

            // Per ERPNext PR #61618: release Blanket Order allocation when an open row is deleted via Update Items
            if (soItemToRemove.BlanketOrderId.HasValue && !soItemToRemove.IsClosed)
            {
                var boRepoForRemove = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
                var bo = await boRepoForRemove.FindAsync(soItemToRemove.BlanketOrderId.Value);
                var boItem = bo?.Items.FirstOrDefault(i => i.ItemId == soItemToRemove.ItemId);
                if (boItem != null)
                {
                    boItem.UnrecordOrder(soItemToRemove.StockQty);
                    await boRepoForRemove.UpdateAsync(bo!);
                }
            }

            quotationItemDeltas.Add((soItemToRemove.QuotationItemId, soItemToRemove.ItemId, -soItemToRemove.StockQty));
            so.RemoveItem(removeId);
        }

        foreach (var update in itemsToUpdate)
        {
            var soItem = so.Items.FirstOrDefault(i => i.Id == update.ItemId);
            if (soItem == null)
            {
                warnings.Add($"Item {update.ItemId} not found on this order — skipped.");
                continue;
            }

            _childItemUpdateService.ValidateSalesOrderItemUpdate(soItem, update.Quantity, update.UnitPrice);

            var reservedStockQty = reservedByDetailId.GetValueOrDefault(soItem.Id);

            // Per ERPNext PR #59832 & PR #61634: cannot change UOM or conversion factor once item is partially/fully delivered or has reserved stock
            _childItemUpdateService.ValidateUomUnchangedAfterFulfilment(
                soItem.Description,
                soItem.DeliveredQty,
                soItem.Uom,
                update.Uom,
                soItem.ConversionFactor,
                update.ConversionFactor,
                reservedStockQty > 0);

            var newConversionFactor = update.ConversionFactor.HasValue && update.ConversionFactor.Value > 0
                ? update.ConversionFactor.Value
                : soItem.ConversionFactor;

            // Guard: cannot reduce qty below already delivered (or delivered + reserved) in stock UOM (per ERPNext PR #58603 & PR #61634)
            var newStockQty = update.Quantity * newConversionFactor;
            var deliveredStockQty = soItem.DeliveredQty * soItem.ConversionFactor;
            if (newStockQty < deliveredStockQty)
                throw new BusinessException("MyERP:03024")
                    .WithData("itemId", soItem.ItemId)
                    .WithData("deliveredQty", soItem.DeliveredQty)
                    .WithData("requestedQty", update.Quantity)
                    .WithData("detail", "Cannot set quantity less than delivered quantity");

            _childItemUpdateService.ValidateSalesOrderItemStockQty(soItem, update.Quantity, newConversionFactor, reservedStockQty);

            // Guard: cannot reduce rate below billed amount per unit
            if (soItem.BilledQty > 0 && update.UnitPrice < soItem.UnitPrice)
            {
                var minRate = soItem.BilledQty > 0 ? (soItem.BilledQty * soItem.UnitPrice) / soItem.BilledQty : 0;
                if (update.UnitPrice < minRate && update.UnitPrice != 0)
                    throw new BusinessException("MyERP:03025")
                        .WithData("itemId", soItem.ItemId)
                        .WithData("billedRate", minRate)
                        .WithData("requestedRate", update.UnitPrice);
            }

            var oldStockQty = soItem.StockQty;
            var oldPendingReservedStock = soItem.PendingReservedDeliveryQty * soItem.ConversionFactor;

            soItem.Quantity = update.Quantity;
            if (!string.IsNullOrWhiteSpace(update.Uom))
                soItem.Uom = update.Uom;
            soItem.ConversionFactor = newConversionFactor;
            soItem.UnitPrice = update.UnitPrice;
            if (update.DeliveryDate.HasValue)
                soItem.DeliveryDate = update.DeliveryDate;
            if (update.WarehouseId.HasValue)
                soItem.WarehouseId = update.WarehouseId;

            // Adjust Bin.ReservedQty for net reserved qty changes (delta in stock UOM)
            var qtyDelta = soItem.StockQty - oldStockQty;
            var newPendingReservedStock = soItem.PendingReservedDeliveryQty * soItem.ConversionFactor;
            var reservedQtyDelta = newPendingReservedStock - oldPendingReservedStock;
            if (qtyDelta != 0)
            {
                quotationItemDeltas.Add((soItem.QuotationItemId, soItem.ItemId, qtyDelta));
            }
            if (reservedQtyDelta != 0 && soItem.WarehouseId.HasValue && !soItem.DeliveredBySupplier)
            {
                await _binService.UpdateReservedQtyAsync(
                    soItem.ItemId, soItem.WarehouseId.Value, reservedQtyDelta, so.TenantId);
            }

            // Per ERPNext PR #61618: adjust linked Blanket Order allocation on Update Items
            if (qtyDelta != 0 && soItem.BlanketOrderId.HasValue && !soItem.IsClosed)
            {
                var boRepoForUpdate = LazyServiceProvider.LazyGetRequiredService<IRepository<BlanketOrder, Guid>>();
                var bo = await boRepoForUpdate.FindAsync(soItem.BlanketOrderId.Value);
                var boItem = bo?.Items.FirstOrDefault(i => i.ItemId == soItem.ItemId);
                if (boItem != null)
                {
                    if (qtyDelta > 0)
                    {
                        var updateAllowancePct = await SettingProvider.GetAsync(
                            MyERP.Settings.MyERPSettings.Selling.BlanketOrderAllowance, 0m);
                        boItem.RecordOrder(qtyDelta, updateAllowancePct);
                    }
                    else
                    {
                        boItem.UnrecordOrder(-qtyDelta);
                    }
                    await boRepoForUpdate.UpdateAsync(bo!);
                }
            }

            updatedCount++;
        }

        so.RecalculateTotals();
        // Per ERPNext PR #71649: refresh billing status and fulfillment status when Update Items changes per_billed
        so.UpdateBillingPercentage();

        // Per ERPNext PR #62623 / commit 532b212fde: refresh quotation ordered_qty on Sales Order Update Items
        if (so.QuotationId.HasValue || quotationItemDeltas.Any(d => d.QuotationItemId.HasValue))
        {
            var quotationRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
            var quotationsToUpdate = new HashSet<Guid>();
            if (so.QuotationId.HasValue)
                quotationsToUpdate.Add(so.QuotationId.Value);

            var explicitQItemIds = quotationItemDeltas.Where(d => d.QuotationItemId.HasValue)
                .Select(d => d.QuotationItemId!.Value).ToList();
            if (explicitQItemIds.Count > 0)
            {
                var qQuery = await quotationRepo.GetQueryableAsync();
                var parents = qQuery.Where(q => q.Items.Any(i => explicitQItemIds.Contains(i.Id)))
                    .Select(q => q.Id).ToList();
                foreach (var pid in parents)
                    quotationsToUpdate.Add(pid);
            }

            foreach (var qId in quotationsToUpdate)
            {
                var quotation = await quotationRepo.FindAsync(qId);
                if (quotation == null) continue;

                var quotationChanged = false;
                foreach (var delta in quotationItemDeltas)
                {
                    var qItem = delta.QuotationItemId.HasValue
                        ? quotation.Items.FirstOrDefault(i => i.Id == delta.QuotationItemId.Value)
                        : (so.QuotationId == quotation.Id ? quotation.Items.FirstOrDefault(i => i.ItemId == delta.ItemId) : null);

                    if (qItem != null && delta.DeltaStockQty != 0)
                    {
                        qItem.OrderedQty = Math.Max(0, qItem.OrderedQty + delta.DeltaStockQty);
                        quotationChanged = true;
                    }
                }

                if (quotationChanged || so.QuotationId == quotation.Id)
                {
                    if (quotation.Items.All(i => i.OrderedQty <= 0))
                    {
                        quotation.ConvertedToSalesOrderId = null;
                    }
                    else
                    {
                        quotation.ConvertedToSalesOrderId = so.Id;
                    }

                    await quotationRepo.UpdateAsync(quotation, autoSave: true);

                    // Revert Opportunity if no other submitted SOs exist and quotation has 0 ordered
                    if (quotation.OpportunityId.HasValue && quotation.Items.All(i => i.OrderedQty <= 0))
                    {
                        var soQuery = await _repository.GetQueryableAsync();
                        var hasOtherSubmittedSo = soQuery.Any(s =>
                            s.Id != so.Id
                            && s.QuotationId == quotation.Id
                            && s.Status != Core.DocumentStatus.Draft
                            && s.Status != Core.DocumentStatus.Cancelled);

                        if (!hasOtherSubmittedSo)
                        {
                            var oppRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CRM.Entities.Opportunity, Guid>>();
                            var opp = await oppRepo.FindAsync(quotation.OpportunityId.Value);
                            if (opp != null && opp.Status == CRM.OpportunityStatus.Converted)
                            {
                                opp.RevertToQuotation();
                                await oppRepo.UpdateAsync(opp, autoSave: true);
                            }
                        }
                    }
                }
            }

            // Per ERPNext PR #70296: warn when updated submitted SO pushes cumulative ordered stock qty above quoted qty
            if (quotationItemDeltas.Any(d => d.DeltaStockQty != 0))
            {
                var overflowWarnings = await BuildQuotationOverflowWarningsAsync(so, isDraft: false);
                warnings.AddRange(overflowWarnings);
            }
        }

        // Per ERPNext PR #61904 / commit 67ebd725eb: validate Party Specific Item rules after updating items
        var companyRestrictionForUpdate = LazyServiceProvider.LazyGetService<Core.DomainServices.CompanyRestrictionValidationService>();
        if (companyRestrictionForUpdate != null && so.Items.Count > 0)
        {
            await companyRestrictionForUpdate.ValidateTransactionCompanyAsync(
                "SalesOrder", so.CompanyId,
                itemIds: so.Items.Select(i => i.ItemId).Distinct().ToList(),
                customerIds: new[] { so.CustomerId });
        }

        await _repository.UpdateAsync(so, autoSave: true);

        var activityLogRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "SalesOrder", so.Id, "ItemsUpdated",
            so.CompanyId, so.OrderNumber, so.Status.ToString(), so.Status.ToString(),
            CurrentUser.Id, $"Updated {updatedCount} items, removed {input.RemovedItemIds?.Count ?? 0}. Grand total: {previousGrandTotal} → {so.GrandTotal}",
            so.TenantId));

        return new UpdateOrderItemsResultDto
        {
            ItemsUpdated = updatedCount,
            NewGrandTotal = so.GrandTotal,
            PreviousGrandTotal = previousGrandTotal,
            Warnings = warnings,
        };
    }

    public async Task<SalesOrderTrackingBoardDto> GetTrackingBoardAsync(Guid companyId)
    {
        var queryable = await _repository.GetQueryableAsync();
        var orders = await AsyncExecuter.ToListAsync(
            queryable
                .Where(o => o.CompanyId == companyId
                    && o.Status != Core.DocumentStatus.Draft
                    && o.Status != Core.DocumentStatus.Cancelled)
                .OrderByDescending(o => o.OrderDate)
                .Take(200));

        var customerIds = orders.Select(o => o.CustomerId).Distinct().ToList();
        var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var customerQueryable = await customerRepo.GetQueryableAsync();
        var customerNames = (await AsyncExecuter.ToListAsync(
            customerQueryable.Where(c => customerIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Name })))
            .ToDictionary(c => c.Id, c => c.Name);

        var result = new SalesOrderTrackingBoardDto();

        foreach (var order in orders)
        {
            var perDelivered = order.Items.Count > 0
                ? order.Items.Min(i => i.Quantity > 0 ? (i.DeliveredQty / i.Quantity) * 100m : 100m)
                : 0m;
            var perBilled = order.Items.Count > 0
                ? order.Items.Min(i => i.Quantity > 0 ? (i.BilledQty / i.Quantity) * 100m : 100m)
                : 0m;

            var stage = perDelivered >= 100m && perBilled >= 100m ? TrackingBoardStage.Completed
                : perDelivered >= 100m ? TrackingBoardStage.FullyDelivered
                : perDelivered > 0m ? TrackingBoardStage.PartiallyDelivered
                : TrackingBoardStage.Ordered;

            var effectiveDate = order.DeliveryDate ?? order.OrderDate.AddDays(14);
            var isOverdue = stage != TrackingBoardStage.Completed
                && stage != TrackingBoardStage.FullyDelivered
                && effectiveDate < DateTime.UtcNow.Date;
            var daysOverdue = isOverdue ? (int)(DateTime.UtcNow.Date - effectiveDate).TotalDays : 0;

            var card = new SalesOrderTrackingBoardCardDto
            {
                OrderId = order.Id,
                OrderNumber = order.OrderNumber ?? order.Id.ToString()[..8],
                CustomerName = customerNames.GetValueOrDefault(order.CustomerId) ?? "—",
                GrandTotal = order.GrandTotal,
                ItemCount = order.Items.Count,
                PerDelivered = Math.Round(perDelivered, 1),
                PerBilled = Math.Round(perBilled, 1),
                Stage = stage,
                OrderDate = order.OrderDate,
                ExpectedDeliveryDate = effectiveDate,
                IsOverdue = isOverdue,
                DaysOverdue = daysOverdue,
            };

            switch (stage)
            {
                case TrackingBoardStage.Ordered:
                    result.Ordered.Add(card);
                    break;
                case TrackingBoardStage.PartiallyDelivered:
                    result.PartiallyDelivered.Add(card);
                    break;
                case TrackingBoardStage.FullyDelivered:
                    result.FullyDelivered.Add(card);
                    break;
                case TrackingBoardStage.Completed:
                    result.Completed.Add(card);
                    break;
            }

            if (isOverdue) result.OverdueCount++;
            result.TotalValue += order.GrandTotal;
        }

        result.TotalOrders = orders.Count;
        return result;
    }

    public async Task<List<SalesOrderDto>> GetBillableSalesOrdersAsync(Guid? customerId = null, Guid? companyId = null, Guid? itemId = null)
    {
        var query = await _repository.GetQueryableAsync();
        query = query.Where(o => o.Status != Core.DocumentStatus.Draft
                              && o.Status != Core.DocumentStatus.Cancelled
                              && o.Status != Core.DocumentStatus.Closed);

        if (customerId.HasValue)
        {
            query = query.Where(o => o.CustomerId == customerId.Value);
        }

        if (companyId.HasValue)
        {
            query = query.Where(o => o.CompanyId == companyId.Value);
        }

        if (itemId.HasValue)
        {
            query = query.Where(o => o.Items.Any(i => i.ItemId == itemId.Value));
        }

        // Per ERPNext PR #59010 / commit 5dfd21cce6: list billable sales orders oldest first
        var orders = query.OrderBy(o => o.OrderDate).ThenBy(o => o.CreationTime).ToList();
        if (orders.Count == 0)
        {
            return new List<SalesOrderDto>();
        }

        var allItemIds = orders.SelectMany(o => o.Items).Select(i => i.ItemId).Distinct().ToList();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        var itemQuery = await itemRepo.GetQueryableAsync();
        var itemAllowances = itemQuery.Where(i => allItemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.OverBillingAllowance })
            .ToDictionary(i => i.Id, i => i.OverBillingAllowance);

        var accountsSettingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.AccountsSettings, Guid>>();
        var accountsSettings = await accountsSettingsRepo.FirstOrDefaultAsync();
        var globalAllowance = accountsSettings?.OverBillingAllowance ?? 0m;

        var billableOrders = orders
            .Where(o => SalesOrderManager.HasPotentiallyBillableItems(o, itemAllowances, globalAllowance, itemId))
            .Select(ObjectMapper.Map<SalesOrder, SalesOrderDto>)
            .ToList();

        foreach (var dto in billableOrders)
        {
            dto.CustomerName = await ResolveCustomerNameAsync(dto.CustomerId);
        }

        return billableOrders;
    }

    /// <summary>
    /// Computes non-blocking overflow warnings when a Sales Order's linked rows push cumulative
    /// ordered stock quantity past the linked Quotation item's stock quantity (ERPNext PR #70296).
    /// Draft orders include their own stock qty on top of already-submitted ordered qty; submitted
    /// orders already contribute to <see cref="QuotationItem.OrderedQty"/>.
    /// </summary>
    private async Task<List<string>> BuildQuotationOverflowWarningsAsync(SalesOrder order, bool isDraft)
    {
        var warnings = new List<string>();
        if (!order.QuotationId.HasValue && !order.Items.Any(i => i.QuotationItemId.HasValue))
        {
            return warnings;
        }

        try
        {
            var quotationRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>();
            var quotationsById = new Dictionary<Guid, Quotation>();

            if (order.QuotationId.HasValue)
            {
                var primary = await quotationRepo.FindAsync(order.QuotationId.Value);
                if (primary != null)
                {
                    quotationsById[primary.Id] = primary;
                }
            }

            var explicitQItemIds = order.Items
                .Where(i => i.QuotationItemId.HasValue)
                .Select(i => i.QuotationItemId!.Value)
                .Distinct()
                .ToList();

            var knownQItemIds = quotationsById.Values
                .SelectMany(q => q.Items)
                .Select(i => i.Id)
                .ToHashSet();

            var missingQItemIds = explicitQItemIds.Where(id => !knownQItemIds.Contains(id)).ToList();
            if (missingQItemIds.Count > 0)
            {
                var qQuery = await quotationRepo.GetQueryableAsync();
                var extraQuotations = qQuery
                    .Where(q => q.Items.Any(i => missingQItemIds.Contains(i.Id)))
                    .ToList();
                foreach (var q in extraQuotations)
                {
                    quotationsById[q.Id] = q;
                }
            }

            if (quotationsById.Count == 0)
            {
                return warnings;
            }

            var qItemLookup = new Dictionary<Guid, (Quotation Quotation, QuotationItem Item)>();
            foreach (var q in quotationsById.Values)
            {
                foreach (var qi in q.Items)
                {
                    qItemLookup[qi.Id] = (q, qi);
                }
            }

            Quotation? primaryQuotation = order.QuotationId.HasValue && quotationsById.TryGetValue(order.QuotationId.Value, out var pq)
                ? pq
                : null;

            var rowsByTarget = new Dictionary<Guid, (Quotation Quotation, QuotationItem Target, List<(int Idx, SalesOrderItem Row)> Rows)>();
            for (var i = 0; i < order.Items.Count; i++)
            {
                var row = order.Items[i];
                var idx = i + 1;
                (Quotation Quotation, QuotationItem Item)? match = null;

                if (row.QuotationItemId.HasValue && qItemLookup.TryGetValue(row.QuotationItemId.Value, out var explicitMatch))
                {
                    match = explicitMatch;
                }
                else if (primaryQuotation != null)
                {
                    var fallbackItem = primaryQuotation.Items.FirstOrDefault(qi => qi.ItemId == row.ItemId);
                    if (fallbackItem != null)
                    {
                        match = (primaryQuotation, fallbackItem);
                    }
                }

                if (!match.HasValue) continue;

                var targetId = match.Value.Item.Id;
                if (!rowsByTarget.TryGetValue(targetId, out var entry))
                {
                    entry = (match.Value.Quotation, match.Value.Item, new List<(int Idx, SalesOrderItem Row)>());
                    rowsByTarget[targetId] = entry;
                }
                entry.Rows.Add((idx, row));
            }

            foreach (var entry in rowsByTarget.Values.OrderBy(e => e.Rows[0].Idx))
            {
                var orderedQty = entry.Target.OrderedQty;
                if (isDraft)
                {
                    orderedQty += entry.Rows.Sum(r => r.Row.StockQty);
                }

                var overQty = Math.Round(orderedQty - entry.Target.StockQty, 4, MidpointRounding.AwayFromZero);
                if (overQty > 0m)
                {
                    var first = entry.Rows[0];
                    var uom = !string.IsNullOrWhiteSpace(first.Row.StockUom) ? first.Row.StockUom : first.Row.Uom;
                    warnings.Add(
                        $"Row #{first.Idx}: Item {first.Row.Description} exceeds the quantity in Quotation {entry.Quotation.QuotationNumber} by {overQty:0.####} {uom}, counting all documents made against it.");
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Quotation overflow warning check failed for SO {Id}", order.Id);
        }

        return warnings;
    }

    private static async Task<decimal> ComputeOrderNetWeightAsync(
        SalesOrder order,
        IRepository<MyERP.Inventory.Entities.Item, Guid> itemRepo)
    {
        decimal netWeight = 0m;
        foreach (var soItem in order.Items)
        {
            var itemEntity = await itemRepo.FindAsync(soItem.ItemId);
            netWeight += soItem.Quantity * (itemEntity?.WeightPerUnit ?? 0m);
        }
        return netWeight;
    }
}

public class SalesOrderTrackingBoardDto
{
    public List<SalesOrderTrackingBoardCardDto> Ordered { get; set; } = new();
    public List<SalesOrderTrackingBoardCardDto> PartiallyDelivered { get; set; } = new();
    public List<SalesOrderTrackingBoardCardDto> FullyDelivered { get; set; } = new();
    public List<SalesOrderTrackingBoardCardDto> Completed { get; set; } = new();
    public int TotalOrders { get; set; }
    public int OverdueCount { get; set; }
    public decimal TotalValue { get; set; }
}

public class SalesOrderTrackingBoardCardDto
{
    public Guid OrderId { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public decimal GrandTotal { get; set; }
    public int ItemCount { get; set; }
    public decimal PerDelivered { get; set; }
    public decimal PerBilled { get; set; }
    public TrackingBoardStage Stage { get; set; }
    public DateTime OrderDate { get; set; }
    public DateTime ExpectedDeliveryDate { get; set; }
    public bool IsOverdue { get; set; }
    public int DaysOverdue { get; set; }
}

public enum TrackingBoardStage
{
    Ordered = 0,
    PartiallyDelivered = 1,
    FullyDelivered = 2,
    Completed = 3,
}
