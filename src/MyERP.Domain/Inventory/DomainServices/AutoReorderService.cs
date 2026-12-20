using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;
using Volo.Abp.Guids;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Auto-reorder service — checks stock levels and creates Material Requests
/// for items that have fallen below their reorder level.
///
/// ERPNext equivalent: stock/reorder_item.py (runs as scheduled job)
///
/// Trigger: called after stock movements (DN submit, SE post) or via scheduled job.
/// Logic: projected_qty (from Bin) &lt; reorder_level → create MR for reorder_qty.
///
/// Per-warehouse override: if an Item has ItemReorder rows (per ERPNext's Item Reorder
/// child table), each row's WarehouseReorderLevel/Qty/MaterialRequestType replace the
/// Item's single global ReorderLevel/ReorderQty/DefaultMaterialRequestType for that
/// warehouse. A row's optional WarehouseGroupId ("Check Availability in Warehouse")
/// checks stock summed across that warehouse and all its descendants instead of just
/// the target warehouse's own bin — matching ERPNext's warehouse_group semantics.
/// </summary>
public class AutoReorderService : DomainService
{
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Bin, Guid> _binRepository;
    private readonly IRepository<Warehouse, Guid> _warehouseRepository;
    private readonly IRepository<MaterialRequest, Guid> _mrRepository;
    private readonly IGuidGenerator _guidGenerator;

    public AutoReorderService(
        IRepository<Item, Guid> itemRepository,
        IRepository<Bin, Guid> binRepository,
        IRepository<Warehouse, Guid> warehouseRepository,
        IRepository<MaterialRequest, Guid> mrRepository,
        IGuidGenerator guidGenerator)
    {
        _itemRepository = itemRepository;
        _binRepository = binRepository;
        _warehouseRepository = warehouseRepository;
        _mrRepository = mrRepository;
        _guidGenerator = guidGenerator;
    }

