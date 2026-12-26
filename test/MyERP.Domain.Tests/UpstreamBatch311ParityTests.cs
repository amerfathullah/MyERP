using System;
using System.Collections.Generic;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 311):
/// - PR #64090 (ce76c29663): WorkOrder required item edited detection, company-currency rate conversion, and amount recomputation
/// - PR #63525 (952425a3f0): Shift stock value, valuation rate, and FIFO/LIFO stock queue alongside quantity in later SLEs until repost runs
/// - PR #63906 (a2f0de1e75): Multi-level Work Order collects sub-assembly operations when FG BOM has none, and FG-based operating cost skips BOMs with operations
/// - PR #63902 (5fa2c3b9c5): Packed return bundle lookup uses caller-specified reference detail (si_detail vs dn_detail)
/// </summary>
public class UpstreamBatch311ParityTests
{
    [Fact]
    public void WorkOrderManager_RequiredItemRateAndAmount_DetectsEditsAndRecalculates()
    {
        var row1 = Guid.NewGuid();
        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();
        var itemCustom = Guid.NewGuid();

        var prevItems = new Dictionary<Guid, Guid> { [row1] = itemA };
        var bomItems = new HashSet<Guid> { itemA, itemB };

        // Existing row with unchanged item is NOT edited
        WorkOrderManager.IsWorkOrderRequiredItemEdited(row1, itemA, 10m, prevItems, bomItems).ShouldBeFalse();

        // Existing row whose item was changed IS edited
        WorkOrderManager.IsWorkOrderRequiredItemEdited(row1, itemB, 10m, prevItems, bomItems).ShouldBeTrue();

        // Newly added row from BOM with non-zero rate is NOT edited; zero rate IS edited
        WorkOrderManager.IsWorkOrderRequiredItemEdited(null, itemB, 25m, prevItems, bomItems).ShouldBeFalse();
        WorkOrderManager.IsWorkOrderRequiredItemEdited(null, itemB, 0m, prevItems, bomItems).ShouldBeTrue();

        // Newly added custom item not in BOM IS edited even with non-zero rate
        WorkOrderManager.IsWorkOrderRequiredItemEdited(null, itemCustom, 12m, prevItems, bomItems).ShouldBeTrue();

        // Company-currency conversion and amount calculation
        WorkOrderManager.ConvertBomRawMaterialRateToCompanyCurrency(12.5m, 4.4m).ShouldBe(55m);
        WorkOrderManager.CalculateWorkOrderRequiredItemAmount(55m, 3.5m).ShouldBe(192.50m);
    }

    [Fact]
    public void StockRepostGuardService_ApplyFutureSleValueShift_ShiftsValueRateAndFifoQueue()
    {
        // Value shift resolution: no future SLE -> 0; submit -> +svd; cancel -> -originalSvd
        StockRepostGuardService.ResolveFutureSleValueShift(false, false, 150m, 0m).ShouldBe(0m);
        StockRepostGuardService.ResolveFutureSleValueShift(true, false, 150m, 0m).ShouldBe(150m);
        StockRepostGuardService.ResolveFutureSleValueShift(true, true, 0m, 150m).ShouldBe(-150m);

        // FIFO non-serial/non-batch item: existing 10 @ 50 (val 500), backdated receipt +5 @ 80 (val +400)
        // New qty = 15, new value = 900, new rate = 60, stock_queue = [[15, 60]]
        var fifo = StockRepostGuardService.ApplyFutureSleValueShift(
            existingQty: 10m,
            existingStockValue: 500m,
            existingValuationRate: 50m,
            qtyShift: 5m,
            valueShift: 400m,
            valuationMethod: "FIFO",
            hasSerialNo: false,
            hasBatchNo: false,
            existingStockQueue: "[[10, 50]]");

        fifo.NewQty.ShouldBe(15m);
        fifo.NewStockValue.ShouldBe(900m);
        fifo.NewValuationRate.ShouldBe(60m);
        fifo.NewStockQueue.ShouldBe("[[15, 60]]");

        // Moving Average or batch-tracked item preserves existing stock queue while updating value/rate
        var batchFifo = StockRepostGuardService.ApplyFutureSleValueShift(
            existingQty: 10m,
            existingStockValue: 500m,
            existingValuationRate: 50m,
            qtyShift: -10m,
            valueShift: -500m,
            valuationMethod: "FIFO",
            hasSerialNo: false,
            hasBatchNo: true,
            existingStockQueue: "[[10, 50]]");

        // Zero newQty keeps existing valuation rate (no divide-by-zero)
        batchFifo.NewQty.ShouldBe(0m);
        batchFifo.NewStockValue.ShouldBe(0m);
        batchFifo.NewValuationRate.ShouldBe(50m);
        batchFifo.NewStockQueue.ShouldBe("[[10, 50]]");
    }

