using System;
using System.Collections.Generic;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch151ParityTests
{
    [Fact]
    public void Budget_ConcurrentSubmitClaimAndStopActionCheck_PR67390()
    {
        // Hidden Stop action on disabled category does NOT require row locking
        Budget.HasApplicableStopAction(
            applicableOnMr: false, mrAnnualAction: BudgetAction.Stop, mrMonthlyAction: BudgetAction.Stop,
            applicableOnPo: false, poAnnualAction: BudgetAction.Stop, poMonthlyAction: BudgetAction.Stop,
            applicableOnActual: true, actualAnnualAction: BudgetAction.Warn, actualMonthlyAction: BudgetAction.Ignore)
            .ShouldBeFalse();

        // Enabled category with Stop action requires claiming
        Budget.HasApplicableStopAction(
            applicableOnMr: false, mrAnnualAction: BudgetAction.Ignore, mrMonthlyAction: BudgetAction.Ignore,
            applicableOnPo: true, poAnnualAction: BudgetAction.Stop, poMonthlyAction: BudgetAction.Ignore,
            applicableOnActual: false, actualAnnualAction: BudgetAction.Ignore, actualMonthlyAction: BudgetAction.Ignore)
            .ShouldBeTrue();

        var b1 = Guid.NewGuid();
        var b2 = Guid.NewGuid();

        // Matching versions succeed and bump by +1
        var bumped = Budget.ValidateAndBumpCommitmentVersions(
            new Dictionary<Guid, int> { [b1] = 3, [b2] = 0 },
            new Dictionary<Guid, int> { [b1] = 3, [b2] = 0 });
        bumped[b1].ShouldBe(4);
        bumped[b2].ShouldBe(1);

        // Diverged locked version throws concurrent commitment conflict
        Should.Throw<BusinessException>(() =>
            Budget.ValidateAndBumpCommitmentVersions(
                new Dictionary<Guid, int> { [b1] = 3 },
                new Dictionary<Guid, int> { [b1] = 4 }))
            .Data["detail"]!.ToString()!.ShouldContain("Another transaction changed the committed amount");
    }

    [Fact]
    public void JournalEntry_PostingDateExchangeRateSync_PreservesManualAndReversal_PR70447()
    {
        // Rate matched previous posting date (4.20) -> updates to new posting date rate (4.35)
        JournalEntry.ResolveRowExchangeRateOnPostingDateChange(
            currentExchangeRate: 4.20m,
            accountCurrency: "USD",
            companyCurrency: "MYR",
            isMultiCurrency: true,
            isExchangeGainOrLoss: false,
            isReversalOrRevaluation: false,
            previousPostingDateRate: 4.20m,
            newPostingDateRate: 4.35m).ShouldBe(4.35m);

        // User-typed custom rate (4.50 != previous 4.20) -> preserved
        JournalEntry.ResolveRowExchangeRateOnPostingDateChange(
            currentExchangeRate: 4.50m,
            accountCurrency: "USD",
            companyCurrency: "MYR",
            isMultiCurrency: true,
            isExchangeGainOrLoss: false,
            isReversalOrRevaluation: false,
            previousPostingDateRate: 4.20m,
            newPostingDateRate: 4.35m).ShouldBe(4.50m);

        // No rate for new posting date -> keeps existing rate
        JournalEntry.ResolveRowExchangeRateOnPostingDateChange(
            currentExchangeRate: 4.20m,
            accountCurrency: "USD",
            companyCurrency: "MYR",
            isMultiCurrency: true,
            isExchangeGainOrLoss: false,
            isReversalOrRevaluation: false,
            previousPostingDateRate: 4.20m,
            newPostingDateRate: null).ShouldBe(4.20m);

        // Reversal or Exchange Rate Revaluation -> keeps rate from source doc
        JournalEntry.ResolveRowExchangeRateOnPostingDateChange(
            currentExchangeRate: 4.20m,
            accountCurrency: "USD",
            companyCurrency: "MYR",
            isMultiCurrency: true,
            isExchangeGainOrLoss: false,
            isReversalOrRevaluation: true,
            previousPostingDateRate: 4.20m,
            newPostingDateRate: 4.35m).ShouldBe(4.20m);

        // Same currency -> always 1
        JournalEntry.ResolveRowExchangeRateOnPostingDateChange(
            currentExchangeRate: 4.20m,
            accountCurrency: "MYR",
            companyCurrency: "MYR",
            isMultiCurrency: true,
            isExchangeGainOrLoss: false,
            isReversalOrRevaluation: false,
            previousPostingDateRate: 4.20m,
            newPostingDateRate: 4.35m).ShouldBe(1m);
    }

    [Fact]
    public void TransactionValidation_WholeUnitTaxRounding_HonorsRoundingMethod_PR70473()
    {
        // Commercial rounding (half-away-from-zero): 2.5 -> 3 (banker's would give 2)
        TransactionValidationService.RoundRegionalTaxAmount(2.5m, isRoundOffApplicableAccount: true, precision: 2, useCommercialRounding: true)
            .ShouldBe(3m);
        // Banker's rounding (half-to-even): 2.5 -> 2
        TransactionValidationService.RoundRegionalTaxAmount(2.5m, isRoundOffApplicableAccount: true, precision: 2, useCommercialRounding: false)
            .ShouldBe(2m);
        // Non-applicable account preserves decimals
        TransactionValidationService.RoundRegionalTaxAmount(2.555m, isRoundOffApplicableAccount: false, precision: 2, useCommercialRounding: true)
            .ShouldBe(2.56m);
    }

    [Fact]
    public void PurchaseOrder_ClosedChildRowsExcludedFromPendingAndAnalysisReports_PR70584()
    {
        PurchaseOrder.ShouldIncludeRowInPendingBillingReport(isParentSubmitted: true, isParentClosed: false, isRowClosed: false).ShouldBeTrue();
        PurchaseOrder.ShouldIncludeRowInPendingBillingReport(isParentSubmitted: true, isParentClosed: false, isRowClosed: true).ShouldBeFalse();
        PurchaseOrder.ShouldIncludeRowInPendingBillingReport(isParentSubmitted: true, isParentClosed: true, isRowClosed: false).ShouldBeFalse();

        PurchaseOrder.ResolveOrderAnalysisRowPendingValues(false, true, 5m, 5m, 500m)
            .ShouldBe((0m, 0m, 0m));
        PurchaseOrder.ResolveOrderAnalysisRowPendingValues(true, false, 5m, 5m, 500m)
            .ShouldBe((0m, 0m, 0m));
        PurchaseOrder.ResolveOrderAnalysisRowPendingValues(false, false, 5m, 3m, 500m)
            .ShouldBe((5m, 3m, 500m));
    }
}
