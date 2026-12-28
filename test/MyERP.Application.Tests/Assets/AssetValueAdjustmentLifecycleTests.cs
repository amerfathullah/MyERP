using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Shared;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Assets;

/// <summary>
/// Follows an asset of 1,200 (12 monthly rows of 100, first due 2026-02-01) through adjustment, later
/// depreciation, disposal, restore and split. Every service call runs in its own unit of work, so values
/// that are not saved to the database show up here.
/// </summary>
public abstract class AssetValueAdjustmentLifecycleTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private readonly IAssetAppService _assets;
    private readonly IAssetValueAdjustmentAppService _adjustments;

    protected AssetValueAdjustmentLifecycleTests()
    {
        _assets = GetRequiredService<IAssetAppService>();
        _adjustments = GetRequiredService<IAssetValueAdjustmentAppService>();
    }

    private sealed record Fixture(
        Guid CompanyId, Guid AssetId, Guid FixedAsset, Guid Accumulated, Guid Expense, Guid Reserve, Guid Disposal);

    private async Task<Fixture> ArrangeAsync(string tag, int quantity = 1)
    {
        var companies = GetRequiredService<IRepository<Company, Guid>>();
        var accounts = GetRequiredService<IRepository<Account, Guid>>();
        var series = GetRequiredService<IRepository<DocumentSeries, Guid>>();

        var company = await companies.InsertAsync(new Company(Guid.NewGuid(), $"Adjust Co {tag}"), autoSave: true);
        await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{tag}", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)),
            autoSave: true);
        await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"Asset {tag}", "Asset", $"AST{tag}-"), autoSave: true);
        await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"JE {tag}", "JE", $"JE{tag}-"), autoSave: true);

        async Task<Guid> Account(string code, AccountType type) =>
            (await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"{code}{tag}", $"{code} {tag}", type), autoSave: true)).Id;

        var fixedAsset = await Account("1210", AccountType.Asset);
        var accumulated = await Account("1220", AccountType.Asset);
        var expense = await Account("5500", AccountType.Expense);
        var reserve = await Account("3300", AccountType.Equity);
        var disposal = await Account("4910", AccountType.Revenue);

        company.DisposalAccountId = disposal;
        await companies.UpdateAsync(company, autoSave: true);

        var category = new AssetCategory(Guid.NewGuid(), $"Machines {tag}");
        category.AddAccount(Guid.NewGuid(), company.Id, fixedAsset, accumulated, expense);
        await GetRequiredService<IRepository<AssetCategory, Guid>>().InsertAsync(category, autoSave: true);

        var asset = await _assets.CreateAsync(new CreateAssetDto
        {
            AssetName = $"Lathe {tag}",
            CompanyId = company.Id,
            AssetCategoryId = category.Id,
            PurchaseDate = new DateTime(2026, 1, 1),
            AvailableForUseDate = new DateTime(2026, 1, 1),
            PurchaseAmount = 1200m,
            AssetQuantity = quantity,
            CalculateDepreciation = true,
            UsefulLifeMonths = 12,
            FrequencyMonths = 1,
        });
        await _assets.SubmitAsync(asset.Id);
        return new Fixture(company.Id, asset.Id, fixedAsset, accumulated, expense, reserve, disposal);
    }

    private static CreateUpdateAssetValueAdjustmentDto Input(Fixture f, DateTime date, decimal newValue) => new()
    {
        CompanyId = f.CompanyId,
        AssetId = f.AssetId,
        Date = date,
        NewAssetValue = newValue,
        DifferenceAccountId = f.Reserve,
    };

    private async Task<AssetValueAdjustmentDto> AdjustAsync(Fixture f, DateTime date, decimal newValue)
    {
        var draft = await _adjustments.CreateAsync(Input(f, date, newValue));
        return await _adjustments.SubmitAsync(draft.Id);
    }

    /// <summary>Debit less credit of an account over every posted journal of the company.</summary>
    private async Task<decimal> BalanceAsync(Fixture f, Guid accountId)
    {
        return await WithUnitOfWorkAsync(async () =>
        {
            var query = await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines);
            var journals = query.Where(j => j.CompanyId == f.CompanyId && j.Status == DocumentStatus.Posted).ToList();
            journals.ShouldAllBe(j => j.Lines.Sum(l => l.IsDebit ? l.Amount : -l.Amount) == 0m);
            return journals.SelectMany(j => j.Lines).Where(l => l.AccountId == accountId)
                .Sum(l => l.IsDebit ? l.Amount : -l.Amount);
        });
    }

    private static async Task<string> RejectedAsync(Func<Task> action)
    {
        var ex = await Should.ThrowAsync<BusinessException>(action);
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        return ex.Data["detail"]?.ToString() ?? string.Empty;
    }

    [Fact]
    public async Task Submit_KeepsAdjustment_AndSpreadsNewValueOverPendingRows()
    {
        var f = await ArrangeAsync("A");

        var adjustment = await AdjustAsync(f, new DateTime(2026, 2, 15), 900m);

        adjustment.CurrentAssetValue.ShouldBe(1100m);
        adjustment.DifferenceAmount.ShouldBe(-200m);
        var asset = await _assets.GetAsync(f.AssetId);
        asset.ValueAdjustmentAmount.ShouldBe(-200m);
        asset.GrossAssetValue.ShouldBe(1000m);
        asset.ValueAfterDepreciation.ShouldBe(900m);
        asset.AssetCategoryName.ShouldBe("Machines A");
        // An asset without a maintenance plan is normal, not an error.
        (await GetRequiredService<IAssetMaintenanceAppService>().GetByAssetAsync(f.AssetId)).ShouldBeNull();

        var pending = asset.Schedule.Where(r => !r.IsBooked).OrderBy(r => r.ScheduleDate).ToList();
        pending.Count.ShouldBe(11);
        pending.Sum(r => r.DepreciationAmount).ShouldBe(900m);
        pending.ShouldAllBe(r => Math.Abs(r.DepreciationAmount - 81.82m) <= 0.05m);
        pending[^1].AccumulatedDepreciation.ShouldBe(1000m);
    }

    [Fact]
    public async Task Submit_UsesValueOnSubmission_NotValueOfDraft()
    {
        var f = await ArrangeAsync("B");
        var draft = await _adjustments.CreateAsync(Input(f, new DateTime(2026, 3, 15), 700m));
        draft.CurrentAssetValue.ShouldBe(1000m);

        await AdjustAsync(f, new DateTime(2026, 2, 15), 900m);
        var submitted = await _adjustments.SubmitAsync(draft.Id);

        // 900 less the March row of the new schedule (900 / 11).
        submitted.CurrentAssetValue.ShouldBe(818.18m);
        submitted.DifferenceAmount.ShouldBe(-118.18m);
        (await _assets.GetAsync(f.AssetId)).ValueAfterDepreciation.ShouldBe(700m);
    }

    [Fact]
    public async Task SubmitAndCancel_AreRejected_InClosedPeriod()
    {
        var f = await ArrangeAsync("P");
        var submitted = await AdjustAsync(f, new DateTime(2026, 2, 15), 900m);
        var draft = await _adjustments.CreateAsync(Input(f, new DateTime(2026, 2, 20), 800m));

        var period = new AccountingPeriod(
            Guid.NewGuid(), f.CompanyId, "Feb 2026", new DateTime(2026, 2, 1), new DateTime(2026, 2, 28));
        period.Close();
        await GetRequiredService<IRepository<AccountingPeriod, Guid>>().InsertAsync(period, autoSave: true);

        await Should.ThrowAsync<BusinessException>(() => _adjustments.SubmitAsync(draft.Id));
        await Should.ThrowAsync<BusinessException>(() => _adjustments.CancelAsync(submitted.Id));

        (await _assets.GetAsync(f.AssetId)).ValueAfterDepreciation.ShouldBe(900m);
        (await BalanceAsync(f, f.Reserve)).ShouldBe(200m);
    }

    [Fact]
    public async Task Cancel_KeepsDepreciationBookedSinceTheAdjustment()
    {
        var f = await ArrangeAsync("C");
        var first = await AdjustAsync(f, new DateTime(2026, 2, 15), 900m);
        var second = await AdjustAsync(f, new DateTime(2026, 3, 15), 918.18m);

        await _adjustments.CancelAsync(second.Id);
        await _adjustments.CancelAsync(first.Id);

        var asset = await _assets.GetAsync(f.AssetId);
        asset.ValueAdjustmentAmount.ShouldBe(0m);
        asset.ValueAfterDepreciation.ShouldBe(1200m - 100m - 81.82m);
        asset.Schedule.Count(r => r.IsBooked).ShouldBe(2);
        asset.Schedule.OrderBy(r => r.ScheduleDate).Last().AccumulatedDepreciation.ShouldBe(1200m);
        (await BalanceAsync(f, f.FixedAsset)).ShouldBe(0m);
        (await BalanceAsync(f, f.Reserve)).ShouldBe(0m);
        (await BalanceAsync(f, f.Accumulated)).ShouldBe(-181.82m);
    }

    [Fact]
    public async Task Scrap_BetweenScheduleDates_LeavesNoBalance_AndRestoreKeepsRegularDepreciation()
    {
        var f = await ArrangeAsync("D");
        await AdjustAsync(f, new DateTime(2026, 2, 15), 900m);

        var scrapped = await _assets.ScrapAsync(f.AssetId, new DateTime(2026, 3, 16));

        // March row in full, then 15 of the 31 days up to 1 April.
        scrapped.Schedule.Single(r => r.IsDisposalEntry).DepreciationAmount.ShouldBe(39.59m);
        (await BalanceAsync(f, f.Accumulated)).ShouldBe(0m);
        // Cost was never posted here, so clearing it leaves exactly the purchase amount on the credit side.
        (await BalanceAsync(f, f.FixedAsset)).ShouldBe(-1200m);
        var depreciation = 100m + 81.82m + 39.59m;
        (await BalanceAsync(f, f.Expense)).ShouldBe(depreciation);
        (await BalanceAsync(f, f.Disposal)).ShouldBe(1000m - depreciation);

        var restored = await _assets.RestoreAsync(f.AssetId);

        restored.Status.ShouldBe(AssetStatus.PartiallyDepreciated);
        restored.DisposalJournalEntryId.ShouldBeNull();
        restored.ValueAfterDepreciation.ShouldBe(818.18m);
        restored.Schedule.ShouldNotContain(r => r.IsDisposalEntry);
        restored.Schedule.Count(r => r.IsBooked).ShouldBe(2);
        (await BalanceAsync(f, f.Expense)).ShouldBe(181.82m);
        (await BalanceAsync(f, f.Accumulated)).ShouldBe(-181.82m);
        (await BalanceAsync(f, f.Disposal)).ShouldBe(0m);
        (await BalanceAsync(f, f.FixedAsset)).ShouldBe(-200m);

        // The next disposal must not depend on anything the first one left behind.
        await _assets.ScrapAsync(f.AssetId, new DateTime(2026, 4, 1));
        (await BalanceAsync(f, f.Accumulated)).ShouldBe(0m);
        (await BalanceAsync(f, f.FixedAsset)).ShouldBe(-1200m);
    }

    [Fact]
    public async Task Sell_BetweenScheduleDates_BooksGainAgainstValueOnThatDay()
    {
        var f = await ArrangeAsync("L");

        await _assets.SellAsync(f.AssetId, new DateTime(2026, 3, 16), 1000m, f.Reserve);

        // Two rows of 100, then 15 of the 31 days up to 1 April.
        var depreciation = 200m + 48.39m;
        (await BalanceAsync(f, f.Expense)).ShouldBe(depreciation);
        (await BalanceAsync(f, f.Accumulated)).ShouldBe(0m);
        (await BalanceAsync(f, f.FixedAsset)).ShouldBe(-1200m);
        (await BalanceAsync(f, f.Reserve)).ShouldBe(1000m);
        (await BalanceAsync(f, f.Disposal)).ShouldBe(-(1000m - (1200m - depreciation)));
    }

    [Fact]
    public async Task Disposal_IsRejected_WhenRepeatedOrOnAnImpossibleDate()
    {
        var f = await ArrangeAsync("E");
        await AdjustAsync(f, new DateTime(2026, 2, 15), 900m);

        (await RejectedAsync(() => _assets.ScrapAsync(f.AssetId, new DateTime(2025, 12, 31)))).ShouldContain("purchase date");
        (await RejectedAsync(() => _assets.ScrapAsync(f.AssetId, new DateTime(2026, 1, 31)))).ShouldContain("last depreciation entry");
        (await RejectedAsync(() => _assets.ScrapAsync(f.AssetId, DateTime.UtcNow.AddDays(3)))).ShouldContain("future");
        (await RejectedAsync(() => _assets.RestoreAsync(f.AssetId))).ShouldContain("not scrapped");

        await _assets.ScrapAsync(f.AssetId, new DateTime(2026, 3, 1));

        (await RejectedAsync(() => _assets.ScrapAsync(f.AssetId, new DateTime(2026, 3, 1)))).ShouldContain("already Scrapped");
        (await RejectedAsync(() => _assets.SellAsync(f.AssetId, new DateTime(2026, 3, 1), 10m, f.Reserve))).ShouldContain("already Scrapped");
        (await BalanceAsync(f, f.FixedAsset)).ShouldBe(-1200m);
    }

    [Fact]
    public async Task Create_RejectsInputErpNextRejects()
    {
        var f = await ArrangeAsync("F");
        await AdjustAsync(f, new DateTime(2026, 2, 15), 900m);

        (await RejectedAsync(() => _adjustments.CreateAsync(Input(f, new DateTime(2025, 12, 31), 500m)))).ShouldContain("purchase date");
        (await RejectedAsync(() => _adjustments.CreateAsync(Input(f, new DateTime(2026, 1, 31), 500m)))).ShouldContain("last depreciation entry");
        (await RejectedAsync(() => _adjustments.CreateAsync(Input(f, new DateTime(2026, 2, 20), 900m)))).ShouldContain("same as the current");

        var noAccount = Input(f, new DateTime(2026, 2, 20), 500m);
        noAccount.DifferenceAccountId = Guid.Empty;
        (await RejectedAsync(() => _adjustments.CreateAsync(noAccount))).ShouldContain("Difference Account");
        noAccount.DifferenceAccountId = Guid.NewGuid();
        (await RejectedAsync(() => _adjustments.CreateAsync(noAccount))).ShouldContain("Difference Account");
    }

    [Fact]
    public async Task List_ShowsAssetOfTheChosenCompanyOnly_AndCurrentValueMatchesDraft()
    {
        var f = await ArrangeAsync("G");
        var other = await ArrangeAsync("H");
        var date = new DateTime(2026, 3, 15);
        var draft = await _adjustments.CreateAsync(Input(f, date, 500m));
        await _adjustments.CreateAsync(Input(other, date, 500m));

        var list = await _adjustments.GetListAsync(new CompanyFilteredPagedRequestDto { CompanyId = f.CompanyId });
        list.TotalCount.ShouldBe(1);
        list.Items[0].AssetName.ShouldBe("Lathe G");
        list.Items[0].AssetNumber.ShouldNotBeNullOrWhiteSpace();
        (await _adjustments.GetListAsync(new CompanyFilteredPagedRequestDto { CompanyId = f.CompanyId, Filter = "lathe g" })).TotalCount.ShouldBe(1);
        (await _adjustments.GetListAsync(new CompanyFilteredPagedRequestDto { CompanyId = f.CompanyId, Filter = "lathe h" })).TotalCount.ShouldBe(0);

        var current = await _adjustments.GetCurrentValueAsync(f.AssetId, date);
        current.DueDepreciation.ShouldBe(200m);
        current.CurrentAssetValue.ShouldBe(draft.CurrentAssetValue);

        var updated = await _adjustments.UpdateAsync(draft.Id, Input(f, new DateTime(2026, 2, 15), 600m));
        updated.CurrentAssetValue.ShouldBe(1100m);
        updated.DifferenceAmount.ShouldBe(-500m);
    }

    [Fact]
    public async Task CancelAsset_IsBlocked_WhileAnAdjustmentIsSubmitted()
    {
        var f = await ArrangeAsync("I");
        var adjustment = await AdjustAsync(f, new DateTime(2026, 2, 15), 900m);

        (await RejectedAsync(() => _assets.CancelAsync(f.AssetId))).ShouldContain(adjustment.AdjustmentNumber);

        await _adjustments.CancelAsync(adjustment.Id);
        await _assets.CancelAsync(f.AssetId);
        (await BalanceAsync(f, f.Accumulated)).ShouldBe(0m);
        (await BalanceAsync(f, f.FixedAsset)).ShouldBe(0m);
    }

    [Fact]
    public async Task Split_KeepsBookedDepreciation_SoItIsNotPostedAgain()
    {
        var f = await ArrangeAsync("J", quantity: 4);
        await AdjustAsync(f, new DateTime(2026, 2, 15), 900m);

        var split = await _assets.SplitAsync(f.AssetId, 1);

        split.ValueAfterDepreciation.ShouldBe(225m);
        split.ValueAdjustmentAmount.ShouldBe(-50m);
        split.Schedule.Single(r => r.IsBooked).DepreciationAmount.ShouldBe(25m);
        split.Schedule.OrderBy(r => r.ScheduleDate).Last().AccumulatedDepreciation.ShouldBe(250m);
        var remaining = await _assets.GetAsync(f.AssetId);
        remaining.Schedule.Single(r => r.IsBooked).DepreciationAmount.ShouldBe(75m);
        remaining.Schedule.Where(r => !r.IsBooked).Sum(r => r.DepreciationAmount).ShouldBe(675m);

        await _assets.ScrapAsync(split.Id, new DateTime(2026, 2, 15));
        (await BalanceAsync(f, f.Accumulated)).ShouldBeInRange(-90m, -75m);
        await _assets.ScrapAsync(f.AssetId, new DateTime(2026, 2, 15));
        (await BalanceAsync(f, f.Accumulated)).ShouldBe(0m);
        (await BalanceAsync(f, f.FixedAsset)).ShouldBe(-1200m);
    }

    [Fact]
    public async Task CancelAsset_IsBlocked_WhenBookedDepreciationIsSharedAfterSplit()
    {
        var f = await ArrangeAsync("K", quantity: 2);
        var adjustment = await AdjustAsync(f, new DateTime(2026, 2, 15), 900m);
        await _adjustments.CancelAsync(adjustment.Id);
        var split = await _assets.SplitAsync(f.AssetId, 1);

        (await RejectedAsync(() => _assets.CancelAsync(f.AssetId))).ShouldContain("shared with");
        (await RejectedAsync(() => _assets.CancelAsync(split.Id))).ShouldContain("shared with");
    }
}
