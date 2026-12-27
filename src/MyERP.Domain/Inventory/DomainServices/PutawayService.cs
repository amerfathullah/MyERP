using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Domain service for Putaway Rule allocation.
/// Distributes incoming stock across warehouses based on priority and capacity.
/// Per DO-NOT: "Skip putaway rule capacity check on incoming stock (leads to over-capacity warehouses)"
/// Per DO-NOT: "Skip FLOOR rounding for UOMs with must_be_whole_number in putaway/pick allocation"
/// </summary>
public class PutawayService : DomainService
{
    private readonly IRepository<PutawayRule, Guid> _ruleRepository;
    private readonly IRepository<Bin, Guid> _binRepository;

    public PutawayService(
        IRepository<PutawayRule, Guid> ruleRepository,
        IRepository<Bin, Guid> binRepository)
    {
        _ruleRepository = ruleRepository;
        _binRepository = binRepository;
    }

    /// <summary>
    /// Allocates incoming qty across warehouses based on putaway rules.
    /// Priority order (ascending). Capacity-limited per warehouse.
    /// Uses FLOOR for whole-number UOMs (partial units invalid).
    /// Returns list of (warehouseId, qty) allocations.
    /// </summary>
    public async Task<List<PutawayAllocation>> AllocateAsync(
        Guid companyId, Guid itemId, decimal totalQty,
        Guid? itemGroupId = null, bool mustBeWholeNumber = false,
        Guid? sourceWarehouseId = null, decimal rejectedQty = 0m)
    {
        return await AllocateBatchAsync(companyId, new[]
        {
            new PutawayBatchItem
            {
                ItemId = itemId,
                Qty = totalQty,
                RejectedQty = rejectedQty,
                ItemGroupId = itemGroupId,
                MustBeWholeNumber = mustBeWholeNumber,
                SourceWarehouseId = sourceWarehouseId
            }
        });
    }

