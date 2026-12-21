using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 263:
/// - PR #71685: BOM Creator per-level routing &amp; parallel operation sequences, secondary items
///   validation/scaling &amp; whole-number process-loss checks, Job Card semi-FG WO qty skip &amp;
///   alternative free-workstation scheduling, and Stock Entry job-card-only FG cost allocation.
/// </summary>
public class UpstreamBatch263ParityTests
{
    // ── PR #71685: PartStages parallel sequences & previous output handoff ──

    [Fact]
    public void PartStages_ShouldGroupParallelSequencesHandOffOnceAndRejectFinalParallel()
    {
        var ops = new[]
        {
            new PartStageOperationInput(1, "Mix", OutputItemCode: "SFG-MIX", IsParallel: false),
            new PartStageOperationInput(2, "Heat A", OutputItemCode: "SFG-A", IsParallel: false),
            new PartStageOperationInput(3, "Heat B", OutputItemCode: "SFG-B", IsParallel: true),
            new PartStageOperationInput(4, "Pack", OutputItemCode: null, IsParallel: false),
        };

        var sequences = BomCreatorService.GroupPartStageSequences(ops);
        sequences.Count.ShouldBe(3);
        sequences[0].ShouldBe(new[] { 0 });
        sequences[1].ShouldBe(new[] { 1, 2 });
        sequences[2].ShouldBe(new[] { 3 });

        // Tracked because earlier rows have OutputItemCode (even though last row does not)
        BomCreatorService.IsPartStageTracked(ops, skipSemiFinishedGoods: false).ShouldBeTrue();
        // Not tracked if only final row has OutputItemCode and none are subcontracted
        BomCreatorService.IsPartStageTracked(new[]
        {
            new PartStageOperationInput(1, "Cut"),
            new PartStageOperationInput(2, "Pack", OutputItemCode: "FG-1"),
        }, skipSemiFinishedGoods: false).ShouldBeFalse();

        // In parallel group [1, 2], ONLY index 1 consumes sequence 0 ([0]); index 2 consumes nothing
        BomCreatorService.GetPreviousSequenceOutputIndices(ops, 1, skipSemiFinishedGoods: false).ShouldBe(new[] { 0 });
        BomCreatorService.GetPreviousSequenceOutputIndices(ops, 2, skipSemiFinishedGoods: false).ShouldBeEmpty();
        // Final op (index 3) consumes BOTH parallel outputs [1, 2]
        BomCreatorService.GetPreviousSequenceOutputIndices(ops, 3, skipSemiFinishedGoods: false).ShouldBe(new[] { 1, 2 });

        // Valid final non-parallel operation
        BomCreatorService.ValidateFinalOperationNotParallel("Syrup", ops).ShouldBeNull();

        // Invalid final parallel operation
        var badOps = new[]
        {
            new PartStageOperationInput(1, "Step 1", IsParallel: false),
            new PartStageOperationInput(2, "Step 2", IsParallel: true),
        };
        BomCreatorService.ValidateFinalOperationNotParallel("Syrup", badOps)!
            .ShouldContain("clear Parallel Operation on the last operation");
    }

    // ── PR #71685: SecondaryItems validation, normalization, scaling & whole-number loss ──

