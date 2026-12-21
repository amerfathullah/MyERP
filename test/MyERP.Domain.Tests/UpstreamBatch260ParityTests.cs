using System;
using System.Collections.Generic;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 260:
/// - PR #63842 (Part 2): Plant Floor Lot balance-shift compensation &amp; formula-tolerance checks,
///   PickedSerialBatch validation, PlantRunStage phase derivation, and union worked-timing merge.
/// </summary>
public class UpstreamBatch260ParityTests
{
    // ── PR #63842: Plant Lot evaluation ──

    [Fact]
    public void EvaluatePlantLot_ShouldCompensateBalanceIngredient_AndEnforceFormulaTolerance()
    {
        // Operation qty = 100, lot output = 50 -> scale = 0.5
        // RM-A planned = 20 * 0.5 = 10 kg; operator puts 10.4 kg (+4%, within ±5% tolerance)
        // RM-WATER (balance) planned = 80 * 0.5 = 40 kg -> compensated by -0.4 kg = 39.6 kg
        var okLot = new PlantLotInput(
            OperationQty: 100m,
            LotShare: 0.5m,
            OutputQty: 50m,
            ClosingQty: 52m,
            IsLastLot: true,
            IsPackingStage: true,
            WaitsForEarlierStages: false,
            FormulaTolerance: 5m,
            Items: new[]
            {
                new PlantLotItemInput("r1", "RM-A", "Concentrate", "Kg", OperationPlannedQty: 20m, RequestedQty: 10.4m, WeightFactor: 1m, InStockQty: 50m),
                new PlantLotItemInput("r2", "RM-WATER", "Water", "Kg", OperationPlannedQty: 80m, RequestedQty: null, IsBalanceItem: true, WeightFactor: 1m, InStockQty: 100m),
            });

        var okResult = WorkOrderManager.EvaluatePlantLot(okLot);
        okResult.AllErrors.ShouldBeEmpty();
        okResult.ForQuantity.ShouldBe(52m); // last lot on packing stage uses max(outputQty, closingQty)
        okResult.ResolvedQuantities["r2"].ShouldBe(39.6m);

        // Now push RM-A to 11.2 kg (+12% > ±5%) -> tolerance error
        var offLot = okLot with
        {
            Items = new[]
            {
                new PlantLotItemInput("r1", "RM-A", "Concentrate", "Kg", OperationPlannedQty: 20m, RequestedQty: 11.2m, WeightFactor: 1m, InStockQty: 50m),
                new PlantLotItemInput("r2", "RM-WATER", "Water", "Kg", OperationPlannedQty: 80m, RequestedQty: null, IsBalanceItem: true, WeightFactor: 1m, InStockQty: 100m),
            }
        };

        var offResult = WorkOrderManager.EvaluatePlantLot(offLot);
        offResult.RowErrors.ShouldContainKey("r1");
        offResult.RowErrors["r1"].ShouldBe("Concentrate is 12.0% off the formula. The allowed range is ±5%.");
    }

    [Fact]
    public void EvaluatePlantLot_ShouldReportWaitingQtyStockAndStageErrors()
    {
        var input = new PlantLotInput(
            OperationQty: 10m,
            LotShare: 0m,
            OutputQty: 0m,
            ClosingQty: 10m,
            IsLastLot: false,
            IsPackingStage: false,
            WaitsForEarlierStages: true,
            FormulaTolerance: 2m,
            Items: new[]
            {
                new PlantLotItemInput("in1", "SFG-1", "Mix", "Kg", OperationPlannedQty: 10m, RequestedQty: 6m, IsUpstreamInput: true, WaitingQty: 4m, SourceStageName: "Mixing"),
                new PlantLotItemInput("rm1", "RM-1", "Sugar", "Kg", OperationPlannedQty: 5m, RequestedQty: 8m, InStockQty: 3m, AllowNegativeStock: false),
            });

        var result = WorkOrderManager.EvaluatePlantLot(input);
        result.StageError.ShouldBe("Finish some of the quantity in the operations before this one first");
        result.RowErrors["in1"].ShouldBe("Only 4 Kg of Mix is waiting from Mixing");
        result.RowErrors["rm1"].ShouldBe("Only 3 Kg of Sugar is in stock");
    }

    // ── PR #63842: PickedSerialBatch validation ──

