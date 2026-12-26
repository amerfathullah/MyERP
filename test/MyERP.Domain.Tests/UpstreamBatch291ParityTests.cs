using System;
using MyERP.Assets;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 291 upstream ERPNext Asset Depreciation &amp; Register fixes:
/// - PR #71720 (asset.py): reject depreciation posting date more than one period after available-for-use date
/// - PR #71721 (depreciation_methods.py): weight pro-rata rows in shift-based depreciation
/// - PR #71723 (asset.py): compute and save derived rate of depreciation on asset finance book rows
/// - PR #71689 (deppreciation_schedule_controller.py / depreciation_methods.py): keep fiscal year opening value for WDV reschedule
/// - PR #71691 &amp; PR #72595 (deppreciation_schedule_controller.py): pro-rate first Straight Line row for mid-month posting date, keep month-end for existing assets
/// - PR #72388 (fixed_asset_register.py): match fixed asset register chart periods by inclusive date range
/// </summary>
public class UpstreamBatch291ParityTests
{
    #region PR #71720 — Reject Depreciation Posting Date More Than One Period After Available-for-Use Date

    [Fact]
    public void Asset_ValidateFirstDepreciationPeriod_RejectsMoreThanOnePeriodGapAndAllowsValid_PR71720()
    {
        var asset = new Asset(Guid.NewGuid(), Guid.NewGuid(), "AST-GAP-1", "Machine", new DateTime(2026, 1, 1), 10000m)
        {
            CalculateDepreciation = true,
            UsefulLifeMonths = 12,
            FrequencyMonths = 1,
            AvailableForUseDate = new DateTime(2026, 1, 1),
            DepreciationStartDate = new DateTime(2026, 3, 31), // > 1 month after Jan 1 (prev period end = Feb 28)
        };

        var ex = Should.Throw<BusinessException>(() => asset.ValidateFirstDepreciationPeriod());
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("more than one depreciation period after the Available-for-use Date");

        // Exactly within 1 period (Jan 1 -> Jan 31, prev period end = Dec 31) -> passes
        asset.DepreciationStartDate = new DateTime(2026, 1, 31);
        Should.NotThrow(() => asset.ValidateFirstDepreciationPeriod());

        // Existing asset with OpeningNumberOfBookedDepreciations > 0 skips check
        asset.DepreciationStartDate = new DateTime(2026, 6, 30);
        asset.OpeningNumberOfBookedDepreciations = 5;
        Should.NotThrow(() => asset.ValidateFirstDepreciationPeriod());
    }

    #endregion

    #region PR #71723 — Save Derived Rate of Depreciation on Asset Finance Books

    [Fact]
    public void Asset_SetDepreciationRateAndValueAfterDepreciation_PopulatesDerivedRateOnFinanceBooks_PR71723()
    {
        var asset = new Asset(Guid.NewGuid(), Guid.NewGuid(), "AST-RATE-1", "WDV Equipment", new DateTime(2026, 1, 1), 10000m)
        {
            CalculateDepreciation = true,
            DepreciationMethod = DepreciationMethod.WrittenDownValue,
            UsefulLifeMonths = 36,
            FrequencyMonths = 12,
            ExpectedValueAfterUsefulLife = 1000m,
        };

        var wdvBook = new AssetDepreciationDetail(
            Guid.NewGuid(), asset.Id, DepreciationMethod.WrittenDownValue,
            totalDepreciations: 3, frequencyMonths: 12, netPurchaseAmount: 10000m,
            rate: 0m, expectedValueAfterUsefulLife: 1000m);
        var slBook = new AssetDepreciationDetail(
            Guid.NewGuid(), asset.Id, DepreciationMethod.StraightLine,
            totalDepreciations: 4, frequencyMonths: 12, netPurchaseAmount: 10000m,
            rate: 0m, expectedValueAfterUsefulLife: 0m);
        asset.DepreciationDetails.Add(wdvBook);
        asset.DepreciationDetails.Add(slBook);

        asset.SetDepreciationRateAndValueAfterDepreciation();

        // Derived WDV rate for 10000 -> 1000 over 3 years: (1 - 0.1^(1/3)) * 100 = 53.5841%
        wdvBook.Rate.ShouldBe(Asset.CalculateWrittenDownValueRate(10000m, 1000m, 36));
        wdvBook.Rate.ShouldBeGreaterThan(50m);
        // Derived Straight Line rate for 4 periods: 25%
        slBook.Rate.ShouldBe(25m);
    }

    #endregion

    #region PR #71691 & PR #72595 — Pro-Rata Mid-Month vs Existing Asset Month-End Check

