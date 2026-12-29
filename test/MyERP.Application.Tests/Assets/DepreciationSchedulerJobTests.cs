using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets.BackgroundJobs;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Shared;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Assets;

/// <summary>
/// Regression coverage for DepreciationSchedulerJob, which never had a test. Found while auditing
/// for other instances of round-120's missing-eager-load bug class: the job's own query correctly
/// identified candidate assets via a SQL-translated `DepreciationSchedule.Any(...)` filter, but
/// without an explicit WithDetailsAsync/Include, the materialized Asset objects' own
/// DepreciationSchedule/DepreciationDetails collections came back empty — so unbookedEntries was
/// always empty and the job posted nothing for any asset, ever, despite NightlyProcessingWorker
/// enqueuing it and it correctly finding candidates.
/// </summary>
public abstract class DepreciationSchedulerJobTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task ExecuteAsync_PostsDueDepreciationEntry()
    {
        var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
        var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
        var fiscalYearRepository = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var journalAppService = GetRequiredService<IJournalEntryAppService>();
        var assetAppService = GetRequiredService<IAssetAppService>();
        var job = GetRequiredService<DepreciationSchedulerJob>();

        var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Depr Scheduler Test Co"), autoSave: true);
        await fiscalYearRepository.InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, "FY-DEPR", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)),
            autoSave: true);
        await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "Asset Series Depr", "Asset", "ASTDEPR-"), autoSave: true);
        await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "JE Series Depr", "JE", "JEDEPR-"), autoSave: true);

        var expenseAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "18DEPR", "Test Depreciation Expense", AccountType.Expense), autoSave: true);
        var accumDepAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "19DEPR", "Test Accumulated Depreciation", AccountType.Asset), autoSave: true);

        company.DepreciationExpenseAccountId = expenseAccount.Id;
        company.AccumulatedDepreciationAccountId = accumDepAccount.Id;
        await companyRepository.UpdateAsync(company, autoSave: true);

        // Available for use 13 months ago with a 12-month useful life and annual frequency —
        // exactly one schedule entry, due today.
        var created = await assetAppService.CreateAsync(new CreateAssetDto
        {
            AssetName = "Depreciation Test Asset",
            CompanyId = company.Id,
            PurchaseDate = DateTime.Today.AddMonths(-13),
            PurchaseAmount = 1200m,
            CalculateDepreciation = true,
            UsefulLifeMonths = 12,
            FrequencyMonths = 12,
            AvailableForUseDate = DateTime.Today.AddMonths(-13),
        });
        await assetAppService.SubmitAsync(created.Id);

        // Called as the job server does, without a unit of work around it.
        await job.ExecuteAsync(new DepreciationSchedulerArgs { CompanyId = company.Id, TenantId = company.TenantId });

        var reloaded = await assetAppService.GetAsync(created.Id);
        reloaded.ValueAfterDepreciation.ShouldBeLessThan(1200m);

        var journals = await journalAppService.GetListAsync(new CompanyFilteredPagedRequestDto { CompanyId = company.Id, MaxResultCount = 100 });
        var journal = journals.Items.SingleOrDefault(j => j.Lines.Any(l => l.AccountId == accumDepAccount.Id));

        journal.ShouldNotBeNull();
        journal!.Lines.ShouldContain(l => l.AccountId == expenseAccount.Id && l.IsDebit);
        journal.Lines.ShouldContain(l => l.AccountId == accumDepAccount.Id && !l.IsDebit);
        journal.TotalDebit.ShouldBe(journal.TotalCredit);
    }

    /// <summary>
    /// Regression coverage for AssetAppService.CancelAsync, which used plain GetAsync(includeDetails:
    /// true) — a no-op for DepreciationSchedule/DepreciationDetails, same bug class as above. Booked
    /// depreciation JEs were never reversed on cancel, and Asset.Cancel()'s own booked-entry guard
    /// (checking the same always-empty collection) let the cancel through anyway.
    /// </summary>
    [Fact]
    public async Task CancelAsync_ReversesBookedDepreciationJournalEntry()
    {
        var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
        var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
        var fiscalYearRepository = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var journalAppService = GetRequiredService<IJournalEntryAppService>();
        var assetAppService = GetRequiredService<IAssetAppService>();
        var job = GetRequiredService<DepreciationSchedulerJob>();

        var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Depr Cancel Test Co"), autoSave: true);
        await fiscalYearRepository.InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, "FY-DEPRCXL", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)),
            autoSave: true);
        await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "Asset Series DeprCxl", "Asset", "ASTDEPRCXL-"), autoSave: true);
        await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "JE Series DeprCxl", "JE", "JEDEPRCXL-"), autoSave: true);

        var expenseAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "18DEPRCXL", "Test Depreciation Expense", AccountType.Expense), autoSave: true);
        var accumDepAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "19DEPRCXL", "Test Accumulated Depreciation", AccountType.Asset), autoSave: true);

        company.DepreciationExpenseAccountId = expenseAccount.Id;
        company.AccumulatedDepreciationAccountId = accumDepAccount.Id;
        await companyRepository.UpdateAsync(company, autoSave: true);

        var created = await assetAppService.CreateAsync(new CreateAssetDto
        {
            AssetName = "Depreciation Cancel Test Asset",
            CompanyId = company.Id,
            PurchaseDate = DateTime.Today.AddMonths(-13),
            PurchaseAmount = 1200m,
            CalculateDepreciation = true,
            UsefulLifeMonths = 12,
            FrequencyMonths = 12,
            AvailableForUseDate = DateTime.Today.AddMonths(-13),
        });
        await assetAppService.SubmitAsync(created.Id);

        await job.ExecuteAsync(new DepreciationSchedulerArgs { CompanyId = company.Id, TenantId = company.TenantId });

        var journalsBeforeCancel = await journalAppService.GetListAsync(new CompanyFilteredPagedRequestDto { CompanyId = company.Id, MaxResultCount = 100 });
        journalsBeforeCancel.Items.Count.ShouldBe(1); // the depreciation entry posted above

        await assetAppService.CancelAsync(created.Id);

        var reloaded = await assetAppService.GetAsync(created.Id);
        reloaded.Status.ShouldBe(AssetStatus.Cancelled);

        var journalsAfterCancel = await journalAppService.GetListAsync(new CompanyFilteredPagedRequestDto { CompanyId = company.Id, MaxResultCount = 100 });
        journalsAfterCancel.Items.Count.ShouldBeGreaterThan(1); // original + reversal
    }

    [Fact]
    public async Task ExecuteAsync_UsesPerCompanyAssetCategoryAccounts_WhenCompanyDefaultsNull()
    {
        var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
        var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
        var categoryRepository = GetRequiredService<IRepository<MyERP.Assets.Entities.AssetCategory, Guid>>();
        var fiscalYearRepository = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var journalAppService = GetRequiredService<IJournalEntryAppService>();
        var assetAppService = GetRequiredService<IAssetAppService>();
        var job = GetRequiredService<DepreciationSchedulerJob>();

        var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), "Depr CatAcct Co"), autoSave: true);
        await fiscalYearRepository.InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, "FY-DEPRCAT", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)),
            autoSave: true);
        await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "Asset Series DeprCat", "Asset", "ASTDCAT-"), autoSave: true);
        await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, "JE Series DeprCat", "JE", "JEDEPRCAT-"), autoSave: true);

        var fixedAssetAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "15DCAT", "Category Fixed Asset", AccountType.Asset), autoSave: true);
        var expenseAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "18DCAT", "Category Depreciation Expense", AccountType.Expense), autoSave: true);
        var accumDepAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, "19DCAT", "Category Accumulated Depreciation", AccountType.Asset), autoSave: true);

        // Configure accounts ONLY via per-company AssetCategory.Accounts (no legacy fallback or company defaults)
        var category = new MyERP.Assets.Entities.AssetCategory(Guid.NewGuid(), "Machinery CatAcct");
        category.AddAccount(Guid.NewGuid(), company.Id, fixedAssetAccount.Id, accumDepAccount.Id, expenseAccount.Id);
        await categoryRepository.InsertAsync(category, autoSave: true);

        var created = await assetAppService.CreateAsync(new CreateAssetDto
        {
            AssetName = "Category Account Asset",
            CompanyId = company.Id,
            AssetCategoryId = category.Id,
            PurchaseDate = DateTime.Today.AddMonths(-13),
            PurchaseAmount = 1200m,
            CalculateDepreciation = true,
            UsefulLifeMonths = 12,
            FrequencyMonths = 12,
            AvailableForUseDate = DateTime.Today.AddMonths(-13),
        });
        await assetAppService.SubmitAsync(created.Id);

        await job.ExecuteAsync(new DepreciationSchedulerArgs { CompanyId = company.Id, TenantId = company.TenantId });

        var journals = await journalAppService.GetListAsync(new CompanyFilteredPagedRequestDto { CompanyId = company.Id, MaxResultCount = 100 });
        var journal = journals.Items.SingleOrDefault(j => j.Lines.Any(l => l.AccountId == accumDepAccount.Id));

        journal.ShouldNotBeNull();
        journal!.Lines.ShouldContain(l => l.AccountId == expenseAccount.Id && l.IsDebit);
        journal.Lines.ShouldContain(l => l.AccountId == accumDepAccount.Id && !l.IsDebit);
        journal.TotalDebit.ShouldBe(journal.TotalCredit);
    }

    private sealed record Fixture(Company Company, Guid CategoryId, Guid Expense, Guid Accumulated);

    private async Task<Fixture> ArrangeAsync(string tag)
    {
        var companies = GetRequiredService<IRepository<Company, Guid>>();
        var accounts = GetRequiredService<IRepository<Account, Guid>>();
        var series = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var years = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var tenantId = GetRequiredService<ICurrentTenant>().Id;

        var company = await companies.InsertAsync(new Company(Guid.NewGuid(), $"Depr Co {tag}", tenantId), autoSave: true);
        foreach (var year in new[] { 2025, 2026 })
        {
            await years.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, $"{year} {tag}",
                new DateTime(year, 1, 1), new DateTime(year, 12, 31), tenantId), autoSave: true);
        }

        await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"Asset {tag}", "Asset", $"AST{tag}-", tenantId), autoSave: true);
        await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"JE {tag}", "JE", $"JE{tag}-", tenantId), autoSave: true);

        async Task<Guid> Account(string code, AccountType type) =>
            (await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"{code}{tag}", $"{code} {tag}", type, tenantId), autoSave: true)).Id;

        var fixedAsset = await Account("1210", AccountType.Asset);
        var accumulated = await Account("1220", AccountType.Asset);
        var expense = await Account("5500", AccountType.Expense);
        var category = new Entities.AssetCategory(Guid.NewGuid(), $"Machines {tag}", tenantId);
        category.AddAccount(Guid.NewGuid(), company.Id, fixedAsset, accumulated, expense);
        await GetRequiredService<IRepository<Entities.AssetCategory, Guid>>().InsertAsync(category, autoSave: true);
        return new Fixture(company, category.Id, expense, accumulated);
    }

    /// <summary>1,200 over 12 months in use since 2025-11-16: 50 for the half month, 100 a month, then the rest.</summary>
    private static CreateAssetDto Input(Fixture f, string name = "Lathe") => new()
    {
        AssetName = name,
        CompanyId = f.Company.Id,
        AssetCategoryId = f.CategoryId,
        PurchaseDate = new DateTime(2025, 11, 16),
        AvailableForUseDate = new DateTime(2025, 11, 16),
        DepreciationStartDate = new DateTime(2025, 11, 30),
        PurchaseAmount = 1200m,
        CalculateDepreciation = true,
        UsefulLifeMonths = 12,
        FrequencyMonths = 1,
    };

    private async Task<Guid> CreateSubmittedAsync(CreateAssetDto input)
    {
        var assets = GetRequiredService<IAssetAppService>();
        var asset = await assets.CreateAsync(input);
        await assets.SubmitAsync(asset.Id);
        return asset.Id;
    }

    private Task RunJobAsync(Fixture f, DateTime asOfDate) => GetRequiredService<DepreciationSchedulerJob>()
        .ExecuteAsync(new DepreciationSchedulerArgs { CompanyId = f.Company.Id, TenantId = f.Company.TenantId, AsOfDate = asOfDate });

    private Task<List<JournalEntry>> GetJournalsAsync(Fixture f) => WithUnitOfWorkAsync(async () =>
        (await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines))
            .Where(j => j.CompanyId == f.Company.Id).OrderBy(j => j.PostingDate).ToList());

    [Fact]
    public async Task PostsEachDueRowOnItsOwnDate_WithNumberAndReference()
    {
        var f = await ArrangeAsync("A");
        var id = await CreateSubmittedAsync(Input(f));

        await RunJobAsync(f, new DateTime(2026, 1, 31));
        await RunJobAsync(f, new DateTime(2026, 1, 31));

        var journals = await GetJournalsAsync(f);
        journals.Select(j => (j.PostingDate, j.TotalDebit)).ShouldBe([
            (new DateTime(2025, 11, 30), 50m), (new DateTime(2025, 12, 31), 100m), (new DateTime(2026, 1, 31), 100m)]);
        journals.ShouldAllBe(j => j.Status == DocumentStatus.Posted && j.ReferenceType == "Asset" && j.ReferenceId == id
            && !string.IsNullOrEmpty(j.EntryNumber) && j.TotalDebit == j.TotalCredit);
        journals.Select(j => j.EntryNumber).Distinct().Count().ShouldBe(3);
        journals.Select(j => j.FiscalYearId).Distinct().Count().ShouldBe(2);

        var asset = await GetRequiredService<IAssetAppService>().GetAsync(id);
        asset.ValueAfterDepreciation.ShouldBe(950m);
        asset.Status.ShouldBe(AssetStatus.PartiallyDepreciated);
        asset.Schedule.Count.ShouldBe(13);
        asset.Schedule.OrderBy(r => r.ScheduleDate).Last().DepreciationAmount.ShouldBe(50m);
    }

    [Fact]
    public async Task ABlockedRowOrAFailedAssetDoesNotStopTheOthers()
    {
        var f = await ArrangeAsync("B");
        var closed = new AccountingPeriod(Guid.NewGuid(), f.Company.Id, "Dec 2025", new DateTime(2025, 12, 1), new DateTime(2025, 12, 31));
        closed.Close();
        await GetRequiredService<IRepository<AccountingPeriod, Guid>>().InsertAsync(closed, autoSave: true);
        var good = await CreateSubmittedAsync(Input(f, "Good"));
        var withoutAccounts = Input(f, "No accounts");
        withoutAccounts.AssetCategoryId = null;
        var bad = await CreateSubmittedAsync(withoutAccounts);

        await RunJobAsync(f, new DateTime(2026, 1, 31));

        var assets = GetRequiredService<IAssetAppService>();
        (await assets.GetAsync(bad)).Schedule.ShouldAllBe(r => !r.IsBooked);
        var asset = await assets.GetAsync(good);
        asset.Schedule.Where(r => r.IsBooked).Select(r => r.ScheduleDate).Order()
            .ShouldBe([new DateTime(2025, 11, 30), new DateTime(2026, 1, 31)]);
        asset.ValueAfterDepreciation.ShouldBe(1050m);

        // The button names the reason instead of leaving the row out.
        (await Should.ThrowAsync<BusinessException>(() => assets.BookDepreciationAsync(good, new DateTime(2026, 1, 31))))
            .Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);
    }

    [Fact]
    public async Task PostsNothingWhenAutomaticBookingIsOff()
    {
        var f = await ArrangeAsync("C");
        var id = await CreateSubmittedAsync(Input(f));
        await WithUnitOfWorkAsync(async () =>
        {
            var settings = GetRequiredService<IRepository<AccountsSettings, Guid>>();
            var row = await settings.FirstOrDefaultAsync()
                ?? await settings.InsertAsync(new AccountsSettings(Guid.NewGuid()), autoSave: true);
            row.BookAssetDepreciationEntryAutomatically = false;
            await settings.UpdateAsync(row, autoSave: true);
        });

        await RunJobAsync(f, new DateTime(2026, 1, 31));
        (await GetJournalsAsync(f)).ShouldBeEmpty();

        // Posting by hand stays possible.
        var asset = await GetRequiredService<IAssetAppService>().BookDepreciationAsync(id, new DateTime(2025, 12, 31));
        asset.ValueAfterDepreciation.ShouldBe(1050m);
        (await GetJournalsAsync(f)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task AnAssetInMaintenanceKeepsItsStatus()
    {
        var f = await ArrangeAsync("D");
        var id = await CreateSubmittedAsync(Input(f));
        await WithUnitOfWorkAsync(async () =>
        {
            var repository = GetRequiredService<IRepository<Entities.Asset, Guid>>();
            var asset = await repository.GetAsync(id);
            asset.SetInMaintenance();
            await repository.UpdateAsync(asset);
        });

        await RunJobAsync(f, new DateTime(2025, 12, 31));

        var reloaded = await GetRequiredService<IAssetAppService>().GetAsync(id);
        reloaded.ValueAfterDepreciation.ShouldBe(1050m);
        reloaded.Status.ShouldBe(AssetStatus.InMaintenance);
    }

    [Fact]
    public async Task RunsInsideATenant()
    {
        var tenantId = Guid.NewGuid();
        var currentTenant = GetRequiredService<ICurrentTenant>();
        using (currentTenant.Change(tenantId))
        {
            var f = await ArrangeAsync("E");
            await CreateSubmittedAsync(Input(f));

            await RunJobAsync(f, new DateTime(2025, 12, 31));

            var journals = await GetJournalsAsync(f);
            journals.Count.ShouldBe(2);
            journals.ShouldAllBe(j => j.TenantId == tenantId && j.Lines.Count == 2 && j.Lines.All(l => l.TenantId == tenantId));
        }

        ((object)new DepreciationSchedulerArgs()).ShouldBeAssignableTo<IMultiTenant>();
    }

    [Fact]
    public async Task BookDepreciation_ToTheEnd_LeavesTheSalvageValue()
    {
        var f = await ArrangeAsync("F");
        var input = Input(f);
        input.ExpectedValueAfterUsefulLife = 120m;
        var id = await CreateSubmittedAsync(input);
        var assets = GetRequiredService<IAssetAppService>();

        var asset = await assets.BookDepreciationAsync(id, new DateTime(2026, 11, 30));

        asset.ValueAfterDepreciation.ShouldBe(120m);
        asset.Status.ShouldBe(AssetStatus.FullyDepreciated);
        var journals = await GetJournalsAsync(f);
        journals.Count.ShouldBe(13);
        journals.SelectMany(j => j.Lines).Where(l => l.AccountId == f.Accumulated).Sum(l => l.IsDebit ? -l.Amount : l.Amount).ShouldBe(1080m);
        journals.SelectMany(j => j.Lines).Where(l => l.AccountId == f.Expense).Sum(l => l.IsDebit ? l.Amount : -l.Amount).ShouldBe(1080m);

        (await Should.ThrowAsync<BusinessException>(() => assets.BookDepreciationAsync(id, new DateTime(2026, 11, 30))))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (await Should.ThrowAsync<BusinessException>(() => assets.BookDepreciationAsync(id, DateTime.UtcNow.AddDays(5))))
            .Data["detail"]!.ToString().ShouldBe("Depreciation date cannot be in the future.");
    }

    [Fact]
    public async Task ASubmittedScheduleFromBeforeTheRulesIsCorrectedBeforePosting()
    {
        var f = await ArrangeAsync("G");
        var input = Input(f);
        input.DepreciationMethod = DepreciationMethod.WrittenDownValue;
        input.DepreciationRate = 40m;
        var id = await CreateSubmittedAsync(input);
        await WithUnitOfWorkAsync(async () =>
        {
            // As saved before: the whole yearly rate in every month.
            var repository = GetRequiredService<IRepository<Entities.Asset, Guid>>();
            var asset = await repository.GetAsync(id);
            asset.FiscalYearStartMonth = null;
            foreach (var row in asset.DepreciationSchedule)
                row.DepreciationAmount = 480m;
            await repository.UpdateAsync(asset);
        });

        await RunJobAsync(f, new DateTime(2025, 12, 31));

        // 1200 x 40% / 12 = 40 a month, half of it for November.
        (await GetJournalsAsync(f)).Select(j => j.TotalDebit).ShouldBe([20m, 40m]);
    }

    [Fact]
    public async Task EditingADraft_DerivesTheRateAgain_UnlessTheUserEnteredOne()
    {
        var f = await ArrangeAsync("H");
        var assets = GetRequiredService<IAssetAppService>();
        var input = Input(f);
        input.DepreciationMethod = DepreciationMethod.WrittenDownValue;
        input.UsefulLifeMonths = 36;
        input.PurchaseAmount = 100000m;
        input.ExpectedValueAfterUsefulLife = 12500m;
        var draft = await assets.CreateAsync(input);
        draft.DepreciationRate.ShouldBe(50m);

        UpdateAssetDto Edit(decimal rate, decimal salvage) => new()
        {
            AssetName = draft.AssetName,
            AssetCategoryId = f.CategoryId,
            PurchaseDate = input.PurchaseDate,
            PurchaseAmount = input.PurchaseAmount,
            CalculateDepreciation = true,
            DepreciationMethod = DepreciationMethod.WrittenDownValue,
            UsefulLifeMonths = 36,
            FrequencyMonths = 1,
            AvailableForUseDate = input.AvailableForUseDate,
            DepreciationStartDate = input.DepreciationStartDate,
            DepreciationRate = rate,
            ExpectedValueAfterUsefulLife = salvage,
        };

        (await assets.UpdateAsync(draft.Id, Edit(50m, 51200m))).DepreciationRate.ShouldBe(20m);
        (await assets.UpdateAsync(draft.Id, Edit(35m, 51200m))).DepreciationRate.ShouldBe(35m);
        (await assets.UpdateAsync(draft.Id, Edit(35m, 12500m))).DepreciationRate.ShouldBe(35m);
        (await assets.UpdateAsync(draft.Id, Edit(0m, 12500m))).DepreciationRate.ShouldBe(50m);
        (await assets.GetAsync(draft.Id)).Schedule.Count.ShouldBe(37);
    }

    [Fact]
    public async Task EditingADraft_SavesPurchaseDateAndAmount_AndRebuildsTheSchedule()
    {
        var f = await ArrangeAsync("I");
        var assets = GetRequiredService<IAssetAppService>();
        var input = Input(f);
        var draft = await assets.CreateAsync(input);

        UpdateAssetDto Edit(string name, DateTime? date, decimal? amount, decimal salvage = 0m) => new()
        {
            AssetName = name,
            AssetCategoryId = f.CategoryId,
            PurchaseDate = date,
            PurchaseAmount = amount,
            CalculateDepreciation = true,
            UsefulLifeMonths = 12,
            FrequencyMonths = 1,
            AvailableForUseDate = input.AvailableForUseDate,
            DepreciationStartDate = input.DepreciationStartDate,
            ExpectedValueAfterUsefulLife = salvage,
        };

        await assets.UpdateAsync(draft.Id, Edit("Lathe", new DateTime(2025, 11, 10), 2400m));

        var saved = await assets.GetAsync(draft.Id);
        saved.PurchaseDate.ShouldBe(new DateTime(2025, 11, 10));
        saved.PurchaseAmount.ShouldBe(2400m);
        saved.TotalAssetCost.ShouldBe(2400m);
        saved.ValueAfterDepreciation.ShouldBe(2400m);
        saved.Schedule.Count.ShouldBe(13);
        saved.Schedule.Sum(r => r.DepreciationAmount).ShouldBe(2400m);
        saved.Schedule.OrderBy(r => r.ScheduleDate).First().DepreciationAmount.ShouldBe(100m);

        // After submission the cost is in the books, so only the name changes.
        await assets.SubmitAsync(draft.Id);
        await assets.UpdateAsync(draft.Id, Edit("Lathe 2", new DateTime(2025, 1, 1), 1m));
        saved = await assets.GetAsync(draft.Id);
        saved.AssetName.ShouldBe("Lathe 2");
        saved.PurchaseAmount.ShouldBe(2400m);
        saved.PurchaseDate.ShouldBe(new DateTime(2025, 11, 10));

        // Left out is an error, not a zero.
        var other = await assets.CreateAsync(input);
        (await Should.ThrowAsync<BusinessException>(() => assets.UpdateAsync(other.Id, Edit("Lathe", input.PurchaseDate, null))))
            .Code.ShouldBe(MyERPDomainErrorCodes.AssetMissingRequiredField);
        (await Should.ThrowAsync<BusinessException>(() => assets.UpdateAsync(other.Id, Edit("Lathe", input.PurchaseDate, 500m, salvage: 500m))))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }
}
