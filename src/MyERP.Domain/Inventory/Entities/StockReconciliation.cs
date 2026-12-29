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

    /// <summary>
    /// Refreshes an item row's book balance from the live Stock Ledger before submitting
    /// (per ERPNext stock_reconciliation.py), keeping quantity and value differences accurate.
    /// </summary>
    public void SyncItemBookBalance(StockReconciliationItem item, decimal currentQuantity, decimal currentValuationRate)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        item.SyncBookBalance(currentQuantity, currentValuationRate);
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

    /// <summary>
    /// Removes unchanged rows (including empty standard-cost rows with no prior SLE whose rate is blank,
    /// zero, or equal to the item's standard cost per ERPNext commit cdd52d51e7) and ONLY THEN validates
    /// that remaining serialized/batched rows have a Serial and Batch Bundle (unless using legacy fields or
    /// reconciling all serial/batch) per ERPNext commit f1be2f124b.
    /// </summary>
    public static IReadOnlyList<StockReconciliationRowValidationInput> FilterUnchangedAndValidateSerialBatchBundles(
        IReadOnlyList<StockReconciliationRowValidationInput> rows,
        int qtyPrecision = 4,
        int ratePrecision = 2)
    {
        var kept = new List<StockReconciliationRowValidationInput>();

        foreach (var row in rows ?? Array.Empty<StockReconciliationRowValidationInput>())
        {
            var qty = Math.Round(row.Qty, qtyPrecision, MidpointRounding.AwayFromZero);
            var bookQty = Math.Round(row.BookQty, qtyPrecision, MidpointRounding.AwayFromZero);
            var isEmptyNoStock = qty == 0m && bookQty == 0m && Math.Abs(row.StrandedStockValue) == 0m;

            bool isUnchanged;
            if (isEmptyNoStock)
            {
                var expectedRate = row.HasBatchNo
                    ? 0m
                    : Math.Round(row.BookValuationRate, ratePrecision, MidpointRounding.AwayFromZero);
                var rowRateRounded = row.ValuationRate.HasValue
                    ? Math.Round(row.ValuationRate.Value, ratePrecision, MidpointRounding.AwayFromZero)
                    : (decimal?)null;

                var matchesStandardCost = !row.HasBatchNo
                    && !row.HasPreviousSle
                    && row.IsStandardCostItem
                    && row.StandardCostRate.HasValue
                    && rowRateRounded.HasValue
                    && rowRateRounded.Value == Math.Round(row.StandardCostRate.Value, ratePrecision, MidpointRounding.AwayFromZero);

                isUnchanged = !rowRateRounded.HasValue
                    || rowRateRounded.Value == expectedRate
                    || (rowRateRounded.Value == 0m && !row.HasPreviousSle && row.IsStandardCostItem)
                    || matchesStandardCost;
            }
            else
            {
                var bookRateRounded = Math.Round(row.BookValuationRate, ratePrecision, MidpointRounding.AwayFromZero);
                var rowRateRounded = row.ValuationRate.HasValue
                    ? Math.Round(row.ValuationRate.Value, ratePrecision, MidpointRounding.AwayFromZero)
                    : bookRateRounded;
                isUnchanged = qty == bookQty && rowRateRounded == bookRateRounded;
            }

            if (!isUnchanged)
            {
                kept.Add(row);
            }
        }

        if (kept.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "None of the items have any change in quantity or value.");
        }

        for (int i = 0; i < kept.Count; i++)
        {
            var row = kept[i];
            if (row.UseSerialBatchFields
                || row.ReconcileAllSerialBatch
                || (row.SerialAndBatchBundleId.HasValue && row.SerialAndBatchBundleId.Value != Guid.Empty))
            {
                continue;
            }

            if (row.HasSerialNo || row.HasBatchNo)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("row", i + 1)
                    .WithData("itemCode", row.ItemCode)
                    .WithData("detail", $"Row #{i + 1}: Please add Serial and Batch Bundle for Item {row.ItemCode}.");
            }
        }

        return kept;
    }

    /// <summary>
    /// Keeps serial/batch mode and empty-batch valuation rate consistent on fetched Stock Reconciliation items
    /// per ERPNext PR #72111 (<c>stock_reconciliation.py</c> &amp; <c>stock_reconciliation.js</c>):
    /// - Forces <c>UseSerialBatchFields = true</c> whenever a fetched row carries a <paramref name="batchNo"/>
    ///   or <paramref name="serialNo"/>, otherwise falls back to <paramref name="userDefaultUseSerialBatchFields"/>.
    /// - Zeroes <c>ValuationRate</c> when <paramref name="qty"/> is 0 and <paramref name="hasBatchNo"/> is true.
    /// </summary>
    public static (bool UseSerialBatchFields, decimal ValuationRate) ResolveFetchedRowSerialBatchMode(
        string? batchNo,
        string? serialNo,
        decimal qty,
        decimal valuationRate,
        bool hasBatchNo,
        bool userDefaultUseSerialBatchFields = false)
    {
        var useSerialBatchFields = !string.IsNullOrWhiteSpace(batchNo)
            || !string.IsNullOrWhiteSpace(serialNo)
            || userDefaultUseSerialBatchFields;

        var normalizedRate = qty == 0m && hasBatchNo ? 0m : valuationRate;
        return (useSerialBatchFields, normalizedRate);
    }

    /// <summary>
    /// Returns true when a Stock Reconciliation row counts only its selected serial/batch numbers
    /// (not the whole warehouse) per ERPNext PR #72211
    /// (<c>stock_ledger.py: is_specific_serial_batch_count</c>).
    /// </summary>
    public static bool IsSpecificSerialBatchSelectionCount(
        Guid? serialAndBatchBundleId,
        bool reconcileAllSerialBatch)
    {
        return serialAndBatchBundleId.HasValue
            && serialAndBatchBundleId.Value != Guid.Empty
            && !reconcileAllSerialBatch;
    }

    /// <summary>
    /// Zeroes current quantity and valuation rate when a specific serial/batch selection row has
    /// none of its selected serial/batch numbers currently in stock per ERPNext PR #72211
    /// (<c>stock_reconciliation.py</c>, commit <c>784d4d50ea</c>).
    /// </summary>
    public static (decimal CurrentQty, decimal CurrentValuationRate) ResolveSpecificSelectionOutOfStockCurrentState(
        Guid? serialAndBatchBundleId,
        bool reconcileAllSerialBatch,
        bool anySelectedInStock,
        decimal fallbackCurrentQty,
        decimal fallbackCurrentValuationRate)
    {
        if (IsSpecificSerialBatchSelectionCount(serialAndBatchBundleId, reconcileAllSerialBatch) && !anySelectedInStock)
        {
            return (0m, 0m);
        }

        return (fallbackCurrentQty, fallbackCurrentValuationRate);
    }

    /// <summary>
    /// Determines whether a Stock Reconciliation ledger entry resets the entire warehouse balance
    /// (true) vs posts/replays as a stock movement (false) per ERPNext PR #72211
    /// (<c>stock_ledger.py</c> &amp; <c>expected_valuation.py</c>):
    /// even when <paramref name="skipSerialBatchValuation"/> is enabled, a specific serial/batch
    /// selection row without <paramref name="reconcileAllSerialBatch"/> posts as a movement rather
    /// than overwriting the whole warehouse balance.
    /// </summary>
    public static bool ShouldTreatReconciliationAsFullBalanceReset(
        bool hasBatchNo,
        bool hasLegacyBatchOrSerial,
        bool hasInventoryDimensions,
        bool hasSerialNo,
        bool skipSerialBatchValuation,
        Guid? serialAndBatchBundleId,
        bool reconcileAllSerialBatch)
    {
        if (hasBatchNo || hasLegacyBatchOrSerial || hasInventoryDimensions)
        {
            return false;
        }

        if (!hasSerialNo)
        {
            return true;
        }

        return skipSerialBatchValuation && !IsSpecificSerialBatchSelectionCount(serialAndBatchBundleId, reconcileAllSerialBatch);
    }

    /// <summary>
    /// Computes the reserved stock quantity that must remain in the warehouse when validating negative
    /// stock for an SLE per ERPNext PR #65408 (<c>stock_ledger.py: get_reserved_stock_to_keep</c>):
    /// a serial/batch Stock Reconciliation takes out current qty and immediately puts <paramref name="reconciliationCountedQty"/>
    /// back, so only <c>max(reservedStock - countedQty, 0)</c> needs to remain during the outward leg.
    /// </summary>
    public static decimal GetReservedStockToKeepDuringSle(
        decimal reservedStock,
        string? voucherType,
        decimal actualQty,
        decimal reconciliationCountedQty)
    {
        if (reservedStock <= 0m || actualQty >= 0m)
        {
            return reservedStock;
        }

        var normalized = voucherType?.Replace(" ", string.Empty, StringComparison.Ordinal).Trim() ?? string.Empty;
        if (!normalized.Equals("StockReconciliation", StringComparison.OrdinalIgnoreCase))
        {
            return reservedStock;
        }

        return Math.Max(reservedStock - reconciliationCountedQty, 0m);
    }

    /// <summary>
    /// Blocks manual selection of the <c>Adjustment Entry</c> purpose on a Stock Reconciliation
    /// per ERPNext PR #62675 (<c>valuation_adjustment.py: validate_made_from_report</c>):
    /// <c>Adjustment Entry</c> is only permitted when created by the system from the Stock Valuation Comparison report.
    /// </summary>
    public static void ValidateAdjustmentEntryMadeFromReport(
        string? purpose,
        bool isMadeFromValuationComparison)
    {
        var normalized = (purpose ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        if (!normalized.Equals("AdjustmentEntry", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!isMadeFromValuationComparison)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail",
                    "Adjustment Entry can only be used by the system from the Stock Valuation Comparison report. Users can only select the purpose Opening Stock to add opening stock, or Stock Reconciliation to update stock quantity or valuation rate.");
        }
    }

    /// <summary>
    /// Rounds a positive Stock Reconciliation row quantity to field precision while leaving blank
    /// (<c>null</c>) blank and leaving negative quantities unrounded so validation rejects negative
    /// values (including tiny negatives like <c>-0.00001</c> that would otherwise round to zero)
    /// per ERPNext PR #72324 (<c>stock_reconciliation.py: round_row_qty</c>).
    /// </summary>
    public static decimal? RoundReconciliationRowQty(decimal? qty, int qtyPrecision = 4)
    {
        if (!qty.HasValue)
        {
            return null;
        }

        if (qty.Value > 0m)
        {
            return Math.Round(qty.Value, qtyPrecision, MidpointRounding.AwayFromZero);
        }

        return qty.Value;
    }

    /// <summary>
    /// Computes the quantity shift applied to subsequent SLEs when submitting or cancelling a
    /// Stock Reconciliation entry per ERPNext PR #72280 (<c>stock_ledger.py: get_stock_reco_qty_shift</c>):
    /// - A Serial and Batch Bundle reconciliation entry moves stock in/out as a movement on BOTH submit
    ///   and cancel, so its shift is ALWAYS <paramref name="actualQty"/> (never <paramref name="previousQtyAfterTransaction"/>).
    /// - An Adjustment Entry on submit returns <paramref name="actualQty"/>.
    /// - Cancelling a balance-reset entry shifts by <c>qtyAfterTransaction - previousQtyAfterTransaction</c>
    ///   (or <paramref name="actualQty"/> when no prior balance was recorded).
    /// - Submitting a balance-reset entry shifts by <c>qtyAfterTransaction - previousLedgerBalance</c>.
    /// </summary>
    public static decimal CalculateStockReconciliationQtyShift(
        bool hasSerialAndBatchBundle,
        bool isAdjustmentEntry,
        bool isCancelled,
        decimal actualQty,
        decimal qtyAfterTransaction,
        decimal? previousQtyAfterTransaction,
        decimal previousLedgerBalance = 0m)
    {
        if (hasSerialAndBatchBundle)
        {
            return actualQty;
        }

        if (isAdjustmentEntry && !isCancelled)
        {
            return actualQty;
        }

        if (isCancelled)
        {
            return previousQtyAfterTransaction.HasValue
                ? qtyAfterTransaction - previousQtyAfterTransaction.Value
                : actualQty;
        }

        return qtyAfterTransaction - previousLedgerBalance;
    }
}

public readonly record struct StockReconciliationRowValidationInput(
    string ItemCode,
    decimal Qty,
    decimal? ValuationRate,
    decimal BookQty,
    decimal BookValuationRate,
    bool HasPreviousSle,
    decimal StrandedStockValue,
    bool HasSerialNo,
    bool HasBatchNo,
    bool IsStandardCostItem,
    decimal? StandardCostRate,
    bool UseSerialBatchFields,
    bool ReconcileAllSerialBatch,
    Guid? SerialAndBatchBundleId);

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
