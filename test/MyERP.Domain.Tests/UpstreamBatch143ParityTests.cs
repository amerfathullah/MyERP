using System;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch143ParityTests
{
    [Fact]
    public void PosOpeningEntry_IsOutdated_ComparesCalendarDateInSystemTimezone()
    {
        // Per ERPNext PR #71586: compare opening entry date against system timezone calendar date.
        var opening = new PosOpeningEntry(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            openingDate: new DateTime(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc),
            openingTime: new DateTime(2026, 12, 13, 8, 30, 0, DateTimeKind.Utc));

        opening.IsOutdated(new DateTime(2026, 12, 13, 23, 59, 0, DateTimeKind.Utc)).ShouldBeFalse();
        opening.IsOutdated(new DateTime(2026, 12, 14, 0, 1, 0, DateTimeKind.Utc)).ShouldBeTrue();
        PosOpeningEntry.IsOutdatedForSystemDate(
            new DateTime(2026, 12, 12, 23, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 1, 0, 0, DateTimeKind.Utc)).ShouldBeTrue();
    }

    [Fact]
    public void GrossProfit_CalculateBuyingAmountFromSoDeliveredBundles_ScalesByBilledQtyAndHandlesReturns()
    {
        // Per ERPNext PR #65284: derive unit bundle cost from SO-linked Delivery Notes and fall back
        // to positive-qty rows when net delivered qty sums to 0 after returns.
        var deliveries = new[]
        {
            new SoDeliveredBundleRow(DeliveredStockQty: 2m, DeliveredBundleCost: 100m),
            new SoDeliveredBundleRow(DeliveredStockQty: 3m, DeliveredBundleCost: 200m),
        };
        // Total delivered = 5, total cost = 300 -> unit rate = 60 -> billed 2 = 120
        GrossProfitService.CalculateBuyingAmountFromSoDeliveredBundles(2m, deliveries).ShouldBe(120m);

        // Net delivered qty cancels to 0 (+2 delivered at 100, -2 returned at -100) -> fallback positive row rate 50
        var cancelledOut = new[]
        {
            new SoDeliveredBundleRow(DeliveredStockQty: 2m, DeliveredBundleCost: 100m),
            new SoDeliveredBundleRow(DeliveredStockQty: -2m, DeliveredBundleCost: -100m),
        };
        GrossProfitService.CalculateBuyingAmountFromSoDeliveredBundles(1m, cancelledOut).ShouldBe(50m);
        GrossProfitService.CalculateBuyingAmountFromSoDeliveredBundles(0m, deliveries).ShouldBe(0m);
    }

    [Fact]
    public void StockRepostGuard_PartitionRepostPreviewEntries_SeparatesPendingAndBlockedFromActionable()
    {
        // Per ERPNext PR #71340: exclude both already-pending and blocked (e.g. closed period) items
        // from ToRepost while surfacing each in its respective list.
        var d = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var actionable = new RepostPreviewCandidate(Guid.NewGuid(), Guid.NewGuid(), d);
        var pending = new RepostPreviewCandidate(Guid.NewGuid(), Guid.NewGuid(), d, PendingRepostRef: "RIV-0001");
        var blocked = new RepostPreviewCandidate(Guid.NewGuid(), Guid.NewGuid(), d, BlockedReason: "Accounting period is closed");

        var result = StockRepostGuardService.PartitionRepostPreviewEntries(new[] { actionable, pending, blocked });

        result.ToRepost.ShouldBe(new[] { actionable });
        result.Pending.ShouldBe(new[] { pending });
        result.Blocked.ShouldBe(new[] { blocked });
    }

    [Fact]
    public void MaterialRequest_ShouldMapExpenseAccountToPurchaseOrder_OnlyForNonSubcontractedPurchase()
    {
        // Per ERPNext PR #71433: expense_account applies only to Purchase MRs and is skipped on subcontracted POs.
        MaterialRequest.ShouldMapExpenseAccountToPurchaseOrder(MaterialRequestType.Purchase, isSubcontracted: false).ShouldBeTrue();
        MaterialRequest.ShouldMapExpenseAccountToPurchaseOrder(MaterialRequestType.Purchase, isSubcontracted: true).ShouldBeFalse();
        MaterialRequest.ShouldMapExpenseAccountToPurchaseOrder(MaterialRequestType.MaterialTransfer, isSubcontracted: false).ShouldBeFalse();
        MaterialRequest.ShouldMapExpenseAccountToPurchaseOrder(MaterialRequestType.MaterialIssue, isSubcontracted: false).ShouldBeFalse();
        MaterialRequest.ShouldMapExpenseAccountToPurchaseOrder(MaterialRequestType.Manufacture, isSubcontracted: false).ShouldBeFalse();
    }
}
