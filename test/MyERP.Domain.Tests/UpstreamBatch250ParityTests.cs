using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch250ParityTests
{
    [Fact]
    public void Budget_ShouldValidateBudgetForGlRows_SkipsExpenseReducingOrZeroVouchers_PR71700()
    {
        // Credit/refund/reversal reduces expense -> allowed even when budget is already exceeded
        BudgetValidationService.ShouldValidateBudgetForGlRows(
            new[] { (Debit: 0m, Credit: 500m) }).ShouldBeFalse();

        BudgetValidationService.ShouldValidateBudgetForGlRows(
            new[] { (Debit: 200m, Credit: 200m) }).ShouldBeFalse();

        BudgetValidationService.ShouldValidateBudgetForGlRows(
            new[] { (Debit: 100m, Credit: 350m) }).ShouldBeFalse();

        // Net positive expense increase -> must run budget validation
        BudgetValidationService.ShouldValidateBudgetForGlRows(
            new[] { (Debit: 400m, Credit: 100m) }).ShouldBeTrue();
    }

    [Fact]
    public void Budget_CalculateUnbilledPurchaseOrderBudgetAmount_UsesNetAmountAfterAdditionalDiscount_PR70723()
    {
        // PO row amount 1000, additional 10% discount -> base_net_amount = 900, billed 400 -> unbilled share = 600 * 900 / 1000 = 540
        var unbilled = BudgetValidationService.CalculateUnbilledPurchaseOrderBudgetAmount(
            rowAmount: 1000m,
            rowBilledAmount: 400m,
            rowBaseNetAmount: 900m,
            orderExchangeRate: 1m);

        unbilled.ShouldBe(540m);

        // Foreign currency row (rate 4.5): amount 100, base_net_amount after discount = 405, billed 0 -> 405
        var fxUnbilled = BudgetValidationService.CalculateUnbilledPurchaseOrderBudgetAmount(
            rowAmount: 100m,
            rowBilledAmount: 0m,
            rowBaseNetAmount: 405m,
            orderExchangeRate: 4.5m);

        fxUnbilled.ShouldBe(405m);

        // Guard when rowAmount == 0 (e.g. debit/return left billed negative): fallback to (0 - billed) * exchangeRate
        var zeroRowFallback = BudgetValidationService.CalculateUnbilledPurchaseOrderBudgetAmount(
            rowAmount: 0m,
            rowBilledAmount: -50m,
            rowBaseNetAmount: 0m,
            orderExchangeRate: 2m);

        zeroRowFallback.ShouldBe(100m);
    }

    [Fact]
    public void SerialBatch_PurchaseReturnCannotConsumeBatchReservedForSalesOrder_PR71876()
    {
        var batchId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var salesOrderId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);

        var rows = new[]
        {
            new OutwardBatchRowUsage(batchId, warehouseId, Qty: -5m, LinkedOrderIds: null)
        };
        var reservations = new[]
        {
            new ReservedBatchAllocationSnapshot(
                VoucherId: salesOrderId,
                BatchId: batchId,
                WarehouseId: warehouseId,
                ReservedQty: 10m,
                DeliveredQty: 0m)
        };
        var balances = new Dictionary<(Guid, Guid), decimal>
        {
            [(batchId, warehouseId)] = 5m // After PR return of 5 from 10, only 5 left while 10 reserved
        };

        var exReceipt = Should.Throw<BusinessException>(() =>
            SerialBatchBundleValidationService.ValidateReservedBatchConflictByRow(
                "PurchaseReceipt",
                now,
                now,
                rows,
                reservations,
                balances));
        exReceipt.Code.ShouldBe(MyERPDomainErrorCodes.InsufficientStock);

        var exInvoice = Should.Throw<BusinessException>(() =>
            SerialBatchBundleValidationService.ValidateReservedBatchConflictByRow(
                "PurchaseInvoice",
                now,
                now,
                rows,
                reservations,
                balances));
        exInvoice.Code.ShouldBe(MyERPDomainErrorCodes.InsufficientStock);
    }

    [Fact]
    public void SerialBatch_MultiOrderDeliveryNoteIntersectsOwnVouchersPerBatchWarehouse_PR71865()
    {
        var batchId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var so1 = Guid.NewGuid();
        var so2 = Guid.NewGuid();
        var now = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);

        // DN has row 1 linked to SO-1 and row 2 linked to SO-2, both consuming the same reserved batch.
        // Intersection of {SO-1} and {SO-2} is empty -> SO-1's reservation cannot be ignored.
        var multiOrderRows = new[]
        {
            new OutwardBatchRowUsage(batchId, warehouseId, Qty: -3m, LinkedOrderIds: new[] { so1 }),
            new OutwardBatchRowUsage(batchId, warehouseId, Qty: -4m, LinkedOrderIds: new[] { so2 })
        };

        var ownByKey = SerialBatchBundleValidationService.ResolveOwnVouchersPerOutwardBatchKey(multiOrderRows);
        ownByKey[(batchId, warehouseId)].ShouldBeEmpty();

        var reservations = new[]
        {
            new ReservedBatchAllocationSnapshot(
                VoucherId: so1,
                BatchId: batchId,
                WarehouseId: warehouseId,
                ReservedQty: 5m,
                DeliveredQty: 0m)
        };
        var balances = new Dictionary<(Guid, Guid), decimal>
        {
            [(batchId, warehouseId)] = 3m // Remaining qty < 5 reserved for SO-1
        };

        Should.Throw<BusinessException>(() =>
            SerialBatchBundleValidationService.ValidateReservedBatchConflictByRow(
                "DeliveryNote",
                now,
                now,
                multiOrderRows,
                reservations,
                balances));

        // When every outward row for (batch, warehouse) belongs to SO-1, SO-1's own reservation is excluded and passes
        var singleOrderRows = new[]
        {
            new OutwardBatchRowUsage(batchId, warehouseId, Qty: -5m, LinkedOrderIds: new[] { so1 })
        };

        Should.NotThrow(() =>
            SerialBatchBundleValidationService.ValidateReservedBatchConflictByRow(
                "DeliveryNote",
                now,
                now,
                singleOrderRows,
                reservations,
                balances));
    }

    [Fact]
    public void SerialBatch_BlocksDuplicateSerialAcrossAcceptedAndRejectedInwardBundlesOnSameRow_PR71882()
    {
        var acceptedBundleId = Guid.NewGuid();
        var rejectedBundleId = Guid.NewGuid();
        var voucherId = Guid.NewGuid();
        var rowId = Guid.NewGuid();
        var acceptedWh = Guid.NewGuid();
        var rejectedWh = Guid.NewGuid();

        var siblings = new[]
        {
            new RowInwardBundleSerialSnapshot(
                BundleId: acceptedBundleId,
                VoucherType: "PurchaseReceipt",
                VoucherId: voucherId,
                VoucherDetailId: rowId,
                WarehouseId: acceptedWh,
                WarehouseName: "Stores - TC",
                TypeOfTransaction: "Inward",
                IsSubmitted: true,
                IsCancelled: false,
                SerialNos: new[] { "SN-001", "SN-002" })
        };

        var ex = Should.Throw<BusinessException>(() =>
            SerialBatchBundleValidationService.ValidateSerialNosNotDuplicatedInSameRowInwardBundles(
                rejectedBundleId,
                "PurchaseReceipt",
                voucherId,
                rowId,
                new[] { "SN-002", "SN-003" },
                siblings));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["serialNo"]?.ToString() ?? string.Empty).ShouldBe("SN-002");

        // Distinct serials on same row pass
        Should.NotThrow(() =>
            SerialBatchBundleValidationService.ValidateSerialNosNotDuplicatedInSameRowInwardBundles(
                rejectedBundleId,
                "PurchaseReceipt",
                voucherId,
                rowId,
                new[] { "SN-003", "SN-004" },
                siblings));

        // Cancelled sibling bundle does not block
        var cancelledSiblings = new[]
        {
            siblings[0] with { IsCancelled = true }
        };
        Should.NotThrow(() =>
            SerialBatchBundleValidationService.ValidateSerialNosNotDuplicatedInSameRowInwardBundles(
                rejectedBundleId,
                "PurchaseReceipt",
                voucherId,
                rowId,
                new[] { "SN-002" },
                cancelledSiblings));
    }

    [Fact]
    public void AccountingDimension_OffsettingAmountsSwapAndDivideTransactionCurrency_PR71771()
    {
        var offset = AccountingDimensionService.CreateDimensionOffsettingAmounts(
            sourceDebit: 900m,
            sourceCredit: 0m,
            sourceDebitInTransactionCurrency: 200m,
            sourceCreditInTransactionCurrency: 0m,
            numberOfDimensions: 2);

        offset.Debit.ShouldBe(0m);
        offset.Credit.ShouldBe(450m);
        offset.DebitInAccountCurrency.ShouldBe(0m);
        offset.CreditInAccountCurrency.ShouldBe(450m);
        offset.DebitInTransactionCurrency.ShouldBe(0m);
        offset.CreditInTransactionCurrency.ShouldBe(100m);

        var creditSourceOffset = AccountingDimensionService.CreateDimensionOffsettingAmounts(
            sourceDebit: 0m,
            sourceCredit: 300m,
            sourceDebitInTransactionCurrency: 0m,
            sourceCreditInTransactionCurrency: 75m,
            numberOfDimensions: 3);

        creditSourceOffset.Debit.ShouldBe(100m);
        creditSourceOffset.Credit.ShouldBe(0m);
        creditSourceOffset.DebitInTransactionCurrency.ShouldBe(25m);
        creditSourceOffset.CreditInTransactionCurrency.ShouldBe(0m);
    }

    [Fact]
    public void AgingReport_ValidateConsolidatedReportPartyType_EnforcesReportAccountType_PR71531()
    {
        Should.NotThrow(() => AgingReportAppService.ValidateConsolidatedReportPartyType("Customer", "Receivable"));
        Should.NotThrow(() => AgingReportAppService.ValidateConsolidatedReportPartyType("Supplier", "Payable"));
        Should.NotThrow(() => AgingReportAppService.ValidateConsolidatedReportPartyType("Employee", "Payable"));
        Should.NotThrow(() => AgingReportAppService.ValidateConsolidatedReportPartyType(null, "Receivable"));

        var arMismatch = Should.Throw<BusinessException>(() =>
            AgingReportAppService.ValidateConsolidatedReportPartyType("Supplier", "Receivable"));
        arMismatch.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (arMismatch.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Receivable");

        var unknownPartyType = Should.Throw<BusinessException>(() =>
            AgingReportAppService.ValidateConsolidatedReportPartyType("Item", "Receivable"));
        unknownPartyType.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var apMismatch = Should.Throw<BusinessException>(() =>
            AgingReportAppService.ValidateConsolidatedReportPartyType("Customer", "Payable"));
        apMismatch.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (apMismatch.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Payable");
    }

    [Fact]
    public void PaymentEntry_PreservesSubmittedReferenceIndicesWhenRemovingUnallocatedRows_PR70678()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var r3 = Guid.NewGuid();
        var r4 = Guid.NewGuid();

        var rows = new[]
        {
            (ReferenceId: r1, Idx: 1, AllocatedAmount: 0m),
            (ReferenceId: r2, Idx: 2, AllocatedAmount: 150m),
            (ReferenceId: r3, Idx: 3, AllocatedAmount: 0m),
            (ReferenceId: r4, Idx: 5, AllocatedAmount: 250m)
        };

        // Draft re-indexes cleanly to 1..N
        var draftFiltered = PaymentEntry.FilterAllocatedReferencesPreservingSubmittedIndices(rows, DocumentStatus.Draft);
        draftFiltered.Count.ShouldBe(2);
        draftFiltered[0].Idx.ShouldBe(1);
        draftFiltered[1].Idx.ShouldBe(2);

        // Submitted/Posted preserves existing Idx values (2 and 5) so Exchange Gain/Loss JE row links stay intact
        var postedFiltered = PaymentEntry.FilterAllocatedReferencesPreservingSubmittedIndices(rows, DocumentStatus.Posted);
        postedFiltered.Count.ShouldBe(2);
        postedFiltered[0].Idx.ShouldBe(2);
        postedFiltered[1].Idx.ShouldBe(5);

        // Next appended row uses max(existing) + 1 so it never collides with preserved indices
        PaymentEntry.GetNextReferenceRowIndex(new[] { 2, 5 }).ShouldBe(6);
        PaymentEntry.GetNextReferenceRowIndex(Array.Empty<int>()).ShouldBe(1);
    }
}
