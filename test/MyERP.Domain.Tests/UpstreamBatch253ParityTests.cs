using System;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using MyERP.Tax.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch253ParityTests
{
    [Fact]
    public void PaymentReconciliation_SplitJournalRowPreservesExactBaseCurrencyTotal_PR71699()
    {
        // Original row: 100 USD @ 83.3333 = 8333.33 base; split 33.33 USD allocated
        var (allocAcc, remAcc, allocBase, remBase) =
            PaymentReconciliationEngine.SplitJournalRowPreservingCompanyCurrencyTotal(
                unadjustedAccountCurrency: 100m,
                allocatedAccountCurrency: 33.33m,
                originalBaseAmount: 8333.33m,
                exchangeRate: 83.3333m,
                precision: 2);

        allocAcc.ShouldBe(33.33m);
        remAcc.ShouldBe(66.67m);
        (allocBase + remBase).ShouldBe(8333.33m);
    }

    [Fact]
    public void PaymentReconciliation_UsesSelectedDifferenceAccountForMatchingReferenceIdx_PR71697()
    {
        var defaultAccount = Guid.NewGuid();
        var customDiffAccount = Guid.NewGuid();

        // Matching reference_idx uses user-selected difference account
        PaymentReconciliationEngine.ResolvePaymentEntryExchangeGainLossAccount(
            defaultAccount, customDiffAccount, selectedReferenceIdx: 3, currentRowIdx: 3)
            .ShouldBe(customDiffAccount);

        // Non-matching reference_idx falls back to company default exchange gain/loss account
        PaymentReconciliationEngine.ResolvePaymentEntryExchangeGainLossAccount(
            defaultAccount, customDiffAccount, selectedReferenceIdx: 3, currentRowIdx: 2)
            .ShouldBe(defaultAccount);

        // Null selection falls back to company default
        PaymentReconciliationEngine.ResolvePaymentEntryExchangeGainLossAccount(
            defaultAccount, null, selectedReferenceIdx: 3, currentRowIdx: 3)
            .ShouldBe(defaultAccount);
    }

    [Fact]
    public void PaymentReconciliation_RoundsRemainingAdvanceAndBlocksOverAllocation_PR71696()
    {
        // Splitting 100.00 across 33.33 + 33.33 + 33.34 leaves exact 0.00
        var rem1 = PaymentReconciliationEngine.CalculateRemainingReferenceAmount(1, "Sales Order", "SO-001", 100m, 33.33m, 2);
        rem1.ShouldBe(66.67m);
        var rem2 = PaymentReconciliationEngine.CalculateRemainingReferenceAmount(1, "Sales Order", "SO-001", rem1, 33.33m, 2);
        rem2.ShouldBe(33.34m);
        var rem3 = PaymentReconciliationEngine.CalculateRemainingReferenceAmount(1, "Sales Order", "SO-001", rem2, 33.34m, 2);
        rem3.ShouldBe(0m);

        // Over-allocating throws BusinessException
        var ex = Should.Throw<BusinessException>(() =>
            PaymentReconciliationEngine.CalculateRemainingReferenceAmount(1, "Sales Order", "SO-001", 10m, 10.05m, 2));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("SO-001");
    }

    [Fact]
    public void UnreconcilePayment_ListsOnlyPaymentAndJournalEntriesSkippingInvoiceSelfAllocations_PR71698()
    {
        var rows = new[]
        {
            new UnreconcilablePaymentLedgerRow("Sales Invoice", "SINV-CN-001", "SINV-001", -100m),
            new UnreconcilablePaymentLedgerRow("Purchase Invoice", "PINV-DN-001", "SINV-001", -50m),
            new UnreconcilablePaymentLedgerRow("Payment Entry", "PE-001", "SINV-001", -200m),
            new UnreconcilablePaymentLedgerRow("Journal Entry", "JE-001", "SINV-001", -75m),
            new UnreconcilablePaymentLedgerRow("Payment Entry", "PE-DELINKED", "SINV-001", -50m, Delinked: true),
        };

        var eligible = UnreconcilePayment.FilterLinkedPaymentsForInvoiceUnreconcile(rows, "SINV-001");
        eligible.Count.ShouldBe(2);
        eligible[0].VoucherNo.ShouldBe("PE-001");
        eligible[1].VoucherNo.ShouldBe("JE-001");
    }

    [Fact]
    public void TaxWithholding_PaymentEntryBooksTaxRowsInCompanyCurrency_PR71695()
    {
        TaxWithholdingService.ResolveTaxWithholdingRowConversionRate("Payment Entry", 4.5m).ShouldBe(1m);
        TaxWithholdingService.ResolveTaxWithholdingRowConversionRate("PaymentEntry", 83.25m).ShouldBe(1m);
        TaxWithholdingService.ResolveTaxWithholdingRowConversionRate("Purchase Invoice", 4.5m).ShouldBe(4.5m);
        TaxWithholdingService.ResolveTaxWithholdingRowConversionRate("Sales Invoice", 0m).ShouldBe(1m);
    }

    [Fact]
    public void QualityInspection_RequiresReadPermissionOnReferenceWhenReferenceChanges_PR71815()
    {
        var prId = Guid.NewGuid();

        // Missing read permission when reference changed -> throws
        var ex = Should.Throw<BusinessException>(() =>
            QualityInspection.ValidateReferenceReadPermission(
                "Purchase Receipt", prId, referenceChanged: true, hasReferenceReadPermission: false));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Permitted user passes
        Should.NotThrow(() =>
            QualityInspection.ValidateReferenceReadPermission(
                "Purchase Receipt", prId, referenceChanged: true, hasReferenceReadPermission: true));

        // Unchanged reference or ignorePermissions skips re-check
        Should.NotThrow(() =>
            QualityInspection.ValidateReferenceReadPermission(
                "Purchase Receipt", prId, referenceChanged: false, hasReferenceReadPermission: false));
        Should.NotThrow(() =>
            QualityInspection.ValidateReferenceReadPermission(
                "Purchase Receipt", prId, referenceChanged: true, hasReferenceReadPermission: false, ignorePermissions: true));
    }

    [Fact]
    public void ReturnValidation_RequiresReturnCurrencyToMatchOriginalDocument_PR71769()
    {
        Should.NotThrow(() =>
            TransactionValidationService.ValidateReturnCurrencyMatchesOriginal("Delivery Note", "DN-001", "USD", "USD"));

        var ex = Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateReturnCurrencyMatchesOriginal("Delivery Note", "DN-001", "MYR", "USD"));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("USD");
    }

    [Fact]
    public void Dunning_RoundsRowInterestAndTotalsAtFieldPrecisionAndComparesSuccessorsAtPrecision_PR71453()
    {
        // Two rows each with repeating decimal interest: 1000 * (10% / 365) * 15 = 4.109589... -> 4.11 per row -> 8.22 total
        var totals = Dunning.CalculatePrecisionRoundedTotals(
            overdueRows: new[] { (1000m, 15), (1000m, 15) },
            yearlyInterestRate: 10m,
            dunningFee: 25m,
            conversionRate: 4.45m,
            precision: 2);

        totals.RowInterests[0].ShouldBe(4.11m);
        totals.RowInterests[1].ShouldBe(4.11m);
        totals.TotalInterest.ShouldBe(8.22m);
        totals.DunningAmount.ShouldBe(33.22m);
        totals.BaseDunningAmount.ShouldBe(147.83m);
        totals.GrandTotal.ShouldBe(2033.22m);

        // Successor comparison at 2-decimal precision treats 33.2201 vs 33.2249 as equal (33.22 >= 33.22)
        Dunning.IsSuccessorDunningAmountEligible(33.2201m, 33.2249m, precision: 2).ShouldBeTrue();
        Dunning.IsSuccessorDunningAmountEligible(33.20m, 33.22m, precision: 2).ShouldBeFalse();
    }
}
