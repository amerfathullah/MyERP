using System;
using MyERP.Accounting.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.DomainServices;
using MyERP.Sales.DomainServices;
using MyERP.Tax.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 286 upstream ERPNext fixes:
/// - PR #60788 (sales_order_analysis.py): zero delay on closed orders/rows and exclude credit notes unless update_billed_amount_in_sales_order is set
/// - PR #60835 (batch_item_expiry_status.py): filter active batches by expiry_date within [from, to], default to_date = today + 30
/// - PR #60833 (available_batch_report.py): avoid pre-filtering batch.batch_qty &gt; 0 on today's report date
/// - PR #60039 (deferred_revenue_and_expense.py): forecast deferred items from day one including single-day services without divide-by-zero
/// - PR #60714 (subcontracting_receipt/mapper.py): keep Purchase Order currency when creating Purchase Receipt from Subcontracting Receipt
/// - PR #60838 (delayed_order_report.py): skip return/zero rows and pick latest delivery posting date per Sales Order
/// - PR #60041 (calculated_discount_mismatch.json): use Sales Invoice reference doctype so accounts roles can run the report
/// </summary>
public class UpstreamBatch286ParityTests
{
    #region PR #60788 — Sales Order Analysis Closed Delay & Credit Note Billed Qty

    [Fact]
    public void SalesOrder_OrderAnalysis_ExcludesNonUpdatingCreditNotesAndZeroesClosedDelay_PR60788()
    {
        SalesOrderManager.ShouldCountInvoiceRowAsBilledInOrderAnalysis(isReturn: false, updateBilledAmountInSalesOrder: false).ShouldBeTrue();
        SalesOrderManager.ShouldCountInvoiceRowAsBilledInOrderAnalysis(isReturn: true, updateBilledAmountInSalesOrder: false).ShouldBeFalse();
        SalesOrderManager.ShouldCountInvoiceRowAsBilledInOrderAnalysis(isReturn: true, updateBilledAmountInSalesOrder: true).ShouldBeTrue();

        var delivery = new DateTime(2026, 10, 1);
        var today = new DateTime(2026, 10, 10);

        SalesOrderManager.CalculateSalesOrderAnalysisDelayDays("To Deliver and Bill", rowIsClosed: false, delivery, today).ShouldBe(9);
        SalesOrderManager.CalculateSalesOrderAnalysisDelayDays("To Deliver and Bill", rowIsClosed: true, delivery, today).ShouldBe(0);
        SalesOrderManager.CalculateSalesOrderAnalysisDelayDays("Closed", rowIsClosed: false, delivery, today).ShouldBe(0);
        SalesOrderManager.CalculateSalesOrderAnalysisDelayDays("Completed", rowIsClosed: false, delivery, today).ShouldBe(0);
    }

    #endregion

    #region PRs #60835 & #60833 — Batch Expiry Window & Available Batch Cutoff

    [Fact]
    public void SerialBatch_FiltersByExpiryDateWindowAndSkipsPositiveBatchQtyShortcut_PR60835_PR60833()
    {
        var today = new DateTime(2026, 10, 17);
        SerialBatchBundleValidationService.GetDefaultBatchExpiryReportToDate(today)
            .ShouldBe(new DateTime(2026, 11, 16));

        var batches = new (string BatchNo, bool IsDisabled, decimal BatchQty, DateTime? ExpiryDate, DateTime CreationTime)[]
        {
            // Created last year, expires in window -> MUST be included!
            ("B-SOON", false, 5m, new DateTime(2026, 10, 25), new DateTime(2025, 1, 1)),
            // Created today, expires earlier -> sorted before B-SOON
            ("B-EARLIER", false, 2m, new DateTime(2026, 10, 20), today),
            // Disabled or zero qty or outside window -> excluded
            ("B-DISABLED", true, 5m, new DateTime(2026, 10, 22), today),
            ("B-EMPTY", false, 0m, new DateTime(2026, 10, 22), today),
            ("B-LATE", false, 5m, new DateTime(2026, 12, 1), today),
        };

        var filtered = SerialBatchBundleValidationService.FilterBatchesByExpiryWindow(
            batches, fromDate: today, toDate: today.AddDays(30));

        filtered.Count.ShouldBe(2);
        filtered[0].BatchNo.ShouldBe("B-EARLIER");
        filtered[1].BatchNo.ShouldBe("B-SOON");

        SerialBatchBundleValidationService.ShouldPreFilterPositiveBatchQtyOnReportDate().ShouldBeFalse();
    }

