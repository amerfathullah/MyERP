using System;
using MyERP.Assets.DomainServices;
using MyERP.Maintenance;
using MyERP.Maintenance.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch115ParityTests
{
    [Fact]
    public void AssetMaintenanceTask_CalculateNextDueDate_ComparesDatesAndRespectsLaterStartDate_Commit039236bc84()
    {
        var startDate = new DateTime(2026, 12, 10, 9, 0, 0);

        // Last completion earlier than start date -> must advance from StartDate, not earlier LastCompletionDate
        var earlierCompletion = new DateTime(2026, 12, 5, 16, 0, 0);
        var nextFromEarlier = AssetMaintenanceTask.CalculateNextDueDate(
            MaintenancePeriodicity.Monthly, startDate, endDate: null, lastCompletionDate: earlierCompletion);
        nextFromEarlier.ShouldNotBeNull();
        nextFromEarlier!.Value.Date.ShouldBe(new DateTime(2027, 1, 10));

        // Same calendar day with later timestamp -> treated as same date, advances from StartDate
        var sameDayLaterTime = new DateTime(2026, 12, 10, 22, 30, 0);
        var nextSameDay = AssetMaintenanceTask.CalculateNextDueDate(
            MaintenancePeriodicity.Daily, startDate, endDate: null, lastCompletionDate: sameDayLaterTime);
        nextSameDay.ShouldNotBeNull();
        nextSameDay!.Value.ShouldBe(startDate.AddDays(1));

        // Strictly later completion date -> advances from LastCompletionDate
        var laterCompletion = new DateTime(2026, 12, 15, 11, 0, 0);
        var nextFromLater = AssetMaintenanceTask.CalculateNextDueDate(
            MaintenancePeriodicity.Monthly, startDate, endDate: null, lastCompletionDate: laterCompletion);
        nextFromLater.ShouldNotBeNull();
        nextFromLater!.Value.Date.ShouldBe(new DateTime(2027, 1, 15));
    }

    [Fact]
    public void AssetLifecycleManager_SyncSalvageValues_HandlesClearCostChangeExplicitValueAndSplit_Commits71762b9175_7e48878f35()
    {
        // 1. Clearing salvage value to 0 clears salvage percentage (71762b9175)
        var (val1, pct1) = AssetLifecycleManager.SyncSalvageValues(
            netPurchaseAmount: 10000m,
            purchaseAmountChanged: false,
            calculateDepreciation: true,
            isSplitAsset: false,
            currentSalvageValue: 0m,
            currentSalvagePercentage: 10m,
            previousSalvageValue: 1000m,
            previousSalvagePercentage: 10m);
        val1.ShouldBe(0m);
        pct1.ShouldBe(0m);

        // 2. Clearing salvage percentage to 0 clears salvage value (71762b9175)
        var (val2, pct2) = AssetLifecycleManager.SyncSalvageValues(
            netPurchaseAmount: 10000m,
            purchaseAmountChanged: false,
            calculateDepreciation: true,
            isSplitAsset: false,
            currentSalvageValue: 1000m,
            currentSalvagePercentage: 0m,
            previousSalvageValue: 1000m,
            previousSalvagePercentage: 10m);
        val2.ShouldBe(0m);
        pct2.ShouldBe(0m);

        // 3. Cost change recomputes salvage value from existing percentage (190491a7c2)
        var (val3, pct3) = AssetLifecycleManager.SyncSalvageValues(
            netPurchaseAmount: 15000m,
            purchaseAmountChanged: true,
            calculateDepreciation: true,
            isSplitAsset: false,
            currentSalvageValue: 1000m,
            currentSalvagePercentage: 10m,
            previousSalvageValue: 1000m,
            previousSalvagePercentage: 10m);
        val3.ShouldBe(1500m);
        pct3.ShouldBe(10m);

        // 4. Explicit salvage value change wins over simultaneous cost change (7e48878f35)
        var (val4, pct4) = AssetLifecycleManager.SyncSalvageValues(
            netPurchaseAmount: 15000m,
            purchaseAmountChanged: true,
            calculateDepreciation: true,
            isSplitAsset: false,
            currentSalvageValue: 3000m,
            currentSalvagePercentage: 10m,
            previousSalvageValue: 1000m,
            previousSalvagePercentage: 10m);
        val4.ShouldBe(3000m);
        pct4.ShouldBe(20m);

        // 5. Split asset skips sync (190491a7c2)
        var (val5, pct5) = AssetLifecycleManager.SyncSalvageValues(
            netPurchaseAmount: 5000m,
            purchaseAmountChanged: true,
            calculateDepreciation: true,
            isSplitAsset: true,
            currentSalvageValue: 400m,
            currentSalvagePercentage: 10m,
            previousSalvageValue: 400m,
            previousSalvagePercentage: 10m);
        val5.ShouldBe(400m);
        pct5.ShouldBe(10m);

        // 6. Both fields edited together are preserved as sent (413b1801cf)
        var (val6, pct6) = AssetLifecycleManager.SyncSalvageValues(
            netPurchaseAmount: 10000m,
            purchaseAmountChanged: false,
            calculateDepreciation: true,
            isSplitAsset: false,
            currentSalvageValue: 1234m,
            currentSalvagePercentage: 15m,
            previousSalvageValue: 1000m,
            previousSalvagePercentage: 10m);
        val6.ShouldBe(1234m);
        pct6.ShouldBe(15m);
    }
}
