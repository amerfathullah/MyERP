using System;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 165):
/// - PR #63602 (commit 73ebedaed4): AssetReportingAppService.GetAssetDepreciationsAndBalancesAsync rejects FromDate > ToDate.
/// - PR #64272 (commit 69609bf053): PutawayService slices and re-targets Serial and Batch Bundles when putaway rules split/move rows.
/// - PR #67453 (commit 7432215c2e): SalesOrder item stock indicator compares pending stock qty (stockQty - deliveredQty * conversionFactor).
/// </summary>
public class UpstreamBatch165ParityTests
{
    // -------------------------------------------------------------------------
    // ERPNext PR #63602: Asset Depreciations and Balances report date range
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AssetDepreciationsAndBalances_RejectsFromDateAfterToDate_PR63602()
    {
        var service = new AssetReportingAppService(
            Substitute.For<IRepository<Asset, Guid>>(),
            Substitute.For<IRepository<AssetCategory, Guid>>(),
            Substitute.For<IRepository<AssetValueAdjustment, Guid>>(),
            Substitute.For<IRepository<FinanceBook, Guid>>(),
            Substitute.For<IRepository<AssetCapitalization, Guid>>());

        var ex = await Should.ThrowAsync<BusinessException>(() => service.GetAssetDepreciationsAndBalancesAsync(
            new AssetDepreciationsAndBalancesRequestDto
            {
                CompanyId = Guid.NewGuid(),
                FromDate = new DateTime(2026, 12, 31),
                ToDate = new DateTime(2026, 1, 1),
            }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }

    // -------------------------------------------------------------------------
    // ERPNext PR #64272: Putaway Rule keeps & slices Serial and Batch Bundles
    // -------------------------------------------------------------------------

    [Fact]
    public void PutawayService_SlicesBatchAndSerialBundleEntriesAcrossSplitRows_PR64272()
    {
        var batch1 = Guid.NewGuid();
        var batch2 = Guid.NewGuid();

        var entries = new[]
        {
            new PutawayBundleEntrySpec(SerialNo: null, BatchId: batch1, Qty: 7m),
            new PutawayBundleEntrySpec(SerialNo: null, BatchId: batch2, Qty: 5m),
        };

        // Putaway splits 12 units across 3 warehouses: [5, 4, 3]
        // Expected: slice 0 takes 5 from batch1; slice 1 takes remaining 2 from batch1 + 2 from batch2; slice 2 takes 3 from batch2
        var slices = PutawayService.SliceSerialBatchEntriesForPutawaySplit(entries, new[] { 5m, 4m, 3m });

        slices.Count.ShouldBe(3);

        slices[0].Count.ShouldBe(1);
        slices[0][0].BatchId.ShouldBe(batch1);
        slices[0][0].Qty.ShouldBe(5m);

        slices[1].Count.ShouldBe(2);
        slices[1][0].BatchId.ShouldBe(batch1);
        slices[1][0].Qty.ShouldBe(2m);
        slices[1][1].BatchId.ShouldBe(batch2);
        slices[1][1].Qty.ShouldBe(2m);

        slices[2].Count.ShouldBe(1);
        slices[2][0].BatchId.ShouldBe(batch2);
        slices[2][0].Qty.ShouldBe(3m);
    }

    [Fact]
    public void PutawayService_ReusesOriginalBundleOnlyWhenUnsplitSameQtyAndSameInwardWarehouse_PR64272()
    {
        var whA = Guid.NewGuid();
        var whB = Guid.NewGuid();

        // Single row, same qty, Inward moved to different warehouse -> must NOT reuse unchanged
        PutawayService.ShouldReuseOriginalBundleOnPutaway(
            splitRowCount: 1,
            firstRowQty: 10m,
            bundleTotalQty: 10m,
            isOutwardTransaction: false,
            bundleWarehouseId: whA,
            targetWarehouseId: whB).ShouldBeFalse();

        // Single row, same qty, Inward stays in same warehouse -> reuse unchanged
        PutawayService.ShouldReuseOriginalBundleOnPutaway(
            splitRowCount: 1,
            firstRowQty: 10m,
            bundleTotalQty: 10m,
            isOutwardTransaction: false,
            bundleWarehouseId: whA,
            targetWarehouseId: whA).ShouldBeTrue();

        // Single row, same qty, Outward transfer changing target warehouse -> reuse unchanged (source bundle stays on source wh)
        PutawayService.ShouldReuseOriginalBundleOnPutaway(
            splitRowCount: 1,
            firstRowQty: 10m,
            bundleTotalQty: -10m,
            isOutwardTransaction: true,
            bundleWarehouseId: whA,
            targetWarehouseId: whB).ShouldBeTrue();

        // Split into 2 rows -> must split bundle
        PutawayService.ShouldReuseOriginalBundleOnPutaway(
            splitRowCount: 2,
            firstRowQty: 6m,
            bundleTotalQty: 10m,
            isOutwardTransaction: true,
            bundleWarehouseId: whA,
            targetWarehouseId: whB).ShouldBeFalse();

        // Inward updates bundle warehouse to allocated target; Outward preserves original source warehouse
        PutawayService.ResolvePutawayBundleWarehouse(isInwardTransaction: true, whA, whB).ShouldBe(whB);
        PutawayService.ResolvePutawayBundleWarehouse(isInwardTransaction: false, whA, whB).ShouldBe(whA);
    }

    // -------------------------------------------------------------------------
    // ERPNext PR #67453: Sales Order item indicator pending stock qty
    // -------------------------------------------------------------------------

    [Fact]
    public void SalesOrder_ItemStockIndicatorUsesPendingStockQtyInStockUom_PR67453()
    {
        // Ordered 2 Boxes (conversion_factor = 12 -> stock_qty = 24 Nos), delivered 1 Box (= 12 Nos).
        // Pending stock qty = 24 - 1 * 12 = 12 Nos (NOT 24 - 1 = 23!).
        // With actual_qty = 12 Nos on hand, indicator MUST be green.
        SalesOrder.CalculatePendingStockQty(stockQty: 24m, deliveredQty: 1m, conversionFactor: 12m).ShouldBe(12m);

        SalesOrder.ResolveItemStockIndicator(
            rowQty: 2m,
            stockQty: 24m,
            deliveredQty: 1m,
            conversionFactor: 12m,
            actualStockQty: 12m,
            isServiceOrCompleted: false).ShouldBe("green");

        // With only 11 Nos on hand, indicator is orange
        SalesOrder.ResolveItemStockIndicator(
            rowQty: 2m,
            stockQty: 24m,
            deliveredQty: 1m,
            conversionFactor: 12m,
            actualStockQty: 11m,
            isServiceOrCompleted: false).ShouldBe("orange");

        // Service / completed row is gray; zero-qty unit-price item is yellow
        SalesOrder.ResolveItemStockIndicator(0m, 0m, 0m, 1m, 0m, isServiceOrCompleted: true).ShouldBe("gray");
        SalesOrder.ResolveItemStockIndicator(0m, 0m, 0m, 1m, 0m, isServiceOrCompleted: false, hasUnitPriceItems: true).ShouldBe("yellow");
    }
}
