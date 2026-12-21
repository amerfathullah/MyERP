using System;
using System.Collections.Generic;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 275 upstream ERPNext fixes:
/// - PR #65432 (purchase_receipt/services/billing_status.py): avoid false over-billing rejection at exact allowance limit due to intermediate ratio rounding
/// - PR #65434 (pick_list/mapper.py): skip delivery creation for non-SO Pick List rows once already delivered
/// - PRs #65435 &amp; #65379 (selling_controller.py): remove already-delivered serials and batch qty when duplicating Pick List bundles for next delivery
/// - PR #65378 (pick_list/mapper.py): copy only untransferred in-stock serial numbers to the next Stock Entry from a Pick List
/// - PR #65380 (serial_and_batch_summary.py &amp; valuation_adjustment.py): exclude Pick List bundles from summary (unless explicitly filtered) and valuation ledger lots
/// </summary>
public class UpstreamBatch275ParityTests
{
    #region PR #65432 — Exact Over-Billing Allowance Limit

    [Fact]
    public void PurchaseReceipt_ValidateOverBillingAllowance_AllowsExactLimitAndRejectsExcess_PR65432()
    {
        // Billable = 100, billed = 105.50 -> 5.50% over-billed; allowance = 5.50% -> exact limit passes!
        Should.NotThrow(() => PurchaseReceiptManager.ValidateOverBillingAllowance(
            "PRI-001", "ITEM-A", billedAmount: 105.50m, billableAmount: 100m, overBillingAllowancePercent: 5.50m));

        // Billed = 100.49 on 100 -> 0.49% <= 0.50% allowance -> passes (previously ratio 1.0049 rounded differently)
        Should.NotThrow(() => PurchaseReceiptManager.ValidateOverBillingAllowance(
            "PRI-001", "ITEM-A", billedAmount: 100.49m, billableAmount: 100m, overBillingAllowancePercent: 0.50m));

        // Billed = 106.00 on 100 -> 6.00% > 5.50% allowance -> throws with 0.5% excess
        var ex = Should.Throw<BusinessException>(() => PurchaseReceiptManager.ValidateOverBillingAllowance(
            "PRI-001", "ITEM-A", billedAmount: 106.00m, billableAmount: 100m, overBillingAllowancePercent: 5.50m));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("0.5");

        // Role allowed to over-bill bypasses check
        Should.NotThrow(() => PurchaseReceiptManager.ValidateOverBillingAllowance(
            "PRI-001", "ITEM-A", billedAmount: 150m, billableAmount: 100m, overBillingAllowancePercent: 0m, hasRoleAllowedToOverBill: true));
    }

    #endregion

    #region PR #65434 — Skip Delivered Non-SO Pick List Rows

    [Fact]
    public void StockReservation_HasUndeliveredPickListRowsWithoutSalesOrder_SkipsFullyDeliveredRows_PR65434()
    {
        // Non-SO row already fully delivered -> false
        StockReservationManager.HasUndeliveredPickListRowsWithoutSalesOrder(new (Guid?, decimal, decimal)[]
        {
            (null, 5m, 5m),
            (Guid.NewGuid(), 10m, 0m),
        }).ShouldBeFalse();

        // Non-SO row still has pending qty -> true
        StockReservationManager.HasUndeliveredPickListRowsWithoutSalesOrder(new (Guid?, decimal, decimal)[]
        {
            (null, 5m, 2m),
        }).ShouldBeTrue();
    }

    #endregion

    #region PRs #65435 & #65379 — Remove Delivered Entries From Duplicated Pick List Bundle

    [Fact]
    public void SerialBatch_RemoveDeliveredEntriesFromPickListBundle_DropsDeliveredSerialsAndBatchQty_PR65435_PR65379()
    {
        var bundleEntries = new[]
        {
            new PickListBundleEntry("SN-1", null, -1m),
            new PickListBundleEntry("SN-2", null, -1m),
            new PickListBundleEntry(null, "BATCH-A", -10m),
            new PickListBundleEntry(null, "BATCH-B", -4m),
        };
        var priorDelivered = new[]
        {
            new PickListBundleEntry("SN-1", null, -1m),
            new PickListBundleEntry(null, "BATCH-A", -6m),
            new PickListBundleEntry(null, "BATCH-B", -4m),
        };

        var remaining = SerialBatchBundleValidationService.RemoveDeliveredEntriesFromPickListBundle(
            bundleEntries, priorDelivered);

        remaining.Count.ShouldBe(2);
        remaining[0].ShouldBe(new PickListBundleEntry("SN-2", null, -1m));
        remaining[1].ShouldBe(new PickListBundleEntry(null, "BATCH-A", -4m));
    }

    #endregion

    #region PR #65378 — Untransferred In-Stock Serial Nos for Next Pick List Stock Entry

    [Fact]
    public void StockReservation_GetPendingSerialNosForPickListTransfer_FiltersToInStockAndCapsAtPendingQty_PR65378()
    {
        var inStock = new HashSet<string>(StringComparer.Ordinal) { "SN-2", "SN-3", "SN-4" };
        var pending = StockReservationManager.GetPendingSerialNosForPickListTransfer(
            rowSerialNos: new[] { "SN-1", "SN-2", "SN-3", "SN-4" },
            serialNosInStock: inStock,
            pendingStockQty: 2m);

        pending.ShouldBe(new[] { "SN-2", "SN-3" });
    }

    #endregion

    #region PR #65380 — Exclude Pick List Bundles From Summary Report & Valuation Ledger Lots

    [Fact]
    public void SerialBatch_ExcludesPickListBundlesFromDefaultSummaryAndValuationLots_PR65380()
    {
        SerialBatchBundleValidationService.ShouldIncludeBundleInSummaryReport("Pick List", null).ShouldBeFalse();
        SerialBatchBundleValidationService.ShouldIncludeBundleInSummaryReport("Pick List", "Pick List").ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldIncludeBundleInSummaryReport("Delivery Note", null).ShouldBeTrue();

        SerialBatchBundleValidationService.ShouldIncludeBundleInValuationLedgerLots("Pick List").ShouldBeFalse();
        SerialBatchBundleValidationService.ShouldIncludeBundleInValuationLedgerLots("Stock Entry").ShouldBeTrue();
    }

    #endregion
}
