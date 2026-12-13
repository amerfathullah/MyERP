using System;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch145ParityTests
{
    [Fact]
    public void WorkOrderManager_PlantPendingLot_ComputesUnconsumedQtyAndTransferFlags()
    {
        // Per ERPNext PR #71105: use required_qty when skip_material_transfer is true (else transferred_qty),
        // and keep source-consuming cards on skip_material_transfer without WIP backflush even with leftovers.
        WorkOrderManager.ComputePlantPendingLotUnconsumedQty(
            skipMaterialTransfer: true, requiredQty: 10m, transferredQty: 0m, consumedQty: 4m).ShouldBe(6m);
        WorkOrderManager.ComputePlantPendingLotUnconsumedQty(
            skipMaterialTransfer: false, requiredQty: 10m, transferredQty: 8m, consumedQty: 5m).ShouldBe(3m);

        // Source-consuming card (skip=true, backflush=false) with leftover -> stays source-consuming
        var fromSource = WorkOrderManager.ResolvePlantPendingLotTransferFlags(
            parentSkipMaterialTransfer: true, parentBackflushFromWipWarehouse: false, hasLeftoverMaterial: true);
        fromSource.SkipMaterialTransfer.ShouldBeTrue();
        fromSource.BackflushFromWipWarehouse.ShouldBeFalse();

        // WIP-transfer card (skip=false, backflush=false) with leftover -> skips transfer & backflushes WIP
        var fromWipWithLeftover = WorkOrderManager.ResolvePlantPendingLotTransferFlags(
            parentSkipMaterialTransfer: false, parentBackflushFromWipWarehouse: false, hasLeftoverMaterial: true);
        fromWipWithLeftover.SkipMaterialTransfer.ShouldBeTrue();
        fromWipWithLeftover.BackflushFromWipWarehouse.ShouldBeTrue();

        // WIP-transfer card with no leftover -> normal transfer
        var fromWipNoLeftover = WorkOrderManager.ResolvePlantPendingLotTransferFlags(
            parentSkipMaterialTransfer: false, parentBackflushFromWipWarehouse: false, hasLeftoverMaterial: false);
        fromWipNoLeftover.SkipMaterialTransfer.ShouldBeFalse();
        fromWipNoLeftover.BackflushFromWipWarehouse.ShouldBeFalse();
    }

    [Fact]
    public void SalesInvoice_RateAdjustmentDebitNote_UnlinksOrdersAndBlocksDeliveryNoteCreation()
    {
        // Per ERPNext PR #71241: rate-adjustment Debit Notes unlink SO/DN rows and cannot generate Delivery Notes.
        SalesInvoice.ShouldUnlinkRateAdjustmentFromOrders(isDebitNote: true, isReturn: false).ShouldBeTrue();
        SalesInvoice.ShouldUnlinkRateAdjustmentFromOrders(isDebitNote: false, isReturn: false).ShouldBeFalse();
        SalesInvoice.ShouldUnlinkRateAdjustmentFromOrders(isDebitNote: true, isReturn: true).ShouldBeFalse();

        SalesInvoice.CanCreateDeliveryNoteFromInvoice(isSubmitted: true, updateStock: false, isDebitNote: false).ShouldBeTrue();
        SalesInvoice.CanCreateDeliveryNoteFromInvoice(isSubmitted: true, updateStock: false, isDebitNote: true).ShouldBeFalse();
        SalesInvoice.CanCreateDeliveryNoteFromInvoice(isSubmitted: true, updateStock: true, isDebitNote: false).ShouldBeFalse();
        SalesInvoice.CanCreateDeliveryNoteFromInvoice(isSubmitted: false, updateStock: false, isDebitNote: false).ShouldBeFalse();
    }

    [Fact]
    public void PosClosingEntry_DetectsStuckInQueueAndAllowsRetry()
    {
        // Per ERPNext PR #71106: submitted closing entries whose merge job is no longer running
        // and consolidation never finished are flagged stuck-in-queue and permitted to retry.
        var closing = new PosClosingEntry(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        closing.AddInvoice(Guid.NewGuid(), "POS-001", 50m);
        closing.Submit();

        closing.IsStuckInQueue(isMergeJobRunning: true, hasCompletedConsolidation: false).ShouldBeFalse();
        closing.CanRetry(isMergeJobRunning: true, hasCompletedConsolidation: false).ShouldBeFalse();

        closing.IsStuckInQueue(isMergeJobRunning: false, hasCompletedConsolidation: true).ShouldBeFalse();
        closing.CanRetry(isMergeJobRunning: false, hasCompletedConsolidation: true).ShouldBeFalse();

        closing.IsStuckInQueue(isMergeJobRunning: false, hasCompletedConsolidation: false).ShouldBeTrue();
        closing.CanRetry(isMergeJobRunning: false, hasCompletedConsolidation: false).ShouldBeTrue();

        closing.MarkFailed("Merge error");
        closing.IsStuckInQueue(isMergeJobRunning: false, hasCompletedConsolidation: false).ShouldBeFalse();
        closing.CanRetry(isMergeJobRunning: false, hasCompletedConsolidation: false).ShouldBeTrue();
    }

    [Fact]
    public void ProductionPlan_CombinedPlan_KeepsSingleSalesOrderLinkAndClearsMultiOrderRow()
    {
        // Per ERPNext PR #71195: consolidated plan clears SalesOrderId on Material Request grouping,
        // and only clears direct SalesOrderId on plan rows combining >1 distinct Sales Order line.
        var soId = Guid.NewGuid();
        var soItem1 = Guid.NewGuid();
        var soItem2 = Guid.NewGuid();

        ProductionPlan.ResolveMaterialRequestGroupingSalesOrderId(combineItems: true, soId).ShouldBeNull();
        ProductionPlan.ResolveMaterialRequestGroupingSalesOrderId(combineItems: false, soId).ShouldBe(soId);

        ProductionPlan.ShouldClearDirectSalesOrderOnCombinedRow(new[] { soItem1 }).ShouldBeFalse();
        ProductionPlan.ShouldClearDirectSalesOrderOnCombinedRow(new[] { soItem1, soItem1 }).ShouldBeFalse();
        ProductionPlan.ShouldClearDirectSalesOrderOnCombinedRow(new[] { soItem1, soItem2 }).ShouldBeTrue();
    }
}
