using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Sales.DomainServices;

/// <summary>
/// Decomposes Product Bundle items into their component items for stock operations.
/// When a transaction contains a bundle item, stock is reserved/delivered/consumed
/// at the COMPONENT level — the bundle parent item is virtual (non-stock).
/// 
/// Per ERPNext: "make_packing_list" orchestrator:
/// - Selects active bundle version (priority: highest version active, with version deactivation)
/// - Scales component qty by parent item qty, converting component UOM to stock UOM
/// - Rate rollup: parent_rate × (component_amount / total_bundle_amount)
/// - Product Bundle items are excluded from packed qty validation
/// - Internal transfers hard-block packed items
/// - Returns allow previously active, now-disabled bundles (PR #62149 / commit ffcf97c223)
/// </summary>
public class ProductBundleDecompositionService : DomainService
{
    private readonly IRepository<ProductBundle, Guid> _bundleRepository;
    private readonly IRepository<Inventory.Entities.Item, Guid>? _itemRepository;
    private readonly Inventory.DomainServices.UomConversionService? _uomConversionService;

    public ProductBundleDecompositionService(IRepository<ProductBundle, Guid> bundleRepository)
        : this(bundleRepository, null, null)
    {
    }

    public ProductBundleDecompositionService(
        IRepository<ProductBundle, Guid> bundleRepository,
        IRepository<Inventory.Entities.Item, Guid>? itemRepository,
        Inventory.DomainServices.UomConversionService? uomConversionService)
    {
        _bundleRepository = bundleRepository;
        _itemRepository = itemRepository;
        _uomConversionService = uomConversionService;
    }

    /// <summary>
    /// Checks if an item is an active Product Bundle.
    /// </summary>
    public async Task<bool> IsBundleItemAsync(Guid itemId, bool isReturn = false)
    {
        var queryable = await _bundleRepository.GetQueryableAsync();
        return queryable.Any(b => b.ItemId == itemId && b.IsActive && (!b.IsDisabled || isReturn));
    }

    /// <summary>
    /// Gets all active bundle item IDs from a list of item IDs (batch check).
    /// </summary>
    public async Task<HashSet<Guid>> GetBundleItemIdsAsync(IEnumerable<Guid> itemIds, bool isReturn = false)
    {
        var itemIdList = itemIds.ToList();
        if (!itemIdList.Any()) return new HashSet<Guid>();

        var queryable = await _bundleRepository.GetQueryableAsync();
        var bundleItemIds = queryable
            .Where(b => itemIdList.Contains(b.ItemId) && b.IsActive && (!b.IsDisabled || isReturn))
            .Select(b => b.ItemId)
            .ToHashSet();

        return bundleItemIds;
    }

    /// <summary>
    /// Decomposes a single bundle item into its components, scaling by the transaction qty.
    /// Returns the list of component items with their scaled quantities and proportional rates.
    /// Converts component UOM to stock UOM per ERPNext PR #62149 / commit 80590d5e40.
    /// Preserves the Sales Order's original packed component quantity per unit per PR #65001 / commit 710a59f031 and PR #65000 / commit ea7e451bcf.
    /// Allows now-disabled bundles for return transactions per PR #62149 / commit ffcf97c223.
    /// </summary>
    /// <param name="itemId">The bundle parent item ID</param>
    /// <param name="transactionQty">Quantity of the parent in the transaction</param>
    /// <param name="parentRate">Rate/unit price of the parent bundle item</param>
    /// <param name="warehouseId">Optional warehouse from parent item row</param>
    /// <param name="parentDetailId">Optional row ID of the parent bundle transaction item (for exact packed item matching per PR #60745)</param>
    /// <param name="parentIndex">Optional row index of the parent bundle transaction item (for exact packed item matching per PR #60745)</param>
    /// <param name="isReturn">Whether this transaction is a return document (allows disabled bundles)</param>
    /// <param name="productBundleId">Optional bundle version</param>
    /// <param name="componentStockQtyPerUnit">Optional component stock qty per bundle unit as packed by Sales Order</param>
    /// <returns>List of decomposed component items with qty and proportional rate</returns>
    public async Task<List<DecomposedItem>> DecomposeAsync(
        Guid itemId, decimal transactionQty, decimal parentRate,
        Guid? warehouseId = null, Guid? parentDetailId = null, int? parentIndex = null,
        bool isReturn = false,
        Guid? productBundleId = null,
        IReadOnlyDictionary<Guid, decimal>? componentStockQtyPerUnit = null)
    {
        var queryable = await _bundleRepository.GetQueryableAsync();
        ProductBundle? bundle = null;
        if (productBundleId.HasValue)
        {
            bundle = queryable.FirstOrDefault(b => b.Id == productBundleId.Value);
            // Per ERPNext PR #62149 (commit ffcf97c223): disabled version blocks transaction unless it's a return
            if (bundle != null && bundle.IsDisabled && !isReturn)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Product Bundle {bundle.Id} is disabled and cannot be used in transactions.");
            }
        }
        bundle ??= queryable.FirstOrDefault(b => b.ItemId == itemId && b.IsActive && (!b.IsDisabled || isReturn));

