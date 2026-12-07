using System;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Projects.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch135ParityTests
{
    [Fact]
    public void TimesheetMissingFromTime_BackCalculatesFromToTimeAndHoursAndEnforcesOnSubmit()
    {
        var toTime = new DateTime(2026, 12, 7, 17, 0, 0, DateTimeKind.Utc);
        var resolved = Timesheet.ResolveMissingFromTime(null, toTime, 4.5m);
        resolved.ShouldBe(new DateTime(2026, 12, 7, 12, 30, 0, DateTimeKind.Utc));

        var explicitFrom = new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);
        Timesheet.ResolveMissingFromTime(explicitFrom, toTime, 4.5m).ShouldBe(explicitFrom);
        Timesheet.ResolveMissingFromTime(null, toTime, 0m).ShouldBeNull();

        // Later save on legacy row with ToTime passes when requireFromTime is false
        Should.NotThrow(() => Timesheet.ValidateTimeLogMandatoryFields(1, null, toTime, requireFromTime: false));

        // Submit requires FromTime even when ToTime is present
        var submitEx = Should.Throw<BusinessException>(() =>
            Timesheet.ValidateTimeLogMandatoryFields(2, null, toTime, requireFromTime: true));
        (submitEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Row 2");

        // Missing both FromTime and ToTime fails on save too
        Should.Throw<BusinessException>(() =>
            Timesheet.ValidateTimeLogMandatoryFields(1, null, null, requireFromTime: false));
    }

    [Fact]
    public void SubAssemblyOperationScale_ScalesByProcessLossForSubAssembliesOnly()
    {
        // Sub-assembly BOM: qty 10 with 20% process loss -> good_qty = 8
        // Needed exploded qty = 16 -> operationQty = 16 / 8 = 2, scaledBomBatchQty = 2 * 10 = 20
        var sub = BillOfMaterials.ComputeSubAssemblyOperationScale(
            bomQty: 10m,
            processLossPercentage: 20m,
            explodedQty: 16m,
            isRoot: false);
        sub.GoodQty.ShouldBe(8m);
        sub.OperationQty.ShouldBe(2m);
        sub.ScaledBomBatchQty.ShouldBe(20m);

        // Root BOM does not scale by process loss
        var root = BillOfMaterials.ComputeSubAssemblyOperationScale(
            bomQty: 10m,
            processLossPercentage: 20m,
            explodedQty: 10m,
            isRoot: true);
        root.GoodQty.ShouldBe(10m);
        root.OperationQty.ShouldBe(1m);
        root.ScaledBomBatchQty.ShouldBe(10m);
    }

    [Fact]
    public void AssetSyncSalvageValueOnSave_DerivesOneFieldFromTheOtherWhenOnlyOneChanges()
    {
        // New row with salvage percentage 15% on 1000 -> expected value 150
        var fromPct = Asset.SyncSalvageValueOnSave(
            isSplitAsset: false,
            calculateDepreciation: true,
            netPurchaseAmount: 1000m,
            purchaseAmountChanged: false,
            currentExpectedValue: 0m,
            currentSalvagePercentage: 15m);
        fromPct.ExpectedValueAfterUsefulLife.ShouldBe(150m);
        fromPct.SalvageValuePercentage.ShouldBe(15m);

        // Changing expected value alone to 250 -> derives percentage 25%
        var fromVal = Asset.SyncSalvageValueOnSave(
            isSplitAsset: false,
            calculateDepreciation: true,
            netPurchaseAmount: 1000m,
            purchaseAmountChanged: false,
            currentExpectedValue: 250m,
            currentSalvagePercentage: 15m,
            previousExpectedValue: 150m,
            previousSalvagePercentage: 15m);
        fromVal.ExpectedValueAfterUsefulLife.ShouldBe(250m);
        fromVal.SalvageValuePercentage.ShouldBe(25m);

        // Purchase amount change with unchanged percentage recomputes expected value
        var fromPurchaseChange = Asset.SyncSalvageValueOnSave(
            isSplitAsset: false,
            calculateDepreciation: true,
            netPurchaseAmount: 2000m,
            purchaseAmountChanged: true,
            currentExpectedValue: 250m,
            currentSalvagePercentage: 25m,
            previousExpectedValue: 250m,
            previousSalvagePercentage: 25m);
        fromPurchaseChange.ExpectedValueAfterUsefulLife.ShouldBe(500m);

        // Changing both fields together leaves both untouched
        var bothChanged = Asset.SyncSalvageValueOnSave(
            isSplitAsset: false,
            calculateDepreciation: true,
            netPurchaseAmount: 1000m,
            purchaseAmountChanged: false,
            currentExpectedValue: 300m,
            currentSalvagePercentage: 20m,
            previousExpectedValue: 150m,
            previousSalvagePercentage: 15m);
        bothChanged.ExpectedValueAfterUsefulLife.ShouldBe(300m);
        bothChanged.SalvageValuePercentage.ShouldBe(20m);

        // Split asset skips sync
        var split = Asset.SyncSalvageValueOnSave(
            isSplitAsset: true,
            calculateDepreciation: true,
            netPurchaseAmount: 1000m,
            purchaseAmountChanged: false,
            currentExpectedValue: 0m,
            currentSalvagePercentage: 15m);
        split.ExpectedValueAfterUsefulLife.ShouldBe(0m);
    }

    [Fact]
    public void AssetRepairAndValueAdjustment_RequireSubmittedAsset()
    {
        Should.NotThrow(() => AssetRepair.ValidateAssetEligibleForRepair(AssetStatus.Submitted, "AST-001"));
        Should.NotThrow(() => AssetValueAdjustment.ValidateAssetSubmitted(AssetStatus.PartiallyDepreciated, "AST-001"));

        var repairDraftEx = Should.Throw<BusinessException>(() =>
            AssetRepair.ValidateAssetEligibleForRepair(AssetStatus.Draft, "AST-001"));
        (repairDraftEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("must be submitted");

        var repairSoldEx = Should.Throw<BusinessException>(() =>
            AssetRepair.ValidateAssetEligibleForRepair(AssetStatus.Sold, "AST-001"));
        (repairSoldEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be repaired");

        var adjDraftEx = Should.Throw<BusinessException>(() =>
            AssetValueAdjustment.ValidateAssetSubmitted(AssetStatus.Draft, "AST-002"));
        (adjDraftEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("must be submitted");
    }
}
