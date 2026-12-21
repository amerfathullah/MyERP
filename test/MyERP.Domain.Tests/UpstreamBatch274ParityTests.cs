using System;
using System.Collections.Generic;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 274 upstream ERPNext fixes:
/// - PR #65495 (selling_controller.py): skip auto outward Serial/Batch bundle creation when row already carries serial_no or batch_no
/// - PR #65500 (serial_and_batch_bundle.py): skip unchanged serial nos on batch-wise reconciliation of a serial+batch item
/// - PR #65502 (packed_item.py): map bundle component's next undelivered Pick List row to the next Delivery Note
/// - PR #65408 (stock_ledger.py): net reconciliation counted qty out of reserved stock to keep during outward SLE validation
/// - PR #65382 (pick_list/mapper.py): drop empty Pick List deliveries and throw when nothing remains to deliver
/// - PR #65506 (repost_item_valuation.py): include submitted non-cancelled Serial/Batch Bundles when checking Recreate Stock Ledgers
/// </summary>
public class UpstreamBatch274ParityTests
{
    #region PR #65495 — Keep Picked Serial/Batch on Packed Row Without UseSerialBatchFields

    [Fact]
    public void SerialBatch_ShouldSkipAutoOutwardBundleCreation_RespectsExplicitSerialOrBatch_PR65495()
    {
        SerialBatchBundleValidationService.ShouldSkipAutoOutwardBundleCreation(false, "SN-001", null).ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldSkipAutoOutwardBundleCreation(false, null, "BATCH-01").ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldSkipAutoOutwardBundleCreation(true, null, null).ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldSkipAutoOutwardBundleCreation(false, null, null).ShouldBeFalse();
    }

    #endregion

    #region PR #65500 — Skip Unchanged Serial Nos on Batch-Wise Reconciliation

    [Fact]
    public void SerialBatch_GetUnchangedSerialsAndBatchesForReconciliation_IntersectsSerials_PR65500()
    {
        var (serials, batches) = SerialBatchBundleValidationService.GetUnchangedSerialsAndBatchesForReconciliation(
            hasSerialNo: true,
            batchNo: "BATCH-A",
            currentQty: 2m,
            countedQty: 2m,
            currentBundleSerials: new[] { "SN-1", "SN-2" },
            newBundleSerials: new[] { "SN-2", "SN-3" });

        batches.ShouldBe(new[] { "BATCH-A" });
        serials.ShouldBe(new[] { "SN-2" });

        // Quantity changed -> nothing skipped
        var (changedSerials, changedBatches) = SerialBatchBundleValidationService.GetUnchangedSerialsAndBatchesForReconciliation(
            hasSerialNo: true,
            batchNo: "BATCH-A",
            currentQty: 2m,
            countedQty: 3m,
            currentBundleSerials: new[] { "SN-1", "SN-2" },
            newBundleSerials: new[] { "SN-1", "SN-2", "SN-3" });
        changedSerials.ShouldBeEmpty();
        changedBatches.ShouldBeEmpty();
    }

    #endregion

    #region PR #65502 — Next Undelivered Pick List Row for Bundle Component

    [Fact]
    public void StockReservation_SelectNextPickListRowForPackedDelivery_AdvancesPastDeliveredRows_PR65502()
    {
        var wh1 = Guid.NewGuid();
        var wh2 = Guid.NewGuid();
        var deliveredRow = new PickListPackedComponentRow(Guid.NewGuid(), wh1, "B1", null, PickedQty: 5m, DeliveredQty: 5m);
        var pendingRow = new PickListPackedComponentRow(Guid.NewGuid(), wh2, "B2", null, PickedQty: 5m, DeliveredQty: 2m);

        var chosen = StockReservationManager.SelectNextPickListRowForPackedDelivery(new[] { deliveredRow, pendingRow });
        chosen.ShouldNotBeNull();
        chosen.Value.WarehouseId.ShouldBe(wh2);

        // Falls back to first row when all rows are already delivered
        var allDelivered = StockReservationManager.SelectNextPickListRowForPackedDelivery(new[] { deliveredRow });
        allDelivered.ShouldNotBeNull();
        allDelivered.Value.WarehouseId.ShouldBe(wh1);
    }

    #endregion

    #region PR #65408 — Reconcile Serial & Batch Item With Reserved Stock

    [Fact]
    public void StockReconciliation_GetReservedStockToKeepDuringSle_NetsCountedQtyOnOutwardLeg_PR65408()
    {
        // Reserved 10, reconciliation counts 8 -> outward leg only needs to keep max(10 - 8, 0) = 2
        StockReconciliation.GetReservedStockToKeepDuringSle(
            reservedStock: 10m,
            voucherType: "Stock Reconciliation",
            actualQty: -10m,
            reconciliationCountedQty: 8m).ShouldBe(2m);

        // Counted qty >= reserved -> outward leg keeps 0
        StockReconciliation.GetReservedStockToKeepDuringSle(
            reservedStock: 10m,
            voucherType: "StockReconciliation",
            actualQty: -10m,
            reconciliationCountedQty: 12m).ShouldBe(0m);

        // Non-reconciliation outward voucher still keeps full reserved stock
        StockReconciliation.GetReservedStockToKeepDuringSle(
            reservedStock: 10m,
            voucherType: "Delivery Note",
            actualQty: -5m,
            reconciliationCountedQty: 8m).ShouldBe(10m);
    }

    #endregion

    #region PR #65382 — Do Not Make Empty Delivery From Pick List

    [Fact]
    public void StockReservation_FilterNonEmptyPickListDeliveries_DropsEmptyAndThrowsWhenNoneLeft_PR65382()
    {
        var kept = StockReservationManager.FilterNonEmptyPickListDeliveries(
            new[] { (Name: "DN-EMPTY", Items: 0), (Name: "DN-OK", Items: 2) },
            d => d.Items);
        kept.Count.ShouldBe(1);
        kept[0].Name.ShouldBe("DN-OK");

        var ex = Should.Throw<BusinessException>(() =>
            StockReservationManager.FilterNonEmptyPickListDeliveries(
                new[] { (Name: "DN-EMPTY", Items: 0) },
                d => d.Items));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Nothing picked in this Pick List is left to deliver.");
    }

    #endregion

    #region PR #65506 — Block Recreate Stock Ledgers When Voucher Has Bundles Without SLEs

    [Fact]
    public void RepostItemValuation_CollectVoucherItemCodesForRecreateCheck_IncludesActiveBundles_PR65506()
    {
        var items = RepostItemValuation.CollectVoucherItemCodesForRecreateCheck(
            sleItemCodes: Array.Empty<string?>(),
            voucherBundles: new (string? ItemCode, bool IsSubmitted, bool IsCancelled)[]
            {
                ("ITEM-SERIAL", true, false),
                ("ITEM-CANCELLED", true, true),
                ("ITEM-DRAFT", false, false),
            });

        items.ShouldBe(new[] { "ITEM-SERIAL" });
    }

    #endregion
}
