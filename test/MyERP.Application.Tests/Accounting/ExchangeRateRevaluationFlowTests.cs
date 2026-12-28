using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Accounting;

/// <summary>
/// End-to-end integration tests for Exchange Rate Revaluation:
/// real native account-currency balances, per-party AR/AP revaluation, stock exclusion,
/// zero-balance + revaluation JE generation (Draft and auto-Posted via SubmitErrJournals),
/// inline rate overrides, Draft reversal + duplicate guards, and frozen period enforcement.
/// </summary>
public abstract class ExchangeRateRevaluationFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private IExchangeRateRevaluationAppService ErrService => GetRequiredService<IExchangeRateRevaluationAppService>();
    private IJournalEntryAppService JournalEntries => GetRequiredService<IJournalEntryAppService>();
    private IRepository<Company, Guid> CompanyRepo => GetRequiredService<IRepository<Company, Guid>>();
    private IRepository<FiscalYear, Guid> FiscalYearRepo => GetRequiredService<IRepository<FiscalYear, Guid>>();
    private IRepository<Account, Guid> AccountRepo => GetRequiredService<IRepository<Account, Guid>>();
    private IRepository<CostCenter, Guid> CostCenterRepo => GetRequiredService<IRepository<CostCenter, Guid>>();
    private IRepository<CurrencyExchange, Guid> RateRepo => GetRequiredService<IRepository<CurrencyExchange, Guid>>();
    private IRepository<JournalEntry, Guid> JeRepo => GetRequiredService<IRepository<JournalEntry, Guid>>();
    private IRepository<ExchangeRateRevaluation, Guid> ErrRepo => GetRequiredService<IRepository<ExchangeRateRevaluation, Guid>>();
    private IRepository<Customer, Guid> CustomerRepo => GetRequiredService<IRepository<Customer, Guid>>();

    private sealed record Fixture(
        Company Company,
        FiscalYear FiscalYear,
        CostCenter CostCenter,
        Account FxGainLossAccount,
        Account MyrOffsetAccount,
        Account UsdBankAccount,
        Account UsdReceivableAccount,
        Account UsdStockAccount,
        Customer CustomerA,
        Customer CustomerB);

    private async Task<Fixture> ProvisionAsync(string tag, bool submitErrJournals = true, DateTime? accountsFrozenTill = null)
    {
        var companyId = Guid.NewGuid();
        var cc = await CostCenterRepo.InsertAsync(
            new CostCenter(Guid.NewGuid(), companyId, $"Main CC {tag}"), autoSave: true);

        var fxGl = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"4900-{tag}", $"Unrealized FX {tag}", AccountType.Expense)
            {
                Currency = "MYR",
                IsGroup = false,
            }, autoSave: true);

        var myrOffset = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"3100-{tag}", $"Capital {tag}", AccountType.Equity)
            {
                Currency = "MYR",
                IsGroup = false,
            }, autoSave: true);

        var usdBank = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"1120-{tag}", $"USD Bank {tag}", AccountType.Asset)
            {
                AccountSubType = AccountSubType.BankAccount,
                Currency = "USD",
                IsGroup = false,
            }, autoSave: true);

        var usdAr = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"1210-{tag}", $"USD Receivables {tag}", AccountType.Asset)
            {
                AccountSubType = AccountSubType.AccountsReceivable,
                Currency = "USD",
                IsGroup = false,
            }, autoSave: true);

        var usdStock = await AccountRepo.InsertAsync(
            new Account(Guid.NewGuid(), companyId, $"1310-{tag}", $"USD Stock {tag}", AccountType.Asset)
            {
                AccountSubType = AccountSubType.Stock,
                Currency = "USD",
                IsGroup = false,
            }, autoSave: true);

        var company = await CompanyRepo.InsertAsync(new Company(companyId, $"ERR Co {tag}")
        {
            ShortName = tag,
            CurrencyCode = "MYR",
            ExchangeGainLossAccountId = fxGl.Id,
            DefaultCostCenterId = cc.Id,
            SubmitErrJournals = submitErrJournals,
            AccountsFrozenTillDate = accountsFrozenTill,
        }, autoSave: true);

        var fy = await FiscalYearRepo.InsertAsync(new FiscalYear(
            Guid.NewGuid(), companyId, $"FY2026-{tag}",
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31)), autoSave: true);

        var custA = await CustomerRepo.InsertAsync(
            new Customer(Guid.NewGuid(), companyId, $"Acme Corp {tag}"), autoSave: true);
        var custB = await CustomerRepo.InsertAsync(
            new Customer(Guid.NewGuid(), companyId, $"Beta LLC {tag}"), autoSave: true);

        await RateRepo.InsertAsync(
            new CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 4.50m, new DateTime(2026, 6, 30)),
            autoSave: true);

        return new Fixture(company, fy, cc, fxGl, myrOffset, usdBank, usdAr, usdStock, custA, custB);
    }

    private async Task PostForeignEntryAsync(
        Fixture f,
        DateTime date,
        Account foreignAccount,
        decimal amountInUsd,
        decimal rate,
        bool isDebit,
        string? partyType = null,
        Guid? partyId = null)
    {
        var amountInMyr = Math.Round(amountInUsd * rate, 2, MidpointRounding.AwayFromZero);
        var je = new JournalEntry(Guid.NewGuid(), f.Company.Id, f.FiscalYear.Id, date)
        {
            EntryNumber = $"JE-{Guid.NewGuid().ToString("N")[..8]}",
            IsMultiCurrency = true,
        };
        je.AddLine(new JournalEntryLine(
            Guid.NewGuid(), je.Id, foreignAccount.Id, amountInMyr, isDebit, "USD", amountInUsd, rate)
        {
            PartyType = partyType,
            PartyId = partyId,
        });
        je.AddLine(new JournalEntryLine(
            Guid.NewGuid(), je.Id, f.MyrOffsetAccount.Id, amountInMyr, !isDebit, "MYR", amountInMyr, 1m));
        je.Post();
        await JeRepo.InsertAsync(je, autoSave: true);
    }

    [Fact]
    public async Task Revaluation_ComputesNativeForeignBalances_GroupsByParty_ExcludesStock_AndPostsWithoutDoubleInsert()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("ERR1", submitErrJournals: true);
            var june1 = new DateTime(2026, 6, 1);
            var june30 = new DateTime(2026, 6, 30);

            // USD Bank: 1,000 USD @ 4.20 = 4,200 MYR -> @ 4.50 = 4,500 MYR (+300 gain)
            await PostForeignEntryAsync(f, june1, f.UsdBankAccount, 1000m, 4.20m, isDebit: true);
            // USD AR Customer A: 500 USD @ 4.00 = 2,000 MYR -> @ 4.50 = 2,250 MYR (+250 gain)
            await PostForeignEntryAsync(f, june1, f.UsdReceivableAccount, 500m, 4.00m, isDebit: true, "Customer", f.CustomerA.Id);
            // USD AR Customer B: 200 USD @ 4.60 = 920 MYR -> @ 4.50 = 900 MYR (-20 loss)
            await PostForeignEntryAsync(f, june1, f.UsdReceivableAccount, 200m, 4.60m, isDebit: true, "Customer", f.CustomerB.Id);
            // USD Stock account: MUST be excluded per ERPNext exchange_rate_revaluation.py:207
            await PostForeignEntryAsync(f, june1, f.UsdStockAccount, 300m, 4.00m, isDebit: true);

            // Passing blank companyCurrency auto-resolves "MYR" from company
            var eligible = await ErrService.GetEligibleAccountsAsync(f.Company.Id, "", june30);
            eligible.Count.ShouldBe(3);
            eligible.ShouldNotContain(e => e.AccountId == f.UsdStockAccount.Id);

            var bankRow = eligible.Single(e => e.AccountId == f.UsdBankAccount.Id);
            bankRow.BalanceInAccountCurrency.ShouldBe(1000m);
            bankRow.BalanceInCompanyCurrency.ShouldBe(4200m);
            bankRow.CurrentExchangeRate.ShouldBe(4.20m);
            bankRow.NewExchangeRate.ShouldBe(4.50m);
            bankRow.NewBalanceInCompanyCurrency.ShouldBe(4500m);
            bankRow.GainLoss.ShouldBe(300m);

            var custARow = eligible.Single(e => e.PartyId == f.CustomerA.Id);
            custARow.PartyType.ShouldBe("Customer");
            custARow.PartyName.ShouldBe(f.CustomerA.Name);
            custARow.GainLoss.ShouldBe(250m);

            var custBRow = eligible.Single(e => e.PartyId == f.CustomerB.Id);
            custBRow.PartyName.ShouldBe(f.CustomerB.Name);
            custBRow.GainLoss.ShouldBe(-20m);

            // Create revaluation with SubmitErrJournals = true (previously threw InvalidStatusTransition + duplicate PK)
            var created = await ErrService.CreateRevaluationAsync(new CreateRevaluationDto
            {
                CompanyId = f.Company.Id,
                PostingDate = june30,
                RoundingLossAllowance = 0.05m,
            });

            created.Id.ShouldNotBe(Guid.Empty);
            created.Status.ShouldBe(DocumentStatus.Posted);
            created.VoucherType.ShouldBe(JournalEntryVoucherType.ExchangeRateRevaluation);
            created.TotalGainLoss.ShouldBe(530m);
            created.EntryCount.ShouldBe(3);
            created.EntryNumber.ShouldNotBeNullOrWhiteSpace();

            var je = await JeRepo.GetAsync(created.Id, includeDetails: true);
            je.Status.ShouldBe(DocumentStatus.Posted);
            je.IsMultiCurrency.ShouldBeTrue();
            je.VoucherType.ShouldBe(JournalEntryVoucherType.ExchangeRateRevaluation);
            je.TotalDebit.ShouldBe(je.TotalCredit);
            // 2 lines per foreign account (3 * 2) + 1 net FX Gain/Loss offset line = 7 lines
            je.Lines.Count.ShouldBe(7);

            // Account-currency net delta on USD Bank is 0 (revaluation only adjusts company currency)
            je.Lines.Where(l => l.AccountId == f.UsdBankAccount.Id)
                .Sum(l => l.IsDebit ? l.AmountInAccountCurrency : -l.AmountInAccountCurrency)
                .ShouldBe(0m);
            je.Lines.Where(l => l.AccountId == f.UsdBankAccount.Id)
                .Sum(l => l.IsDebit ? l.Amount : -l.Amount)
                .ShouldBe(300m);

            // FX offset line carries default cost center
            var fxLine = je.Lines.Single(l => l.AccountId == f.FxGainLossAccount.Id);
            fxLine.IsDebit.ShouldBeFalse();
            fxLine.Amount.ShouldBe(530m);
            fxLine.CostCenterId.ShouldBe(f.CostCenter.Id);

            // ExchangeRateRevaluation aggregate persisted with JE linkage
            var errDocs = (await ErrRepo.GetQueryableAsync()).Where(e => e.CompanyId == f.Company.Id).ToList();
            errDocs.Count.ShouldBe(1);
            errDocs[0].RevaluationJournalEntryId.ShouldBe(created.Id);
            errDocs[0].TotalGainLoss.ShouldBe(530m);

            // Re-running on same date yields 0 eligible accounts (all already at 4.50)
            var afterEligible = await ErrService.GetEligibleAccountsAsync(f.Company.Id, "MYR", june30);
            afterEligible.ShouldBeEmpty();

            // GetListAsync returns accurate Status, EntryNumber, and signed TotalGainLoss
            var list = await ErrService.GetListAsync(f.Company.Id);
            list.Items.Count.ShouldBe(1);
            list.Items[0].Id.ShouldBe(created.Id);
            list.Items[0].Status.ShouldBe(DocumentStatus.Posted);
            list.Items[0].EntryNumber.ShouldBe(created.EntryNumber);
            list.Items[0].TotalGainLoss.ShouldBe(530m);
            list.Items[0].ReversalJournalEntryId.ShouldBeNull();
        });
    }

    [Fact]
    public async Task Revaluation_HonorsDraftMode_RateOverride_AndCreatesSeparateZeroBalanceJe()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("ERR2", submitErrJournals: false);
            var june1 = new DateTime(2026, 6, 1);
            var june10 = new DateTime(2026, 6, 10);
            var june30 = new DateTime(2026, 6, 30);

            // Normal open balance: 1,000 USD @ 4.20 = 4,200 MYR
            await PostForeignEntryAsync(f, june1, f.UsdBankAccount, 1000m, 4.20m, isDebit: true);

            // Zero-balance in foreign currency with residual base balance on Customer A:
            // +100 USD @ 4.20 = +420 MYR, then -100 USD @ 4.30 = -430 MYR -> 0 USD, -10 MYR (+10 gain to clear)
            await PostForeignEntryAsync(f, june1, f.UsdReceivableAccount, 100m, 4.20m, isDebit: true, "Customer", f.CustomerA.Id);
            await PostForeignEntryAsync(f, june10, f.UsdReceivableAccount, 100m, 4.30m, isDebit: false, "Customer", f.CustomerA.Id);

            var eligible = await ErrService.GetEligibleAccountsAsync(f.Company.Id, "MYR", june30);
            eligible.Count.ShouldBe(2);
            eligible.Single(e => e.AccountId == f.UsdReceivableAccount.Id).ZeroBalance.ShouldBeTrue();
            eligible.Single(e => e.AccountId == f.UsdReceivableAccount.Id).GainLoss.ShouldBe(10m);

            // Override USD Bank rate from 4.50 to 4.60 -> gain = 4,600 - 4,200 = +400
            var created = await ErrService.CreateRevaluationAsync(new CreateRevaluationDto
            {
                CompanyId = f.Company.Id,
                PostingDate = june30,
                RoundingLossAllowance = 0.05m,
                RateOverrides = new List<RevaluationRateOverrideDto>
                {
                    new() { AccountId = f.UsdBankAccount.Id, NewExchangeRate = 4.60m },
                },
            });

            // Both JEs stay Draft because SubmitErrJournals == false
            created.Status.ShouldBe(DocumentStatus.Draft);
            created.TotalGainLoss.ShouldBe(410m);
            created.ZeroBalanceJournalEntryId.ShouldNotBeNull();

            var revalJe = await JeRepo.GetAsync(created.Id, includeDetails: true);
            revalJe.Status.ShouldBe(DocumentStatus.Draft);
            revalJe.VoucherType.ShouldBe(JournalEntryVoucherType.ExchangeRateRevaluation);
            revalJe.Lines.Single(l => l.AccountId == f.FxGainLossAccount.Id).Amount.ShouldBe(400m);

            var zeroJe = await JeRepo.GetAsync(created.ZeroBalanceJournalEntryId!.Value, includeDetails: true);
            zeroJe.Status.ShouldBe(DocumentStatus.Draft);
            zeroJe.VoucherType.ShouldBe(JournalEntryVoucherType.ExchangeGainOrLoss);
            zeroJe.TotalDebit.ShouldBe(10m);
            zeroJe.TotalCredit.ShouldBe(10m);
            var arZeroLine = zeroJe.Lines.Single(l => l.AccountId == f.UsdReceivableAccount.Id);
            arZeroLine.Amount.ShouldBe(10m);
            arZeroLine.AmountInAccountCurrency.ShouldBe(0m);
            arZeroLine.PartyId.ShouldBe(f.CustomerA.Id);
            arZeroLine.IsDebit.ShouldBeTrue();

            // Draft revaluation cannot be reversed until posted
            var draftRevEx = await Should.ThrowAsync<BusinessException>(() => ErrService.CreateReversalAsync(created.Id));
            draftRevEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        });
    }

    [Fact]
    public async Task Reversal_CreatesDraftWithFidelity_BlocksDuplicates_AndLinksInList()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("ERR3", submitErrJournals: true);
            var june1 = new DateTime(2026, 6, 1);
            var june30 = new DateTime(2026, 6, 30);

            await PostForeignEntryAsync(f, june1, f.UsdBankAccount, 1000m, 4.20m, isDebit: true);

            var created = await ErrService.CreateRevaluationAsync(new CreateRevaluationDto
            {
                CompanyId = f.Company.Id,
                PostingDate = june30,
            });

            var reversalId = await ErrService.CreateReversalAsync(created.Id);
            var reversal = await JeRepo.GetAsync(reversalId, includeDetails: true);

            reversal.Status.ShouldBe(DocumentStatus.Draft);
            reversal.VoucherType.ShouldBe(JournalEntryVoucherType.Reversal);
            reversal.ReversalOfId.ShouldBe(created.Id);
            reversal.IsMultiCurrency.ShouldBeTrue();
            reversal.TotalDebit.ShouldBe(reversal.TotalCredit);
            reversal.EntryNumber.ShouldNotBeNullOrWhiteSpace();

            // Duplicate draft reversal must be rejected
            var dupDraftEx = await Should.ThrowAsync<BusinessException>(() => ErrService.CreateReversalAsync(created.Id));
            dupDraftEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateReversalDraft);

            // List surfaces the Draft reversal link and excludes the reversal itself as a top-level row
            var list = await ErrService.GetListAsync(f.Company.Id);
            list.Items.Count.ShouldBe(1);
            list.Items[0].ReversalJournalEntryId.ShouldBe(reversalId);
            list.Items[0].ReversalStatus.ShouldBe(DocumentStatus.Draft);

            // Post the reversal via JournalEntryAppService -> duplicate posted reversal is also blocked
            await JournalEntries.PostAsync(reversalId);
            var dupPostedEx = await Should.ThrowAsync<BusinessException>(() => ErrService.CreateReversalAsync(created.Id));
            dupPostedEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

            var listAfterPost = await ErrService.GetListAsync(f.Company.Id);
            listAfterPost.Items[0].ReversalStatus.ShouldBe(DocumentStatus.Posted);
        });
    }

    [Fact]
    public async Task Revaluation_BlocksFrozenPostingPeriod()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var june30 = new DateTime(2026, 6, 30);
            var f = await ProvisionAsync("ERR4", submitErrJournals: true, accountsFrozenTill: june30);

            await PostForeignEntryAsync(f, new DateTime(2026, 6, 1), f.UsdBankAccount, 1000m, 4.20m, isDebit: true);

            var ex = await Should.ThrowAsync<BusinessException>(() => ErrService.CreateRevaluationAsync(
                new CreateRevaluationDto
                {
                    CompanyId = f.Company.Id,
                    PostingDate = june30,
                }));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);
        });
    }
}