    #endregion

    #region PR #60039 — Deferred Forecast From Day One & Zero-Month Guard

    [Fact]
    public void DeferredAccounting_ForecastsFromDayOneIncludingSingleDayService_PR60039()
    {
        var start = new DateTime(2026, 10, 15);
        var singleDayEnd = new DateTime(2026, 10, 15);

        // No prior bookings + single-day service -> forecast starts on day one (not skipped!)
        DeferredAccountingService.ResolveDeferredForecastStartDate(start, singleDayEnd, lastBookedEntryDate: null)
            .ShouldBe(start);

        // Prior booking on Oct 15 -> next day is Oct 16 > end -> null (done)
        DeferredAccountingService.ResolveDeferredForecastStartDate(start, singleDayEnd, lastBookedEntryDate: start)
            .ShouldBeNull();

        // Zero actualMonths guard -> returns remaining unbooked amount instead of DivideByZeroException
        DeferredAccountingService.CalculateDeferredForecastPeriodAmount(
            baseNetAmount: 500m, alreadyBookedAmount: 0m, actualMonths: 0m).ShouldBe(500m);
    }

    #endregion

    #region PR #60714 — Preserve PO Currency on Purchase Receipt From Subcontracting Receipt

    [Fact]
    public void Subcontracting_ResolvePurchaseReceiptCurrencyFromSubcontractingReceipt_KeepsPoCurrency_PR60714()
    {
        SubcontractingManager.ResolvePurchaseReceiptCurrencyFromSubcontractingReceipt("USD", "MYR")
            .ShouldBe("USD");
        SubcontractingManager.ResolvePurchaseReceiptCurrencyFromSubcontractingReceipt(null, "MYR")
            .ShouldBe("MYR");
    }

    #endregion

    #region PR #60838 — Delayed Order Report Latest Positive Delivery

    [Fact]
    public void DeliveryNote_SelectLatestPositiveDeliveryPerSalesOrder_SkipsReturnsAndPicksLatest_PR60838()
    {
        var so1 = Guid.NewGuid();
        var dn1 = Guid.NewGuid();
        var dn2 = Guid.NewGuid();
        var dnReturn = Guid.NewGuid();

        var latest = DeliveryNoteManager.SelectLatestPositiveDeliveryPerSalesOrder(
            new (Guid SalesOrderId, Guid DeliveryNoteId, DateTime PostingDate, decimal Qty)[]
            {
                (so1, dn1, new DateTime(2026, 10, 1), 5m),
                (so1, dn2, new DateTime(2026, 10, 5), 3m),
                (so1, dnReturn, new DateTime(2026, 10, 8), -2m), // return -> ignored
            });

        latest.Count.ShouldBe(1);
        latest[so1].DeliveryNoteId.ShouldBe(dn2);
        latest[so1].PostingDate.ShouldBe(new DateTime(2026, 10, 5));
    }

    #endregion

    #region PR #60041 — Calculated Discount Mismatch Ref Doctype

    [Fact]
    public void TaxesAndTotals_CalculatedDiscountMismatchUsesSalesInvoiceRefDocType_PR60041()
    {
        TaxesAndTotalsService.GetCalculatedDiscountMismatchReferenceDocType().ShouldBe("Sales Invoice");
    }

    #endregion
}
