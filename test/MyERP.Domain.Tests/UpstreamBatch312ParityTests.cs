using System;
using System.Collections.Generic;
using MyERP.Core;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Tax.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 312):
/// - PR #63948 (c663608d12): Disassembly returns consumed component batches even when targeting another warehouse
/// - PR #63911 (70609f3592): Unpriced Material Request rows mapped to Purchase Order resolve supplier Item Price
/// - PR #63799 (2881b5f463): Net Total shipping band uses pre-Grand-Total-discount net total
/// - PR #63798 (76112469b5): Discount and totals are recalculated after applying a shipping rule
/// </summary>
public class UpstreamBatch312ParityTests
{
    [Fact]
    public void StockEntryManager_DisassemblyBatchPool_ReturnsConsumedComponentBatchesToDifferentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var wipWhId = Guid.NewGuid();
        var fgWhId = Guid.NewGuid();
        var returnOtherWhId = Guid.NewGuid();
        var rmItemId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var rmBatchId = Guid.NewGuid();
        var fgBatchId = Guid.NewGuid();

        var mfg = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.Manufacture, DateTime.UtcNow.Date);
        mfg.AddItem(rmItemId, 6m, sourceWarehouseId: wipWhId, targetWarehouseId: null, valuationRate: 10m, batchId: rmBatchId);
        mfg.AddItem(fgItemId, 2m, sourceWarehouseId: null, targetWarehouseId: fgWhId, valuationRate: 30m, batchId: fgBatchId, isFinishedItem: true);
        mfg.Submit();
        mfg.Post();

        // Prior partial disassembly returned 2 units of RM to returnOtherWhId (NOT wipWhId)
        var priorDis = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.Disassemble, DateTime.UtcNow.Date);
        priorDis.AddItem(fgItemId, 1m, sourceWarehouseId: fgWhId, targetWarehouseId: null, valuationRate: 30m, batchId: fgBatchId, isFinishedItem: true);
        priorDis.AddItem(rmItemId, 2m, sourceWarehouseId: null, targetWarehouseId: returnOtherWhId, valuationRate: 10m, batchId: rmBatchId);
        priorDis.Submit();
        priorDis.Post();

        var pool = StockEntryManager.BuildAvailableDisassemblyBatchPool(new[] { mfg }, new[] { priorDis });

        // Next disassembly targets a third warehouse -> still finds remaining 4 units of rmBatchId
        var thirdWhId = Guid.NewGuid();
        var rmAlloc = StockEntryManager.CollectDisassemblyBatches(pool, rmItemId, thirdWhId, isFinishedItem: false, requiredQty: 4m);
        rmAlloc.ShouldBe(new List<(Guid, decimal)> { (rmBatchId, 4m) });

        // Finished good still matches by the warehouse it is in (fgWhId matches, thirdWhId does not)
        StockEntryManager.CollectDisassemblyBatches(pool, fgItemId, thirdWhId, isFinishedItem: true, requiredQty: 1m).ShouldBeEmpty();
        var fgAlloc = StockEntryManager.CollectDisassemblyBatches(pool, fgItemId, fgWhId, isFinishedItem: true, requiredQty: 1m);
        fgAlloc.ShouldBe(new List<(Guid, decimal)> { (fgBatchId, 1m) });
    }

    [Fact]
    public void MaterialRequestManager_ResolveMappedPoItemRate_FetchesSupplierPriceForUnpricedRows()
    {
        // Unpriced MR row (0 / null) -> should fetch supplier price
        MaterialRequestManager.ShouldFetchSupplierPriceForMappedPoRow(0m, 0m).ShouldBeTrue();
        MaterialRequestManager.ShouldFetchSupplierPriceForMappedPoRow(null, null).ShouldBeTrue();

        // Prefers supplier-specific Item Price over fallback StandardBuyingPrice
        MaterialRequestManager.ResolveMappedPoItemRate(
            mrRowRate: 0m,
            mrRowPriceListRate: 0m,
            supplierItemPriceRate: 42.50m,
            fallbackStandardBuyingPrice: 50m).ShouldBe(42.50m);

        // Falls back to StandardBuyingPrice when no supplier price exists
        MaterialRequestManager.ResolveMappedPoItemRate(
            mrRowRate: null,
            mrRowPriceListRate: null,
            supplierItemPriceRate: null,
            fallbackStandardBuyingPrice: 50m).ShouldBe(50m);

        // Priced MR row preserves explicit MR rate without overwriting
        MaterialRequestManager.ShouldFetchSupplierPriceForMappedPoRow(35m, 0m).ShouldBeFalse();
        MaterialRequestManager.ResolveMappedPoItemRate(
            mrRowRate: 35m,
            mrRowPriceListRate: 0m,
            supplierItemPriceRate: 42.50m,
            fallbackStandardBuyingPrice: 50m).ShouldBe(35m);
    }

    [Fact]
    public void ShippingRule_GetNetTotalForShippingRule_UsesPreGrandTotalDiscountNetTotal()
    {
        // Items before Grand Total discount: net_amount 90 + distributed_discount 10 = 100 each (2 items => 200)
        // Alternative item (50) must be excluded.
        var items = new[]
        {
            (NetAmount: 90m, DistributedDiscountAmount: 10m, IsAlternative: false),
            (NetAmount: 90m, DistributedDiscountAmount: 10m, IsAlternative: false),
            (NetAmount: 50m, DistributedDiscountAmount: 0m, IsAlternative: true),
        };

        // Grand Total non-cash discount -> reconstruct pre-discount base net total (200 * 4.5 = 900)
        var netTotal = ShippingRule.GetNetTotalForShippingRule(
            applyDiscountOn: "Grand Total",
            discountAmount: 20m,
            isCashOrNonTradeDiscount: false,
            baseNetTotal: 810m,
            conversionRate: 4.5m,
            items: items);
        netTotal.ShouldBe(900m);

        // Cash/non-trade discount or Net Total discount returns baseNetTotal unchanged
        ShippingRule.GetNetTotalForShippingRule("Grand Total", 20m, isCashOrNonTradeDiscount: true, 810m, 4.5m, items)
            .ShouldBe(810m);
        ShippingRule.GetNetTotalForShippingRule("Net Total", 20m, isCashOrNonTradeDiscount: false, 810m, 4.5m, items)
            .ShouldBe(810m);
    }

    [Fact]
    public void TaxesAndTotalsService_RecalculateDiscountedTotalsAfterShippingRule_RecomputesGrandTotalDiscount()
    {
        // Net total = 100, non-shipping tax = 10, shipping rule adds 20 -> pre-discount grand total = 130
        // 10% Grand Total discount must be recalculated on 130 (= 13), yielding Grand Total = 117
        var totals = TaxesAndTotalsService.RecalculateDiscountedTotalsAfterShippingRule(
            netTotal: 100m,
            nonShippingTaxTotal: 10m,
            shippingChargeAmount: 20m,
            applyDiscountOn: "Grand Total",
            additionalDiscountPercentage: 10m,
            fixedDiscountAmount: 0m,
            isCashOrNonTradeDiscount: false);

        totals.TotalTax.ShouldBe(30m);
        totals.DiscountAmount.ShouldBe(13m);
        totals.GrandTotal.ShouldBe(117m);

        // Cash/non-trade fixed discount on Grand Total (15) also re-applies after shipping charge
        var cashTotals = TaxesAndTotalsService.RecalculateDiscountedTotalsAfterShippingRule(
            netTotal: 100m,
            nonShippingTaxTotal: 10m,
            shippingChargeAmount: 20m,
            applyDiscountOn: "Grand Total",
            additionalDiscountPercentage: 0m,
            fixedDiscountAmount: 15m,
            isCashOrNonTradeDiscount: true);

        cashTotals.DiscountAmount.ShouldBe(15m);
        cashTotals.GrandTotal.ShouldBe(115m);
    }
}
