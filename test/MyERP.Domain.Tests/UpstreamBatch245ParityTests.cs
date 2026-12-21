using System;
using System.Collections.Generic;
using MyERP.Core;
using MyERP.CRM.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch245ParityTests
{
    [Fact]
    public void PurchaseInvoice_LeavesReceiptNeutralDebitNotesOutOfPurchaseReceiptBilling_CommitsB2b7689e_80abaf83()
    {
        // Normal invoice + receipt-neutral debit note (UpdateBilledAmountInPurchaseReceipt = false)
        // Neutral debit note must NOT reduce billed qty/amount on a normal PR (no room freed for over-billing)
        var rows = new (decimal Qty, decimal Amount, bool IsReturn, bool UpdateBilledAmountInPurchaseReceipt)[]
        {
            (10m, 1000m, false, false),
            (-4m, -400m, true, false), // receipt-neutral debit note -> excluded
        };

        var (billedQty, billedAmt) = PurchaseInvoice.CalculateReceiptBilledTotalsExcludingNeutralDebitNotes(rows, isPurchaseReturnRow: false);
        billedQty.ShouldBe(10m);
        billedAmt.ShouldBe(1000m);

        // Receipt-touching debit note (UpdateBilledAmountInPurchaseReceipt = true) DOES reduce billed qty/amount
        var touchingRows = new (decimal Qty, decimal Amount, bool IsReturn, bool UpdateBilledAmountInPurchaseReceipt)[]
        {
            (10m, 1000m, false, false),
            (-4m, -400m, true, true),
        };

        var (reducedQty, reducedAmt) = PurchaseInvoice.CalculateReceiptBilledTotalsExcludingNeutralDebitNotes(touchingRows, isPurchaseReturnRow: false);
        reducedQty.ShouldBe(6m);
        reducedAmt.ShouldBe(600m);

        // Against a Purchase Return row, even a debit note with flag off counts toward billing the return (00a2402839)
        PurchaseInvoice.CountsTowardPurchaseReceiptBilling(isReturn: true, updateBilledAmountInPurchaseReceipt: false, isPurchaseReturnRow: true)
            .ShouldBeTrue();
    }

    [Fact]
    public void CrmNote_ResolveNoteAttribution_MatchesCopiedNotesOnlyOnSourceLead_CommitE3757ac8()
    {
        var sourceLeadId = Guid.NewGuid();
        var otherLeadId = Guid.NewGuid();
        var origAuthor = Guid.NewGuid();
        var currentUser = Guid.NewGuid();
        var origTime = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

        var dbNotes = new[]
        {
            new CrmNoteAttributionCandidate("Lead", sourceLeadId, "Called CEO", origAuthor, origTime),
            new CrmNoteAttributionCandidate("Lead", otherLeadId, "Unrelated lead note", origAuthor, origTime),
            new CrmNoteAttributionCandidate("Opportunity", sourceLeadId, "Opportunity note", origAuthor, origTime),
        };
        var sourceLeads = new HashSet<Guid> { sourceLeadId };

        // Exact match on source Lead preserves original author & timestamp
        var preserved = CrmNote.ResolveNoteAttribution("Called CEO", origAuthor, origTime, currentUser, now, sourceLeads, dbNotes);
        preserved.ShouldBe((origAuthor, origTime));

        // Identical note on an UNRELATED Lead is NOT trusted -> stamped with current user & now
        var unrelated = CrmNote.ResolveNoteAttribution("Unrelated lead note", origAuthor, origTime, currentUser, now, sourceLeads, dbNotes);
        unrelated.ShouldBe((currentUser, now));

        // Note on non-Lead parent type is NOT trusted
        var nonLead = CrmNote.ResolveNoteAttribution("Opportunity note", origAuthor, origTime, currentUser, now, sourceLeads, dbNotes);
        nonLead.ShouldBe((currentUser, now));

        // Fresh user note with no supplied attribution gets current user & now
        var fresh = CrmNote.ResolveNoteAttribution("New note", null, null, currentUser, now, sourceLeads, dbNotes);
        fresh.ShouldBe((currentUser, now));
    }

    [Fact]
    public void StockReconciliation_DropsEmptyUnchangedStandardCostSerialRowsBeforeBundleCheck_CommitsF1be2f12_Cdd52d51()
    {
        // Row 1: empty standard-cost serial item with no prior SLE and qty=0, rate=100 (matches standard cost) -> dropped as unchanged (no bundle required!)
        // Row 2: changed non-serial item -> kept
        var rows = new List<StockReconciliationRowValidationInput>
        {
            new("SER-STD-1", Qty: 0m, ValuationRate: 100m, BookQty: 0m, BookValuationRate: 0m, HasPreviousSle: false, StrandedStockValue: 0m,
                HasSerialNo: true, HasBatchNo: false, IsStandardCostItem: true, StandardCostRate: 100m,
                UseSerialBatchFields: false, ReconcileAllSerialBatch: false, SerialAndBatchBundleId: null),
            new("PLAIN-1", Qty: 7m, ValuationRate: 50m, BookQty: 5m, BookValuationRate: 50m, HasPreviousSle: true, StrandedStockValue: 0m,
                HasSerialNo: false, HasBatchNo: false, IsStandardCostItem: false, StandardCostRate: null,
                UseSerialBatchFields: false, ReconcileAllSerialBatch: false, SerialAndBatchBundleId: null),
        };

        var kept = StockReconciliation.FilterUnchangedAndValidateSerialBatchBundles(rows);
        kept.Count.ShouldBe(1);
        kept[0].ItemCode.ShouldBe("PLAIN-1");

        // Explicit rate change on qty=0 (rate=50 != standardCost 100) is NOT dropped -> triggers missing Serial and Batch Bundle validation!
        var changedEmptySerial = new List<StockReconciliationRowValidationInput>
        {
            new("SER-STD-1", Qty: 0m, ValuationRate: 50m, BookQty: 0m, BookValuationRate: 0m, HasPreviousSle: false, StrandedStockValue: 0m,
                HasSerialNo: true, HasBatchNo: false, IsStandardCostItem: true, StandardCostRate: 100m,
                UseSerialBatchFields: false, ReconcileAllSerialBatch: false, SerialAndBatchBundleId: null),
        };
        var ex = Should.Throw<BusinessException>(() => StockReconciliation.FilterUnchangedAndValidateSerialBatchBundles(changedEmptySerial));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Serial and Batch Bundle");

        // Only unchanged rows -> throws empty reconciliation ValidationFailed
        var onlyUnchanged = new List<StockReconciliationRowValidationInput> { rows[0] };
        Should.Throw<BusinessException>(() => StockReconciliation.FilterUnchangedAndValidateSerialBatchBundles(onlyUnchanged))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }
}
