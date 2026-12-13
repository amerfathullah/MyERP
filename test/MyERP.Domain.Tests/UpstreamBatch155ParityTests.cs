using System;
using System.Collections.Generic;
using MyERP.Accounting.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 155):
/// - PR #71067 (batch_stock.py): validate future batch balance on cancelling backdated Inward SABB using SLE creation timestamps
/// - PR #71092 (work_order.py / status.py / required_items.py / stock_entry.py): remake process loss qty (`target_qty` / `complete_work_order_based_on`)
/// - PR #71157 (exchange_rate_revaluation.py): tie-break same-day GL entries by CreationTime DESC when resolving last exchange rate
/// - PR #71128 (material_request_list.js): Received indicator takes precedence over per_ordered == 0 and preserves Partially Ordered/Received status
/// </summary>
public class UpstreamBatch155ParityTests
{
    #region PR #71067 — Backdated Inward SABB cancellation future batch balance + SLE creation order

    [Fact]
    public void ValidateInwardBundleCancellation_ThrowsWhenFutureOutwardBecomesNegative()
    {
        var batchId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var inwardBundle1 = Guid.NewGuid();
        var outwardBundle = Guid.NewGuid();
        var t1 = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 2, 10, 0, 0, DateTimeKind.Utc);

        var entries = new[]
        {
            new InwardBatchCancellationEntry(inwardBundle1, batchId, whId, 10m, t1, t1),
            new InwardBatchCancellationEntry(outwardBundle, batchId, whId, -4m, t2, t2),
        };

