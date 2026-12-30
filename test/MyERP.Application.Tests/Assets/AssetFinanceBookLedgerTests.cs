using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Assets;

/// <summary>
/// An asset with two finance books posts its cost twice, once per book. Follows both books through the ledger
/// and checks that reports without a book filter count the default book only.
/// </summary>
public abstract class AssetFinanceBookLedgerTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private sealed record Fixture(
        Guid CompanyId, Guid FiscalYearId, Guid CategoryId, Guid Corporate, Guid Tax,
        Guid FixedAsset, Guid Accumulated, Guid Expense, Guid Loss, Guid Equity);

    private async Task<Fixture> ArrangeAsync(string tag)
    {
        var tenantId = GetRequiredService<ICurrentTenant>().Id;
        var accounts = GetRequiredService<IRepository<Account, Guid>>();
        var series = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var companies = GetRequiredService<IRepository<Company, Guid>>();
        var company = await companies.InsertAsync(new Company(Guid.NewGuid(), $"Books Co {tag}", tenantId), autoSave: true);
        var year = await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(new FiscalYear(
            Guid.NewGuid(), company.Id, $"2026 {tag}", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), tenantId), autoSave: true);
        foreach (var type in new[] { "Asset", "JE", "AssetValueAdjustment" })
            await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"{type} {tag}", type, $"{type}{tag}-", tenantId), autoSave: true);

        async Task<Guid> NewAccount(string code, AccountType type) =>
            (await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"{code}{tag}", $"{code} {tag}", type, tenantId), autoSave: true)).Id;

        var fixedAsset = await NewAccount("1210", AccountType.Asset);
        var accumulated = await NewAccount("1220", AccountType.Asset);
        var expense = await NewAccount("5500", AccountType.Expense);
        var loss = await NewAccount("5600", AccountType.Expense);
        var equity = await NewAccount("3100", AccountType.Equity);
        company.DisposalAccountId = loss;
        await companies.UpdateAsync(company, autoSave: true);

        var category = new Entities.AssetCategory(Guid.NewGuid(), $"Machines {tag}", tenantId);
        category.AddAccount(Guid.NewGuid(), company.Id, fixedAsset, accumulated, expense);
        await GetRequiredService<IRepository<Entities.AssetCategory, Guid>>().InsertAsync(category, autoSave: true);

        var books = GetRequiredService<IFinanceBookAppService>();
        var tax = await books.CreateAsync(new CreateFinanceBookDto { CompanyId = company.Id, Name = "Tax" });
        var corporate = await books.CreateAsync(new CreateFinanceBookDto { CompanyId = company.Id, Name = "Corporate", IsDefault = true });
        return new Fixture(company.Id, year.Id, category.Id, corporate.Id, tax.Id, fixedAsset, accumulated, expense, loss, equity);
    }

    private static CreateUpdateAssetFinanceBookDto Book(Guid? id, int months, int frequency = 1) => new()
    {
        FinanceBookId = id,
        UsefulLifeMonths = months,
        FrequencyMonths = frequency,
        DepreciationStartDate = new DateTime(2026, 1, 31),
    };

    /// <summary>2,400: 200 a month in the Corporate book, 100 a month in the Tax book.</summary>
    private static CreateAssetDto Input(Fixture f, int quantity = 1) => new()
    {
        AssetName = "Lathe",
        CompanyId = f.CompanyId,
        AssetCategoryId = f.CategoryId,
        AssetQuantity = quantity,
        PurchaseDate = new DateTime(2026, 1, 1),
        PurchaseAmount = 2400m,
        AvailableForUseDate = new DateTime(2026, 1, 1),
        CalculateDepreciation = true,
        FinanceBooks = [Book(f.Tax, 24), Book(f.Corporate, 12)],
    };

    private Task<decimal> BalanceAsync(Fixture f, Guid accountId, string? book, DateTime? asOf = null) =>
        WithUnitOfWorkAsync(async () => (await GetRequiredService<AccountBalanceService>().GetBalanceOnAsync(
            f.CompanyId, accountId, asOf ?? new DateTime(2026, 12, 31), financeBook: book)).Balance);

    [Fact]
    public async Task Draft_SavesItsBooks_AndRefusesWrongOnes()
    {
        var f = await ArrangeAsync("FA");
        var other = await ArrangeAsync("FB");
        var assets = GetRequiredService<IAssetAppService>();
        var id = (await assets.CreateAsync(Input(f))).Id;

        var asset = await assets.GetAsync(id);
        asset.FinanceBooks.Select(b => (b.FinanceBookName, b.UsefulLifeMonths, b.ValueAfterDepreciation))
            .ShouldBe([("Corporate", 12, 2400m), ("Tax", 24, 2400m)]);
        asset.DefaultFinanceBookId.ShouldBe(f.Corporate);
        asset.UsefulLifeMonths.ShouldBe(12);
        asset.Schedule.Count(r => r.FinanceBookId == f.Tax).ShouldBe(24);

        UpdateAssetDto Edit(List<CreateUpdateAssetFinanceBookDto>? books, decimal amount = 4800m) => new()
        {
            AssetName = "Lathe",
            AssetCategoryId = f.CategoryId,
            PurchaseDate = new DateTime(2026, 1, 1),
            PurchaseAmount = amount,
            AvailableForUseDate = new DateTime(2026, 1, 1),
            CalculateDepreciation = true,
            UsefulLifeMonths = 6,
            FrequencyMonths = 1,
            FinanceBooks = books,
        };

        // Left out: the books stay and follow the new cost.
        await assets.UpdateAsync(id, Edit(null));
        asset = await assets.GetAsync(id);
        asset.FinanceBooks.Select(b => b.ValueAfterDepreciation).ShouldBe([4800m, 4800m]);
        asset.Schedule.Where(r => r.FinanceBookId == f.Tax).Sum(r => r.DepreciationAmount).ShouldBe(4800m);

        // One book replaced by another, then none at all.
        await assets.UpdateAsync(id, Edit([Book(f.Tax, 48)]));
        asset = await assets.GetAsync(id);
        asset.FinanceBooks.Single().FinanceBookId.ShouldBe(f.Tax);
        asset.Schedule.Count.ShouldBe(48);
        await assets.UpdateAsync(id, Edit([]));
        asset = await assets.GetAsync(id);
        asset.FinanceBooks.ShouldBeEmpty();
        asset.DefaultFinanceBookId.ShouldBeNull();
        asset.Schedule.Count.ShouldBe(6);
        asset.Schedule.ShouldAllBe(r => r.FinanceBookId == null);

        var wrong = Input(f);
        wrong.FinanceBooks = [Book(other.Tax, 12)];
        (await Should.ThrowAsync<BusinessException>(() => assets.CreateAsync(wrong)))
            .Data["detail"]!.ToString()!.ShouldContain("does not belong to the asset's company");

        var used = Input(f);
        await assets.CreateAsync(used);
        var books = GetRequiredService<IFinanceBookAppService>();
        await Should.ThrowAsync<BusinessException>(() => books.DeleteAsync(f.Tax));
        await books.DeleteAsync(other.Tax);
    }

    [Fact]
    public async Task EachBook_KeepsItsOwnBalances_ThroughTheYearEndClosing()
    {
        using var tenant = GetRequiredService<ICurrentTenant>().Change(Guid.NewGuid());
        var f = await ArrangeAsync("FC");
        var assets = GetRequiredService<IAssetAppService>();
        var id = (await assets.CreateAsync(Input(f))).Id;
        await assets.SubmitAsync(id);
        await assets.BookDepreciationAsync(id, new DateTime(2026, 3, 31));

        var asset = await assets.GetAsync(id);
        asset.ValueAfterDepreciation.ShouldBe(1800m);
        asset.FinanceBooks.Select(b => b.ValueAfterDepreciation).ShouldBe([1800m, 2100m]);
        (await BalanceAsync(f, f.Accumulated, null)).ShouldBe(-600m);
        (await BalanceAsync(f, f.Accumulated, "Tax")).ShouldBe(-300m);

        await AssertReportsAsync(f, accumulated: -600m, expense: 600m);

        var closing = GetRequiredService<IPeriodClosingVoucherAppService>();
        var voucher = await closing.CreateAsync(new CreatePeriodClosingVoucherDto
        {
            CompanyId = f.CompanyId,
            FiscalYearId = f.FiscalYearId,
            PostingDate = new DateTime(2026, 12, 31),
            ClosingAccountId = f.Equity,
        });
        await closing.SubmitAsync(voucher.Id);

        foreach (var (book, amount) in new[] { ("Corporate", 600m), ("Tax", 300m) })
        {
            (await BalanceAsync(f, f.Expense, book)).ShouldBe(0m, book);
            (await BalanceAsync(f, f.Equity, book)).ShouldBe(amount, book);
            (await BalanceAsync(f, f.Accumulated, book)).ShouldBe(-amount, book);
        }

        // Read from the stored closing balance instead of the entries before it.
        (await BalanceAsync(f, f.Accumulated, null, new DateTime(2027, 1, 31))).ShouldBe(-600m);
    }

    private async Task AssertReportsAsync(Fixture f, decimal accumulated, decimal expense)
    {
        var from = new DateTime(2026, 1, 1);
        var to = new DateTime(2026, 12, 31);
        var reports = GetRequiredService<IReportingAppService>();

        var trial = await reports.GetTrialBalanceAsync(new TrialBalanceRequestDto { CompanyId = f.CompanyId, AsOfDate = to });
        trial.Rows.Single(r => r.AccountId == f.Accumulated).ClosingCredit.ShouldBe(-accumulated, "trial balance");
        trial.TotalDebit.ShouldBe(trial.TotalCredit);

        var sheet = await reports.GetBalanceSheetAsync(new BalanceSheetRequestDto { CompanyId = f.CompanyId, AsOfDate = to });
        sheet.AssetRows.Single(r => r.AccountId == f.Accumulated).Amount.ShouldBe(accumulated, "balance sheet");
        sheet.ProvisionalProfitLoss.ShouldBe(-expense, "balance sheet profit");

        var profit = await reports.GetProfitLossAsync(new ProfitLossRequestDto
            { CompanyId = f.CompanyId, FromDate = from, ToDate = to, IncludeDefaultBookEntries = true });
        profit.TotalExpense.ShouldBe(expense, "profit and loss");

        var monthly = await reports.GetMonthlyProfitLossAsync(new MonthlyProfitLossRequestDto { CompanyId = f.CompanyId, Year = 2026, StartMonth = 1 });
        monthly.AnnualExpense.ShouldBe(expense, "monthly profit and loss");

        var cash = await GetRequiredService<ICashFlowStatementAppService>().GetCashFlowStatementAsync(
            new CashFlowRequestDto { CompanyId = f.CompanyId, FromDate = from, ToDate = to });
        cash.NetCashChange.ShouldBe(0m, "cash flow");
        cash.InvestingTotal.ShouldBeOneOf(0m, expense);

        var ledger = await GetRequiredService<IGeneralLedgerAppService>().GetReportAsync(
            new GeneralLedgerFilterDto { CompanyId = f.CompanyId, AccountId = f.Accumulated, FromDate = from, ToDate = to });
        ledger.Balance.ShouldBe(accumulated, "general ledger");
    }

    [Fact]
    public async Task Reports_ShowAChosenBookInPlaceOfTheDefaultOne()
    {
        var f = await ArrangeAsync("FE");
        var assets = GetRequiredService<IAssetAppService>();
        var id = (await assets.CreateAsync(Input(f))).Id;
        await assets.SubmitAsync(id);
        await assets.BookDepreciationAsync(id, new DateTime(2026, 3, 31));

        var to = new DateTime(2026, 12, 31);
        var reports = GetRequiredService<IReportingAppService>();
        foreach (var (book, amount) in new (string?, decimal)[] { (null, 600m), ("Corporate", 600m), ("Tax", 300m) })
        {
            foreach (var consolidated in new[] { false, true })
            {
                var trial = await reports.GetTrialBalanceAsync(new TrialBalanceRequestDto
                    { CompanyId = f.CompanyId, AsOfDate = to, FinanceBook = book, IncludeSubsidiaries = consolidated });
                trial.Rows.Single(r => r.AccountId == f.Accumulated).ClosingCredit.ShouldBe(amount, book);
                trial.TotalDebit.ShouldBe(trial.TotalCredit);
            }

            var sheet = await reports.GetBalanceSheetAsync(new BalanceSheetRequestDto
                { CompanyId = f.CompanyId, AsOfDate = to, FinanceBook = book });
            sheet.AssetRows.Single(r => r.AccountId == f.Accumulated).Amount.ShouldBe(-amount, book);
            sheet.ProvisionalProfitLoss.ShouldBe(-amount, book);

            // The same choice on the profit and loss page gives the balance sheet's profit.
            var profit = await reports.GetProfitLossAsync(new ProfitLossRequestDto
            {
                CompanyId = f.CompanyId, FromDate = new DateTime(2026, 1, 1), ToDate = to,
                FinanceBook = book, IncludeDefaultBookEntries = book == null,
            });
            profit.NetProfitOrLoss.ShouldBe(sheet.ProvisionalProfitLoss, book);

            // Opened from a trial balance row, the ledger adds up to the same figure.
            var ledger = await GetRequiredService<IGeneralLedgerAppService>().GetReportAsync(new GeneralLedgerFilterDto
            {
                CompanyId = f.CompanyId, AccountId = f.Accumulated,
                FromDate = new DateTime(2026, 3, 1), ToDate = to, FinanceBook = book,
            });
            (ledger.Balance, ledger.Entries.Count).ShouldBe((-amount, 1), book);
        }
    }

    [Fact]
    public async Task Adjustment_Split_AndScrap_KeepTheBooksApart()
    {
        var f = await ArrangeAsync("FD");
        var assets = GetRequiredService<IAssetAppService>();
        var id = (await assets.CreateAsync(Input(f, quantity: 2))).Id;
        await assets.SubmitAsync(id);
        await assets.BookDepreciationAsync(id, new DateTime(2026, 3, 31));

        var adjustments = GetRequiredService<IAssetValueAdjustmentAppService>();
        var adjustment = await adjustments.CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = f.CompanyId,
            AssetId = id,
            FinanceBookId = f.Tax,
            Date = new DateTime(2026, 4, 1),
            NewAssetValue = 1680m,
            DifferenceAccountId = f.Loss,
        });
        await adjustments.SubmitAsync(adjustment.Id);

        var asset = await assets.GetAsync(id);
        asset.ValueAfterDepreciation.ShouldBe(1800m);
        asset.FinanceBooks.Select(b => b.ValueAfterDepreciation).ShouldBe([1800m, 1680m]);
        asset.Schedule.Where(r => r.FinanceBookId == f.Tax && !r.IsBooked).Sum(r => r.DepreciationAmount).ShouldBe(1680m);
        (await BalanceAsync(f, f.Loss, null)).ShouldBe(0m);
        (await BalanceAsync(f, f.Loss, "Tax")).ShouldBe(420m);

        var part = await assets.SplitAsync(id, 1);
        foreach (var half in new[] { id, part.Id })
        {
            var split = await assets.GetAsync(half);
            split.DefaultFinanceBookId.ShouldBe(f.Corporate);
            split.FinanceBooks.Select(b => b.ValueAfterDepreciation).ShouldBe([900m, 840m]);
        }

        await assets.ScrapAsync(part.Id, new DateTime(2026, 4, 15));

        // Default book: 600 for the first quarter and half of April on 1,200 = 50; the scrapped half takes 350 out.
        (await assets.GetAsync(part.Id)).Schedule.Where(r => r.IsDisposalEntry).Select(r => r.FinanceBookId)
            .ShouldBe([f.Corporate, f.Tax], ignoreOrder: true);
        (await BalanceAsync(f, f.Accumulated, null)).ShouldBe(-300m);
        (await BalanceAsync(f, f.Expense, null)).ShouldBe(650m);
        (await BalanceAsync(f, f.Loss, null)).ShouldBe(850m);

        var journals = await WithUnitOfWorkAsync(async () =>
            (await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines))
                .Where(j => j.CompanyId == f.CompanyId).ToList());
        journals.ShouldAllBe(j => j.Status == DocumentStatus.Posted && j.TotalDebit == j.TotalCredit);
        journals.ShouldAllBe(j => j.Lines.Select(l => l.FinanceBook).Distinct().Count() == 1);
    }
}
