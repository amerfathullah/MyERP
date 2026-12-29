using System;
using System.Linq;
using MyERP.Assets.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Assets;

public class AssetFinanceBookTests
{
    private static readonly Guid Books = Guid.NewGuid();
    private static readonly Guid Tax = Guid.NewGuid();

    private static Asset NewAsset(decimal cost = 12000m) => new(
        Guid.NewGuid(), Guid.NewGuid(), "AST-1", "Lathe", new DateTime(2026, 1, 1), cost)
    {
        CalculateDepreciation = true,
        AvailableForUseDate = new DateTime(2026, 1, 1),
        FiscalYearStartMonth = 1,
    };

    private static AssetFinanceBookTerms Row(
        Guid? book, int months = 24, int frequency = 12, DepreciationMethod method = DepreciationMethod.StraightLine,
        decimal rate = 0m, decimal salvage = 0m) =>
        new(book, method, months, frequency, rate, new DateTime(2026, 12, 31), salvage);

    private static void Generate(Asset asset)
    {
        asset.SetDepreciationRateAndValueAfterDepreciation();
        asset.GenerateDepreciationSchedule();
    }

    private static AssetDepreciationDetail Detail(Asset asset, Guid? book) =>
        asset.DepreciationDetails.Single(d => d.FinanceBookId == book);

    private static decimal[] Amounts(Asset asset, Guid? book) => asset.DepreciationSchedule
        .Where(r => r.FinanceBookId == book).OrderBy(r => r.ScheduleDate).Select(r => r.DepreciationAmount).ToArray();

    [Fact]
    public void EachBook_GetsItsOwnSchedule_AndTheDefaultBookFillsTheAsset()
    {
        var asset = NewAsset();
        asset.SetFinanceBooks(new[] { Row(Tax, 48), Row(Books, 24, 12, salvage: 2000m) }, Books);
        Generate(asset);

        Amounts(asset, Tax).ShouldBe(new[] { 3000m, 3000m, 3000m, 3000m });
        Amounts(asset, Books).ShouldBe(new[] { 5000m, 5000m });
        asset.DefaultFinanceBookId.ShouldBe(Books);
        asset.UsefulLifeMonths.ShouldBe(24);
        asset.ExpectedValueAfterUsefulLife.ShouldBe(2000m);
        Detail(asset, Tax).NetPurchaseAmount.ShouldBe(12000m);
    }

    [Fact]
    public void WithoutADefaultBook_TheFirstRowFillsTheAsset_WhateverTheRowOrderLater()
    {
        var asset = NewAsset();
        asset.SetFinanceBooks(new[] { Row(Tax, 48), Row(Books) }, null);
        asset.DepreciationDetails.Reverse();
        Detail(asset, Tax).ValueAfterDepreciation = 9000m;

        asset.SyncValueAfterDepreciation();

        asset.ValueAfterDepreciation.ShouldBe(9000m);
    }

    [Fact]
    public void Rows_AreChecked()
    {
        var asset = NewAsset();
        void Refused(string text, params AssetFinanceBookTerms[] rows) =>
            Should.Throw<BusinessException>(() => asset.SetFinanceBooks(rows, null))
                .Data["detail"]!.ToString()!.ShouldContain(text);

        Refused("Row #2: Finance Book should not be empty", Row(Books), Row(null));
        Refused("Row #2: Please use a different Finance Book", Row(Books), Row(Books));
        Refused("Row #1: Useful life must be a multiple", Row(Books, 18));
        Refused("less than Net Purchase Amount", Row(Books, salvage: 12000m));
        Refused("Set a Rate of Depreciation", Row(Books, method: DepreciationMethod.WrittenDownValue));

        asset.SetFinanceBooks(new[] { Row(null) }, null);
        asset.DepreciationDetails.Count.ShouldBe(1);
    }

    [Fact]
    public void Editing_KeepsTheRow_AndFollowsADerivedRateButNotAnEnteredOne()
    {
        var asset = NewAsset(10000m);
        const DepreciationMethod wdv = DepreciationMethod.WrittenDownValue;
        asset.SetFinanceBooks(new[] { Row(Books, method: wdv, salvage: 2500m), Row(Tax, method: wdv, rate: 30m, salvage: 2500m) }, Books);
        Generate(asset);
        var id = Detail(asset, Books).Id;
        Detail(asset, Books).Rate.ShouldBe(50m);

        asset.SetFinanceBooks(new[]
        {
            Row(Books, method: wdv, rate: 50m, salvage: 1600m), Row(Tax, method: wdv, rate: 30m, salvage: 1600m),
        }, Books);
        Generate(asset);

        Detail(asset, Books).Id.ShouldBe(id);
        Detail(asset, Books).Rate.ShouldBe(60m);
        asset.DepreciationRate.ShouldBe(60m);
        Detail(asset, Tax).Rate.ShouldBe(30m);

        asset.SetFinanceBooks(new[] { Row(Tax, method: wdv, rate: 30m) }, Books);
        Generate(asset);
        asset.DepreciationDetails.Single().FinanceBookId.ShouldBe(Tax);
        asset.DefaultFinanceBookId.ShouldBe(Tax);
        asset.DepreciationSchedule.ShouldAllBe(r => r.FinanceBookId == Tax);
    }

    [Fact]
    public void Adjustment_ChangesOnlyItsBook_AndWorksOutItsRateAgain()
    {
        var asset = NewAsset(10000m);
        const DepreciationMethod wdv = DepreciationMethod.WrittenDownValue;
        asset.SetFinanceBooks(new[] { Row(Books, method: wdv, salvage: 2500m), Row(Tax, 48) }, Books);
        Generate(asset);
        asset.Submit();

        asset.ApplyValueAdjustment(6250m, Books);
        Detail(asset, Books).Rate.ShouldBe(36.7544m);
        asset.ApplyValueAdjustment(10000m, Books);

        Detail(asset, Books).Rate.ShouldBe(50m);
        asset.DepreciationRate.ShouldBe(50m);
        Amounts(asset, Books).Sum().ShouldBe(7500m);
        Detail(asset, Tax).ValueAfterDepreciation.ShouldBe(10000m);
        Amounts(asset, Tax).ShouldBe(new[] { 2500m, 2500m, 2500m, 2500m });
    }

    [Fact]
    public void ManualSchedule_IsCheckedPerBook()
    {
        var asset = NewAsset();
        asset.SetFinanceBooks(new[] { Row(Books, method: DepreciationMethod.Manual), Row(Tax, 48) }, Books);
        Generate(asset);
        asset.DepreciationSchedule.RemoveAll(r => r.FinanceBookId == Books);
        asset.DepreciationSchedule.Add(new DepreciationScheduleEntry(
            Guid.NewGuid(), asset.Id, new DateTime(2026, 12, 31), 7000m, 0m) { FinanceBookId = Books });

        Should.Throw<BusinessException>(() => asset.ValidateManualSchedule());

        asset.DepreciationSchedule.Add(new DepreciationScheduleEntry(
            Guid.NewGuid(), asset.Id, new DateTime(2027, 12, 31), 5000m, 0m) { FinanceBookId = Books });
        asset.ValidateManualSchedule();
        asset.DepreciationSchedule.Where(r => r.FinanceBookId == Books).Max(r => r.AccumulatedDepreciation).ShouldBe(12000m);
    }
}
