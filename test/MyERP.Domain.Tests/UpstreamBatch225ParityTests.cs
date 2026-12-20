using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Settings;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch225ParityTests
{
    [Fact]
    public async Task BankInternalTransferService_RequiresMatchingCurrencyAndEnforcesStrictDateWindow()
    {
        var companyId = Guid.NewGuid();
        var sourceBankId = Guid.NewGuid();
        var targetBankId = Guid.NewGuid();
        var sourceTxId = Guid.NewGuid();

        var sourceTx = new BankTransaction(
            sourceTxId, companyId, sourceBankId,
            new DateTime(2026, 6, 10, 14, 0, 0), "Wire Out", -1000m)
        {
            Withdrawal = 1000m,
            CurrencyCode = "MYR",
        };

        var wrongCurrencyMirror = new BankTransaction(
            Guid.NewGuid(), companyId, targetBankId,
            new DateTime(2026, 6, 11, 9, 0, 0), "USD Wire In", 1000m)
        {
            Deposit = 1000m,
            CurrencyCode = "USD",
        };

        var outOfWindowMidnightMirror = new BankTransaction(
            Guid.NewGuid(), companyId, targetBankId,
            new DateTime(2026, 6, 14, 0, 0, 0), "Day+4 Midnight Wire In", 1000m)
        {
            Deposit = 1000m,
            CurrencyCode = "MYR",
        };

        var repo = Substitute.For<IRepository<BankTransaction, Guid>>();
        repo.GetQueryableAsync().Returns(
            new[] { sourceTx, wrongCurrencyMirror, outOfWindowMidnightMirror }.AsQueryable());

        var service = new BankInternalTransferService(repo);

        // Neither cross-currency nor day+(transferMatchDays+1) midnight should match
        var noMatch = await service.SearchForMirrorTransactionAsync(sourceTxId, transferMatchDays: 3);
        noMatch.ShouldBeNull();

        // Adding a valid same-currency mirror within ±3 days succeeds uniquely
        var validMirror = new BankTransaction(
            Guid.NewGuid(), companyId, targetBankId,
            new DateTime(2026, 6, 13, 23, 59, 0), "Valid Wire In", 1000m)
        {
            Deposit = 1000m,
            CurrencyCode = "myr",
        };
        repo.GetQueryableAsync().Returns(
            new[] { sourceTx, wrongCurrencyMirror, outOfWindowMidnightMirror, validMirror }.AsQueryable());

        var match = await service.SearchForMirrorTransactionAsync(sourceTxId, transferMatchDays: 3);
        match.ShouldNotBeNull();
        match.TransactionId.ShouldBe(validMirror.Id);
    }

    [Fact]
    public async Task CommonPartyAccountingService_SkipsClosedFiscalYearAndMatchesTimestampedPostingDate()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var arAccountId = Guid.NewGuid();
        var apAccountId = Guid.NewGuid();

        var company = new Company(companyId, "Test Co")
        {
            CurrencyCode = "MYR",
            DefaultPayableAccountId = apAccountId,
        };
        var supplier = new Supplier(supplierId, companyId, "Common Supplier")
        {
            DefaultPayableAccountId = apAccountId,
        };
        var link = new PartyLink(Guid.NewGuid(), "Supplier", supplierId, "Customer", customerId);

        var closedFy = new FiscalYear(
            Guid.NewGuid(), companyId, "FY2026-Closed",
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))
        {
            IsClosed = true,
        };

        var settingProvider = Substitute.For<ISettingProvider>();
        settingProvider.GetOrNullAsync(MyERPSettings.Accounts.EnableCommonPartyAccounting).Returns("true");

        var partyLinkRepo = Substitute.For<IRepository<PartyLink, Guid>>();
        partyLinkRepo.GetQueryableAsync().Returns(new[] { link }.AsQueryable());

        var journalRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { closedFy }.AsQueryable());

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId).Returns(supplier);

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId).Returns(company);

        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IRepository<AccountsSettings, Guid>>().Returns((IRepository<AccountsSettings, Guid>?)null);

        var pleService = new PaymentLedgerService(pleRepo) { LazyServiceProvider = lazy };
        var service = new CommonPartyAccountingService(
            settingProvider, partyLinkRepo, journalRepo, fyRepo,
            customerRepo, supplierRepo, companyRepo, pleService)
        {
            LazyServiceProvider = lazy,
        };

        var ctx = new CommonPartyReconciliationContext
        {
            CompanyId = companyId,
            PostingDate = new DateTime(2026, 12, 31, 16, 45, 0),
            DocumentType = "SalesInvoice",
            DocumentId = Guid.NewGuid(),
            DocumentNumber = "SINV-2026-001",
            PartyType = "Customer",
            PartyId = customerId,
            PartyAccountId = arAccountId,
            OutstandingAmount = 500m,
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
        };

        // Closed FY must be skipped
        var closedResult = await service.ReconcileAsync(ctx);
        closedResult.ShouldBeNull();
        await journalRepo.DidNotReceiveWithAnyArgs().InsertAsync(default!, default, default);

        // Open FY covering year-end date matches even when PostingDate has a non-midnight timestamp
        var openFy = new FiscalYear(
            Guid.NewGuid(), companyId, "FY2026-Open",
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        fyRepo.GetQueryableAsync().Returns(new[] { closedFy, openFy }.AsQueryable());

        var openResult = await service.ReconcileAsync(ctx);
        openResult.ShouldNotBeNull();
        openResult.JournalEntry.FiscalYearId.ShouldBe(openFy.Id);
        openResult.ReconciledAmount.ShouldBe(500m);
        await journalRepo.Received(1).InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>());
    }

    [Fact]
    public async Task TrialBalanceValidationService_IncludesTimestampedToDateJesAndFlagsOffsettingUnbalancedJes()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var debitAcct = Guid.NewGuid();
        var creditAcct = Guid.NewGuid();

        // JE 1: posted at 16:30 on toDate with +50 debit imbalance
        var je1 = new JournalEntry(Guid.NewGuid(), companyId, fyId, new DateTime(2026, 12, 31, 16, 30, 0))
        {
            EntryNumber = "JE-001",
        };
        je1.AddLine(debitAcct, 100m, isDebit: true);
        je1.AddLine(creditAcct, 100m, isDebit: false);
        je1.Post();
        je1.Lines.First(l => l.IsDebit).Amount = 150m; // +50 imbalance

        // JE 2: posted on 2026-12-30 with -50 credit imbalance (cancels JE 1 in aggregate)
        var je2 = new JournalEntry(Guid.NewGuid(), companyId, fyId, new DateTime(2026, 12, 30, 10, 0, 0))
        {
            EntryNumber = "JE-002",
        };
        je2.AddLine(debitAcct, 100m, isDebit: true);
        je2.AddLine(creditAcct, 100m, isDebit: false);
        je2.Post();
        je2.Lines.First(l => !l.IsDebit).Amount = 150m; // -50 imbalance

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(new[] { je1, je2 }.AsQueryable());
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();

        var service = new TrialBalanceValidationService(jeRepo, fyRepo);
        var result = await service.ValidateAsync(
            companyId,
            new DateTime(2026, 1, 1),
            new DateTime(2026, 12, 31));

        // Timestamped JE on toDate must be included
        result.TotalJournalEntries.ShouldBe(2);
        // Aggregate debits == credits (250 == 250), but per-voucher imbalances exist => IsBalanced MUST be false
        result.Difference.ShouldBe(0m);
        result.UnbalancedEntries.Count.ShouldBe(2);
        result.IsBalanced.ShouldBeFalse();
    }

    [Fact]
    public async Task PartyMergeValidationService_DetectsCurrencyMismatchAcrossMultiCurrencyEntries()
    {
        var companyId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var oldPartyId = Guid.NewGuid();
        var newPartyId = Guid.NewGuid();

        var company = new Company(companyId, "Acme Sdn Bhd");

        // Old party has MYR first, then USD; new party has only MYR
        var ples = new List<PaymentLedgerEntry>
        {
            new(Guid.NewGuid(), companyId, new DateTime(2026, 1, 10), accountId, "Customer", oldPartyId,
                "SalesInvoice", Guid.NewGuid(), "SalesInvoice", Guid.NewGuid(), 100m, 100m, "MYR"),
            new(Guid.NewGuid(), companyId, new DateTime(2026, 2, 10), accountId, "Customer", oldPartyId,
                "SalesInvoice", Guid.NewGuid(), "SalesInvoice", Guid.NewGuid(), 450m, 100m, "USD"),
            new(Guid.NewGuid(), companyId, new DateTime(2026, 1, 15), accountId, "Customer", newPartyId,
                "SalesInvoice", Guid.NewGuid(), "SalesInvoice", Guid.NewGuid(), 200m, 200m, "MYR"),
        };

        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.GetQueryableAsync().Returns(ples.AsQueryable());

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetListAsync().Returns(new List<Company> { company });

        var service = new PartyMergeValidationService(pleRepo, companyRepo);

        var ex = await Should.ThrowAsync<BusinessException>(() =>
            service.ValidatePartyCurrencyBeforeMergingAsync("Customer", oldPartyId, newPartyId, "Old Cust", "New Cust"));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("different currencies");

        // Once new party also has USD (same currency set {MYR, USD}), merge validation passes
        ples.Add(new PaymentLedgerEntry(
            Guid.NewGuid(), companyId, new DateTime(2026, 3, 1), accountId, "Customer", newPartyId,
            "SalesInvoice", Guid.NewGuid(), "SalesInvoice", Guid.NewGuid(), 450m, 100m, "usd"));
        pleRepo.GetQueryableAsync().Returns(ples.AsQueryable());

        await service.ValidatePartyCurrencyBeforeMergingAsync("Customer", oldPartyId, newPartyId, "Old Cust", "New Cust");
    }
}
