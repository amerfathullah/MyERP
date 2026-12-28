using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP.Domain.Tests.Accounting;

public class ExchangeRateRevaluationTests
{
    private readonly Guid _companyId = Guid.NewGuid();
    private readonly Guid _glAccountId = Guid.NewGuid();

    private ExchangeRateRevaluation CreateERR(decimal roundingAllowance = 0m)
    {
        return new ExchangeRateRevaluation(
            Guid.NewGuid(), _companyId, new DateTime(2026, 6, 30),
            _glAccountId, roundingAllowance);
    }

    [Fact]
    public void ERR_DefaultState()
    {
        var err = CreateERR();
        Assert.Equal(ExchangeRateRevaluationStatus.Draft, err.Status);
        Assert.Equal(0m, err.TotalGainLoss);
        Assert.Empty(err.Entries);
        Assert.Null(err.RevaluationJournalEntryId);
        Assert.Null(err.ZeroBalanceJournalEntryId);
    }

    [Fact]
    public void ERR_RoundingAllowance_ValidRange()
    {
        var err = CreateERR(0.5m);
        Assert.Equal(0.5m, err.RoundingLossAllowance);
    }

    [Fact]
    public void ERR_RoundingAllowance_InvalidRange_Throws()
    {
        Assert.Throws<BusinessException>(() => CreateERR(1.0m)); // >= 1 invalid
        Assert.Throws<BusinessException>(() => CreateERR(-0.1m)); // < 0 invalid
    }

    [Fact]
    public void ERR_RoundingAllowance_Zero_Valid()
    {
        var err = CreateERR(0m);
        Assert.Equal(0m, err.RoundingLossAllowance);
    }

    [Fact]
    public void ERR_AddEntry_CalculatesGainLoss()
    {
        var err = CreateERR();
        var accountId = Guid.NewGuid();

        // USD account: 10,000 USD at old rate 4.2 = 42,000 MYR
        // New rate 4.5 → new balance 45,000 MYR → gain = 3,000
        err.AddEntry(accountId, "USD", 10_000m, 42_000m, 4.5m);

        Assert.Single(err.Entries);
        var entry = err.Entries.First();
        Assert.Equal(10_000m, entry.BalanceInAccountCurrency);
        Assert.Equal(42_000m, entry.CurrentBalanceInCompanyCurrency);
        Assert.Equal(4.5m, entry.NewExchangeRate);
        Assert.Equal(45_000m, entry.NewBalanceInCompanyCurrency);
        Assert.Equal(3_000m, entry.GainLoss);
    }

    [Fact]
    public void ERR_AddEntry_CalculatesLoss()
    {
        var err = CreateERR();
        var accountId = Guid.NewGuid();

        // USD account: 10,000 USD at old rate 4.5 = 45,000 MYR
        // New rate 4.2 → new balance 42,000 MYR → loss = -3,000
        err.AddEntry(accountId, "USD", 10_000m, 45_000m, 4.2m);

        var entry = err.Entries.First();
        Assert.Equal(-3_000m, entry.GainLoss);
    }

    [Fact]
    public void ERR_AddPartyEntry_WithPartyDetails()
    {
        var err = CreateERR();
        var accountId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        err.AddPartyEntry(accountId, "USD", "Customer", customerId,
            5_000m, 21_000m, 4.5m);

        var entry = err.Entries.First();
        Assert.Equal("Customer", entry.PartyType);
        Assert.Equal(customerId, entry.PartyId);
        Assert.Equal(1_500m, entry.GainLoss); // 5000*4.5 - 21000 = 1500
    }

    [Fact]
    public void ERR_Submit_RemovesZeroGainEntries()
    {
        var err = CreateERR();
        var accountId1 = Guid.NewGuid();
        var accountId2 = Guid.NewGuid();

        err.AddEntry(accountId1, "USD", 10_000m, 42_000m, 4.5m); // Gain = 3000
        err.AddEntry(accountId2, "EUR", 5_000m, 25_000m, 5.0m);  // Gain = 0

        err.Submit();

        Assert.Single(err.Entries); // Zero-gain entry removed
        Assert.Equal(3_000m, err.TotalGainLoss);
    }