    [Fact]
    public void ValidatePlantPickedSerialBatch_ShouldValidateMatchingTotalsAndRejectInvalidPicks()
    {
        var rows = new Dictionary<string, PlantPickTargetRow>
        {
            ["jc-1"] = new("ITEM-BATCH", Qty: 5m, ConversionFactor: 2m), // required = 10
            ["jc-2"] = new("ITEM-INHERITED", Qty: 2m, ConversionFactor: 1m, ExistingSerialAndBatchBundle: "SABB-001"),
        };

        // Valid batch pick summing to 10
        Should.NotThrow(() => WorkOrderManager.ValidatePlantPickedSerialBatch(
            rows,
            new Dictionary<string, PlantSerialBatchPick>
            {
                ["jc-1"] = new(BatchQuantities: new Dictionary<string, decimal> { ["B-1"] = 4m, ["B-2"] = 6m }),
            }));

        // Unknown job card item
        var unknownEx = Should.Throw<BusinessException>(() => WorkOrderManager.ValidatePlantPickedSerialBatch(
            rows,
            new Dictionary<string, PlantSerialBatchPick> { ["jc-999"] = new(SerialNos: new[] { "SN-1" }) }));
        (unknownEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("does not consume");

        // Inherited bundle rejected
        var inheritedEx = Should.Throw<BusinessException>(() => WorkOrderManager.ValidatePlantPickedSerialBatch(
            rows,
            new Dictionary<string, PlantSerialBatchPick> { ["jc-2"] = new(SerialNos: new[] { "SN-1", "SN-2" }) }));
        (inheritedEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("already takes its serial and batch nos from the operation before");

        // Quantity mismatch rejected
        var mismatchEx = Should.Throw<BusinessException>(() => WorkOrderManager.ValidatePlantPickedSerialBatch(
            rows,
            new Dictionary<string, PlantSerialBatchPick>
            {
                ["jc-1"] = new(BatchQuantities: new Dictionary<string, decimal> { ["B-1"] = 7m }),
            }));
        (mismatchEx.Data["detail"]?.ToString() ?? string.Empty).ShouldBe("Pick 10 of ITEM-BATCH. The picked serial and batch nos add up to 7.");
    }

    // ── PR #63842: Stage phase & union worked timing ──

    [Theory]
    [InlineData(true, true, true, true, true, false, true, "done")]
    [InlineData(false, false, false, false, true, false, false, "waiting")]
    [InlineData(false, true, false, false, true, false, false, "waiting")]
    [InlineData(false, true, false, true, true, false, false, "ready")]
    [InlineData(false, true, false, true, true, true, false, "processing")]
    [InlineData(false, true, false, true, true, false, true, "processing")]
    public void ResolvePlantStagePhase_ShouldReturnExpectedPhase(
        bool isDone, bool hasCard, bool isSubmitted, bool hasStarted,
        bool hasMaterials, bool skipTransfer, bool hasTransferred, string expected)
    {
        WorkOrderManager.ResolvePlantStagePhase(
            isDone, hasCard, isSubmitted, hasStarted, hasMaterials, skipTransfer, hasTransferred)
            .ShouldBe(expected);
    }

    [Fact]
    public void ComputeUnionWorkedTiming_ShouldMergeOverlappingSpansAndTrackOpenSpan()
    {
        var t0 = new DateTime(2026, 12, 21, 8, 0, 0, DateTimeKind.Utc);
        // Span 1: 08:00 - 08:30 (1800s)
        // Span 2: 08:15 - 08:45 (overlaps -> merged 08:00 - 08:45 = 2700s)
        // Span 3: 09:00 - 09:10 (600s -> total closed = 3300s)
        // Span 4: 09:30 - open (RunningSince = 09:30)
        // Span 5: 09:40 - 09:50 (covered by open Span 4)
        var (workedSeconds, runningSince) = WorkOrderManager.ComputeUnionWorkedTiming(new (DateTime?, DateTime?)[]
        {
            (t0.AddMinutes(15), t0.AddMinutes(45)),
            (t0, t0.AddMinutes(30)),
            (t0.AddMinutes(60), t0.AddMinutes(70)),
            (t0.AddMinutes(90), null),
            (t0.AddMinutes(100), t0.AddMinutes(110)),
        });

        workedSeconds.ShouldBe(3300d);
        runningSince.ShouldBe(t0.AddMinutes(90));
    }
}
