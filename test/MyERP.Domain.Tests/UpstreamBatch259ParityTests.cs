using System;
using System.Collections.Generic;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 259:
/// - PR #63842: Plant Floor Process Formula engine (sequences, parallel weight splits, yield loss,
///   balance-ingredient solver, validation problems) and Plant Run flow engine (output limits,
///   lot share, planned output, closing qty, stage state)
/// </summary>
public class UpstreamBatch259ParityTests
{
    // ── PR #63842: ProcessFormula engine ──

    [Fact]
    public void EvaluateProcessFormula_ShouldSolveBalanceIngredient_AcrossSequentialStagesWithYieldLoss()
    {
        // Target finished good: 10 kg per unit; BatchQty = 20 units.
        // Stage 1 (Mixing, 80% yield): RM-A = 2.5 kg + Water (balance).
        // Stage 2 (Packing, Filling Line): Packaging Bottle = 1 Nos.
        // Needed input to Stage 1 for 10 kg output at 80% yield = 12.5 kg -> Water balance = 10 kg.
        var input = new ProcessFormulaInput(
            FinishedGoodItemCode: "FG-JUICE",
            BatchQty: 20m,
            OutputWeightPerUnit: 10m,
            WeightUom: "Kg",
            RawMaterialWarehouse: "Stores - CO",
            SkipSemiFinishedGoods: false,
            Operations: new[]
            {
                new ProcessFormulaStageInput(1, "Mixing", "Mixer-1", "Mix-WH", IsPackingMachine: false, YieldPercentage: 80m, OutputItemCode: "SFG-MIX"),
                new ProcessFormulaStageInput(2, "Filling", "Filler-1", "Fill-WH", IsPackingMachine: true),
            },
            Materials: new[]
            {
                new ProcessFormulaMaterialInput(1, "RM-CONCENTRATE", 2.5m, IsBalanceItem: false, Uom: "Kg", StockUom: "Kg"),
                new ProcessFormulaMaterialInput(1, "RM-WATER", 0m, IsBalanceItem: true, Uom: "Kg", StockUom: "Kg"),
                new ProcessFormulaMaterialInput(2, "PKG-BOTTLE", 1m, IsBalanceItem: false, Uom: "Nos", StockUom: "Nos"),
            },
            WeightFactorsByItemCode: new Dictionary<string, decimal>
            {
                ["RM-CONCENTRATE"] = 1m,
                ["RM-WATER"] = 1m,
                ["SFG-MIX"] = 1m,
            });

        var result = BomCreatorService.EvaluateProcessFormula(input);

        result.CanCompute.ShouldBeTrue();
        result.Problems.ShouldBeEmpty();
        result.BalanceWeight.ShouldBe(10m);
        result.SolvedBalanceQty.ShouldBe(10m);
        result.ChargedWeight.ShouldBe(12.5m);
        result.MadeWeight.ShouldBe(10m);
        result.Stages.Count.ShouldBe(2);
        result.Stages[0].SequenceId.ShouldBe(1);
        result.Stages[0].InputWeight.ShouldBe(12.5m);
        result.Stages[0].OutputWeight.ShouldBe(10m);
        result.Stages[0].WeightLoss.ShouldBe(2.5m);
        result.Stages[0].OutputQty.ShouldBe(10m);
        result.Stages[0].BatchOutputQty.ShouldBe(200m);
        result.Stages[1].IsPackingStage.ShouldBeTrue();
        result.Stages[1].OutputQty.ShouldBe(1m);
        result.Stages[1].BatchOutputQty.ShouldBe(20m);
    }