    [Fact]
    public void SecondaryItems_ShouldValidateNormalizeScaleAndFlagFractionalWholeNumberLoss()
    {
        var nodeItems = new Dictionary<int, string> { [0] = "FG-MAIN", [1] = "SUB-ASSY" };
        var levelNames = new Dictionary<int, string> { [0] = "Main Assembly", [1] = "Sub Assembly" };
        var assemblyNodes = new HashSet<int> { 0, 1 };

        // Normalizes CostAllocationPer=0 for non-% valuation and Cost=0 for non-Manual valuation
        var normalized = BomCreatorService.ValidateAndNormalizeSecondaryItems(
            isProcessManufacturing: false,
            rootLevelName: "Main Assembly",
            rootProcessLossPercentage: 5m,
            nodeItemCodeByNodeId: nodeItems,
            levelNameByNodeId: levelNames,
            partProcessLossByNodeId: new Dictionary<int, decimal> { [1] = 2m },
            assemblyNodeIds: assemblyNodes,
            secondaryItems: new[]
            {
                new BomCreatorSecondaryItemInput(0, "Co-Product", "CO-1", Qty: 2m, ValuationType: "% of Component Cost", CostAllocationPer: 30m, Cost: 99m, ProcessLossPer: 10m),
                new BomCreatorSecondaryItemInput(0, "Scrap", "SCRAP-1", Qty: 1m, ValuationType: "Manual", CostAllocationPer: 15m, Cost: 5m),
                // Self-referencing item allowed when ValuationType == "Valuation Rate"
                new BomCreatorSecondaryItemInput(0, "By-Product", "FG-MAIN", Qty: 0.5m, ValuationType: "Valuation Rate", CostAllocationPer: 10m, Cost: 10m),
            });

        normalized[0].CostAllocationPer.ShouldBe(30m);
        normalized[0].Cost.ShouldBe(0m);
        normalized[1].CostAllocationPer.ShouldBe(0m);
        normalized[1].Cost.ShouldBe(5m);
        normalized[2].CostAllocationPer.ShouldBe(0m);
        normalized[2].Cost.ShouldBe(0m);

        // Over-100% cost allocation throws
        Should.Throw<BusinessException>(() => BomCreatorService.ValidateAndNormalizeSecondaryItems(
            isProcessManufacturing: true,
            rootLevelName: "Batch",
            rootProcessLossPercentage: 0m,
            nodeItemCodeByNodeId: nodeItems,
            levelNameByNodeId: levelNames,
            partProcessLossByNodeId: null,
            assemblyNodeIds: assemblyNodes,
            secondaryItems: new[]
            {
                new BomCreatorSecondaryItemInput(0, "Co-Product", "CO-A", Qty: 1m, ValuationType: "% of Component Cost", CostAllocationPer: 60m),
                new BomCreatorSecondaryItemInput(0, "Co-Product", "CO-B", Qty: 1m, ValuationType: "% of Component Cost", CostAllocationPer: 50m),
            }));

        // Self-reference with non-Valuation Rate throws
        Should.Throw<BusinessException>(() => BomCreatorService.ValidateAndNormalizeSecondaryItems(
            isProcessManufacturing: false,
            rootLevelName: "Main Assembly",
            rootProcessLossPercentage: 0m,
            nodeItemCodeByNodeId: nodeItems,
            levelNameByNodeId: levelNames,
            partProcessLossByNodeId: null,
            assemblyNodeIds: assemblyNodes,
            secondaryItems: new[]
            {
                new BomCreatorSecondaryItemInput(0, "Co-Product", "FG-MAIN", Qty: 1m, ValuationType: "% of Component Cost", CostAllocationPer: 10m),
            }));

        // Discrete scaling multiplies qty & cost by BOM quantity and catches fractional whole-number UOM loss
        var (discreteRows, discreteProblems) = BomCreatorService.BuildScaledSecondaryItemsAndCheckWholeNumberLoss(
            isProcessManufacturing: false,
            nodeId: 0,
            nodeItemCode: "FG-MAIN",
            bomQuantity: 5m,
            nodeProcessLossPercentage: 5m, // 5 * 5% = 0.25 (fractional!)
            secondaryItems: normalized,
            wholeNumberUomItemCodes: new HashSet<string> { "FG-MAIN", "CO-1" });

        discreteRows.Single(r => r.ItemCode == "CO-1").Qty.ShouldBe(10m); // 2 * 5
        discreteRows.Single(r => r.ItemCode == "SCRAP-1").Cost.ShouldBe(25m); // 5 * 5
        discreteProblems.Count.ShouldBe(1);
        discreteProblems[0].ShouldContain("FG-MAIN");

        // Process manufacturing keeps batch qty (factor = 1) and root process loss = 0
        var (processRows, processProblems) = BomCreatorService.BuildScaledSecondaryItemsAndCheckWholeNumberLoss(
            isProcessManufacturing: true,
            nodeId: 0,
            nodeItemCode: "FG-MAIN",
            bomQuantity: 50m,
            nodeProcessLossPercentage: 5m,
            secondaryItems: normalized,
            wholeNumberUomItemCodes: new HashSet<string> { "FG-MAIN" });

        processRows.Single(r => r.ItemCode == "CO-1").Qty.ShouldBe(2m); // factor 1
        processProblems.ShouldBeEmpty();
    }

