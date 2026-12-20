using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Assets.Entities;

/// <summary>
/// Asset Capitalization — converts expense/stock items into a fixed asset.
/// Handles CWIP (Capital Work in Progress) to Asset conversion.
/// Maps to ERPNext assets/doctype/asset_capitalization.
/// </summary>
public class AssetCapitalization : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string CapitalizationNumber { get; set; } = null!;
    public DateTime PostingDate { get; set; }

    /// <summary>Target asset receiving the capitalized value.</summary>
    public Guid TargetAssetId { get; set; }

    /// <summary>Target asset name (denormalized).</summary>
    public string? TargetAssetName { get; set; }

    /// <summary>Total value being capitalized (sum of all consumed items/expenses).</summary>
    public decimal TotalCapitalizedAmount { get; set; }

    /// <summary>GL journal entry posted on submit, reversed on cancel.</summary>
    public Guid? JournalEntryId { get; set; }

    /// <summary>
    /// Consumed stock items (reduces inventory, adds to asset value).
    /// </summary>
    /// Persisted in a single table/collection (<see cref="_items"/>), discriminated by
    /// <see cref="AssetCapitalizationItem.IsService"/>. EF cannot map two collections of the same
    /// child type onto one FK without creating a shadow FK, so Stock/Service are filtered views.
    private readonly List<AssetCapitalizationItem> _items = new();
    public IReadOnlyList<AssetCapitalizationItem> StockItems => _items.Where(i => !i.IsService).ToList().AsReadOnly();

    /// <summary>
    /// Consumed service/expense items (reduces expense, adds to asset value).
    /// </summary>
    public IReadOnlyList<AssetCapitalizationItem> ServiceItems => _items.Where(i => i.IsService).ToList().AsReadOnly();

    /// <summary>
    /// Consumed existing assets (derecognition, adds remaining value to target).
    /// </summary>
    private readonly List<AssetCapitalizationAsset> _consumedAssets = new();
    public IReadOnlyList<AssetCapitalizationAsset> ConsumedAssets => _consumedAssets.AsReadOnly();

    public AssetCapitalizationStatus Status { get; private set; } = AssetCapitalizationStatus.Draft;

    protected AssetCapitalization() { }

    public AssetCapitalization(Guid id, Guid companyId, string capitalizationNumber,
        DateTime postingDate, Guid targetAssetId, Guid? tenantId = null) : base(id)
    {
        CompanyId = companyId;
        CapitalizationNumber = capitalizationNumber;
        PostingDate = postingDate;
        TargetAssetId = targetAssetId;
        TenantId = tenantId;
    }

    public void AddStockItem(Guid itemId, string itemName, decimal qty, decimal rate, Guid? warehouseId = null)
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        _items.Add(new AssetCapitalizationItem(Guid.NewGuid())
        {
            ItemId = itemId, ItemName = itemName,
            Qty = qty, Rate = rate, Amount = qty * rate,
            WarehouseId = warehouseId
        });
        RecalculateTotal();
    }

    /// <summary>
    /// Updates the quantity of a consumed stock item row and refetches its outgoing valuation rate
    /// when a warehouse rate resolver is supplied (per ERPNext commit 5f0ca9b071: stock_qty change
    /// triggers get_all_item_warehouse_details so FIFO valuation rates update with quantity).
    /// </summary>
    public void UpdateStockItemQuantity(
        Guid itemId,
        decimal newQty,
        Func<Guid, Guid?, decimal, decimal>? resolveOutgoingValuationRate = null)
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        foreach (var item in _items.Where(i => !i.IsService))
        {
            if (item.Id == itemId || item.ItemId == itemId)
            {
                item.Qty = newQty;
                if (resolveOutgoingValuationRate != null && item.WarehouseId.HasValue && newQty > 0m)
                {
                    item.Rate = resolveOutgoingValuationRate(item.ItemId, item.WarehouseId, newQty);
                }
                item.Amount = item.Qty * item.Rate;
            }
        }

        RecalculateTotal();
    }

    /// <summary>
    /// Reprices all consumed stock item rows together so same-item FIFO rows in the same warehouse
    /// split layer costs accurately per ERPNext PR #69376 (<c>get_all_item_warehouse_details</c>).
    /// The resolver receives <c>(itemId, warehouseId, rowQty, earlierCumulativeQtyInSameBucket)</c>.
    /// </summary>
    public void RepriceStockItems(Func<Guid, Guid?, decimal, decimal, decimal> resolveOutgoingValuationRate)
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (resolveOutgoingValuationRate == null)
            return;

        var cumulativeByBucket = new Dictionary<(Guid ItemId, Guid? WarehouseId), decimal>();
        foreach (var item in _items.Where(i => !i.IsService))
        {
            if (item.WarehouseId.HasValue && item.Qty > 0m)
            {
                var bucket = (item.ItemId, item.WarehouseId);
                var earlierQty = cumulativeByBucket.GetValueOrDefault(bucket, 0m);
                item.Rate = resolveOutgoingValuationRate(item.ItemId, item.WarehouseId, item.Qty, earlierQty);
                cumulativeByBucket[bucket] = earlierQty + item.Qty;
            }
            item.Amount = item.Qty * item.Rate;
        }

        RecalculateTotal();
    }

    /// <summary>
    /// Determines whether an Asset Capitalization stock row takes its valuation rate from the item's
    /// shared FIFO/LIFO queue per ERPNext commit a51dbec27b (<c>AssetCapitalization.is_valued_from_shared_queue</c>):
    /// rows without serial/batch/bundle OR serial-no rows of a non-batch item with
    /// <c>UseSerialNoWiseValuation == false</c>.
    /// </summary>
    public static bool IsValuedFromSharedQueue(
        bool hasSerialNoOnRow,
        bool hasBatchNoOnRow,
        bool hasSerialAndBatchBundleOnRow,
        bool itemHasSerialNo,
        bool itemHasBatchNo,
        bool useSerialNoWiseValuation)
    {
        if (!hasSerialNoOnRow && !hasBatchNoOnRow && !hasSerialAndBatchBundleOnRow)
        {
            return true;
        }

        return itemHasSerialNo && !itemHasBatchNo && !useSerialNoWiseValuation;
    }

    /// <summary>
    /// Splits cumulative shared-queue FIFO rates across grouped <c>(ItemId, WarehouseId)</c> stock rows
    /// (including serial-no rows of items without serial-no-wise valuation) per ERPNext commit a51dbec27b
    /// (<c>split_valuation_rate_for_grouped_stock_items</c>).
    /// The resolver receives <c>(itemId, warehouseId, cumulativeQty)</c> with serial/bundle filters cleared
    /// and returns the average FIFO rate for <c>-cumulativeQty</c>.
    /// </summary>
    public static IReadOnlyList<(decimal ValuationRate, decimal Amount)> SplitGroupedFifoRates(
        IReadOnlyList<AssetCapitalizationGroupedRow> rows,
        Func<Guid, Guid?, decimal, decimal> resolveCumulativeRate,
        int amountPrecision = 2)
    {
        if (rows == null || rows.Count == 0)
        {
            return Array.Empty<(decimal, decimal)>();
        }

        var results = new (decimal ValuationRate, decimal Amount)[rows.Count];
        var groups = new Dictionary<(Guid ItemId, Guid? WarehouseId), List<int>>();

        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.ItemId != Guid.Empty && r.WarehouseId.HasValue && r.StockQty > 0m
                && IsValuedFromSharedQueue(
                    r.HasSerialNoOnRow,
                    r.HasBatchNoOnRow,
                    r.HasSerialAndBatchBundleOnRow,
                    r.ItemHasSerialNo,
                    r.ItemHasBatchNo,
                    r.UseSerialNoWiseValuation))
            {
                var key = (r.ItemId, r.WarehouseId);
                if (!groups.TryGetValue(key, out var list))
                {
                    list = new List<int>();
                    groups[key] = list;
                }
                list.Add(i);
            }
        }

        foreach (var kv in groups)
        {
            var indices = kv.Value;
            if (indices.Count <= 1)
            {
                var idx = indices[0];
                var r = rows[idx];
                var rate = resolveCumulativeRate(r.ItemId, r.WarehouseId, r.StockQty);
                results[idx] = (rate, Math.Round(r.StockQty * rate, amountPrecision, MidpointRounding.AwayFromZero));
                continue;
            }

            decimal cumulativeQty = 0m;
            decimal prevCumulativeValue = 0m;
            foreach (var idx in indices)
            {
                var r = rows[idx];
                cumulativeQty += r.StockQty;
                var cumulativeRate = resolveCumulativeRate(r.ItemId, r.WarehouseId, cumulativeQty);
                var cumulativeValue = cumulativeRate * cumulativeQty;
                var rowRate = (cumulativeValue - prevCumulativeValue) / r.StockQty;
                var rowAmount = Math.Round(r.StockQty * rowRate, amountPrecision, MidpointRounding.AwayFromZero);
                results[idx] = (rowRate, rowAmount);
                prevCumulativeValue = cumulativeValue;
            }
        }

        return results;
    }

    /// <summary>
    /// Removes a consumed stock item row, reprices all remaining stock rows together when a FIFO/valuation
    /// resolver is supplied, and recalculates totals per ERPNext PR #69376 (<c>stock_items_remove</c>).
    /// </summary>
    public bool RemoveStockItem(
        Guid stockItemId,
        Func<Guid, Guid?, decimal, decimal, decimal>? resolveOutgoingValuationRate = null)
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var removed = _items.RemoveAll(i => !i.IsService && (i.Id == stockItemId || i.ItemId == stockItemId)) > 0;
        if (!removed)
            return false;

        if (resolveOutgoingValuationRate != null)
        {
            RepriceStockItems(resolveOutgoingValuationRate);
        }
        else
        {
            RecalculateTotal();
        }

        return true;
    }

    /// <summary>
    /// Removes a consumed service item row and recalculates totals per ERPNext PR #69376 (<c>service_items_remove</c>).
    /// </summary>
    public bool RemoveServiceItem(Guid serviceItemId)
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var removed = _items.RemoveAll(i => i.IsService && (i.Id == serviceItemId || i.ItemId == serviceItemId)) > 0;
        if (removed) RecalculateTotal();
        return removed;
    }

    /// <summary>
    /// Removes a consumed asset row and recalculates totals per ERPNext PR #69376 (<c>asset_items_remove</c>).
    /// </summary>
    public bool RemoveConsumedAsset(Guid consumedAssetId)
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var removed = _consumedAssets.RemoveAll(a => a.Id == consumedAssetId || a.AssetId == consumedAssetId) > 0;
        if (removed) RecalculateTotal();
        return removed;
    }

    public void AddServiceItem(Guid itemId, string itemName, decimal amount, Guid? expenseAccountId = null)
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        _items.Add(new AssetCapitalizationItem(Guid.NewGuid())
        {
            ItemId = itemId, ItemName = itemName,
            Qty = 1, Rate = amount, Amount = amount,
            ExpenseAccountId = expenseAccountId, IsService = true
        });
        RecalculateTotal();
    }

    public void AddConsumedAsset(Guid assetId, string assetName, decimal valueAfterDepreciation)
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        _consumedAssets.Add(new AssetCapitalizationAsset(Guid.NewGuid())
        {
            AssetId = assetId, AssetName = assetName,
            CurrentValue = valueAfterDepreciation
        });
        RecalculateTotal();
    }

    public void ClearItems()
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        _items.Clear();
        _consumedAssets.Clear();
        TotalCapitalizedAmount = 0;
    }

    public void Submit()
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = AssetCapitalizationStatus.Submitted;
    }

    public void Cancel()
    {
        if (Status != AssetCapitalizationStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = AssetCapitalizationStatus.Cancelled;
    }

    private void RecalculateTotal()
    {
        TotalCapitalizedAmount = 0;
        foreach (var item in _items.Where(i => !i.IsService)) TotalCapitalizedAmount += item.Amount;
        foreach (var item in _items.Where(i => i.IsService)) TotalCapitalizedAmount += item.Amount;
        foreach (var asset in _consumedAssets) TotalCapitalizedAmount += asset.CurrentValue;
    }

    /// <summary>
    /// Determines whether an Asset Capitalization stock row takes its valuation rate from the
    /// item's shared FIFO/LIFO queue per ERPNext PR #71634 (<c>is_valued_from_shared_queue</c>):
    /// rows without serial/batch/bundle, and serial-only rows when serial-no-wise valuation is disabled.
    /// </summary>
    public static bool IsValuedFromSharedQueue(
        bool hasSerialNo,
        bool hasBatchNo,
        bool useSerialNoWiseValuation,
        string? serialNo = null,
        string? batchNo = null,
        Guid? serialAndBatchBundleId = null)
    {
        var hasTrackingSelection = !string.IsNullOrWhiteSpace(serialNo)
            || !string.IsNullOrWhiteSpace(batchNo)
            || serialAndBatchBundleId.HasValue;
        if (!hasTrackingSelection)
            return true;

        return hasSerialNo && !hasBatchNo && !useSerialNoWiseValuation;
    }
}

public class AssetCapitalizationItem : Volo.Abp.Domain.Entities.Entity<Guid>
{
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? ExpenseAccountId { get; set; }
    /// <summary>Discriminator: false = consumed stock item, true = consumed service/expense item.</summary>
    public bool IsService { get; set; }

    protected AssetCapitalizationItem() { }

    public AssetCapitalizationItem(Guid id) : base(id) { }
}

public class AssetCapitalizationAsset : Volo.Abp.Domain.Entities.Entity<Guid>
{
    public Guid AssetId { get; set; }
    public string AssetName { get; set; } = null!;
    public decimal CurrentValue { get; set; }

    protected AssetCapitalizationAsset() { }

    public AssetCapitalizationAsset(Guid id) : base(id) { }
}

public readonly record struct AssetCapitalizationGroupedRow(
    Guid ItemId,
    Guid? WarehouseId,
    decimal StockQty,
    bool HasSerialNoOnRow,
    bool HasBatchNoOnRow,
    bool HasSerialAndBatchBundleOnRow,
    bool ItemHasSerialNo,
    bool ItemHasBatchNo,
    bool UseSerialNoWiseValuation);
