using System;
using System.Collections.Generic;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch308ParityTests
{
    #region PR #64102 — Handle null rate in FIFO queue during ledger invariant check

    [Fact]
    public void FifoValuationDeserialize_HandlesNullQueueRateWithoutThrowing()
    {
        // Legacy / corrupted FIFO queue containing a null rate must not crash invariant check
        var queue = FifoValuation.Deserialize("[[10, null], [5, 20.5]]");

        queue.TotalQty.ShouldBe(15m);
        queue.TotalValue.ShouldBe(102.5m);
    }

    #endregion

    #region PR #63996 — Disallow negative valuation rate on Item

    [Fact]
    public void ItemValidateNonNegativeValuationRate_RejectsNegativeAndAllowsZeroOrPositive()
    {
        Should.NotThrow(() => Item.ValidateNonNegativeValuationRate(null));
        Should.NotThrow(() => Item.ValidateNonNegativeValuationRate(0m));
        Should.NotThrow(() => Item.ValidateNonNegativeValuationRate(45.5m));

        var ex = Should.Throw<BusinessException>(() => Item.ValidateNonNegativeValuationRate(-0.01m));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    #endregion

    #region PR #64082 — Keep earlier cycles' process loss on Job Card multi-cycle completion

    [Fact]
    public void JobCardApplyCycleCompletion_PreservesEarlierCycleProcessLossAndForQuantity()
    {
        var jc = new JobCard(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            forQuantity: 10m,
            sequenceId: 1);

        // Cycle 1: 4 completed, 1 process loss, 5 pending (forQuantity stays 10)
        jc.ApplyCycleCompletion(
            cycleCompletedQty: 4m,
            cycleProcessLossQty: 1m,
            cyclePendingQty: 5m,
            cycleForQuantity: 10m);

        jc.ForQuantity.ShouldBe(10m);
        jc.CompletedQty.ShouldBe(4m);
        jc.ProcessLossQty.ShouldBe(1m);
        jc.PendingQty.ShouldBe(5m);

        // Cycle 2: 3 completed, 2 process loss, 0 pending on remaining cycleForQuantity=5
        // ForQuantity = earlier Completed (4) + earlier ProcessLoss (1) + cycleForQuantity (5) = 10
        // ProcessLossQty = 1 + 2 = 3 (earlier loss preserved!), CompletedQty = 4 + 3 = 7
        jc.ApplyCycleCompletion(
            cycleCompletedQty: 3m,
            cycleProcessLossQty: 2m,
            cyclePendingQty: 0m,
            cycleForQuantity: 5m);

        jc.ForQuantity.ShouldBe(10m);
        jc.CompletedQty.ShouldBe(7m);
        jc.ProcessLossQty.ShouldBe(3m);
        jc.PendingQty.ShouldBe(0m);
        Should.NotThrow(() => jc.ValidateAccountedQuantities());
    }

    #endregion

    #region PR #63859 — Treat blank string and null identically in Inventory Dimension validation

    [Fact]
    public void FindInventoryDimensionMismatches_TreatsBlankAndNullAsNotSet()
    {
        var dims = new[]
        {
            ("Shelf", "shelf"),
            ("Rack", "rack"),
            ("Zone", "zone"),
        };

        var mismatches = InventoryDimensionValidationService.FindInventoryDimensionMismatches(
            dims,
            expectedValues: new Dictionary<string, string?>
            {
                ["shelf"] = "",
                ["rack"] = "R-01",
                ["zone"] = null,
            },
            actualValues: new Dictionary<string, string?>
            {
                ["shelf"] = null,      // blank vs null -> NOT a mismatch
                ["rack"] = "R-01",     // exact match -> NOT a mismatch
                ["zone"] = "Z-99",     // unset vs Z-99 -> real mismatch
            });

        mismatches.Count.ShouldBe(1);
        mismatches[0].ShouldBe("Zone: expected \"Not Set\", got \"Z-99\"");
    }

    #endregion
}
