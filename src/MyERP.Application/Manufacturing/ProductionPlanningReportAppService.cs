using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Manufacturing;

/// <summary>
/// Production Planning Report AppService.
/// Analyzes raw material requirements, warehouse stock allotment, shortages, and open PO arrivals for open production orders.
/// Maps to ERPNext manufacturing/report/production_planning_report/production_planning_report.py.
/// </summary>
[Authorize(MyERPPermissions.Manufacturing.Default)]
public class ProductionPlanningReportAppService : ApplicationService, IProductionPlanningReportAppService
{
    private readonly IRepository<WorkOrder, Guid> _workOrderRepository;
    private readonly IRepository<SalesOrder, Guid> _salesOrderRepository;
    private readonly IRepository<MaterialRequest, Guid> _materialRequestRepository;
    private readonly IRepository<BillOfMaterials, Guid> _bomRepository;
    private readonly IRepository<PurchaseOrder, Guid> _purchaseOrderRepository;
    private readonly IRepository<Bin, Guid> _binRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Warehouse, Guid> _warehouseRepository;
    private readonly IRepository<StockEntry, Guid>? _stockEntryRepository;
    private readonly IRepository<ItemDefault, Guid>? _itemDefaultRepository;

    public ProductionPlanningReportAppService(
        IRepository<WorkOrder, Guid> workOrderRepository,
        IRepository<SalesOrder, Guid> salesOrderRepository,
        IRepository<MaterialRequest, Guid> materialRequestRepository,
        IRepository<BillOfMaterials, Guid> bomRepository,
        IRepository<PurchaseOrder, Guid> purchaseOrderRepository,
        IRepository<Bin, Guid> binRepository,
        IRepository<Item, Guid> itemRepository,
        IRepository<Warehouse, Guid> warehouseRepository,
        IRepository<StockEntry, Guid>? stockEntryRepository = null,
        IRepository<ItemDefault, Guid>? itemDefaultRepository = null)
    {
        _workOrderRepository = workOrderRepository;
        _salesOrderRepository = salesOrderRepository;
        _materialRequestRepository = materialRequestRepository;
        _bomRepository = bomRepository;
        _purchaseOrderRepository = purchaseOrderRepository;
        _binRepository = binRepository;
        _itemRepository = itemRepository;
        _warehouseRepository = warehouseRepository;
        _stockEntryRepository = stockEntryRepository;
        _itemDefaultRepository = itemDefaultRepository;
    }

