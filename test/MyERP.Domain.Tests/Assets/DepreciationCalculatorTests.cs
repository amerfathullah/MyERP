using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Assets.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Assets;

/// <summary>
/// Expected amounts come from ERPNext's own tests: TestDepreciationMethods in test_asset.py and
/// test_asset_depreciation_schedule.py.
/// </summary>
public class DepreciationCalculatorTests
{
    [Fact]
    public void StraightLine_WholePeriods() =>
        Schedule(CreateAsset(DepreciationMethod.StraightLine, "2030-01-01", "2030-12-31", 3, 12, salvage: 10000m))
            .ShouldBe(["2030-12-31 30000.00", "2031-12-31 30000.00", "2032-12-31 30000.00"]);

    [Fact]
    public void StraightLine_PartFirstPeriod_EndsWithTheRest()
    {
        Schedule(CreateAsset(DepreciationMethod.StraightLine, "2030-01-30", "2030-12-31", 3, 12, salvage: 10000m))
            .ShouldBe(["2030-12-31 27616.44", "2031-12-31 30000.00", "2032-12-31 30000.00", "2033-01-30 2383.56"]);

        Schedule(CreateAsset(DepreciationMethod.StraightLine, "2030-01-01", "2030-01-15", 3, 1, cost: 93000m))
            .ShouldBe(["2030-01-15 15000.00", "2030-02-15 31000.00", "2030-03-15 31000.00", "2030-04-01 16000.00"]);
    }

    [Fact]
    public void StraightLine_ExistingAsset()
    {
        Schedule(CreateAsset(DepreciationMethod.StraightLine, "2030-06-06", "2032-12-31", 3, 12, salvage: 10000m,
                opening: 47178.08m, openingPeriods: 2))
            .ShouldBe(["2032-12-31 30000.00", "2033-06-06 12821.92"]);

        Schedule(CreateAsset(DepreciationMethod.StraightLine, "2023-11-01", "2024-12-31", 12, 3, cost: 731m,
                opening: 223.15m, openingPeriods: 4))
            .ShouldBe([
                "2024-12-31 60.92", "2025-03-31 60.92", "2025-06-30 60.92", "2025-09-30 60.92", "2025-12-31 60.92",
                "2026-03-31 60.92", "2026-06-30 60.92", "2026-09-30 60.92", "2026-11-01 20.49"]);

        var monthly = Schedule(CreateAsset(DepreciationMethod.StraightLine, "2023-10-10", "2024-07-31", 24, 1,
            cost: 731m, opening: 265.30m, openingPeriods: 9));
        monthly.Count.ShouldBe(16);
        monthly.Take(15).ShouldAllBe(r => r.EndsWith(" 30.46"));
        monthly[^1].ShouldBe("2025-10-10 8.80");
    }

    [Fact]
    public void StraightLine_ByCalendarDays()
    {
        var asset = CreateAsset(DepreciationMethod.StraightLine, "2020-01-15", "2020-01-31", 36, 1, cost: 1096m);
        asset.UseTotalDaysForDepreciation = true;

        var rows = Schedule(asset);

        rows.Count.ShouldBe(37);
        rows.Take(4).ShouldBe(["2020-01-31 17.00", "2020-02-29 29.00", "2020-03-31 31.00", "2020-04-30 30.00"]);
        rows.TakeLast(2).ShouldBe(["2022-12-31 31.00", "2023-01-15 14.00"], customMessage: string.Join(", ", rows));
    }

    [Fact]
    public void DoubleDecliningBalance_ChargesTwiceTheStraightLineRate()
    {
        Schedule(CreateAsset(DepreciationMethod.DoubleDecliningBalance, "2030-01-01", "2030-12-31", 3, 12, salvage: 10000m))
            .ShouldBe(["2030-12-31 66666.67", "2031-12-31 22222.22", "2032-12-31 1111.11"]);

        // 2-year life: 100% a year, so 1/12 of the opening value each month of the first fiscal year.
        var monthly = Schedule(CreateAsset(DepreciationMethod.DoubleDecliningBalance, "2030-07-01", "2030-07-31", 24, 1,
            cost: 12000m, salvage: 600m));
        monthly.Take(6).ShouldAllBe(r => r.EndsWith(" 1000.00"));
        monthly[6].ShouldBe("2031-01-31 500.00");
    }

