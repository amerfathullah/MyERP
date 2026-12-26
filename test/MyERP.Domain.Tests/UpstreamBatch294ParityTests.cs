using System;
using System.Collections.Generic;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 294 upstream ERPNext fixes:
/// - PR #72324 (stock_reconciliation.py): round positive row qty to precision; leave blank null &amp; negative unrounded
/// - PR #72280 (stock_ledger.py): shift later quantities by actual_qty on both submit and cancel for bundle reconciliations
/// - PR #71989 (job_card/mapper.py): subcontracting PO from Job Card deducts qty already open on POs
/// - PR #72245 (subcontracting_inward_controller.py): aggregate own BOM material across split warehouses without double billing
/// - PR #72188 (purchase_receipt/services/billing_status.py): scope invoiced qty per receipt &amp; support validate_over_billing flag
/// - PR #72706 (serial_batch_bundle/availability/serial_nos.py): check batch expiry inline when auto-picking serials
/// </summary>
public class UpstreamBatch294ParityTests
{
    #region PR #72324 & PR #72280 — Stock Reconciliation Row Qty Rounding & Bundle Cancel Shift

    [Fact]
    public void StockReconciliation_RoundsPositiveQtyOnlyAndShiftsBundleCancelByActualQty_PR72324_PR72280()
    {
        // PR #72324
        StockReconciliation.RoundReconciliationRowQty(null).ShouldBeNull();
        StockReconciliation.RoundReconciliationRowQty(0m).ShouldBe(0m);
        StockReconciliation.RoundReconciliationRowQty(5.12346m, qtyPrecision: 4).ShouldBe(5.1235m);
        // Tiny negative qty stays negative so validation catches it instead of rounding to 0
        StockReconciliation.RoundReconciliationRowQty(-0.00001m, qtyPrecision: 4).ShouldBe(-0.00001m);

        // PR #72280: bundle reconciliation uses actualQty on BOTH submit and cancel (never previousQtyAfterTransaction)
        StockReconciliation.CalculateStockReconciliationQtyShift(
            hasSerialAndBatchBundle: true,
            isAdjustmentEntry: false,
            isCancelled: true,
            actualQty: -3m,
            qtyAfterTransaction: 7m,
            previousQtyAfterTransaction: 10m).ShouldBe(-3m);

        StockReconciliation.CalculateStockReconciliationQtyShift(
            hasSerialAndBatchBundle: true,
            isAdjustmentEntry: false,
            isCancelled: false,
            actualQty: 4m,
            qtyAfterTransaction: 14m,
            previousQtyAfterTransaction: 10m).ShouldBe(4m);

        // Non-bundle balance-reset cancellation still shifts by qtyAfterTransaction - previousQtyAfterTransaction
        StockReconciliation.CalculateStockReconciliationQtyShift(
            hasSerialAndBatchBundle: false,
            isAdjustmentEntry: false,
            isCancelled: true,
            actualQty: 0m,
            qtyAfterTransaction: 8m,
            previousQtyAfterTransaction: 5m).ShouldBe(3m);
    }

    #endregion

    #region PR #71989 — Subcontracting PO from Job Card Deducts Already Ordered Qty

    [Fact]
    public void JobCard_SubcontractingPoDeductsOpenPoQtyAndHandlesClosedSco_PR71989()
    {
        // ForQuantity = 10, Manufactured = 2, Open PO has 5 ordered with 1 received on open SCO -> qtyToReceive = 4 -> pending = 4
        var openLines = new[]
        {
            new JobCardSubcontractPoLineSnapshot(FgItemQty: 5m, ScoOrderedQty: 5m, ScoReceivedQty: 1m, IsScoClosed: false),
        };
        JobCard.CalculatePendingSubcontractingPoQty("JC-001", forQuantity: 10m, manufacturedQty: 2m, openLines)
            .ShouldBe(4m);

        // Closed SCO settles full ScoOrderedQty (even if received_qty < qty), so qtyToReceive on that line = 0
        var closedScoLines = new[]
        {
            new JobCardSubcontractPoLineSnapshot(FgItemQty: 5m, ScoOrderedQty: 5m, ScoReceivedQty: 2m, IsScoClosed: true),
        };
        JobCard.CalculatePendingSubcontractingPoQty("JC-001", forQuantity: 10m, manufacturedQty: 2m, closedScoLines)
            .ShouldBe(8m);

        // Fully covered by existing open PO -> throws
        var coveredLines = new[]
        {
            new JobCardSubcontractPoLineSnapshot(FgItemQty: 8m, ScoOrderedQty: 0m, ScoReceivedQty: 0m, IsScoClosed: false),
        };
        var ex = Should.Throw<BusinessException>(() =>
            JobCard.CalculatePendingSubcontractingPoQty("JC-001", forQuantity: 10m, manufacturedQty: 2m, coveredLines));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("already cover the full qty");
    }

    #endregion

    #region PR #72245 — Subcontracting Inward Order Own Material Across Split Warehouses

