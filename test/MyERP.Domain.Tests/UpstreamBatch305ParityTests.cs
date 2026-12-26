using System;
using System.Collections.Generic;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch305ParityTests
{
    #region PR #66276 — Round up max requestable Work Order qty for sub-precision pending material

    [Fact]
    public void CalculateMaxRequestableWorkOrderQty_RoundsUpTinyPendingFractionAndCapsPendingPool()
    {
        var itemId = Guid.NewGuid();

        // 1 FG needs 10000 units of RM; 9999 covered -> 1 unit pending (fraction 0.0001).
        // Under precision=3, standard rounding would yield 0.000; ceiling yields 0.001 so it remains requestable.
        var maxRequestable = WorkOrderManager.CalculateMaxRequestableWorkOrderQty(
            workOrderQty: 1m,
            requiredItems: new[] { (itemId, 10000m, 9999m) },
            qtyPrecision: 3);

        maxRequestable.ShouldBe(0.001m);

        // Exact half stays exact (no floating drift ceiling bump)
        var exactHalf = WorkOrderManager.CalculateMaxRequestableWorkOrderQty(
            workOrderQty: 10m,
            requiredItems: new[] { (itemId, 20m, 10m) },
            qtyPrecision: 3);
        exactHalf.ShouldBe(5m);

        // Rounded pending pool protects against floating-point residue
        var pool = WorkOrderManager.CalculateRoundedPendingMaterialPool(
            new[] { (itemId, 10.12345m, 10.12344m) },
            precision: 4);
        pool[itemId].ShouldBe(0m);
    }

    #endregion

    #region PR #65308 — Skip batch qty earlier packed rows took when picking a bundle component

    [Fact]
    public void SubtractAlreadyPickedBatchQuantities_DeductsEarlierPackedRowPicksAndOmitsExhaustedBatches()
    {
        var whId = Guid.NewGuid();
        var batchA = Guid.NewGuid();
        var batchB = Guid.NewGuid();

        var picked = new Dictionary<(Guid WarehouseId, Guid BatchId), decimal>();
        SerialAndBatchBundle.AccumulatePickedBatchQuantities(
            picked,
            new[]
            {
                (whId, (Guid?)batchA, -5m), // first packed row took all 5 of batchA
                (whId, (Guid?)batchB, -2m), // first packed row took 2 of batchB
            });

        var remaining = SerialAndBatchBundle.SubtractAlreadyPickedBatchQuantities(
            whId,
            availableBatches: new[]
            {
                (batchA, 5m),
                (batchB, 6m),
            },
            alreadyPickedBatches: picked);

        remaining.Count.ShouldBe(1);
        remaining[0].BatchId.ShouldBe(batchB);
        remaining[0].AvailableQty.ShouldBe(4m);
    }

    #endregion

    #region PR #65445 — Reserving voucher type detection

    [Fact]
    public void IsReservingVoucherType_MatchesPickListAndPosInvoiceOnly()
    {
        SerialAndBatchBundle.IsReservingVoucherType("PickList").ShouldBeTrue();
        SerialAndBatchBundle.IsReservingVoucherType("Pick List").ShouldBeTrue();
        SerialAndBatchBundle.IsReservingVoucherType("PosInvoice").ShouldBeTrue();
        SerialAndBatchBundle.IsReservingVoucherType("POS Invoice").ShouldBeTrue();

        SerialAndBatchBundle.IsReservingVoucherType("SalesInvoice").ShouldBeFalse();
        SerialAndBatchBundle.IsReservingVoucherType("DeliveryNote").ShouldBeFalse();
        SerialAndBatchBundle.IsReservingVoucherType("StockEntry").ShouldBeFalse();
    }

    #endregion
}
