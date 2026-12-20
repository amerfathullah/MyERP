using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Inventory.Entities;

/// <summary>
/// Stock Reconciliation — adjusts physical stock quantities and valuations to match actual counts.
/// Creates SLEs with absolute qty (not delta). Standard Cost items require identical rates.
/// Maps to ERPNext stock/doctype/stock_reconciliation.
/// </summary>
public class StockReconciliation : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string? ReconciliationNumber { get; set; }
    public DateTime PostingDate { get; set; }
    public string? Purpose { get; set; }
    public string? Notes { get; set; }

    /// <summary>Expense account for valuation difference GL posting.</summary>
    public Guid? ExpenseAccountId { get; set; }
    public Guid? CostCenterId { get; set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;
    public decimal DifferenceAmount { get; private set; }

    private readonly List<StockReconciliationItem> _items = new();
    public IReadOnlyList<StockReconciliationItem> Items => _items.AsReadOnly();

    protected StockReconciliation() { }

    public StockReconciliation(Guid id, Guid companyId, DateTime postingDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        PostingDate = postingDate;
        TenantId = tenantId;
    }

    public void AddItem(Guid itemId, Guid warehouseId, decimal newQuantity, decimal newValuationRate,
        decimal currentQuantity = 0, decimal currentValuationRate = 0, string? stockUom = null,
        Guid? serialAndBatchBundleId = null, Guid? currentSerialAndBatchBundleId = null,
        bool allowZeroValuationRate = false)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var item = new StockReconciliationItem(Guid.NewGuid(), Id, itemId, warehouseId,
            newQuantity, newValuationRate, currentQuantity, currentValuationRate, stockUom,
            serialAndBatchBundleId, currentSerialAndBatchBundleId, allowZeroValuationRate);
        _items.Add(item);
        RecalculateDifference();
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!_items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        RecalculateDifference();
        Status = DocumentStatus.Submitted;
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
    }

    private void RecalculateDifference()
    {
        DifferenceAmount = _items.Sum(i => i.DifferenceAmount);
    }

    /// <summary>
    /// Converts a buying Item Price rate to the item's Stock UOM for Stock Reconciliation valuation
    /// per ERPNext PR #67443 (<c>stock_reconciliation.py</c>):
    /// divides <paramref name="priceListRate"/> by <paramref name="priceUomConversionFactor"/> when positive,
    /// keeping the result UNROUNDED so sub-cent unit rates (e.g. 1 per Box of 1,000 Nos = 0.001) are not
    /// rounded down to zero.
    /// </summary>
    public static decimal ConvertBuyingItemPriceToStockUomRate(
        decimal priceListRate,
        decimal? priceUomConversionFactor)
    {
        if (priceUomConversionFactor.HasValue && priceUomConversionFactor.Value > 0m)
            return priceListRate / priceUomConversionFactor.Value;

        return priceListRate;
    }

    /// <summary>
    /// Resolves the valuation rate for a Stock Reconciliation row with a selected Serial and Batch Bundle
    /// per ERPNext PR #67699 (<c>stock_reconciliation.py</c>):
    /// keeps an explicit <c>0</c> valuation rate ONLY when <paramref name="allowZeroValuationRate"/> is true;
    /// otherwise when <paramref name="valuationRate"/> is unset or <c>0</c>, falls back to
    /// <paramref name="currentValuationRate"/>.
    /// </summary>
    public static decimal ResolveSelectedBundleValuationRate(
        decimal? valuationRate,
        decimal currentValuationRate,
        bool allowZeroValuationRate)
    {
        var keepZeroRate = valuationRate.HasValue && valuationRate.Value == 0m && allowZeroValuationRate;
        if ((!valuationRate.HasValue || valuationRate.Value == 0m) && !keepZeroRate)
        {
            return currentValuationRate;
        }

        return valuationRate!.Value;
    }

    /// <summary>
    /// Refreshes a Stock Reconciliation row's book qty and valuation rate when posting date/time changes
    /// per ERPNext PR #67442 (<c>stock_reconciliation.js: set_valuation_rate_and_qty</c>):
    /// - When <paramref name="keepCountedValues"/> is true, any field the user edited away from the prior
    ///   book value (compared at precision) is preserved, while untouched fields follow the new book value.
    /// - In scan mode, counted qty is preserved and <c>ResetSerialNo</c> is false; <c>ResetSerialNo</c> is
    ///   also false whenever counted qty was kept (<c>keepQty</c>).
    /// </summary>
    public static StockReconciliationPostingTimeRefreshResult ResolveReconciliationRowOnPostingTimeRefresh(
        decimal currentRowQty,
        decimal previousBookQty,
        decimal currentRowRate,
        decimal previousBookRate,
        decimal newBookQty,
        decimal newBookRate,
        bool isScanMode,
        bool keepCountedValues,
        bool isStockReconciliationPurpose = true,
        int qtyPrecision = 4,
        int ratePrecision = 4)
    {
        var qtyChanged = Math.Round(currentRowQty, qtyPrecision, MidpointRounding.AwayFromZero)
            != Math.Round(previousBookQty, qtyPrecision, MidpointRounding.AwayFromZero);
        var rateChanged = Math.Round(currentRowRate, ratePrecision, MidpointRounding.AwayFromZero)
            != Math.Round(previousBookRate, ratePrecision, MidpointRounding.AwayFromZero);

        var keepQty = isScanMode || (keepCountedValues && qtyChanged);
        var keepRate = keepCountedValues && rateChanged;

        var resolvedQty = keepQty ? currentRowQty : newBookQty;
        var resolvedRate = keepRate ? currentRowRate : newBookRate;
        var currentAmount = newBookRate * newBookQty;
        var amount = resolvedQty * resolvedRate;
        var resetSerialNo = isStockReconciliationPurpose && !isScanMode && !keepQty;

        return new StockReconciliationPostingTimeRefreshResult(
            Qty: resolvedQty,
            ValuationRate: resolvedRate,
            CurrentQty: newBookQty,
            CurrentValuationRate: newBookRate,
            CurrentAmount: currentAmount,
            Amount: amount,
            ResetSerialNo: resetSerialNo);
    }

    /// <summary>
    /// Filters Stock Ledger Entries that block an Opening Stock Reconciliation
    /// (ERPNext PR #71498: <c>StockReconciliation.get_existing_ledger_entries</c>).
    /// Excludes cancelled SLEs, SLEs belonging to the current reconciliation, future SLEs,
    /// and prior dimension-less Opening Stock Reconciliation SLEs so a second opening entry can proceed.
    /// </summary>
    public static IReadOnlyList<OpeningLedgerEntryCandidate> FilterBlockingExistingLedgerEntries(
        IEnumerable<OpeningLedgerEntryCandidate> entries,
        Guid currentReconciliationId,
        DateTime postingDateTime)
    {
        if (entries == null)
            return Array.Empty<OpeningLedgerEntryCandidate>();

        return entries
            .Where(e => !e.IsCancelled
                && e.VoucherId != currentReconciliationId
                && e.PostingDateTime <= postingDateTime
                && (!e.IsOpeningStockReconciliation || e.HasInventoryDimension))
            .ToList();
    }

    /// <summary>
    /// Computes precision-rounded <c>quantity_difference</c> and <c>amount_difference</c> on Stock
    /// Reconciliation and Valuation Adjustment rows per ERPNext PR #67694
    /// (<c>stock_reconciliation.py</c> &amp; <c>valuation_adjustment.py</c>).
    /// </summary>
    public static (decimal QuantityDifference, decimal AmountDifference) CalculateRoundedReconciliationDifferences(
        decimal qty,
        decimal currentQty,
        decimal amount,
        decimal currentAmount,
        int qtyPrecision = 4,
        int amountPrecision = 2)
    {
        return (
            Math.Round(qty - currentQty, qtyPrecision, MidpointRounding.AwayFromZero),
            Math.Round(amount - currentAmount, amountPrecision, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Returns <c>true</c> when a Stock Reconciliation row targets only specific selected serial/batch numbers
    /// (a <c>SerialAndBatchBundle</c> is present and <c>ReconcileAllSerialBatch</c> is <c>false</c>)
    /// per ERPNext commits 0a1ef04d18, 784d4d50ea, and 3da8042164.
    /// </summary>
    public static bool IsSpecificSerialBatchCount(
        Guid? serialAndBatchBundleId,
        bool reconcileAllSerialBatch)
    {
        return serialAndBatchBundleId.HasValue
            && serialAndBatchBundleId.Value != Guid.Empty
            && !reconcileAllSerialBatch;
    }

    /// <summary>
    /// Determines whether a Stock Reconciliation ledger entry should be posted as a full warehouse balance
    /// snapshot (<c>qty_after_transaction</c>) rather than a stock movement per ERPNext commit 0a1ef04d18
    /// (<c>update_entries_after.is_stock_reconciliation_balance</c>).
    /// Items without serial-no-wise valuation (<paramref name="skipSerialBatchValuation"/>) still post
    /// specific serial/batch counts as movements so they do not overwrite the whole warehouse balance.
    /// </summary>
    public static bool ShouldPostAsBalanceSnapshot(
        bool hasBatchNo,
        Guid? batchId,
        Guid? serialNoId,
        bool hasInventoryDimensions,
        bool hasSerialNo,
        bool skipSerialBatchValuation,
        Guid? serialAndBatchBundleId,
        bool reconcileAllSerialBatch)
    {
        if (hasBatchNo
            || (batchId.HasValue && batchId.Value != Guid.Empty)
            || (serialNoId.HasValue && serialNoId.Value != Guid.Empty)
            || hasInventoryDimensions)
        {
            return false;
        }

        if (!hasSerialNo)
        {
            return true;
        }

        return skipSerialBatchValuation
            && !IsSpecificSerialBatchCount(serialAndBatchBundleId, reconcileAllSerialBatch);
    }

    /// <summary>
    /// Resolves <c>(CurrentQty, CurrentValuationRate)</c> for a Stock Reconciliation row when no selected
    /// serial or batch is currently in stock per ERPNext commit 784d4d50ea (<c>stock_reconciliation.py</c>):
    /// specific serial/batch counts return <c>(0, 0)</c> instead of falling back to the warehouse's previous SLE.
    /// </summary>
    public static (decimal CurrentQty, decimal CurrentValuationRate) ResolveSpecificSerialBatchCurrentStock(
        Guid? serialAndBatchBundleId,
        bool reconcileAllSerialBatch,
        bool hasMatchingInStockSle,
        decimal previousSleQty,
        decimal previousSleRate)
    {
        if (IsSpecificSerialBatchCount(serialAndBatchBundleId, reconcileAllSerialBatch) && !hasMatchingInStockSle)
        {
            return (0m, 0m);
        }

        return (previousSleQty, previousSleRate);
    }

    /// <summary>
    /// Resolves the incoming lot valuation rate during Stock Valuation Comparison replay
    /// per ERPNext commit 3da8042164 (<c>expected_valuation.py</c>):
    /// for pooled items replaying a Stock Reconciliation movement, uses the reconciliation row's
    /// counted valuation rate when present instead of the SLE incoming rate.
    /// </summary>
    public static decimal ResolveExpectedValuationIncomingRate(
        bool valuesEverythingInPool,
        bool isStockReconciliation,
        decimal sleIncomingRate,
        decimal? reconciledRowValuationRate)
    {
        if (valuesEverythingInPool && isStockReconciliation && reconciledRowValuationRate.HasValue)
        {
            return reconciledRowValuationRate.Value;
        }

        return sleIncomingRate;
    }
}

public sealed record OpeningLedgerEntryCandidate(
    Guid ItemId,
    Guid WarehouseId,
    Guid VoucherId,
    DateTime PostingDateTime,
    bool IsCancelled,
    bool IsOpeningStockReconciliation,
    bool HasInventoryDimension = false);

public readonly record struct StockReconciliationPostingTimeRefreshResult(
    decimal Qty,
    decimal ValuationRate,
    decimal CurrentQty,
    decimal CurrentValuationRate,
    decimal CurrentAmount,
    decimal Amount,
    bool ResetSerialNo);
