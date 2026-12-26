using System;
using System.Collections.Generic;
using MyERP.Accounting.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 316):
/// - PR #63515 (68ace4d75f): Cap payment schedule term allocations at remaining invoice outstanding
/// - PR #62651 (c4806aba7c): Prevent duplicate dunning charges across sequential notices via settled successor check
/// - PR #62630 (cb0c9c775e): Skip over-billing check for returns when order billing flag off or row reduces billing
/// - PR #63507 (f85f9e6106): Recompute Purchase Order row last_purchase_rate in row UOM and order currency
/// </summary>
public class UpstreamBatch316ParityTests
{
    [Fact]
    public void PaymentEntry_AllocatePaymentScheduleTermsWithinOutstanding_CapsAtRemaining()
    {
        // 3 independently rounded terms of 33.34 sum to 100.02, exceeding invoice outstanding 100.00
        var allocations = PaymentEntry.AllocatePaymentScheduleTermsWithinOutstanding(
            invoiceOutstanding: 100.00m,
            new[]
            {
                ("Term 1", 33.34m),
                ("Term 2", 33.34m),
                ("Term 3", 33.34m),
            });

        allocations.Count.ShouldBe(3);
        allocations[0].AllocatedAmount.ShouldBe(33.34m);
        allocations[1].AllocatedAmount.ShouldBe(33.34m);
        allocations[2].AllocatedAmount.ShouldBe(33.32m);

        // Negative invoice (credit note): -33.34 * 3 = -100.02 capped at -100.00 -> last term -33.32
        var negAllocations = PaymentEntry.AllocatePaymentScheduleTermsWithinOutstanding(
            invoiceOutstanding: -100.00m,
            new[]
            {
                ("Term 1", -33.34m),
                ("Term 2", -33.34m),
                ("Term 3", -33.34m),
            });

        negAllocations[2].AllocatedAmount.ShouldBe(-33.32m);
    }

    [Fact]
    public void Dunning_SettledSuccessorSuppressesDuplicateChargesAndBlocksPayment()
    {
        var sched1 = Guid.NewGuid();
        var sched2 = Guid.NewGuid();
        var dunning1Id = Guid.NewGuid();
        var dunning2Id = Guid.NewGuid();
        var d1Date = new DateTime(2026, 11, 1);
        var d2Date = new DateTime(2026, 11, 15);

        var candidates = new[]
        {
            new DunningSuccessorCandidate(
                Id: dunning2Id,
                DunningNumber: "DUNN-002",
                PostingDate: d2Date,
                BaseDunningAmount: 75m,
                IsSubmitted: true,
                IsSettled: true,
                PaymentScheduleIds: new HashSet<Guid> { sched1, sched2 }),
        };

        // Later settled notice covering all schedules and >= base dunning amount supersedes DUNN-001
        var successor = Dunning.FindSettledSuccessorDunning(
            dunning1Id, d1Date, currentBaseDunningAmount: 50m,
            new HashSet<Guid> { sched1 }, candidates);
        successor.ShouldBe("DUNN-002");

        // Unpaid amount drops to 0 when superseded (unless ignoreSuccessors=true)
        Dunning.ResolveUnpaidBaseDunningAmount(50m, 0m, successor, ignoreSuccessors: false).ShouldBe(0m);
        Dunning.ResolveUnpaidBaseDunningAmount(50m, 0m, successor, ignoreSuccessors: true).ShouldBe(50m);

        // Creating a Payment Entry against superseded DUNN-001 throws
        var ex = Should.Throw<BusinessException>(() =>
            Dunning.ValidateDunningNotSupersededForPayment("DUNN-001", successor));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("DUNN-002");

        // Earlier or smaller notice does NOT supersede
        Dunning.FindSettledSuccessorDunning(
            dunning1Id, d1Date, currentBaseDunningAmount: 100m,
            new HashSet<Guid> { sched1 }, candidates).ShouldBeNull();
    }

    [Fact]
    public void SalesInvoice_FilterBillingOverflowRowsToValidate_SkipsReturnsAppropriately()
    {
        var rows = new[]
        {
            (Name: "NormalReturnRow", Qty: -2m, Rate: 50m),   // qty * rate = -100 (lowers billing)
            (Name: "PositiveImpactRow", Qty: -2m, Rate: -50m), // qty * rate = +100 (adds to billing)
        };

        // Return with update_billed_amount_in_sales_order=false -> skips all rows
        SalesInvoice.FilterBillingOverflowRowsToValidate(
            rows, r => r.Qty, r => r.Rate, isReturn: true, isCancelling: false, updateBilledAmountInOrder: false)
            .ShouldBeEmpty();

        // Return on save/submit with update flag true -> validates ONLY rows where qty * rate > 0
        var toValidate = SalesInvoice.FilterBillingOverflowRowsToValidate(
            rows, r => r.Qty, r => r.Rate, isReturn: true, isCancelling: false, updateBilledAmountInOrder: true);
        toValidate.Count.ShouldBe(1);
        toValidate[0].Name.ShouldBe("PositiveImpactRow");

        // Non-return invoice validates all rows
        SalesInvoice.FilterBillingOverflowRowsToValidate(
            rows, r => r.Qty, r => r.Rate, isReturn: false, isCancelling: false, updateBilledAmountInOrder: false)
            .Count.ShouldBe(2);
    }

    [Fact]
    public void PurchaseOrder_CalculateRowLastPurchaseRateInOrderUom_ConvertsByUomAndCurrency()
    {
        // Stock UOM last purchase rate = 20 MYR/Nos; row UOM Box = 12 Nos; PO currency USD @ 4.0 MYR/USD
        // Expected row rate in USD/Box = (20 * 12) / 4.0 = 60.0 USD/Box
        PurchaseOrder.CalculateRowLastPurchaseRateInOrderUom(
            lastPurchaseRateInCompanyCurrency: 20m,
            orderExchangeRate: 4.0m,
            rowConversionFactor: 12m,
            disableLastPurchaseRate: false).ShouldBe(60m);

        // Buying Settings disable_last_purchase_rate=true -> returns 0
        PurchaseOrder.CalculateRowLastPurchaseRateInOrderUom(
            lastPurchaseRateInCompanyCurrency: 20m,
            orderExchangeRate: 4.0m,
            rowConversionFactor: 12m,
            disableLastPurchaseRate: true).ShouldBe(0m);
    }
}
