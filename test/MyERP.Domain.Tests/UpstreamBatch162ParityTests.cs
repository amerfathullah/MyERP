using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 162):
/// - PR #67440 (stock/stock_ledger.py): stop moving-average outflow at a set rate from making stock value negative
/// - PR #67696 (purchase_invoice/mapper.py &amp; billed_items_to_be_received.py): convert debit notes in another UOM to invoice row UOM
/// - PR #67698 (expected_valuation.py &amp; valuation_adjustment.py): keep reconciliation/adjustment rates unrounded and round carried value per row
/// - PR #67694 (stock_reconciliation.py &amp; valuation_adjustment.py): round quantity_difference and amount_difference to precision
/// </summary>
public class UpstreamBatch162ParityTests
{
    #region PR #67440 — Moving average outflow at set rate clamps stock value at zero

    [Fact]
    public void CalculateMovingAverageOutflowAtSetRate_ClampsNegativeStockValueToZero()
    {
        // Remaining stock: 2 units worth 100 (avg 50). Returning 1 unit at set rate 120 would yield 100 - 120 = -20.
        // Clamped to 0 so remaining 1 unit carries valuation_rate = 0, never -20.
        var (rate, qty, value) = StockValuationService.CalculateMovingAverageOutflowAtSetRate(
            previousStockQty: 2m,
            previousStockValue: 100m,
            actualQty: -1m,
            outgoingRate: 120m);

        qty.ShouldBe(1m);
        value.ShouldBe(0m);
        rate.ShouldBe(0m);

        // Normal return at rate 40 leaves 1 unit worth 60 -> rate 60
        var normal = StockValuationService.CalculateMovingAverageOutflowAtSetRate(
            previousStockQty: 2m,
            previousStockValue: 100m,
            actualQty: -1m,
            outgoingRate: 40m);
        normal.NewStockQty.ShouldBe(1m);
        normal.NewStockValue.ShouldBe(60m);
        normal.ValuationRate.ShouldBe(60m);
    }

    #endregion

    #region PR #67696 — Purchase Invoice debit notes in another UOM converted to invoice row UOM

    [Fact]
    public void CalculateDebitNoteReturnedQtyInInvoiceUom_ConvertsCrossUomDebitNotes()
    {
        // Original PI row: 5 Boxes (CF = 12 Nos/Box).
        // Debit note 1 (billing-only): -6 Nos (CF = 1) -> 0.5 Box
        // Debit note 2 (update_stock): -12 Nos (CF = 1) -> 1.0 Box
        var summary = PurchaseInvoiceManager.CalculateDebitNoteReturnedQtyInInvoiceUom(
            originalInvoiceRowConversionFactor: 12m,
            debitNoteRows: new[]
            {
                new PurchaseInvoiceDebitNoteRow(Qty: -6m, ReceivedQty: -6m, ConversionFactor: 1m, UpdateStock: false),
                new PurchaseInvoiceDebitNoteRow(Qty: -12m, ReceivedQty: -12m, ConversionFactor: 1m, UpdateStock: true),
                // Draft debit note ignored
                new PurchaseInvoiceDebitNoteRow(Qty: -12m, ReceivedQty: -12m, ConversionFactor: 1m, UpdateStock: false, IsSubmitted: false),
            },
            pendingQtyBeforeDebitNotes: 5m);

        summary.ReturnedQtyInInvoiceUom.ShouldBe(1.5m);
        summary.BillingOnlyQtyInInvoiceUom.ShouldBe(0.5m);
        summary.StockReturnedQtyInInvoiceUom.ShouldBe(1.0m);
        summary.MappedPurchaseReceiptQty.ShouldBe(3.5m);
    }

    #endregion

    #region PR #67698 — Keep adjustment/reconciliation rates unrounded while rounding carried value

    [Fact]
    public void AccumulateAdjustmentCarriedValue_PreservesUnroundedRateAndRoundsPerRow()
    {
        // Two rows each with unrounded rate 10/3 (3.333333...):
        // Qty 1 @ 3.333333 = 3.33, Qty 2 @ 3.333333 = 6.67 -> carried = 10.00 (not 3.33*1 + 3.33*2 = 9.99)
        var unroundedRate = 10m / 3m;
        var carried = StockValuationService.AccumulateAdjustmentCarriedValue(
            new[] { (1m, unroundedRate), (2m, unroundedRate) },
            isStandardCost: false,
            currencyPrecision: 2);

        carried.ShouldBe(10.00m);

        var stdCarried = StockValuationService.AccumulateAdjustmentCarriedValue(
            new[] { (1m, unroundedRate), (2m, unroundedRate) },
            isStandardCost: true,
            currencyPrecision: 2);
        stdCarried.ShouldBe(10.00m);
    }

    #endregion

    #region PR #67694 — Round Stock Reconciliation quantity and amount differences

    [Fact]
    public void CalculateRoundedReconciliationDifferences_RoundsQtyAndAmountToPrecision()
    {
        var (qtyDiff, amtDiff) = StockReconciliation.CalculateRoundedReconciliationDifferences(
            qty: 1.33336m,
            currentQty: 1.00001m,
            amount: 100.556m,
            currentAmount: 50.111m,
            qtyPrecision: 4,
            amountPrecision: 2);

        qtyDiff.ShouldBe(0.3334m);
        amtDiff.ShouldBe(50.45m);
    }

    #endregion
}