    [Fact]
    public void WrittenDownValue_Yearly()
    {
        Schedule(CreateAsset(DepreciationMethod.WrittenDownValue, "2030-01-01", "2030-12-31", 3, 12, salvage: 12500m))
            .ShouldBe(["2030-12-31 50000.00", "2031-12-31 25000.00", "2032-12-31 12500.00"]);

        Schedule(CreateAsset(DepreciationMethod.WrittenDownValue, "2030-06-06", "2030-12-31", 3, 12, salvage: 12500m))
            .ShouldBe(["2030-12-31 28630.14", "2031-12-31 35684.93", "2032-12-31 17842.46", "2033-06-06 5342.47"]);
    }

    [Fact]
    public void WrittenDownValue_Monthly_ChargesOneTwelfthOfTheYearlyRate()
    {
        var asset = CreateAsset(DepreciationMethod.WrittenDownValue, "2022-02-15", "2022-02-28", 5, 1, cost: 10000m, salvage: 5000m);
        asset.DepreciationRate = 81.05m;

        Schedule(asset).ShouldBe([
                "2022-02-28 337.71", "2022-03-31 675.42", "2022-04-30 675.42", "2022-05-31 675.42",
                "2022-06-30 675.42", "2022-07-15 1960.61"]);
    }

    [Fact]
    public void WrittenDownValue_FollowsTheCompanyFiscalYear()
    {
        var asset = CreateAsset(DepreciationMethod.WrittenDownValue, "2032-11-01", "2032-11-30", 12, 1);
        asset.DepreciationRate = 40m;
        asset.FiscalYearStartMonth = 4;

        var rows = Schedule(asset);

        // 100000 x 40% / 12 up to March, then 40% / 12 of the 83333.35 left in April.
        rows.Take(5).ShouldAllBe(r => r.EndsWith(" 3333.33"));
        rows[5].ShouldBe("2033-04-30 2777.78");
    }

    [Fact]
    public void WrittenDownValue_RescheduleMidYear_KeepsTheYearsOpeningValue()
    {
        var asset = CreateAsset(DepreciationMethod.WrittenDownValue, "2030-01-01", "2030-01-31", 36, 1, cost: 12000m);
        asset.DepreciationRate = 40m;
        asset.GenerateDepreciationSchedule();
        var before = Rows(asset);
        foreach (var row in asset.DepreciationSchedule.OrderBy(r => r.ScheduleDate).Take(4))
            row.Book(Guid.NewGuid());

        asset.GenerateDepreciationSchedule();

        Rows(asset).ShouldBe(before);
        before[4].ShouldBe("2030-05-31 400.00");
    }

    [Fact]
    public void Reschedule_KeepsARowPendingWhenALaterOneIsBooked()
    {
        var asset = CreateAsset(DepreciationMethod.StraightLine, "2030-01-01", "2030-01-31", 4, 1, cost: 400m);
        asset.GenerateDepreciationSchedule();
        asset.DepreciationSchedule.Single(r => r.ScheduleDate.Month == 2).Book(Guid.NewGuid());

        asset.GenerateDepreciationSchedule();

        Rows(asset).ShouldBe(["2030-01-31 100.00", "2030-02-28 100.00", "2030-03-31 100.00", "2030-04-30 100.00"]);
        asset.DepreciationSchedule.OrderBy(r => r.ScheduleDate).Select(r => r.IsBooked)
            .ShouldBe([false, true, false, false]);
    }

    [Fact]
    public void ALongerLifeAfterARepair_EndsOnTheNewLastDay()
    {
        var asset = CreateAsset(DepreciationMethod.StraightLine, "2030-01-01", null, 3, 12, cost: 36000m);
        asset.GenerateDepreciationSchedule();

        asset.ApplyRepairCapitalization(6000m, increaseInUsefulLifeMonths: 6);

        Rows(asset).ShouldBe([
            "2031-01-01 12000.00", "2032-01-01 12000.00", "2033-01-01 12000.00", "2033-07-01 6000.00"]);
    }