    /// <summary>
    /// Allocates multiple incoming items across warehouses in a single batch/voucher.
    /// Per ERPNext PR #59380: caches and reuses ordered putaway rules for repeated items.
    /// Preserves capacity tracking across items in the batch so warehouses are not over-allocated.
    /// </summary>
    public async Task<List<PutawayAllocation>> AllocateBatchAsync(
        Guid companyId,
        IReadOnlyList<PutawayBatchItem> items)
    {
        var allocations = new List<PutawayAllocation>();
        if (items == null || items.Count == 0) return allocations;

        var ruleCache = new Dictionary<(Guid ItemId, Guid? ItemGroupId), List<PutawayRule>>();
        var allocatedPerBin = new Dictionary<(Guid ItemId, Guid WarehouseId), decimal>();
        var allocatedPerGroupRule = new Dictionary<Guid, decimal>();
        var binBalances = new Dictionary<(Guid ItemId, Guid WarehouseId), decimal>();

        var binQueryable = await _binRepository.GetQueryableAsync();

        for (var rowIndex = 0; rowIndex < items.Count; rowIndex++)
        {
            var item = items[rowIndex];
            var factor = item.ConversionFactor > 0m ? item.ConversionFactor : 1m;
            var remaining = item.Qty;
            var keepRejected = true;
            var key = (item.ItemId, item.ItemGroupId);

            if (!ruleCache.TryGetValue(key, out var rawRules))
            {
                rawRules = await GetMatchingRulesAsync(companyId, item.ItemId, item.ItemGroupId);
                ruleCache[key] = rawRules;

                var whIds = rawRules.Select(r => r.WarehouseId).Distinct().ToList();
                var loadedBins = binQueryable
                    .Where(b => b.ItemId == item.ItemId && whIds.Contains(b.WarehouseId))
                    .ToDictionary(b => b.WarehouseId, b => b.ActualQty);

                foreach (var whId in whIds)
                {
                    var balanceKey = (item.ItemId, whId);
                    if (!binBalances.ContainsKey(balanceKey))
                    {
                        binBalances[balanceKey] = loadedBins.TryGetValue(whId, out var bal) ? bal : 0m;
                    }
                }
            }

            if (!rawRules.Any())
            {
                if (remaining > 0 || item.RejectedQty > 0)
                {
                    allocations.Add(new PutawayAllocation
                    {
                        RowIndex = rowIndex,
                        ItemId = item.ItemId,
                        WarehouseId = item.TargetWarehouseId ?? Guid.Empty,
                        Qty = remaining,
                        RejectedQty = item.RejectedQty,
                        ReceivedQty = remaining + item.RejectedQty,
                        IsUnallocated = true
                    });
                }
                continue;
            }

            // Per ERPNext PR #72408: keep a row whose qty rounds to zero out of putaway rules
            // while preserving its target warehouse and rejected qty.
            var stockQty = item.Qty * factor;
            if (!IsPutawayPending(remaining, stockQty))
            {
                if (remaining > 0 || item.RejectedQty > 0)
                {
                    allocations.Add(new PutawayAllocation
                    {
                        RowIndex = rowIndex,
                        ItemId = item.ItemId,
                        WarehouseId = item.TargetWarehouseId ?? item.SourceWarehouseId ?? Guid.Empty,
                        Qty = remaining,
                        RejectedQty = item.RejectedQty,
                        ReceivedQty = remaining + item.RejectedQty,
                        IsUnallocated = !item.TargetWarehouseId.HasValue
                    });
                }
                continue;
            }

            // Filter out source warehouse if specified (ERPNext PR #60426 / commit b174ed38a2)
            var candidateRules = rawRules;
            if (item.SourceWarehouseId.HasValue)
            {
                candidateRules = candidateRules.Where(r => r.WarehouseId != item.SourceWarehouseId.Value).ToList();
            }

            // Sort candidate rules by priority ASC, then free_space DESC (gotcha #2718)
            var ruleWithCapacities = candidateRules
                .Select(r =>
                {
                    var balanceKey = (item.ItemId, r.WarehouseId);
                    var currentBalance = binBalances.TryGetValue(balanceKey, out var bal) ? bal : 0m;
                    var freeSpace = r.GetAvailableCapacity(currentBalance);
                    return new { Rule = r, FreeSpace = freeSpace };
                })
                .Where(x => x.FreeSpace > 0)
                .OrderBy(x => x.Rule.ItemId.HasValue ? 0 : 1)
                .ThenBy(x => x.Rule.Priority)
                .ThenByDescending(x => x.FreeSpace)
                .ToList();

            // Capacity is held per item and warehouse, in stock UOM. More than one matching rule can
            // target the same warehouse (an item rule and an item-group rule), each computing its free
            // space from the same Bin balance, so what is already promised to that bin is netted off,
            // mirroring ERPNext's `rule["free_space"] -= stock_qty_to_allocate`. Another item in the
            // same warehouse has its own rule and must not eat into this one; only an item-group rule
            // is shared between the items of its group.
            foreach (var candidate in ruleWithCapacities)
            {
                if (remaining <= 0) break;

                var rule = candidate.Rule;
                var binKey = (item.ItemId, rule.WarehouseId);
                var alreadyAllocated = allocatedPerBin.GetValueOrDefault(binKey);
                if (!rule.ItemId.HasValue)
                    alreadyAllocated = Math.Max(alreadyAllocated, allocatedPerGroupRule.GetValueOrDefault(rule.Id));
                var available = candidate.FreeSpace - alreadyAllocated;
                if (available <= 0) continue;

                // Free space is in stock UOM, the row in its own. Cut down, never up: rounding up
                // would overfill the warehouse, and what is cut stays pending for the next rule.
                var allocateQty = remaining * factor <= available
                    ? remaining
                    : Math.Floor(available / factor * 10000m) / 10000m;

                // FLOOR for whole-number UOMs (gotcha #2719)
                if (item.MustBeWholeNumber)
                    allocateQty = Math.Floor(allocateQty);

                if (allocateQty <= 0) continue;

                var rejQty = keepRejected ? item.RejectedQty : 0m;
                allocations.Add(new PutawayAllocation
                {
                    RowIndex = rowIndex,
                    ItemId = item.ItemId,
                    WarehouseId = rule.WarehouseId,
                    Qty = allocateQty,
                    RejectedQty = rejQty,
                    ReceivedQty = allocateQty + rejQty,
                    PutawayRuleId = rule.Id
                });
                keepRejected = false;

                allocatedPerBin[binKey] = allocatedPerBin.GetValueOrDefault(binKey) + allocateQty * factor;
                if (!rule.ItemId.HasValue)
                    allocatedPerGroupRule[rule.Id] = allocatedPerGroupRule.GetValueOrDefault(rule.Id) + allocateQty * factor;
                remaining -= allocateQty;
            }

            // Any remaining qty unallocated (no suitable warehouse or all full)
            if (remaining > 0 || (keepRejected && item.RejectedQty > 0))
            {
                var rejQty = keepRejected ? item.RejectedQty : 0m;
                allocations.Add(new PutawayAllocation
                {
                    RowIndex = rowIndex,
                    ItemId = item.ItemId,
                    WarehouseId = Guid.Empty, // Signal: needs manual assignment
                    Qty = remaining,
                    RejectedQty = rejQty,
                    ReceivedQty = remaining + rejQty,
                    IsUnallocated = true
                });
            }
        }

        return allocations;
    }