    public async Task<ProductionPlanningReportDto> GetReportAsync(ProductionPlanningReportFilterDto input)
    {
        var items = await _itemRepository.GetListAsync();
        var itemMap = items.ToDictionary(i => i.Id);

        var warehouses = await _warehouseRepository.GetListAsync();
        var warehouseMap = warehouses.ToDictionary(w => w.Id);

        var itemDefaultRepo = _itemDefaultRepository ?? LazyServiceProvider?.LazyGetService<IRepository<ItemDefault, Guid>>();
        var defaultWarehouses = new Dictionary<(Guid ItemId, Guid CompanyId), Guid>();
        if (itemDefaultRepo != null)
        {
            var allDefaults = await itemDefaultRepo.GetListAsync();
            foreach (var d in allDefaults.Where(d => d.DefaultWarehouseId.HasValue))
            {
                defaultWarehouses[(d.ItemId, d.CompanyId)] = d.DefaultWarehouseId!.Value;
            }
        }

        var bins = await _binRepository.GetListAsync();
        // Simulation tracking dictionary for stock allotment: (ItemId, WarehouseId) -> available actual qty
        var binTracker = bins.ToDictionary(b => (b.ItemId, b.WarehouseId), b => Math.Max(0m, b.ActualQty));

        // Get open Purchase Orders for expected arrival tracking
        var poQuery = await _purchaseOrderRepository.WithDetailsAsync(p => p.Items);
        var openPOQuery = poQuery
            .Where(p => p.Status != DocumentStatus.Draft &&
                        p.Status != DocumentStatus.Cancelled &&
                        p.Status != DocumentStatus.Closed &&
                        p.Status != DocumentStatus.Completed);

        if (input.CompanyId.HasValue)
        {
            openPOQuery = openPOQuery.Where(p => p.CompanyId == input.CompanyId.Value);
        }

        var openPOs = openPOQuery
            .ToList()
            .Where(p => p.PerReceived < 100m)
            .ToList();

        var rows = new List<ProductionPlanningReportRowDto>();

        var basedOn = string.IsNullOrWhiteSpace(input.BasedOn) ? "WorkOrder" : input.BasedOn.Trim();

        if (basedOn.Equals("WorkOrder", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessWorkOrdersAsync(input, itemMap, warehouseMap, defaultWarehouses, binTracker, openPOs, rows);
        }
        else if (basedOn.Equals("SalesOrder", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessSalesOrdersAsync(input, itemMap, warehouseMap, defaultWarehouses, binTracker, openPOs, rows);
        }
        else if (basedOn.Equals("MaterialRequest", StringComparison.OrdinalIgnoreCase))
        {
            await ProcessMaterialRequestsAsync(input, itemMap, warehouseMap, defaultWarehouses, binTracker, openPOs, rows);
        }

        // Apply filters (expanding group warehouses so child leaf rows stay visible per ERPNext PR #65741)
        if (input.RawMaterialWarehouseId.HasValue)
        {
            var allowedWhNames = GetExpandedWarehouseIds(input.RawMaterialWarehouseId.Value, warehouseMap)
                .Select(id => warehouseMap.TryGetValue(id, out var w) ? w.Name : null)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (allowedWhNames.Count > 0)
            {
                rows = rows.Where(r => allowedWhNames.Contains(r.RawMaterialWarehouse)).ToList();
            }
        }

        if (input.ItemId.HasValue && itemMap.TryGetValue(input.ItemId.Value, out var targetItem))
        {
            rows = rows.Where(r => r.ProductionItemCode.Equals(targetItem.ItemCode, StringComparison.OrdinalIgnoreCase)
                                || r.RawMaterialCode.Equals(targetItem.ItemCode, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (!string.IsNullOrWhiteSpace(input.SearchTerm))
        {
            var term = input.SearchTerm.Trim();
            rows = rows.Where(r =>
                r.OrderNo.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                r.ProductionItemCode.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                r.ProductionItemName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                r.RawMaterialCode.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                r.RawMaterialName.Contains(term, StringComparison.OrdinalIgnoreCase)
            ).ToList();
        }

        var report = new ProductionPlanningReportDto
        {
            TotalOrdersCount = rows.Select(r => r.OrderNo).Where(n => !string.IsNullOrEmpty(n)).Distinct().Count(),
            TotalRawMaterialsCount = rows.Select(r => r.RawMaterialCode).Where(c => !string.IsNullOrEmpty(c)).Distinct().Count(),
            TotalRequiredQty = rows.Sum(r => r.RequiredQty),
            TotalAllottedQty = rows.Sum(r => r.AllottedQty),
            TotalShortageQty = rows.Sum(r => r.ShortageQty),
            TotalExpectedArrivalQty = rows.Sum(r => r.ExpectedArrivalQty),
            Rows = rows
        };

        return report;
    }

    private async Task ProcessWorkOrdersAsync(
        ProductionPlanningReportFilterDto input,
        Dictionary<Guid, Item> itemMap,
        Dictionary<Guid, Warehouse> warehouseMap,
        Dictionary<(Guid ItemId, Guid CompanyId), Guid> defaultWarehouses,
        Dictionary<(Guid, Guid), decimal> binTracker,
        List<PurchaseOrder> openPOs,
        List<ProductionPlanningReportRowDto> rows)
    {
        var woQuery = await _workOrderRepository.WithDetailsAsync(w => w.RequiredItems);
        var workOrders = woQuery
            .Where(w => w.Status != WorkOrderStatus.Completed &&
                        w.Status != WorkOrderStatus.Cancelled &&
                        w.Status != WorkOrderStatus.Closed &&
                        w.Status != WorkOrderStatus.Stopped &&
                        w.Status != WorkOrderStatus.Draft)
            .OrderBy(w => w.PlannedStartDate.HasValue)
            .ThenBy(w => w.PlannedStartDate)
            .ThenBy(w => w.WorkOrderNumber)
            .ToList();

        if (input.CompanyId.HasValue)
        {
            workOrders = workOrders.Where(w => w.CompanyId == input.CompanyId.Value).ToList();
        }

        var woIds = workOrders.Select(w => w.Id).ToList();
        var seRepo = _stockEntryRepository ?? LazyServiceProvider?.LazyGetService<IRepository<StockEntry, Guid>>();
        var returnQtyMap = new Dictionary<(Guid WorkOrderId, Guid ItemId), decimal>();
        if (seRepo != null && woIds.Count > 0)
        {
            var seQuery = await seRepo.WithDetailsAsync(se => se.Items);
            var returnEntries = seQuery
                .Where(se => se.WorkOrderId.HasValue && woIds.Contains(se.WorkOrderId.Value))
                .Where(se => se.IsReturn && (se.Status == DocumentStatus.Submitted || se.Status == DocumentStatus.Posted))
                .ToList();

            foreach (var se in returnEntries)
            {
                foreach (var item in se.Items)
                {
                    var key = (se.WorkOrderId!.Value, item.ItemId);
                    var qty = item.StockQty > 0 ? item.StockQty : item.Quantity;
                    returnQtyMap[key] = returnQtyMap.GetValueOrDefault(key) + qty;
                }
            }
        }

        foreach (var wo in workOrders)
        {
            var prodItem = itemMap.TryGetValue(wo.ItemId, out var pi) ? pi : null;
            var prodItemCode = prodItem?.ItemCode ?? string.Empty;
            var prodItemName = prodItem?.ItemName ?? string.Empty;
            var fgWhName = GetWarehouseName(wo.FgWarehouseId, warehouseMap);

            // FG available qty in FG warehouse
            var fgAvailable = AllotStock(wo.ItemId, wo.FgWarehouseId, wo.Quantity, binTracker);

            var items = wo.RequiredItems.OrderBy(i => i.Id).ToList();
            if (!items.Any())
            {
                rows.Add(new ProductionPlanningReportRowDto
                {
                    RowId = Guid.NewGuid(),
                    OrderNo = wo.WorkOrderNumber,
                    OrderType = "Work Order",
                    ProductionItemCode = prodItemCode,
                    ProductionItemName = prodItemName,
                    ForWarehouse = fgWhName,
                    QtyToManufacture = wo.Quantity,
                    AvailableProductionQty = fgAvailable,
                    PlannedDate = wo.PlannedStartDate,
                    RequiredQty = 0,
                    AllottedQty = 0
                });
                continue;
            }

            foreach (var rm in items)
            {
                var rawItem = itemMap.TryGetValue(rm.ItemId, out var ri) ? ri : null;
                var fallbackWhId = rm.SourceWarehouseId
                    ?? ResolveDefaultWarehouseId(rm.ItemId, wo.CompanyId, defaultWarehouses, rawItem)
                    ?? wo.SourceWarehouseId
                    ?? wo.FgWarehouseId;
                var candidateWhIds = ResolveCandidateWarehouseIds(input.RawMaterialWarehouseId, fallbackWhId, warehouseMap);

                var returnedQty = returnQtyMap.GetValueOrDefault((wo.Id, rm.ItemId));
                // Per ERPNext PR #61431 (commit 843035248a): count returned materials as needed in planning report.
                // In MyERP, rm.TransferredQuantity was deducted upon return, so gross transferred is rm.TransferredQuantity + returnedQty.
                var grossTransferred = rm.TransferredQuantity + returnedQty;
                var grossIssued = Math.Max(grossTransferred, rm.ConsumedQuantity);
                var issuedQty = Math.Max(0m, grossIssued - returnedQty);
                var netRequiredQty = Math.Max(rm.RequiredQuantity - issuedQty, 0m);

                EmitRawMaterialRows(
                    rows,
                    orderNo: wo.WorkOrderNumber,
                    orderType: "Work Order",
                    prodItemCode: prodItemCode,
                    prodItemName: prodItemName,
                    forWarehouse: fgWhName,
                    qtyToManufacture: wo.Quantity,
                    availableProductionQty: fgAvailable,
                    plannedDate: wo.PlannedStartDate,
                    rawItem: rawItem,
                    fallbackRawName: rm.ItemName,
                    itemId: rm.ItemId,
                    requiredQty: netRequiredQty,
                    candidateWarehouseIds: candidateWhIds,
                    warehouseMap: warehouseMap,
                    binTracker: binTracker,
                    openPOs: openPOs);
            }
        }
    }

    private async Task ProcessSalesOrdersAsync(
        ProductionPlanningReportFilterDto input,
        Dictionary<Guid, Item> itemMap,
        Dictionary<Guid, Warehouse> warehouseMap,
        Dictionary<(Guid ItemId, Guid CompanyId), Guid> defaultWarehouses,
        Dictionary<(Guid, Guid), decimal> binTracker,
        List<PurchaseOrder> openPOs,
        List<ProductionPlanningReportRowDto> rows)
    {
        var soQuery = await _salesOrderRepository.WithDetailsAsync(s => s.Items);
        var salesOrderQuery = soQuery
            .Where(s => s.Status != DocumentStatus.Draft &&
                        s.Status != DocumentStatus.Cancelled &&
                        s.Status != DocumentStatus.Closed &&
                        s.Status != DocumentStatus.Completed)
            .OrderBy(s => s.OrderDate)
            .ThenBy(s => s.OrderNumber);

        if (input.CompanyId.HasValue)
        {
            salesOrderQuery = salesOrderQuery
                .Where(s => s.CompanyId == input.CompanyId.Value)
                .OrderBy(s => s.OrderDate)
                .ThenBy(s => s.OrderNumber);
        }

        var salesOrders = salesOrderQuery
            .ToList()
            .Where(s => s.PerDelivered < 100m)
            .ToList();

        var bomMap = await BuildActiveBomMapAsync(input.CompanyId);

        foreach (var so in salesOrders)
        {
            foreach (var soItem in so.Items.OrderBy(i => i.Id))
            {
                if (soItem.IsClosed) continue;
                var prodItem = itemMap.TryGetValue(soItem.ItemId, out var pi) ? pi : null;
                var prodItemCode = prodItem?.ItemCode ?? string.Empty;
                var prodItemName = prodItem?.ItemName ?? soItem.Description;

                var pendingQty = soItem.PendingDeliveryQty;
                if (pendingQty <= 0) continue;

                if (!bomMap.TryGetValue(soItem.ItemId, out var bom))
                {
                    // Per ERPNext PR #64317 (commit 007b7f3162 / b7fa9539a2):
                    // Net delivered Product Bundle demand in MRP.
                    // If the item is a Product Bundle, compute undelivered component demand:
                    // component.qty * pending_qty / so_item.qty
                    var bundleRepo = LazyServiceProvider.LazyGetService<IRepository<ProductBundle, Guid>>();
                    if (bundleRepo != null)
                    {
                        ProductBundle? bundle = null;
                        if (soItem.ProductBundleId.HasValue)
                        {
                            bundle = await bundleRepo.FindAsync(soItem.ProductBundleId.Value);
                        }
                        if (bundle == null)
                        {
                            var bundleQ = await bundleRepo.GetQueryableAsync();
                            bundle = bundleQ.FirstOrDefault(b => b.ItemId == soItem.ItemId && b.IsActive && !b.IsDisabled);
                        }

                        if (bundle != null && bundle.Items.Count > 0 && pendingQty > 0)
                        {
                            var bundleFgAvailable = AllotStock(soItem.ItemId, null, pendingQty, binTracker);

                            foreach (var bItem in bundle.Items)
                            {
                                // In ProductBundle, bItem.Qty is the component quantity per bundle unit.
                                // PR #64317 / commit 007b7f3162: pending demand = bItem.Qty * pendingQty (netting delivered bundles)
                                var reqQty = Math.Round(bItem.Qty * pendingQty, 4);
                                var rawItem = itemMap.TryGetValue(bItem.ComponentItemId, out var ri) ? ri : null;
                                var fallbackWhId = ResolveDefaultWarehouseId(bItem.ComponentItemId, so.CompanyId, defaultWarehouses, rawItem);
                                var candidateWhIds = ResolveCandidateWarehouseIds(input.RawMaterialWarehouseId, fallbackWhId, warehouseMap);

                                EmitRawMaterialRows(
                                    rows,
                                    orderNo: so.OrderNumber,
                                    orderType: "Sales Order",
                                    prodItemCode: prodItemCode,
                                    prodItemName: prodItemName,
                                    forWarehouse: string.Empty,
                                    qtyToManufacture: pendingQty,
                                    availableProductionQty: bundleFgAvailable,
                                    plannedDate: soItem.DeliveryDate ?? so.OrderDate,
                                    rawItem: rawItem,
                                    fallbackRawName: bItem.ItemName,
                                    itemId: bItem.ComponentItemId,
                                    requiredQty: reqQty,
                                    candidateWarehouseIds: candidateWhIds,
                                    warehouseMap: warehouseMap,
                                    binTracker: binTracker,
                                    openPOs: openPOs);
                            }
                            continue;
                        }
                    }

                    continue;
                }

                var fgWhId = bom.TargetWarehouseId;
                var fgWhName = GetWarehouseName(fgWhId, warehouseMap);

                var fgAvailable = AllotStock(soItem.ItemId, fgWhId, pendingQty, binTracker);

                foreach (var bomItem in bom.Items.OrderBy(i => i.Id))
                {
                    var reqQty = bom.Quantity > 0 ? (bomItem.Quantity / bom.Quantity) * pendingQty : bomItem.Quantity * pendingQty;

                    var rawItem = itemMap.TryGetValue(bomItem.ItemId, out var ri) ? ri : null;
                    var fallbackWhId = bomItem.SourceWarehouseId
                        ?? bom.SourceWarehouseId
                        ?? ResolveDefaultWarehouseId(bomItem.ItemId, so.CompanyId, defaultWarehouses, rawItem)
                        ?? fgWhId;
                    var candidateWhIds = ResolveCandidateWarehouseIds(input.RawMaterialWarehouseId, fallbackWhId, warehouseMap);

                    EmitRawMaterialRows(
                        rows,
                        orderNo: so.OrderNumber,
                        orderType: "Sales Order",
                        prodItemCode: prodItemCode,
                        prodItemName: prodItemName,
                        forWarehouse: fgWhName,
                        qtyToManufacture: pendingQty,
                        availableProductionQty: fgAvailable,
                        plannedDate: soItem.DeliveryDate ?? so.OrderDate,
                        rawItem: rawItem,
                        fallbackRawName: bomItem.ItemName,
                        itemId: bomItem.ItemId,
                        requiredQty: reqQty,
                        candidateWarehouseIds: candidateWhIds,
                        warehouseMap: warehouseMap,
                        binTracker: binTracker,
                        openPOs: openPOs);
                }
            }
        }
    }

    private async Task ProcessMaterialRequestsAsync(
        ProductionPlanningReportFilterDto input,
        Dictionary<Guid, Item> itemMap,
        Dictionary<Guid, Warehouse> warehouseMap,
        Dictionary<(Guid ItemId, Guid CompanyId), Guid> defaultWarehouses,
        Dictionary<(Guid, Guid), decimal> binTracker,
        List<PurchaseOrder> openPOs,
        List<ProductionPlanningReportRowDto> rows)
    {
        var mrQuery = await _materialRequestRepository.WithDetailsAsync(m => m.Items);
        var requestQuery = mrQuery
            .Where(m => m.Status != DocumentStatus.Draft &&
                        m.Status != DocumentStatus.Cancelled &&
                        m.Status != DocumentStatus.Closed &&
                        m.Status != DocumentStatus.Completed &&
                        m.RequestType == MaterialRequestType.Manufacture)
            .OrderBy(m => m.RequiredByDate ?? m.RequestDate)
            .ThenBy(m => m.RequestNumber);

        if (input.CompanyId.HasValue)
        {
            requestQuery = requestQuery
                .Where(m => m.CompanyId == input.CompanyId.Value)
                .OrderBy(m => m.RequiredByDate ?? m.RequestDate)
                .ThenBy(m => m.RequestNumber);
        }

        var requests = requestQuery
            .ToList()
            .Where(m => m.PerOrdered < 100m)
            .ToList();

        var bomMap = await BuildActiveBomMapAsync(input.CompanyId);

        foreach (var mr in requests)
        {
            foreach (var mrItem in mr.Items.OrderBy(i => i.Id))
            {
                var prodItem = itemMap.TryGetValue(mrItem.ItemId, out var pi) ? pi : null;
                var prodItemCode = prodItem?.ItemCode ?? string.Empty;
                var prodItemName = prodItem?.ItemName ?? mrItem.ItemName;

                var targetQty = mrItem.StockQty > 0 ? mrItem.StockQty : mrItem.Quantity;
                var pendingQty = Math.Max(0m, targetQty - mrItem.OrderedQuantity);
                if (pendingQty <= 0) continue;

                if (!bomMap.TryGetValue(mrItem.ItemId, out var bom))
                {
                    continue;
                }

                var fgWhId = mrItem.WarehouseId ?? mr.TargetWarehouseId ?? bom.TargetWarehouseId;
                var fgWhName = GetWarehouseName(fgWhId, warehouseMap);

                var fgAvailable = AllotStock(mrItem.ItemId, fgWhId, pendingQty, binTracker);

                foreach (var bomItem in bom.Items.OrderBy(i => i.Id))
                {
                    var reqQty = bom.Quantity > 0 ? (bomItem.Quantity / bom.Quantity) * pendingQty : bomItem.Quantity * pendingQty;

                    var rawItem = itemMap.TryGetValue(bomItem.ItemId, out var ri) ? ri : null;
                    var fallbackWhId = bomItem.SourceWarehouseId
                        ?? ResolveDefaultWarehouseId(bomItem.ItemId, mr.CompanyId, defaultWarehouses, rawItem)
                        ?? mr.SourceWarehouseId
                        ?? bom.SourceWarehouseId;
                    var candidateWhIds = ResolveCandidateWarehouseIds(input.RawMaterialWarehouseId, fallbackWhId, warehouseMap);

                    EmitRawMaterialRows(
                        rows,
                        orderNo: mr.RequestNumber,
                        orderType: "Material Request",
                        prodItemCode: prodItemCode,
                        prodItemName: prodItemName,
                        forWarehouse: fgWhName,
                        qtyToManufacture: pendingQty,
                        availableProductionQty: fgAvailable,
                        plannedDate: mr.RequiredByDate ?? mr.RequestDate,
                        rawItem: rawItem,
                        fallbackRawName: bomItem.ItemName,
                        itemId: bomItem.ItemId,
                        requiredQty: reqQty,
                        candidateWarehouseIds: candidateWhIds,
                        warehouseMap: warehouseMap,
                        binTracker: binTracker,
                        openPOs: openPOs);
                }
            }
        }
    }

    private static Guid? ResolveDefaultWarehouseId(
        Guid itemId,
        Guid? companyId,
        Dictionary<(Guid ItemId, Guid CompanyId), Guid> defaultWarehouses,
        Item? item)
    {
        if (companyId.HasValue && defaultWarehouses.TryGetValue((itemId, companyId.Value), out var defaultWhId))
        {
            return defaultWhId;
        }

        return item?.DefaultWarehouseId;
    }

    private static List<Guid> ResolveCandidateWarehouseIds(
        Guid? filterWarehouseId,
        Guid? fallbackWarehouseId,
        Dictionary<Guid, Warehouse> warehouseMap)
    {
        var rootWhId = filterWarehouseId ?? fallbackWarehouseId;
        if (!rootWhId.HasValue)
        {
            return [];
        }

        return GetExpandedWarehouseIds(rootWhId.Value, warehouseMap);
    }

    private static List<Guid> GetExpandedWarehouseIds(
        Guid rootWarehouseId,
        Dictionary<Guid, Warehouse> warehouseMap)
    {
        if (!warehouseMap.TryGetValue(rootWarehouseId, out var rootWarehouse) || !rootWarehouse.IsGroup)
        {
            return [rootWarehouseId];
        }

        var childrenByParent = warehouseMap.Values
            .Where(w => w.ParentWarehouseId.HasValue)
            .GroupBy(w => w.ParentWarehouseId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(w => w.Name).ThenBy(w => w.Id).ToList());

        var leafIds = new List<Guid>();
        var visited = new HashSet<Guid> { rootWarehouseId };
        var queue = new Queue<Guid>();
        queue.Enqueue(rootWarehouseId);

        while (queue.Count > 0)
        {
            var currentId = queue.Dequeue();
            if (!childrenByParent.TryGetValue(currentId, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                if (!visited.Add(child.Id))
                {
                    continue;
                }

                if (child.IsGroup)
                {
                    queue.Enqueue(child.Id);
                }
                else
                {
                    leafIds.Add(child.Id);
                }
            }
        }

        return leafIds.Count > 0 ? leafIds : [rootWarehouseId];
    }

    private static void EmitRawMaterialRows(
        List<ProductionPlanningReportRowDto> rows,
        string orderNo,
        string orderType,
        string prodItemCode,
        string prodItemName,
        string forWarehouse,
        decimal qtyToManufacture,
        decimal availableProductionQty,
        DateTime? plannedDate,
        Item? rawItem,
        string? fallbackRawName,
        Guid itemId,
        decimal requiredQty,
        List<Guid> candidateWarehouseIds,
        Dictionary<Guid, Warehouse> warehouseMap,
        Dictionary<(Guid, Guid), decimal> binTracker,
        List<PurchaseOrder> openPOs)
    {
        var rawCode = rawItem?.ItemCode ?? string.Empty;
        var rawName = rawItem?.ItemName ?? fallbackRawName ?? string.Empty;

        if (candidateWarehouseIds.Count == 0)
        {
            var (arrivalDate, arrivalQty) = GetPoArrival(openPOs, itemId, null);
            rows.Add(new ProductionPlanningReportRowDto
            {
                RowId = Guid.NewGuid(),
                OrderNo = orderNo,
                OrderType = orderType,
                ProductionItemCode = prodItemCode,
                ProductionItemName = prodItemName,
                ForWarehouse = forWarehouse,
                QtyToManufacture = qtyToManufacture,
                AvailableProductionQty = availableProductionQty,
                PlannedDate = plannedDate,
                RawMaterialCode = rawCode,
                RawMaterialName = rawName,
                RawMaterialWarehouse = string.Empty,
                RequiredQty = requiredQty,
                AllottedQty = 0m,
                ExpectedArrivalDate = arrivalDate,
                ExpectedArrivalQty = arrivalQty
            });
            return;
        }

        // Track remaining demand across child warehouses so group selection never over-allots in total
        var remainingQty = requiredQty;
        var allocations = new List<(Guid WarehouseId, decimal AllottedQty)>();

        foreach (var whId in candidateWarehouseIds)
        {
            if (remainingQty <= 0m)
            {
                break;
            }

            var allotted = AllotStock(itemId, whId, remainingQty, binTracker);
            if (allotted > 0m)
            {
                remainingQty -= allotted;
                allocations.Add((whId, allotted));
            }
        }

        if (allocations.Count == 0)
        {
            var fallbackWhId = candidateWarehouseIds[^1];
            var (arrivalDate, arrivalQty) = GetPoArrival(openPOs, itemId, fallbackWhId);
            rows.Add(new ProductionPlanningReportRowDto
            {
                RowId = Guid.NewGuid(),
                OrderNo = orderNo,
                OrderType = orderType,
                ProductionItemCode = prodItemCode,
                ProductionItemName = prodItemName,
                ForWarehouse = forWarehouse,
                QtyToManufacture = qtyToManufacture,
                AvailableProductionQty = availableProductionQty,
                PlannedDate = plannedDate,
                RawMaterialCode = rawCode,
                RawMaterialName = rawName,
                RawMaterialWarehouse = GetWarehouseName(fallbackWhId, warehouseMap),
                RequiredQty = requiredQty,
                AllottedQty = 0m,
                ExpectedArrivalDate = arrivalDate,
                ExpectedArrivalQty = arrivalQty
            });
            return;
        }

        for (var i = 0; i < allocations.Count; i++)
        {
            var (whId, allotted) = allocations[i];
            var isLast = i == allocations.Count - 1;
            var rowRequired = isLast ? allotted + remainingQty : allotted;
            var (arrivalDate, arrivalQty) = GetPoArrival(openPOs, itemId, whId);

            rows.Add(new ProductionPlanningReportRowDto
            {
                RowId = Guid.NewGuid(),
                OrderNo = orderNo,
                OrderType = orderType,
                ProductionItemCode = prodItemCode,
                ProductionItemName = prodItemName,
                ForWarehouse = forWarehouse,
                QtyToManufacture = qtyToManufacture,
                AvailableProductionQty = availableProductionQty,
                PlannedDate = plannedDate,
                RawMaterialCode = rawCode,
                RawMaterialName = rawName,
                RawMaterialWarehouse = GetWarehouseName(whId, warehouseMap),
                RequiredQty = rowRequired,
                AllottedQty = allotted,
                ExpectedArrivalDate = arrivalDate,
                ExpectedArrivalQty = arrivalQty
            });
        }
    }

    private static string GetWarehouseName(Guid? warehouseId, Dictionary<Guid, Warehouse> warehouseMap)
    {
        if (warehouseId.HasValue && warehouseMap.TryGetValue(warehouseId.Value, out var wh))
        {
            return wh.Name;
        }
        return string.Empty;
    }

    private static decimal AllotStock(Guid itemId, Guid? warehouseId, decimal requiredQty, Dictionary<(Guid, Guid), decimal> binTracker)
    {
        if (!warehouseId.HasValue) return 0m;
        var key = (itemId, warehouseId.Value);
        if (binTracker.TryGetValue(key, out var available) && available > 0m)
        {
            var allotted = Math.Min(requiredQty, available);
            binTracker[key] = available - allotted;
            return allotted;
        }
        return 0m;
    }

    private static (DateTime? arrivalDate, decimal arrivalQty) GetPoArrival(
        List<PurchaseOrder> openPOs,
        Guid itemId,
        Guid? warehouseId)
    {
        var matchingItems = openPOs
            .SelectMany(po => po.Items.Select(item => new { PO = po, Item = item }))
            .Where(x => !x.Item.IsClosed && x.Item.ItemId == itemId && x.Item.PendingReceiptQty > 0)
            .Where(x => !warehouseId.HasValue || !x.Item.WarehouseId.HasValue || x.Item.WarehouseId.Value == warehouseId.Value)
            .ToList();

        if (!matchingItems.Any())
        {
            return (null, 0m);
        }

        var earliestDate = matchingItems
            .Select(x => x.Item.GetEffectiveExpectedDate(x.PO.ExpectedDeliveryDate))
            .Where(d => d.HasValue)
            .OrderBy(d => d)
            .FirstOrDefault();

        var totalQty = matchingItems.Sum(x => x.Item.PendingReceiptQty);

        return (earliestDate, totalQty);
    }

    private async Task<Dictionary<Guid, BillOfMaterials>> BuildActiveBomMapAsync(Guid? companyId)
    {
        var boms = await _bomRepository.WithDetailsAsync(b => b.Items);
        var query = boms.Where(b => b.IsActive);
        if (companyId.HasValue)
        {
            query = query.Where(b => b.CompanyId == companyId.Value);
        }

        return query
            .ToList()
            .GroupBy(b => b.ItemId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(b => b.IsDefault).ThenBy(b => b.BomNumber).First());
    }
}
