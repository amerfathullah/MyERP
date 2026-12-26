using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using Volo.Abp.Data;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// Domain service for managing Bin (stock balance per item+warehouse).
/// Bin updates are synchronous within the same transaction.
/// Uses retry logic for optimistic concurrency conflicts (ConcurrencyStamp).
/// </summary>
public class BinService : DomainService
{
    private const int MaxRetries = 3;
    private readonly IRepository<Bin, Guid> _binRepository;

    public BinService(IRepository<Bin, Guid> binRepository)
    {
        _binRepository = binRepository;
    }

    /// <summary>
    /// Get or create a Bin for the given item+warehouse combination.
    /// Races the unique (TenantId, ItemId, WarehouseId) index on insert: if a concurrent
    /// caller wins the race, re-reads the row it created instead of failing.
    /// </summary>
    public virtual async Task<Bin> GetOrCreateAsync(Guid itemId, Guid warehouseId, Guid? tenantId = null)
    {
        var query = await _binRepository.GetQueryableAsync();
        var bin = query.FirstOrDefault(b => b.ItemId == itemId && b.WarehouseId == warehouseId);

        if (bin != null)
            return bin;

        bin = new Bin(Guid.NewGuid(), itemId, warehouseId, tenantId);
        try
        {
            // autoSave forces the insert (and its unique-index check) to happen now,
            // so a concurrent-create race is caught here instead of surfacing later,
            // mixed with unrelated pending changes, at the ambient unit of work's commit.
            await _binRepository.InsertAsync(bin, autoSave: true);
            return bin;
        }
        catch
        {
            // Domain layer can't reference the EF Core provider to catch the specific
            // unique-violation type, so instead of guessing an exception type: re-check
            // whether a Bin now exists (a concurrent caller won the race) and use it.
            // If no Bin exists, the failure wasn't the race — rethrow the real error.
            var refreshed = await _binRepository.GetQueryableAsync();
            var existing = refreshed.FirstOrDefault(b => b.ItemId == itemId && b.WarehouseId == warehouseId);
            if (existing != null)
                return existing;
            throw;
        }
    }