    [Fact]
    public void AssetLifecycleManager_GetProRataPreviousDepreciationStartDate_KeepsMidMonthForNewAndMonthEndForExisting_PR71691_PR72595()
    {
        // New asset (0 opening booked): keeps exact mid-month date (2026-01-15) so first row pro-rates
        var newAssetPrev = AssetLifecycleManager.GetProRataPreviousDepreciationStartDate(
            depreciationStartDate: new DateTime(2026, 1, 15),
            frequencyMonths: 1,
            openingNumberOfBookedDepreciations: 0);
        newAssetPrev.ShouldBe(new DateTime(2026, 1, 15));

        // Existing asset (2 opening booked): snaps to month-end (2025-11-30)
        var existingAssetPrev = AssetLifecycleManager.GetProRataPreviousDepreciationStartDate(
            depreciationStartDate: new DateTime(2026, 1, 15),
            frequencyMonths: 1,
            openingNumberOfBookedDepreciations: 2);
        existingAssetPrev.ShouldBe(new DateTime(2025, 11, 30));
    }

    #endregion

    #region PR #71721 — Weight Pro-Rata Rows in Shift-Based Depreciation

    [Fact]
    public void AssetLifecycleManager_ShiftBasedProRataDepreciation_WeightsFirstAndLastRowsToSumToDepreciableValue_PR71721()
    {
        // 3 rows: pro-rata first (share 0.5, shift 1.0), middle full (share 1.0, shift 2.0), pro-rata last (share 0.5, shift 1.0)
        // Weighted sum = 0.5*1 + 1.0*2 + 0.5*1 = 3.0; depreciable value = 3000 -> rows: 500, 2000, 500
        var rows = new (decimal ShiftFactor, bool IsBooked)[]
        {
            (1.0m, false),
            (2.0m, false),
            (1.0m, false),
        };

        var r0 = AssetLifecycleManager.CalculateShiftBasedDepreciationAmount(3000m, 0, rows, hasProRata: true, firstPeriodShare: 0.5m);
        var r1 = AssetLifecycleManager.CalculateShiftBasedDepreciationAmount(3000m, 1, rows, hasProRata: true, firstPeriodShare: 0.5m);
        var r2 = AssetLifecycleManager.CalculateShiftBasedDepreciationAmount(3000m, 2, rows, hasProRata: true, firstPeriodShare: 0.5m);

        r0.ShouldBe(500m);
        r1.ShouldBe(2000m);
        r2.ShouldBe(500m);
        (r0 + r1 + r2).ShouldBe(3000m);
    }

    #endregion

    #region PR #71689 — Fiscal Year Opening Value for Mid-Year WDV Reschedule

    [Fact]
    public void AssetLifecycleManager_CalculateFiscalYearOpeningWdv_AddsBackBookedRowsSinceFyStart_PR71689()
    {
        var fyStart = new DateTime(2026, 4, 1);
        var rows = new (DateTime ScheduleDate, decimal DepreciationAmount, bool IsBooked)[]
        {
            (new DateTime(2026, 3, 31), 500m, true),  // prior FY -> excluded
            (new DateTime(2026, 4, 30), 200m, true),  // current FY booked -> included
            (new DateTime(2026, 5, 31), 200m, true),  // current FY booked -> included
            (new DateTime(2026, 6, 30), 200m, false), // unbooked -> excluded
        };

        var fyOpening = AssetLifecycleManager.CalculateFiscalYearOpeningWdv(
            pendingDepreciationAmount: 7600m,
            existingScheduleRows: rows,
            fiscalYearStartDate: fyStart);

        fyOpening.ShouldBe(8000m);
    }

    #endregion

    #region PR #72388 — Fixed Asset Register Chart Periods Matched by Date

    [Fact]
    public void AssetReporting_AggregateChartByDatePeriods_MatchesMidMonthFiscalYearPeriodsByDate_PR72388()
    {
        var periods = new (string Label, DateTime FromDate, DateTime ToDate)[]
        {
            ("15 Jan 2026 - 14 Feb 2026", new DateTime(2026, 1, 15), new DateTime(2026, 2, 14)),
            ("15 Feb 2026 - 14 Mar 2026", new DateTime(2026, 2, 15), new DateTime(2026, 3, 14)),
        };

        var rows = new (DateTime? Date, decimal AssetValue, decimal DepreciatedAmount)[]
        {
            (new DateTime(2026, 2, 5), 1000m, 100m),
            (new DateTime(2026, 2, 20), 2500m, 250m),
            (null, 5000m, 500m),
        };

        var chart = AssetReportingAppService.AggregateChartByDatePeriods(rows, periods);
        chart["15 Jan 2026 - 14 Feb 2026"].ShouldBe((1000m, 100m));
        chart["15 Feb 2026 - 14 Mar 2026"].ShouldBe((2500m, 250m));
    }

    #endregion
}