        var ex = Should.Throw<BusinessException>(() =>
            SerialBatchBundleValidationService.ValidateInwardBundleCancellationFutureBatchBalance(
                inwardBundle1, t1, entries));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.InsufficientStock);
        ex.Data["shortageQty"].ShouldBe(4m);
    }

    [Fact]
    public void ValidateInwardBundleCancellation_AllowsWhenRemainingInwardCoversFutureOutward()
    {
        var batchId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var inwardBundle1 = Guid.NewGuid();
        var inwardBundle2 = Guid.NewGuid();
        var outwardBundle = Guid.NewGuid();
        var t0 = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var t1 = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 6, 2, 10, 0, 0, DateTimeKind.Utc);

        var entries = new[]
        {
            new InwardBatchCancellationEntry(inwardBundle2, batchId, whId, 10m, t0, t0),
            new InwardBatchCancellationEntry(inwardBundle1, batchId, whId, 5m, t1, t1),
            new InwardBatchCancellationEntry(outwardBundle, batchId, whId, -8m, t2, t2),
        };

        Should.NotThrow(() =>
            SerialBatchBundleValidationService.ValidateInwardBundleCancellationFutureBatchBalance(
                inwardBundle1, t1, entries));
    }

    [Fact]
    public void ValidateInwardBundleCancellation_UsesSleCreationTimestampForSameTimestampDraftBundles()
    {
        var batchId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var cancelledInward = Guid.NewGuid();
        var keptInward = Guid.NewGuid();
        var outward = Guid.NewGuid();
        var samePosting = new DateTime(2026, 6, 5, 10, 0, 0, DateTimeKind.Utc);

        // Outward bundle was saved in draft BEFORE keptInward, so its BundleCreationTime is earlier,
        // but its posted SLE CreationTime is AFTER keptInward's SLE.
        var entries = new[]
        {
            new InwardBatchCancellationEntry(cancelledInward, batchId, whId, 5m, samePosting.AddHours(-1), samePosting.AddHours(-1)),
            new InwardBatchCancellationEntry(outward, batchId, whId, -6m, samePosting, samePosting.AddMinutes(-30)),
            new InwardBatchCancellationEntry(keptInward, batchId, whId, 6m, samePosting, samePosting.AddMinutes(-10)),
        };

        var sleCreationByBundle = new Dictionary<Guid, DateTime>
        {
            [keptInward] = samePosting.AddSeconds(1),
            [outward] = samePosting.AddSeconds(2),
        };

        // With SLE creation ordering, keptInward (+6) precedes outward (-6) -> balance 0 (valid)
        Should.NotThrow(() =>
            SerialBatchBundleValidationService.ValidateInwardBundleCancellationFutureBatchBalance(
                cancelledInward, samePosting.AddHours(-1), entries, sleCreationByBundle));

        // Without SLE creation ordering, draft outward (-6) precedes keptInward (+6) -> dips to -6 (throws)
        Should.Throw<BusinessException>(() =>
            SerialBatchBundleValidationService.ValidateInwardBundleCancellationFutureBatchBalance(
                cancelledInward, samePosting.AddHours(-1), entries, sleCreationByBundleId: null));
    }

    #endregion

    #region PR #71092 — Remake process loss qty (`complete_work_order_based_on` & `target_qty`)

    [Fact]
    public void WorkOrderRemakeProcessLoss_OperationsAlwaysForceCombinedCompletionMode()
    {
        WorkOrder.ResolveCompleteWorkOrderBasedOnManufacturedQty(true, hasOperations: false).ShouldBeTrue();
        WorkOrder.ResolveCompleteWorkOrderBasedOnManufacturedQty(true, hasOperations: true).ShouldBeFalse();
        WorkOrder.ResolveCompleteWorkOrderBasedOnManufacturedQty(false, hasOperations: false).ShouldBeFalse();
    }

    [Fact]
    public void WorkOrderRemakeProcessLoss_TargetQtyAndRequiredTransferAllowanceScaleWithLoss()
    {
        var targetQty = WorkOrder.CalculateTargetQty(qty: 10m, processLossQty: 2m, completeBasedOnManufacturedQty: true);
        targetQty.ShouldBe(12m);

        // Component requires 30 for WO qty 10 -> 36 for target qty 12; +10% extra allowance = 39
        WorkOrder.CalculateRequiredQtyForTarget(30m, 10m, targetQty).ShouldBe(36m);
        WorkOrder.CalculateAllowedTransferQtyForTarget(30m, 10m, targetQty, transferExtraMaterialsPct: 10m).ShouldBe(39m);

        // Standard mode does not inflate target qty
        WorkOrder.CalculateTargetQty(qty: 10m, processLossQty: 2m, completeBasedOnManufacturedQty: false).ShouldBe(10m);
        WorkOrder.CalculateCountedProcessLossQty(2m, completeBasedOnManufacturedQty: true).ShouldBe(0m);
        WorkOrder.CalculateCountedProcessLossQty(2m, completeBasedOnManufacturedQty: false).ShouldBe(2m);
    }

    [Fact]
    public void WorkOrderRemakeProcessLoss_PendingManufactureAndCompletionUseTargetQty()
    {
        // WO qty 10, process loss 2, manufactured 8 -> target_qty = 12 -> pending = 2, NOT completed yet
        var targetQty = WorkOrder.CalculateTargetQty(10m, 2m, completeBasedOnManufacturedQty: true);
        WorkOrder.CalculatePendingManufactureQtyForTarget(
            targetQty, materialTransferredQty: 12m, producedQty: 8m, processLossQty: 2m, skipTransfer: false)
            .ShouldBe(2m);
        WorkOrder.IsWorkOrderCompletedForTarget(producedQty: 8m, processLossQty: 2m, targetQty).ShouldBeFalse();

        // After remaking the 2 lost units: produced 10 + processLoss 2 == targetQty 12 -> Completed
        WorkOrder.IsWorkOrderCompletedForTarget(producedQty: 10m, processLossQty: 2m, targetQty).ShouldBeTrue();
    }

    #endregion

    #region PR #71157 — Exchange Rate Revaluation last GLE CreationTime tie-breaker

    [Fact]
    public void SelectLastGlEntryForExchangeRate_TieBreaksSameDayByCreationTimeDescending()
    {
        var day = new DateTime(2026, 7, 10, 0, 0, 0, DateTimeKind.Utc);
        var higherId = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var lowerId = new Guid("00000000-0000-0000-0000-000000000001");

        var entries = new[]
        {
            // Higher Guid but created earlier on the same day
            new GlEntryExchangeRateCandidate(higherId, day, day.AddHours(9), "JournalEntry", Guid.NewGuid(), 4.20m),
            // Lower Guid but created later on the same day -> must win
            new GlEntryExchangeRateCandidate(lowerId, day, day.AddHours(14), "JournalEntry", Guid.NewGuid(), 4.35m),
            // Cancelled later entry -> must be ignored
            new GlEntryExchangeRateCandidate(Guid.NewGuid(), day, day.AddHours(16), "JournalEntry", Guid.NewGuid(), 4.99m, IsCancelled: true),
        };

        var winner = ExchangeRateRevaluationService.SelectLastGlEntryForExchangeRate(entries);

        winner.ShouldNotBeNull();
        winner.Value.Id.ShouldBe(lowerId);
        winner.Value.ExchangeRate.ShouldBe(4.35m);
    }

    #endregion

    #region PR #71128 — Material Request list Received indicator precedence

    [Fact]
    public void MaterialRequestListIndicator_ReceivedWinsOverZeroPerOrdered()
    {
        // Direct Purchase Receipt against a Material Request leaves per_ordered == 0 while status == "Received"
        MaterialRequest.ResolveListIndicatorStatus(
            isSubmitted: true,
            status: "Received",
            perOrdered: 0m,
            requestType: MaterialRequestType.Purchase).ShouldBe("Received");

        MaterialRequest.ResolveListIndicatorStatus(
            isSubmitted: true,
            status: "Pending",
            perOrdered: 0m,
            requestType: MaterialRequestType.Purchase).ShouldBe("Pending");
    }

    [Fact]
    public void MaterialRequestListIndicator_PreservesPartiallyReceivedAtFullPerOrdered()
    {
        MaterialRequest.ResolveListIndicatorStatus(
            isSubmitted: true,
            status: "Partially Received",
            perOrdered: 100m,
            requestType: MaterialRequestType.Purchase).ShouldBe("Partially Received");

        MaterialRequest.ResolveListIndicatorStatus(
            isSubmitted: true,
            status: "Ordered",
            perOrdered: 100m,
            requestType: MaterialRequestType.Purchase).ShouldBe("Ordered");

        MaterialRequest.ResolveListIndicatorStatus(
            isSubmitted: true,
            status: "Transferred",
            perOrdered: 100m,
            requestType: MaterialRequestType.MaterialTransfer).ShouldBe("Transferred");
    }

    #endregion
}
