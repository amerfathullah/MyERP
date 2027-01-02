using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Inventory.DomainServices;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Settings;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Purchasing;

/// <summary>
/// Application service for Subcontracting Inward Order management.
/// Per DO-NOT: "Allow SO item updates when Subcontracting Inward Order exists (must cancel SCIO first)"
/// Per DO-NOT: "Close Sales Order without cascading status to linked Subcontracting Inward Orders"
/// </summary>
[Authorize(MyERPPermissions.PurchaseOrders.Default)]
public class SubcontractingInwardOrderAppService : ApplicationService, ISubcontractingInwardOrderAppService
{
    private readonly IRepository<SubcontractingInwardOrder, Guid> _repository;
    private readonly IRepository<Core.Entities.DocumentSeries, Guid> _seriesRepository;
    private readonly StockValuationService _stockValuationService;
    private readonly BinService _binService;

    public SubcontractingInwardOrderAppService(
        IRepository<SubcontractingInwardOrder, Guid> repository,
        IRepository<Core.Entities.DocumentSeries, Guid> seriesRepository,
        StockValuationService stockValuationService,
        BinService binService)
    {
        _repository = repository;
        _seriesRepository = seriesRepository;
        _stockValuationService = stockValuationService;
        _binService = binService;
    }

    public async Task<PagedResultDto<SubcontractingInwardOrderDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
            query = query.Where(x => x.OrderNumber.Contains(input.Filter));
        if (!string.IsNullOrWhiteSpace(input.Status) &&
            Enum.TryParse<SubcontractingInwardOrderStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        var count = query.Count();
        var items = query.OrderByDescending(x => x.OrderDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<SubcontractingInwardOrderDto>(count, items.Select(ObjectMapper.Map<SubcontractingInwardOrder, SubcontractingInwardOrderDto>).ToList());
    }

    public async Task<SubcontractingInwardOrderDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return ObjectMapper.Map<SubcontractingInwardOrder, SubcontractingInwardOrderDto>(entity);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<SubcontractingInwardOrderDto> CreateAsync(CreateSubcontractingInwardOrderDto input)
    {
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));
        Check.NotDefaultOrNull<Guid>(input.SupplierId, nameof(input.SupplierId));
        if (input.Items == null || input.Items.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
        var supplier = await supplierRepo.GetAsync(input.SupplierId);
        if (supplier.RepresentsCompanyId == input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PartyCannotRepresentOwnCompany);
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
                        .WithData("orderCompany", input.CompanyId);
                }