        if (bundle == null)
            return new List<DecomposedItem>();

        var totalBundleAmount = bundle.Items.Sum(i => i.Qty);
        if (totalBundleAmount == 0)
            return new List<DecomposedItem>();

        var componentItemIds = bundle.Items.Select(i => i.ComponentItemId).Distinct().ToList();
        var itemMap = new Dictionary<Guid, Inventory.Entities.Item>();
        if (_itemRepository != null)
        {
            var itemQueryable = await _itemRepository.GetQueryableAsync();
            itemMap = itemQueryable.Where(i => componentItemIds.Contains(i.Id)).ToDictionary(i => i.Id);
        }

        var result = new List<DecomposedItem>();
        foreach (var component in bundle.Items)
        {
            var componentFactor = 1m;
            var targetUom = component.Uom ?? "Unit";

            if (itemMap.TryGetValue(component.ComponentItemId, out var compItem))
            {
                targetUom = compItem.Uom;
                if (!string.IsNullOrWhiteSpace(component.Uom) && _uomConversionService != null)
                {
                    componentFactor = await _uomConversionService.GetConversionFactorAsync(
                        compItem.Id, component.Uom, compItem.Uom, compItem.VariantOfId);
                }
            }

            // Component stock qty per bundle unit: if order had packed components, keep the ordered ratio (PR #65001 / PR #65000 / PR #65052 / PR #65116)
            decimal componentQtyPerUnit;
            if (componentStockQtyPerUnit != null &&
                (componentStockQtyPerUnit.TryGetValue(component.Id, out var orderedRatio) ||
                 componentStockQtyPerUnit.TryGetValue(component.ComponentItemId, out orderedRatio)) &&
                orderedRatio > 0)
            {
                componentQtyPerUnit = orderedRatio;
            }
            else
            {
                componentQtyPerUnit = GetComponentStockQtyPerUnit(component.Qty, componentFactor);
            }

            // Scale qty: componentQtyPerUnit × parent_transaction_qty
            var scaledQty = Math.Round(componentQtyPerUnit * transactionQty, 4);

            // Proportional rate: parent_rate × (component_qty / total_bundle_qty)
            // This distributes the selling price across components proportionally
            var proportionalRate = parentRate * (component.Qty / totalBundleAmount);

            result.Add(new DecomposedItem(
                ComponentItemId: component.ComponentItemId,
                ComponentItemName: component.ItemName,
                Qty: scaledQty,
                Rate: proportionalRate,
                Uom: targetUom,
                ParentBundleItemId: itemId,
                ParentBundleId: bundle.Id,
                WarehouseId: warehouseId,
                ParentDetailId: parentDetailId,
                ParentIndex: parentIndex,
                ProductBundleItemId: component.Id
            ));
        }

