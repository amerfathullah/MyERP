using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 319):
/// - PR #63056 (49d50fb7e5): Record only applied early-payment term discounts backed by discount deductions
/// - PR #63177 (27962c0db5): Keep packed item warehouses on bundle returns and amendments
/// - PR #63248 (30665ef095): Cap Job Card Material Request demand at pending required qty
/// - PR #63183 (2fc8053f67): Skip serial numbers reserved for other vouchers in Pick List locations
/// - PR #62494 (438dfcf102): POS Closing Entry missing session invoice validation, cancel-failure Failed status, and Failed-only retry guard
/// </summary>
public class UpstreamBatch319ParityTests
{
    [Fact]
    public void PaymentEntry_CalculateAppliedPaymentTermDiscount_RecordsOnlyDeductedDiscount()
    {
        var discountAcctId = Guid.NewGuid();
        var otherAcctId = Guid.NewGuid();
        var dedId = Guid.NewGuid();
        var eligibleAccounts = new HashSet<Guid> { discountAcctId };
        var discountDate = new DateTime(2026, 12, 15);

        // No matching deduction -> even though 10% early discount is configured, applied discount is 0!
        var remainingNone = new Dictionary<Guid, decimal>();
        PaymentEntry.CalculateAppliedPaymentTermDiscount(
            PaymentType.Receive,
            effectivePaymentDate: new DateTime(2026, 12, 10),
            termDiscountDate: discountDate,
            termDiscountType: "Percentage",
            termDiscountValue: 10m,
            existingTermDiscountedAmount: 0m,
            invoiceGrandTotal: 1000m,
            invoiceConversionRate: 1m,
            allocatedAmountInTransactionCurrency: 1000m,
            deductions: new[] { (dedId, otherAcctId, 100m, false, false) },
            eligibleDiscountAccountIds: eligibleAccounts,
            remainingDeductionsById: remainingNone).ShouldBe(0m);

        // Matching deduction of 60 (out of 100 eligible) -> records 60 and drains deduction pool
        var remainingPool = new Dictionary<Guid, decimal>();
        var applied = PaymentEntry.CalculateAppliedPaymentTermDiscount(
            PaymentType.Receive,
            effectivePaymentDate: new DateTime(2026, 12, 10),
            termDiscountDate: discountDate,
            termDiscountType: "Percentage",
            termDiscountValue: 10m,
            existingTermDiscountedAmount: 0m,
            invoiceGrandTotal: 1000m,
            invoiceConversionRate: 1m,
            allocatedAmountInTransactionCurrency: 1000m,
            deductions: new[] { (dedId, discountAcctId, 60m, false, false) },
            eligibleDiscountAccountIds: eligibleAccounts,
            remainingDeductionsById: remainingPool);
        applied.ShouldBe(60m);
        remainingPool[dedId].ShouldBe(0m);

        // Past discount date -> returns 0 even with deduction
        PaymentEntry.CalculateAppliedPaymentTermDiscount(
            PaymentType.Receive,
            effectivePaymentDate: new DateTime(2026, 12, 16),
            termDiscountDate: discountDate,
            termDiscountType: "Percentage",
            termDiscountValue: 10m,
            existingTermDiscountedAmount: 0m,
            invoiceGrandTotal: 1000m,
            invoiceConversionRate: 1m,
            allocatedAmountInTransactionCurrency: 1000m,
            deductions: new[] { (dedId, discountAcctId, 100m, false, false) },
            eligibleDiscountAccountIds: eligibleAccounts,
            remainingDeductionsById: new Dictionary<Guid, decimal>()).ShouldBe(0m);
    }

    [Fact]
    public void PickListManager_ReturnAndAmendedPackedItemWarehouses_FollowPR63177()
    {
        var packedRowId = Guid.NewGuid();
        var parentItemId = Guid.NewGuid();
        var compItemId = Guid.NewGuid();
        var origDetailId = Guid.NewGuid();
        var origWhId = Guid.NewGuid();
        var returnWhId = Guid.NewGuid();

        var source = new[] { (packedRowId, parentItemId, compItemId, origDetailId, 4m, (Guid?)origWhId) };
        var idxMap = new Dictionary<Guid, int> { [origDetailId] = 1 };

        // Without default return warehouse -> preserves original packed row warehouse and negates qty
        var kept = PickListManager.MapReturnPackedItemRows(source, idxMap, defaultSalesReturnWarehouseId: null);
        kept[0].Qty.ShouldBe(-4m);
        kept[0].TargetParentRowIdx.ShouldBe(1);
        kept[0].WarehouseId.ShouldBe(origWhId);

        // With default return warehouse -> overrides warehouse
        var overridden = PickListManager.MapReturnPackedItemRows(source, idxMap, defaultSalesReturnWarehouseId: returnWhId);
        overridden[0].WarehouseId.ShouldBe(returnWhId);

        // Amendment maps cancelled parent row name to numeric idx so copied packed row keeps its warehouse
        var cancelledMap = new Dictionary<string, string> { ["DN-ITEM-001"] = "1" };
        PickListManager.ResolveAmendedPackedRowKey(parentItemId, compItemId, "DN-ITEM-001", cancelledMap)
            .ShouldBe((parentItemId, compItemId, "1"));
    }