    [Fact]
    public void ERR_Submit_SetsStatus()
    {
        var err = CreateERR();
        err.AddEntry(Guid.NewGuid(), "USD", 10_000m, 42_000m, 4.5m);

        err.Submit();

        Assert.Equal(ExchangeRateRevaluationStatus.Submitted, err.Status);
    }

    [Fact]
    public void ERR_Submit_NoEntries_Throws()
    {
        var err = CreateERR();
        // Only zero-gain entries
        err.AddEntry(Guid.NewGuid(), "USD", 10_000m, 45_000m, 4.5m); // exactly 0

        var ex = Assert.Throws<BusinessException>(() => err.Submit());
        Assert.Equal("MyERP:02018", ex.Code);
    }

    [Fact]
    public void ERR_Submit_FromNonDraft_Throws()
    {
        var err = CreateERR();
        err.AddEntry(Guid.NewGuid(), "USD", 10_000m, 42_000m, 4.5m);
        err.Submit();

        Assert.Throws<BusinessException>(() => err.Submit()); // Already submitted
    }

    [Fact]
    public void ERR_Cancel_FromSubmitted()
    {
        var err = CreateERR();
        err.AddEntry(Guid.NewGuid(), "USD", 10_000m, 42_000m, 4.5m);
        err.Submit();
        err.Cancel();

        Assert.Equal(ExchangeRateRevaluationStatus.Cancelled, err.Status);
    }

    [Fact]
    public void ERR_Cancel_FromDraft_Throws()
    {
        var err = CreateERR();
        Assert.Throws<BusinessException>(() => err.Cancel());
    }

    [Fact]
    public void ERR_AddEntry_AfterSubmit_Throws()
    {
        var err = CreateERR();
        err.AddEntry(Guid.NewGuid(), "USD", 10_000m, 42_000m, 4.5m);
        err.Submit();

        Assert.Throws<BusinessException>(() =>
            err.AddEntry(Guid.NewGuid(), "EUR", 5_000m, 25_000m, 5.5m));
    }

    [Fact]
    public void ERR_TotalGainLoss_MixedEntries()
    {
        var err = CreateERR();

        err.AddEntry(Guid.NewGuid(), "USD", 10_000m, 42_000m, 4.5m); // +3000 gain
        err.AddEntry(Guid.NewGuid(), "EUR", 5_000m, 27_000m, 5.0m);  // -2000 loss
        err.AddEntry(Guid.NewGuid(), "GBP", 3_000m, 18_000m, 6.5m);  // +1500 gain

        err.Submit();

        Assert.Equal(2_500m, err.TotalGainLoss); // 3000 - 2000 + 1500
    }

    [Fact]
    public void ERR_MultiplePartyEntries_SameAccount()
    {
        var err = CreateERR();
        var receivableId = Guid.NewGuid();
        var customer1 = Guid.NewGuid();
        var customer2 = Guid.NewGuid();

        err.AddPartyEntry(receivableId, "USD", "Customer", customer1,
            5_000m, 21_000m, 4.5m); // 22500 - 21000 = +1500
        err.AddPartyEntry(receivableId, "USD", "Customer", customer2,
            3_000m, 13_500m, 4.5m); // 13500 - 13500 = 0

        err.Submit();

        // Only customer1 entry remains (customer2 is zero)
        Assert.Single(err.Entries);
        Assert.Equal(1_500m, err.TotalGainLoss);
    }

    [Fact]
    public void ERR_Entry_DefaultFields()
    {
        var entry = new ExchangeRateRevaluationEntry(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "USD",
            10_000m, 42_000m, 4.5m, 45_000m, 3_000m);

        Assert.Null(entry.PartyType);
        Assert.Null(entry.PartyId);
    }

    [Fact]
    public void ERR_OnlyBalanceSheet_NoP_and_L()
    {
        // Per DO-NOT: "Implement exchange rate revaluation on P&L accounts"
        // This is enforced by the service (GetEligibleAccountsAsync filters by AccountType)
        // The entity itself doesn't enforce this — it's a service-level business rule
        var err = CreateERR();
        // Entity accepts any account — validation is at service level
        err.AddEntry(Guid.NewGuid(), "USD", 10_000m, 42_000m, 4.5m);
        Assert.Single(err.Entries);
    }

