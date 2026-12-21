using System;
using System.Collections.Generic;
using MyERP.Accounting.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.DomainServices;
using MyERP.Purchasing.DomainServices;
using MyERP.Support.Entities;
using MyERP.Tax.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 287 upstream ERPNext fixes:
/// - PR #60532 (serial_and_batch_bundle.py): value LIFO batches without batch-wise valuation using queue valuation
/// - PR #60619 (journal_entry.py): skip nested cancel background queueing when meta.queue_in_background is set
/// - PR #60542 (material_request.py): restrict Subcontracting Material Requests to subcontracted stock items
/// - PR #60544 (manufacturing_settings.py): default CapacityPlanningForDays=30 and MinsBetweenOperations=10
/// - PR #59994 (invalid_ledger_entries.py): flag active ledger rows referencing cancelled, draft, or deleted vouchers
/// - PR #59937 (share_balance.py): return no rows when requested Shareholder does not exist
/// - PR #59965 (support_hour_distribution.py): assign every timestamp to exactly one half-open 3-hour slot
/// - PR #60451 (transaction.js): zero rounded total and adjustment when disable_rounded_total is toggled on
/// </summary>
public class UpstreamBatch287ParityTests
{
    #region PR #60532 — LIFO Queue Valuation for Non-Batchwise Batches

    [Fact]
    public void SerialBatch_ShouldUseQueueValuationForNonBatchwiseBatch_SupportsBothFifoAndLifo_PR60532()
    {
        SerialBatchBundleValidationService.ShouldUseQueueValuationForNonBatchwiseBatch(false, "LIFO", true).ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldUseQueueValuationForNonBatchwiseBatch(false, "FIFO", true).ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldUseQueueValuationForNonBatchwiseBatch(false, "Moving Average", true).ShouldBeFalse();
        SerialBatchBundleValidationService.ShouldUseQueueValuationForNonBatchwiseBatch(true, "LIFO", true).ShouldBeFalse();
        SerialBatchBundleValidationService.ShouldUseQueueValuationForNonBatchwiseBatch(false, "LIFO", false).ShouldBeFalse();
    }

    #endregion

    #region PR #60619 — Skip Nested JE Cancel Background Queueing

    [Fact]
    public void DocumentPosting_ShouldQueueJournalEntryCancelInBackground_SkipsWhenMetaQueueEnabled_PR60619()
    {
        DocumentPostingOrchestrator.ShouldQueueJournalEntryCancelInBackground(lineCount: 150, metaQueueInBackground: false).ShouldBeTrue();
        DocumentPostingOrchestrator.ShouldQueueJournalEntryCancelInBackground(lineCount: 150, metaQueueInBackground: true).ShouldBeFalse();
        DocumentPostingOrchestrator.ShouldQueueJournalEntryCancelInBackground(lineCount: 50, metaQueueInBackground: false).ShouldBeFalse();
    }

    #endregion

    #region PR #60542 — Restrict Subcontracting Material Request to Subcontracted Stock Items

    [Fact]
    public void PurchaseOrder_ValidateSubcontractingMaterialRequestItems_RequiresStockAndSubcontracted_PR60542()
    {
        Should.NotThrow(() => PurchaseOrderManager.ValidateSubcontractingMaterialRequestItems(
            "Subcontracting", new (int, string, bool, bool)[] { (1, "FG-SUB", true, true) }));

        // Non-stock subcontracted item -> throws
        var ex1 = Should.Throw<BusinessException>(() => PurchaseOrderManager.ValidateSubcontractingMaterialRequestItems(
            "Subcontracting", new (int, string, bool, bool)[] { (1, "SVC-SUB", false, true) }));
        ex1.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Regular stock item not marked subcontracted -> throws
        var ex2 = Should.Throw<BusinessException>(() => PurchaseOrderManager.ValidateSubcontractingMaterialRequestItems(
            "Subcontracting", new (int, string, bool, bool)[] { (2, "ITEM-REG", true, false) }));
        ex2.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Purchase MR ignores subcontracted check
        Should.NotThrow(() => PurchaseOrderManager.ValidateSubcontractingMaterialRequestItems(
            "Purchase", new (int, string, bool, bool)[] { (1, "ITEM-REG", false, false) }));
    }