    /// <summary>
    /// Check all items with reorder settings (global or per-warehouse) and create
    /// Material Requests for items below their reorder level. Returns the created MR IDs.
    /// </summary>
    public async Task<List<Guid>> CheckAndReorderAsync(Guid companyId, Guid? tenantId = null)
    {
        var createdMRs = new List<Guid>();

        var itemQuery = await _itemRepository.GetQueryableAsync();
        var activeStockItems = itemQuery
            .Where(i => i.CompanyId == companyId && i.IsActive && i.MaintainStock)
            .ToList();

        if (!activeStockItems.Any()) return createdMRs;

        // Per ERPNext PR #67451 (commit bf1275516f): template items hold shared reorder levels
        // inherited by variants that do not define their own, using the variant's own item details.
        var templatesById = activeStockItems
            .Where(i => i.HasVariants)
            .ToDictionary(i => i.Id);

        var candidatePairs = new List<(Item Item, ICollection<ItemReorder> Reorders, decimal ReorderLevel, decimal ReorderQty, MaterialRequestType DefaultMrType)>();
        foreach (var item in activeStockItems)
        {
            if (item.HasVariants)
                continue; // Template items are not directly ordered; variants inherit their levels.

            var hasOwnReorders = item.Reorders.Any();
            var hasOwnGlobal = item.ReorderLevel > 0 && item.ReorderQty > 0;
            if (hasOwnReorders || hasOwnGlobal)
            {
                candidatePairs.Add((item, item.Reorders, item.ReorderLevel, item.ReorderQty, item.DefaultMaterialRequestType));
                continue;
            }

            if (item.VariantOfId.HasValue && templatesById.TryGetValue(item.VariantOfId.Value, out var template))
            {
                if (template.Reorders.Any() || (template.ReorderLevel > 0 && template.ReorderQty > 0))
                {
                    candidatePairs.Add((item, template.Reorders, template.ReorderLevel, template.ReorderQty, template.DefaultMaterialRequestType));
                }
            }
        }

        if (!candidatePairs.Any()) return createdMRs;

        var candidateItemIds = candidatePairs.Select(c => c.Item.Id).Distinct().ToList();
        var binQuery = await _binRepository.GetQueryableAsync();
        // Materialize bins once before reading unmapped Bin.ProjectedQty (EF Core cannot translate Computed ProjectedQty in SQL Sum)
        var binsByItemId = binQuery
            .Where(b => candidateItemIds.Contains(b.ItemId))
            .ToList()
            .GroupBy(b => b.ItemId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var childrenByParent = await GetWarehouseChildrenLookupAsync(companyId);

        var itemsNeedingReorder = new List<(Item item, Guid warehouseId, decimal reorderQty, MaterialRequestType mrType)>();

        foreach (var (item, reorders, globalReorderLevel, globalReorderQty, globalMrType) in candidatePairs)
        {
            var itemBins = binsByItemId.GetValueOrDefault(item.Id) ?? new List<Bin>();
            var overriddenWarehouseIds = new HashSet<Guid>();

            // Per-warehouse overrides take priority over the item's global reorder settings.
            foreach (var reorder in reorders)
            {
                overriddenWarehouseIds.Add(reorder.WarehouseId);

                var checkWarehouseIds = GetWarehouseGroupMembers(reorder.WarehouseGroupId ?? reorder.WarehouseId, childrenByParent);
                var projectedQty = itemBins
                    .Where(b => checkWarehouseIds.Contains(b.WarehouseId))
                    .Sum(b => b.ProjectedQty);

                if (projectedQty <= reorder.WarehouseReorderLevel)
                {
                    var deficiency = reorder.WarehouseReorderLevel - projectedQty;
                    var qtyToOrder = Math.Max(reorder.WarehouseReorderQty, deficiency);
                    itemsNeedingReorder.Add((item, reorder.WarehouseId, qtyToOrder, reorder.MaterialRequestType));
                }
            }

            // Global fallback: applies only to warehouses not already covered by an override row above.
            if (globalReorderLevel > 0 && globalReorderQty > 0)
            {
                var bins = itemBins
                    .Where(b => !overriddenWarehouseIds.Contains(b.WarehouseId))
                    .ToList();

                if (!bins.Any() && item.DefaultWarehouseId.HasValue && !overriddenWarehouseIds.Contains(item.DefaultWarehouseId.Value))
                {
                    var qtyToOrder = Math.Max(globalReorderQty, globalReorderLevel);
                    itemsNeedingReorder.Add((item, item.DefaultWarehouseId.Value, qtyToOrder, globalMrType));
                    continue;
                }

                foreach (var bin in bins)
                {
                    if (bin.ProjectedQty <= globalReorderLevel)
                    {
                        var deficiency = globalReorderLevel - bin.ProjectedQty;
                        var qtyToOrder = Math.Max(globalReorderQty, deficiency);
                        itemsNeedingReorder.Add((item, bin.WarehouseId, qtyToOrder, globalMrType));
                    }
                }
            }
        }

        if (!itemsNeedingReorder.Any()) return createdMRs;

        // Group by (MR type, warehouse) — per ERPNext: reorders can be Purchase, Transfer, or Manufacture
        var grouped = itemsNeedingReorder
            .GroupBy(x => new { x.mrType, x.warehouseId });

        foreach (var group in grouped)
        {
            var mr = new MaterialRequest(
                _guidGenerator.Create(),
                companyId,
                // Suffix keeps (type, warehouse) groups created in the same second distinct: the
                // same warehouse can appear under Purchase, Transfer and Manufacture reorders.
                $"REORDER-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{group.Key.warehouseId.ToString()[..8]}-{group.Key.mrType.ToString()[..1]}{_guidGenerator.Create().ToString("N")[..3].ToUpperInvariant()}",
                group.Key.mrType,
                DateTime.UtcNow,
                tenantId);

            foreach (var (item, warehouseId, reorderQty, _) in group)
            {
                mr.AddItem(item.Id, item.ItemName, reorderQty, item.Uom, warehouseId);
            }

            await _mrRepository.InsertAsync(mr, autoSave: true);
            createdMRs.Add(mr.Id);
        }

        return createdMRs;
    }

    /// <summary>
    /// Check a single item+warehouse after a stock movement.
    /// More efficient than full scan for real-time triggers. Honors a per-warehouse
    /// ItemReorder override for this warehouse if one exists, else falls back to the
    /// item's global reorder level/qty.
    /// </summary>
    public async Task<Guid?> CheckSingleItemAsync(Guid itemId, Guid warehouseId, Guid companyId, Guid? tenantId = null)
    {
        var item = await _itemRepository.GetAsync(itemId);
        if (!item.IsActive || !item.MaintainStock || item.HasVariants)
            return null;

        var reorder = item.Reorders.FirstOrDefault(r => r.WarehouseId == warehouseId);
        Item? template = null;
        if (reorder == null && !(item.ReorderLevel > 0 && item.ReorderQty > 0) && item.VariantOfId.HasValue)
        {
            // Per ERPNext PR #67451 (commit bf1275516f): fall back to template's reorder levels for variants.
            template = await _itemRepository.FindAsync(item.VariantOfId.Value);
            if (template != null)
            {
                reorder = template.Reorders.FirstOrDefault(r => r.WarehouseId == warehouseId);
            }
        }

        decimal reorderLevel;
        decimal reorderQty;
        MaterialRequestType mrType;
        Guid checkRootWarehouseId;

        if (reorder != null)
        {
            reorderLevel = reorder.WarehouseReorderLevel;
            reorderQty = reorder.WarehouseReorderQty;
            mrType = reorder.MaterialRequestType;
            checkRootWarehouseId = reorder.WarehouseGroupId ?? reorder.WarehouseId;
        }
        else
        {
            var fallbackSource = (item.ReorderLevel > 0 && item.ReorderQty > 0) ? item : template;
            if (fallbackSource == null || fallbackSource.ReorderLevel <= 0 || fallbackSource.ReorderQty <= 0)
                return null;
            reorderLevel = fallbackSource.ReorderLevel;
            reorderQty = fallbackSource.ReorderQty;
            mrType = fallbackSource.DefaultMaterialRequestType;
            checkRootWarehouseId = warehouseId;
        }

        var binQuery = await _binRepository.GetQueryableAsync();
        decimal projectedQty;
        if (checkRootWarehouseId == warehouseId)
        {
            var bin = binQuery.FirstOrDefault(b => b.ItemId == itemId && b.WarehouseId == warehouseId);
            projectedQty = bin?.ProjectedQty ?? 0;
        }
        else
        {
            var childrenByParent = await GetWarehouseChildrenLookupAsync(companyId);
            var checkWarehouseIds = GetWarehouseGroupMembers(checkRootWarehouseId, childrenByParent);
            // Materialize bins before summing unmapped Bin.ProjectedQty
            projectedQty = binQuery
                .Where(b => b.ItemId == itemId && checkWarehouseIds.Contains(b.WarehouseId))
                .ToList()
                .Sum(b => b.ProjectedQty);
        }

        if (projectedQty > reorderLevel)
            return null;

        var deficiency = reorderLevel - projectedQty;
        var qtyToOrder = Math.Max(reorderQty, deficiency);

        // Check if there's already a pending MR for this item+warehouse
        var mrQuery = await _mrRepository.GetQueryableAsync();
        var existingMR = mrQuery
            .Where(mr => mr.CompanyId == companyId
                && mr.Status == Core.DocumentStatus.Draft
                && mr.Items.Any(i => i.ItemId == itemId && i.WarehouseId == warehouseId))
            .Any();

        if (existingMR)
            return null; // Already has a pending reorder

        var newMr = new MaterialRequest(
            _guidGenerator.Create(),
            companyId,
            $"REORDER-{item.ItemCode}-{DateTime.UtcNow:yyyyMMddHHmm}",
            mrType,
            DateTime.UtcNow,
            tenantId);

        newMr.AddItem(item.Id, item.ItemName, qtyToOrder, item.Uom, warehouseId);

        await _mrRepository.InsertAsync(newMr, autoSave: true);
        return newMr.Id;
    }

    /// <summary>Builds a parent→children lookup over the company's warehouses for group-descendant resolution.</summary>
    private async Task<ILookup<Guid?, Warehouse>> GetWarehouseChildrenLookupAsync(Guid companyId)
    {
        var warehouseQuery = await _warehouseRepository.GetQueryableAsync();
        var warehouses = warehouseQuery.Where(w => w.CompanyId == companyId).ToList();
        return warehouses.ToLookup(w => w.ParentWarehouseId);
    }

    /// <summary>Returns the warehouse itself plus all warehouses nested under it (BFS over ParentWarehouseId).</summary>
    private static List<Guid> GetWarehouseGroupMembers(Guid rootWarehouseId, ILookup<Guid?, Warehouse> childrenByParent)
    {
        var result = new List<Guid> { rootWarehouseId };
        var queue = new Queue<Guid>();
        queue.Enqueue(rootWarehouseId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var child in childrenByParent[current])
            {
                result.Add(child.Id);
                queue.Enqueue(child.Id);
            }
        }

        return result;
    }
}
