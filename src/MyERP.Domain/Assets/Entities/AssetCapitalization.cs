using System;
using System.Collections.Generic;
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
    private readonly List<AssetCapitalizationItem> _stockItems = new();
    public IReadOnlyList<AssetCapitalizationItem> StockItems => _stockItems.AsReadOnly();

    /// <summary>
    /// Consumed service/expense items (reduces expense, adds to asset value).
    /// </summary>
    private readonly List<AssetCapitalizationItem> _serviceItems = new();
    public IReadOnlyList<AssetCapitalizationItem> ServiceItems => _serviceItems.AsReadOnly();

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

        _stockItems.Add(new AssetCapitalizationItem(Guid.NewGuid())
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

        foreach (var item in _stockItems)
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
        foreach (var item in _stockItems)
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
    /// Removes a consumed stock item row, reprices all remaining stock rows together when a FIFO/valuation
    /// resolver is supplied, and recalculates totals per ERPNext PR #69376 (<c>stock_items_remove</c>).
    /// </summary>
    public bool RemoveStockItem(
        Guid stockItemId,
        Func<Guid, Guid?, decimal, decimal, decimal>? resolveOutgoingValuationRate = null)
    {
        if (Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var removed = _stockItems.RemoveAll(i => i.Id == stockItemId || i.ItemId == stockItemId) > 0;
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

        var removed = _serviceItems.RemoveAll(i => i.Id == serviceItemId || i.ItemId == serviceItemId) > 0;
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

        _serviceItems.Add(new AssetCapitalizationItem(Guid.NewGuid())
        {
            ItemId = itemId, ItemName = itemName,
            Qty = 1, Rate = amount, Amount = amount,
            ExpenseAccountId = expenseAccountId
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

        _stockItems.Clear();
        _serviceItems.Clear();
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
        foreach (var item in _stockItems) TotalCapitalizedAmount += item.Amount;
        foreach (var item in _serviceItems) TotalCapitalizedAmount += item.Amount;
        foreach (var asset in _consumedAssets) TotalCapitalizedAmount += asset.CurrentValue;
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
