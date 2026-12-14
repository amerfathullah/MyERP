using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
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
        var allocatedPerWarehouse = new Dictionary<Guid, decimal>();
        var binBalances = new Dictionary<(Guid ItemId, Guid WarehouseId), decimal>();

        var binQueryable = await _binRepository.GetQueryableAsync();

        foreach (var item in items)
        {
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
                        ItemId = item.ItemId,
                        WarehouseId = Guid.Empty,
                        Qty = remaining,
                        RejectedQty = item.RejectedQty,
                        ReceivedQty = remaining + item.RejectedQty,
                        IsUnallocated = true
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

            // Free space is a property of the WAREHOUSE, not of the rule. More than one matching rule
            // can target the same warehouse (an item-specific rule and an item-group rule, or two
            // duplicate rules), and each one computes its free space from the same Bin balance — so
            // allocating each rule's full free space in turn would fill that warehouse several times
            // over. Track what has already been promised per warehouse and net it off, mirroring
            // ERPNext apply_putaway_rule's own `rule["free_space"] -= stock_qty_to_allocate` decrement.
            foreach (var candidate in ruleWithCapacities)
            {
                if (remaining <= 0) break;

                var rule = candidate.Rule;
                var alreadyAllocated = allocatedPerWarehouse.TryGetValue(rule.WarehouseId, out var used) ? used : 0m;
                var available = candidate.FreeSpace - alreadyAllocated;
                if (available <= 0) continue;

                var allocateQty = Math.Min(remaining, available);

                // FLOOR for whole-number UOMs (gotcha #2719)
                if (item.MustBeWholeNumber)
                    allocateQty = Math.Floor(allocateQty);

                if (allocateQty <= 0) continue;

                var rejQty = keepRejected ? item.RejectedQty : 0m;
                allocations.Add(new PutawayAllocation
                {
                    ItemId = item.ItemId,
                    WarehouseId = rule.WarehouseId,
                    Qty = allocateQty,
                    RejectedQty = rejQty,
                    ReceivedQty = allocateQty + rejQty,
                    PutawayRuleId = rule.Id
                });
                keepRejected = false;

                allocatedPerWarehouse[rule.WarehouseId] = alreadyAllocated + allocateQty;
                remaining -= allocateQty;
            }

            // Any remaining qty unallocated (no suitable warehouse or all full)
            if (remaining > 0 || (keepRejected && item.RejectedQty > 0))
            {
                var rejQty = keepRejected ? item.RejectedQty : 0m;
                allocations.Add(new PutawayAllocation
                {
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
}

public sealed record PutawayBundleEntrySpec(
    string? SerialNo,
    Guid? BatchId,
    decimal Qty);

public class PutawayAllocation
{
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
    public decimal Qty { get; set; }
    public decimal RejectedQty { get; set; }
    public Guid? ItemGroupId { get; set; }
    public bool MustBeWholeNumber { get; set; }
    public Guid? SourceWarehouseId { get; set; }
}