    /// <summary>
    /// Gets putaway rules matching an item, sorted by priority.
    /// Checks item-specific rules first, then item-group rules.
    /// </summary>
    private async Task<List<PutawayRule>> GetMatchingRulesAsync(
        Guid companyId, Guid itemId, Guid? itemGroupId)
    {
        var queryable = await _ruleRepository.GetQueryableAsync();

        // Item-specific rules first
        var rules = queryable
            .Where(r => r.CompanyId == companyId
                && r.IsEnabled
                && (r.ItemId == itemId || (r.ItemGroupId == itemGroupId && itemGroupId.HasValue)))
            .OrderBy(r => r.ItemId.HasValue ? 0 : 1) // Item-specific before group
            .ThenBy(r => r.Priority)
            .ToList();

        return rules;
    }

    /// <summary>
    /// Determines whether an existing Serial and Batch Bundle can be kept unchanged when putaway rules
    /// run on a row per ERPNext PR #64272 (<c>putaway_rule.py: _split_bundles</c>):
    /// reused only when the row was NOT split (<paramref name="splitRowCount"/> == 1), its allocated
    /// quantity matches the bundle's total quantity at <paramref name="precision"/>, AND either the
    /// transaction is Outward or the target warehouse still equals the bundle's warehouse.
    /// </summary>
    public static bool ShouldReuseOriginalBundleOnPutaway(
        int splitRowCount,
        decimal firstRowQty,
        decimal bundleTotalQty,
        bool isOutwardTransaction,
        Guid? bundleWarehouseId,
        Guid? targetWarehouseId,
        int precision = 4)
    {
        if (splitRowCount != 1)
        {
            return false;
        }

        if (Math.Round(Math.Abs(firstRowQty) - Math.Abs(bundleTotalQty), precision, MidpointRounding.AwayFromZero) != 0m)
        {
            return false;
        }

        return isOutwardTransaction || bundleWarehouseId == targetWarehouseId;
    }

    /// <summary>
    /// Resolves the warehouse for a putaway-copied/updated Serial and Batch Bundle per ERPNext PR #64272:
    /// Inward bundles move to the putaway target warehouse; Outward bundles keep their source warehouse.
    /// </summary>
    public static Guid? ResolvePutawayBundleWarehouse(
        bool isInwardTransaction,
        Guid? existingBundleWarehouseId,
        Guid? allocatedTargetWarehouseId)
    {
        return isInwardTransaction ? allocatedTargetWarehouseId : existingBundleWarehouseId;
    }