    [Fact]
    public void MultiLevelBomOperationsAndOperatingCost_IncludesSubAssemblyOpsWithoutDoubleCounting()
    {
        var fgBomId = Guid.NewGuid();
        var subOpBomId = Guid.NewGuid();
        var subFgOnlyBomId = Guid.NewGuid();

        // PR #63906: multi-level WO collects operations even when top-level FG BOM has no operations
        WorkOrderManager.ShouldCollectWorkOrderOperations(fgBomId, topLevelBomHasOperations: false, useMultiLevelBom: true).ShouldBeTrue();
        WorkOrderManager.ShouldCollectWorkOrderOperations(fgBomId, topLevelBomHasOperations: false, useMultiLevelBom: false).ShouldBeFalse();
        WorkOrderManager.ShouldCollectWorkOrderOperations(fgBomId, topLevelBomHasOperations: true, useMultiLevelBom: false).ShouldBeTrue();
        WorkOrderManager.ShouldCollectWorkOrderOperations(null, topLevelBomHasOperations: true, useMultiLevelBom: true).ShouldBeFalse();

        // FG BOM (qty 1, with_operations=false, fg-based op cost=10) uses 2x subOpBom (qty 1, with_operations=true, op cost=30)
        // which in turn uses 1x subFgOnlyBom (qty 1, with_operations=false, fg-based op cost=5)
        var nodes = new Dictionary<Guid, BomTreeOperatingCostNode>
        {
            [fgBomId] = new(fgBomId, OperatingCost: 10m, Quantity: 1m, WithOperations: false, SubBomLinks: new[] { (subOpBomId, 2m) }),
            [subOpBomId] = new(subOpBomId, OperatingCost: 30m, Quantity: 1m, WithOperations: true, SubBomLinks: new[] { (subFgOnlyBomId, 1m) }),
            [subFgOnlyBomId] = new(subFgOnlyBomId, OperatingCost: 5m, Quantity: 1m, WithOperations: false),
        };

        // Full tree operating cost: 10 + 2 * (30 + 1 * 5) = 80
        BomCostPropagationService.CalculateSubAssemblyUnitOperatingCost(fgBomId, nodes, bomConversionRate: 1m, skipBomsWithOperations: false)
            .ShouldBe(80m);

        // Skipping BOMs with operations (already costed by Work Order operations): 10 + 2 * (0 + 1 * 5) = 20
        BomCostPropagationService.CalculateSubAssemblyUnitOperatingCost(fgBomId, nodes, bomConversionRate: 1m, skipBomsWithOperations: true)
            .ShouldBe(20m);

        // Foreign currency BOM conversion applies cleanly
        BomCostPropagationService.CalculateSubAssemblyUnitOperatingCost(fgBomId, nodes, bomConversionRate: 4.5m, skipBomsWithOperations: true)
            .ShouldBe(90m);
    }

    [Fact]
    public void SerialAndBatchBundle_ResolvePackedItemReturnBundleLookupKey_SupportsSalesInvoiceReference()
    {
        var packedItemId = Guid.NewGuid();
        var parentRowId = Guid.NewGuid();
        var siDetailId = Guid.NewGuid();

        var siRefMap = new Dictionary<Guid, Guid?>
        {
            [parentRowId] = siDetailId,
        };

        // Sales Invoice return resolves (packedItemId, siDetailId) instead of hardcoding dn_detail
        var key = SerialAndBatchBundle.ResolvePackedItemReturnBundleLookupKey(packedItemId, parentRowId, siRefMap);
        key.ShouldBe((packedItemId, siDetailId));

        // Missing or null reference detail returns null
        var missingRefMap = new Dictionary<Guid, Guid?> { [parentRowId] = null };
        SerialAndBatchBundle.ResolvePackedItemReturnBundleLookupKey(packedItemId, parentRowId, missingRefMap).ShouldBeNull();
        SerialAndBatchBundle.ResolvePackedItemReturnBundleLookupKey(packedItemId, Guid.NewGuid(), siRefMap).ShouldBeNull();
    }
}