    [Fact]
    public void JobCard_ValidateIncomingMaterialRequestDemand_CapsAtPendingRequiredQty()
    {
        var jcItemId = Guid.NewGuid();
        var jcItems = new[] { (jcItemId, "RM-STEEL", "Kg", 10m) };
        var alreadyRequested = new Dictionary<Guid, decimal> { [jcItemId] = 6m };

        // Requesting 4 more (total 10 == required 10) -> passes
        Should.NotThrow(() => JobCard.ValidateIncomingMaterialRequestDemand(
            "JC-319", jcItems, alreadyRequested, new[] { (jcItemId, 4m) }));

        // Requesting 5 more (total 11 > required 10) -> throws naming pending 4 Kg
        var ex = Should.Throw<BusinessException>(() => JobCard.ValidateIncomingMaterialRequestDemand(
            "JC-319", jcItems, alreadyRequested, new[] { (jcItemId, 5m) }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["pendingQty"].ShouldBe(4m);
        ex.Data["detail"]!.ToString()!.ShouldContain("4 Kg of RM-STEEL");
    }

    [Fact]
    public void PickListManager_RemoveSerialNosReservedForOtherVouchers_SkipsForeignReservedSerials()
    {
        var ownSoId = Guid.NewGuid();
        var otherSoId = Guid.NewGuid();
        var wh1 = Guid.NewGuid();
        var wh2 = Guid.NewGuid();

        var locations = new[]
        {
            new PickLocationAllocation { WarehouseId = wh1, Qty = 3m, SerialNumbers = new List<string> { "SN-1", "SN-2", "SN-3" } },
            new PickLocationAllocation { WarehouseId = wh2, Qty = 1m, SerialNumbers = new List<string> { "SN-4" } },
        };

        var reserved = new[]
        {
            ("SN-1", ownSoId),   // reserved for own voucher -> KEEP
            ("SN-2", otherSoId), // reserved for another voucher -> DROP
            ("SN-4", otherSoId), // empties wh2 -> DROP entire wh2 location
        };

        var filtered = PickListManager.RemoveSerialNosReservedForOtherVouchers(
            locations, reserved, new HashSet<Guid> { ownSoId });

        filtered.Count.ShouldBe(1);
        filtered[0].WarehouseId.ShouldBe(wh1);
        filtered[0].Qty.ShouldBe(2m);
        filtered[0].SerialNumbers.ShouldBe(new[] { "SN-1", "SN-3" });
    }

    [Fact]
    public void PosClosingEntry_SessionInvoicesFailureStatusAndRetryGuards_FollowPR62494()
    {
        // All session invoices included -> passes
        Should.NotThrow(() => PosClosingEntry.ValidateSessionInvoicesIncluded(
            new HashSet<string> { "POS-1", "POS-2" },
            new[] { "POS-1", "POS-2" }));

        // Missing 12 session invoices -> throws listing first 10 + "and 2 more"
        var all12 = new List<string>();
        for (var i = 1; i <= 12; i++) all12.Add($"POS-{i}");
        var missingEx = Should.Throw<BusinessException>(() =>
            PosClosingEntry.ValidateSessionInvoicesIncluded(new HashSet<string>(), all12));
        missingEx.Data["missingCount"].ShouldBe(12);
        missingEx.Data["detail"]!.ToString()!.ShouldContain("and 2 more");

        // Failure status after merge: draft -> null; cancel (docstatus 2) -> Failed; submit (docstatus 1) -> fallback
        PosClosingEntry.ResolveStatusAfterMergeFailure(0, PosClosingStatus.Failed).ShouldBeNull();
        PosClosingEntry.ResolveStatusAfterMergeFailure(2, PosClosingStatus.Submitted).ShouldBe(PosClosingStatus.Failed);
        PosClosingEntry.ResolveStatusAfterMergeFailure(1, PosClosingStatus.Failed).ShouldBe(PosClosingStatus.Failed);

        // Retry allowed only when docstatus > 0 and status == Failed
        Should.NotThrow(() => PosClosingEntry.ValidateCanRetryFailedEntry(1, PosClosingStatus.Failed));
        Should.NotThrow(() => PosClosingEntry.ValidateCanRetryFailedEntry(2, PosClosingStatus.Failed));
        Should.Throw<BusinessException>(() => PosClosingEntry.ValidateCanRetryFailedEntry(0, PosClosingStatus.Failed));
        Should.Throw<BusinessException>(() => PosClosingEntry.ValidateCanRetryFailedEntry(1, PosClosingStatus.Submitted));
    }
}