    /// <summary>
    /// Cuts a Serial and Batch Bundle's entries into one slice per allocated putaway row quantity in
    /// bundle order per ERPNext PR #64272 (<c>putaway_rule.py: _slice_entries</c>).
    /// A batch entry may straddle two adjacent slices, decrementing remaining quantity at
    /// <paramref name="precision"/>.
    /// </summary>
    public static List<List<PutawayBundleEntrySpec>> SliceSerialBatchEntriesForPutawaySplit(
        IReadOnlyList<PutawayBundleEntrySpec>? entries,
        IReadOnlyList<decimal>? targetQtys,
        int precision = 4)
    {
        var slices = new List<List<PutawayBundleEntrySpec>>();
        if (targetQtys == null || targetQtys.Count == 0)
        {
            return slices;
        }

        var source = entries ?? Array.Empty<PutawayBundleEntrySpec>();
        var idx = 0;
        var left = 0m;

        foreach (var rawQty in targetQtys)
        {
            var share = new List<PutawayBundleEntrySpec>();
            var need = Math.Round(Math.Abs(rawQty), precision, MidpointRounding.AwayFromZero);

            while (need > 0m && idx < source.Count)
            {
                var entry = source[idx];
                if (left == 0m)
                {
                    left = Math.Round(Math.Abs(entry.Qty), precision, MidpointRounding.AwayFromZero);
                    if (left == 0m)
                    {
                        idx++;
                        continue;
                    }
                }

                var take = Math.Min(left, need);
                share.Add(entry with { Qty = take });

                left = Math.Round(left - take, precision, MidpointRounding.AwayFromZero);
                need = Math.Round(need - take, precision, MidpointRounding.AwayFromZero);
                if (left == 0m)
                {
                    idx++;
                }
            }

            slices.Add(share);
        }

        return slices;
    }

    /// <summary>
    /// Validates putaway rule capacity across all net stock movements brought into warehouses by any
    /// receiving voucher (Purchase Receipt, Purchase Invoice with update_stock, Stock Entry,
    /// Stock Reconciliation, Delivery Note / Sales Invoice returns &amp; internal transfers, and
    /// Subcontracting Receipt / return) per ERPNext PR #72546 (<c>putaway_rule.py: validate_putaway_capacity</c>).
    /// Movements are netted per <c>(ItemId, WarehouseId)</c> so stock leaving and entering the same
    /// warehouse consumes no additional capacity. Disabled rules and unlimited rules (<c>StockCapacity &lt;= 0</c>)
    /// are skipped.
    /// </summary>
    public async Task ValidatePutawayCapacityAsync(
        Guid companyId,
        IEnumerable<PutawayStockMovement>? movements,
        int precision = 4)
    {
        if (movements == null)
        {
            return;
        }

        var receivedQty = NetPositivePutawayMovements(movements, precision);
        if (receivedQty.Count == 0)
        {
            return;
        }

        var ruleQueryable = await _ruleRepository.GetQueryableAsync();
        var itemIds = receivedQty.Keys.Select(k => k.ItemId).Distinct().ToList();
        var warehouseIds = receivedQty.Keys.Select(k => k.WarehouseId).Distinct().ToList();

        var enabledRules = ruleQueryable
            .Where(r => r.CompanyId == companyId
                && r.IsEnabled
                && r.ItemId.HasValue
                && itemIds.Contains(r.ItemId.Value)
                && warehouseIds.Contains(r.WarehouseId))
            .ToList();

        if (enabledRules.Count == 0)
        {
            return;
        }

        var binQueryable = await _binRepository.GetQueryableAsync();
        var binBalances = binQueryable
            .Where(b => itemIds.Contains(b.ItemId) && warehouseIds.Contains(b.WarehouseId))
            .ToDictionary(b => (b.ItemId, b.WarehouseId), b => b.ActualQty);

        foreach (var rule in enabledRules)
        {
            var key = (rule.ItemId!.Value, rule.WarehouseId);
            if (!receivedQty.TryGetValue(key, out var incomingQty))
            {
                continue;
            }

            if (rule.StockCapacity <= 0m)
            {
                continue;
            }

            var currentBalance = binBalances.TryGetValue(key, out var bal) ? bal : 0m;
            var freeSpace = Math.Round(rule.GetAvailableCapacity(currentBalance), precision, MidpointRounding.AwayFromZero);

            if (incomingQty > freeSpace)
            {
                var item = await FindAsync<Item>(rule.ItemId.Value);
                var warehouse = await FindAsync<Warehouse>(rule.WarehouseId);
                throw new BusinessException(MyERPDomainErrorCodes.PutawayCapacityExceeded)
                    .WithData("item", item?.ItemName ?? rule.ItemId.Value.ToString())
                    .WithData("warehouse", warehouse?.Name ?? rule.WarehouseId.ToString())
                    .WithData("qty", incomingQty.ToString("0.####", CultureInfo.InvariantCulture))
                    .WithData("freeSpace", freeSpace.ToString("0.####", CultureInfo.InvariantCulture));
            }
        }
    }

