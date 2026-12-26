using System;
using System.Collections.Generic;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch304ParityTests
{
    #region PR #65322 — Keep Serial and Batch Entry in sync when bundle relinks to a new voucher

    [Fact]
    public void RelinkToVoucher_SyncsBundleAndChildEntriesWithoutLeakingReturnedAgainst()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var oldWhId = Guid.NewGuid();
        var newWhId = Guid.NewGuid();
        var posInvoiceId = Guid.NewGuid();
        var consolidatedSiId = Guid.NewGuid();
        var consolidatedSiRowId = Guid.NewGuid();
        var returnRefId = Guid.NewGuid();

        var bundle = new SerialAndBatchBundle(
            Guid.NewGuid(),
            companyId,
            itemId,
            oldWhId,
            BundleTransactionType.Outward,
            "PosInvoice",
            posInvoiceId,
            new DateTime(2026, 12, 1));
        bundle.AddEntry(new SerialAndBatchEntry(Guid.NewGuid(), bundle.Id, -2m, 50m, serialNo: "SN-001") { WarehouseId = oldWhId });
        bundle.AddEntry(new SerialAndBatchEntry(Guid.NewGuid(), bundle.Id, -3m, 50m, serialNo: "SN-002") { WarehouseId = oldWhId });
        bundle.Cancel();
        bundle.IsCancelled.ShouldBeTrue();

        var sync = bundle.RelinkToVoucher(
            voucherType: "SalesInvoice",
            voucherId: consolidatedSiId,
            voucherDetailId: consolidatedSiRowId,
            postingDate: new DateTime(2026, 12, 2),
            warehouseId: newWhId,
            returnedAgainstId: returnRefId);

        bundle.IsCancelled.ShouldBeFalse();
        bundle.VoucherType.ShouldBe("SalesInvoice");
        bundle.VoucherId.ShouldBe(consolidatedSiId);
        bundle.VoucherDetailId.ShouldBe(consolidatedSiRowId);
        bundle.WarehouseId.ShouldBe(newWhId);
        bundle.TotalQty.ShouldBe(-5m);

        foreach (var entry in bundle.Entries)
        {
            entry.WarehouseId.ShouldBe(newWhId);
        }

        sync.IsCancelled.ShouldBeFalse();
        sync.VoucherType.ShouldBe("SalesInvoice");
        sync.VoucherId.ShouldBe(consolidatedSiId);
        sync.HeaderReturnedAgainstId.ShouldBe(returnRefId);
        sync.EntryFieldsExcludesReturnedAgainst.ShouldBeTrue();
        sync.SyncedEntryCount.ShouldBe(2);
    }

    #endregion

    #region PR #61507 — Get pending internal Delivery Notes for Purchase Receipt

    [Fact]
    public void FilterDeliveryNotesEligibleForInternalReceipt_ConvertsReturnedStockQtyAndRespectsPermissions()
    {
        var receivingCompany = Guid.NewGuid();
        var otherCompany = Guid.NewGuid();
        var eligibleDn = Guid.NewGuid();
        var fullyReturnedDn = Guid.NewGuid();
        var bundleParentDn = Guid.NewGuid();
        var wrongCompanyDn = Guid.NewGuid();

        // Eligible: 5 Boxes (cf=10), received 2 Boxes, returned 10 Nos (= 1 Box) -> 2 Boxes pending
        DeliveryNote.CalculatePendingInternalReceiptQty(5m, 2m, 10m, 10m).ShouldBe(2m);
        // Fully accounted: 5 Boxes (cf=10), received 3 Boxes, returned 20 Nos (= 2 Boxes) -> 0 pending
        DeliveryNote.CalculatePendingInternalReceiptQty(5m, 3m, 20m, 10m).ShouldBe(0m);

        var eligible = DeliveryNote.FilterDeliveryNotesEligibleForInternalReceipt(
            receivingCompany,
            new[]
            {
                new InternalDeliveryNoteReceiptCandidate(eligibleDn, receivingCompany, true, true, false, false, 5m, 2m, 10m, 10m),
                new InternalDeliveryNoteReceiptCandidate(fullyReturnedDn, receivingCompany, true, true, false, false, 5m, 3m, 20m, 10m),
                new InternalDeliveryNoteReceiptCandidate(bundleParentDn, receivingCompany, true, true, false, true, 5m, 0m, 0m, 1m),
                new InternalDeliveryNoteReceiptCandidate(wrongCompanyDn, otherCompany, true, true, false, false, 5m, 0m, 0m, 1m),
            },
            allowedReceivingCompanyIds: new HashSet<Guid> { receivingCompany });

        eligible.ShouldBe(new List<Guid> { eligibleDn });

        // Unauthorized receiving company must throw
        Should.Throw<BusinessException>(() =>
            DeliveryNote.FilterDeliveryNotesEligibleForInternalReceipt(
                receivingCompany,
                Array.Empty<InternalDeliveryNoteReceiptCandidate>(),
                allowedReceivingCompanyIds: new HashSet<Guid> { otherCompany }));
    }

    #endregion
}