    // ── PR #71685: JobCard semi-FG WO qty guard & alternative free workstations ──

    [Fact]
    public void JobCard_ShouldSkipSemiFgWorkOrderQtyAndFindFreeAlternativeWorkstations()
    {
        var fgItem = Guid.NewGuid();
        var semiFgItem = Guid.NewGuid();

        JobCard.ShouldUpdateWorkOrderFinalQty(hasSemiFgBom: false, trackSemiFinishedGoods: true, finishedGoodItemId: semiFgItem, workOrderProductionItemId: fgItem)
            .ShouldBeFalse();
        JobCard.ShouldUpdateWorkOrderFinalQty(hasSemiFgBom: false, trackSemiFinishedGoods: true, finishedGoodItemId: fgItem, workOrderProductionItemId: fgItem)
            .ShouldBeTrue();
        JobCard.ShouldUpdateWorkOrderFinalQty(hasSemiFgBom: true, trackSemiFinishedGoods: true, finishedGoodItemId: semiFgItem, workOrderProductionItemId: fgItem)
            .ShouldBeTrue();

        var alts = JobCard.GetAlternativeWorkstations("WS-Primary", new[] { "WS-Alt1", "WS-Alt2" });
        alts.ShouldBe(new[] { "WS-Primary", "WS-Alt1", "WS-Alt2" });

        var t0 = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var free = JobCard.GetWorkstationsFreeAt(
            fromTime: t0,
            candidateWorkstations: alts,
            capacityByWorkstation: new Dictionary<string, int>
            {
                ["WS-Primary"] = 1,
                ["WS-Alt1"] = 2,
                ["WS-Alt2"] = 1,
            },
            occupiedSlots: new (string, DateTime, DateTime?)[]
            {
                // Running (open) time log occupies WS-Primary
                ("WS-Primary", t0.AddMinutes(-15), null),
                // One scheduled slot occupies 1 of 2 capacity on WS-Alt1 -> still free!
                ("WS-Alt1", t0.AddMinutes(-10), t0.AddMinutes(30)),
                // Scheduled slot occupies full capacity of WS-Alt2 -> busy
                ("WS-Alt2", t0, t0.AddMinutes(20)),
            });

        free.ShouldContain("WS-Alt1");
        free.ShouldNotContain("WS-Primary");
        free.ShouldNotContain("WS-Alt2");
    }

    // ── PR #71685: StockEntry FG cost allocation on Job-Card-only stages ──

    [Fact]
    public void StockEntryManager_ShouldApplyFgCostAllocationWhenJobCardPresentWithoutBom()
    {
        var secondaryRowId = Guid.NewGuid();
        var items = new List<StockEntryItem>
        {
            new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2m, null, Guid.NewGuid(), 10m)
            {
                SecondaryItemType = "Co-Product",
                BomSecondaryItemId = secondaryRowId,
            },
        };
        var bomSecondaryItems = new List<(Guid, decimal)> { (secondaryRowId, 25m) };

        // JobCard without BOM still applies 75% (100 - 25) FG cost allocation
        var rateWithJobCard = StockEntryManager.ApplyFinishedGoodCostAllocationRate(
            basicRate: 200m, bomId: null, jobCardId: Guid.NewGuid(), items, bomSecondaryItems);
        rateWithJobCard.ShouldBe(150m);

        // Neither BOM nor JobCard leaves rate unchanged
        var rateUnlinked = StockEntryManager.ApplyFinishedGoodCostAllocationRate(
            basicRate: 200m, bomId: null, jobCardId: null, items, bomSecondaryItems);
        rateUnlinked.ShouldBe(200m);
    }
}