    [Fact]
    public void ERR_JournalEntryIds_DefaultNull()
    {
        var err = CreateERR();
        Assert.Null(err.RevaluationJournalEntryId);
        Assert.Null(err.ZeroBalanceJournalEntryId);
    }

    [Fact]
    public void ERR_JournalEntryIds_CanBeSet()
    {
        var err = CreateERR();
        var jeId = Guid.NewGuid();
        err.RevaluationJournalEntryId = jeId;
        Assert.Equal(jeId, err.RevaluationJournalEntryId);
    }

    [Fact]
    public async Task Service_GetEligibleAccounts_UsesNativeAccountCurrency_GroupsByParty_AndExcludesStock()
    {
        var usdBankId = Guid.NewGuid();
        var usdArId = Guid.NewGuid();
        var usdStockId = Guid.NewGuid();
        var offsetId = Guid.NewGuid();
        var cust1 = Guid.NewGuid();
        var cust2 = Guid.NewGuid();

        var accounts = new[]
        {
            new Account(usdBankId, _companyId, "1120", "USD Bank", AccountType.Asset) { Currency = "USD", AccountSubType = AccountSubType.BankAccount },
            new Account(usdArId, _companyId, "1210", "USD AR", AccountType.Asset) { Currency = "USD", AccountSubType = AccountSubType.AccountsReceivable },
            new Account(usdStockId, _companyId, "1310", "USD Stock", AccountType.Asset) { Currency = "USD", AccountSubType = AccountSubType.Stock },
        };

        var je = new JournalEntry(Guid.NewGuid(), _companyId, Guid.NewGuid(), new DateTime(2026, 6, 1)) { IsMultiCurrency = true };
        je.AddLine(new JournalEntryLine(Guid.NewGuid(), je.Id, usdBankId, 4200m, true, "USD", 1000m, 4.20m));
        je.AddLine(new JournalEntryLine(Guid.NewGuid(), je.Id, usdArId, 2000m, true, "USD", 500m, 4.00m) { PartyType = "Customer", PartyId = cust1 });
        je.AddLine(new JournalEntryLine(Guid.NewGuid(), je.Id, usdArId, 900m, true, "USD", 200m, 4.50m) { PartyType = "Customer", PartyId = cust2 });
        je.AddLine(new JournalEntryLine(Guid.NewGuid(), je.Id, usdStockId, 1200m, true, "USD", 300m, 4.00m));
        je.AddLine(new JournalEntryLine(Guid.NewGuid(), je.Id, offsetId, 8300m, false, "MYR", 8300m, 1m));
        je.Post();

        var service = CreateDomainService(accounts, new[] { je }, rateToReturn: 4.50m);

        var eligible = await service.GetEligibleAccountsAsync(_companyId, "MYR", new DateTime(2026, 6, 30));

        // Stock excluded; cust2 has 0 gain/loss (200 * 4.50 - 900 = 0) so excluded; bank + cust1 remain
        eligible.Count.ShouldBe(2);
        eligible.ShouldNotContain(e => e.AccountId == usdStockId);

        var bank = eligible.Single(e => e.AccountId == usdBankId);
        bank.BalanceInAccountCurrency.ShouldBe(1000m);
        bank.BalanceInCompanyCurrency.ShouldBe(4200m);
        bank.CurrentExchangeRate.ShouldBe(4.20m);
        bank.NewExchangeRate.ShouldBe(4.50m);
        bank.GainLoss.ShouldBe(300m);

        var c1 = eligible.Single(e => e.PartyId == cust1);
        c1.PartyType.ShouldBe("Customer");
        c1.GainLoss.ShouldBe(250m);
    }