    /// <summary>
    /// Apply a stock movement to the Bin (called after SLE creation).
    /// Retries up to 3 times on concurrency conflicts (concurrent bin updates).
    /// </summary>
    public virtual async Task ApplyStockMovementAsync(Guid itemId, Guid warehouseId, decimal qtyChange, decimal valueChange, Guid? tenantId = null)
    {
        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
                bin.ApplyStockMovement(qtyChange, valueChange);
                await _binRepository.UpdateAsync(bin);
                return;
            }
            catch (AbpDbConcurrencyException) when (attempt < MaxRetries - 1)
            {
                // Concurrency conflict: another transaction modified this bin simultaneously.
                // Retry with fresh data.
                await Task.Delay(5 * (attempt + 1));
            }
        }
    }

    /// <summary>
    /// Set the Bin's actual qty/value to an absolute balance (not a delta).
    /// Used after a full valuation repost, where the caller already knows the
    /// authoritative post-repost balance and an additive ApplyStockMovement (delta=0)
    /// would leave the Bin unchanged instead of syncing it.
    /// </summary>
    public virtual async Task SetBalanceAsync(Guid itemId, Guid warehouseId, decimal actualQty, decimal stockValue, Guid? tenantId = null)
    {
        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
                bin.UpdateActualQty(actualQty, stockValue);
                await _binRepository.UpdateAsync(bin);
                return;
            }
            catch (AbpDbConcurrencyException) when (attempt < MaxRetries - 1)
            {
                await Task.Delay(5 * (attempt + 1));
            }
        }
    }

    /// <summary>
    /// Update ordered qty (from Purchase Order submit/cancel).
    /// </summary>
    public virtual async Task UpdateOrderedQtyAsync(Guid itemId, Guid warehouseId, decimal orderedQtyChange, Guid? tenantId = null)
    {
        var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
        bin.OrderedQty += orderedQtyChange;
        await _binRepository.UpdateAsync(bin);
    }

    /// <summary>
    /// Update reserved qty (from Sales Order submit/cancel/delivery).
    /// </summary>
    public virtual async Task UpdateReservedQtyAsync(Guid itemId, Guid warehouseId, decimal reservedQtyChange, Guid? tenantId = null)
    {
        var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
        bin.ReservedQty = Math.Max(0m, bin.ReservedQty + reservedQtyChange);
        await _binRepository.UpdateAsync(bin);
    }

    /// <summary>
    /// Update planned qty (from Work Order submit/cancel/production).
    /// </summary>
    public virtual async Task UpdatePlannedQtyAsync(Guid itemId, Guid warehouseId, decimal plannedQtyChange, Guid? tenantId = null)
    {
        var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
        bin.PlannedQty = Math.Max(0, bin.PlannedQty + plannedQtyChange);
        await _binRepository.UpdateAsync(bin);
    }

    /// <summary>
    /// Sets the planned quantity directly (from refreshed open Work Orders).
    /// Per ERPNext get_planned_qty / PR #59419.
    /// </summary>
    public virtual async Task SetPlannedQtyAsync(Guid itemId, Guid warehouseId, decimal plannedQty, Guid? tenantId = null)
    {
        var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
        bin.PlannedQty = Math.Max(0, plannedQty);
        await _binRepository.UpdateAsync(bin);
    }

    /// <summary>
    /// Update indented qty (from Material Request submit/cancel/fulfill).
    /// </summary>
    public virtual async Task UpdateIndentedQtyAsync(Guid itemId, Guid warehouseId, decimal indentedQtyChange, Guid? tenantId = null)
    {
        var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
        bin.IndentedQty += indentedQtyChange;
        await _binRepository.UpdateAsync(bin);
    }

    /// <summary>
    /// Update reserved qty for production (from Work Order RM reservation).
    /// Formula: MAX(0, required_qty - transferred_qty) for each open WO item.
    /// </summary>
    public virtual async Task UpdateReservedQtyForProductionAsync(Guid itemId, Guid warehouseId, decimal qtyChange, Guid? tenantId = null)
    {
        var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
        bin.ReservedQtyForProduction = Math.Max(0, bin.ReservedQtyForProduction + qtyChange);
        await _binRepository.UpdateAsync(bin);
    }

    /// <summary>
    /// Update reserved qty for subcontracting (from SCO RM transfer tracking).
    /// Formula: MAX(0, required_qty - transferred_qty) for each open SCO supplied item.
    /// </summary>
    public virtual async Task UpdateReservedQtyForSubContractAsync(Guid itemId, Guid warehouseId, decimal qtyChange, Guid? tenantId = null)
    {
        var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
        bin.ReservedQtyForSubContract = Math.Max(0, bin.ReservedQtyForSubContract + qtyChange);
        await _binRepository.UpdateAsync(bin);
    }

    /// <summary>
    /// Update reserved qty for production plan (from Production Plan MR reservation).
    /// </summary>
    public virtual async Task UpdateReservedQtyForProductionPlanAsync(Guid itemId, Guid warehouseId, decimal qtyChange, Guid? tenantId = null)
    {
        var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
        bin.ReservedQtyForProductionPlan = Math.Max(0, bin.ReservedQtyForProductionPlan + qtyChange);
        await _binRepository.UpdateAsync(bin);
    }

    /// <summary>
    /// Sets reserved qty for production plan directly from recalculated cross-warehouse plan reservations
    /// (per ERPNext PR #59429 / bin.update_reserved_qty_for_production_plan).
    /// </summary>
    public virtual async Task SetReservedQtyForProductionPlanAsync(Guid itemId, Guid warehouseId, decimal reservedQty, Guid? tenantId = null)
    {
        var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);
        bin.ReservedQtyForProductionPlan = Math.Max(0m, Math.Round(reservedQty, 4));
        await _binRepository.UpdateAsync(bin);
    }

    /// <summary>
    /// Get current stock balance for item+warehouse.
    /// Returns zero-value Bin if no record exists.
    /// </summary>
    public async Task<Bin> GetBalanceAsync(Guid itemId, Guid warehouseId)
    {
        var query = await _binRepository.GetQueryableAsync();
        var bin = query.FirstOrDefault(b => b.ItemId == itemId && b.WarehouseId == warehouseId);
        return bin ?? new Bin(Guid.Empty, itemId, warehouseId);
    }

    /// <summary>
    /// Full bin recalculation — refreshes all quantity fields from source data.
    /// Per ERPNext PR #47125 / commit 36081413d8: provision to recalculate the qty in the Bin.
    /// Derives actual_qty and stock_value from the latest active StockLedgerEntry.
    /// </summary>
    public async Task RecalculateFullBinAsync(
        Guid itemId,
        Guid warehouseId,
        IRepository<StockLedgerEntry, Guid>? sleRepository = null,
        Guid? tenantId = null)
    {
        var bin = await GetOrCreateAsync(itemId, warehouseId, tenantId);

        if (sleRepository != null)
        {
            var sleQuery = await sleRepository.GetQueryableAsync();
            var latestSle = sleQuery
                .Where(s => s.ItemId == itemId && s.WarehouseId == warehouseId && !s.IsCancelled)
                .OrderByDescending(s => s.PostingDateTime)
                .ThenByDescending(s => s.CreationTime)
                .FirstOrDefault();

            if (latestSle != null)
            {
                bin.UpdateActualQty(latestSle.BalanceQuantity, latestSle.BalanceValue);
            }
            else
            {
                bin.UpdateActualQty(0m, 0m);
            }
        }

        await _binRepository.UpdateAsync(bin);
    }

    /// <summary>
    /// Resets Bin actual_qty, valuation_rate, and stock_value to 0 when no non-cancelled SLEs remain (PR #58362).
    /// </summary>
    public virtual async Task ResetBinIfNoLedgerEntriesAsync(Guid itemId, Guid warehouseId, IRepository<StockLedgerEntry, Guid> sleRepository, Guid? tenantId = null)
    {
        var sleQuery = await sleRepository.GetQueryableAsync();
        var hasActiveSle = sleQuery.Any(s => s.ItemId == itemId && s.WarehouseId == warehouseId && !s.IsCancelled);
        if (!hasActiveSle)
        {
            await SetBalanceAsync(itemId, warehouseId, 0m, 0m, tenantId);
        }
    }

    /// <summary>
    /// Returns stock quantities by (ItemId, WarehouseId), batch querying bins for requested items by warehouse.
    /// Per ERPNext PR #60200 (commit 0646a4147b): get_latest_stock_qty_for_items.
    /// </summary>
    public virtual async Task<Dictionary<(Guid ItemId, Guid WarehouseId), decimal>> GetStockQuantitiesForItemsAsync(
        Dictionary<Guid, HashSet<Guid>> itemsByWarehouse)
    {
        var result = new Dictionary<(Guid ItemId, Guid WarehouseId), decimal>();
        if (itemsByWarehouse == null || itemsByWarehouse.Count == 0)
            return result;

        var allWarehouseIds = itemsByWarehouse.Keys.ToList();
        var allItemIds = itemsByWarehouse.Values.SelectMany(x => x).Distinct().ToList();

        var query = await _binRepository.GetQueryableAsync();
        var bins = query
            .Where(b => allWarehouseIds.Contains(b.WarehouseId) && allItemIds.Contains(b.ItemId))
            .Select(b => new { b.ItemId, b.WarehouseId, b.ActualQty })
            .ToList();

        foreach (var bin in bins)
        {
            if (itemsByWarehouse.TryGetValue(bin.WarehouseId, out var itemSet) && itemSet.Contains(bin.ItemId))
            {
                var key = (bin.ItemId, bin.WarehouseId);
                result[key] = result.TryGetValue(key, out var existing) ? existing + bin.ActualQty : bin.ActualQty;
            }
        }

        return result;
    }

    /// <summary>
    /// Collects and deterministically sorts all <c>(ItemId, WarehouseId)</c> pairs touched by a stock transaction
    /// across <c>items</c>, <c>packed_items</c>, <c>supplied_items</c>, <c>stock_items</c>, parent warehouses, and
    /// any linked Subcontracting Order <c>supplied_items.reserve_warehouse</c> rows before acquiring bin locks
    /// per ERPNext commits bb6f61ec28, 9baa6d2769, 88053efd2b, 9f24f1ba49, 11637d5274, and bbf47d40c7
    /// (<c>lock_bins</c> and <c>_get_item_warehouses_to_lock</c> in <c>stock_controller.py</c>).
    /// </summary>
    public static List<(Guid ItemId, Guid WarehouseId)> CollectAndSortItemWarehousesToLock(
        IEnumerable<(Guid? ItemId, Guid? RmItemId, Guid? OriginalItemId, IEnumerable<Guid?> RowWarehouses)>? childTableRows,
        IEnumerable<Guid?>? parentWarehouses = null,
        IEnumerable<(Guid RmItemId, Guid ReserveWarehouseId)>? subcontractingOrderSuppliedItems = null)
    {
        var pairs = new HashSet<(Guid ItemId, Guid WarehouseId)>();
        var parentWhList = (parentWarehouses ?? Enumerable.Empty<Guid?>())
            .Where(w => w.HasValue && w.Value != Guid.Empty)
            .Select(w => w!.Value)
            .Distinct()
            .ToList();

        var scoReserveByItem = new Dictionary<Guid, HashSet<Guid>>();
        if (subcontractingOrderSuppliedItems != null)
        {
            foreach (var (rmItemId, reserveWarehouseId) in subcontractingOrderSuppliedItems)
            {
                if (rmItemId == Guid.Empty || reserveWarehouseId == Guid.Empty)
                {
                    continue;
                }

                if (!scoReserveByItem.TryGetValue(rmItemId, out var set))
                {
                    set = new HashSet<Guid>();
                    scoReserveByItem[rmItemId] = set;
                }
                set.Add(reserveWarehouseId);
            }
        }

        if (childTableRows != null)
        {
            foreach (var row in childTableRows)
            {
                var itemId = (row.ItemId.HasValue && row.ItemId.Value != Guid.Empty)
                    ? row.ItemId.Value
                    : (row.RmItemId.HasValue && row.RmItemId.Value != Guid.Empty ? row.RmItemId.Value : Guid.Empty);
                if (itemId == Guid.Empty)
                {
                    continue;
                }

                if (row.RowWarehouses != null)
                {
                    foreach (var wh in row.RowWarehouses)
                    {
                        if (wh.HasValue && wh.Value != Guid.Empty)
                        {
                            pairs.Add((itemId, wh.Value));
                        }
                    }
                }

                foreach (var parentWh in parentWhList)
                {
                    pairs.Add((itemId, parentWh));
                }

                var scoLookupItem = (row.OriginalItemId.HasValue && row.OriginalItemId.Value != Guid.Empty)
                    ? row.OriginalItemId.Value
                    : itemId;
                if (scoReserveByItem.TryGetValue(scoLookupItem, out var reserveWhs))
                {
                    foreach (var reserveWh in reserveWhs)
                    {
                        pairs.Add((itemId, reserveWh));
                    }
                }
            }
        }

        return pairs
            .OrderBy(p => p.ItemId)
            .ThenBy(p => p.WarehouseId)
            .ToList();
    }

    /// <summary>
    /// Refreshes a stock transaction's <c>PostingTime</c> to the current clock time after acquiring bin locks
    /// when <paramref name="setPostingTime"/> is <c>false</c>, preventing a transaction that waited on bin locks
    /// from submitting with an earlier timestamp than the transaction that held the lock
    /// per ERPNext commit efdca1e043 (<c>stock_controller.py</c>).
    /// </summary>
    public static TimeSpan RefreshPostingTimeAfterBinLock(
        bool setPostingTime,
        TimeSpan existingPostingTime,
        TimeSpan currentClockTime)
    {
        return setPostingTime ? existingPostingTime : currentClockTime;
    }

    /// <summary>
    /// Determines whether GL entries should be reposted for an affected stock voucher during item valuation reposting
    /// and whether consumed-material project cost must be updated per ERPNext commits 41d5d3c132 and 51203d3b70
    /// (<c>update_gl_entries_after</c> in <c>stock_controller.py</c>):
    /// - Vouchers cancelled while a repost is running (<c>docStatus != Submitted</c>) are skipped completely.
    /// - Project consumed-material cost is updated for submitted vouchers with a project even when perpetual inventory is disabled.
    /// </summary>
    public static (bool ShouldRepostGlEntries, bool ShouldUpdateProjectCost) EvaluateRepostGlAndProjectActions(
        Core.DocumentStatus voucherStatus,
        bool perpetualInventoryEnabled,
        bool hasLinkedProject)
    {
        if (voucherStatus is not (Core.DocumentStatus.Submitted or Core.DocumentStatus.Posted))
        {
            return (false, false);
        }

        return (
            ShouldRepostGlEntries: perpetualInventoryEnabled,
            ShouldUpdateProjectCost: hasLinkedProject);
    }

    /// <summary>
    /// Normalizes stock-balance row quantities/values at <paramref name="floatPrecision"/> while leaving
    /// <see cref="StockBalanceTransactionSnapshot.ValuationRate"/> unrounded, and reports whether the row has
    /// any non-zero transaction or balance (excluding <c>ValuationRate</c>) per ERPNext PR #71257
    /// (<c>stock_balance.py: filter_items_with_no_transactions</c>).
    /// </summary>
    public static (bool HasTransactions, StockBalanceTransactionSnapshot Normalized) FilterStockBalanceRowPreservingValuationRate(
        StockBalanceTransactionSnapshot row,
        int floatPrecision = 2)
    {
        var openingQty = Math.Round(row.OpeningQty, floatPrecision, MidpointRounding.AwayFromZero);
        var openingValue = Math.Round(row.OpeningValue, floatPrecision, MidpointRounding.AwayFromZero);
        var inQty = Math.Round(row.InQty, floatPrecision, MidpointRounding.AwayFromZero);
        var inValue = Math.Round(row.InValue, floatPrecision, MidpointRounding.AwayFromZero);
        var outQty = Math.Round(row.OutQty, floatPrecision, MidpointRounding.AwayFromZero);
        var outValue = Math.Round(row.OutValue, floatPrecision, MidpointRounding.AwayFromZero);
        var balanceQty = Math.Round(row.BalanceQty, floatPrecision, MidpointRounding.AwayFromZero);
        var balanceValue = Math.Round(row.BalanceValue, floatPrecision, MidpointRounding.AwayFromZero);

        var hasTransactions = openingQty != 0m
            || openingValue != 0m
            || inQty != 0m
            || inValue != 0m
            || outQty != 0m
            || outValue != 0m
            || balanceQty != 0m
            || balanceValue != 0m;

        // ValuationRate is deliberately preserved unrounded (not truncated to floatPrecision)
        var normalized = new StockBalanceTransactionSnapshot(
            openingQty,
            openingValue,
            inQty,
            inValue,
            outQty,
            outValue,
            balanceQty,
            balanceValue,
            row.ValuationRate);

        return (hasTransactions, normalized);
    }

    /// <summary>
    /// Computes the unrounded outgoing rate (<c>stock_value_difference / actual_qty</c>) for negative-quantity
    /// stock ledger entries per ERPNext PR #72201 (commit 823bfcfd35), avoiding premature rounding before
    /// report UOM conversion.
    /// </summary>
    public static decimal CalculateStockLedgerOutgoingRate(decimal stockValueDifference, decimal actualQty)
    {
        if (actualQty >= 0m)
        {
            return 0m;
        }

        return stockValueDifference / actualQty;
    }

    /// <summary>
    /// Converts a Stock Balance / Stock Ledger report quantity or rate into <c>include_uom</c> per ERPNext
    /// PR #72202 (commit a40746475c): returns <c>null</c> (blank cell) when no positive UOM conversion factor
    /// exists for the item instead of silently falling back to <c>1.0</c>.
    /// </summary>
    public static decimal? ConvertReportValueToIncludeUom(
        decimal? value,
        decimal? conversionFactor,
        bool isRate)
    {
        if (!conversionFactor.HasValue || conversionFactor.Value <= 0m)
        {
            return null;
        }

        var numericValue = value ?? 0m;
        return isRate
            ? numericValue * conversionFactor.Value
            : numericValue / conversionFactor.Value;
    }

    /// <summary>
    /// Batches Stock Reconciliation Item lookups in Stock Balance per ERPNext PR #70060
    /// (<c>stock_balance.py: get_stock_reconciliation_voucher_wise_count</c>):
    /// selects only voucher detail rows whose SLE count is exactly <c>1</c>, invokes
    /// <paramref name="batchFetchReconciliationItems"/> once with all eligible IDs instead of
    /// querying row-by-row, and maps each row having non-zero <c>Qty</c> and <c>CurrentQty</c>
    /// to its <c>CurrentQty</c>.
    /// </summary>
    public static Dictionary<Guid, decimal> BuildSingleEntryStockReconciliationQtyMap(
        IEnumerable<(Guid VoucherDetailId, int SleCount)> sleCountsByVoucherDetail,
        Func<IReadOnlyCollection<Guid>, IEnumerable<(Guid VoucherDetailId, decimal Qty, decimal CurrentQty)>> batchFetchReconciliationItems)
    {
        var result = new Dictionary<Guid, decimal>();
        if (sleCountsByVoucherDetail == null || batchFetchReconciliationItems == null)
        {
            return result;
        }

        var singleEntryIds = sleCountsByVoucherDetail
            .Where(x => x.SleCount == 1 && x.VoucherDetailId != Guid.Empty)
            .Select(x => x.VoucherDetailId)
            .Distinct()
            .ToList();

        if (singleEntryIds.Count == 0)
        {
            return result;
        }

        foreach (var srItem in batchFetchReconciliationItems(singleEntryIds))
        {
            if (srItem.Qty != 0m && srItem.CurrentQty != 0m)
            {
                result[srItem.VoucherDetailId] = srItem.CurrentQty;
            }
        }

        return result;
    }
}

public readonly record struct StockBalanceTransactionSnapshot(
    decimal OpeningQty,
    decimal OpeningValue,
    decimal InQty,
    decimal InValue,
    decimal OutQty,
    decimal OutValue,
    decimal BalanceQty,
    decimal BalanceValue,
    decimal ValuationRate);