    [Fact]
    public void SubcontractingInwardOrder_AggregatesOwnBomMaterialAcrossSplitWarehouses_PR72245()
    {
        var bomRowId = Guid.NewGuid();
        var rmItemId = Guid.NewGuid();
        var wh1 = Guid.NewGuid();
        var wh2 = Guid.NewGuid();

        var existingRows = new[]
        {
            new ScioReceivedMaterialRowSnapshot(
                RowId: bomRowId,
                RmItemId: rmItemId,
                WarehouseId: null, // BOM row has no warehouse of its own
                IsAdditionalItem: false,
                RequiredQty: 10m,
                ConsumedQty: 0m),
        };

        var consumed = new Dictionary<(Guid RmItemId, Guid WarehouseId), decimal>
        {
            [(rmItemId, wh1)] = 6m,
            [(rmItemId, wh2)] = 4m,
        };

        var (updates, newAdditional) = SubcontractingInwardOrder.AllocateOwnMaterialConsumptionAcrossWarehouses(
            existingRows, consumed);

        // Both warehouses aggregate onto the single BOM row (10m) with ZERO duplicate additional items
        updates[bomRowId].ShouldBe(10m);
        newAdditional.ShouldBeEmpty();

        // Cancel validation: BOM row RequiredQty = 10, ConsumedQty = 12, BilledQty = 11 -> cancelling 2 leaves max(10, 10) = 10 < 11 -> throws
        var ownRowsForCancel = new[]
        {
            new ScioReceivedMaterialRowSnapshot(
                RowId: bomRowId,
                RmItemId: rmItemId,
                WarehouseId: null,
                IsAdditionalItem: false,
                RequiredQty: 10m,
                ConsumedQty: 12m,
                BilledQty: 11m,
                ReturnedQty: 0m),
        };
        Should.Throw<BusinessException>(() =>
            SubcontractingInwardOrder.ValidateCancelOwnMaterialConsumption(
                ownRowsForCancel,
                new[] { (1, rmItemId, "RM-OWN", (Guid?)wh2, 2m) }));

        // Cancelling 1 leaves max(10, 11) = 11 >= 11 -> allowed
        SubcontractingInwardOrder.ValidateCancelOwnMaterialConsumption(
            ownRowsForCancel,
            new[] { (1, rmItemId, "RM-OWN", (Guid?)wh2, 1m) });
    }

    #endregion

    #region PR #72188 — Purchase Receipt Billing Status Scoped Invoiced Qty & Over-Billing Flag

    [Fact]
    public void PurchaseReceiptBilling_ScopesInvoicedQtyAndRespectsValidateOverBillingFlag_PR72188()
    {
        var row1 = Guid.NewGuid();
        var row2 = Guid.NewGuid();
        var otherReceiptRow = Guid.NewGuid();
        var piItemId = Guid.NewGuid();

        var sharedInvoicedMap = new Dictionary<Guid, decimal>
        {
            [row1] = 4m,
            [otherReceiptRow] = 99m,
        };

        var scoped = PurchaseReceiptManager.FilterReceiptInvoicedQuantities(
            new[]
            {
                (row1, 10m, (Guid?)null),
                (row2, 5m, (Guid?)piItemId), // direct PI-linked row uses its own qty
            },
            sharedInvoicedMap);

        scoped.Count.ShouldBe(2);
        scoped[row1].ShouldBe(4m);
        scoped[row2].ShouldBe(5m);
        scoped.ContainsKey(otherReceiptRow).ShouldBeFalse();

        // Over-billing throws during normal validation when exceeding allowance without role
        Should.Throw<BusinessException>(() =>
            PurchaseReceiptManager.ValidateReceiptRowOverBilling(
                itemAmount: 100m,
                rejectedAmount: 0m,
                billedAmount: 120m,
                overBillingAllowance: 5m,
                hasOverBillRole: false,
                validateOverBilling: true));

        // Repair mode (validateOverBilling: false) skips throwing so over-billed receipts can be repaired
        PurchaseReceiptManager.ValidateReceiptRowOverBilling(
            itemAmount: 100m,
            rejectedAmount: 0m,
            billedAmount: 120m,
            overBillingAllowance: 5m,
            hasOverBillRole: false,
            validateOverBilling: false);
    }

    #endregion

    #region PR #72706 — Inline Batch Expiry Check When Auto-Picking Serials

    [Fact]
    public void SerialAutoPick_ChecksBatchExpiryInlineCoalescingNullExpiry_PR72706()
    {
        var postingDate = new DateTime(2026, 12, 26);
        var candidates = new[]
        {
            new SerialBatchExpiryCandidate("SN-EXPIRED", "B-OLD", new DateTime(2026, 12, 25)),
            new SerialBatchExpiryCandidate("SN-TODAY", "B-TODAY", new DateTime(2026, 12, 26)),
            new SerialBatchExpiryCandidate("SN-FUTURE", "B-NEW", new DateTime(2027, 1, 15)),
            new SerialBatchExpiryCandidate("SN-NO-EXPIRY", "B-PERM", null),
            new SerialBatchExpiryCandidate("SN-NO-BATCH", null, null),
        };

        var filtered = SerialBatchBundleValidationService.FilterSerialsExcludingExpiredBatches(
            candidates, postingDate, excludeExpiredBatches: true);
        filtered.Count.ShouldBe(4);
        filtered.ShouldNotContain(c => c.SerialNo == "SN-EXPIRED");
        filtered.ShouldContain(c => c.SerialNo == "SN-TODAY");
        filtered.ShouldContain(c => c.SerialNo == "SN-NO-EXPIRY");
        filtered.ShouldContain(c => c.SerialNo == "SN-NO-BATCH");

        // When excludeExpiredBatches is false, all serials remain
        SerialBatchBundleValidationService.FilterSerialsExcludingExpiredBatches(
            candidates, postingDate, excludeExpiredBatches: false).Count.ShouldBe(5);
    }

    #endregion
}
