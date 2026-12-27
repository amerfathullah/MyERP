using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Manufacturing.DomainServices;

/// <summary>
/// Domain service for Work Order business rules.
/// Validates production items, manages raw material consumption,
/// enforces overproduction limits, and handles WO lifecycle side effects.
/// </summary>
public class WorkOrderManager : DomainService
{
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<BillOfMaterials, Guid> _bomRepository;
    private readonly IRepository<ManufacturingSettings, Guid> _settingsRepository;

    public WorkOrderManager(
        IRepository<Item, Guid> itemRepository,
        IRepository<BillOfMaterials, Guid> bomRepository,
        IRepository<ManufacturingSettings, Guid> settingsRepository)
    {
        _itemRepository = itemRepository;
        _bomRepository = bomRepository;
        _settingsRepository = settingsRepository;
    }

    /// <summary>
    /// Validates the production item is eligible for manufacturing.
    /// Per ERPNext: template items, end-of-life items, and non-producible items are blocked.
    /// </summary>
    public async Task ValidateProductionItemAsync(Guid itemId)
    {
        var item = await _itemRepository.GetAsync(itemId);

        if (item.HasVariants)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ItemHasVariants)
                .WithData("itemCode", item.ItemCode);
        }

        if (!item.IsActive)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ItemInactive)
                .WithData("itemCode", item.ItemCode)
                .WithData("itemName", item.ItemName);
        }
    }

    /// <summary>
    /// Validates the BOM is active and matches the production item.
    /// </summary>
    public async Task ValidateBomAsync(Guid bomId, Guid itemId)
    {
        var bom = await _bomRepository.GetAsync(bomId);

        if (!bom.IsActive)
        {
            throw new BusinessException("MyERP:10010")
                .WithData("bomId", bomId);
        }

        if (bom.ItemId != itemId)
        {
            var item = await _itemRepository.FindAsync(itemId);
            if (item?.VariantOfId == null || bom.ItemId != item.VariantOfId.Value)
            {
                throw new BusinessException("MyERP:10011")
                    .WithData("bomItem", bom.ItemId)
                    .WithData("woItem", itemId);
            }
        }
    }

    /// <summary>
    /// Calculates proportional raw material quantities for a given production quantity.
    /// bomItem.Quantity × (produceQty / bom.Quantity)
    /// Per ERPNext PR #58231: falls back to Item default warehouse, then ItemGroup default warehouse.
    /// Per ERPNext PR #59445 (commit fd8e6230f3): explodes phantom BOM rows recursively by their stock qty.
    /// </summary>
    public async Task<WorkOrderMaterialRequirement[]> CalculateMaterialRequirementsAsync(
        Guid bomId, decimal produceQty, IRepository<ItemGroup, Guid>? itemGroupRepository = null)
    {
        var collected = new System.Collections.Generic.List<WorkOrderMaterialRequirement>();
        var visitedBoms = new System.Collections.Generic.HashSet<Guid>();
        await ExplodeMaterialRequirementsInternalAsync(bomId, produceQty, collected, itemGroupRepository, visitedBoms);

        // Aggregate identical items at the same source warehouse
        return collected
            .GroupBy(c => new { c.ItemId, c.SourceWarehouseId })
            .Select(g =>
            {
                var totalQty = g.Sum(x => x.RequiredQty);
                var totalCost = g.Sum(x => x.RequiredQty * x.Rate);
                var rate = totalQty > 0 ? totalCost / totalQty : g.First().Rate;
                return new WorkOrderMaterialRequirement
                {
                    ItemId = g.Key.ItemId,
                    ItemName = g.First().ItemName,
                    RequiredQty = Math.Round(totalQty, 4),
                    Rate = rate,
                    SourceWarehouseId = g.Key.SourceWarehouseId
                };
            })
            .ToArray();
    }

    private async Task ExplodeMaterialRequirementsInternalAsync(
        Guid bomId,
        decimal produceQty,
        System.Collections.Generic.List<WorkOrderMaterialRequirement> collected,
        IRepository<ItemGroup, Guid>? itemGroupRepository,
        System.Collections.Generic.HashSet<Guid> visitedBoms)
    {
        if (visitedBoms.Contains(bomId)) return;
        visitedBoms.Add(bomId);

        var bom = await _bomRepository.GetAsync(bomId);
        var itemIds = bom.Items.Select(i => i.ItemId).Distinct().ToList();
        var itemQuery = await _itemRepository.GetQueryableAsync();
        var itemMap = itemQuery
            .Where(i => itemIds.Contains(i.Id))
            .ToDictionary(i => i.Id, i => i);

        var itemGroupMap = new System.Collections.Generic.Dictionary<Guid, ItemGroup>();
        if (itemGroupRepository != null)
        {
            var groupIds = itemMap.Values.Where(i => i.ItemGroupId.HasValue).Select(i => i.ItemGroupId!.Value).Distinct().ToList();
            if (groupIds.Any())
            {
                var groupQuery = await itemGroupRepository.GetQueryableAsync();
                itemGroupMap = groupQuery.Where(g => groupIds.Contains(g.Id)).ToDictionary(g => g.Id, g => g);
            }
        }

        var bomOutputQty = bom.Quantity > 0 ? bom.Quantity : 1m;

        foreach (var i in bom.Items)
        {
            if (i.IsPhantom && i.SubBomId.HasValue && !i.DoNotExplode)
            {
                // Explode phantom sub-BOM by stock qty per ERPNext PR #59445
                var subProduceQty = (i.StockQty / bomOutputQty) * produceQty;
                await ExplodeMaterialRequirementsInternalAsync(i.SubBomId.Value, subProduceQty, collected, itemGroupRepository, visitedBoms);
            }
            else if (!i.IsPhantom)
            {
                itemMap.TryGetValue(i.ItemId, out var item);
                ItemGroup? group = null;
                if (item?.ItemGroupId != null)
                    itemGroupMap.TryGetValue(item.ItemGroupId.Value, out group);

                var sourceWarehouseId = i.SourceWarehouseId
                    ?? item?.DefaultWarehouseId
                    ?? group?.DefaultWarehouseId;

                // Per ERPNext commits e20967e15e, 8ae5e72ea6, 2c673e4f7e, fa6a517af9, and b9fa398013:
                // BOM rows are costed per row UOM; Work Order rows require stock qty and full-precision rate per stock UOM
                // (rounding rate to 4dp zeroed sub-cent component costs when multiplied by large quantities).
                var convFactor = i.ConversionFactor > 0 ? i.ConversionFactor : 1m;
                var rowStockQty = Math.Round(i.Quantity * convFactor, 4);
                var rowStockRate = i.Rate / convFactor;

                collected.Add(new WorkOrderMaterialRequirement
                {
                    ItemId = i.ItemId,
                    ItemName = i.ItemName,
                    RequiredQty = (rowStockQty / bomOutputQty) * produceQty,
                    Rate = rowStockRate,
                    SourceWarehouseId = sourceWarehouseId
                });
            }
        }

        visitedBoms.Remove(bomId);
    }

    /// <summary>
    /// Resolves default Target/FG warehouse for a Work Order item using hierarchy:
    /// BOM TargetWarehouseId -> Company DefaultFgWarehouseId -> Item DefaultWarehouseId -> ItemGroup DefaultWarehouseId.
    /// Per ERPNext PR #58231 &amp; PR #61652.
    /// </summary>
    public async Task<Guid?> ResolveDefaultFgWarehouseAsync(
        Guid itemId, Guid? companyDefaultFgWarehouseId, IRepository<ItemGroup, Guid>? itemGroupRepository = null, Guid? bomTargetWarehouseId = null)
    {
        if (bomTargetWarehouseId.HasValue)
            return bomTargetWarehouseId;

        if (companyDefaultFgWarehouseId.HasValue)
            return companyDefaultFgWarehouseId;

        var item = await _itemRepository.FindAsync(itemId);
        if (item?.DefaultWarehouseId != null)
            return item.DefaultWarehouseId;

        if (item?.ItemGroupId != null && itemGroupRepository != null)
        {
            var itemGroup = await itemGroupRepository.FindAsync(item.ItemGroupId.Value);
            if (itemGroup?.DefaultWarehouseId != null)
                return itemGroup.DefaultWarehouseId;
        }

        return null;
    }

    /// <summary>
    /// Validates sufficient raw material stock exists before production.
    /// Checks ALL materials first — prevents partial consumption that leaves
    /// inventory in an inconsistent state.
    /// </summary>
    public async Task ValidateRawMaterialAvailabilityAsync(
        WorkOrderMaterialRequirement[] requirements,
        Func<Guid, Guid?, Task<decimal>> getAvailableQty)
    {
        foreach (var req in requirements)
        {
            var available = await getAvailableQty(req.ItemId, req.SourceWarehouseId);
            if (available < req.RequiredQty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InsufficientRawMaterial)
                    .WithData("itemId", req.ItemId)
                    .WithData("warehouseId", req.SourceWarehouseId?.ToString() ?? "default")
                    .WithData("required", req.RequiredQty)
                    .WithData("available", available);
            }
        }
    }

    /// <summary>
    /// Validates sufficient raw material stock exists before production using batch lookup.
    /// Per ERPNext PR #60200 (commit 0646a4147b): batch work order stock availability.
    /// </summary>
    public async Task ValidateRawMaterialAvailabilityAsync(
        WorkOrderMaterialRequirement[] requirements,
        Func<Dictionary<Guid, HashSet<Guid>>, Task<Dictionary<(Guid ItemId, Guid WarehouseId), decimal>>> getAvailableQtysBatch)
    {
        var itemsByWarehouse = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var req in requirements)
        {
            if (req.SourceWarehouseId.HasValue)
            {
                if (!itemsByWarehouse.TryGetValue(req.SourceWarehouseId.Value, out var set))
                {
                    set = new HashSet<Guid>();
                    itemsByWarehouse[req.SourceWarehouseId.Value] = set;
                }
                set.Add(req.ItemId);
            }
        }

        var availableMap = await getAvailableQtysBatch(itemsByWarehouse);

        foreach (var req in requirements)
        {
            var available = 0m;
            if (req.SourceWarehouseId.HasValue &&
                availableMap.TryGetValue((req.ItemId, req.SourceWarehouseId.Value), out var qty))
            {
                available = qty;
            }

            if (available < req.RequiredQty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InsufficientRawMaterial)
                    .WithData("itemId", req.ItemId)
                    .WithData("warehouseId", req.SourceWarehouseId?.ToString() ?? "default")
                    .WithData("required", req.RequiredQty)
                    .WithData("available", available);
            }
        }
    }

    /// <summary>
    /// Sets available stock quantities at source warehouse and WIP warehouse for all Work Order items in batch.
    /// Per ERPNext PR #60200 (commit 0646a4147b): RequiredItemsService.set_available_qty using get_latest_stock_qty_for_items.
    /// </summary>
    public async Task SetAvailableQuantitiesAsync(
        WorkOrder workOrder,
        Func<Dictionary<Guid, HashSet<Guid>>, Task<Dictionary<(Guid ItemId, Guid WarehouseId), decimal>>> getAvailableQtysBatch)
    {
        var itemsByWarehouse = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var item in workOrder.RequiredItems)
        {
            if (item.SourceWarehouseId.HasValue)
            {
                if (!itemsByWarehouse.TryGetValue(item.SourceWarehouseId.Value, out var set))
                {
                    set = new HashSet<Guid>();
                    itemsByWarehouse[item.SourceWarehouseId.Value] = set;
                }
                set.Add(item.ItemId);
            }

            if (workOrder.WipWarehouseId.HasValue)
            {
                if (!itemsByWarehouse.TryGetValue(workOrder.WipWarehouseId.Value, out var set))
                {
                    set = new HashSet<Guid>();
                    itemsByWarehouse[workOrder.WipWarehouseId.Value] = set;
                }
                set.Add(item.ItemId);
            }
        }

        var availableQtys = await getAvailableQtysBatch(itemsByWarehouse);

        foreach (var item in workOrder.RequiredItems)
        {
            if (item.SourceWarehouseId.HasValue &&
                availableQtys.TryGetValue((item.ItemId, item.SourceWarehouseId.Value), out var srcQty))
            {
                item.AvailableQtyAtSourceWarehouse = srcQty;
            }
            else
            {
                item.AvailableQtyAtSourceWarehouse = 0m;
            }

            if (workOrder.WipWarehouseId.HasValue &&
                availableQtys.TryGetValue((item.ItemId, workOrder.WipWarehouseId.Value), out var wipQty))
            {
                item.AvailableQtyAtWipWarehouse = wipQty;
            }
            else
            {
                item.AvailableQtyAtWipWarehouse = 0m;
            }
        }
    }

    /// <summary>
    /// Gets the effective backflush method for a Work Order.
    /// Per-BOM setting takes precedence over global ManufacturingSettings.
    /// </summary>
    public async Task<string> GetBackflushMethodAsync(Guid bomId, Guid companyId)
    {
        var bom = await _bomRepository.GetAsync(bomId);

        // Per-BOM override takes precedence
        if (!string.IsNullOrWhiteSpace(bom.BackflushBasedOn))
            return bom.BackflushBasedOn;

        // Fall back to ManufacturingSettings
        var settings = await _settingsRepository
            .FindAsync(s => s.CompanyId == companyId);

        return settings?.BackflushRawMaterialsBasedOn ?? "BOM";
    }

    /// <summary>
    /// Validates that manufacturing warehouses (WIP, FG, Source, Scrap) belong to the same company
    /// as the Work Order. Per ERPNext PR #57540: scope manufacturing warehouse filters to company.
    /// Also validates that group warehouses are not used (per DO-NOT rules).
    /// </summary>
    public async Task ValidateWarehouseCompanyAsync(
        WorkOrder wo,
        IRepository<Warehouse, Guid> warehouseRepository)
    {
        var warehouseIds = new[] { wo.SourceWarehouseId, wo.WipWarehouseId, wo.FgWarehouseId, wo.ScrapWarehouseId }
            .Concat(wo.RequiredItems.Select(r => r.SourceWarehouseId))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        if (!warehouseIds.Any()) return;

        var queryable = await warehouseRepository.GetQueryableAsync();
        var warehouses = queryable
            .Where(w => warehouseIds.Contains(w.Id))
            .ToList();

        foreach (var wh in warehouses)
        {
            // Company scope check (PR #57540)
            if (wh.CompanyId != wo.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.WorkOrderWarehouseCompanyMismatch)
                    .WithData("warehouse", wh.Name)
                    .WithData("warehouseCompany", wh.CompanyId)
                    .WithData("workOrderCompany", wo.CompanyId);
            }

            // Group warehouse restriction (per DO-NOT: group warehouses cannot receive stock)
            if (wh.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock)
                    .WithData("warehouse", wh.Name);
            }
        }
    }

    /// <summary>
    /// Validates mandatory warehouses before Work Order submit.
    /// WIP Warehouse is required unless skipTransfer is true.
    /// Target Warehouse (FgWarehouseId) is required UNLESS TrackSemiFinishedGoods is true (PR #9df527bf3f).
    /// </summary>
    public void ValidateMandatoryWarehouses(WorkOrder wo, bool skipTransfer = false)
    {
        if (!wo.WipWarehouseId.HasValue && !skipTransfer)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Work-in-Progress Warehouse is required before submit.");
        }

        if (!wo.FgWarehouseId.HasValue && !wo.TrackSemiFinishedGoods)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Target Warehouse is required before submit.");
        }

        // Per ERPNext PR #70378 (commit 7b8351fc9a): require Source Warehouse on every required item before submit.
        for (var idx = 0; idx < wo.RequiredItems.Count; idx++)
        {
            var row = wo.RequiredItems[idx];
            if (!row.SourceWarehouseId.HasValue || row.SourceWarehouseId.Value == Guid.Empty)
            {
                var itemLabel = string.IsNullOrWhiteSpace(row.ItemName) ? row.ItemId.ToString() : row.ItemName;
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("row", idx + 1)
                    .WithData("itemId", row.ItemId)
                    .WithData("detail", $"Row #{idx + 1}: Source Warehouse is required for item {itemLabel} before submit.");
            }
        }
    }

    /// <summary>
    /// Validates Work Order quantity against linked Production Plan planned quantity with overproduction tolerance and process loss headroom.
    /// Per ERPNext PR #58799 & #58847.
    /// </summary>
    public async Task ValidateProductionPlanQuantityAsync(
        WorkOrder wo,
        IRepository<ProductionPlan, Guid> planRepository,
        IRepository<WorkOrder, Guid> workOrderRepository,
        decimal overproductionPercentage)
    {
        if (!wo.ProductionPlanId.HasValue)
            return;

        if (wo.ProductionPlanItemId.HasValue && wo.ProductionPlanSubAssemblyItemId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Work Order must reference only one Production Plan row.");
        }

        if (!wo.ProductionPlanItemId.HasValue && !wo.ProductionPlanSubAssemblyItemId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Work Order with Production Plan must reference a plan item or sub-assembly item.");
        }

        var plan = await planRepository.GetAsync(wo.ProductionPlanId.Value, includeDetails: true);

        decimal plannedQty;
        if (wo.ProductionPlanItemId.HasValue)
        {
            var planItem = plan.PlannedItems.FirstOrDefault(i => i.Id == wo.ProductionPlanItemId.Value);
            if (planItem == null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Work Order references missing Production Plan Item {wo.ProductionPlanItemId.Value}.");
            }
            plannedQty = planItem.PlannedQty;
        }
        else
        {
            var mrItem = plan.MaterialRequirements.FirstOrDefault(i => i.Id == wo.ProductionPlanSubAssemblyItemId!.Value);
            if (mrItem == null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Work Order references missing Production Plan Sub Assembly Item {wo.ProductionPlanSubAssemblyItemId!.Value}.");
            }
            plannedQty = mrItem.PlannedQty > 0 ? mrItem.PlannedQty : mrItem.RequiredQty;
        }

        var woQuery = await workOrderRepository.GetQueryableAsync();
        var otherWos = woQuery.Where(w => w.ProductionPlanId == wo.ProductionPlanId.Value
            && w.Id != wo.Id
            && w.Status != WorkOrderStatus.Draft
            && w.Status != WorkOrderStatus.Cancelled)
            .ToList();

        decimal committedQty = 0m;
        if (wo.ProductionPlanItemId.HasValue)
        {
            committedQty = otherWos
                .Where(w => w.ProductionPlanItemId == wo.ProductionPlanItemId.Value)
                .Sum(w => w.Quantity - w.ProcessLossQty);
        }
        else
        {
            committedQty = otherWos
                .Where(w => w.ProductionPlanSubAssemblyItemId == wo.ProductionPlanSubAssemblyItemId!.Value)
                .Sum(w => w.Quantity - w.ProcessLossQty);
        }

        var maxAllowedQty = Math.Round(plannedQty * (1m + overproductionPercentage / 100m) - committedQty + wo.ProcessLossQty, 4);
        if (wo.Quantity > maxAllowedQty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ProductionPlanQuantityExceeded)
                .WithData("workOrderQty", wo.Quantity)
                .WithData("maxAllowedQty", Math.Max(0, maxAllowedQty))
                .WithData("plannedQty", plannedQty)
                .WithData("committedQty", committedQty)
                .WithData("processLossQty", wo.ProcessLossQty);
        }
    }

    /// <summary>
    /// Refreshes the Bin's planned quantity for a given finished good and warehouse.
    /// Per ERPNext get_planned_qty / PR #59419 (commit d687024b88):
    /// Planned qty is calculated AFTER status updates (e.g. Completed/Cancelled/InProcess).
    /// Sum of (Quantity - ProducedQuantity) where Status is Submitted, NotStarted, or InProcess,
    /// and Quantity > ProducedQuantity.
    /// </summary>
    public async Task RefreshPlannedQtyAsync(
        IRepository<WorkOrder, Guid> workOrderRepository,
        Inventory.DomainServices.BinService binService,
        Guid itemId,
        Guid warehouseId,
        Guid? tenantId = null)
    {
        var query = await workOrderRepository.GetQueryableAsync();
        var activeOrders = query
            .Where(w => w.ItemId == itemId
                && w.FgWarehouseId == warehouseId
                && (w.Status == WorkOrderStatus.Submitted || w.Status == WorkOrderStatus.NotStarted || w.Status == WorkOrderStatus.InProcess)
                && (w.Quantity > w.ProducedQuantity + w.ProcessLossQty))
            .ToList();

        var plannedQty = activeOrders.Sum(w => w.Quantity - w.ProducedQuantity - w.ProcessLossQty);
        await binService.SetPlannedQtyAsync(itemId, warehouseId, Math.Max(0m, plannedQty), tenantId);
    }

    /// <summary>
    /// Updates actual start date, actual end date, and lead time on a Work Order.
    /// Derives dates from Job Cards if operations/Job Cards exist, otherwise derives from submitted Stock Entries
    /// (Material Transfer for Manufacture or Manufacture).
    /// Per ERPNext PR #60196 (commit 1e3b9e39be / e3306050b5).
    /// </summary>
    public async Task UpdateActualDatesAsync(
        WorkOrder workOrder,
        IRepository<StockEntry, Guid> stockEntryRepository,
        IRepository<JobCard, Guid>? jobCardRepository = null,
        StockEntry? currentStockEntry = null)
    {
        bool hasJobCards = false;
        if (jobCardRepository != null)
        {
            var jcQuery = await jobCardRepository.GetQueryableAsync();
            var jobCards = jcQuery
                .Where(j => j.WorkOrderId == workOrder.Id && j.Status != JobCardStatus.Cancelled)
                .ToList();

            if (jobCards.Count > 0)
            {
                hasJobCards = true;
                var startDates = jobCards
                    .Select(j => j.StartedAt ?? (j.TimeLogs.Count > 0 ? j.TimeLogs.Min(t => t.FromTime) : (DateTime?)null))
                    .Where(d => d.HasValue)
                    .Select(d => d!.Value)
                    .ToList();

                var actualStartDate = startDates.Count > 0 ? startDates.Min() : (DateTime?)null;

                DateTime? actualEndDate = null;
                if (workOrder.Status == WorkOrderStatus.Completed)
                {
                    var endDates = jobCards
                        .Select(j => j.CompletedAt ?? (j.TimeLogs.Count > 0 ? j.TimeLogs.Max(t => t.ToTime) : (DateTime?)null))
                        .Where(d => d.HasValue)
                        .Select(d => d!.Value)
                        .ToList();

                    if (endDates.Count > 0)
                    {
                        actualEndDate = endDates.Max();
                    }
                }

                workOrder.SetActualDates(actualStartDate, actualEndDate);
            }
        }

        if (!hasJobCards)
        {
            var seQuery = await stockEntryRepository.GetQueryableAsync();
            var submittedEntries = seQuery
                .Where(se => se.WorkOrderId == workOrder.Id
                    && se.Status == Core.DocumentStatus.Posted
                    && (se.EntryType == StockEntryType.MaterialTransferForManufacture || se.EntryType == StockEntryType.Manufacture))
                .ToList();

            if (currentStockEntry != null && currentStockEntry.WorkOrderId == workOrder.Id)
            {
                if (currentStockEntry.Status != Core.DocumentStatus.Posted)
                {
                    submittedEntries.RemoveAll(se => se.Id == currentStockEntry.Id);
                }
                else if (!submittedEntries.Any(se => se.Id == currentStockEntry.Id))
                {
                    submittedEntries.Add(currentStockEntry);
                }
            }

            if (submittedEntries.Count > 0)
            {
                var postingDates = submittedEntries.Select(se => se.PostingDate).ToList();
                var actualStartDate = postingDates.Min();
                var actualEndDate = workOrder.Status == WorkOrderStatus.Completed ? postingDates.Max() : (DateTime?)null;
                workOrder.SetActualDates(actualStartDate, actualEndDate);
            }
            else
            {
                workOrder.SetActualDates(null, null);
            }
        }
    }

    /// <summary>
    /// Calculates effective Work Order quantity counting against a Sales Order.
    /// Per ERPNext PR #60647 / commit 5b66df2033:
    /// Closed Work Orders count only their ProducedQuantity against the Sales Order.
    /// </summary>
    public static decimal GetWorkOrderQtyAgainstSalesOrder(WorkOrder wo, bool forOpenWorkOrderQty = false)
    {
        if (wo.Status == WorkOrderStatus.Closed)
        {
            return wo.ProducedQuantity;
        }
        return forOpenWorkOrderQty ? (wo.Quantity - wo.ProcessLossQty) : wo.Quantity;
    }

    /// <summary>
    /// Validates that total Work Order quantities against a Sales Order do not exceed the Sales Order quantity + allowance.
    /// Per ERPNext PR #60647 (services/status.py: validate_work_order_against_so).
    /// </summary>
    public async Task ValidateWorkOrderAgainstSalesOrderAsync(
        WorkOrder wo,
        IRepository<Sales.Entities.SalesOrder, Guid> salesOrderRepository,
        IRepository<WorkOrder, Guid> workOrderRepository,
        decimal overproductionPercentageForSalesOrder = 0m)
    {
        if (!wo.SalesOrderId.HasValue) return;

        var so = await salesOrderRepository.FindAsync(wo.SalesOrderId.Value, includeDetails: true);
        if (so == null) return;

        var woQuery = await workOrderRepository.GetQueryableAsync();
        var otherWos = woQuery
            .Where(w => w.SalesOrderId == wo.SalesOrderId.Value
                && w.ItemId == wo.ItemId
                && w.Id != wo.Id
                && w.Status != WorkOrderStatus.Draft
                && w.Status != WorkOrderStatus.Cancelled)
            .ToList();

        // Per ERPNext PR #60647 (commit 025e87f906): filter other work orders by SalesOrderItemId when present
        if (wo.SalesOrderItemId.HasValue)
        {
            otherWos = otherWos.Where(w => w.SalesOrderItemId == wo.SalesOrderItemId.Value).ToList();
        }

        var orderedQtyAgainstSo = otherWos.Sum(w => GetWorkOrderQtyAgainstSalesOrder(w, forOpenWorkOrderQty: true));
        var totalQty = orderedQtyAgainstSo + (wo.Quantity - wo.ProcessLossQty);

        decimal soItemQty = 0m;
        if (wo.SalesOrderItemId.HasValue)
        {
            var row = so.Items.FirstOrDefault(i => i.Id == wo.SalesOrderItemId.Value);
            if (row != null) soItemQty = row.StockQty > 0 ? row.StockQty : row.Quantity;
        }
        else
        {
            soItemQty = so.Items.Where(i => i.ItemId == wo.ItemId).Sum(i => i.StockQty > 0 ? i.StockQty : i.Quantity);
        }

        var maxAllowed = soItemQty * (1m + overproductionPercentageForSalesOrder / 100m);
        if (totalQty > maxAllowed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.WorkOrderOverproduction)
                .WithData("totalQty", totalQty)
                .WithData("maxAllowed", maxAllowed)
                .WithData("salesOrderQty", soItemQty)
                .WithData("orderedQtyAgainstSo", orderedQtyAgainstSo)
                .WithData("detail", $"Cannot produce more than Sales Order quantity {soItemQty}.");
        }
    }

    /// <summary>
    /// Updates WorkOrderQty and ProducedQty on SalesOrderItem rows linked to this Sales Order.
    /// Per ERPNext PR #60647 (commits 5b66df2033 & 025e87f906).
    /// </summary>
    public async Task UpdateSalesOrderWorkOrderQtyAsync(
        Guid salesOrderId,
        IRepository<Sales.Entities.SalesOrder, Guid> salesOrderRepository,
        IRepository<WorkOrder, Guid> workOrderRepository)
    {
        var so = await salesOrderRepository.FindAsync(salesOrderId, includeDetails: true);
        if (so == null) return;

        var woQuery = await workOrderRepository.GetQueryableAsync();
        var submittedWos = woQuery
            .Where(w => w.SalesOrderId == salesOrderId
                && w.Status != WorkOrderStatus.Draft
                && w.Status != WorkOrderStatus.Cancelled)
            .ToList();

        foreach (var item in so.Items)
        {
            var matchingWos = submittedWos
                .Where(w => (w.SalesOrderItemId.HasValue && w.SalesOrderItemId.Value == item.Id)
                         || (!w.SalesOrderItemId.HasValue && w.ItemId == item.ItemId))
                .ToList();

            item.WorkOrderQty = matchingWos.Sum(w => GetWorkOrderQtyAgainstSalesOrder(w, forOpenWorkOrderQty: false));
            item.ProducedQty = matchingWos.Sum(w => w.ProducedQuantity);
        }

        await salesOrderRepository.UpdateAsync(so);
    }

    /// <summary>
    /// Distributes transferred quantity across Work Order required item rows matching the item and source warehouse.
    /// Matches rows with the same SourceWarehouseId first, then distributes proportionally by RequiredQuantity.
    /// If no rows match the warehouse, falls back to all rows of that item.
    /// Per ERPNext PR #60647 (commits 90bc4f1f68, a5ad71eb25, a036285538 / distribute_transfers_over_rows).
    /// </summary>
    public static void DistributeTransferredQuantity(
        WorkOrder wo,
        Guid itemId,
        Guid? sourceWarehouseId,
        decimal quantity,
        bool isDeduction = false)
    {
        var itemRows = wo.RequiredItems.Where(r => r.ItemId == itemId).ToList();
        if (!itemRows.Any()) return;

        var matchingRows = (sourceWarehouseId.HasValue
            ? itemRows.Where(r => r.SourceWarehouseId == sourceWarehouseId.Value).ToList()
            : new List<WorkOrderItem>());

        var targetRows = matchingRows.Count > 0 ? matchingRows : itemRows;
        var totalRequired = targetRows.Sum(r => r.RequiredQuantity);

        var remaining = quantity;
        for (int i = 0; i < targetRows.Count; i++)
        {
            var row = targetRows[i];
            decimal share;
            if (i == targetRows.Count - 1)
            {
                share = remaining;
            }
            else
            {
                share = totalRequired > 0
                    ? Math.Round(quantity * (row.RequiredQuantity / totalRequired), 4)
                    : 0m;
                remaining -= share;
            }

            if (isDeduction)
            {
                row.TransferredQuantity = Math.Max(0m, row.TransferredQuantity - share);
            }
            else
            {
                row.TransferredQuantity += share;
            }
        }
    }

    /// <summary>
    /// Returns the required-item id a Stock Entry row belongs to: the row's own item when the order requires it,
    /// else the original item an alternative was sent for. Per ERPNext, transfers are summed by
    /// <c>original_item or item_code</c>.
    /// </summary>
    public static Guid ResolveRequiredItemId(WorkOrder wo, Guid itemId, Guid? originalItemId)
        => originalItemId.HasValue
            && wo.RequiredItems.All(r => r.ItemId != itemId)
            && wo.RequiredItems.Any(r => r.ItemId == originalItemId.Value)
                ? originalItemId.Value
                : itemId;

    /// <summary>
    /// Computes the finished-good quantity covered by posted transfers.
    /// Per ERPNext <c>RequiredItemsService.recompute_material_transferred_for_manufacturing</c>: the sum of the
    /// entries' finished-good quantity when every entry states one; otherwise the smallest covered fraction over
    /// all required items, so a partly supplied order is not taken as fully supplied. Job Card transfers cover one
    /// operation each, so they always use the fraction.
    /// </summary>
    public static decimal CalculateMaterialTransferredForManufacturing(
        WorkOrder wo, IReadOnlyCollection<StockEntry> postedTransfers)
    {
        var transfers = postedTransfers.Where(e => !e.IsReturn).ToList();
        var orderTransfers = transfers.Where(e => !e.JobCardId.HasValue && !e.IsAdditionalTransferEntry).ToList();
        var statedQty = orderTransfers.Sum(e => e.FgCompletedQty);

        if (statedQty > 0
            && transfers.All(e => !e.JobCardId.HasValue)
            && orderTransfers.All(e => e.FgCompletedQty > 0))
        {
            return Math.Round(statedQty, 4);
        }

        var requiredByItem = wo.RequiredItems
            .Where(r => !r.IsAdditionalItem && r.RequiredQuantity > 0)
            .GroupBy(r => r.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.RequiredQuantity));
        if (requiredByItem.Count == 0) return Math.Round(statedQty, 4);

        var transferredByItem = transfers
            .SelectMany(e => e.Items)
            .GroupBy(i => ResolveRequiredItemId(wo, i.ItemId, i.OriginalItemId))
            .ToDictionary(g => g.Key, g => g.Sum(i => i.StockQty > 0 ? i.StockQty : i.Quantity));

        var coveredFraction = requiredByItem.Min(r => transferredByItem.GetValueOrDefault(r.Key) / r.Value);
        return Math.Round(Math.Max(Math.Min(coveredFraction, 1m) * wo.Quantity, statedQty), 4);
    }

    /// <summary>
    /// Recomputes <see cref="WorkOrder.MaterialTransferred"/> and the status it drives from the posted
    /// Material Transfer for Manufacture entries. Corrective Job Card transfers do not count (ERPNext PR #58091).
    /// </summary>
    /// <param name="currentStockEntry">The entry being posted or cancelled, whose new state may not be saved yet.</param>
    public async Task RefreshMaterialTransferredAsync(
        WorkOrder wo,
        IRepository<StockEntry, Guid> stockEntryRepository,
        IRepository<JobCard, Guid>? jobCardRepository = null,
        StockEntry? currentStockEntry = null)
    {
        if (wo.SkipTransfer) return;

        var workOrderId = wo.Id;
        var transfers = (await stockEntryRepository.GetListAsync(
                e => e.WorkOrderId == workOrderId
                    && e.EntryType == StockEntryType.MaterialTransferForManufacture
                    && e.Status == Core.DocumentStatus.Posted,
                includeDetails: true))
            .Where(e => currentStockEntry == null || e.Id != currentStockEntry.Id)
            .ToList();
        if (currentStockEntry is { EntryType: StockEntryType.MaterialTransferForManufacture, Status: Core.DocumentStatus.Posted })
        {
            transfers.Add(currentStockEntry);
        }

        var hasStartedOperations = false;
        if (jobCardRepository != null)
        {
            var jobCards = await jobCardRepository.GetListAsync(j => j.WorkOrderId == workOrderId);
            var correctiveIds = jobCards.Where(j => j.IsCorrective).Select(j => j.Id).ToHashSet();
            transfers.RemoveAll(e => e.JobCardId.HasValue && correctiveIds.Contains(e.JobCardId.Value));
            hasStartedOperations = jobCards.Any(j => !j.IsCorrective
                && j.Status is JobCardStatus.WorkInProgress or JobCardStatus.Completed or JobCardStatus.OnHold);
        }

        wo.SetMaterialTransferred(
            CalculateMaterialTransferredForManufacturing(wo, transfers),
            hasRequestedTransfer: transfers.Any(e => !e.IsReturn && e.Items.Any(i => i.MaterialRequestItemId.HasValue)),
            hasStartedOperations: hasStartedOperations);
    }

    /// <summary>
    /// Material still to be asked for, one line per item: the item's share for <paramref name="fraction"/> of the
    /// order, at most what is not yet transferred, requested or picked. Whole-number units round up within that
    /// limit. Per ERPNext <c>work_order/mapper.py _allocate_material_demand</c>, merged per item as a Material
    /// Request does not repeat items.
    /// </summary>
    public static List<(Guid ItemId, string ItemName, decimal Quantity)> CalculatePendingMaterialDemand(
        WorkOrder wo,
        IReadOnlyDictionary<Guid, decimal> requestedOrPickedByItem,
        decimal fraction,
        Func<Guid, bool> isWholeNumberItem)
    {
        var demand = new List<(Guid ItemId, string ItemName, decimal Quantity)>();
        foreach (var rows in wo.RequiredItems.GroupBy(r => r.ItemId))
        {
            var required = rows.Sum(r => r.RequiredQuantity);
            if (required <= 0) continue;

            var pending = Math.Round(
                required - rows.Sum(r => r.TransferredQuantity) - requestedOrPickedByItem.GetValueOrDefault(rows.Key), 4);
            var wanted = isWholeNumberItem(rows.Key)
                ? Math.Ceiling(Math.Round(required * fraction, 9))
                : Math.Round(required * fraction, 4);

            var quantity = Math.Min(wanted, pending);
            if (quantity > 0) demand.Add((rows.Key, rows.First().ItemName, quantity));
        }

        return demand;
    }

    /// <summary>
    /// Refuses to manufacture more than the transferred material covers, so BOM backflush does not take other
    /// orders' stock from a shared WIP warehouse. Per ERPNext
    /// <c>ManufactureStockEntry.validate_qty_against_transferred_qty</c>.
    /// </summary>
    public static void ValidateQtyAgainstTransferredQty(
        WorkOrder wo, decimal fgCompletedQty, decimal overproductionPercentage, bool transferAgainstJobCard = false)
    {
        if (wo.SkipTransfer || wo.TrackSemiFinishedGoods || transferAgainstJobCard || wo.MaterialTransferred <= 0) return;

        var allowedQty = Math.Round(
            wo.MaterialTransferred + wo.Quantity * overproductionPercentage / 100m
                - wo.ProducedQuantity - wo.ProcessLossQty, 4);
        if (Math.Round(fgCompletedQty, 4) > allowedQty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Quantity to manufacture ({fgCompletedQty:0.####}) cannot be more than {allowedQty:0.####}, the quantity transferred to Work Order {wo.WorkOrderNumber} that is not yet produced.");
        }
    }

    /// <summary>
    /// Distributes consumed quantity across Work Order required item rows matching the item and source warehouse.
    /// Matches rows with the same SourceWarehouseId first, then distributes proportionally by RequiredQuantity.
    /// If no rows match the warehouse, falls back to all rows of that item.
    /// Per ERPNext PR #60647 (commits 8c663d9608, 4d809d375a, 260b828b09 / _consumed_qty_by_item and distribute_over_rows).
    /// </summary>
    public static void DistributeConsumedQuantity(
        WorkOrder wo,
        Guid itemId,
        Guid? sourceWarehouseId,
        decimal quantity,
        bool isDeduction = false)
    {
        var itemRows = wo.RequiredItems.Where(r => r.ItemId == itemId).ToList();
        if (!itemRows.Any()) return;

        var matchingRows = (sourceWarehouseId.HasValue
            ? itemRows.Where(r => r.SourceWarehouseId == sourceWarehouseId.Value).ToList()
            : new List<WorkOrderItem>());

        var targetRows = matchingRows.Count > 0 ? matchingRows : itemRows;
        var totalRequired = targetRows.Sum(r => r.RequiredQuantity);

        var remaining = quantity;
        for (int i = 0; i < targetRows.Count; i++)
        {
            var row = targetRows[i];
            decimal share;
            if (i == targetRows.Count - 1)
            {
                share = remaining;
            }
            else
            {
                share = totalRequired > 0
                    ? Math.Round(quantity * (row.RequiredQuantity / totalRequired), 4)
                    : 0m;
                remaining -= share;
            }

            if (isDeduction)
            {
                row.ConsumedQuantity = Math.Max(0m, row.ConsumedQuantity - share);
            }
            else
            {
                row.ConsumedQuantity += share;
            }
        }
    }

    /// <summary>
    /// Validates serial number series and automatic batch creation settings when
    /// MakeSerialNoBatchFromWorkOrder is enabled in Manufacturing Settings.
    /// Per ERPNext PR #62430 (commits 52f1f5268c &amp; 5fe3b81f32).
    /// </summary>
    public async Task ValidateSerialAndBatchRequirementsAsync(WorkOrder workOrder)
    {
        var settings = await _settingsRepository.FindAsync(s => s.CompanyId == workOrder.CompanyId);
        if (settings == null || !settings.MakeSerialNoBatchFromWorkOrder)
            return;

        var item = await _itemRepository.GetAsync(workOrder.ItemId);

        if (item.HasBatchNo && !item.CreateNewBatch)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Set Automatically Create New Batch in Item '{item.ItemCode}' or disable Make Serial No / Batch from Work Order in Manufacturing Settings.");
        }

        if (item.HasSerialNo && string.IsNullOrWhiteSpace(item.SerialNoSeries))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Set Serial No Series in Item '{item.ItemCode}' or disable Make Serial No / Batch from Work Order in Manufacturing Settings.");
        }
    }

    /// <summary>
    /// Returns true when a Job Card produces a semi-finished intermediate good rather than the Work Order's final finished good.
    /// Per ERPNext PR #68701 (commit a96f709df4 / operations_cost.makes_semi_finished_good).
    /// </summary>
    public static bool MakesSemiFinishedGood(Guid workOrderItemId, Guid? jobCardFinishedGoodItemId)
    {
        return jobCardFinishedGoodItemId.HasValue && jobCardFinishedGoodItemId.Value != workOrderItemId;
    }

    /// <summary>
    /// Calculates the maximum completed operation quantity eligible to absorb Work Order corrective operation cost.
    /// Per ERPNext PR #68701 (commit ac5cc09181 / operations_cost._max_operation_quantity): when
    /// <see cref="WorkOrder.TrackSemiFinishedGoods"/> is enabled, only Job Cards producing the Work Order's final
    /// finished good (<see cref="WorkOrder.ItemId"/>) are counted.
    /// </summary>
    public static decimal CalculateMaxOperationQuantity(
        WorkOrder workOrder,
        IEnumerable<JobCard> submittedJobCards)
    {
        var eligible = submittedJobCards
            .Where(jc => jc.WorkOrderId == workOrder.Id
                && jc.Status == JobCardStatus.Completed
                && !jc.IsCorrective);

        if (workOrder.TrackSemiFinishedGoods)
        {
            eligible = eligible.Where(jc => jc.FinishedGoodItemId == workOrder.ItemId);
        }

        var perOperationTotals = eligible
            .GroupBy(jc => jc.OperationId)
            .Select(g => g.Sum(jc => jc.CompletedQty))
            .ToList();

        return perOperationTotals.Count > 0 ? perOperationTotals.Min() : 0m;
    }

    /// <summary>
    /// Computes the corrective operation cost to allocate onto a Manufacture Stock Entry.
    /// Per ERPNext PR #68701 (commits a96f709df4, ac5cc09181): skips semi-finished good entries and spreads
    /// remaining corrective cost strictly over finished good units.
    /// </summary>
    public static decimal CalculateCorrectiveOperationCostForManufacture(
        WorkOrder workOrder,
        decimal correctiveOperationCost,
        decimal utilisedCorrectiveCost,
        decimal fgCompletedQty,
        IEnumerable<JobCard> submittedJobCards,
        JobCard? currentJobCard = null,
        bool correctiveCostEnabled = true,
        int precision = 4)
    {
        if (!correctiveCostEnabled || correctiveOperationCost <= 0m || fgCompletedQty <= 0m)
        {
            return 0m;
        }

        if (MakesSemiFinishedGood(workOrder.ItemId, currentJobCard?.FinishedGoodItemId))
        {
            return 0m;
        }

        var remaining = Math.Max(0m, correctiveOperationCost - utilisedCorrectiveCost);
        if (remaining <= 0m)
        {
            return 0m;
        }

        var maxQty = CalculateMaxOperationQuantity(workOrder, submittedJobCards) - workOrder.ProducedQuantity;
        if (maxQty <= 0m)
        {
            maxQty = fgCompletedQty;
        }

        return Math.Round((remaining / maxQty) * fgCompletedQty, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Allocates Work Order operation costs onto a Manufacture Stock Entry per ERPNext PR #67334
    /// (commits 437afa2d63, d51959d7a4, 205f50785b in <c>bom/services/operations_cost.py</c>):
    /// - Resolves operating components from <c>Workstation</c> when assigned, or from <c>WorkstationType</c>
    ///   when an operation is planned on a Workstation Type without a specific Workstation.
    /// - Operations whose workstation/type has no positive-rate operating components are collected in
    ///   <c>withoutComponents</c>; when at least one operation adds component-wise costs, those remaining
    ///   operations are still booked as per-operation operating cost rows instead of being silently dropped.
    /// - When no operation has positive-rate operating components, returns per-operation cost entries for all
    ///   operations with positive <c>ActualOperationTime</c>.
    /// </summary>
    public static IReadOnlyList<WorkOrderOperationCostEntry> CalculateOperationOperatingCosts(
        IEnumerable<WorkOrderOperationCostInput> operations,
        Func<Guid, IReadOnlyList<(string Component, decimal OperatingCost, Guid? AccountId)>>? getWorkstationComponents,
        Func<Guid, IReadOnlyList<(string Component, decimal OperatingCost, Guid? AccountId)>>? getWorkstationTypeComponents,
        Guid? defaultOperatingExpenseAccountId = null,
        Guid? filterOperationId = null,
        int precision = 4)
    {
        var entries = new List<WorkOrderOperationCostEntry>();
        var withoutComponents = new List<WorkOrderOperationCostInput>();
        var componentCostAdded = false;

        foreach (var op in operations ?? Array.Empty<WorkOrderOperationCostInput>())
        {
            if (filterOperationId.HasValue && op.OperationId != filterOperationId.Value)
                continue;
            if (op.ActualOperationTime <= 0m)
                continue;

            IReadOnlyList<(string Component, decimal OperatingCost, Guid? AccountId)> rawComponents =
                op.WorkstationId.HasValue && getWorkstationComponents != null
                    ? getWorkstationComponents(op.WorkstationId.Value)
                    : (op.WorkstationTypeId.HasValue && getWorkstationTypeComponents != null
                        ? getWorkstationTypeComponents(op.WorkstationTypeId.Value)
                        : Array.Empty<(string, decimal, Guid?)>());

            var positiveComponents = rawComponents
                .Where(c => c.OperatingCost > 0m)
                .ToList();

            var totalComponentRate = positiveComponents.Sum(c => c.OperatingCost);
            if (positiveComponents.Count == 0 || op.ActualOperatingCost <= 0m || totalComponentRate <= 0m)
            {
                withoutComponents.Add(op);
                continue;
            }

            var componentAmounts = SplitAmountByComponentRates(
                op.ActualOperatingCost,
                positiveComponents.Select(c => c.OperatingCost).ToList(),
                precision);

            for (var idx = 0; idx < positiveComponents.Count; idx++)
            {
                var comp = positiveComponents[idx];
                var share = componentAmounts[idx];
                if (share > 0m)
                {
                    entries.Add(new WorkOrderOperationCostEntry(
                        op.OperationId,
                        op.OperationName,
                        comp.Component,
                        comp.AccountId ?? defaultOperatingExpenseAccountId,
                        share,
                        IsComponentWise: true));
                    componentCostAdded = true;
                }
            }
        }

        // Per PR #67334: whether component-wise costs were added on sibling operations or not,
        // operations without positive-rate components are still costed per operation.
        var fallbackOps = componentCostAdded ? withoutComponents : withoutComponents;
        foreach (var op in fallbackOps)
        {
            if (op.ActualOperatingCost > 0m)
            {
                entries.Add(new WorkOrderOperationCostEntry(
                    op.OperationId,
                    op.OperationName,
                    OperatingComponent: null,
                    defaultOperatingExpenseAccountId,
                    Math.Round(op.ActualOperatingCost, precision, MidpointRounding.AwayFromZero),
                    IsComponentWise: false));
            }
        }

        return entries;
    }

    /// <summary>
    /// Splits an operation's operating cost across workstation components by rate, rounding on the
    /// running cumulative total so component shares ALWAYS sum to the rounded total amount
    /// per ERPNext PR #67807 (<c>bom/services/operations_cost.py: _split_by_component_rate</c>).
    /// </summary>
    public static List<decimal> SplitAmountByComponentRates(
        decimal totalAmount,
        IReadOnlyList<decimal> componentRates,
        int precision = 2)
    {
        var shares = new List<decimal>(componentRates.Count);
        var totalRate = componentRates.Sum();
        if (totalRate <= 0m || componentRates.Count == 0)
        {
            for (var i = 0; i < componentRates.Count; i++)
                shares.Add(0m);
            return shares;
        }

        decimal allocated = 0m;
        decimal cumulativeRate = 0m;
        foreach (var rate in componentRates)
        {
            cumulativeRate += rate;
            var cumulativeAmount = Math.Round(
                totalAmount * cumulativeRate / totalRate,
                precision,
                MidpointRounding.AwayFromZero);
            var share = Math.Round(cumulativeAmount - allocated, precision, MidpointRounding.AwayFromZero);
            shares.Add(share);
            allocated = cumulativeAmount;
        }

        return shares;
    }

    /// <summary>
    /// Determines whether a Stock Entry counts toward the Work Order's Pick List transfer check:
    /// requires a submitted, non-return, non-additional <see cref="StockEntryType.MaterialTransferForManufacture"/>
    /// with <c>fgCompletedQty == 0</c> and no linked <c>jobCardId</c>, so additional transfer entries do not
    /// skew Pick List required-item checks.
    /// Per ERPNext commit <c>2511433013</c> (<c>work_order/services/required_items.py</c>).
    /// </summary>
    public static bool IsEligibleForWorkOrderPickListTransferCheck(
        bool isSubmitted,
        StockEntryType entryType,
        bool isReturn,
        bool isAdditionalTransferEntry,
        decimal fgCompletedQty,
        Guid? jobCardId)
    {
        return isSubmitted
            && entryType == StockEntryType.MaterialTransferForManufacture
            && !isReturn
            && !isAdditionalTransferEntry
            && fgCompletedQty == 0m
            && !jobCardId.HasValue;
    }

    /// <summary>
    /// Computes the proposed BOM-based Material Consumption quantity for a Work Order by flooring
    /// <c>min(leftForQty, workOrderQty - producedQty - processLossQty)</c> at <paramref name="qtyPrecision"/>
    /// (rounding down, never up) so the consumption proposal never requests more than remains unconsumed.
    /// Per ERPNext commit <c>9ebd625556</c> (<c>work_order/mapper.py</c>).
    /// </summary>
    public static decimal CalculatePendingConsumptionQtyBasedOnBom(
        decimal leftForQty,
        decimal workOrderQty,
        decimal producedQty,
        decimal processLossQty,
        int qtyPrecision = 4)
    {
        var pendingToProduce = workOrderQty - producedQty - processLossQty;
        var raw = Math.Min(leftForQty, pendingToProduce);
        if (raw <= 0m)
        {
            return 0m;
        }

        var step = 1m;
        for (var i = 0; i < qtyPrecision; i++)
        {
            step *= 10m;
        }

        var scaled = Math.Round(raw * step, 9, MidpointRounding.AwayFromZero);
        return Math.Max(Math.Floor(scaled) / step, 0m);
    }

    /// <summary>
    /// Computes planned operation time per unit for a Work Order operation per ERPNext PR #67331
    /// (<c>work_order/services/operations.py: get_operation_time_per_unit</c>):
    /// treats the operation as per-batch when EITHER the Operation master has
    /// <c>create_job_card_based_on_batch_size</c> OR the BOM row has <c>set_cost_based_on_bom_qty</c>.
    /// </summary>
    public static decimal CalculateOperationTimePerUnit(
        decimal timeInMins,
        decimal qty,
        decimal units,
        bool exploded,
        bool operationBatchSizeFlag,
        bool setCostBasedOnBomQty,
        decimal batchSize)
    {
        var isPerBatch = operationBatchSizeFlag || setCostBasedOnBomQty;
        if (isPerBatch && batchSize > 0m)
        {
            return timeInMins * units / batchSize;
        }

        if (exploded)
        {
            return timeInMins * qty;
        }

        return qty > 0m ? timeInMins / qty : 0m;
    }

    /// <summary>
    /// Computes scheduled operation duration for a Production Plan item quantity
    /// per ERPNext PR #68876 (<c>manufacturing/scheduling/loaders.py: get_operation_duration</c>):
    /// returns fixed time verbatim when <paramref name="fixedTime"/> is set, otherwise scales
    /// <see cref="CalculateOperationTimePerUnit"/> by <paramref name="qty"/> so batch-based operations
    /// schedule per batch rather than dividing by BOM quantity.
    /// </summary>
    public static decimal CalculatePlannedOperationDuration(
        decimal timeInMins,
        decimal qty,
        decimal bomQty,
        bool fixedTime,
        bool isBatchBased,
        decimal batchSize,
        bool setCostBasedOnBomQty = false)
    {
        if (fixedTime)
            return timeInMins;

        return CalculateOperationTimePerUnit(
            timeInMins,
            qty: bomQty,
            units: 1m,
            exploded: false,
            operationBatchSizeFlag: isBatchBased,
            setCostBasedOnBomQty: setCostBasedOnBomQty,
            batchSize: batchSize) * qty;
    }

    /// <summary>
    /// Computes the remaining produced FG quantity available for either Disassembly or Alternative FG Conversion
    /// on a Work Order per ERPNext PR #67345 (<c>get_available_fg_qty</c>):
    /// subtracts BOTH <paramref name="disassembledQty"/> and <paramref name="convertedFgQty"/> from
    /// <paramref name="producedQty"/>, rounded to <paramref name="precision"/>.
    /// </summary>
    public static decimal CalculateAvailableFgQtyForDisassemblyOrConversion(
        decimal producedQty,
        decimal disassembledQty,
        decimal convertedFgQty,
        int precision = 3)
    {
        var available = producedQty - disassembledQty - convertedFgQty;
        return Math.Max(0m, Math.Round(available, precision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Validates that a Work Order disassembly request does not exceed the produced FG quantity
    /// that has neither been disassembled nor converted to an alternative item (ERPNext PR #67345).
    /// </summary>
    public static void ValidateCanDisassembleFgQty(
        decimal requestedQty,
        decimal producedQty,
        decimal alreadyDisassembledQty,
        decimal convertedFgQty,
        int precision = 3)
    {
        var available = CalculateAvailableFgQtyForDisassemblyOrConversion(
            producedQty, alreadyDisassembledQty, convertedFgQty, precision);
        var roundedRequested = Math.Round(requestedQty, precision, MidpointRounding.AwayFromZero);
        if (roundedRequested > available)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot disassemble more than the produced quantity that is not converted to an alternative item.");
        }
    }

    /// <summary>
    /// Proposes the FG quantity still eligible for a BOM-based Material Consumption Stock Entry
    /// per ERPNext PR #67348 (<c>work_order/mapper.py: get_pending_consumption_qty_based_on_bom</c>):
    /// aggregates rows sharing the same item, bounds by materials remaining for the order
    /// (<c>RequiredQty</c> when <paramref name="skipTransfer"/> else <c>TransferredQty</c>, minus <c>ConsumedQty</c>),
    /// caps at <c>workOrderQty - producedQty - processLossQty</c>, and rounds DOWN to
    /// <paramref name="qtyPrecision"/> so the proposal never requires more material than is left.
    /// </summary>
    public static decimal CalculateBomBasedPendingConsumptionQty(
        decimal workOrderQty,
        decimal producedQty,
        decimal processLossQty,
        bool skipTransfer,
        IReadOnlyList<(Guid ItemId, decimal RequiredQty, decimal TransferredQty, decimal ConsumedQty, bool IncludeInManufacturing, bool IsAdditionalItem)> requiredItems,
        int qtyPrecision = 2)
    {
        if (workOrderQty <= 0m || requiredItems == null || requiredItems.Count == 0)
            return 0m;

        var materials = new Dictionary<Guid, (decimal LeftQty, decimal RequiredQty)>();
        foreach (var row in requiredItems)
        {
            if (!(row.IncludeInManufacturing || row.IsAdditionalItem) || row.RequiredQty <= 0m)
                continue;

            var basis = skipTransfer ? row.RequiredQty : row.TransferredQty;
            var left = basis - row.ConsumedQty;
            var prev = materials.TryGetValue(row.ItemId, out var existing) ? existing : (LeftQty: 0m, RequiredQty: 0m);
            materials[row.ItemId] = (prev.LeftQty + left, prev.RequiredQty + row.RequiredQty);
        }

        if (materials.Count == 0)
            return 0m;

        var leftForQty = materials.Values.Min(m => m.LeftQty * workOrderQty / m.RequiredQty);
        var pendingToProduce = workOrderQty - producedQty - processLossQty;
        var raw = Math.Min(leftForQty, pendingToProduce);

        // Round down with 9-decimal noise guard so proposal never exceeds available materials
        var step = (decimal)Math.Pow(10, qtyPrecision);
        var floored = Math.Floor(Math.Round(raw * step, 9, MidpointRounding.AwayFromZero)) / step;
        return Math.Max(floored, 0m);
    }

    /// <summary>
    /// Computes a Work Order's <c>material_transferred_for_manufacturing</c> when Pick List transfers
    /// (with <c>fg_completed_qty == 0</c>) coexist with direct Stock Entry transfers
    /// per ERPNext PR #67344 (<c>work_order/services/required_items.py</c>):
    /// - Returns <c>null</c> when operations transfer material against Job Cards (caller leaves field unchanged).
    /// - Preserves <paramref name="sumDirectFgCompletedQty"/> when only direct transfers exist (no Pick List transfers).
    /// - Otherwise combines both by taking <c>max(min(minItemFraction, 1) * workOrderQty, sumDirectFgCompletedQty)</c>.
    /// </summary>
    public static decimal? CalculateMaterialTransferredForManufacturing(
        decimal workOrderQty,
        decimal sumDirectFgCompletedQty,
        bool hasPickListTransferWithoutForQty,
        IReadOnlyList<(Guid ItemId, decimal RequiredQty, decimal TransferredQty)> requiredItems,
        bool hasOperationsWithJobCardTransfer = false,
        int precision = 3)
    {
        if (hasOperationsWithJobCardTransfer)
        {
            return null;
        }

        if (sumDirectFgCompletedQty > 0m && !hasPickListTransferWithoutForQty)
        {
            return Math.Round(sumDirectFgCompletedQty, precision, MidpointRounding.AwayFromZero);
        }

        if (workOrderQty <= 0m || requiredItems == null || requiredItems.Count == 0)
        {
            return Math.Round(Math.Max(sumDirectFgCompletedQty, 0m), precision, MidpointRounding.AwayFromZero);
        }

        var totalsByItem = new Dictionary<Guid, (decimal Required, decimal Transferred)>();
        foreach (var row in requiredItems)
        {
            if (row.RequiredQty <= 0m)
            {
                continue;
            }

            var prev = totalsByItem.TryGetValue(row.ItemId, out var existing) ? existing : (Required: 0m, Transferred: 0m);
            totalsByItem[row.ItemId] = (prev.Required + row.RequiredQty, prev.Transferred + row.TransferredQty);
        }

        if (totalsByItem.Count == 0)
        {
            return Math.Round(Math.Max(sumDirectFgCompletedQty, 0m), precision, MidpointRounding.AwayFromZero);
        }

        var minFraction = totalsByItem.Values.Min(t => t.Transferred / t.Required);
        if (minFraction > 1m)
        {
            minFraction = 1m;
        }
        else if (minFraction < 0m)
        {
            minFraction = 0m;
        }

        var combined = Math.Max(minFraction * workOrderQty, sumDirectFgCompletedQty);
        return Math.Round(combined, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes the full planned time span <c>(MinStart, MaxEnd)</c> for a Work Order operation across
    /// multiple batch Job Cards per ERPNext PR #67470 (<c>work_order/services/operations.py: set_batch_operation_time</c>):
    /// batch cards may be scheduled out of chronological order, so the operation spans from the earliest card start
    /// to the latest card end rather than adopting only the last card's window.
    /// </summary>
    public static (DateTime PlannedStartTime, DateTime PlannedEndTime)? CalculateBatchOperationSpan(
        IReadOnlyList<(DateTime PlannedStartTime, DateTime PlannedEndTime)>? cardTimes)
    {
        if (cardTimes == null || cardTimes.Count == 0)
        {
            return null;
        }

        if (cardTimes.Count == 1)
        {
            return cardTimes[0];
        }

        var minStart = cardTimes.Min(c => c.PlannedStartTime);
        var maxEnd = cardTimes.Max(c => c.PlannedEndTime);
        return (minStart, maxEnd);
    }

    /// <summary>
    /// Determines whether the Work Order "Finish" action should be shown per ERPNext PR #65928
    /// (<c>work_order.js</c>):
    /// - When <paramref name="skipTransfer"/> is false: requires positive
    ///   <paramref name="materialTransferredForManufacturing"/> AND
    ///   <c>Round(materialTransferredForManufacturing - producedQty - processLossQty, qtyPrecision) &gt; 0</c>.
    /// - When <paramref name="skipTransfer"/> is true: checks
    ///   <c>Round(quantity * (1 + overproductionPercentage / 100) - producedQty - processLossQty, qtyPrecision) &gt; 0</c>.
    /// </summary>
    public static bool ShouldShowFinishButton(
        decimal quantity,
        decimal materialTransferredForManufacturing,
        decimal producedQty,
        decimal processLossQty,
        bool skipTransfer,
        decimal overproductionPercentage = 0m,
        int qtyPrecision = 4)
    {
        if (!skipTransfer)
        {
            if (materialTransferredForManufacturing <= 0m)
            {
                return false;
            }

            var remaining = Math.Round(
                materialTransferredForManufacturing - producedQty - processLossQty,
                qtyPrecision,
                MidpointRounding.AwayFromZero);
            return remaining > 0m;
        }

        var maxAllowed = quantity * (1m + Math.Max(0m, overproductionPercentage) / 100m);
        var remainingWithoutTransfer = Math.Round(
            maxAllowed - producedQty - processLossQty,
            qtyPrecision,
            MidpointRounding.AwayFromZero);
        return remainingWithoutTransfer > 0m;
    }

    /// <summary>
    /// Computes <c>material_transferred_for_manufacturing</c> when a Work Order has mixed material transfers
    /// (both <c>fg_completed_qty &gt; 0</c> direct entries and <c>fg_completed_qty == 0</c> row-only transfers)
    /// per ERPNext PR #67344 (<c>required_items.py: update_material_transferred_for_manufacturing</c>):
    /// - When only direct transfers exist (<paramref name="sumFgCompletedQty"/> &gt; 0 and
    ///   !<paramref name="hasTransferWithoutForQuantity"/>), preserves <paramref name="sumFgCompletedQty"/>.
    /// - Otherwise takes <c>Max(Min(minItemFraction, 1) * workOrderQty, sumFgCompletedQty)</c>.
    /// </summary>
    public static decimal CalculateMixedMaterialTransferredForManufacturing(
        decimal workOrderQty,
        decimal sumFgCompletedQty,
        bool hasTransferWithoutForQuantity,
        IReadOnlyList<(decimal RequiredQty, decimal TransferredQty)>? requiredItems,
        int precision = 4)
    {
        if (sumFgCompletedQty > 0m && !hasTransferWithoutForQuantity)
        {
            return Math.Round(sumFgCompletedQty, precision, MidpointRounding.AwayFromZero);
        }

        if (requiredItems == null || requiredItems.Count == 0)
        {
            return Math.Round(sumFgCompletedQty, precision, MidpointRounding.AwayFromZero);
        }

        var positiveRows = requiredItems.Where(r => r.RequiredQty > 0m).ToList();
        if (positiveRows.Count == 0)
        {
            return Math.Round(sumFgCompletedQty, precision, MidpointRounding.AwayFromZero);
        }

        var minFraction = positiveRows.Min(r => r.TransferredQty / r.RequiredQty);
        minFraction = Math.Min(Math.Max(minFraction, 0m), 1m);
        var transferred = Math.Max(minFraction * workOrderQty, sumFgCompletedQty);
        return Math.Round(transferred, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes the stock quantity reserved for production by a single Work Order required-item row
    /// per ERPNext PR #67450 (<c>work_order/services/reservation.py: _production_reserved_qty_field</c>):
    /// - When <paramref name="skipTransfer"/> is false: reserves <c>requiredQty - transferredQty</c>, floored at <c>0</c>.
    /// - When <paramref name="skipTransfer"/> is true: reserves <c>requiredQty - consumedQty</c>, floored at <c>0</c>
    ///   so over-consumed rows never contribute negative reservation to Bin totals.
    /// - Caps the result at <c>max(0, requiredQty - subcontractedQty)</c> because subcontracted takeover belongs to the
    ///   Subcontracting Order's demand.
    /// </summary>
    public static decimal CalculateProductionReservedQtyForItem(
        bool skipTransfer,
        decimal requiredQty,
        decimal transferredQty,
        decimal consumedQty,
        decimal subcontractedQty = 0m)
    {
        decimal baseReserved;
        if (!skipTransfer)
        {
            baseReserved = transferredQty > requiredQty ? 0m : requiredQty - transferredQty;
        }
        else
        {
            baseReserved = consumedQty > requiredQty ? 0m : requiredQty - consumedQty;
        }

        var notSubcontracted = requiredQty - subcontractedQty;
        if (notSubcontracted <= 0m)
        {
            return 0m;
        }

        return notSubcontracted < baseReserved ? notSubcontracted : baseReserved;
    }

    /// <summary>
    /// Determines whether a Work Order may launch a Stock Entry and resolves the effective <c>qty</c>
    /// per ERPNext PR #65961 (<c>work_order.js: make_se</c>):
    /// when <paramref name="isMaterialTransferForManufacture"/> is true and <paramref name="maxTransferableQty"/> &lt;= 0
    /// (all FG-proportional qty was already transferred, leaving only partial/leftover required items),
    /// permits launching the transfer entry even when <paramref name="requestedQty"/> is 0.
    /// </summary>
    public static (bool CanCreate, decimal EffectiveQty) ResolveMaterialTransferStockEntryCreation(
        bool isMaterialTransferForManufacture,
        decimal requestedQty,
        decimal maxTransferableQty)
    {
        var onlyLeftoverItemsPending = isMaterialTransferForManufacture && maxTransferableQty <= 0m;
        if (requestedQty > 0m || onlyLeftoverItemsPending)
        {
            return (true, requestedQty > 0m ? requestedQty : 0m);
        }

        return (false, 0m);
    }

    /// <summary>
    /// Resolves the allowed maximum, default input quantity, and default finished-good quantity for the Work Order
    /// Stock Entry quantity prompt per ERPNext PR #66259 (<c>work_order.js: show_prompt_for_qty_input</c>):
    /// - For <c>Manufacture</c>, subtracts <paramref name="processLossQty"/> from <paramref name="baseMaxQty"/> (floored at 0).
    /// - Adds overproduction allowance only when <paramref name="hasExplicitCallerQty"/> is false (explicit caller qty is already capped).
    /// - Uses <c>allowedQty</c> as <c>DefaultQty</c> when <c>max</c> is 0 and only overproduction allowance remains.
    /// </summary>
    public static (decimal AllowedQty, decimal DefaultQty, decimal DefaultFinishedGoodQty) ResolveManufacturePromptQuantities(
        bool isManufacturePurpose,
        decimal baseMaxQty,
        decimal workOrderQty,
        decimal overproductionPercentage,
        decimal processLossQty = 0m,
        decimal pendingOperationProcessLoss = 0m,
        bool hasExplicitCallerQty = false,
        int qtyPrecision = 4)
    {
        var max = baseMaxQty;
        if (isManufacturePurpose)
        {
            max = Math.Round(Math.Max(max - processLossQty, 0m), qtyPrecision, MidpointRounding.AwayFromZero);
        }

        var allowance = hasExplicitCallerQty ? 0m : (workOrderQty * overproductionPercentage) / 100m;
        var allowedQty = Math.Round(max + allowance, qtyPrecision, MidpointRounding.AwayFromZero);
        var defaultQty = max > 0m ? max : allowedQty;
        var pendingLoss = isManufacturePurpose ? pendingOperationProcessLoss : 0m;
        var defaultFgQty = Math.Round(Math.Max(defaultQty - pendingLoss, 0m), qtyPrecision, MidpointRounding.AwayFromZero);

        return (allowedQty, defaultQty, defaultFgQty);
    }

    /// <summary>
    /// Aggregates Work Order net transferred quantities per <c>(BomItemId, WarehouseId, OperationRowId)</c>
    /// accounting for Job Card component returns per ERPNext PR #68916
    /// (<c>required_items.py: _material_transfer_filter</c> / <c>_signed_transfer_qty</c>):
    /// - Non-Job-Card return entries (<c>IsReturn &amp;&amp; !HasJobCard</c>) are excluded from transferred qty
    ///   (tracked separately as Work Order returns).
    /// - Job Card return entries (<c>IsReturn &amp;&amp; HasJobCard</c>) subtract their <c>TransferQty</c>
    ///   against <c>TargetWarehouseId</c> (the source warehouse the material was returned to), while
    ///   forward transfers add against <c>SourceWarehouseId</c>.
    /// </summary>
    public static Dictionary<(Guid BomItemId, Guid? WarehouseId, Guid? OperationRowId), decimal>
        AggregateWorkOrderTransferredQtyWithJobCardReturns(
            IEnumerable<(Guid ItemId, Guid? OriginalItemId, Guid? SourceWarehouseId, Guid? TargetWarehouseId, Guid? OperationRowId, decimal TransferQty, bool IsReturn, bool HasJobCard)>? entries)
    {
        var result = new Dictionary<(Guid BomItemId, Guid? WarehouseId, Guid? OperationRowId), decimal>();
        if (entries == null)
        {
            return result;
        }

        foreach (var e in entries)
        {
            // Non-Job-Card returns belong to Work Order returned_qty, not transferred_qty
            if (e.IsReturn && !e.HasJobCard)
            {
                continue;
            }

            var isJobCardReturn = e.IsReturn && e.HasJobCard;
            var warehouseId = isJobCardReturn ? e.TargetWarehouseId : e.SourceWarehouseId;
            var signedQty = isJobCardReturn ? -e.TransferQty : e.TransferQty;
            var key = (e.OriginalItemId ?? e.ItemId, warehouseId, e.OperationRowId);
            result[key] = result.GetValueOrDefault(key, 0m) + signedQty;
        }

        return result;
    }

    /// <summary>
    /// Identifies open (submitted, neither Completed nor Closed) Work Orders that have mixed
    /// <c>Material Transfer for Manufacture</c> Stock Entries — both <c>FgCompletedQty == 0</c>
    /// and <c>FgCompletedQty &gt; 0</c> — requiring <c>MaterialTransferredForManufacturing</c>
    /// backfill recalculation per ERPNext PR #69281.
    /// </summary>
    public static List<Guid> IdentifyOpenWorkOrdersWithMixedTransfers(
        IEnumerable<(Guid WorkOrderId, bool IsSubmitted, string Status, decimal TransferEntryFgCompletedQty, bool IsReturnTransfer)>? transferRows)
    {
        if (transferRows == null)
        {
            return new List<Guid>();
        }

        return transferRows
            .Where(r => r.IsSubmitted
                && !r.IsReturnTransfer
                && !string.Equals(r.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(r.Status, "Closed", StringComparison.OrdinalIgnoreCase))
            .GroupBy(r => r.WorkOrderId)
            .Where(g => g.Min(x => x.TransferEntryFgCompletedQty) == 0m
                && g.Max(x => x.TransferEntryFgCompletedQty) > 0m)
            .Select(g => g.Key)
            .ToList();
    }

    /// <summary>
    /// Sums submitted Work Order quantities attributed to a specific Sales Order line
    /// (<paramref name="salesOrderId"/> + <paramref name="salesOrderItemId"/>) per ERPNext PR #67982
    /// (<c>work_order/services/status.py</c>): ALWAYS filters by <c>SalesOrderItemId</c> even when
    /// <paramref name="productBundleItemId"/> is set so two Sales Order lines for the same Product Bundle
    /// only count their own Work Orders.
    /// </summary>
    public static decimal SumWorkOrderQtyForSalesOrderItem(
        Guid salesOrderId,
        Guid salesOrderItemId,
        Guid productionItemId,
        Guid? productBundleItemId,
        IEnumerable<(Guid? SalesOrderId, Guid? SalesOrderItemId, Guid ProductionItemId, Guid? ProductBundleItemId, bool IsSubmitted, decimal QtyAgainstSalesOrder)>? workOrders)
    {
        if (workOrders == null)
        {
            return 0m;
        }

        return workOrders
            .Where(wo => wo.IsSubmitted
                && wo.SalesOrderId == salesOrderId
                && wo.SalesOrderItemId == salesOrderItemId
                && (productBundleItemId.HasValue
                    ? wo.ProductBundleItemId == productBundleItemId.Value
                    : wo.ProductionItemId == productionItemId))
            .Sum(wo => wo.QtyAgainstSalesOrder);
    }

    /// <summary>
    /// Applies Company user permissions to Work Order report rows (e.g. Work Order Consumed Materials)
    /// per ERPNext PR #65796 (<c>work_order_consumed_materials.py: get_data</c>):
    /// when <paramref name="allowedCompanies"/> is non-empty, retains only Work Orders belonging to
    /// an allowed company; when null or empty (unrestricted user), returns all rows.
    /// </summary>
    public static IReadOnlyList<(Guid WorkOrderId, Guid CompanyId)> FilterWorkOrdersByAllowedCompanies(
        IEnumerable<(Guid WorkOrderId, Guid CompanyId)>? workOrders,
        IReadOnlySet<Guid>? allowedCompanies)
    {
        if (workOrders == null)
        {
            return Array.Empty<(Guid, Guid)>();
        }

        if (allowedCompanies == null || allowedCompanies.Count == 0)
        {
            return workOrders.ToList();
        }

        return workOrders.Where(wo => allowedCompanies.Contains(wo.CompanyId)).ToList();
    }

    /// <summary>
    /// Computes the finished-good quantity to reserve on manufacture for a Subcontracting Inward Order
    /// per ERPNext PR #70004 (<c>WorkOrderStockReservation._reserve_finished_good</c>):
    /// <paramref name="producedQty"/> already includes delivered quantity, so delivered quantity is NOT
    /// subtracted a second time; compares availability at <paramref name="precision"/> to avoid float drift.
    /// </summary>
    public static decimal CalculateInwardFinishedGoodQtyToReserve(
        decimal stockQty,
        decimal producedQty,
        decimal availableQtyToReserve,
        int precision = 4)
    {
        var qtyToReserve = Math.Round(stockQty - producedQty, precision, MidpointRounding.AwayFromZero);
        if (qtyToReserve <= 0m)
            return 0m;

        var roundedAvailable = Math.Round(availableQtyToReserve, precision, MidpointRounding.AwayFromZero);
        if (roundedAvailable <= 0m)
            return 0m;

        return roundedAvailable >= qtyToReserve ? qtyToReserve : availableQtyToReserve;
    }

    private static readonly HashSet<string> BomVarianceConsumptionPurposes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Manufacture",
        "Material Consumption for Manufacture",
        "MaterialConsumptionForManufacture"
    };

    /// <summary>
    /// Computes BOM Variance Report consumed quantities per raw material item directly from submitted
    /// consumption Stock Entries (excluding returns) per ERPNext PR #69662
    /// (<c>required_items.py: get_consumed_qty_by_work_order</c>).
    /// </summary>
    public static Dictionary<Guid, decimal> CalculateBomVarianceConsumedQtyByItem(
        IEnumerable<(Guid WorkOrderId, string Purpose, bool IsSubmitted, Guid? SourceWarehouseId, Guid ItemId, Guid? OriginalItemId, decimal TransferQty)> stockEntryLines,
        Guid workOrderId)
    {
        var result = new Dictionary<Guid, decimal>();
        if (stockEntryLines == null)
            return result;

        foreach (var line in stockEntryLines)
        {
            if (line.WorkOrderId != workOrderId
                || !line.IsSubmitted
                || !line.SourceWarehouseId.HasValue
                || line.SourceWarehouseId.Value == Guid.Empty
                || !BomVarianceConsumptionPurposes.Contains(line.Purpose))
            {
                continue;
            }

            var itemKey = line.OriginalItemId ?? line.ItemId;
            result[itemKey] = result.GetValueOrDefault(itemKey, 0m) + line.TransferQty;
        }

        return result;
    }

    /// <summary>
    /// Sums submitted Work Order quantities already ordered against a Sales Order per ERPNext PR #68461
    /// (<c>work_order/services/status.py: _ordered_qty_against_so</c>):
    /// excludes sub-assembly Work Orders (<paramref name="workOrders"/> rows with a non-empty
    /// <c>ProductionPlanSubAssemblyItemId</c>) because they produce components for the parent assembly,
    /// not finished goods sold on the Sales Order.
    /// </summary>
    public static decimal CalculateOrderedQtyAgainstSalesOrder(
        Guid salesOrderId,
        Guid currentWorkOrderId,
        IEnumerable<(Guid WorkOrderId, Guid? SalesOrderId, bool IsSubmitted, Guid? ProductionPlanSubAssemblyItemId, decimal Qty)> workOrders)
    {
        if (workOrders == null)
            return 0m;

        return workOrders
            .Where(wo => wo.SalesOrderId == salesOrderId
                         && wo.IsSubmitted
                         && wo.WorkOrderId != currentWorkOrderId
                         && (!wo.ProductionPlanSubAssemblyItemId.HasValue
                             || wo.ProductionPlanSubAssemblyItemId.Value == Guid.Empty))
            .Sum(wo => wo.Qty);
    }

    /// <summary>
    /// Computes the raw-material share for a partial Manufacture Stock Entry when the raw material UOM
    /// requires whole numbers per ERPNext PR #67356 (<c>stock_entry/services/manufacturing.py</c>):
    /// rounds on the Work Order's running cumulative total so earlier partial entries that already
    /// consumed a whole unit leave 0 for subsequent entries within the same whole unit.
    /// </summary>
    public static decimal CalculateWholeNumberRunningTotalRmQty(
        decimal cumulativeFgQtyAfterThisEntry,
        decimal bomRmQtyPerUnitFg,
        decimal alreadyConsumedRmQty)
    {
        if (cumulativeFgQtyAfterThisEntry <= 0m || bomRmQtyPerUnitFg <= 0m)
            return 0m;

        var runningTotalRequired = Math.Ceiling(cumulativeFgQtyAfterThisEntry * bomRmQtyPerUnitFg);
        return Math.Max(0m, runningTotalRequired - alreadyConsumedRmQty);
    }

    /// <summary>
    /// Filters Sales Order Item rows eligible for finished-good stock reservation on Work Order manufacture
    /// per ERPNext commit <c>ac74ad73f4</c> (<c>WorkOrderStockReservation.get_so_details</c>):
    /// when the Work Order was created for a specific <paramref name="workOrderSalesOrderItemId"/>, only
    /// that Sales Order row is returned (preventing reservation against sibling SO rows of the same item).
    /// </summary>
    public static List<(Guid SalesOrderId, Guid SalesOrderItemId, Guid ItemId, decimal StockQty)> FilterSalesOrderItemsForFinishedGoodReservation(
        Guid salesOrderId,
        Guid productionItemId,
        Guid? workOrderSalesOrderItemId,
        IEnumerable<(Guid SalesOrderId, Guid SalesOrderItemId, Guid ItemId, bool IsSubmitted, decimal StockQty)> salesOrderItems)
    {
        if (salesOrderItems == null)
            return new List<(Guid, Guid, Guid, decimal)>();

        var query = salesOrderItems.Where(row =>
            row.IsSubmitted
            && row.SalesOrderId == salesOrderId
            && row.ItemId == productionItemId);

        if (workOrderSalesOrderItemId.HasValue && workOrderSalesOrderItemId.Value != Guid.Empty)
        {
            query = query.Where(row => row.SalesOrderItemId == workOrderSalesOrderItemId.Value);
        }

        return query
            .Select(row => (row.SalesOrderId, row.SalesOrderItemId, row.ItemId, row.StockQty))
            .ToList();
    }

    /// <summary>
    /// Determines whether a Work Order stock transfer should hand off Production Plan reservations
    /// or fall back to reserving available stock directly per ERPNext commit <c>b7ea9e1ef9</c>
    /// (<c>work_order/services/reservation.py: _reserve_or_transfer</c>):
    /// only hand off when the Production Plan actually holds reserved stock.
    /// </summary>
    public static bool ShouldHandOffProductionPlanReservations(
        Guid? productionPlanId,
        bool isTransfer,
        bool productionPlanHasReservedStock)
    {
        return productionPlanId.HasValue
            && productionPlanId.Value != Guid.Empty
            && isTransfer
            && productionPlanHasReservedStock;
    }

    /// <summary>
    /// Resolves the Work Order required-item row ID (<c>voucher_detail_no</c>) for a transferred stock entry row
    /// per ERPNext commit <c>466128df15</c>: uses <paramref name="originalItemId"/> when an alternative item
    /// is transferred so the reservation stays linked to the parent Work Order required-item row.
    /// </summary>
    public static Guid? ResolveReservationVoucherDetailIdForTransfer(
        Guid transferredItemId,
        Guid? originalItemId,
        IReadOnlyDictionary<Guid, Guid> voucherDetailIdByRequiredItemId)
    {
        if (voucherDetailIdByRequiredItemId == null)
            return null;

        var lookupItemId = (originalItemId.HasValue && originalItemId.Value != Guid.Empty)
            ? originalItemId.Value
            : transferredItemId;

        return voucherDetailIdByRequiredItemId.TryGetValue(lookupItemId, out var detailId)
            ? detailId
            : null;
    }

    /// <summary>
    /// Matches Work Order WIP stock reservation entries when recording raw material consumption
    /// per ERPNext commit <c>466128df15</c> (<c>update_consumed_qty_in_stock_reservation</c>):
    /// matches by <c>(WorkOrderId, VoucherDetailId, WipWarehouseId)</c> without filtering by required item code,
    /// so alternative items transferred and reserved against that Work Order row are properly consumed.
    /// </summary>
    public static List<(Guid ReservationId, Guid ReservedItemId, decimal ReservedQty, decimal ConsumedQty)> MatchConsumedReservationEntries(
        Guid workOrderId,
        Guid workOrderRequiredItemRowId,
        Guid wipWarehouseId,
        IEnumerable<(Guid ReservationId, Guid WorkOrderId, Guid VoucherDetailId, Guid WarehouseId, Guid ReservedItemId, decimal ReservedQty, decimal ConsumedQty)> reservations)
    {
        if (reservations == null)
            return new List<(Guid, Guid, decimal, decimal)>();

        return reservations
            .Where(r => r.WorkOrderId == workOrderId
                        && r.VoucherDetailId == workOrderRequiredItemRowId
                        && r.WarehouseId == wipWarehouseId)
            .Select(r => (r.ReservationId, r.ReservedItemId, r.ReservedQty, r.ConsumedQty))
            .ToList();
    }

    /// <summary>
    /// Computes the Work Order operation <c>BatchSize</c> used to split Job Cards per ERPNext PR #70755
    /// (commit <c>6b3f4489b5</c>, <c>OperationsService._operation_batch_size</c>):
    /// - When <paramref name="trackSemiFinishedGoods"/> is enabled and <paramref name="operationOutputQty"/> &gt; 0,
    ///   splits in sub-assembly output units directly (<paramref name="bomOperationBatchSize"/>).
    /// - Otherwise scales <c>bomOperationBatchSize / unitsPerFinishedGood</c> (rounded to 9 decimals) into
    ///   Work Order units when the quotient is an exact integer; keeps <paramref name="bomOperationBatchSize"/>
    ///   when a sub-assembly batch is not a whole number of finished goods (e.g., 8 sub-assemblies at 3 per FG).
    /// </summary>
    public static decimal ComputeOperationBatchSize(
        decimal bomOperationBatchSize,
        decimal unitsPerFinishedGood,
        bool trackSemiFinishedGoods = false,
        decimal operationOutputQty = 0m)
    {
        if (bomOperationBatchSize <= 0m)
            return bomOperationBatchSize;

        if (trackSemiFinishedGoods && operationOutputQty > 0m)
            return bomOperationBatchSize;

        if (unitsPerFinishedGood <= 0m)
            return bomOperationBatchSize;

        var scaled = Math.Round(bomOperationBatchSize / unitsPerFinishedGood, 9, MidpointRounding.AwayFromZero);
        return scaled == Math.Truncate(scaled) ? scaled : bomOperationBatchSize;
    }

    /// <summary>
    /// Returns true when a Job Card consumes raw materials directly from the source warehouse
    /// (skips material transfer and does NOT backflush from WIP warehouse) per ERPNext PR #70946
    /// (commit a7ed47b4d0, <c>takes_from_source</c>).
    /// </summary>
    public static bool TakesMaterialFromSourceWarehouse(bool skipMaterialTransfer, bool backflushFromWipWarehouse)
    {
        return skipMaterialTransfer && !backflushFromWipWarehouse;
    }

    /// <summary>
    /// Computes material quantity passed through a plant stage per ERPNext PR #70946
    /// (<c>PlantFlow.get_passed_qty</c>): includes <paramref name="consumedQty"/> when the card
    /// consumes directly from the source warehouse instead of relying on WIP transfers.
    /// </summary>
    public static decimal ComputePlantStagePassedQty(
        decimal transferredQty,
        decimal consumedQty,
        bool skipMaterialTransfer,
        bool backflushFromWipWarehouse)
    {
        return transferredQty + (TakesMaterialFromSourceWarehouse(skipMaterialTransfer, backflushFromWipWarehouse) ? consumedQty : 0m);
    }

    /// <summary>
    /// Determines whether a plant builder stage can start per ERPNext PR #70946 (<c>PlantFlow.can_start</c>):
    /// requires an open card AND either stage input (waiting for earlier stages when applicable) OR a submitted
    /// pending lot (> 0.001), rather than bypassing stage order whenever <c>skip_material_transfer</c> is set.
    /// </summary>
    public static bool CanStartPlantStage(
        bool hasOpenCard,
        bool hasStageInput,
        decimal maxSubmittedPendingQty)
    {
        const decimal epsilon = 0.001m;
        return hasOpenCard && (hasStageInput || maxSubmittedPendingQty > epsilon);
    }

    /// <summary>
    /// Computes unconsumed material quantity for a plant run pending lot
    /// (ERPNext PR #71105: <c>plant_run/actions.py:get_unconsumed_qty</c>):
    /// uses <paramref name="requiredQty"/> when <paramref name="skipMaterialTransfer"/> is set,
    /// otherwise <paramref name="transferredQty"/>, minus <paramref name="consumedQty"/>.
    /// </summary>
    public static decimal ComputePlantPendingLotUnconsumedQty(
        bool skipMaterialTransfer,
        decimal requiredQty,
        decimal transferredQty,
        decimal consumedQty)
    {
        var heldQty = skipMaterialTransfer ? requiredQty : transferredQty;
        return heldQty - consumedQty;
    }

    /// <summary>
    /// Resolves <c>SkipMaterialTransfer</c> and <c>BackflushFromWipWarehouse</c> flags on a newly
    /// spawned pending lot Job Card (ERPNext PR #71105: <c>PlantRun.make_pending_lot</c>):
    /// source-consuming cards stay <c>SkipMaterialTransfer = true, BackflushFromWipWarehouse = false</c>
    /// even when unconsumed material exists.
    /// </summary>
    public static (bool SkipMaterialTransfer, bool BackflushFromWipWarehouse) ResolvePlantPendingLotTransferFlags(
        bool parentSkipMaterialTransfer,
        bool parentBackflushFromWipWarehouse,
        bool hasLeftoverMaterial)
    {
        var fromSource = TakesMaterialFromSourceWarehouse(parentSkipMaterialTransfer, parentBackflushFromWipWarehouse);
        return (
            SkipMaterialTransfer: fromSource || hasLeftoverMaterial,
            BackflushFromWipWarehouse: hasLeftoverMaterial && !fromSource);
    }

    /// <summary>
    /// Resolves a Work Order operation's hour rate on save per ERPNext PR #70517 (commit bbd1039222,
    /// <c>OperationsService._set_operation_cost</c> + <c>_has_stale_hour_rate</c>):
    /// refetches the workstation's hour rate when the rate is zero/unset OR when the workstation
    /// changed since the last save while the hour rate stayed equal to its saved value.
    /// </summary>
    public static decimal ResolveOperationHourRateOnSave(
        Guid? currentWorkstationId,
        decimal currentHourRate,
        Guid? savedWorkstationId,
        decimal? savedHourRate,
        Func<Guid, decimal> getWorkstationHourRate)
    {
        if (!currentWorkstationId.HasValue || currentWorkstationId.Value == Guid.Empty)
        {
            return currentHourRate;
        }

        var hasStaleHourRate = savedWorkstationId.HasValue
            && savedWorkstationId.Value != currentWorkstationId.Value
            && savedHourRate.HasValue
            && savedHourRate.Value == currentHourRate;

        if (currentHourRate <= 0m || hasStaleHourRate)
        {
            return getWorkstationHourRate(currentWorkstationId.Value);
        }

        return currentHourRate;
    }

    /// <summary>
    /// Populates missing default WIP, Finished Goods, and Scrap warehouses on a Work Order from
    /// BOM/Item/Company defaults per ERPNext PR #70518 (commit 3cadb99458).
    /// </summary>
    public static (Guid? WipWarehouseId, Guid? FgWarehouseId, Guid? ScrapWarehouseId) ResolveDefaultWorkOrderWarehouses(
        Guid? currentWipWarehouseId,
        Guid? currentFgWarehouseId,
        Guid? currentScrapWarehouseId,
        Guid? companyDefaultWipWarehouseId,
        Guid? bomOrItemDefaultFgWarehouseId,
        Guid? companyDefaultFgWarehouseId,
        Guid? companyDefaultScrapWarehouseId)
    {
        return (
            WipWarehouseId: currentWipWarehouseId ?? companyDefaultWipWarehouseId,
            FgWarehouseId: currentFgWarehouseId ?? bomOrItemDefaultFgWarehouseId ?? companyDefaultFgWarehouseId,
            ScrapWarehouseId: currentScrapWarehouseId ?? companyDefaultScrapWarehouseId);
    }

    /// <summary>
    /// Resolves the quantity allowance percentage for a Work Order stock entry prompt
    /// per ERPNext PR #67352 (<c>work_order.js: get_allowance_percentage</c>):
    /// <c>Material Transfer for Manufacture</c> uses <paramref name="transferExtraMaterialsPercentage"/>
    /// when positive and falls back to <paramref name="overproductionPercentage"/>; other purposes
    /// use <paramref name="overproductionPercentage"/>.
    /// </summary>
    public static decimal ResolveWorkOrderAllowancePercentage(
        string? stockEntryPurpose,
        decimal transferExtraMaterialsPercentage,
        decimal overproductionPercentage)
    {
        var normalized = stockEntryPurpose?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim() ?? string.Empty;
        if (normalized.Equals("MaterialTransferForManufacture", StringComparison.OrdinalIgnoreCase)
            && transferExtraMaterialsPercentage > 0m)
        {
            return transferExtraMaterialsPercentage;
        }

        return overproductionPercentage;
    }

    /// <summary>
    /// Determines whether a Work Order should populate operations from its BOM during validation
    /// per ERPNext PR #70527 (<c>work_order/services/operations.py: sync_operations_with_bom</c>):
    /// - On a newly created Work Order (<paramref name="isNewWorkOrder"/> is <c>true</c>), populates
    ///   operations from the BOM ONLY when BOTH <c>operations</c> and <c>required_items</c> are empty
    ///   (covering API/report creations while respecting UI forms that filled <c>required_items</c>
    ///   and deliberately cleared <c>operations</c>).
    /// - On an existing Work Order, re-syncs whenever <c>BomId</c> or <c>UseMultiLevelBom</c> changed.
    /// </summary>
    public static bool ShouldPopulateOperationsFromBom(
        bool isNewWorkOrder,
        bool hasExistingOperations,
        bool hasExistingRequiredItems,
        Guid? previousBomId,
        Guid? currentBomId,
        bool previousUseMultiLevelBom,
        bool currentUseMultiLevelBom)
    {
        if (isNewWorkOrder)
        {
            return !hasExistingOperations && !hasExistingRequiredItems;
        }

        return previousBomId != currentBomId || previousUseMultiLevelBom != currentUseMultiLevelBom;
    }

    /// <summary>
    /// Floors a plant-run quantity with epsilon guard (<c>1e-6</c>) to whole units or 3-decimal precision
    /// per ERPNext PR #63842 (<c>work_order/services/plant_run/flow.py: floor_qty / math_floor</c>).
    /// </summary>
    public static decimal FloorPlantQty(decimal qty, bool mustBeWholeNumber)
    {
        return mustBeWholeNumber
            ? Math.Floor(qty + 0.000001m)
            : Math.Floor(qty * 1000m + 0.000001m) / 1000m;
    }

    /// <summary>
    /// Ceils a plant-run quantity with epsilon guard (<c>1e-6</c>) to whole units or 3-decimal precision
    /// per ERPNext PR #63842 (<c>work_order/services/plant_run/flow.py: ceil_qty / math_ceil</c>).
    /// </summary>
    public static decimal CeilPlantQty(decimal qty, bool mustBeWholeNumber)
    {
        return mustBeWholeNumber
            ? Math.Ceiling(qty - 0.000001m)
            : Math.Ceiling(qty * 1000m - 0.000001m) / 1000m;
    }

    /// <summary>
    /// Computes the remaining closing quantity for a Work Order on the Plant Floor
    /// per ERPNext PR #63842 (<c>PlantFlow.get_closing_qty</c>).
    /// </summary>
    public static decimal ComputePlantClosingQty(
        decimal workOrderQty,
        decimal producedQty,
        decimal processLossQty,
        bool mustBeWholeNumber)
    {
        var remaining = workOrderQty - producedQty - processLossQty;
        return Math.Max(0m, CeilPlantQty(remaining, mustBeWholeNumber));
    }

    /// <summary>
    /// Computes the upstream-constrained output limit for a Plant Floor stage
    /// per ERPNext PR #63842 (<c>PlantFlow.get_output_limit</c>):
    /// returns <c>null</c> when no earlier stages exist; otherwise returns
    /// <c>floor_qty(min(earlier.MadeQty * stageOpQty / earlier.OpQty) - consumedOffset)</c>,
    /// where <c>consumedOffset</c> is <paramref name="stageDoneQty"/> when semi-finished goods are skipped
    /// and <paramref name="stageCompletedQty"/> otherwise.
    /// </summary>
    public static decimal? ComputePlantOutputLimit(
        decimal stageOperationQty,
        bool skipsSemiFinishedGoods,
        decimal stageDoneQty,
        decimal stageCompletedQty,
        IReadOnlyList<(decimal MadeQty, decimal OperationQty)>? earlierStages)
    {
        if (earlierStages == null || earlierStages.Count == 0)
        {
            return null;
        }

        var minLimit = decimal.MaxValue;
        foreach (var earlier in earlierStages)
        {
            var scaled = earlier.OperationQty > 0m
                ? earlier.MadeQty * stageOperationQty / earlier.OperationQty
                : 0m;
            if (scaled < minLimit)
            {
                minLimit = scaled;
            }
        }

        var offset = skipsSemiFinishedGoods ? stageDoneQty : stageCompletedQty;
        return FloorPlantQty(minLimit - offset, mustBeWholeNumber: false);
    }

    /// <summary>
    /// Computes weight-weighted lot share of passed inputs against planned inputs for a Plant Floor stage
    /// per ERPNext PR #63842 (<c>PlantFlow.get_lot_share</c>): returns <c>1</c> when a stage has no
    /// upstream semi-finished inputs.
    /// </summary>
    public static decimal ComputePlantLotShare(
        IReadOnlyList<(decimal PlannedQty, decimal PassedQty, decimal WeightFactor)>? inputs)
    {
        if (inputs == null || inputs.Count == 0)
        {
            return 1m;
        }

        var plannedWeight = 0m;
        var passedWeight = 0m;
        foreach (var (plannedQty, passedQty, weightFactor) in inputs)
        {
            var factor = weightFactor > 0m ? weightFactor : 1m;
            plannedWeight += plannedQty / factor;
            passedWeight += passedQty / factor;
        }

        return plannedWeight > 0m ? passedWeight / plannedWeight : 0m;
    }

    /// <summary>
    /// Computes planned lot output for a Plant Floor stage respecting whole-number UOM rounding and
    /// upstream stage output limit per ERPNext PR #63842 (<c>PlantFlow.get_planned_output</c>).
    /// </summary>
    public static decimal ComputePlantPlannedOutput(
        decimal stageOperationQty,
        decimal doneShare,
        decimal lotShare,
        decimal doneQty,
        decimal? outputLimit,
        bool mustBeWholeNumber)
    {
        var total = stageOperationQty * (doneShare + lotShare);
        var planned = FloorPlantQty(total, mustBeWholeNumber) - doneQty;
        var bounded = outputLimit.HasValue ? Math.Min(planned, outputLimit.Value) : planned;
        return FloorPlantQty(Math.Max(bounded, 0m), mustBeWholeNumber);
    }

    /// <summary>
    /// Evaluates whether a Plant Floor stage has available input and is complete
    /// per ERPNext PR #63842 (<c>PlantFlow.has_input</c> &amp; <c>PlantFlow.is_done</c>).
    /// </summary>
    public static (bool HasInput, bool IsDone) EvaluatePlantStageFlowState(
        bool hasAnyCards,
        bool hasOpenCard,
        bool waitsForEarlierStages,
        decimal? outputLimit,
        bool allEarlierStagesDone,
        IReadOnlyList<(decimal MadeQty, decimal WaitingQty, bool SourceStageDone)>? upstreamInputs)
    {
        const decimal epsilon = 0.001m;

        bool hasInput;
        if (waitsForEarlierStages)
        {
            hasInput = (outputLimit ?? 0m) > epsilon;
        }
        else if (upstreamInputs == null || upstreamInputs.Count == 0)
        {
            hasInput = true;
        }
        else
        {
            hasInput = upstreamInputs.All(u => u.MadeQty > 0m)
                && upstreamInputs.Any(u => u.WaitingQty > epsilon);
        }

        bool isDone;
        if (!hasAnyCards || hasOpenCard)
        {
            isDone = false;
        }
        else if (waitsForEarlierStages)
        {
            isDone = allEarlierStagesDone && !hasInput;
        }
        else
        {
            isDone = upstreamInputs == null
                || upstreamInputs.All(u => u.SourceStageDone && u.WaitingQty <= epsilon);
        }

        return (hasInput, isDone);
    }

    /// <summary>
    /// Evaluates a Plant Floor lot submission (for-quantity closing override, dynamic balance-ingredient
    /// shift compensation, waiting-qty &amp; stock validation, and ±formula-tolerance variance checks)
    /// per ERPNext PR #63842 (<c>work_order/services/plant_run/lot.py: Lot</c>).
    /// </summary>
    public static PlantLotEvaluationResult EvaluatePlantLot(PlantLotInput input)
    {
        const decimal epsilon = 0.001m;

        var forQuantity = (input.IsLastLot && input.IsPackingStage)
            ? Math.Max(input.OutputQty, input.ClosingQty)
            : input.OutputQty;
        var scale = input.OperationQty > 0m ? input.OutputQty / input.OperationQty : 0m;

        var rows = input.Items ?? Array.Empty<PlantLotItemInput>();
        var plannedByRow = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            plannedByRow[row.RowKey] = Math.Round(row.OperationPlannedQty * scale, 3, MidpointRounding.AwayFromZero);
        }

        // First pass: resolve non-balance rows.
        var resolved = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.IsBalanceItem && !row.IsUpstreamInput)
            {
                continue;
            }

            if (row.RequestedQty.HasValue)
            {
                resolved[row.RowKey] = row.RequestedQty.Value;
            }
            else
            {
                resolved[row.RowKey] = row.IsUpstreamInput ? 0m : plannedByRow[row.RowKey];
            }
        }

        // Second pass: resolve balance row(s) compensating weight shift of other non-input materials.
        foreach (var row in rows)
        {
            if (!row.IsBalanceItem || row.IsUpstreamInput)
            {
                continue;
            }

            var shift = 0m;
            foreach (var other in rows)
            {
                if (other.IsUpstreamInput || other.IsBalanceItem || other.WeightFactor <= 0m)
                {
                    continue;
                }

                shift += (resolved[other.RowKey] - plannedByRow[other.RowKey]) / other.WeightFactor;
            }

            var balanceFactor = row.WeightFactor > 0m ? row.WeightFactor : 1m;
            resolved[row.RowKey] = Math.Round(
                plannedByRow[row.RowKey] - shift * balanceFactor,
                3,
                MidpointRounding.AwayFromZero);
        }

        string? stageError = null;
        if (input.LotShare <= 0m || input.OutputQty <= 0m)
        {
            stageError = input.WaitsForEarlierStages
                ? "Finish some of the quantity in the operations before this one first"
                : "Pass some of the semi-finished goods to this operation first";
        }

        var rowErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var qty = resolved[row.RowKey];
            var displayName = !string.IsNullOrWhiteSpace(row.ItemName) ? row.ItemName : row.ItemCode;

            if (row.IsUpstreamInput)
            {
                if (qty < 0m || qty > row.WaitingQty + epsilon)
                {
                    rowErrors[row.RowKey] =
                        $"Only {Math.Round(row.WaitingQty, 3, MidpointRounding.AwayFromZero)} {row.Uom} of {displayName} is waiting from {row.SourceStageName}";
                }
                continue;
            }

            if (qty <= 0m)
            {
                rowErrors[row.RowKey] = $"{displayName} needs a quantity above zero";
                continue;
            }

            if (qty > row.InStockQty + epsilon && !row.AllowNegativeStock)
            {
                rowErrors[row.RowKey] =
                    $"Only {Math.Round(row.InStockQty, 3, MidpointRounding.AwayFromZero)} {row.Uom} of {displayName} is in stock";
                continue;
            }

            var planned = plannedByRow[row.RowKey];
            if (!row.IsBalanceItem && planned > 0m)
            {
                var variance = (qty - planned) / planned * 100m;
                if (Math.Abs(variance) > input.FormulaTolerance + 0.0001m)
                {
                    var roundedVariance = Math.Round(Math.Abs(variance), 1, MidpointRounding.AwayFromZero);
                    rowErrors[row.RowKey] =
                        $"{displayName} is {roundedVariance}% off the formula. The allowed range is ±{input.FormulaTolerance}%.";
                }
            }
        }

        var allErrors = new List<string>();
        if (!string.IsNullOrWhiteSpace(stageError))
        {
            allErrors.Add(stageError);
        }
        allErrors.AddRange(rowErrors.Values);

        return new PlantLotEvaluationResult(
            input.OutputQty,
            forQuantity,
            resolved,
            plannedByRow,
            stageError,
            rowErrors,
            allErrors);
    }

    /// <summary>
    /// Validates user-picked Serial/Batch selections for a Plant Floor Stock Entry
    /// per ERPNext PR #63842 (<c>work_order/services/plant_run/picks.py: PickedSerialBatch</c>):
    /// - Rejects picks for materials not consumed by the operation.
    /// - Rejects picks when the row already carries an inherited <c>SerialAndBatchBundle</c>.
    /// - Requires picked serial count or positive batch quantity sum to equal <c>Qty * ConversionFactor</c>.
    /// </summary>
    public static void ValidatePlantPickedSerialBatch(
        IReadOnlyDictionary<string, PlantPickTargetRow> entryRowsByJobCardItem,
        IReadOnlyDictionary<string, PlantSerialBatchPick>? picks,
        int precision = 3)
    {
        if (picks == null || picks.Count == 0)
        {
            return;
        }

        foreach (var (jobCardItemKey, pick) in picks)
        {
            if (!entryRowsByJobCardItem.TryGetValue(jobCardItemKey, out var row))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Serial and batch nos were picked for a material this operation does not consume");
            }

            if (!string.IsNullOrWhiteSpace(row.ExistingSerialAndBatchBundle))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("itemCode", row.ItemCode)
                    .WithData("detail", $"{row.ItemCode} already takes its serial and batch nos from the operation before");
            }

            var serialCount = pick.SerialNos?.Count ?? 0;
            var pickedQty = serialCount > 0
                ? (decimal)serialCount
                : (pick.BatchQuantities?.Values.Where(q => q > 0m).Sum() ?? 0m);
            var requiredQty = row.Qty * (row.ConversionFactor > 0m ? row.ConversionFactor : 1m);

            var roundedPicked = Math.Round(pickedQty, precision, MidpointRounding.AwayFromZero);
            var roundedRequired = Math.Round(requiredQty, precision, MidpointRounding.AwayFromZero);
            if (roundedPicked != roundedRequired)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("itemCode", row.ItemCode)
                    .WithData("requiredQty", roundedRequired)
                    .WithData("pickedQty", roundedPicked)
                    .WithData("detail", $"Pick {roundedRequired} of {row.ItemCode}. The picked serial and batch nos add up to {roundedPicked}.");
            }
        }
    }

    /// <summary>
    /// Resolves the Plant Floor UI phase (<c>done</c>, <c>waiting</c>, <c>ready</c>, <c>processing</c>)
    /// for a stage per ERPNext PR #63842 (<c>work_order/services/plant_run/state.py: PlantRunState.get_phase</c>).
    /// </summary>
    public static string ResolvePlantStagePhase(
        bool isStageDone,
        bool hasCard,
        bool isCardSubmitted,
        bool hasStartedAt,
        bool hasMaterials,
        bool skipMaterialTransfer,
        bool hasAnyTransferredMaterial)
    {
        if (isStageDone)
        {
            return "done";
        }

        if (!hasCard || isCardSubmitted || !hasStartedAt)
        {
            return "waiting";
        }

        if (hasMaterials && !skipMaterialTransfer && !hasAnyTransferredMaterial)
        {
            return "ready";
        }

        return "processing";
    }

    /// <summary>
    /// Merges overlapping Job Card time-log spans across a Plant Run so concurrent parallel operations
    /// are not double-counted, returning total elapsed <c>WorkedSeconds</c> and <c>RunningSince</c>
    /// if any span is still open per ERPNext PR #63842 (<c>plant_run/state.py: get_union_timing</c>).
    /// </summary>
    public static (double WorkedSeconds, DateTime? RunningSince) ComputeUnionWorkedTiming(
        IEnumerable<(DateTime? FromTime, DateTime? ToTime)>? timeLogs)
    {
        if (timeLogs == null)
        {
            return (0d, null);
        }

        var spans = timeLogs
            .Where(l => l.FromTime.HasValue)
            .Select(l => (Start: l.FromTime!.Value, End: l.ToTime))
            .OrderBy(s => s.Start)
            .ThenBy(s => s.End ?? DateTime.MaxValue)
            .ToList();

        double worked = 0d;
        DateTime? currentStart = null;
        DateTime? currentEnd = null;

        foreach (var (spanStart, spanEnd) in spans)
        {
            if (currentStart.HasValue && (!currentEnd.HasValue || spanStart <= currentEnd.Value))
            {
                if (!currentEnd.HasValue || !spanEnd.HasValue)
                {
                    currentEnd = null;
                }
                else if (spanEnd.Value > currentEnd.Value)
                {
                    currentEnd = spanEnd.Value;
                }
                continue;
            }

            if (currentStart.HasValue && currentEnd.HasValue)
            {
                worked += (currentEnd.Value - currentStart.Value).TotalSeconds;
            }

            currentStart = spanStart;
            currentEnd = spanEnd;
        }

        if (currentStart.HasValue && currentEnd.HasValue)
        {
            worked += (currentEnd.Value - currentStart.Value).TotalSeconds;
        }

        var runningSince = currentStart.HasValue && !currentEnd.HasValue ? currentStart : null;
        return (worked, runningSince);
    }

    /// <summary>
    /// Resolves matching <c>Sales Order Item</c> and Product Bundle <c>Packed Item</c> rows eligible for
    /// Work Order stock reservation per ERPNext PR #70323 (<c>WorkOrderStockReservation.get_sales_order_rows</c>
    /// and <c>get_so_details</c>):
    /// - Returns empty when the Sales Order itself is Closed.
    /// - Prefers <paramref name="productionPlanSalesOrderPackedItemId"/> over <paramref name="salesOrderItemId"/>.
    /// - Matches packed items by either <c>PackedItemId == selectedRowId</c> or <c>ParentDetailId == selectedRowId</c>.
    /// - Excludes closed SO rows and packed items belonging to closed SO rows unless
    ///   <paramref name="keepClosedSelectedRow"/> is true and an explicit row was selected.
    /// </summary>
    public static IReadOnlyList<WorkOrderReservationSoRow> ResolveWorkOrderSalesOrderRowsForReservation(
        string? salesOrderStatus,
        Guid productionItemId,
        Guid? salesOrderItemId,
        Guid? productionPlanSalesOrderPackedItemId,
        IReadOnlyList<WorkOrderReservationSoRow>? salesOrderItems,
        IReadOnlyList<WorkOrderReservationSoRow>? packedItems,
        bool keepClosedSelectedRow = false)
    {
        if (string.Equals(salesOrderStatus?.Trim(), "Closed", StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<WorkOrderReservationSoRow>();
        }

        var selectedRowId = productionPlanSalesOrderPackedItemId ?? salesOrderItemId;

        var matchedSo = (salesOrderItems ?? Array.Empty<WorkOrderReservationSoRow>())
            .Where(r => !r.IsPackedItem
                && r.ItemId == productionItemId
                && (!selectedRowId.HasValue || r.RowId == selectedRowId.Value))
            .ToList();

        var matchedPacked = (packedItems ?? Array.Empty<WorkOrderReservationSoRow>())
            .Where(r => r.IsPackedItem
                && r.ItemId == productionItemId
                && (!selectedRowId.HasValue
                    || r.RowId == selectedRowId.Value
                    || r.ParentDetailId == selectedRowId.Value))
            .ToList();

        if (!(keepClosedSelectedRow && selectedRowId.HasValue))
        {
            matchedSo = matchedSo.Where(r => !r.IsClosed).ToList();
            matchedPacked = matchedPacked.Where(r => !r.IsClosed && !r.IsParentRowClosed).ToList();
        }

        matchedSo.AddRange(matchedPacked);
        return matchedSo;
    }

    /// <summary>
    /// Validates that a Work Order's Finished Goods warehouse matches one of the Sales Order item or
    /// Product Bundle packed-item warehouses per ERPNext PR #70323 (<c>WorkOrderStockReservation</c>).
    /// </summary>
    public static void ValidateWorkOrderFgWarehouseAgainstSalesOrder(
        Guid? fgWarehouseId,
        IReadOnlyList<WorkOrderReservationSoRow> matchedRows)
    {
        var allowedWarehouses = matchedRows
            .Where(r => r.WarehouseId.HasValue)
            .Select(r => r.WarehouseId!.Value)
            .Distinct()
            .ToList();

        if (allowedWarehouses.Count > 0 && (!fgWarehouseId.HasValue || !allowedWarehouses.Contains(fgWarehouseId.Value)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("fgWarehouseId", fgWarehouseId?.ToString() ?? string.Empty)
                .WithData("detail", "Finished Goods Warehouse must match one of the Sales Order item or packed item warehouses.");
        }
    }

    /// <summary>
    /// Resolves the item ID, displayed available quantity, and post-selection refresh behavior when
    /// choosing an alternate item in Work Order <c>required_items</c> per ERPNext PR #72104
    /// (<c>work_order.js</c> &amp; <c>utils.js: select_alternate_items</c>):
    /// - Uses <c>alternateItemId ?? itemId</c> on both alternate-item and warehouse change events.
    /// - Reads <c>available_qty_at_source_warehouse</c> when configured, falling back to <c>actual_qty</c>.
    /// - Always triggers source-warehouse qty refresh after selection even if the warehouse did not change.
    /// </summary>
    public static AlternateItemStockLookupResult ResolveAlternateItemStockLookup(
        Guid itemId,
        Guid? alternateItemId,
        Guid? warehouseId,
        decimal availableQtyAtSourceWarehouse,
        decimal actualQty,
        bool useAvailableQtyAtSourceWarehouseField = true)
    {
        var effectiveItemId = alternateItemId.HasValue && alternateItemId.Value != Guid.Empty
            ? alternateItemId.Value
            : itemId;
        var canQueryStock = effectiveItemId != Guid.Empty && warehouseId.HasValue && warehouseId.Value != Guid.Empty;
        var initialDisplayedQty = useAvailableQtyAtSourceWarehouseField ? availableQtyAtSourceWarehouse : actualQty;

        return new AlternateItemStockLookupResult(
            EffectiveItemId: effectiveItemId,
            CanQueryStock: canQueryStock,
            InitialDisplayedQty: initialDisplayedQty,
            ShouldTriggerSourceWarehouseRefresh: true);
    }

    /// <summary>
    /// Formats the Plant Run machine holding label without rendering <c>"null"</c> when a stage has
    /// no output item per ERPNext PR #71101 (<c>PlantRun.vue: holding</c>).
    /// </summary>
    public static string FormatPlantStageHoldingLabel(
        decimal weight,
        bool isBusy,
        string? machineVerb,
        decimal plannedOutputQty,
        string? outputUom,
        string? outputItemName,
        string weightUom)
    {
        if (weight < 1m && isBusy)
        {
            var verb = string.IsNullOrWhiteSpace(machineVerb) ? "Running" : machineVerb.Trim();
            var uom = outputUom?.Trim() ?? string.Empty;
            return string.IsNullOrEmpty(uom)
                ? $"{verb} · {plannedOutputQty}"
                : $"{verb} · {plannedOutputQty} {uom}";
        }

        if (weight < 1m)
        {
            return "Empty";
        }

        var roundedWeight = Math.Round(weight, 0, MidpointRounding.AwayFromZero);
        var amount = string.IsNullOrWhiteSpace(weightUom)
            ? $"{roundedWeight}"
            : $"{roundedWeight} {weightUom.Trim()}";
        var item = isBusy ? machineVerb?.Trim() : outputItemName?.Trim();
        return string.IsNullOrWhiteSpace(item) ? amount : $"{item} · {amount}";
    }

    // ── PR #71685 (Part 3): Plant Run machine switching, held workstations, and free-machine hints ──

    /// <summary>
    /// Validates switching a Plant Run Job Card to a different machine per ERPNext PR #71685
    /// (<c>plant_run/actions.py: PlantRun.change_workstation</c>):
    /// blocks switching after time logs have started and restricts targets to alternative workstations
    /// of the same Workstation Type.
    /// </summary>
    public static void ValidatePlantWorkstationChange(
        string operationName,
        bool hasTimeLogs,
        string targetWorkstation,
        IReadOnlyList<string> alternativeWorkstations)
    {
        if (hasTimeLogs)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"The machine of {operationName} can be changed only before it starts");
        }

        if (string.IsNullOrWhiteSpace(targetWorkstation)
            || alternativeWorkstations == null
            || !alternativeWorkstations.Contains(targetWorkstation.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"{targetWorkstation} cannot do {operationName}. Select a machine of the same Workstation Type.");
        }
    }

    /// <summary>
    /// Identifies workstations unavailable right now because they are in <c>"Problem"</c> (breakdown) status
    /// or filled to production capacity by other draft <c>Work In Progress</c>/<c>On Hold</c> Job Cards
    /// per ERPNext PR #71685 (<c>plant_run/actions.py: get_held_workstations</c>).
    /// </summary>
    public static HashSet<string> GetHeldPlantWorkstations(
        IEnumerable<string> candidateWorkstations,
        IReadOnlySet<string>? brokenWorkstations,
        IReadOnlyDictionary<string, int>? capacityByWorkstation,
        IEnumerable<(Guid JobCardId, string Workstation, string Status, bool IsDraft)>? activeCards,
        Guid excludeJobCardId)
    {
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new HashSet<string>(
            (candidateWorkstations ?? Enumerable.Empty<string>()).Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w.Trim()),
            StringComparer.OrdinalIgnoreCase);

        if (brokenWorkstations != null)
        {
            foreach (var ws in brokenWorkstations)
            {
                if (!string.IsNullOrWhiteSpace(ws) && candidates.Contains(ws.Trim()))
                {
                    held.Add(ws.Trim());
                }
            }
        }

        if (activeCards != null)
        {
            var runningCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var card in activeCards)
            {
                if (!card.IsDraft || card.JobCardId == excludeJobCardId || string.IsNullOrWhiteSpace(card.Workstation))
                {
                    continue;
                }

                var ws = card.Workstation.Trim();
                if (!candidates.Contains(ws)) continue;

                var st = card.Status?.Trim() ?? string.Empty;
                if (string.Equals(st, "Work In Progress", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(st, "WorkInProgress", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(st, "On Hold", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(st, "OnHold", StringComparison.OrdinalIgnoreCase))
                {
                    runningCounts[ws] = runningCounts.GetValueOrDefault(ws, 0) + 1;
                }
            }

            foreach (var (ws, count) in runningCounts)
            {
                var capacity = capacityByWorkstation != null && capacityByWorkstation.TryGetValue(ws, out var cap) && cap > 0
                    ? cap
                    : 1;
                if (count >= capacity)
                {
                    held.Add(ws);
                }
            }
        }

        return held;
    }

    /// <summary>
    /// Builds Plant Run machine picker options and an actionable free-machines hint when the current
    /// machine is busy/broken per ERPNext PR #71685 (<c>PlantRun.get_machine_options</c> &amp;
    /// <c>get_free_machines_hint</c>).
    /// </summary>
    public static (IReadOnlyList<PlantMachineOption> Options, string FreeMachinesHint) BuildPlantMachineOptionsAndHint(
        string? currentWorkstation,
        IReadOnlyList<string> alternativeWorkstations,
        IReadOnlySet<string> freeWorkstationsAtNow,
        IReadOnlySet<string> heldWorkstations)
    {
        var options = (alternativeWorkstations ?? Array.Empty<string>())
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .Select(w => w.Trim())
            .Select(w => new PlantMachineOption(
                Workstation: w,
                IsFree: freeWorkstationsAtNow.Contains(w) && !heldWorkstations.Contains(w)))
            .ToList();

        var freeAlternatives = options
            .Where(o => o.IsFree && !string.Equals(o.Workstation, currentWorkstation?.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(o => o.Workstation)
            .ToList();

        var hint = freeAlternatives.Count == 0
            ? string.Empty
            : $"Free machines of the same type: {string.Join(", ", freeAlternatives)}. Select one in Machine and start again.";

        return (options, hint);
    }

    /// <summary>
    /// Returns whether a Work Order uses a WIP warehouse per ERPNext PR #71131
    /// (<c>WorkOrder.uses_wip_warehouse</c>): true unless <paramref name="skipTransfer"/> is set
    /// without <paramref name="fromWipWarehouse"/>.
    /// </summary>
    public static bool UsesWipWarehouse(bool skipTransfer, bool fromWipWarehouse)
    {
        return !skipTransfer || fromWipWarehouse;
    }

    /// <summary>
    /// Resolves the manufacture Stock Entry source warehouse for a Work Order per ERPNext PR #71131
    /// (<c>mapper.py: _set_stock_entry_warehouses</c>).
    /// </summary>
    public static Guid? ResolveManufactureSourceWarehouse(
        bool skipTransfer,
        bool fromWipWarehouse,
        Guid? wipWarehouseId,
        Guid? sourceWarehouseId)
    {
        return UsesWipWarehouse(skipTransfer, fromWipWarehouse) ? wipWarehouseId : sourceWarehouseId;
    }

    /// <summary>
    /// Resolves a Job Card's effective WIP warehouse from Work Order and operation row defaults
    /// per ERPNext PR #71131 (<c>mapper.py: _job_card_warehouse_values</c>).
    /// </summary>
    public static Guid? ResolveJobCardWipWarehouse(
        bool trackSemiFinishedGoods,
        bool skipTransfer,
        bool fromWipWarehouse,
        Guid? workOrderWipWarehouseId,
        Guid? workOrderSourceWarehouseId,
        Guid? operationWipWarehouseId,
        Guid? operationSourceWarehouseId)
    {
        var usesWip = UsesWipWarehouse(skipTransfer, fromWipWarehouse);
        if (trackSemiFinishedGoods && usesWip && operationWipWarehouseId.HasValue)
        {
            return operationWipWarehouseId;
        }

        if (usesWip)
        {
            return workOrderWipWarehouseId ?? operationWipWarehouseId;
        }

        return workOrderSourceWarehouseId ?? operationSourceWarehouseId;
    }

    /// <summary>
    /// Resolves the backflush basis (<c>BOM</c> vs <c>Material Transferred for Manufacture</c>) by
    /// picking the first non-empty BOM-level setting across candidate BOMs before falling back to
    /// Manufacturing Settings per ERPNext PR #71131 (<c>bom.py: get_backflush_based_on</c>).
    /// </summary>
    public static string? ResolveBackflushBasedOn(
        IEnumerable<string?>? bomBackflushSettings,
        string? manufacturingSettingsFallback)
    {
        if (bomBackflushSettings != null)
        {
            foreach (var candidate in bomBackflushSettings)
            {
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    return candidate.Trim();
                }
            }
        }

        return string.IsNullOrWhiteSpace(manufacturingSettingsFallback)
            ? null
            : manufacturingSettingsFallback.Trim();
    }

    /// <summary>
    /// Sums process loss quantities of non-finished-good Work Order operations sequenced strictly after
    /// <paramref name="currentOperationId"/> directly from operation rows per ERPNext PR #71131
    /// (<c>carried_cost.py: CarriedCost.get_later_loss</c>).
    /// </summary>
    public static decimal GetLaterOperationProcessLoss(
        Guid currentOperationId,
        IReadOnlyList<WorkOrderOperationLossRow>? operations)
    {
        if (operations == null || operations.Count == 0)
        {
            return 0m;
        }

        var seqById = new Dictionary<Guid, int>(operations.Count);
        foreach (var row in operations)
        {
            seqById[row.OperationId] = row.SequenceId > 0 ? row.SequenceId : row.RowIndex;
        }

        var currentSeq = seqById.TryGetValue(currentOperationId, out var seq) ? seq : 0;
        return operations
            .Where(row => !row.HasFinishedGood && seqById[row.OperationId] > currentSeq)
            .Sum(row => row.ProcessLossQty);
    }

    /// <summary>
    /// Computes a Work Order's <c>PlannedEndDate</c> from the latest operation <c>PlannedEndTime</c>
    /// across all operations (rather than taking only the final row) per ERPNext PR #67900
    /// (<c>work_order/services/operations.py</c>): parallel operations share a <c>SequenceId</c>, so an
    /// earlier row may finish later than the last row.
    /// </summary>
    public static DateTime? ResolvePlannedEndDate(IEnumerable<DateTime?>? operationPlannedEndTimes)
    {
        if (operationPlannedEndTimes == null)
        {
            return null;
        }

        DateTime? latest = null;
        foreach (var endTime in operationPlannedEndTimes)
        {
            if (endTime.HasValue && (!latest.HasValue || endTime.Value > latest.Value))
            {
                latest = endTime.Value;
            }
        }

        return latest;
    }

    /// <summary>
    /// Determines whether a Stock Entry row counts as consumed raw material when generating a BOM from
    /// a Work Order per ERPNext PR #67349 (<c>work_order.py: make_bom</c>):
    /// includes both <see cref="StockEntryType.Manufacture"/> and
    /// <see cref="StockEntryType.MaterialConsumptionForManufacture"/> submitted rows with no target warehouse.
    /// </summary>
    public static bool IsConsumedMaterialStockEntryForBomFromWorkOrder(
        StockEntryType entryType,
        bool isSubmitted,
        Guid? targetWarehouseId)
    {
        if (!isSubmitted || (targetWarehouseId.HasValue && targetWarehouseId.Value != Guid.Empty))
        {
            return false;
        }

        return entryType is StockEntryType.Manufacture or StockEntryType.MaterialConsumptionForManufacture;
    }

    /// <summary>
    /// Determines which <c>(ProductionPlanId, PlanRowId, OperationId)</c> schedule blocks are fully
    /// covered by Job Cards carrying booked load per ERPNext PR #67157 (<c>scheduling/loaders.py</c>):
    /// - Evaluates required qty net of upstream process loss (<c>OperationQty - UpstreamProcessLoss</c>)
    ///   per individual Work Order (<c>(Plan, PlanRow, Operation, WorkOrder)</c>).
    /// - Marks a plan-row operation as covered only when EVERY Work Order on that plan row and operation
    ///   has carried Job Card qty &gt;= its net required qty at field precision.
    /// </summary>
    public static HashSet<(Guid ProductionPlanId, Guid PlanRowId, Guid OperationId)> GetCoveredPlanRowOperations(
        IEnumerable<PlanWorkOrderOperationCoverage>? workOrderOperations,
        int precision = 4)
    {
        var covered = new HashSet<(Guid, Guid, Guid)>();
        if (workOrderOperations == null)
        {
            return covered;
        }

        var requiredByWoKey = new Dictionary<(Guid PlanId, Guid PlanRowId, Guid OperationId, Guid WorkOrderId), decimal>();
        var carriedByWoKey = new Dictionary<(Guid PlanId, Guid PlanRowId, Guid OperationId, Guid WorkOrderId), decimal>();

        foreach (var row in workOrderOperations)
        {
            var woKey = (row.ProductionPlanId, row.PlanRowId, row.OperationId, row.WorkOrderId);
            var netRequired = row.OperationQty - row.UpstreamProcessLoss;
            requiredByWoKey[woKey] = requiredByWoKey.GetValueOrDefault(woKey, 0m) + netRequired;
            carriedByWoKey[woKey] = carriedByWoKey.GetValueOrDefault(woKey, 0m) + row.CarriedJobCardQty;
        }

        var shortKeys = new HashSet<(Guid, Guid, Guid)>();
        foreach (var (woKey, requiredQty) in requiredByWoKey)
        {
            var planOpKey = (woKey.PlanId, woKey.PlanRowId, woKey.OperationId);
            covered.Add(planOpKey);

            var carriedRounded = Math.Round(carriedByWoKey.GetValueOrDefault(woKey, 0m), precision, MidpointRounding.AwayFromZero);
            var requiredRounded = Math.Round(requiredQty, precision, MidpointRounding.AwayFromZero);
            if (carriedRounded < requiredRounded)
            {
                shortKeys.Add(planOpKey);
            }
        }

        covered.ExceptWith(shortKeys);
        return covered;
    }

    /// <summary>
    /// Determines whether a submitted Closed or Completed Work Order still has unconsumed transferred
    /// components eligible for Return Components per ERPNext PR #67347 (<c>work_order.js</c>):
    /// aggregates <c>TransferredQty - ConsumedQty</c> per item across all required-item rows
    /// (since <c>ConsumedQty</c> already includes <c>ReturnedQty</c> and transfers/consumption can
    /// split across warehouse rows of the same item).
    /// </summary>
    public static bool HasPendingComponentsToReturn(
        bool isSubmitted,
        WorkOrderStatus status,
        IEnumerable<(Guid ItemId, decimal TransferredQty, decimal ConsumedQty)>? requiredItems,
        int precision = 4)
    {
        if (!isSubmitted || status is not (WorkOrderStatus.Closed or WorkOrderStatus.Completed) || requiredItems == null)
        {
            return false;
        }

        var pendingByItem = new Dictionary<Guid, decimal>();
        foreach (var (itemId, transferredQty, consumedQty) in requiredItems)
        {
            pendingByItem[itemId] = pendingByItem.GetValueOrDefault(itemId, 0m) + transferredQty - consumedQty;
        }

        return pendingByItem.Values.Any(qty => Math.Round(qty, precision, MidpointRounding.AwayFromZero) > 0m);
    }

    /// <summary>
    /// Resolves <c>(PlannedStartTime, PlannedEndTime)</c> for a Work Order operation from its Job Card's
    /// capacity-planned <paramref name="scheduledTimeLogs"/> per ERPNext PR #62862
    /// (<c>work_order/services/operations.py</c>): uses the FIRST scheduled block's <c>FromTime</c>
    /// (not the last block's) and the LAST scheduled block's <c>ToTime</c>.
    /// </summary>
    public static (DateTime? PlannedStartTime, DateTime? PlannedEndTime) ResolveCapacityPlannedOperationTimes(
        IReadOnlyList<(DateTime FromTime, DateTime ToTime)>? scheduledTimeLogs)
    {
        if (scheduledTimeLogs == null || scheduledTimeLogs.Count == 0)
        {
            return (null, null);
        }

        return (scheduledTimeLogs[0].FromTime, scheduledTimeLogs[^1].ToTime);
    }

    /// <summary>
    /// Consumes remaining projected/available sub-assembly stock across multiple Production Plan rows
    /// per ERPNext PR #62780 (<c>production_plan/services/sub_assembly_queries.py: _consume_projected_qty</c>):
    /// mutates <paramref name="availableStockByItem"/> across every row (instead of only the first row
    /// referencing a sub-assembly item) until available stock reaches zero, returning the net shortfall to produce.
    /// </summary>
    public static decimal ConsumeAvailableSubAssemblyStockForPlanRow(
        Guid subAssemblyItemId,
        decimal requiredQty,
        bool skipAvailableSubAssemblyItems,
        IDictionary<Guid, decimal> availableStockByItem)
    {
        if (!skipAvailableSubAssemblyItems || requiredQty <= 0m || availableStockByItem == null)
        {
            return requiredQty;
        }

        if (!availableStockByItem.TryGetValue(subAssemblyItemId, out var availableQty) || availableQty <= 0m)
        {
            return requiredQty;
        }

        if (availableQty >= requiredQty)
        {
            availableStockByItem[subAssemblyItemId] = availableQty - requiredQty;
            return 0m;
        }

        availableStockByItem[subAssemblyItemId] = 0m;
        return requiredQty - availableQty;
    }

    /// <summary>
    /// Computes the missing <c>FgCompletedQty</c> to restore on a submitted non-return
    /// <c>Material Transfer for Manufacture</c> Stock Entry created from a Material Request for a Job Card
    /// whose <c>FgCompletedQty</c> was saved as 0 per ERPNext PR #62572
    /// (<c>set_fg_qty_on_job_card_material_request_transfers.py</c>).
    /// </summary>
    public static decimal ResolveMissingJobCardMaterialRequestTransferFgQty(
        bool isSubmitted,
        string? purpose,
        Guid? jobCardId,
        decimal currentFgCompletedQty,
        bool isReturn,
        bool hasMaterialRequestItem,
        decimal jobCardForQuantity,
        decimal jobCardTransferredQty,
        int precision = 4)
    {
        var normalizedPurpose = (purpose ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        if (!isSubmitted
            || isReturn
            || !hasMaterialRequestItem
            || !jobCardId.HasValue
            || jobCardId.Value == Guid.Empty
            || currentFgCompletedQty != 0m
            || !normalizedPurpose.Equals("MaterialTransferforManufacture", StringComparison.OrdinalIgnoreCase))
        {
            return 0m;
        }

        var missing = Math.Round(jobCardForQuantity - jobCardTransferredQty, precision, MidpointRounding.AwayFromZero);
        return missing > 0m ? missing : 0m;
    }

    /// <summary>
    /// Determines whether a Work Order belongs in the Shop Floor <c>Completed</c> bucket per ERPNext PR #61955
    /// (<c>shop_floor.py: _bucket_criterion</c>): an open Work Order (<c>NotStarted</c> / <c>InProcess</c>)
    /// moves to <c>Completed</c> only when it has submitted Job Cards, zero draft Job Cards, AND zero
    /// incomplete Work Order operations (so partial submitted cards with remaining qty stay open).
    /// </summary>
    public static bool IsWorkOrderShopFloorCompleted(
        WorkOrderStatus status,
        bool hasSubmittedJobCard,
        bool hasDraftJobCard,
        bool hasIncompleteOperation)
    {
        if (status == WorkOrderStatus.Completed)
        {
            return true;
        }

        var isOpen = status is WorkOrderStatus.NotStarted or WorkOrderStatus.InProcess;
        return isOpen && hasSubmittedJobCard && !hasDraftJobCard && !hasIncompleteOperation;
    }

    /// <summary>
    /// Matches each Work Order Operation row to its corresponding source BOM Operation row when creating
    /// a BOM from a Work Order per ERPNext PR #61580 (<c>work_order.py: get_source_bom_operation</c>):
    /// prefers explicit <paramref name="explicitBomOperationId"/>; otherwise advances an occurrence counter
    /// per <c>(BomId, OperationId)</c> so repeated operations map to their own distinct BOM rows.
    /// </summary>
    public static Guid? MatchWorkOrderOperationToSourceBomRow(
        Guid? explicitBomOperationId,
        Guid bomId,
        Guid operationId,
        IReadOnlySet<Guid>? availableBomOperationIds,
        IReadOnlyDictionary<(Guid BomId, Guid OperationId), IReadOnlyList<Guid>>? sourcesByBomAndOp,
        IDictionary<(Guid BomId, Guid OperationId), int> occurrenceCounters)
    {
        if (explicitBomOperationId.HasValue
            && explicitBomOperationId.Value != Guid.Empty
            && availableBomOperationIds != null
            && availableBomOperationIds.Contains(explicitBomOperationId.Value))
        {
            return explicitBomOperationId.Value;
        }

        var key = (bomId, operationId);
        if (sourcesByBomAndOp == null || !sourcesByBomAndOp.TryGetValue(key, out var list) || list.Count == 0)
        {
            return null;
        }

        occurrenceCounters.TryGetValue(key, out var idx);
        occurrenceCounters[key] = idx + 1;
        return idx < list.Count ? list[idx] : list[^1];
    }

    /// <summary>
    /// Rejects Item Templates (<c>HasVariants == true</c>) on Production Plan rows per ERPNext PR #60641
    /// (<c>production_plan.py: validate_data</c>).
    /// </summary>
    public static void ValidateProductionPlanItemsNotTemplates(
        IEnumerable<(int RowIdx, string ItemCode, bool HasVariants)>? planItems)
    {
        if (planItems == null)
        {
            return;
        }

        foreach (var (rowIdx, itemCode, hasVariants) in planItems)
        {
            if (hasVariants)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowIdx", rowIdx)
                    .WithData("itemCode", itemCode)
                    .WithData("detail", $"Row #{rowIdx}: Item Template {itemCode} cannot be planned.");
            }
        }
    }

    /// <summary>
    /// Applies dated incoming supply against individual <c>(DemandDate, Qty)</c> parts of a merged MRP row
    /// per ERPNext PR #61619 (<c>master_production_schedule</c>): covers only demand parts whose date is
    /// on or after <paramref name="supplyDate"/>, returning total quantity covered and remaining uncovered demand parts.
    /// </summary>
    public static (decimal CoveredQty, IReadOnlyList<(DateTime DemandDate, decimal RemainingQty)> RemainingParts)
        CoverDatedMrpDemandParts(
            IEnumerable<(DateTime DemandDate, decimal Qty)>? demandParts,
            DateTime supplyDate,
            decimal availableSupplyQty)
    {
        var remaining = new List<(DateTime DemandDate, decimal RemainingQty)>();
        if (demandParts == null)
        {
            return (0m, remaining);
        }

        var supplyLeft = Math.Max(availableSupplyQty, 0m);
        var covered = 0m;
        var ordered = demandParts.OrderBy(p => p.DemandDate).ToList();

        foreach (var (demandDate, qty) in ordered)
        {
            var need = Math.Max(qty, 0m);
            if (supplyLeft > 0m && supplyDate.Date <= demandDate.Date && need > 0m)
            {
                var take = Math.Min(supplyLeft, need);
                covered += take;
                supplyLeft -= take;
                need -= take;
            }

            if (need > 0m)
            {
                remaining.Add((demandDate, need));
            }
        }

        return (covered, remaining);
    }

    /// <summary>
    /// Normalizes Manufacturing Settings capacity planning defaults per ERPNext PR #60544
    /// (<c>manufacturing_settings.py</c>): defaults <c>CapacityPlanningForDays</c> to <c>30</c>
    /// when zero/unset and <c>MinsBetweenOperations</c> to <c>10</c> when unset/negative.
    /// </summary>
    public static (int CapacityPlanningForDays, int MinsBetweenOperations) ResolveManufacturingCapacityPlanningDefaults(
        int? capacityPlanningForDays,
        int? minsBetweenOperations)
    {
        var days = capacityPlanningForDays.HasValue && capacityPlanningForDays.Value > 0
            ? capacityPlanningForDays.Value
            : 30;
        var mins = minsBetweenOperations.HasValue && minsBetweenOperations.Value >= 0
            ? minsBetweenOperations.Value
            : 10;
        return (days, mins);
    }

    /// <summary>
    /// Computes the maximum requestable Work Order quantity by rounding UP to <paramref name="qtyPrecision"/>
    /// per ERPNext PR #66276 (<c>work_order.js: get_max_requestable_qty</c>), so a pending raw material
    /// quantity whose equivalent FG qty falls below the qty precision remains requestable while the server
    /// caps each item against its rounded pending pool.
    /// </summary>
    public static decimal CalculateMaxRequestableWorkOrderQty(
        decimal workOrderQty,
        IEnumerable<(Guid ItemId, decimal RequiredQty, decimal CoveredQty)> requiredItems,
        int qtyPrecision = 3)
    {
        if (workOrderQty <= 0m || requiredItems == null)
        {
            return 0m;
        }

        var requiredByItem = new Dictionary<Guid, decimal>();
        var coveredByItem = new Dictionary<Guid, decimal>();
        foreach (var row in requiredItems)
        {
            if (row.RequiredQty <= 0m)
                continue;

            requiredByItem[row.ItemId] = requiredByItem.GetValueOrDefault(row.ItemId) + row.RequiredQty;
            coveredByItem[row.ItemId] = coveredByItem.GetValueOrDefault(row.ItemId) + row.CoveredQty;
        }

        decimal maxFraction = 0m;
        foreach (var (itemId, required) in requiredByItem)
        {
            var pending = required - coveredByItem.GetValueOrDefault(itemId);
            if (pending > 0m)
            {
                maxFraction = Math.Max(maxFraction, pending / required);
            }
        }

        if (maxFraction <= 0m)
        {
            return 0m;
        }

        var factor = (decimal)Math.Pow(10, qtyPrecision);
        var scaled = Math.Round(maxFraction * workOrderQty * factor, 9, MidpointRounding.AwayFromZero);
        return Math.Round(Math.Ceiling(scaled) / factor, qtyPrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes each required item's pending material pool rounded to <paramref name="precision"/>
    /// before demand allocation capping per ERPNext PR #66276 (<c>work_order/mapper.py: _allocate_material_demand</c>).
    /// </summary>
    public static Dictionary<Guid, decimal> CalculateRoundedPendingMaterialPool(
        IEnumerable<(Guid ItemId, decimal RequiredQty, decimal CoveredQty)> requiredItems,
        int precision = 4)
    {
        var requiredByItem = new Dictionary<Guid, decimal>();
        var coveredByItem = new Dictionary<Guid, decimal>();
        if (requiredItems != null)
        {
            foreach (var row in requiredItems)
            {
                requiredByItem[row.ItemId] = requiredByItem.GetValueOrDefault(row.ItemId) + row.RequiredQty;
                coveredByItem[row.ItemId] = coveredByItem.GetValueOrDefault(row.ItemId) + row.CoveredQty;
            }
        }

        var pool = new Dictionary<Guid, decimal>();
        foreach (var (itemId, required) in requiredByItem)
        {
            var pending = Math.Round(required - coveredByItem.GetValueOrDefault(itemId), precision, MidpointRounding.AwayFromZero);
            pool[itemId] = Math.Max(0m, pending);
        }

        return pool;
    }

    /// <summary>
    /// Scales a BOM secondary/scrap item's quantity and base cost by <c>workOrderQty / bomQty</c>
    /// per ERPNext PR #64089 (<c>work_order.py: set_secondary_items</c>): multiplies base cost by the
    /// Work Order-to-BOM ratio directly instead of multiplying by the already-scaled item quantity.
    /// </summary>
    public static (decimal ScaledQty, decimal ScaledAmount) ScaleBomSecondaryItemForWorkOrder(
        decimal bomSecondaryQty,
        decimal bomSecondaryBaseAmount,
        decimal bomQty,
        decimal workOrderQty,
        int amountPrecision = 2)
    {
        if (bomQty <= 0m || workOrderQty <= 0m)
        {
            return (0m, 0m);
        }

        var ratio = workOrderQty / bomQty;
        var scaledQty = bomSecondaryQty * ratio;
        var scaledAmount = Math.Round(bomSecondaryBaseAmount * ratio, amountPrecision, MidpointRounding.AwayFromZero);
        return (scaledQty, scaledAmount);
    }

    /// <summary>
    /// Resolves the per-material denominator <c>pending_qty</c> for transfer-based Manufacture Stock Entries
    /// per ERPNext PR #63123 (<c>manufacturing.py: add_raw_materials_based_on_transfer</c>):
    /// returns <c>null</c> when non-return work order has no pending qty to manufacture or <paramref name="fgCompletedQty"/> is 0;
    /// otherwise uses <c>transferredQty - materialConsumedForSum</c> and clamps to <paramref name="fgCompletedQty"/>
    /// when this entry covers all remaining pending qty so leftover transferred material is fully consumed.
    /// </summary>
    public static decimal? CalculatePerMaterialTransferCoveragePendingQty(
        decimal transferredQty,
        decimal producedQty,
        decimal processLossQty,
        decimal fgCompletedQty,
        decimal materialConsumedForSum,
        bool isReturn = false,
        int precision = 4)
    {
        var pendingQtyToMfg = transferredQty - producedQty - processLossQty;
        if (!isReturn && (Math.Round(pendingQtyToMfg, precision, MidpointRounding.AwayFromZero) <= 0m || fgCompletedQty == 0m))
        {
            return null;
        }

        var pendingQty = transferredQty - materialConsumedForSum;
        if (Math.Round(Math.Min(pendingQtyToMfg, pendingQty) - fgCompletedQty, precision, MidpointRounding.AwayFromZero) <= 0m)
        {
            pendingQty = fgCompletedQty;
        }

        return pendingQty;
    }

    /// <summary>
    /// Determines whether a Work Order required-item row needs its rate refreshed from the BOM
    /// per ERPNext PR #64090 (<c>work_order/services/required_items.py: _is_edited_item</c>):
    /// returns <c>true</c> when an existing row's item changed, or when a newly added row has no
    /// rate or is not present on the BOM.
    /// </summary>
    public static bool IsWorkOrderRequiredItemEdited(
        Guid? rowId,
        Guid currentItemId,
        decimal currentRate,
        IReadOnlyDictionary<Guid, Guid>? previousRowItemIds,
        IReadOnlySet<Guid>? bomItemIds)
    {
        if (rowId.HasValue
            && previousRowItemIds != null
            && previousRowItemIds.TryGetValue(rowId.Value, out var previousItemId))
        {
            return previousItemId != currentItemId;
        }

        return currentRate == 0m || bomItemIds == null || !bomItemIds.Contains(currentItemId);
    }

    /// <summary>
    /// Computes a Work Order required-item row's amount (<c>rate * requiredQty</c>) rounded to
    /// <paramref name="amountPrecision"/> per ERPNext PR #64090 (<c>set_required_item_amounts</c>).
    /// </summary>
    public static decimal CalculateWorkOrderRequiredItemAmount(
        decimal rate,
        decimal requiredQty,
        int amountPrecision = 2)
    {
        return Math.Round(rate * requiredQty, amountPrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Converts a BOM raw material rate into company currency using the BOM's conversion rate
    /// per ERPNext PR #64090 (<c>work_order/mapper.py: get_raw_material_rate</c>).
    /// </summary>
    public static decimal ConvertBomRawMaterialRateToCompanyCurrency(
        decimal bomRawMaterialRate,
        decimal bomConversionRate,
        int ratePrecision = 4)
    {
        var factor = bomConversionRate > 0m ? bomConversionRate : 1m;
        return Math.Round(bomRawMaterialRate * factor, ratePrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Returns true when a Work Order should collect operations from its BOM tree per ERPNext PR #63906
    /// (<c>work_order/services/operations.py: set_work_order_operations</c>): with multi-level BOM enabled,
    /// sub-assembly operations apply even when the top-level FG BOM has <c>with_operations = false</c>.
    /// </summary>
    public static bool ShouldCollectWorkOrderOperations(
        Guid? bomId,
        bool topLevelBomHasOperations,
        bool useMultiLevelBom)
    {
        if (!bomId.HasValue || bomId.Value == Guid.Empty)
        {
            return false;
        }

        return useMultiLevelBom || topLevelBomHasOperations;
    }

    /// <summary>
    /// Rounds a planned quantity up to the next whole unit when its UOM requires whole numbers
    /// per ERPNext PR #62647 (<c>planning_queries.py: round_up_to_whole_unit</c>).
    /// </summary>
    public static decimal RoundUpToWholeUnit(
        decimal qty,
        bool uomMustBeWholeNumber,
        int workOrderQtyPrecision = 4)
    {
        if (!uomMustBeWholeNumber)
        {
            return qty;
        }

        return Math.Ceiling(Math.Round(qty, workOrderQtyPrecision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Computes the gross quantity to manufacture before process loss so that <paramref name="qty"/>
    /// good units remain after <paramref name="lossPercentage"/> process loss, rounding up to a whole
    /// unit for whole-number UOMs per ERPNext PR #62647 (<c>planning_queries.py: get_qty_before_process_loss</c>).
    /// Returns <paramref name="qty"/> unchanged when <paramref name="lossPercentage"/> is &lt;= 0 or &gt;= 100.
    /// </summary>
    public static decimal CalculateQtyBeforeProcessLoss(
        decimal qty,
        decimal lossPercentage,
        bool uomMustBeWholeNumber,
        int workOrderQtyPrecision = 4)
    {
        var effectiveLoss = lossPercentage > 0m && lossPercentage < 100m ? lossPercentage : 0m;
        if (effectiveLoss == 0m)
        {
            return qty;
        }

        var gross = qty / (1m - (effectiveLoss / 100m));
        return RoundUpToWholeUnit(gross, uomMustBeWholeNumber, workOrderQtyPrecision);
    }

    /// <summary>
    /// Rounds a Work Order material demand quantity per ERPNext PR #63175
    /// (<c>work_order/mapper.py: _round_demand</c>): whole-number UOMs round UP even when demand is
    /// below field precision, rounding to 9 decimals first so float noise (e.g. <c>30 * 0.1</c>) does not add a unit.
    /// </summary>
    public static decimal RoundMaterialDemandQty(
        decimal qty,
        bool uomMustBeWholeNumber,
        int precision = 4)
    {
        if (qty <= 0m)
        {
            return 0m;
        }

        if (uomMustBeWholeNumber)
        {
            return Math.Ceiling(Math.Round(qty, 9, MidpointRounding.AwayFromZero));
        }

        return Math.Round(qty, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Allocates Work Order raw material demand across <c>(ItemId, SourceWarehouseId, OperationKey)</c>
    /// groups for a requested production fraction per ERPNext PR #63175
    /// (<c>work_order/mapper.py: _allocate_material_demand</c>):
    /// <list type="bullet">
    /// <item>Initializes item-level covered qty once with <c>RequestedQty + PickedQty</c>, then adds <c>TransferredQty</c> for every row.</item>
    /// <item>Rounds whole-number UOMs UP while capping allocations within both the item's rounded-up total and its unrounded pending pool.</item>
    /// </list>
    /// </summary>
    public static Dictionary<WorkOrderMaterialAllocationKey, decimal> AllocateWorkOrderMaterialDemand(
        IEnumerable<WorkOrderMaterialDemandRow> rows,
        decimal fraction,
        int precision = 4)
    {
        var result = new Dictionary<WorkOrderMaterialAllocationKey, decimal>();
        if (rows == null || fraction <= 0m)
        {
            return result;
        }

        var requiredByItem = new Dictionary<Guid, decimal>();
        var coveredByItem = new Dictionary<Guid, decimal>();
        var uomWholeByItem = new Dictionary<Guid, bool>();
        var requiredByGroup = new Dictionary<WorkOrderMaterialAllocationKey, decimal>();
        var groupOrder = new List<WorkOrderMaterialAllocationKey>();

        foreach (var row in rows)
        {
            requiredByItem[row.ItemId] = requiredByItem.GetValueOrDefault(row.ItemId) + row.RequiredQty;
            uomWholeByItem.TryAdd(row.ItemId, row.UomMustBeWholeNumber);
            if (!coveredByItem.ContainsKey(row.ItemId))
            {
                coveredByItem[row.ItemId] = row.RequestedQty + row.PickedQty;
            }
            coveredByItem[row.ItemId] += row.TransferredQty;

            var key = new WorkOrderMaterialAllocationKey(row.ItemId, row.SourceWarehouseId, row.OperationKey ?? string.Empty);
            if (!requiredByGroup.ContainsKey(key))
            {
                groupOrder.Add(key);
                requiredByGroup[key] = 0m;
            }
            requiredByGroup[key] += row.RequiredQty;
        }

        var pendingPool = new Dictionary<Guid, decimal>();
        var remainingByItem = new Dictionary<Guid, decimal>();
        foreach (var (itemId, requiredQty) in requiredByItem)
        {
            var pending = Math.Max(0m, requiredQty - coveredByItem[itemId]);
            pendingPool[itemId] = pending;
            var roundedItemTarget = RoundMaterialDemandQty(requiredQty * fraction, uomWholeByItem[itemId], precision);
            remainingByItem[itemId] = Math.Min(roundedItemTarget, pending);
        }

        foreach (var key in groupOrder)
        {
            var groupRequired = requiredByGroup[key];
            var itemRequired = requiredByItem[key.ItemId];
            if (itemRequired <= 0m)
            {
                continue;
            }

            var poolShare = pendingPool[key.ItemId] * groupRequired / itemRequired;
            var qty = RoundMaterialDemandQty(
                Math.Min(groupRequired * fraction, poolShare),
                uomWholeByItem[key.ItemId],
                precision);
            qty = Math.Min(qty, remainingByItem[key.ItemId]);
            if (qty > 0m)
            {
                result[key] = qty;
                remainingByItem[key.ItemId] -= qty;
            }
        }

        return result;
    }

    /// <summary>
    /// Determines whether a Material Request row counts toward a Work Order's pending requested
    /// material qty per ERPNext PR #63173 (<c>required_items.py: _material_request_pending_qty_by_item</c>):
    /// excludes requests tied to a Job Card (<c>jobCardId != null</c>) as well as Stopped or fully ordered MRs.
    /// </summary>
    public static bool ShouldIncludeMaterialRequestInWorkOrderPendingQty(
        bool isSubmitted,
        Guid? materialRequestWorkOrderId,
        Guid targetWorkOrderId,
        Guid? jobCardId,
        MyERP.Purchasing.MaterialRequestType requestType,
        string? status,
        decimal stockQty,
        decimal orderedQty)
    {
        return isSubmitted
            && materialRequestWorkOrderId == targetWorkOrderId
            && (!jobCardId.HasValue || jobCardId.Value == Guid.Empty)
            && requestType == MyERP.Purchasing.MaterialRequestType.MaterialTransfer
            && !string.Equals(status?.Trim(), "Stopped", StringComparison.OrdinalIgnoreCase)
            && stockQty > orderedQty;
    }

    /// <summary>
    /// Computes the allowed transfer quantity for a Work Order required item including the
    /// <c>transfer_extra_materials_percentage</c> allowance per ERPNext PR #63174
    /// (<c>required_items.py: get_allowed_transfer_qty</c>).
    /// </summary>
    public static decimal CalculateAllowedTransferQty(
        decimal requiredQty,
        decimal transferExtraMaterialsPercentage)
    {
        var pct = transferExtraMaterialsPercentage > 0m ? transferExtraMaterialsPercentage : 0m;
        return requiredQty + requiredQty * pct / 100m;
    }

    /// <summary>
    /// Validates an incoming Material Request quantity against a Work Order item's remaining
    /// transferable allowance (including <c>transfer_extra_materials_percentage</c>) per ERPNext PR #63174
    /// (<c>required_items.py: validate_pending_qty</c>).
    /// </summary>
    public static void ValidateIncomingWorkOrderMaterialRequestQty(
        decimal requiredQty,
        decimal transferExtraMaterialsPercentage,
        decimal transferredQty,
        decimal requestedQty,
        decimal pickedQty,
        decimal incomingQty,
        string itemCode,
        string uom,
        string workOrderNumber,
        int precision = 4)
    {
        var allowed = CalculateAllowedTransferQty(requiredQty, transferExtraMaterialsPercentage);
        var pending = Math.Round(allowed - transferredQty - requestedQty - pickedQty, precision, MidpointRounding.AwayFromZero);
        var roundedIncoming = Math.Round(incomingQty, precision, MidpointRounding.AwayFromZero);

        if (roundedIncoming > pending)
        {
            var availableDisplay = Math.Max(pending, 0m);
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("itemCode", itemCode ?? string.Empty)
                .WithData("pending", availableDisplay)
                .WithData("incoming", roundedIncoming)
                .WithData("workOrder", workOrderNumber ?? string.Empty)
                .WithData("detail", $"Only {availableDisplay} {uom} of {itemCode} is pending in Work Order {workOrderNumber}.");
        }
    }
}

public readonly record struct WorkOrderMaterialAllocationKey(
    Guid ItemId,
    Guid? SourceWarehouseId,
    string OperationKey);

public sealed record WorkOrderMaterialDemandRow(
    Guid ItemId,
    Guid? SourceWarehouseId,
    string? OperationKey,
    decimal RequiredQty,
    decimal RequestedQty,
    decimal PickedQty,
    decimal TransferredQty,
    bool UomMustBeWholeNumber = false);

public readonly record struct PlanWorkOrderOperationCoverage(
    Guid ProductionPlanId,
    Guid PlanRowId,
    Guid OperationId,
    Guid WorkOrderId,
    decimal OperationQty,
    decimal UpstreamProcessLoss,
    decimal CarriedJobCardQty);

public readonly record struct WorkOrderOperationLossRow(
    Guid OperationId,
    int RowIndex,
    int SequenceId,
    bool HasFinishedGood,
    decimal ProcessLossQty);

public readonly record struct PlantMachineOption(string Workstation, bool IsFree);

public sealed record WorkOrderReservationSoRow(
    Guid RowId,
    Guid ItemId,
    Guid? WarehouseId,
    decimal StockQty,
    decimal DeliveredQty,
    decimal ReservedQty,
    bool IsPackedItem = false,
    Guid? ParentDetailId = null,
    bool IsClosed = false,
    bool IsParentRowClosed = false);

public readonly record struct AlternateItemStockLookupResult(
    Guid EffectiveItemId,
    bool CanQueryStock,
    decimal InitialDisplayedQty,
    bool ShouldTriggerSourceWarehouseRefresh);

public sealed record PlantLotInput(
    decimal OperationQty,
    decimal LotShare,
    decimal OutputQty,
    decimal ClosingQty,
    bool IsLastLot,
    bool IsPackingStage,
    bool WaitsForEarlierStages,
    decimal FormulaTolerance,
    IReadOnlyList<PlantLotItemInput> Items);

public sealed record PlantLotItemInput(
    string RowKey,
    string ItemCode,
    string? ItemName,
    string Uom,
    decimal OperationPlannedQty,
    decimal? RequestedQty,
    bool IsUpstreamInput = false,
    decimal WaitingQty = 0m,
    string? SourceStageName = null,
    bool IsBalanceItem = false,
    decimal WeightFactor = 1m,
    decimal InStockQty = 0m,
    bool AllowNegativeStock = false);

public sealed record PlantLotEvaluationResult(
    decimal OutputQty,
    decimal ForQuantity,
    IReadOnlyDictionary<string, decimal> ResolvedQuantities,
    IReadOnlyDictionary<string, decimal> PlannedQuantities,
    string? StageError,
    IReadOnlyDictionary<string, string> RowErrors,
    IReadOnlyList<string> AllErrors);

public sealed record PlantPickTargetRow(
    string ItemCode,
    decimal Qty,
    decimal ConversionFactor = 1m,
    string? ExistingSerialAndBatchBundle = null);

public sealed record PlantSerialBatchPick(
    IReadOnlyList<string>? SerialNos = null,
    IReadOnlyDictionary<string, decimal>? BatchQuantities = null);

public sealed record WorkOrderOperationCostInput(
    Guid OperationId,
    string OperationName,
    Guid? WorkstationId,
    Guid? WorkstationTypeId,
    decimal ActualOperationTime,
    decimal ActualOperatingCost);

public sealed record WorkOrderOperationCostEntry(
    Guid OperationId,
    string OperationName,
    string? OperatingComponent,
    Guid? ExpenseAccountId,
    decimal Amount,
    bool IsComponentWise);

/// <summary>
/// Represents a calculated material requirement for production.
/// </summary>
public class WorkOrderMaterialRequirement
{
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public decimal RequiredQty { get; set; }
    public decimal Rate { get; set; }
    public Guid? SourceWarehouseId { get; set; }
}