    [Fact]
    public void EvaluateProcessFormula_ShouldSplitCarriedWeightEvenlyAcrossParallelStages()
    {
        // Sequence 1: Stage 1 (10 kg input, 100% yield -> 10 kg carried)
        // Sequence 2 (Parallel): Stage 2A (50% of 10 = 5 kg, 90% yield -> 4.5) + Stage 2B (5 kg + 2 kg RM = 7 kg, 100% yield -> 7)
        // Total made = 11.5 kg matching OutputWeightPerUnit = 11.5 kg.
        var input = new ProcessFormulaInput(
            FinishedGoodItemCode: "FG-BLEND",
            BatchQty: 1m,
            OutputWeightPerUnit: 11.5m,
            WeightUom: "Kg",
            RawMaterialWarehouse: "Stores - CO",
            SkipSemiFinishedGoods: true,
            Operations: new[]
            {
                new ProcessFormulaStageInput(1, "Prep", "WS-1", "WH-1", IsPackingMachine: false, YieldPercentage: 100m, IsParallel: true), // first op forced non-parallel
                new ProcessFormulaStageInput(2, "Cook-A", "WS-2A", "WH-2A", IsPackingMachine: false, YieldPercentage: 90m, IsParallel: false),
                new ProcessFormulaStageInput(3, "Cook-B", "WS-2B", "WH-2B", IsPackingMachine: false, YieldPercentage: 100m, IsParallel: true),
                new ProcessFormulaStageInput(4, "Bagging", "WS-Pack", "WH-Pack", IsPackingMachine: true, IsParallel: false),
            },
            Materials: new[]
            {
                new ProcessFormulaMaterialInput(1, "RM-BASE", 10m),
                new ProcessFormulaMaterialInput(3, "RM-SPICE", 2m),
                new ProcessFormulaMaterialInput(4, "PKG-BAG", 1m),
            },
            WeightFactorsByItemCode: new Dictionary<string, decimal>
            {
                ["RM-BASE"] = 1m,
                ["RM-SPICE"] = 1m,
            });

        var result = BomCreatorService.EvaluateProcessFormula(input);

        result.CanCompute.ShouldBeTrue();
        result.Problems.ShouldBeEmpty();
        result.Stages[0].SequenceId.ShouldBe(1);
        result.Stages[1].SequenceId.ShouldBe(2);
        result.Stages[2].SequenceId.ShouldBe(2);
        result.Stages[3].SequenceId.ShouldBe(3);
        result.Stages[1].InputWeight.ShouldBe(5m);
        result.Stages[1].OutputWeight.ShouldBe(4.5m);
        result.Stages[2].InputWeight.ShouldBe(7m);
        result.Stages[2].OutputWeight.ShouldBe(7m);
        result.MadeWeight.ShouldBe(11.5m);
    }

    [Fact]
    public void EvaluateProcessFormula_ShouldReportProblems_ForOvershootBalanceParallelLastOpAndUomMismatch()
    {
        var input = new ProcessFormulaInput(
            FinishedGoodItemCode: "FG-X",
            BatchQty: 1m,
            OutputWeightPerUnit: 5m,
            WeightUom: "Kg",
            RawMaterialWarehouse: null,
            SkipSemiFinishedGoods: false,
            Operations: new[]
            {
                new ProcessFormulaStageInput(1, "Mix", "WS-1", "WH-1", IsPackingMachine: false, YieldPercentage: 100m, OutputItemCode: "SFG-1"),
                new ProcessFormulaStageInput(2, "Pack", "WS-2", "WH-2", IsPackingMachine: true, IsParallel: true),
            },
            Materials: new[]
            {
                new ProcessFormulaMaterialInput(1, "RM-A", 6m, IsBalanceItem: false, Uom: "Gram", StockUom: "Kg"),
                new ProcessFormulaMaterialInput(1, "RM-WATER", 0m, IsBalanceItem: true, Uom: "Kg", StockUom: "Kg"),
                new ProcessFormulaMaterialInput(2, "PKG-1", 1m, Uom: "Nos", StockUom: "Nos"),
            },
            WeightFactorsByItemCode: new Dictionary<string, decimal>
            {
                ["RM-A"] = 1m,
                ["RM-WATER"] = 1m,
                ["SFG-1"] = 1m,
            });

        var result = BomCreatorService.EvaluateProcessFormula(input);

        result.Problems.ShouldContain(p => p.Contains("Raw Material Warehouse"));
        result.Problems.ShouldContain(p => p.Contains("RM-WATER has nothing to top up"));
        result.Problems.ShouldContain(p => p.Contains("Clear Parallel on the last operation"));
        result.Problems.ShouldContain(p => p.Contains("Use the stock UOM Kg for RM-A"));
    }

    // ── PR #63842: PlantFlow engine ──

