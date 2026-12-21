using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch255ParityTests
{
    [Fact]
    public void AccountBalanceTimeline_ResolvesFromDateFromTimespanForAllTimegrains_PR71447()
    {
        var toDate = new DateTime(2026, 12, 21);

        // Daily over Last Week resolves 7 days back and plots every day
        var fromDaily = AccountBalanceService.ResolveTimelineFromDateForTimespan(toDate, "Last Week");
        fromDaily.ShouldBe(new DateTime(2026, 12, 14));
        var dailyDates = AccountBalanceService.GetTimelineDatesForTimegrain(fromDaily, toDate, "Daily");
        dailyDates.Count.ShouldBe(8);

        // Weekly over Last Month resolves 1 month back
        var fromWeekly = AccountBalanceService.ResolveTimelineFromDateForTimespan(toDate, "Last Month");
        fromWeekly.ShouldBe(new DateTime(2026, 11, 21));

        // Explicit fromDate takes precedence
        var explicitFrom = new DateTime(2026, 6, 1);
        AccountBalanceService.ResolveTimelineFromDateForTimespan(toDate, "Last Year", explicitFrom)
            .ShouldBe(explicitFrom);
    }

    [Fact]
    public void JobCard_EndTimeCompletionRequiresOpenTimeLogForSubOpsAndAccumulatesLatestLogQty_PR71764()
    {
        var jc = new JobCard(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), forQuantity: 10m, sequenceId: 1);
        var t0 = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
        var t1 = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);

        // Closed time log with qty 4 -> no open time log
        jc.AddTimeLog(t0, t1, completedQty: 4m);
        jc.HasOpenTimeLog.ShouldBeFalse();

        // Card with sub-operations refuses end-time completion when no time log is open
        var ex = Should.Throw<BusinessException>(() =>
            jc.ValidateSubOperationCompletionHasOpenTimeLog(hasEndTime: true, hasSubOperations: true));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Start the job");

        // Card without sub-operations allows end-time completion and accumulates cycle qty onto latest log (4 + 3 = 7)
        Should.NotThrow(() =>
            jc.ValidateSubOperationCompletionHasOpenTimeLog(hasEndTime: true, hasSubOperations: false));
        jc.ResolveEndTimeCompletionQty(hasEndTime: true, cycleQty: 3m).ShouldBe(7m);

        // Once a time log is started (FromTime set, ToTime default), HasOpenTimeLog is true and sub-op completion passes
        jc.StartTimeLog(t1.AddMinutes(5));
        jc.HasOpenTimeLog.ShouldBeTrue();
        Should.NotThrow(() =>
            jc.ValidateSubOperationCompletionHasOpenTimeLog(hasEndTime: true, hasSubOperations: true));
    }

    [Fact]
    public void SerialBatchBundle_DefersOutwardBatchCheckToSubmittedStockEntryAndStockReconciliation_PR72038()
    {
        SerialBatchBundleValidationService.IsOutwardBatchCheckDeferredToVoucher("Stock Reconciliation", isSubmitted: false).ShouldBeTrue();
        SerialBatchBundleValidationService.IsOutwardBatchCheckDeferredToVoucher("Stock Entry", isSubmitted: true).ShouldBeTrue();
        SerialBatchBundleValidationService.IsOutwardBatchCheckDeferredToVoucher("Stock Entry", isSubmitted: false).ShouldBeFalse();
        SerialBatchBundleValidationService.IsOutwardBatchCheckDeferredToVoucher("Delivery Note", isSubmitted: true).ShouldBeFalse();
    }

    [Fact]
    public void RepostItemValuation_DeduplicatesOnlyAfterCompletionAndResumesFromSavedGlVoucherList_PR71893()
    {
        RepostItemValuation.ShouldDeduplicateSimilarReposts(RepostStatus.Completed).ShouldBeTrue();
        RepostItemValuation.ShouldDeduplicateSimilarReposts(RepostStatus.InProgress).ShouldBeFalse();
        RepostItemValuation.ShouldDeduplicateSimilarReposts(RepostStatus.Failed).ShouldBeFalse();

        var v1 = ("Stock Entry", Guid.NewGuid());
        var v2 = ("Stock Entry", Guid.NewGuid());
        var v3 = ("Delivery Note", Guid.NewGuid());

        // First run with > chunkSize triggers persistence of voucher list
        var (firstSlice, shouldPersist) = RepostItemValuation.ResolveGlRepostingVoucherSlice(
            savedVouchers: null,
            freshlySortedVouchers: new[] { v1, v2, v3 },
            glRepostingIndex: 0,
            chunkSize: 2);
        shouldPersist.ShouldBeTrue();
        firstSlice.Count.ShouldBe(3);

        // Resume run uses savedVouchers (ignoring freshly computed order changes) and slices from index 2
        var (resumedSlice, shouldPersistAgain) = RepostItemValuation.ResolveGlRepostingVoucherSlice(
            savedVouchers: new[] { v1, v2, v3 },
            freshlySortedVouchers: new[] { v3, v2, v1 },
            glRepostingIndex: 2,
            chunkSize: 2);
        shouldPersistAgain.ShouldBeFalse();
        resumedSlice.Count.ShouldBe(1);
        resumedSlice[0].ShouldBe(v3);
    }

    [Fact]
    public void ChartOfAccountsImport_BuildAccountForestPlacesEachNodeOnceAndDetectsCycles_PR72115()
    {
        var rows = new[]
        {
            new CoaTemplateRow("1110", "Cash", AccountType.Asset, IsGroup: false, ParentCode: "1100"),
            new CoaTemplateRow("1100", "Current Assets", AccountType.Asset, IsGroup: true, ParentCode: "1000"),
            new CoaTemplateRow("1000", "Assets", AccountType.Asset, IsGroup: true, ParentCode: null),
            new CoaTemplateRow("1120", "Bank", AccountType.Asset, IsGroup: false, ParentCode: "1100"),
        };

        var forest = ChartOfAccountsImportService.BuildAccountForestOnce(rows);
        forest[""].ShouldBe(new[] { "1000" });
        forest["1000"].ShouldBe(new[] { "1100" });
        forest["1100"].ShouldBe(new[] { "1110", "1120" });

        // Circular reference throws
        var cyclic = new[]
        {
            new CoaTemplateRow("A", "Account A", AccountType.Asset, IsGroup: true, ParentCode: "B"),
            new CoaTemplateRow("B", "Account B", AccountType.Asset, IsGroup: true, ParentCode: "A"),
        };
        var ex = Should.Throw<BusinessException>(() =>
            ChartOfAccountsImportService.BuildAccountForestOnce(cyclic));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public void DeliveryNote_ReturnCreditableStockQtyRespectsRoundedFullBillingAndNeverDoubleCredits_PR69453()
    {
        // Rounded billedAmount (99.996 -> 100.00) matches deliveredAmount (100.00) -> full return qty (3) creditable
        DeliveryNote.CalculateRemainingCreditableReturnStockQty(
            returnStockQty: -3m,
            deliveredStockQty: 3m,
            billedStockQty: 2.9999m,
            billedAmount: 99.996m,
            deliveredAmount: 100.00m,
            alreadyCreditedStockQty: 0m)
            .ShouldBe(3m);

        // Already credited 2 units -> only 1 remaining (prevents double credit)
        DeliveryNote.CalculateRemainingCreditableReturnStockQty(
            returnStockQty: -3m,
            deliveredStockQty: 3m,
            billedStockQty: 3m,
            billedAmount: 100m,
            deliveredAmount: 100m,
            alreadyCreditedStockQty: 2m)
            .ShouldBe(1m);

        // Already credited full 3 units -> 0 remaining
        DeliveryNote.CalculateRemainingCreditableReturnStockQty(
            returnStockQty: -3m,
            deliveredStockQty: 3m,
            billedStockQty: 3m,
            billedAmount: 100m,
            deliveredAmount: 100m,
            alreadyCreditedStockQty: 3m)
            .ShouldBe(0m);
    }
}