    #endregion

    #region PR #60544 — Manufacturing Settings Capacity Planning Defaults

    [Fact]
    public void WorkOrder_ResolveManufacturingCapacityPlanningDefaults_DefaultsTo30DaysAnd10Mins_PR60544()
    {
        WorkOrderManager.ResolveManufacturingCapacityPlanningDefaults(0, null).ShouldBe((30, 10));
        WorkOrderManager.ResolveManufacturingCapacityPlanningDefaults(45, 0).ShouldBe((45, 0));
    }

    #endregion

    #region PR #59994 — Flag Cancelled & Deleted Active Ledger Vouchers

    [Fact]
    public void LedgerHealthCheck_IdentifyInvalidActiveLedgerVouchers_FlagsCancelledAndDeletedVouchers_PR59994()
    {
        var active = new (string VoucherType, string VoucherNo)[]
        {
            ("Sales Invoice", "SINV-OK"),
            ("Sales Invoice", "SINV-CANCELLED"),
            ("Sales Invoice", "SINV-DELETED"),
        };
        var submitted = new HashSet<(string, string)> { ("Sales Invoice", "SINV-OK") };

        var invalid = LedgerHealthCheckService.IdentifyInvalidActiveLedgerVouchers(active, submitted);
        invalid.ShouldBe(new (string, string)[]
        {
            ("Sales Invoice", "SINV-CANCELLED"),
            ("Sales Invoice", "SINV-DELETED"),
        });
    }

    #endregion

    #region PR #59937 — Empty Share Balance for Non-Existent Shareholder

    [Fact]
    public void ShareTransfer_ResolveShareBalanceForShareholder_ReturnsEmptyWhenMissing_PR59937()
    {
        var called = false;
        var empty = ShareTransferService.ResolveShareBalanceForShareholder<string>(
            shareholderExists: false,
            () => { called = true; return new[] { "ROW-1" }; });

        called.ShouldBeFalse();
        empty.ShouldBeEmpty();

        var found = ShareTransferService.ResolveShareBalanceForShareholder<string>(
            shareholderExists: true,
            () => new[] { "ROW-1" });
        found.ShouldBe(new[] { "ROW-1" });
    }

    #endregion

    #region PR #59965 — Support Hour Distribution Half-Open 3-Hour Slots

    [Fact]
    public void Issue_AssignSupportHourDistributionSlot_MapsBoundariesToSingleSlot_PR59965()
    {
        Issue.AssignSupportHourDistributionSlot(new TimeSpan(0, 0, 0)).ShouldBe("12AM - 3AM");
        Issue.AssignSupportHourDistributionSlot(new TimeSpan(2, 59, 59)).ShouldBe("12AM - 3AM");
        Issue.AssignSupportHourDistributionSlot(new TimeSpan(3, 0, 0)).ShouldBe("3AM - 6AM");
        Issue.AssignSupportHourDistributionSlot(new TimeSpan(23, 59, 59)).ShouldBe("9PM - 12AM");
    }

    #endregion

    #region PR #60451 — Recalculate Totals on Disable Rounded Total Toggle

    [Fact]
    public void TaxesAndTotals_CalculateRoundedTotalRespectingDisableToggle_ZeroesWhenDisabled_PR60451()
    {
        TaxesAndTotalsService.CalculateRoundedTotalRespectingDisableToggle(100.40m, disableRoundedTotal: false)
            .ShouldBe((100m, -0.40m));
        TaxesAndTotalsService.CalculateRoundedTotalRespectingDisableToggle(100.40m, disableRoundedTotal: true)
            .ShouldBe((0m, 0m));
    }

    #endregion
}
