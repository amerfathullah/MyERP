using System.Linq;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 264:
/// - PR #71685 (Part 2): BOM Creator duplicate assembly settings comparison (operations, secondary items,
///   process loss), Process Formula material/stage conflict checks (FG in materials, stage output in materials,
///   packing material in raw materials, parallel final operation), and stage sequence/output/batch normalization.
/// </summary>
public class UpstreamBatch264ParityTests
{
    [Fact]
    public void ValidateDuplicateAssemblySettings_ShouldFlagDifferentMaterialsOrDifferentRoutingSettings()
    {
        var baseNode = new AssemblyNodeSettingsSnapshot(
            NodeId: 1,
            PartName: "Frame Left",
            ItemCode: "ASM-FRAME",
            ProcessLossPercentage: 2m,
            Materials: new[] { "STEEL:10" },
            SecondaryItems: new[] { "SCRAP-STEEL:0.5" },
            Operations: new[] { "Cut:15", "Weld:20" });

        // Identical duplicate assembly -> no problem
        var matching = baseNode with { NodeId = 2, PartName = "Frame Right" };
        BomCreatorService.ValidateDuplicateAssemblySettings(new[] { baseNode, matching }).ShouldBeEmpty();

        // Different materials -> raw materials error
        var diffMaterials = baseNode with { NodeId = 3, PartName = "Frame Alt", Materials = new[] { "ALUM:10" } };
        var matProblems = BomCreatorService.ValidateDuplicateAssemblySettings(new[] { baseNode, diffMaterials });
        matProblems.Count.ShouldBe(1);
        matProblems[0].ShouldContain("different raw materials");

        // Same materials, different operations / secondary items / process loss -> settings error
        var diffOps = baseNode with { NodeId = 4, PartName = "Frame V2", Operations = new[] { "Cut:15", "Paint:10" } };
        var opsProblems = BomCreatorService.ValidateDuplicateAssemblySettings(new[] { baseNode, diffOps });
        opsProblems.Count.ShouldBe(1);
        opsProblems[0].ShouldContain("different operations, secondary items or process loss");

        var diffLoss = baseNode with { NodeId = 5, PartName = "Frame V3", ProcessLossPercentage = 5m };
        var lossProblems = BomCreatorService.ValidateDuplicateAssemblySettings(new[] { baseNode, diffLoss });
        lossProblems.Count.ShouldBe(1);
        lossProblems[0].ShouldContain("different operations, secondary items or process loss");
    }

    [Fact]
    public void ValidateProcessFormulaConflicts_ShouldDetectFgStageOutputPackingReuseAndFinalParallel()
    {
        var stages = new[]
        {
            new ProcessFormulaStageInput(1, "Mixing", "WS-1", "WH-1", IsPackingMachine: false, OutputItemCode: "SFG-MIX"),
            new ProcessFormulaStageInput(2, "Heating", "WS-2", "WH-2", IsPackingMachine: false, OutputItemCode: "SFG-HOT"),
            new ProcessFormulaStageInput(3, "Packing", "WS-3", "WH-3", IsPackingMachine: true, IsParallel: true),
        };

        var materials = new[]
        {
            new ProcessFormulaMaterialInput(1, "FG-SYRUP", 1m),   // FG in materials
            new ProcessFormulaMaterialInput(2, "SFG-MIX", 5m),    // Stage output in materials
            new ProcessFormulaMaterialInput(1, "BOTTLE-1L", 2m),  // Packing material reused in raw materials
            new ProcessFormulaMaterialInput(3, "BOTTLE-1L", 1m),  // Actual packing material
        };

        var problems = BomCreatorService.ValidateProcessFormulaConflicts("FG-SYRUP", stages, materials);

        problems.ShouldContain(p => p.Contains("FG-SYRUP") && p.Contains("finished good"));
        problems.ShouldContain(p => p.Contains("SFG-MIX") && p.Contains("made by Mixing"));
        problems.ShouldContain(p => p.Contains("BOTTLE-1L") && p.Contains("packing material of Packing"));
        problems.ShouldContain(p => p.Contains("Clear Parallel on the last operation"));
    }

    [Fact]
    public void NormalizeProcessStageOutputs_ShouldAssignSequenceIdsClearSkipSfgAndComputeBatchOutputs()
    {
        var stages = new (ProcessFormulaStageInput Stage, decimal PerUnitOutputQty)[]
        {
            // First stage IsParallel=true gets cleared to false; SequenceId = 1
            (new ProcessFormulaStageInput(10, "Mix A", "WS-1", "WH-1", IsPackingMachine: false, IsParallel: true, OutputItemCode: "SFG-A"), 2m),
            // Parallel with Mix A -> SequenceId = 1
            (new ProcessFormulaStageInput(20, "Mix B", "WS-2", "WH-2", IsPackingMachine: false, IsParallel: true, OutputItemCode: "FG-FINAL"), 3m),
            // Packing last stage -> SequenceId = 2, OutputItemCode forced to FG-FINAL
            (new ProcessFormulaStageInput(30, "Pack", "WS-3", "WH-3", IsPackingMachine: true, IsParallel: false, OutputItemCode: null), 1m),
        };

        // Tracked semi-FG mode: Mix A keeps SFG-A (batch output = 2*50 = 100); Mix B matched FG so cleared (batch output = 0); Pack gets FG-FINAL (batch output = 1*50 = 50)
        var tracked = BomCreatorService.NormalizeProcessStageOutputs("FG-FINAL", batchQty: 50m, skipSemiFinishedGoods: false, stages);
        tracked[0].SequenceId.ShouldBe(1);
        tracked[0].IsParallel.ShouldBeFalse();
        tracked[0].OutputItemCode.ShouldBe("SFG-A");
        tracked[0].BatchOutputQuantity.ShouldBe(100m);

        tracked[1].SequenceId.ShouldBe(1);
        tracked[1].IsParallel.ShouldBeTrue();
        tracked[1].OutputItemCode.ShouldBeNull();
        tracked[1].BatchOutputQuantity.ShouldBe(0m);

        tracked[2].SequenceId.ShouldBe(2);
        tracked[2].OutputItemCode.ShouldBe("FG-FINAL");
        tracked[2].BatchOutputQuantity.ShouldBe(50m);

        // Skip semi-FG mode: all non-final outputs cleared, only last stage outputs FG-FINAL
        var skipped = BomCreatorService.NormalizeProcessStageOutputs("FG-FINAL", batchQty: 50m, skipSemiFinishedGoods: true, stages);
        skipped[0].OutputItemCode.ShouldBeNull();
        skipped[0].BatchOutputQuantity.ShouldBe(0m);
        skipped[1].OutputItemCode.ShouldBeNull();
        skipped[2].OutputItemCode.ShouldBe("FG-FINAL");
        skipped[2].BatchOutputQuantity.ShouldBe(50m);
    }
}