        return result;
    }

    /// <summary>
    /// Decomposes all bundle items in a transaction. Non-bundle items are returned as-is.
    /// Returns a combined list: non-bundle items unchanged + bundle items exploded into components.
    /// </summary>
    public async Task<DecompositionResult> DecomposeTransactionItemsAsync(
        IEnumerable<BundleTransactionItem> items,
        bool isReturn = false)
    {
        var itemList = items.ToList();
        var allItemIds = itemList.Select(i => i.ItemId).Distinct().ToList();
        var bundleItemIds = await GetBundleItemIdsAsync(allItemIds, isReturn);

        var regularItems = new List<BundleTransactionItem>();
        var packedItems = new List<DecomposedItem>();

        foreach (var item in itemList)
        {
            if (bundleItemIds.Contains(item.ItemId))
            {
                var components = await DecomposeAsync(
                    item.ItemId, item.Qty, item.Rate, item.WarehouseId, item.DetailId, item.Index, isReturn, item.ProductBundleId, item.ComponentStockQtyPerUnit);
                packedItems.AddRange(components);
            }
            else
            {
                regularItems.Add(item);
            }
        }

        return new DecompositionResult(regularItems, packedItems);
    }

    /// <summary>
    /// Matches packed items belonging to a specific parent bundle row.
    /// Per ERPNext PR #60745 / commit de9d145b06:
    /// Match packed items to a bundle row only by exact DetailId (name/guid) or exact Index.
    /// Prevents digit-prefix false positives from reassigning other bundle rows' packed items.
    /// </summary>
    public static IEnumerable<DecomposedItem> GetPackedItemsForBundleRow(
        IEnumerable<DecomposedItem> packedItems, Guid parentDetailId, int? parentIndex = null)
    {
        return packedItems.Where(p =>
            (p.ParentDetailId.HasValue && p.ParentDetailId.Value == parentDetailId) ||
            (!p.ParentDetailId.HasValue && parentIndex.HasValue && p.ParentIndex.HasValue && p.ParentIndex.Value == parentIndex.Value));
    }

    /// <summary>
    /// Computes component stock qty per bundle unit.
    /// Per ERPNext PR #65052 (commits 80fe289cd6 and 1af1ab99de):
    /// - An order's packed ratio is derived from its rounded packed qty.
    /// - If the conversion factor has not changed (expectedPackedQty == originalPackedQty),
    ///   use the exact conversion factor directly so that an increase in order quantity does NOT
    ///   scale the rounding error.
    /// - Only if the conversion factor has changed from what was originally packed, preserve the original ordered ratio.
    /// </summary>
    public static decimal GetComponentStockQtyPerUnit(
        decimal bundleComponentQty,
        decimal conversionFactor,
        decimal? soPackedQtyPerUnit = null,
        decimal? originalPackedQty = null,
        decimal? originalOrderStockQty = null,
        int precision = 4)
    {
        var exactQtyPerUnit = bundleComponentQty * (conversionFactor > 0 ? conversionFactor : 1m);
        if (soPackedQtyPerUnit.HasValue && soPackedQtyPerUnit.Value > 0)
        {
            if (originalPackedQty.HasValue && originalOrderStockQty.HasValue && originalOrderStockQty.Value > 0)
            {
                var expectedPackedQty = Math.Round(exactQtyPerUnit * originalOrderStockQty.Value, precision);
                if (expectedPackedQty != Math.Round(originalPackedQty.Value, precision))
                {
                    return soPackedQtyPerUnit.Value;
                }
                return exactQtyPerUnit;
            }
            return soPackedQtyPerUnit.Value;
        }
        return exactQtyPerUnit;
    }

    /// <summary>
    /// Computes remaining quantity to pick on a Product Bundle component.
    /// Per ERPNext PR #65115 (commit 51954d883a) and PR #70294:
    /// - When <paramref name="deliveredByPickListsQty"/> is provided, only deliveries made WITHOUT a Pick List
    ///   (<c>max(deliveredQty - deliveredByPickListsQty, 0)</c>) are added to <paramref name="componentPickedQty"/>
    ///   so partly delivered orders are never over-picked (PR #70294).
    /// - When <paramref name="deliveredByPickListsQty"/> is omitted, falls back to
    ///   <c>packed_qty - max(component_picked_qty, delivered_qty)</c> for backward compatibility.
    /// </summary>
    public static decimal GetPackedQtyToPick(
        decimal packedComponentQty,
        decimal componentPickedQty,
        decimal parentOrderQty,
        decimal parentDeliveredQty,
        int precision = 4,
        decimal? deliveredByPickListsQty = null)
    {
        if (parentOrderQty <= 0) return 0m;
        var deliveredQty = packedComponentQty * (parentDeliveredQty / parentOrderQty);
        if (deliveredByPickListsQty.HasValue)
        {
            var deliveredWithoutPickList = deliveredQty - deliveredByPickListsQty.Value;
            return Math.Max(0m, GetStockQtyToPick(packedComponentQty, componentPickedQty, deliveredWithoutPickList, precision));
        }

        var roundedDelivered = Math.Round(deliveredQty, precision);
        var remaining = packedComponentQty - Math.Max(componentPickedQty, roundedDelivered);
        return Math.Max(0m, Math.Round(remaining, precision));
    }

    /// <summary>
    /// Computes stock qty remaining to pick on an order item or bundle component per ERPNext PR #70294
    /// (<c>sales_order/mapper.py: get_qty_to_pick</c>):
    /// a pick list's own delivery is already counted inside <paramref name="pickedStockQty"/>, so only
    /// deliveries made WITHOUT a pick list (<c>max(deliveredWithoutPickList, 0)</c>) are subtracted as well.
    /// </summary>
    public static decimal GetStockQtyToPick(
        decimal orderStockQty,
        decimal pickedStockQty,
        decimal deliveredWithoutPickListStockQty,
        int precision = 6)
    {
        return Math.Round(
            orderStockQty - pickedStockQty - Math.Max(deliveredWithoutPickListStockQty, 0m),
            precision,
            MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Aggregates stock quantity delivered out of submitted Pick Lists, keyed by bundle component row ID
    /// (when present) or Sales Order item ID, per ERPNext PR #70294 (<c>get_qty_delivered_by_pick_lists</c>).
    /// Caps each row's contribution at <c>min(deliveredStockQty, pickedStockQty)</c> so an over-delivery
    /// beyond what was picked is treated as delivered without a Pick List.
    /// </summary>
    public static Dictionary<Guid, decimal> GetQtyDeliveredByPickLists(
        IEnumerable<(Guid? SalesOrderItemId, Guid? ProductBundleItemId, decimal PickedStockQty, decimal DeliveredStockQty)>? submittedPickListRows)
    {
        var deliveredByRow = new Dictionary<Guid, decimal>();
        if (submittedPickListRows == null)
        {
            return deliveredByRow;
        }

        foreach (var row in submittedPickListRows)
        {
            if (row.DeliveredStockQty <= 0m)
            {
                continue;
            }

            var key = row.ProductBundleItemId ?? row.SalesOrderItemId;
            if (!key.HasValue || key.Value == Guid.Empty)
            {
                continue;
            }

            var deliveredFromPick = Math.Min(row.DeliveredStockQty, Math.Max(row.PickedStockQty, 0m));
            if (deliveredFromPick > 0m)
            {
                deliveredByRow[key.Value] = deliveredByRow.GetValueOrDefault(key.Value, 0m) + deliveredFromPick;
            }
        }

        return deliveredByRow;
    }

    /// <summary>
    /// Computes remaining pickable stock quantities for all component rows of the same repeated component
    /// on a parent bundle order row per ERPNext PR #70294 (<c>get_packed_qty_to_pick</c> /
    /// <c>get_packed_row_balance</c>): rows picked or delivered beyond their own qty produce a surplus
    /// that covers sibling rows of the same component in order.
    /// </summary>
    public static Dictionary<Guid, decimal> GetPackedComponentQuantitiesToPick(
        IReadOnlyList<(Guid PackedRowId, decimal PackedQty, decimal PickedQty, decimal DeliveredByPickListsQty)> componentRows,
        decimal parentOrderQty,
        decimal parentDeliveredQty,
        int precision = 6)
    {
        var result = new Dictionary<Guid, decimal>();
        if (componentRows == null || componentRows.Count == 0 || parentOrderQty <= 0m)
        {
            return result;
        }

        var balances = new decimal[componentRows.Count];
        decimal surplus = 0m;
        for (int i = 0; i < componentRows.Count; i++)
        {
            var row = componentRows[i];
            var deliveredQty = row.PackedQty * parentDeliveredQty / parentOrderQty;
            var deliveredWithoutPickList = deliveredQty - row.DeliveredByPickListsQty;
            var balance = row.PackedQty - row.PickedQty - deliveredWithoutPickList;
            balances[i] = balance;
            if (balance < 0m)
            {
                surplus += -balance;
            }
        }

        for (int i = 0; i < componentRows.Count; i++)
        {
            var qtyToPick = Math.Max(balances[i], 0m) - surplus;
            result[componentRows[i].PackedRowId] = Math.Round(qtyToPick, precision, MidpointRounding.AwayFromZero);
            surplus = Math.Max(-qtyToPick, 0m);
        }

        return result;
    }

    /// <summary>
    /// Preserves existing serial numbers on a packed bundle row, tops up from pending Pick List
    /// serial numbers (excluding delivered component serials), and truncates to the packed quantity.
    /// Per ERPNext PR #66490 (get_packed_serial_nos).
    /// </summary>
    public static List<string> GetPackedSerialNos(
        string? existingPackedSerialNos,
        decimal packedQty,
        IEnumerable<string>? pendingPickListSerialNos = null,
        IEnumerable<string>? deliveredComponentSerialNos = null)
    {
        var targetCount = Math.Max(0, (int)Math.Truncate(packedQty));
        if (targetCount == 0)
        {
            return new List<string>();
        }

        var serialNos = new List<string>();
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(existingPackedSerialNos))
        {
            foreach (var raw in existingPackedSerialNos.Split(new[] { '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (kept.Add(raw))
                {
                    serialNos.Add(raw);
                }
            }
        }

        if (serialNos.Count < targetCount && pendingPickListSerialNos != null)
        {
            var delivered = deliveredComponentSerialNos != null
                ? new HashSet<string>(
                    deliveredComponentSerialNos.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
                    StringComparer.OrdinalIgnoreCase)
                : null;

            foreach (var raw in pendingPickListSerialNos)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var trimmed = raw.Trim();
                if (delivered?.Contains(trimmed) == true)
                {
                    continue;
                }

                if (kept.Add(trimmed))
                {
                    serialNos.Add(trimmed);
                }
            }
        }

        return serialNos.Take(targetCount).ToList();
    }

    /// <summary>
    /// Allocates a bundle component quantity across undelivered Pick List locations in order,
    /// placing any overflow onto the last matching Pick List row.
    /// Per ERPNext PR #66296 (commit afff59541c): a bundle component picked from multiple
    /// warehouses must be delivered from each picked warehouse rather than all from header warehouse.
    /// </summary>
    public static IReadOnlyList<PickedComponentSlice> AllocatePickedComponentSlices(
        decimal componentQty,
        Guid fallbackWarehouseId,
        IEnumerable<(Guid WarehouseId, decimal PickedQty, decimal DeliveredQty, Guid? BatchId)> pickListRows)
    {
        var qty = Math.Abs(componentQty);
        if (qty <= 0m)
            return Array.Empty<PickedComponentSlice>();

        var rows = pickListRows?.ToList();
        if (rows == null || rows.Count == 0)
            return new[] { new PickedComponentSlice(fallbackWarehouseId, qty) };

        var remaining = qty;
        var slices = new List<PickedComponentSlice>();
        foreach (var row in rows)
        {
            if (remaining <= 0m) break;
            var available = Math.Max(0m, row.PickedQty - row.DeliveredQty);
            var take = Math.Min(available, remaining);
            if (take > 0m)
            {
                slices.Add(new PickedComponentSlice(row.WarehouseId, take, row.BatchId));
                remaining -= take;
            }
        }

        if (slices.Count == 0)
        {
            slices.Add(new PickedComponentSlice(rows[0].WarehouseId, qty, rows[0].BatchId));
        }
        else if (remaining > 0m)
        {
            var last = slices[^1];
            slices[^1] = last with { Qty = last.Qty + remaining };
        }

        return slices;
    }

    /// <summary>
    /// Allocates a returned bundle component quantity across original delivered warehouse slices
    /// up to each slice's remaining unreturned quantity (per ERPNext PR #66296 / commit 3517ae7297).
    /// Any remaining quantity falls back to <paramref name="fallbackWarehouseId"/>.
    /// </summary>
    public static IReadOnlyList<ReturnedComponentSlice> AllocateReturnedComponentSlices(
        decimal returnQty,
        Guid fallbackWarehouseId,
        decimal fallbackRate,
        IEnumerable<(Guid WarehouseId, decimal DeliveredQty, decimal ReturnedQty, decimal Rate, Guid? BatchId)> deliveredSlices)
    {
        var qty = Math.Abs(returnQty);
        if (qty <= 0m)
            return Array.Empty<ReturnedComponentSlice>();

        var rows = deliveredSlices?.ToList();
        if (rows == null || rows.Count == 0)
            return new[] { new ReturnedComponentSlice(fallbackWarehouseId, qty, fallbackRate) };

        var remaining = qty;
        var slices = new List<ReturnedComponentSlice>();
        foreach (var row in rows)
        {
            if (remaining <= 0m) break;
            var available = Math.Max(0m, row.DeliveredQty - row.ReturnedQty);
            var take = Math.Min(available, remaining);
            if (take > 0m)
            {
                slices.Add(new ReturnedComponentSlice(row.WarehouseId, take, row.Rate > 0m ? row.Rate : fallbackRate, row.BatchId));
                remaining -= take;
            }
        }

        if (remaining > 0m)
        {
            slices.Add(new ReturnedComponentSlice(fallbackWarehouseId, remaining, fallbackRate));
        }

        return slices;
    }

    /// <summary>
    /// Computes a Product Bundle parent row's rate from its packed component rows per ERPNext PR #67382
    /// (commits da24942bbd and d70a7a5de5 in <c>packed_item.py</c>):
    /// - On return documents (<paramref name="isReturn"/> is true) or when
    ///   <paramref name="editableBundleItemRates"/> is false, preserves <paramref name="originalParentRate"/>
    ///   so returns keep the bundle rate of their original document.
    /// - Otherwise divides total component value (<c>Sum(componentRate * componentQty)</c>) by
    ///   <paramref name="parentRowQty"/> (the parent row's transaction UOM qty, NOT stock qty).
    /// </summary>
    public static decimal CalculateProductBundleRateFromComponents(
        decimal parentRowQty,
        bool isReturn,
        decimal originalParentRate,
        bool editableBundleItemRates,
        IEnumerable<(decimal ComponentRate, decimal ComponentQty)> packedComponents,
        int precision = 4)
    {
        if (isReturn || !editableBundleItemRates || parentRowQty == 0m)
        {
            return originalParentRate;
        }

        var totalComponentAmount = (packedComponents ?? Array.Empty<(decimal, decimal)>())
            .Sum(c => c.ComponentRate * c.ComponentQty);

        return Math.Round(totalComponentAmount / parentRowQty, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Determines whether a selling row should be checked against its valuation/incoming rate
    /// per ERPNext PR #67434 (<c>SellingController.validate_selling_price</c>):
    /// non-stock Product Bundle rows are checked whenever <paramref name="editableBundleItemRates"/> is false
    /// and a bundle version is resolved (unless the customer is an internal customer).
    /// </summary>
    public static bool ShouldValidateRowAgainstValuationRate(
        bool isStockItem,
        bool isInternalCustomer,
        bool editableBundleItemRates,
        bool hasBundleVersion)
    {
        if (isInternalCustomer)
            return false;

        var isBundleChecked = !editableBundleItemRates && !isStockItem && hasBundleVersion;
        return isStockItem || isBundleChecked;
    }

    /// <summary>
    /// Computes a Product Bundle's valuation rate from its components' valuation rates weighted by
    /// each component's stock qty per bundle unit (<c>get_component_stock_qty_per_unit</c>).
    /// Per ERPNext PR #67434 (<c>get_item_details.py: set_valuation_rate</c>).
    /// </summary>
    public static decimal CalculateProductBundleValuationRate(
        IEnumerable<(decimal ComponentValuationRate, decimal ComponentStockQtyPerUnit)>? components)
    {
        if (components == null)
            return 0m;

        return components.Sum(c => c.ComponentValuationRate * c.ComponentStockQtyPerUnit);
    }

    /// <summary>
    /// Returns true when the parent bundle row's warehouse changed since the last save and the packed
    /// component row still carries the parent row's previous warehouse per ERPNext PR #70546
    /// (commit ce47addf7e, <c>is_on_old_row_warehouse</c>).
    /// </summary>
    public static bool IsPackedRowOnOldParentWarehouse(
        Guid? savedParentWarehouseId,
        Guid? currentParentWarehouseId,
        Guid? packedRowWarehouseId)
    {
        if (!savedParentWarehouseId.HasValue)
        {
            return false;
        }

        return savedParentWarehouseId != currentParentWarehouseId
            && packedRowWarehouseId == savedParentWarehouseId;
    }

    /// <summary>
    /// Resolves a packed item row's effective warehouse on save per ERPNext PR #70546
    /// (<c>update_packed_item_stock_data</c> in <c>packed_item.py</c>):
    /// - Applies SO packed warehouse when stock is reserved or packed row has no warehouse.
    /// - When not blocked by SO stock reservation (returns are exempt) and the parent bundle row's
    ///   warehouse changed since last save while the packed row still sits on the old parent warehouse,
    ///   updates the packed row to follow the new parent bundle row warehouse.
    /// - Falls back to parent warehouse or item default warehouse when still empty.
    /// </summary>
    public static Guid? ResolvePackedItemWarehouseOnSave(
        Guid? savedParentWarehouseId,
        Guid? currentParentWarehouseId,
        Guid? currentPackedWarehouseId,
        Guid? soPackedWarehouseId = null,
        bool soReserveStock = false,
        bool isReturn = false,
        Guid? itemDefaultWarehouseId = null,
        bool isPos = false,
        bool isStockItem = true)
    {
        var warehouseId = currentPackedWarehouseId;

        if (soPackedWarehouseId.HasValue && (soReserveStock || !warehouseId.HasValue))
        {
            warehouseId = soPackedWarehouseId;
        }

        var reserved = soPackedWarehouseId.HasValue && soReserveStock && !isReturn;
        if (!reserved && IsPackedRowOnOldParentWarehouse(savedParentWarehouseId, currentParentWarehouseId, warehouseId))
        {
            warehouseId = currentParentWarehouseId;
        }

        if (!warehouseId.HasValue)
        {
            var preferParentWarehouse = isPos || isStockItem || !itemDefaultWarehouseId.HasValue;
            warehouseId = preferParentWarehouse
                ? (currentParentWarehouseId ?? itemDefaultWarehouseId)
                : (itemDefaultWarehouseId ?? currentParentWarehouseId);
        }

        return warehouseId;
    }

    /// <summary>
    /// Computes how many whole bundles can be assembled from a single component's stock using exact
    /// <see cref="decimal"/> division per ERPNext PR #70585 (<c>product_bundle_balance.py</c>):
    /// avoids IEEE-754 float precision loss where <c>1.2 / 0.4 == 2.9999999999999996</c> floored to 2 instead of 3.
    /// Negative stock or non-positive component qty returns <c>0</c>.
    /// </summary>
    public static decimal CalculateComponentBundleQty(decimal actualQty, decimal minimumQty)
    {
        if (actualQty <= 0m || minimumQty <= 0m)
        {
            return 0m;
        }

        return Math.Max(0m, Math.Floor(actualQty / minimumQty));
    }

    /// <summary>
    /// Calculates per-component and overall Product Bundle available balance across component rows
    /// per ERPNext PR #70585 (<c>product_bundle_balance.py</c>).
    /// The parent bundle balance equals the minimum component bundle quantity (or <c>0</c> if empty).
    /// </summary>
    public static BundleBalanceResult CalculateBundleBalance(IEnumerable<BundleComponentStockInput>? components)
    {
        var rows = new List<BundleComponentBalanceRow>();
        if (components != null)
        {
            foreach (var comp in components)
            {
                var bundleQty = CalculateComponentBundleQty(comp.ActualQty, comp.MinimumQty);
                rows.Add(new BundleComponentBalanceRow(
                    comp.ComponentItemId,
                    comp.ActualQty,
                    comp.MinimumQty,
                    bundleQty));
            }
        }

        var available = rows.Count > 0 ? rows.Min(r => r.BundleQty) : 0m;
        return new BundleBalanceResult(available, rows);
    }
}

public readonly record struct BundleComponentStockInput(
    Guid ComponentItemId,
    decimal ActualQty,
    decimal MinimumQty);

public readonly record struct BundleComponentBalanceRow(
    Guid ComponentItemId,
    decimal ActualQty,
    decimal MinimumQty,
    decimal BundleQty);

public sealed record BundleBalanceResult(
    decimal AvailableBundleQty,
    IReadOnlyList<BundleComponentBalanceRow> Components);

public record PickedComponentSlice(Guid WarehouseId, decimal Qty, Guid? BatchId = null);

public record ReturnedComponentSlice(Guid WarehouseId, decimal Qty, decimal Rate, Guid? BatchId = null);

/// <summary>
/// A single decomposed component from a Product Bundle.
/// </summary>
public record DecomposedItem(
    Guid ComponentItemId,
    string? ComponentItemName,
    decimal Qty,
    decimal Rate,
    string Uom,
    Guid ParentBundleItemId,
    Guid ParentBundleId,
    Guid? WarehouseId = null,
    Guid? ParentDetailId = null,
    int? ParentIndex = null,
    Guid? ProductBundleItemId = null
);

/// <summary>
/// Input item for bundle decomposition check.
/// </summary>
public record BundleTransactionItem(
    Guid ItemId,
    decimal Qty,
    decimal Rate,
    Guid? WarehouseId = null,
    Guid? DetailId = null,
    int? Index = null,
    Guid? ProductBundleId = null,
    IReadOnlyDictionary<Guid, decimal>? ComponentStockQtyPerUnit = null
);

/// <summary>
/// Result of decomposing a transaction's items.
/// RegularItems = non-bundle items (stock as-is).
/// PackedItems = component items from bundles (stock these instead of parent).
/// </summary>
public record DecompositionResult(
    List<BundleTransactionItem> RegularItems,
    List<DecomposedItem> PackedItems
)
{
    /// <summary>
    /// Returns all items that need stock operations (regular + packed components).
    /// </summary>
    public IEnumerable<(Guid ItemId, decimal Qty)> GetStockItems()
    {
        foreach (var r in RegularItems)
            yield return (r.ItemId, r.Qty);
        foreach (var p in PackedItems)
            yield return (p.ComponentItemId, p.Qty);
    }

    public bool HasBundleItems => PackedItems.Any();
}