    private async Task<TEntity?> FindAsync<TEntity>(Guid id) where TEntity : class, IEntity<Guid>
    {
        var repository = LazyServiceProvider?.LazyGetService<IRepository<TEntity, Guid>>();
        return repository == null ? null : await repository.FindAsync(id);
    }

    /// <summary>
    /// Nets stock movements per <c>(ItemId, WarehouseId)</c> and keeps only pairs with strictly positive
    /// incoming quantity at <paramref name="precision"/> per ERPNext PR #72546.
    /// </summary>
    public static Dictionary<(Guid ItemId, Guid WarehouseId), decimal> NetPositivePutawayMovements(
        IEnumerable<PutawayStockMovement>? movements,
        int precision = 4)
    {
        var net = new Dictionary<(Guid ItemId, Guid WarehouseId), decimal>();
        if (movements == null)
        {
            return net;
        }

        foreach (var m in movements)
        {
            if (m.ItemId == Guid.Empty || !m.WarehouseId.HasValue || m.WarehouseId.Value == Guid.Empty)
            {
                continue;
            }

            var key = (m.ItemId, m.WarehouseId.Value);
            net[key] = net.TryGetValue(key, out var current) ? current + m.StockQty : m.StockQty;
        }

        var positive = new Dictionary<(Guid ItemId, Guid WarehouseId), decimal>();
        foreach (var (key, qty) in net)
        {
            var rounded = Math.Round(qty, precision, MidpointRounding.AwayFromZero);
            if (rounded > 0m)
            {
                positive[key] = rounded;
            }
        }

        return positive;
    }

    /// <summary>
    /// Returns true when remaining putaway quantity is non-zero in EITHER the row UOM or stock UOM
    /// per ERPNext PR #72408 (<c>putaway_rule.py: is_pending</c>): a float residue like
    /// <c>0.8 - 0.7 - 0.1</c> rounds to zero in both UOMs, whereas a real shortfall below one UOM's
    /// precision still shows up in the other UOM.
    /// </summary>
    public static bool IsPutawayPending(
        decimal qty,
        decimal stockQty,
        int qtyPrecision = 4,
        int stockQtyPrecision = 4)
    {
        return Math.Round(qty, qtyPrecision, MidpointRounding.AwayFromZero) > 0m
            || Math.Round(stockQty, stockQtyPrecision, MidpointRounding.AwayFromZero) > 0m;
    }