    [Fact]
    public void ComputePlantOutputLimit_ShouldRespectSkipSemiFinishedGoodsVsStandardOffset()
    {
        var earlier = new[]
        {
            (MadeQty: 60m, OperationQty: 100m), // 60% of stageOpQty=50 -> 30
            (MadeQty: 40m, OperationQty: 80m),  // 50% of stageOpQty=50 -> 25 (bottleneck)
        };

        var limitSkipSfg = WorkOrderManager.ComputePlantOutputLimit(
            stageOperationQty: 50m,
            skipsSemiFinishedGoods: true,
            stageDoneQty: 10m,
            stageCompletedQty: 12m,
            earlierStages: earlier);

        var limitStandard = WorkOrderManager.ComputePlantOutputLimit(
            stageOperationQty: 50m,
            skipsSemiFinishedGoods: false,
            stageDoneQty: 10m,
            stageCompletedQty: 12m,
            earlierStages: earlier);

        limitSkipSfg.ShouldBe(15m);
        limitStandard.ShouldBe(13m);
        WorkOrderManager.ComputePlantOutputLimit(50m, false, 0m, 0m, Array.Empty<(decimal, decimal)>()).ShouldBeNull();
    }

    [Fact]
    public void ComputePlantLotShareAndPlannedOutput_ShouldWeightInputsAndRespectWholeNumberUom()
    {
        // Input 1: planned 10 Kg (factor 1), passed 5 Kg -> 5 kg
        // Input 2: planned 20 units (factor 2 => 10 kg), passed 10 units => 5 kg
        // Share = (5+5)/(10+10) = 0.5
        var share = WorkOrderManager.ComputePlantLotShare(new[]
        {
            (PlannedQty: 10m, PassedQty: 5m, WeightFactor: 1m),
            (PlannedQty: 20m, PassedQty: 10m, WeightFactor: 2m),
        });
        share.ShouldBe(0.5m);

        // Stage op qty = 7, doneShare = 0, lotShare = 0.5 => total = 3.5 -> whole-number floor = 3
        var wholePlanned = WorkOrderManager.ComputePlantPlannedOutput(7m, 0m, share, 0m, outputLimit: null, mustBeWholeNumber: true);
        wholePlanned.ShouldBe(3m);

        // Capped by outputLimit = 2.4 -> whole-number floor = 2
        var cappedPlanned = WorkOrderManager.ComputePlantPlannedOutput(7m, 0m, share, 0m, outputLimit: 2.4m, mustBeWholeNumber: true);
        cappedPlanned.ShouldBe(2m);

        // Closing qty rounds UP to whole number
        WorkOrderManager.ComputePlantClosingQty(10m, 6.2m, 0.5m, mustBeWholeNumber: true).ShouldBe(4m);
        WorkOrderManager.ComputePlantClosingQty(10m, 6.2m, 0.5m, mustBeWholeNumber: false).ShouldBe(3.3m);
    }

    [Fact]
    public void EvaluatePlantStageFlowState_ShouldHandleBothSkipSfgAndTrackedSfgModes()
    {
        // Skip-SFG mode: earlier stages all done, no remaining output limit, no open card => Done
        var skipDone = WorkOrderManager.EvaluatePlantStageFlowState(
            hasAnyCards: true,
            hasOpenCard: false,
            waitsForEarlierStages: true,
            outputLimit: 0m,
            allEarlierStagesDone: true,
            upstreamInputs: null);
        skipDone.HasInput.ShouldBeFalse();
        skipDone.IsDone.ShouldBeTrue();

        // Tracked-SFG mode: one input still waiting > epsilon => HasInput=true, IsDone=false
        var trackedWaiting = WorkOrderManager.EvaluatePlantStageFlowState(
            hasAnyCards: true,
            hasOpenCard: false,
            waitsForEarlierStages: false,
            outputLimit: null,
            allEarlierStagesDone: true,
            upstreamInputs: new[]
            {
                (MadeQty: 10m, WaitingQty: 2m, SourceStageDone: true),
                (MadeQty: 5m, WaitingQty: 0m, SourceStageDone: true),
            });
        trackedWaiting.HasInput.ShouldBeTrue();
        trackedWaiting.IsDone.ShouldBeFalse();

        // Tracked-SFG mode: one input not yet made (MadeQty=0) => HasInput=false even if another input waits
        var trackedBlocked = WorkOrderManager.EvaluatePlantStageFlowState(
            hasAnyCards: true,
            hasOpenCard: true,
            waitsForEarlierStages: false,
            outputLimit: null,
            allEarlierStagesDone: false,
            upstreamInputs: new[]
            {
                (MadeQty: 10m, WaitingQty: 2m, SourceStageDone: true),
                (MadeQty: 0m, WaitingQty: 0m, SourceStageDone: false),
            });
        trackedBlocked.HasInput.ShouldBeFalse();
        trackedBlocked.IsDone.ShouldBeFalse();
    }
}