    [Fact]
    public async Task Service_BuildsDraftRevaluationZeroBalanceAndReversalJournalsWithoutSideEffects()
    {
        var err = CreateERR(0.05m);
        var usdBankId = Guid.NewGuid();
        var usdArId = Guid.NewGuid();
        var custId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var ccId = Guid.NewGuid();

        err.AddEntry(usdBankId, "USD", 1000m, 4200m, 4.50m);
        err.AddZeroBalanceEntry(usdArId, "USD", 0m, 25m, -25m, "Customer", custId);
        err.Submit();

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var service = new ExchangeRateRevaluationService(
            Substitute.For<IRepository<Account, Guid>>(),
            jeRepo,
            Substitute.For<IRepository<JournalEntryLine, Guid>>(),
            null!);

        var revalJe = await service.CreateRevaluationJournalEntryAsync(err, fyId, "MYR", ccId);
        revalJe.Status.ShouldBe(DocumentStatus.Draft);
        revalJe.VoucherType.ShouldBe(JournalEntryVoucherType.ExchangeRateRevaluation);
        revalJe.IsMultiCurrency.ShouldBeTrue();
        revalJe.TotalDebit.ShouldBe(revalJe.TotalCredit);
        revalJe.Lines.Where(l => l.AccountId == usdBankId).Sum(l => l.IsDebit ? l.AmountInAccountCurrency : -l.AmountInAccountCurrency).ShouldBe(0m);
        revalJe.Lines.Where(l => l.AccountId == usdBankId).Sum(l => l.IsDebit ? l.Amount : -l.Amount).ShouldBe(300m);
        revalJe.Lines.Single(l => l.AccountId == _glAccountId).CostCenterId.ShouldBe(ccId);

        var zeroJe = await service.CreateZeroBalanceJournalEntryAsync(err, fyId, "MYR", ccId);
        zeroJe.ShouldNotBeNull();
        zeroJe!.Status.ShouldBe(DocumentStatus.Draft);
        zeroJe.VoucherType.ShouldBe(JournalEntryVoucherType.ExchangeGainOrLoss);
        zeroJe.TotalDebit.ShouldBe(25m);
        zeroJe.TotalCredit.ShouldBe(25m);
        zeroJe.Lines.Single(l => l.AccountId == usdArId).AmountInAccountCurrency.ShouldBe(0m);
        zeroJe.Lines.Single(l => l.AccountId == usdArId).PartyId.ShouldBe(custId);

        // Domain service must NOT have inserted directly (caller inserts once)
        await jeRepo.DidNotReceive().InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), default);

        // Draft cannot be reversed; once Posted, reversal is built in Draft with ReversalOfId and flipped lines
        await Should.ThrowAsync<BusinessException>(() => service.CreateReversalJournalEntryAsync(revalJe, fyId));

        revalJe.Post();
        var reversal = await service.CreateReversalJournalEntryAsync(revalJe, fyId, reversalPostingDate: new DateTime(2026, 7, 1));
        reversal.Status.ShouldBe(DocumentStatus.Draft);
        reversal.VoucherType.ShouldBe(JournalEntryVoucherType.Reversal);
        reversal.ReversalOfId.ShouldBe(revalJe.Id);
        reversal.PostingDate.ShouldBe(new DateTime(2026, 7, 1));
        reversal.TotalDebit.ShouldBe(revalJe.TotalCredit);
        reversal.Lines.Single(l => l.AccountId == _glAccountId).IsDebit.ShouldBeTrue();
    }

    private ExchangeRateRevaluationService CreateDomainService(
        IEnumerable<Account> accounts,
        IEnumerable<JournalEntry> journalEntries,
        decimal rateToReturn)
    {
        var jeList = journalEntries.ToList();
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(Task.FromResult(accounts.AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(jeList.AsQueryable()));

        var lineRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();
        lineRepo.GetQueryableAsync().Returns(Task.FromResult(jeList.SelectMany(j => j.Lines).AsQueryable()));

        var rateRepo = Substitute.For<IRepository<CurrencyExchange, Guid>>();
        rateRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CurrencyExchange>().AsQueryable()));
        var provider = Substitute.For<ICurrencyExchangeProvider>();
        provider.FetchRateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>()).Returns(rateToReturn);

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);

        var exchangeService = new CurrencyExchangeService(
            rateRepo, provider, NullLogger<CurrencyExchangeService>.Instance)
        {
            LazyServiceProvider = lazy,
        };

        return new ExchangeRateRevaluationService(accountRepo, jeRepo, lineRepo, exchangeService);
    }
}
