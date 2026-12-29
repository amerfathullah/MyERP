using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Accounting;

/// <summary>
/// Exchange Rate Revaluation against the real ledger, per ERPNext exchange_rate_revaluation.py. Every step
/// runs in its own unit of work and the tests assert account balances, in both currencies.
/// </summary>
public abstract class ExchangeRateRevaluationWorkflowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime Today = DateTime.UtcNow.Date;
    private static readonly DateTime InvoiceDay = Today.AddDays(-10);

    private sealed record Setup(
        Guid CompanyId, Guid CustomerId, Guid ItemId,
        Guid ReceivableId, Guid UsdReceivableId, Guid BankId, Guid UsdBankId, Guid UnrealizedId, Guid ExchangeId);

    [Fact]
    public async Task Lifecycle_RevaluesPartyBalance_AndReversalRestoresIt()
    {
        var setup = await SeedAsync("ERR Lifecycle Co");
        var invoice = await PostInvoiceAsync(setup, 1000m, "USD");

        // The invoice sits in the customer's own USD account, in both currencies and under its party
        (await BalanceAsync(setup, setup.UsdReceivableId)).ShouldBe((4200m, 1000m));
        (await BalanceAsync(setup, setup.ReceivableId)).ShouldBe((0m, 0m));

        var row = (await PreviewAsync(setup)).ShouldHaveSingleItem();
        row.PartyId.ShouldBe(setup.CustomerId);
        row.PartyName.ShouldBe("USD Customer");
        row.BalanceInAccountCurrency.ShouldBe(1000m);
        row.CurrentExchangeRate.ShouldBe(4.2m);
        row.NewExchangeRate.ShouldBe(4.5m);
        row.GainLoss.ShouldBe(300m);

        // Draft with a rate of the user's own
        var draft = await CreateAsync(setup, new RevaluationRateDto
        {
            AccountId = setup.UsdReceivableId, PartyId = setup.CustomerId, NewExchangeRate = 4.6m,
        });
        draft.Status.ShouldBe(ExchangeRateRevaluationStatus.Draft);
        draft.TotalGainLoss.ShouldBe(400m);
        await RejectedAsync(s => s.CreateJournalsAsync(draft.Id));

        await Err(s => s.SubmitAsync(draft.Id));
        await RejectedAsync(s => s.DeleteAsync(draft.Id));
        var withJournals = await Err(s => s.CreateJournalsAsync(draft.Id));
        withJournals.JournalsCreated.ShouldBeTrue();
        withJournals.JournalsPosted.ShouldBeFalse();
        var journal = withJournals.Journals.ShouldHaveSingleItem();
        journal.VoucherType.ShouldBe(JournalEntryVoucherType.ExchangeRateRevaluation);
        journal.Status.ShouldBe(DocumentStatus.Draft);
        await RejectedAsync(s => s.CreateJournalsAsync(draft.Id));
        (await BalanceAsync(setup, setup.UsdReceivableId)).ShouldBe((4200m, 1000m));

        await PostJournalAsync(journal.Id);
        (await BalanceAsync(setup, setup.UsdReceivableId)).ShouldBe((4600m, 1000m));
        (await BalanceAsync(setup, setup.UnrealizedId)).Company.ShouldBe(-400m);
        (await Err(s => s.GetAsync(draft.Id))).JournalsPosted.ShouldBeTrue();
        await RejectedAsync(s => s.CancelAsync(draft.Id));

        // The list shows the document, not its journals
        var listed = (await InUow<IExchangeRateRevaluationAppService, PagedResultDto<ExchangeRateRevaluationDto>>(
            s => s.GetListAsync(new GetExchangeRateRevaluationListDto { CompanyId = setup.CompanyId }))).Items.ShouldHaveSingleItem();
        listed.Id.ShouldBe(draft.Id);
        listed.JournalsPosted.ShouldBeTrue();
        listed.EntryCount.ShouldBe(1);

        var reversed = await Err(s => s.CreateReversalsAsync(draft.Id));
        var reversal = reversed.Journals.Single(j => j.IsReversal);
        reversal.Status.ShouldBe(DocumentStatus.Draft);
        await RejectedAsync(s => s.CreateReversalsAsync(draft.Id));
        (await BalanceAsync(setup, setup.UsdReceivableId)).ShouldBe((4600m, 1000m));

        await PostJournalAsync(reversal.Id);
        (await BalanceAsync(setup, setup.UsdReceivableId)).ShouldBe((4200m, 1000m));
        (await BalanceAsync(setup, setup.UnrealizedId)).Company.ShouldBe(0m);
        (await Err(s => s.GetAsync(draft.Id))).ReversalsPosted.ShouldBeTrue();
        await RejectedAsync(s => s.CreateReversalsAsync(draft.Id));

        // The invoice can still be settled in full at a third rate
        await PayAsync(setup, invoice.Id, setup.BankId, 4.4m);
        (await BalanceAsync(setup, setup.UsdReceivableId)).ShouldBe((0m, 0m));
        (await BalanceAsync(setup, setup.ExchangeId)).Company.ShouldBe(-200m);
        (await PreviewAsync(setup)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Revaluation_CoversLiabilities_AndNetsTheUnrealizedLine()
    {
        var setup = await SeedAsync("ERR Net Co");
        await PostLinesAsync(setup, InvoiceDay,
            (setup.UsdBankId, 4200m, 1000m), (setup.BankId, -4200m, 0m));
        await PostInvoiceAsync(setup, 100m, "USD");
        // An overdrawn position: credit balance gains when the currency falls and loses when it rises
        var usdLoan = await AddAccountAsync(setup, "2199", "USD Loan", AccountType.Liability, null, "USD");
        await PostLinesAsync(setup, InvoiceDay, (setup.BankId, 2100m, 0m), (usdLoan, -2100m, -500m));

        var rows = await PreviewAsync(setup);
        rows.Select(r => (r.AccountId, r.GainLoss)).ShouldBe(
            [(setup.UsdBankId, 300m), (setup.UsdReceivableId, 30m), (usdLoan, -150m)], ignoreOrder: true);

        var err = await SubmitWithJournalsAsync(setup);
        err.TotalGainLoss.ShouldBe(180m);
        await PostJournalAsync(err.Journals.Single().Id);

        (await BalanceAsync(setup, setup.UsdBankId)).ShouldBe((4500m, 1000m));
        (await BalanceAsync(setup, usdLoan)).ShouldBe((-2250m, -500m));
        (await BalanceAsync(setup, setup.UnrealizedId)).Company.ShouldBe(-180m);
        (await LinesAsync(setup, setup.UnrealizedId)).Count.ShouldBe(1);
        (await PreviewAsync(setup)).ShouldBeEmpty();
    }

    [Fact]
    public async Task BalanceLeftInOneCurrency_IsWrittenOff_ByItsOwnJournal()
    {
        var setup = await SeedAsync("ERR Zero Balance Co");
        var usdCash = await AddAccountAsync(setup, "1199", "USD Cash", AccountType.Asset, null, "USD");
        // Company currency left: USD is spent, 50 MYR stays
        await PostLinesAsync(setup, InvoiceDay, (setup.UsdBankId, 4200m, 1000m), (setup.BankId, -4200m, 0m));
        await PostLinesAsync(setup, InvoiceDay.AddDays(1), (setup.BankId, 4150m, 0m), (setup.UsdBankId, -4150m, -1000m));
        // Account currency left: MYR is cleared, 10 USD stays. Last ledger rate is 400 / 90
        await PostLinesAsync(setup, InvoiceDay, (usdCash, 400m, 100m), (setup.BankId, -400m, 0m));
        await PostLinesAsync(setup, InvoiceDay.AddDays(1), (setup.BankId, 400m, 0m), (usdCash, -400m, -90m));

        var rows = await PreviewAsync(setup);
        rows.ShouldAllBe(r => r.ZeroBalance);
        rows.Single(r => r.AccountId == setup.UsdBankId).GainLoss.ShouldBe(-50m);
        rows.Single(r => r.AccountId == usdCash).GainLoss.ShouldBe(-44.44m);

        var err = await SubmitWithJournalsAsync(setup);
        err.GainLossUnbooked.ShouldBe(0m);
        var journal = err.Journals.ShouldHaveSingleItem();
        journal.VoucherType.ShouldBe(JournalEntryVoucherType.ExchangeGainOrLoss);
        await PostJournalAsync(journal.Id);

        (await BalanceAsync(setup, setup.UsdBankId)).ShouldBe((0m, 0m));
        (await BalanceAsync(setup, usdCash)).ShouldBe((0m, 0m));
        // Only the company-currency rest is a loss in the books
        (await BalanceAsync(setup, setup.UnrealizedId)).Company.ShouldBe(50m);
        (await PreviewAsync(setup)).ShouldBeEmpty();
    }

    [Fact]
    public async Task RoundingLossAllowance_TreatsSmallRestAsZero()
    {
        var setup = await SeedAsync("ERR Rounding Co");
        await PostLinesAsync(setup, InvoiceDay, (setup.UsdBankId, 0.04m, 0m), (setup.BankId, -0.04m, 0m));

        (await PreviewAsync(setup, allowance: 0m)).ShouldHaveSingleItem().GainLoss.ShouldBe(-0.04m);
        (await PreviewAsync(setup, allowance: 0.05m)).ShouldBeEmpty();
        await RejectedAsync(s => s.CreateAsync(new CreateRevaluationDto { CompanyId = setup.CompanyId, PostingDate = Today }));
    }

    [Fact]
    public async Task CancelledRevaluation_KeepsItsDraftJournalOutOfTheLedger()
    {
        var setup = await SeedAsync("ERR Cancel Co");
        await PostInvoiceAsync(setup, 1000m, "USD");
        var err = await SubmitWithJournalsAsync(setup);
        await Err(s => s.CancelAsync(err.Id));

        await Should.ThrowAsync<BusinessException>(() => PostJournalAsync(err.Journals.Single().Id));
        (await BalanceAsync(setup, setup.UsdReceivableId)).ShouldBe((4200m, 1000m));

        var deleted = await CreateAsync(setup);
        await WithUnitOfWorkAsync(() => GetRequiredService<IExchangeRateRevaluationAppService>().DeleteAsync(deleted.Id));
        (await InUow<IExchangeRateRevaluationAppService, PagedResultDto<ExchangeRateRevaluationDto>>(
            s => s.GetListAsync(new GetExchangeRateRevaluationListDto { CompanyId = setup.CompanyId }))).TotalCount.ShouldBe(1);
    }

    [Fact]
    public async Task ScheduledJob_PostsJournals_OncePerDay()
    {
        var setup = await SeedAsync("ERR Scheduled Co");
        await PostInvoiceAsync(setup, 1000m, "USD");
        await UpdateCompanyAsync(setup, c => c.SubmitErrJournals = true);

        var args = new ExchangeRateRevaluationJobArgs { CompanyId = setup.CompanyId, PostingDate = Today };
        // The job server opens no unit of work of its own
        await GetRequiredService<ExchangeRateRevaluationJob>().ExecuteAsync(args);
        await GetRequiredService<ExchangeRateRevaluationJob>().ExecuteAsync(args);

        (await BalanceAsync(setup, setup.UsdReceivableId)).ShouldBe((4500m, 1000m));
        (await BalanceAsync(setup, setup.UnrealizedId)).Company.ShouldBe(-300m);
    }

    [Fact]
    public void ScheduledJob_FollowsCompanyFrequency()
    {
        var company = new Company(Guid.NewGuid(), "Frequency Co");
        var sunday = new DateTime(2026, 11, 1);
        ExchangeRateRevaluationJob.IsDue(company, sunday).ShouldBeFalse();

        company.AutoExchangeRateRevaluation = true;
        ExchangeRateRevaluationJob.IsDue(company, sunday.AddDays(2)).ShouldBeTrue();
        company.AutoErrFrequency = AutoErrFrequency.Weekly;
        ExchangeRateRevaluationJob.IsDue(company, sunday.AddDays(7)).ShouldBeTrue();
        ExchangeRateRevaluationJob.IsDue(company, sunday.AddDays(1)).ShouldBeFalse();
        company.AutoErrFrequency = AutoErrFrequency.Monthly;
        ExchangeRateRevaluationJob.IsDue(company, sunday).ShouldBeTrue();
        ExchangeRateRevaluationJob.IsDue(company, sunday.AddDays(7)).ShouldBeFalse();
    }

    [Fact]
    public async Task MissingUnrealizedAccount_IsRefused()
    {
        var setup = await SeedAsync("ERR No Account Co");
        await PostInvoiceAsync(setup, 1000m, "USD");
        await UpdateCompanyAsync(setup, c => c.UnrealizedExchangeGainLossAccountId = null);

        var error = await RejectedAsync(s => s.CreateAsync(new CreateRevaluationDto { CompanyId = setup.CompanyId, PostingDate = Today }));
        error.Code.ShouldBe(MyERPDomainErrorCodes.DefaultAccountNotConfigured);
    }

    [Fact]
    public async Task OneDocument_KeepsPartiesApart_SkipsStock_AndWritesBothJournals()
    {
        var setup = await SeedAsync("ERR Parties Co");
        var stock = await AddAccountAsync(setup, "1310", "USD Stock", AccountType.Asset, AccountSubType.Stock, "USD");
        var other = Guid.NewGuid();
        await PostLinesAsync(setup, InvoiceDay, (stock, 1200m, 300m), (setup.BankId, -1200m, 0m));
        await PostLinesAsync(setup, InvoiceDay, setup.CustomerId, (setup.UsdReceivableId, 2000m, 500m), (setup.BankId, -2000m, 0m));
        await PostLinesAsync(setup, InvoiceDay, other, (setup.UsdReceivableId, 920m, 200m), (setup.BankId, -920m, 0m));
        // 100 USD in at 4.2 and out at 4.3 leaves 10 MYR
        await PostLinesAsync(setup, InvoiceDay, (setup.UsdBankId, 420m, 100m), (setup.BankId, -420m, 0m));
        await PostLinesAsync(setup, InvoiceDay, (setup.BankId, 430m, 0m), (setup.UsdBankId, -430m, -100m));

        var rows = await PreviewAsync(setup);
        rows.Select(r => (r.AccountId, r.PartyId, r.GainLoss)).ShouldBe(
            [(setup.UsdBankId, null, 10m), (setup.UsdReceivableId, setup.CustomerId, 250m), (setup.UsdReceivableId, other, -20m)],
            ignoreOrder: true);

        var err = await SubmitWithJournalsAsync(setup);
        (err.GainLossBooked, err.GainLossUnbooked, err.TotalGainLoss).ShouldBe((10m, 230m, 240m));
        err.Journals.Select(j => j.VoucherType).ShouldBe(
            [JournalEntryVoucherType.ExchangeGainOrLoss, JournalEntryVoucherType.ExchangeRateRevaluation], ignoreOrder: true);

        await PostJournalAsync(err.Journals[0].Id);
        (await Err(s => s.GetAsync(err.Id))).JournalsPosted.ShouldBeFalse();
        await PostJournalAsync(err.Journals[1].Id);
        (await PreviewAsync(setup)).ShouldBeEmpty();
        (await LinesAsync(setup, setup.UnrealizedId)).ShouldAllBe(l => l.CostCenterId != null);
    }

    [Fact]
    public async Task FrozenPeriod_GetsNoJournals()
    {
        var setup = await SeedAsync("ERR Frozen Co");
        await PostInvoiceAsync(setup, 1000m, "USD");
        var draft = await CreateAsync(setup);
        await Err(s => s.SubmitAsync(draft.Id));
        await UpdateCompanyAsync(setup, c => c.AccountsFrozenTillDate = Today);

        var error = await RejectedAsync(s => s.CreateJournalsAsync(draft.Id));
        error.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);
    }

    [Fact]
    public async Task ForeignPartyAccount_RefusesInvoiceInAnotherCurrency()
    {
        var setup = await SeedAsync("ERR Party Currency Co");
        await Should.ThrowAsync<BusinessException>(() => PostInvoiceAsync(setup, 500m, "MYR"));
    }

    [Fact]
    public async Task SalesRegister_CountsPaidForeignInvoiceOnce_AndEndsAtZero()
    {
        var setup = await SeedAsync("ERR Register Co");
        var invoice = await PostInvoiceAsync(setup, 1000m, "USD");
        await PayAsync(setup, invoice.Id, setup.BankId, 4.4m);

        var register = await InUow<ISalesRegisterAppService, RegisterReportDto<SalesRegisterLineDto>>(s => s.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = setup.CompanyId,
            CustomerId = setup.CustomerId,
            FromDate = InvoiceDay.AddDays(-1),
            ToDate = Today,
            IncludePayments = true,
        }));

        register.Items.Sum(l => l.Debit).ShouldBe(4400m);
        register.Items.Sum(l => l.Credit).ShouldBe(4400m);
        register.Items.Count(l => l.VoucherType == "Journal Entry").ShouldBe(1); // the exchange gain
    }

    private Task<List<RevaluationAccountDto>> PreviewAsync(Setup setup, decimal allowance = 0.05m)
        => InUow<IExchangeRateRevaluationAppService, List<RevaluationAccountDto>>(
            s => s.GetEligibleAccountsAsync(setup.CompanyId, Today, allowance));

    private Task<ExchangeRateRevaluationDetailDto> CreateAsync(Setup setup, params RevaluationRateDto[] rates)
        => Err(s => s.CreateAsync(new CreateRevaluationDto
        {
            CompanyId = setup.CompanyId, PostingDate = Today, Rates = rates.ToList(),
        }));

    private async Task<ExchangeRateRevaluationDetailDto> SubmitWithJournalsAsync(Setup setup)
    {
        var draft = await CreateAsync(setup);
        await Err(s => s.SubmitAsync(draft.Id));
        return await Err(s => s.CreateJournalsAsync(draft.Id));
    }

    private Task<ExchangeRateRevaluationDetailDto> Err(
        Func<IExchangeRateRevaluationAppService, Task<ExchangeRateRevaluationDetailDto>> action) => InUow(action);

    private Task<BusinessException> RejectedAsync(Func<IExchangeRateRevaluationAppService, Task> action)
        => Should.ThrowAsync<BusinessException>(() =>
            WithUnitOfWorkAsync(() => action(GetRequiredService<IExchangeRateRevaluationAppService>())));

    private Task PostJournalAsync(Guid id)
        => WithUnitOfWorkAsync(() => GetRequiredService<IJournalEntryAppService>().PostAsync(id));

    private Task<SalesInvoiceDto> PostInvoiceAsync(Setup setup, decimal amount, string currency)
        => InUow<ISalesInvoiceAppService, SalesInvoiceDto>(async s =>
        {
            var created = await s.CreateAsync(new CreateSalesInvoiceDto
            {
                CompanyId = setup.CompanyId,
                CustomerId = setup.CustomerId,
                IssueDate = InvoiceDay,
                CurrencyCode = currency,
                Items = [new CreateSalesInvoiceItemDto { ItemId = setup.ItemId, Description = "Goods", Quantity = 1m, UnitPrice = amount }],
            });
            await s.SubmitAsync(created.Id);
            return await s.PostAsync(created.Id);
        });

    private Task PayAsync(Setup setup, Guid invoiceId, Guid bankId, decimal rate)
        => WithUnitOfWorkAsync(async () =>
        {
            var service = GetRequiredService<IPaymentEntryAppService>();
            var payment = await service.GetPaymentEntryTemplateAsync("SalesInvoice", invoiceId);
            payment.PaidFromAccountId.ShouldBe(setup.UsdReceivableId);
            payment.PaidToAccountId = bankId;
            payment.ExchangeRate = rate;
            payment.SourceExchangeRate = rate;
            payment.TargetExchangeRate = rate;
            payment.ReferenceNumber = "TRF-1";
            payment.ReferenceDate = Today;
            var created = await service.CreateAsync(payment);
            created.CurrencyCode.ShouldBe("USD");
            await service.SubmitAsync(created.Id);
            await service.PostAsync(created.Id);
        });

    /// <summary>Posts a journal from signed amounts: account, company currency, account currency.</summary>
    private Task PostLinesAsync(Setup setup, DateTime day, params (Guid Account, decimal Company, decimal Usd)[] lines)
        => PostLinesAsync(setup, day, null, lines);

    private Task PostLinesAsync(
        Setup setup, DateTime day, Guid? customerId, params (Guid Account, decimal Company, decimal Usd)[] lines)
        => WithUnitOfWorkAsync(async () =>
        {
            var year = await GetRequiredService<IRepository<FiscalYear, Guid>>().GetAsync(f => f.CompanyId == setup.CompanyId);
            var journal = new JournalEntry(Guid.NewGuid(), setup.CompanyId, year.Id, day);
            foreach (var (account, company, usd) in lines)
            {
                var isDebit = company > 0m;
                var line = new JournalEntryLine(Guid.NewGuid(), journal.Id, account, Math.Abs(company), isDebit);
                if (account != setup.BankId)
                {
                    line.SetAccountCurrencyAmount("USD", isDebit ? usd : -usd, usd != 0m ? company / usd : 1m);
                    if (customerId.HasValue) (line.PartyType, line.PartyId) = ("Customer", customerId);
                }
                journal.AddLine(line);
            }
            journal.Post();
            await GetRequiredService<IRepository<JournalEntry, Guid>>().InsertAsync(journal, autoSave: true);
        });

    private async Task<(decimal Company, decimal Account)> BalanceAsync(Setup setup, Guid accountId)
    {
        var lines = await LinesAsync(setup, accountId);
        return (lines.Sum(l => l.IsDebit ? l.Amount : -l.Amount),
            lines.Sum(l => l.IsDebit ? l.AmountInAccountCurrency : -l.AmountInAccountCurrency));
    }

    private Task<List<JournalEntryLine>> LinesAsync(Setup setup, Guid accountId)
        => InUow<IRepository<JournalEntry, Guid>, List<JournalEntryLine>>(async r => (await r.WithDetailsAsync(j => j.Lines))
            .Where(j => j.CompanyId == setup.CompanyId && j.Status == DocumentStatus.Posted)
            .ToList()
            .SelectMany(j => j.Lines)
            .Where(l => l.AccountId == accountId)
            .ToList());

    private Task UpdateCompanyAsync(Setup setup, Action<Company> change)
        => WithUnitOfWorkAsync(async () =>
        {
            var companies = GetRequiredService<IRepository<Company, Guid>>();
            var company = await companies.GetAsync(setup.CompanyId);
            change(company);
            await companies.UpdateAsync(company, autoSave: true);
            await GetRequiredService<CompanySettingsCache>().InvalidateAsync(company.Id);
        });

    private Task<Guid> AddAccountAsync(
        Setup setup, string code, string name, AccountType type, AccountSubType? subType, string currency)
        => InUow<IRepository<Account, Guid>, Guid>(r => InsertAccountAsync(r, setup.CompanyId, code, name, type, subType, currency));

    private static async Task<Guid> InsertAccountAsync(
        IRepository<Account, Guid> accounts, Guid companyId, string code, string name,
        AccountType type, AccountSubType? subType, string currency)
    {
        var account = new Account(Guid.NewGuid(), companyId, code, name, type) { Currency = currency };
        if (subType.HasValue) account.AccountSubType = subType.Value;
        return (await accounts.InsertAsync(account, autoSave: true)).Id;
    }

    private Task<Setup> SeedAsync(string companyName)
        => InUow<IRepository<Company, Guid>, Setup>(async companies =>
        {
            var accounts = GetRequiredService<IRepository<Account, Guid>>();
            var rules = GetRequiredService<IRepository<AccountingRule, Guid>>();
            var series = GetRequiredService<IRepository<DocumentSeries, Guid>>();
            var rates = GetRequiredService<CurrencyExchangeService>();

            var company = await companies.InsertAsync(
                new Company(Guid.NewGuid(), companyName) { CurrencyCode = "MYR" }, autoSave: true);
            await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(
                new FiscalYear(Guid.NewGuid(), company.Id, "FY", Today.AddYears(-1), Today.AddYears(1)), autoSave: true);
            foreach (var type in new[] { "SalesInvoice", "PaymentEntry", "JournalEntry" })
            {
                await series.InsertAsync(new DocumentSeries(
                    Guid.NewGuid(), company.Id, type + " Series", type, $"{type[..2].ToUpperInvariant()}-FX-"), autoSave: true);
            }

            Task<Guid> Add(string code, string name, AccountType type, AccountSubType? subType = null, string currency = "MYR")
                => InsertAccountAsync(accounts, company.Id, code, name, type, subType, currency);

            var receivable = await Add("1130", "Accounts Receivable", AccountType.Asset, AccountSubType.AccountsReceivable);
            var usdReceivable = await Add("1131", "USD Receivable", AccountType.Asset, AccountSubType.AccountsReceivable, "USD");
            var bank = await Add("1120", "Main Bank", AccountType.Asset, AccountSubType.BankAccount);
            var usdBank = await Add("1121", "USD Bank", AccountType.Asset, AccountSubType.BankAccount, "USD");
            var income = await Add("4100", "Sales Revenue", AccountType.Revenue);
            var exchange = await Add("4900", "Exchange Gain/Loss", AccountType.Revenue);
            var unrealized = await Add("4910", "Unrealized Exchange Gain/Loss", AccountType.Revenue);
            var expense = await Add("5100", "Expenses", AccountType.Expense);
            var costCenter = await GetRequiredService<IRepository<CostCenter, Guid>>().InsertAsync(
                new CostCenter(Guid.NewGuid(), company.Id, "Main CC"), autoSave: true);

            company.DefaultReceivableAccountId = receivable;
            company.DefaultBankAccountId = bank;
            company.DefaultIncomeAccountId = income;
            company.DefaultExpenseAccountId = expense;
            company.DefaultCostCenterId = costCenter.Id;
            company.ExchangeGainLossAccountId = exchange;
            company.UnrealizedExchangeGainLossAccountId = unrealized;
            await companies.UpdateAsync(company, autoSave: true);

            await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, "AR Debit", "SalesInvoice",
                isDebit: true, AccountSource.CustomerReceivable, AmountSource.GrandTotal) { SortOrder = 1 }, autoSave: true);
            await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, "Sales Credit", "SalesInvoice",
                isDebit: false, AccountSource.ItemIncome, AmountSource.NetTotal) { SortOrder = 2 }, autoSave: true);

            await rates.SetExchangeRateAsync("USD", "MYR", 4.2m, InvoiceDay);
            await rates.SetExchangeRateAsync("USD", "MYR", 4.5m, Today);

            var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "USD Customer") { DefaultReceivableAccountId = usdReceivable }, autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "FX-ITEM", "Goods", ItemType.Service) { MaintainStock = false }, autoSave: true);

            return new Setup(company.Id, customer.Id, item.Id, receivable, usdReceivable, bank, usdBank, unrealized, exchange);
        });

    private async Task<TResult> InUow<TService, TResult>(Func<TService, Task<TResult>> action) where TService : notnull
    {
        TResult result = default!;
        await WithUnitOfWorkAsync(async () => result = await action(GetRequiredService<TService>()));
        return result;
    }
}
