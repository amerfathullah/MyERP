using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Manufacturing;

/// <summary>
/// Work Order Stock Report — analyzes raw material availability and buildable quantity for active Work Orders.
/// Maps to ERPNext manufacturing/report/work_order_stock_report/work_order_stock_report.py.
/// </summary>
[Authorize(MyERPPermissions.Manufacturing.Default)]
public class WorkOrderStockReportAppService : ApplicationService, IWorkOrderStockReportAppService
{
    private readonly IRepository<WorkOrder, Guid> _workOrderRepository;
    private readonly IRepository<BillOfMaterials, Guid> _bomRepository;
    private readonly IRepository<Bin, Guid> _binRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Warehouse, Guid> _warehouseRepository;

    public WorkOrderStockReportAppService(
        IRepository<WorkOrder, Guid> workOrderRepository,
        IRepository<BillOfMaterials, Guid> bomRepository,
        IRepository<Bin, Guid> binRepository,
        IRepository<Item, Guid> itemRepository,
        IRepository<Warehouse, Guid> warehouseRepository)
    {
        _workOrderRepository = workOrderRepository;
        _bomRepository = bomRepository;
        _binRepository = binRepository;
        _itemRepository = itemRepository;
        _warehouseRepository = warehouseRepository;
    }

    public async Task<WorkOrderStockReportDto> GetReportAsync(WorkOrderStockReportRequestDto input)
    {
        var warehouseQuery = await _warehouseRepository.GetQueryableAsync();
        var companyWarehouses = warehouseQuery.Where(w => w.CompanyId == input.CompanyId).ToList();
        var warehouseMap = companyWarehouses.ToDictionary(w => w.Id, w => w);
        var companyWarehouseIds = companyWarehouses.Select(w => w.Id).ToList();

        var woQuery = await _workOrderRepository.WithDetailsAsync(w => w.RequiredItems);
        var query = woQuery
            .Where(w => w.CompanyId == input.CompanyId)
            .Where(w => w.Status != WorkOrderStatus.Completed
                     && w.Status != WorkOrderStatus.Cancelled
                     && w.Status != WorkOrderStatus.Closed);

        if (input.WorkOrderId.HasValue)
        {
            query = query.Where(w => w.Id == input.WorkOrderId.Value);
        }

        if (input.ItemId.HasValue)
        {
            query = query.Where(w => w.ItemId == input.ItemId.Value);
        }

        if (input.WarehouseId.HasValue)
        {
            // Per ERPNext PR #71436: expand group filter warehouse to its leaf descendants + self.
            var filterWarehouseIds = ExpandLeafWarehouseIds(input.WarehouseId.Value, warehouseMap);
            filterWarehouseIds.Add(input.WarehouseId.Value);
            query = query.Where(w =>
                (w.SourceWarehouseId.HasValue && filterWarehouseIds.Contains(w.SourceWarehouseId.Value))
                || w.RequiredItems.Any(r => r.SourceWarehouseId.HasValue && filterWarehouseIds.Contains(r.SourceWarehouseId.Value)));
        }

        var workOrders = query.OrderBy(w => w.WorkOrderNumber).ToList();
        if (!workOrders.Any())
        {
            return new WorkOrderStockReportDto
            {
                CompanyId = input.CompanyId
            };
        }

        var bomIds = workOrders.Select(w => w.BomId).Distinct().ToList();
        var bomQuery = await _bomRepository.WithDetailsAsync(b => b.Items);
        var boms = bomQuery.Where(b => bomIds.Contains(b.Id)).ToList();
        var bomMap = boms.ToDictionary(b => b.Id, b => b);

        var allItemIds = workOrders.Select(w => w.ItemId)
            .Concat(workOrders.SelectMany(w => w.RequiredItems.Select(r => r.ItemId)))
            .Concat(boms.SelectMany(b => b.Items.Select(i => i.ItemId)))
            .Distinct()
            .ToList();

        var itemQuery = await _itemRepository.GetQueryableAsync();
        var items = itemQuery.Where(i => allItemIds.Contains(i.Id)).ToList();
        var itemMap = items.ToDictionary(i => i.Id, i => i);

        var binQuery = await _binRepository.GetQueryableAsync();
        var bins = binQuery.Where(b => companyWarehouseIds.Contains(b.WarehouseId)).ToList();
        var binMap = bins
            .GroupBy(b => (b.ItemId, b.WarehouseId))
            .ToDictionary(g => g.Key, g => g.Sum(b => b.ActualQty));
        var itemTotalStockMap = bins
            .GroupBy(b => b.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(b => b.ActualQty));

        var rows = new List<WorkOrderStockReportRowDto>();

        foreach (var wo in workOrders)
        {
            var bom = bomMap.GetValueOrDefault(wo.BomId);
            var prodItem = itemMap.GetValueOrDefault(wo.ItemId);
            var prodItemCode = prodItem?.ItemCode ?? string.Empty;
            var prodItemName = prodItem?.ItemName ?? string.Empty;
            var bomNumber = bom?.BomNumber ?? string.Empty;
            var bomDesc = bom?.Notes ?? prodItemName;

            var defaultWhId = wo.SourceWarehouseId ?? input.WarehouseId;
            var defaultWhName = defaultWhId.HasValue ? warehouseMap.GetValueOrDefault(defaultWhId.Value)?.Name : null;

            var qtyToBuild = Math.Max(0, wo.Quantity - wo.ProducedQuantity);
            var componentDetails = new List<WorkOrderStockItemDetailDto>();

            var reqItemsCount = 0;
            var inStockCount = 0;
            var minBuildableQty = qtyToBuild;

            if (wo.RequiredItems.Any())
            {
                foreach (var reqItem in wo.RequiredItems)
                {
                    reqItemsCount++;
                    var rmItem = itemMap.GetValueOrDefault(reqItem.ItemId);
                    var rmCode = rmItem?.ItemCode ?? string.Empty;
                    var rmName = rmItem?.ItemName ?? reqItem.ItemName;

                    var itemWhId = reqItem.SourceWarehouseId ?? defaultWhId;
                    decimal rawWarehouseStock;
                    if (itemWhId.HasValue)
                    {
                        var leafWhIds = ExpandLeafWarehouseIds(itemWhId.Value, warehouseMap);
                        rawWarehouseStock = leafWhIds.Sum(whId => binMap.GetValueOrDefault((reqItem.ItemId, whId)));
                    }
                    else
                    {
                        rawWarehouseStock = itemTotalStockMap.GetValueOrDefault(reqItem.ItemId);
                    }

                    // Per ERPNext PR #71436: a net negative warehouse balance cannot take away stock already in WIP.
                    var inWipQty = Math.Max(0m, reqItem.TransferredQuantity - reqItem.ConsumedQuantity);
                    var actualStock = Math.Max(rawWarehouseStock, 0m) + inWipQty;

                    decimal perUnitReq;
                    if (bom != null && bom.Quantity > 0)
                    {
                        var bomLines = bom.Items.Where(bi => bi.ItemId == reqItem.ItemId).ToList();
                        if (bomLines.Any())
                        {
                            perUnitReq = bomLines.Sum(bi => bi.StockQty) / bom.Quantity;
                        }
                        else
                        {
                            perUnitReq = wo.Quantity > 0 ? reqItem.RequiredQuantity / wo.Quantity : reqItem.RequiredQuantity;
                        }
                    }
                    else
                    {
                        perUnitReq = wo.Quantity > 0 ? reqItem.RequiredQuantity / wo.Quantity : reqItem.RequiredQuantity;
                    }

                    if (perUnitReq <= 0)
                    {
                        perUnitReq = 1m;
                    }

                    var remainingItemReq = Math.Round(perUnitReq * qtyToBuild, 4, MidpointRounding.AwayFromZero);
                    var itemBuildableQty = Math.Floor(actualStock / perUnitReq);
                    var isInStock = Math.Round(actualStock, 4, MidpointRounding.AwayFromZero) >= remainingItemReq;

                    if (isInStock)
                    {
                        inStockCount++;
                    }

                    if (itemBuildableQty < minBuildableQty)
                    {
                        minBuildableQty = itemBuildableQty;
                    }

                    componentDetails.Add(new WorkOrderStockItemDetailDto
                    {
                        ItemId = reqItem.ItemId,
                        ItemCode = rmCode,
                        ItemName = rmName,
                        RequiredQty = Math.Round(remainingItemReq, 2),
                        AvailableQty = Math.Round(actualStock, 2),
                        BuildableQty = Math.Round(itemBuildableQty, 2),
                        IsInStock = isInStock
                    });
                }
            }
            else if (bom != null && bom.Items.Any())
            {
                foreach (var bItem in bom.Items)
                {
                    reqItemsCount++;
                    var rmItem = itemMap.GetValueOrDefault(bItem.ItemId);
                    var rmCode = rmItem?.ItemCode ?? string.Empty;
                    var rmName = rmItem?.ItemName ?? bItem.ItemName;

                    var itemWhId = bItem.SourceWarehouseId ?? defaultWhId;
                    decimal rawWarehouseStock;
                    if (itemWhId.HasValue)
                    {
                        var leafWhIds = ExpandLeafWarehouseIds(itemWhId.Value, warehouseMap);
                        rawWarehouseStock = leafWhIds.Sum(whId => binMap.GetValueOrDefault((bItem.ItemId, whId)));
                    }
                    else
                    {
                        rawWarehouseStock = itemTotalStockMap.GetValueOrDefault(bItem.ItemId);
                    }

                    var actualStock = Math.Max(rawWarehouseStock, 0m);

                    var perUnitReq = bom.Quantity > 0 ? bItem.StockQty / bom.Quantity : bItem.StockQty;
                    if (perUnitReq <= 0)
                    {
                        perUnitReq = 1m;
                    }

                    var remainingItemReq = Math.Round(perUnitReq * qtyToBuild, 4, MidpointRounding.AwayFromZero);
                    var itemBuildableQty = Math.Floor(actualStock / perUnitReq);
                    var isInStock = Math.Round(actualStock, 4, MidpointRounding.AwayFromZero) >= remainingItemReq;

                    if (isInStock)
                    {
                        inStockCount++;
                    }

                    if (itemBuildableQty < minBuildableQty)
                    {
                        minBuildableQty = itemBuildableQty;
                    }

                    componentDetails.Add(new WorkOrderStockItemDetailDto
                    {
                        ItemId = bItem.ItemId,
                        ItemCode = rmCode,
                        ItemName = rmName,
                        RequiredQty = Math.Round(remainingItemReq, 2),
                        AvailableQty = Math.Round(actualStock, 2),
                        BuildableQty = Math.Round(itemBuildableQty, 2),
                        IsInStock = isInStock
                    });
                }
            }

            var finalBuildableQty = reqItemsCount > 0 ? Math.Max(0, minBuildableQty) : qtyToBuild;
            var isReadyToBuild = reqItemsCount > 0 ? (inStockCount == reqItemsCount) : true;

            if (input.ReadyToBuildOnly && !isReadyToBuild)
            {
                continue;
            }

            rows.Add(new WorkOrderStockReportRowDto
            {
                WorkOrderId = wo.Id,
                WorkOrderNumber = wo.WorkOrderNumber,
                Status = wo.Status.ToString(),
                BomId = wo.BomId,
                BomNumber = bomNumber,
                Description = bomDesc,
                ProductionItemId = wo.ItemId,
                ProductionItemCode = prodItemCode,
                ProductionItemName = prodItemName,
                SourceWarehouseId = defaultWhId,
                SourceWarehouseName = defaultWhName,
                QtyToBuild = qtyToBuild,
                RequiredItemsCount = reqItemsCount,
                InStockItemsCount = inStockCount,
                BuildableQty = Math.Round(finalBuildableQty, 2),
                ReadyToBuild = isReadyToBuild,
                ComponentDetails = componentDetails
            });
        }

        return new WorkOrderStockReportDto
        {
            CompanyId = input.CompanyId,
            Rows = rows,
            TotalWorkOrders = rows.Count,
            ReadyToBuildCount = rows.Count(r => r.ReadyToBuild),
            NotReadyCount = rows.Count(r => !r.ReadyToBuild),
            TotalBuildableQty = rows.Sum(r => r.BuildableQty)
        };
    }

    /// <summary>
    /// Expands a group warehouse to all descendant leaf warehouse IDs (or returns the single leaf ID)
    /// per ERPNext PR #71436 (<c>work_order_stock_report.py:get_source_warehouses</c>).
    /// </summary>
    public static HashSet<Guid> ExpandLeafWarehouseIds(
        Guid warehouseId,
        IReadOnlyDictionary<Guid, Warehouse> warehouseMap)
    {
        var leaves = new HashSet<Guid>();
        if (!warehouseMap.TryGetValue(warehouseId, out var root) || !root.IsGroup)
        {
            leaves.Add(warehouseId);
            return leaves;
        }

        var childrenByParent = warehouseMap.Values
            .Where(w => w.ParentWarehouseId.HasValue)
            .GroupBy(w => w.ParentWarehouseId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        var visited = new HashSet<Guid> { warehouseId };
        var queue = new Queue<Guid>();
        queue.Enqueue(warehouseId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!childrenByParent.TryGetValue(current, out var children))
                continue;

            foreach (var child in children)
            {
                if (!visited.Add(child.Id))
                    continue;
                if (child.IsGroup)
                    queue.Enqueue(child.Id);
                else
                    leaves.Add(child.Id);
            }
        }

        return leaves;
    }
}