                // Per ERPNext commits 9ec94b2ae2, a736bb99fc & c3b83d3d20: refuse closed SO rows and duplicate SO item links
                var claimedSoItemIds = new HashSet<Guid>();
                for (var i = 0; i < input.Items.Count; i++)
                {
                    var row = input.Items[i];
                    var matchingSoItems = so.Items.Where(si => si.ItemId == row.ItemId).ToList();
                    var soItem = matchingSoItems.FirstOrDefault(si => !si.IsClosed && !claimedSoItemIds.Contains(si.Id))
                        ?? matchingSoItems.FirstOrDefault(si => !claimedSoItemIds.Contains(si.Id))
                        ?? matchingSoItems.FirstOrDefault();
                    if (soItem != null && soItem.IsClosed)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("salesOrderId", so.Id)
                            .WithData("itemId", row.ItemId)
                            .WithData("detail", $"Row {i + 1}: Cannot create Subcontracting Inward Order against closed Sales Order Item '{soItem.Description}'.");
                    }
                    var claimKey = soItem?.Id ?? row.ItemId;
                    if (!claimedSoItemIds.Add(claimKey))
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("salesOrderId", so.Id)
                            .WithData("itemId", row.ItemId)
                            .WithData("detail", $"Row {i + 1}: Item '{soItem?.Description ?? row.ItemId.ToString()}' is linked to the same Sales Order Item row as an earlier row.");
                    }
                }
            }
        }

        if (input.SubcontractingOrderId.HasValue)
        {
            var scoRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SubcontractingOrder, Guid>>();
            var sco = await scoRepo.FindAsync(input.SubcontractingOrderId.Value);
            if (sco != null && sco.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("subcontractingOrderCompany", sco.CompanyId)
                    .WithData("orderCompany", input.CompanyId);
            }
        }


        var warehouseIds = input.Items.Where(i => i.WarehouseId.HasValue).Select(i => i.WarehouseId!.Value).Distinct().ToList();
        if (warehouseIds.Count > 0)
        {
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Warehouse, Guid>>();
            var whQuery = await whRepo.GetQueryableAsync();
            var warehouses = whQuery.Where(w => warehouseIds.Contains(w.Id)).ToList();
            foreach (var wh in warehouses)
            {
                if (wh.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("warehouseCompany", wh.CompanyId)
                        .WithData("orderCompany", input.CompanyId);
                }
                // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
                if (wh.IsGroup)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Group warehouse '{wh.Name}' cannot be used in stock transactions.");
                }
            }
        }

        var itemIds = input.Items.Select(i => i.ItemId).ToArray();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        var itemEntities = (await itemRepo.GetQueryableAsync()).Where(i => itemIds.Contains(i.Id)).ToList();
        var itemDict = itemEntities.ToDictionary(i => i.Id);

        var templateItemIds = itemEntities
            .Where(i => i.VariantOfId.HasValue)
            .Select(i => i.VariantOfId!.Value)
            .Distinct()
            .ToList();
        var templateDict = templateItemIds.Count > 0
            ? (await itemRepo.GetQueryableAsync()).Where(i => templateItemIds.Contains(i.Id)).ToDictionary(i => i.Id)
            : new Dictionary<Guid, Inventory.Entities.Item>();

        var bomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Manufacturing.Entities.BillOfMaterials, Guid>>();
        var bomQueryable = await bomRepo.GetQueryableAsync();

        foreach (var item in input.Items)
        {
            var itemEntity = itemDict.GetValueOrDefault(item.ItemId);
            Inventory.Entities.Item? templateItem = itemEntity?.VariantOfId.HasValue == true
                ? templateDict.GetValueOrDefault(itemEntity.VariantOfId.Value)
                : null;

            // PR #59373: Auto-resolve BOM; if finished good is a variant, fall back to template BOM
            if (!item.BomId.HasValue)
            {
                if (itemEntity?.DefaultBomId.HasValue == true)
                {
                    item.BomId = itemEntity.DefaultBomId.Value;
                }
                else if (templateItem?.DefaultBomId.HasValue == true)
                {
                    item.BomId = templateItem.DefaultBomId.Value;
                }
                else
                {
                    var targetItemIds = templateItem != null
                        ? new[] { item.ItemId, templateItem.Id }
                        : new[] { item.ItemId };
                    var defaultBom = bomQueryable
                        .Where(b => targetItemIds.Contains(b.ItemId) && b.CompanyId == input.CompanyId && b.IsActive)
                        .OrderByDescending(b => b.ItemId == item.ItemId)
                        .ThenByDescending(b => b.IsDefault)
                        .FirstOrDefault();
                    if (defaultBom != null)
                    {
                        item.BomId = defaultBom.Id;
                    }
                }
            }

            if (item.BomId.HasValue)
            {
                var bom = await bomRepo.FindAsync(item.BomId.Value);
                if (bom != null)
                {
                    if (bom.CompanyId != input.CompanyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("bomCompany", bom.CompanyId)
                            .WithData("orderCompany", input.CompanyId);
                    }

                    // PR #59373: BOM must belong to finished good or its template item (for variants)
                    bool isApplicable = bom.ItemId == item.ItemId
                        || (templateItem != null && bom.ItemId == templateItem.Id);
                    if (!isApplicable)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"BOM {bom.BomNumber} does not belong to Item {itemEntity?.ItemName ?? item.ItemId.ToString()}.");
                    }
                }
            }
        }

        var itemValidation = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.ItemTransactionValidationService>();
        foreach (var item in input.Items)
        {
            await itemValidation.ValidateItemAsync(item.ItemId);
        }

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "SubcontractingInwardOrder", input.CompanyId,
            itemIds: input.Items.Select(i => i.ItemId).ToArray(),
            supplierIds: new[] { input.SupplierId },
            warehouseIds: warehouseIds.Count > 0 ? warehouseIds.ToArray() : null);

        var orderNumber = $"SCIO-{MalaysiaTime.Now:yyyyMMdd}-{Guid.NewGuid().ToString()[..4].ToUpper()}";
        var entity = new SubcontractingInwardOrder(GuidGenerator.Create(), input.CompanyId,
            orderNumber, input.OrderDate, input.SupplierId, CurrentTenant.Id);
        entity.SalesOrderId = input.SalesOrderId;
        entity.SubcontractingOrderId = input.SubcontractingOrderId;
        entity.CurrencyCode = input.CurrencyCode;

        foreach (var item in input.Items)
        {
            entity.AddItem(new SubcontractingInwardOrderItem(GuidGenerator.Create(),
                entity.Id, item.ItemId, item.Quantity, item.Rate, CurrentTenant.Id)
            {
                BomId = item.BomId,
                WarehouseId = item.WarehouseId,
                ServiceCostPerQty = item.ServiceCostPerQty
            });
        }

        await _repository.InsertAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "SubcontractingInwardOrder", entity.Id,
                "Created", entity.CompanyId,
                entity.OrderNumber, "Draft", "Draft", CurrentUser?.Id,
                $"Subcontracting inward order '{entity.OrderNumber}' created with {entity.Items.Count} items", CurrentTenant?.Id));
        }

        return ObjectMapper.Map<SubcontractingInwardOrder, SubcontractingInwardOrderDto>(entity);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Submit)]
    public async Task<SubcontractingInwardOrderDto> SubmitAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        entity.Submit();
        await _repository.UpdateAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "SubcontractingInwardOrder", entity.Id,
                "Submitted", entity.CompanyId,
                entity.OrderNumber, "Draft", "Submitted", CurrentUser?.Id,
                $"Subcontracting inward order '{entity.OrderNumber}' submitted", CurrentTenant?.Id));
        }

        return ObjectMapper.Map<SubcontractingInwardOrder, SubcontractingInwardOrderDto>(entity);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Cancel)]
    public async Task<SubcontractingInwardOrderDto> CancelAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var previousStatus = entity.Status.ToString();

        // Guard stock-frozen period before cancelling a received SCIO
        var hasReceived = entity.Items.Any(i => i.ReceivedQty > 0m);
        List<Inventory.Entities.StockLedgerEntry>? receivedSles = null;
        if (hasReceived)
        {
            var sleRepoForGuard = LazyServiceProvider?.LazyGetService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>();
            if (sleRepoForGuard != null)
            {
                receivedSles = await sleRepoForGuard.GetListAsync(s =>
                    s.VoucherType == "SubcontractingInwardOrder"
                    && s.VoucherId == entity.Id
                    && !s.IsCancelled);
            }

            var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Core.Entities.Company, Guid>>();
            if (companyRepo != null)
            {
                var company = await companyRepo.FindAsync(entity.CompanyId);
                if (company?.StockFrozenUpto.HasValue == true)
                {
                    var checkDates = receivedSles != null && receivedSles.Count > 0
                        ? receivedSles.Select(s => s.PostingDate.Date).Distinct()
                        : new[] { entity.OrderDate.Date };
                    foreach (var d in checkDates)
                    {
                        if (d <= company.StockFrozenUpto.Value.Date)
                        {
                            throw new BusinessException(MyERPDomainErrorCodes.StockFrozenPeriod)
                                .WithData("postingDate", d.ToString("yyyy-MM-dd"))
                                .WithData("frozenUpto", company.StockFrozenUpto.Value.ToString("yyyy-MM-dd"));
                        }
                    }
                }
            }
        }

        entity.Cancel();

        // Reverse any stock received against this SCIO at its original SLE posting date so cancellation never strands phantom inventory.
        if (hasReceived)
        {
            if (receivedSles != null)
            {
                foreach (var sle in receivedSles)
                {
                    var revRate = sle.QuantityChange != 0m
                        ? Math.Abs(sle.StockValueDifference / sle.QuantityChange)
                        : sle.ValuationRate;
                    var revSle = await _stockValuationService.CreateLedgerEntryAsync(
                        entity.CompanyId, sle.ItemId, sle.WarehouseId, sle.PostingDate,
                        -sle.QuantityChange, revRate, "SubcontractingInwardOrder", entity.Id, entity.TenantId);
                    await _binService.ApplyStockMovementAsync(
                        sle.ItemId, sle.WarehouseId, -sle.QuantityChange, revSle.StockValueDifference, entity.TenantId);
                }
            }
            else
            {
                foreach (var item in entity.Items.Where(i => i.ReceivedQty > 0m && i.WarehouseId.HasValue))
                {
                    var revSle = await _stockValuationService.CreateLedgerEntryAsync(
                        entity.CompanyId, item.ItemId, item.WarehouseId!.Value, entity.OrderDate,
                        -item.ReceivedQty, item.ServiceCostPerQty, "SubcontractingInwardOrder", entity.Id, entity.TenantId);
                    await _binService.ApplyStockMovementAsync(
                        item.ItemId, item.WarehouseId.Value, -item.ReceivedQty,
                        revSle != null ? revSle.StockValueDifference : -(item.ReceivedQty * item.ServiceCostPerQty),
                        entity.TenantId);
                }
            }

            foreach (var item in entity.Items)
            {
                item.ReceivedQty = 0m;
            }
        }

        await _repository.UpdateAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "SubcontractingInwardOrder", entity.Id,
                "Cancelled", entity.CompanyId,
                entity.OrderNumber, previousStatus, "Cancelled", CurrentUser?.Id,
                $"Subcontracting inward order '{entity.OrderNumber}' cancelled", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<SubcontractingInwardOrderDto> CloseAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var previousStatus = entity.Status.ToString();
        entity.Close();
        await _repository.UpdateAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "SubcontractingInwardOrder", entity.Id,
                "Closed", entity.CompanyId,
                entity.OrderNumber, previousStatus, "Closed", CurrentUser?.Id,
                $"Subcontracting inward order '{entity.OrderNumber}' closed", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<SubcontractingInwardOrderDto> ReopenAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        entity.Reopen();
        await _repository.UpdateAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "SubcontractingInwardOrder", entity.Id,
                "Reopened", entity.CompanyId,
                entity.OrderNumber, "Closed", entity.Status.ToString(), CurrentUser?.Id,
                $"Subcontracting inward order '{entity.OrderNumber}' reopened", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    /// <summary>
    /// Creates a draft Subcontracting Inward Order DTO pre-populated with items and supplier from a submitted Sales Order (Gotcha #5994).
    /// </summary>
    public async Task<CreateSubcontractingInwardOrderDto> MapFromSalesOrderAsync(MapSubcontractingInwardOrderFromSalesOrderDto input)
    {
        Check.NotDefaultOrNull<Guid>(input.SalesOrderId, nameof(input.SalesOrderId));
        Check.NotDefaultOrNull<Guid>(input.SupplierId, nameof(input.SupplierId));

        var salesOrderRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
        var soQuery = await salesOrderRepo.WithDetailsAsync(so => so.Items);
        var so = soQuery.FirstOrDefault(x => x.Id == input.SalesOrderId);
        if (so == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound);
        }

        if (so.Status is not (DocumentStatus.Submitted or DocumentStatus.ToDeliverAndBill or DocumentStatus.ToDeliver or DocumentStatus.ToBill))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Sales Order '{so.OrderNumber}' must be submitted to create Subcontracting Inward Order.");
        }

        var result = new CreateSubcontractingInwardOrderDto
        {
            CompanyId = so.CompanyId,
            SupplierId = input.SupplierId,
            SalesOrderId = so.Id,
            OrderDate = MalaysiaTime.Now,
            CurrencyCode = so.CurrencyCode ?? "MYR",
            Items = new System.Collections.Generic.List<CreateScioItemDto>()
        };

        foreach (var soItem in so.Items.Where(i => !i.IsClosed))
        {
            result.Items.Add(new CreateScioItemDto
            {
                ItemId = soItem.ItemId,
                Quantity = soItem.Quantity,
                Rate = soItem.UnitPrice,
                ServiceCostPerQty = 0m
            });
        }

        if (result.Items.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"No open items remain in Sales Order '{so.OrderNumber}' to map.");
        }

        return result;
    }

    /// <summary>
    /// Returns action availability summary for the given Subcontracting Inward Order (Gotcha #5994).
    /// </summary>
    public async Task<SubcontractingInwardOrderActionSummaryDto> GetActionSummaryAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var pendingItems = entity.Items.Count(i => i.PendingReceiptQty > 0);
        var allowOverproduced = await IsOverproducedDeliveryAllowedAsync();

        return new SubcontractingInwardOrderActionSummaryDto
        {
            OrderId = entity.Id,
            Status = entity.Status,
            PerReceived = entity.PerReceived,
            PerBilled = entity.PerBilled,
            CanReopen = entity.Status == SubcontractingInwardOrderStatus.Closed,
            CanClose = entity.Status == SubcontractingInwardOrderStatus.Open || entity.Status == SubcontractingInwardOrderStatus.PartiallyReceived,
            CanCancel = entity.Status == SubcontractingInwardOrderStatus.Open || entity.Status == SubcontractingInwardOrderStatus.PartiallyReceived,
            PendingItemCount = pendingItems,
            AllowDeliveryOfOverproducedQty = allowOverproduced
        };
    }

    private async Task<bool> IsOverproducedDeliveryAllowedAsync()
    {
        if (LazyServiceProvider == null)
            return false;

        var settingProvider = LazyServiceProvider.LazyGetService<ISettingProvider>();
        if (settingProvider == null)
            return false;

        return await settingProvider.IsTrueAsync(MyERPSettings.Selling.AllowDeliveryOfOverproducedQty);
    }

    /// <summary>
    /// Receives finished goods against a Subcontracting Inward Order: updates each item's
    /// ReceivedQty, stocks the received qty into its warehouse (valued at the item's
    /// ServiceCostPerQty — our conversion cost basis, not the customer billing Rate, since the
    /// underlying goods remain the customer's property), and recalculates order fulfillment.
    /// Previously the Angular UI called the unrelated SubcontractingOrder/Receipt API here, which
    /// created an orphaned Draft SubcontractingReceipt with no route to submit it and zero
    /// real-world stock/GL effect (Gap: SCIO "Create Receipt" dead-end).
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseReceipts.Create)]
    public async Task<SubcontractingInwardOrderDto> ReceiveItemsAsync(Guid id, ScioReceiveItemsDto input)
    {
        if (input.Items == null || input.Items.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        var entity = await _repository.GetAsync(id);

        var allowOverproduced = await IsOverproducedDeliveryAllowedAsync();
        var canReceiveCompleted = allowOverproduced && entity.Status == SubcontractingInwardOrderStatus.Completed;
        if (entity.Status != SubcontractingInwardOrderStatus.Open &&
            entity.Status != SubcontractingInwardOrderStatus.PartiallyReceived &&
            !canReceiveCompleted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Items can only be received against an Open or Partially Received Subcontracting Inward Order.");
        }

        var receivedAny = false;
        foreach (var receiveItem in input.Items)
        {
            if (receiveItem.Qty <= 0) continue;

            var item = (receiveItem.SubcontractingInwardOrderItemId.HasValue
                ? entity.Items.FirstOrDefault(i => i.Id == receiveItem.SubcontractingInwardOrderItemId.Value)
                : null)
                ?? entity.Items.FirstOrDefault(i => i.ItemId == receiveItem.ItemId)
                ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                    .WithData("detail", "Item is not part of this Subcontracting Inward Order.");

            if (!allowOverproduced && receiveItem.Qty > item.PendingReceiptQty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Receive quantity ({receiveItem.Qty}) exceeds pending quantity ({item.PendingReceiptQty}) for the item.");
            }

            var warehouseId = item.WarehouseId
                ?? throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse);

            await _stockValuationService.CreateLedgerEntryAsync(
                entity.CompanyId, item.ItemId, warehouseId, input.PostingDate,
                receiveItem.Qty, item.ServiceCostPerQty, "SubcontractingInwardOrder", entity.Id, entity.TenantId);

            await _binService.ApplyStockMovementAsync(
                item.ItemId, warehouseId, receiveItem.Qty, receiveItem.Qty * item.ServiceCostPerQty, entity.TenantId);

            item.ReceivedQty += receiveItem.Qty;
            receivedAny = true;
        }

        if (!receivedAny)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        entity.UpdateReceivedStatus();
        await _repository.UpdateAsync(entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "SubcontractingInwardOrder", entity.Id,
                "ItemsReceived", entity.CompanyId,
                entity.OrderNumber, entity.Status.ToString(), entity.Status.ToString(), CurrentUser?.Id,
                $"Received items against Subcontracting Inward Order '{entity.OrderNumber}'", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    private static SubcontractingInwardOrderDto MapToDto(SubcontractingInwardOrder entity) => new()
    {
        Id = entity.Id,
        CompanyId = entity.CompanyId,
        OrderNumber = entity.OrderNumber,
        OrderDate = entity.OrderDate,
        SupplierId = entity.SupplierId,
        SalesOrderId = entity.SalesOrderId,
        SubcontractingOrderId = entity.SubcontractingOrderId,
        CurrencyCode = entity.CurrencyCode,
        NetTotal = entity.NetTotal,
        GrandTotal = entity.GrandTotal,
        Status = entity.Status,
        PerReceived = entity.PerReceived,
        PerBilled = entity.PerBilled,
        Items = entity.Items.Select(i => new SubcontractingInwardOrderItemDto
        {
            Id = i.Id,
            ItemId = i.ItemId,
            BomId = i.BomId,
            Quantity = i.Quantity,
            Rate = i.Rate,
            Amount = i.Amount,
            ReceivedQty = i.ReceivedQty,
            BilledQty = i.BilledQty,
            PendingReceiptQty = i.PendingReceiptQty,
            WarehouseId = i.WarehouseId,
            ServiceCostPerQty = i.ServiceCostPerQty
        }).ToList()
    };
}