    [Fact]
    public void EveryFinanceBookIsRebuilt()
    {
        var asset = CreateAsset(DepreciationMethod.StraightLine, "2030-01-01", "2030-12-31", 2, 12, cost: 1000m);
        var taxBook = Guid.NewGuid();
        asset.DepreciationDetails.Add(new AssetDepreciationDetail(
            Guid.NewGuid(), asset.Id, DepreciationMethod.StraightLine, 2, 12, 1000m));
        asset.DepreciationDetails.Add(new AssetDepreciationDetail(
            Guid.NewGuid(), asset.Id, DepreciationMethod.WrittenDownValue, 2, 12, 1000m, rate: 60m) { FinanceBookId = taxBook });

        asset.GenerateDepreciationSchedule();

        Rows(asset, null).ShouldBe(["2030-12-31 500.00", "2031-12-31 500.00"]);
        Rows(asset, taxBook).ShouldBe(["2030-12-31 600.00", "2031-12-31 400.00"]);
    }

    [Fact]
    public void ASchedulePredatingTheFiscalYearMonthIsRebuiltOnce()
    {
        var asset = CreateAsset(DepreciationMethod.WrittenDownValue, "2030-01-01", "2030-01-31", 24, 1, cost: 12000m);
        asset.DepreciationRate = 40m;
        // What the old schedule charged: the whole yearly rate in the first month.
        asset.DepreciationSchedule.Add(new DepreciationScheduleEntry(
            Guid.NewGuid(), asset.Id, new DateTime(2030, 1, 31), 4800m, 4800m));

        asset.RefreshDepreciationSchedule(1).ShouldBeTrue();
        Rows(asset)[0].ShouldBe("2030-01-31 400.00");

        asset.RefreshDepreciationSchedule(4).ShouldBeFalse();
        asset.FiscalYearStartMonth.ShouldBe(1);
    }

    [Fact]
    public void OpeningPeriodsMustFitBetweenTheDates()
    {
        var asset = CreateAsset(DepreciationMethod.StraightLine, "2030-06-01", "2030-12-31", 5, 12,
            opening: 40000m, openingPeriods: 2);

        Should.Throw<BusinessException>(asset.GenerateDepreciationSchedule)
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public void DerivedRates()
    {
        var wdv = CreateAsset(DepreciationMethod.WrittenDownValue, "2030-01-01", null, 3, 12, salvage: 12500m);
        wdv.SetDepreciationRateAndValueAfterDepreciation();
        wdv.DepreciationRate.ShouldBe(50m);

        var existing = CreateAsset(DepreciationMethod.WrittenDownValue, "2030-01-01", "2032-12-31", 5, 12,
            cost: 200000m, salvage: 12500m, opening: 100000m, openingPeriods: 2);
        existing.SetDepreciationRateAndValueAfterDepreciation();
        existing.DepreciationRate.ShouldBe(50m);

        var declining = CreateAsset(DepreciationMethod.DoubleDecliningBalance, "2030-01-01", null, 5, 12);
        declining.DepreciationRate = 20m;
        declining.SetDepreciationRateAndValueAfterDepreciation();
        declining.DepreciationRate.ShouldBe(40m);
    }

    private static Asset CreateAsset(
        DepreciationMethod method, string available, string? start, int periods, int frequency,
        decimal cost = 100000m, decimal salvage = 0m, decimal opening = 0m, int openingPeriods = 0) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "AST-1", "Lathe", DateTime.Parse(available), cost)
        {
            CalculateDepreciation = true,
            DepreciationMethod = method,
            UsefulLifeMonths = periods * frequency,
            FrequencyMonths = frequency,
            AvailableForUseDate = DateTime.Parse(available),
            DepreciationStartDate = start == null ? null : DateTime.Parse(start),
            ExpectedValueAfterUsefulLife = salvage,
            OpeningAccumulatedDepreciation = opening,
            OpeningNumberOfBookedDepreciations = openingPeriods,
        };

    private static List<string> Schedule(Asset asset)
    {
        asset.GenerateDepreciationSchedule();
        var last = asset.DepreciationSchedule.MaxBy(r => r.ScheduleDate)!;
        last.AccumulatedDepreciation.ShouldBe(asset.TotalAssetCost - asset.ExpectedValueAfterUsefulLife);
        return Rows(asset);
    }

    private static List<string> Rows(Asset asset, Guid? financeBookId = null) => asset.DepreciationSchedule
        .Where(r => r.FinanceBookId == financeBookId)
        .OrderBy(r => r.ScheduleDate)
        .Select(r => $"{r.ScheduleDate:yyyy-MM-dd} {r.DepreciationAmount:F2}")
        .ToList();
}