    /// <summary>
    /// Computes the rounded stock quantity for a putaway split row per ERPNext PR #72408
    /// (<c>putaway_rule.py: get_row_stock_qty</c>): Purchase Receipt rounds <paramref name="qty"/>
    /// to <paramref name="qtyPrecision"/> before multiplying by <paramref name="conversionFactor"/>,
    /// whereas Stock Entry multiplies directly before rounding to <paramref name="stockQtyPrecision"/>.
    /// </summary>
    public static decimal CalculatePutawayRowStockQty(
        decimal qty,
        decimal conversionFactor,
        bool isStockEntry,
        int qtyPrecision = 4,
        int stockQtyPrecision = 4)
    {
        var factor = conversionFactor > 0m ? conversionFactor : 1m;
        var effectiveQty = isStockEntry
            ? qty
            : Math.Round(qty, qtyPrecision, MidpointRounding.AwayFromZero);
        return Math.Round(effectiveQty * factor, stockQtyPrecision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Refuses a putaway split when the sum of rounded split rows is strictly less than the row's
    /// expected stock quantity per ERPNext PR #72408 (<c>putaway_rule.py: validate_rounding_shortfall</c>).
    /// </summary>
    public static void ValidatePutawayRoundingShortfall(
        int rowIndex,
        string itemCode,
        decimal expectedStockQty,
        decimal allocatedStockQty,
        int stockQtyPrecision = 4)
    {
        var roundedExpected = Math.Round(expectedStockQty, stockQtyPrecision, MidpointRounding.AwayFromZero);
        var roundedAllocated = Math.Round(allocatedStockQty, stockQtyPrecision, MidpointRounding.AwayFromZero);

        if (roundedAllocated < roundedExpected)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PutawayRuleCapacityBelowStock)
                .WithData("rowIndex", rowIndex)
                .WithData("itemCode", itemCode)
                .WithData("allocatedStockQty", roundedAllocated)
                .WithData("expectedStockQty", roundedExpected)
                .WithData("detail",
                    $"Row #{rowIndex}: After rounding, the Putaway Rules can put away only {roundedAllocated} of the {roundedExpected} stock qty of Item {itemCode}. Change the qty or untick Apply Putaway Rule.");
        }
    }

    /// <summary>
    /// Refuses submission when putaway rules can no longer accommodate the saved quantity
    /// per ERPNext PR #72408 (<c>putaway_rule.py: show_unassigned_items_message(..., throw=on_submit)</c>):
    /// on submit, saved qty must never silently shrink.
    /// </summary>
    public static void ValidatePutawayUnassignedOnSubmit(
        bool onSubmit,
        IReadOnlyList<PutawayAllocation>? allocations,
        int qtyPrecision = 4)
    {
        if (!onSubmit || allocations == null || allocations.Count == 0)
        {
            return;
        }

        var unassigned = allocations
            .Where(a => a.IsUnallocated && Math.Round(a.Qty, qtyPrecision, MidpointRounding.AwayFromZero) > 0m)
            .ToList();

        if (unassigned.Count > 0)
        {
            var totalUnassigned = unassigned.Sum(a => Math.Round(a.Qty, qtyPrecision, MidpointRounding.AwayFromZero));
            throw new BusinessException(MyERPDomainErrorCodes.PutawayRuleCapacityBelowStock)
                .WithData("unassignedCount", unassigned.Count)
                .WithData("unassignedQty", totalUnassigned)
                .WithData("detail",
                    $"Insufficient putaway capacity on submit: {unassigned.Count} item row(s) with total unassigned qty {totalUnassigned} could not be accommodated.");
        }
    }
}

public sealed record PutawayStockMovement(
    Guid ItemId,
    Guid? WarehouseId,
    decimal StockQty);

public sealed record PutawayBundleEntrySpec(
    string? SerialNo,
    Guid? BatchId,
    decimal Qty);

public class PutawayAllocation
{
    /// <summary>Index of the input row this allocation was cut from.</summary>
    public int RowIndex { get; set; }
    public Guid ItemId { get; set; }
    public Guid WarehouseId { get; set; }
    public decimal Qty { get; set; }
    public decimal RejectedQty { get; set; }
    public decimal ReceivedQty { get; set; }
    public Guid? PutawayRuleId { get; set; }
    public bool IsUnallocated { get; set; }
}

public class PutawayBatchItem
{
    public Guid ItemId { get; set; }

    /// <summary>Quantity in the row's own UOM; <see cref="ConversionFactor"/> takes it to stock UOM.</summary>
    public decimal Qty { get; set; }
    public decimal RejectedQty { get; set; }
    public Guid? ItemGroupId { get; set; }
    public bool MustBeWholeNumber { get; set; }
    public Guid? SourceWarehouseId { get; set; }
    public Guid? TargetWarehouseId { get; set; }
    public decimal ConversionFactor { get; set; } = 1m;
}
