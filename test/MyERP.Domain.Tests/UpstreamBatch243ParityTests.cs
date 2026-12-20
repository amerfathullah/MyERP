using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Assets.Entities;
using MyERP.Core.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch243ParityTests
{
    [Fact]
    public async Task PurchaseInvoiceManager_UpdateLinkedPurchaseReceiptBillingAsync_TracksReturnPrBilledQtyForDebitNotes_Commit00a24028()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);

        // Purchase Return (IsReturn = true, qty = -5)
        var prReturn = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, warehouseId, "PR-RET-243", postingDate)
        {
            IsReturn = true,
        };
        prReturn.AddItem(itemId, "Returned Widget", -5m, 100m, 0m);
        var prReturnItem = prReturn.Items.Single();

        // Debit Note against that Purchase Return (IsReturn = true, qty = -3)
        var debitNote1 = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-DN-1", postingDate)
        {
            IsReturn = true,
        };
        debitNote1.AddItem(itemId, "Returned Widget", -3m, 100m, 0m);
        debitNote1.Items.Single().PurchaseReceiptItemId = prReturnItem.Id;

        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { prReturn }.AsQueryable()));
        prRepo.UpdateAsync(Arg.Any<PurchaseReceipt>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<PurchaseReceipt>()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>().Returns(prRepo);

        var mgr = new PurchaseInvoiceManager(
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseOrder, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        // Submit debit note #1 -> bills 3 of 5 returned qty (does NOT clamp to 0)
        await mgr.UpdateLinkedPurchaseReceiptBillingAsync(debitNote1, reverse: false);
        prReturnItem.BilledQty.ShouldBe(3m);

        // Cancel/reverse debit note #1 -> backs out 3 -> back to 0
        await mgr.UpdateLinkedPurchaseReceiptBillingAsync(debitNote1, reverse: true);
        prReturnItem.BilledQty.ShouldBe(0m);
    }

    [Fact]
    public void AssetCapitalization_SplitsGroupedFifoRatesAcrossSerialNoRowsWithoutSerialWiseValuation_CommitA51dbec2()
    {
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();

        // Serial-no row on item without serial-no-wise valuation -> uses shared FIFO queue
        AssetCapitalization.IsValuedFromSharedQueue(
            hasSerialNoOnRow: true,
            hasBatchNoOnRow: false,
            hasSerialAndBatchBundleOnRow: false,
            itemHasSerialNo: true,
            itemHasBatchNo: false,
            useSerialNoWiseValuation: false).ShouldBeTrue();

        // Serial-no row on item WITH serial-no-wise valuation -> NOT shared queue
        AssetCapitalization.IsValuedFromSharedQueue(
            hasSerialNoOnRow: true,
            hasBatchNoOnRow: false,
            hasSerialAndBatchBundleOnRow: false,
            itemHasSerialNo: true,
            itemHasBatchNo: false,
            useSerialNoWiseValuation: true).ShouldBeFalse();

        // Two serial-no rows (qty=2 each) from FIFO layers: 2 @ 100 and 2 @ 500
        var rows = new List<AssetCapitalizationGroupedRow>
        {
            new(itemId, warehouseId, 2m, true, false, false, true, false, false),
            new(itemId, warehouseId, 2m, true, false, false, true, false, false),
        };

        // Cumulative FIFO rate resolver: qty 2 => 100, qty 4 => (200 + 1000) / 4 = 300
        var results = AssetCapitalization.SplitGroupedFifoRates(
            rows,
            (_, _, cumulativeQty) => cumulativeQty <= 2m ? 100m : 300m);

        results.Count.ShouldBe(2);
        results[0].ValuationRate.ShouldBe(100m);
        results[0].Amount.ShouldBe(200m);
        results[1].ValuationRate.ShouldBe(500m);
        results[1].Amount.ShouldBe(1000m);
        results.Sum(r => r.Amount).ShouldBe(1200m);
    }

    [Fact]
    public void WorkOrder_ResolveDefaultSourceWarehouse_RefreshesOnBomChangeUnlessUserChangedOrSubcontractInward_CommitF1985456()
    {
        var bom1 = Guid.NewGuid();
        var bom2 = Guid.NewGuid();
        var whA = Guid.NewGuid();
        var whB = Guid.NewGuid();
        var whUser = Guid.NewGuid();

        // Empty header takes BOM default
        WorkOrder.ResolveDefaultSourceWarehouse(null, null, null, bom1, whA).ShouldBe(whA);

        // BOM changed while source warehouse untouched -> refreshes to new BOM default
        WorkOrder.ResolveDefaultSourceWarehouse(whA, whA, bom1, bom2, whB).ShouldBe(whB);

        // BOM changed AND user also picked a custom warehouse -> keeps user's pick
        WorkOrder.ResolveDefaultSourceWarehouse(whUser, whA, bom1, bom2, whB).ShouldBe(whUser);

        // Subcontracting inward order -> never overwrites customer's source warehouse on BOM change
        WorkOrder.ResolveDefaultSourceWarehouse(whA, whA, bom1, bom2, whB, isSubcontractingInwardOrder: true).ShouldBe(whA);
    }
}
