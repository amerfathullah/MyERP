using System;
using System.Collections.Generic;
using MyERP.Assets.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch251ParityTests
{
    [Fact]
    public void SalesInvoice_ClearsStaleCashOrNonTradeDiscountWhenNotOnGrandTotal_PR71706()
    {
        SalesInvoice.ResolveCashOrNonTradeDiscountFlag("Grand Total", true).ShouldBeTrue();
        SalesInvoice.ResolveCashOrNonTradeDiscountFlag("Net Total", true).ShouldBeFalse();
        SalesInvoice.ResolveCashOrNonTradeDiscountFlag(null, true).ShouldBeFalse();
        SalesInvoice.ResolveCashOrNonTradeDiscountFlag("Grand Total", false).ShouldBeFalse();
    }

    [Fact]
    public void SalesInvoice_AdvanceAwareTotalsCalculationClearsStaleAdvancesAndRebuildsTotals_PR71708()
    {
        SalesInvoice.ShouldAllocateAdvancesAutomatically("Sales Invoice", true, isPosOrPaid: false).ShouldBeTrue();
        SalesInvoice.ShouldAllocateAdvancesAutomatically("Sales Invoice", true, isPosOrPaid: true).ShouldBeFalse();
        SalesInvoice.ShouldAllocateAdvancesAutomatically("Purchase Invoice", true, isPosOrPaid: false).ShouldBeTrue();
        SalesInvoice.ShouldAllocateAdvancesAutomatically("Purchase Invoice", true, isPosOrPaid: true).ShouldBeFalse();
        SalesInvoice.ShouldAllocateAdvancesAutomatically("Sales Order", true, isPosOrPaid: false).ShouldBeFalse();

        var trace = new List<string>();
        SalesInvoice.ExecuteAdvanceAwareTotalsCalculation(
            shouldAllocateAdvances: true,
            clearAdvances: () => trace.Add("clear"),
            calculateTotals: () => trace.Add("totals"),
            allocateAdvances: () => { trace.Add("allocate"); return true; });

        trace.ShouldBe(new[] { "clear", "totals", "allocate", "totals" });

        // When no advances are allocated, second totals pass is skipped
        trace.Clear();
        SalesInvoice.ExecuteAdvanceAwareTotalsCalculation(
            shouldAllocateAdvances: true,
            clearAdvances: () => trace.Add("clear"),
            calculateTotals: () => trace.Add("totals"),
            allocateAdvances: () => { trace.Add("allocate"); return false; });

        trace.ShouldBe(new[] { "clear", "totals", "allocate" });

        // When auto-allocation is disabled, only a single totals calculation runs
        trace.Clear();
        SalesInvoice.ExecuteAdvanceAwareTotalsCalculation(
            shouldAllocateAdvances: false,
            clearAdvances: () => trace.Add("clear"),
            calculateTotals: () => trace.Add("totals"),
            allocateAdvances: () => { trace.Add("allocate"); return true; });

        trace.ShouldBe(new[] { "totals" });
    }

    [Fact]
    public void DeliveryNote_PackingUsesRowBundleFlagAndSkipsFullyPackedBundles_PR71854()
    {
        var bundleItemId = Guid.NewGuid();
        var compItemId = Guid.NewGuid();

        // Bundle parent row has PackedQty = 0 (packed through PackedItems), even if master bundle was later deactivated
        var items = new[]
        {
            new DeliveryNotePackableRow(RowIndex: 1, ItemId: bundleItemId, Qty: 2m, PackedQty: 0m, IsProductBundle: true)
        };
        var fullyPackedComponents = new[]
        {
            new DeliveryNotePackableRow(RowIndex: 1, ItemId: compItemId, Qty: 6m, PackedQty: 6m)
        };

        DeliveryNote.GetRowsToPack(items, fullyPackedComponents).Count.ShouldBe(1);
        DeliveryNote.HasUnpackedItems(items, fullyPackedComponents).ShouldBeFalse();
        Should.NotThrow(() =>
            DeliveryNote.ValidatePackedQuantitiesMatchDeliveryQty(true, items, fullyPackedComponents));

        // Partial component packing is detected both by HasUnpackedItems and validation
        var partiallyPackedComponents = new[]
        {
            new DeliveryNotePackableRow(RowIndex: 1, ItemId: compItemId, Qty: 6m, PackedQty: 4m)
        };
        DeliveryNote.HasUnpackedItems(items, partiallyPackedComponents).ShouldBeTrue();
        var ex = Should.Throw<BusinessException>(() =>
            DeliveryNote.ValidatePackedQuantitiesMatchDeliveryQty(true, items, partiallyPackedComponents));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public void PickList_CapsHoldsToPendingSalesOrderQtyAndLocationStockOldestFirst_PR71816()
    {
        var soItem = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var pl1 = Guid.NewGuid();
        var pl2 = Guid.NewGuid();

        // SO ordered 10, 7 delivered directly -> only 3 pending; PL-1 holds 5 (at loc with 10), PL-2 holds 4 (at loc with 10)
        // Oldest pick (PL-1) should be capped to 3, and PL-2 capped to 0!
        var rows = new[]
        {
            new PickListOrderHoldRow(pl1, soItem, itemId, whId, null, HoldingQty: 5m, LocationStockQty: 10m, OrderedStockQty: 10m, DeliveredQty: 7m),
            new PickListOrderHoldRow(pl2, soItem, itemId, whId, null, HoldingQty: 4m, LocationStockQty: 10m, OrderedStockQty: 10m, DeliveredQty: 7m),
        };

        var capped = PickListManager.CapHoldsToPendingOrderQty(rows, overPickingAllowancePercent: 0m);
        capped[0].HoldingQty.ShouldBe(3m);
        capped[0].HoldCapped.ShouldBeTrue();
        capped[1].HoldingQty.ShouldBe(0m);
        capped[1].HoldCapped.ShouldBeTrue();

        // With 20% over-picking allowance on 10 ordered (+2 -> 5 total allowed) and location cap of 4 on PL-1:
        var rowsWithLocationCap = new[]
        {
            new PickListOrderHoldRow(pl1, soItem, itemId, whId, null, HoldingQty: 5m, LocationStockQty: 4m, OrderedStockQty: 10m, DeliveredQty: 7m),
            new PickListOrderHoldRow(pl2, soItem, itemId, whId, null, HoldingQty: 4m, LocationStockQty: 10m, OrderedStockQty: 10m, DeliveredQty: 7m),
        };
        var cappedWithAllowance = PickListManager.CapHoldsToPendingOrderQty(rowsWithLocationCap, overPickingAllowancePercent: 20m);
        cappedWithAllowance[0].HoldingQty.ShouldBe(4m); // capped by location stock (4)
        cappedWithAllowance[1].HoldingQty.ShouldBe(1m); // remaining 5 - 4 = 1
    }

    [Fact]
    public void StockEntry_JobCardTransferredSerialBatchesNetAndRoundFromSourceWarehouse_PR71828()
    {
        var itemSerial = Guid.NewGuid();
        var itemBatch = Guid.NewGuid();
        var storeWh = Guid.NewGuid();
        var wipWh = Guid.NewGuid();

        var entries = new[]
        {
            // Transfer SN-1, SN-2 into WIP (outward bundle qty = -1 -> +1 in WIP)
            new JobCardTransferredBundleEntry(itemSerial, "Material Transfer for Manufacture", false, storeWh, wipWh, "SN-1", null, -1m),
            new JobCardTransferredBundleEntry(itemSerial, "Material Transfer for Manufacture", false, storeWh, wipWh, "SN-2", null, -1m),
            // Return SN-1 from WIP back to store (is_return=true -> uses s_warehouse=wipWh, qty=-1 nets SN-1 to 0)
            new JobCardTransferredBundleEntry(itemSerial, "Material Transfer for Manufacture", true, wipWh, storeWh, "SN-1", null, -1m),
            // Batch B1 transferred 3.00001 into WIP and 1.00001 consumed via Material Consumption for Manufacture -> net 2.0
            new JobCardTransferredBundleEntry(itemBatch, "Material Transfer for Manufacture", false, storeWh, wipWh, null, "B1", -3.00001m),
            new JobCardTransferredBundleEntry(itemBatch, "Material Consumption for Manufacture", false, wipWh, null, null, "B1", -1.00001m),
        };

        var pools = StockEntryManager.AggregateTransferredSerialBatchesForJobCard(entries);

        var (pickedSerials, _) = StockEntryManager.PickTransferredSerialBatchesForManufacture(itemSerial, wipWh, 2m, pools);
        pickedSerials.ShouldBe(new[] { "SN-2" });

        var (_, pickedBatches) = StockEntryManager.PickTransferredSerialBatchesForManufacture(itemBatch, wipWh, 2m, pools, precision: 4);
        pickedBatches["B1"].ShouldBe(2m);
        pools[(itemBatch, wipWh)].BatchNetQty["B1"].ShouldBe(0m);
    }

    [Fact]
    public void SubcontractingInwardOrder_WorkOrderQtyAvoidsPerUnitPrecisionTruncation_PR71948()
    {
        // 1.5 kg RM required for 1000 FG (0.0015 kg/FG) — pre-rounding to 3 decimals gave 0.002 -> 750 instead of 1000
        var woQty = SubcontractingInwardOrder.CalculateProducibleWorkOrderQtyFromReceivedMaterial(
            fgOrderQty: 1000m,
            receivedQty: 1.5m,
            returnedQty: 0m,
            workOrderQty: 0m,
            requiredQty: 1.5m,
            precision: 3);

        woQty.ShouldBe(1000m);

        // Even smaller ratio (0.1 kg per 10000 FG) must not divide by zero
        var tinyRatioQty = SubcontractingInwardOrder.CalculateProducibleWorkOrderQtyFromReceivedMaterial(
            fgOrderQty: 10000m,
            receivedQty: 0.05m,
            returnedQty: 0m,
            workOrderQty: 0m,
            requiredQty: 0.1m,
            precision: 3);

        tinyRatioQty.ShouldBe(5000m);
    }

    [Fact]
    public void Asset_ReverseDepreciationFlagAlwaysResetsAndCategoryAccessAllowsSharedCompanies_PR72093_PR71373()
    {
        bool reverseFlag = false;
        bool flagInsideSubmit = false;

        Asset.ExecuteWithReverseDepreciationScope(
            v => reverseFlag = v,
            () => { flagInsideSubmit = reverseFlag; });

        flagInsideSubmit.ShouldBeTrue();
        reverseFlag.ShouldBeFalse();

        // Flag must ALSO reset when submit throws
        Should.Throw<InvalidOperationException>(() =>
            Asset.ExecuteWithReverseDepreciationScope(
                v => reverseFlag = v,
                () => throw new InvalidOperationException("Submit failed")));
        reverseFlag.ShouldBeFalse();

        // PR #71373: company-restricted user with list visibility succeeds even if category has other companies' rows
        var catId = Guid.NewGuid();
        Should.NotThrow(() =>
            Asset.ValidateAssetCategoryAccessForCompanyRestrictedUser(catId, categoryVisibleInCompanyScopedList: true));

        // Restricted user without category visibility is blocked on normal save
        var ex = Should.Throw<BusinessException>(() =>
            Asset.ValidateAssetCategoryAccessForCompanyRestrictedUser(catId, categoryVisibleInCompanyScopedList: false));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Auto-created asset from Purchase Receipt skips category permission check
        Should.NotThrow(() =>
            Asset.ValidateAssetCategoryAccessForCompanyRestrictedUser(
                catId,
                categoryVisibleInCompanyScopedList: false,
                isAutoCreatedFromPurchaseReceipt: true));
    }
}
