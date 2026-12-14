using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 181):
/// - Reject group and foreign-company GL accounts in ProcessPaymentReconciliationAppService,
///   ShareTransferAppService (Create + Update), and BatchPaymentAppService.
/// - Reject cross-company reference documents in PaymentRequestAppService.CreateAsync.
/// - Resolve company default currency dynamically (instead of hardcoded "MYR") in
///   ExchangeRateRevaluationAppService.CreateRevaluationAsync.
/// </summary>
public class UpstreamBatch181ParityTests
{
    [Fact]
    public async Task ProcessPaymentReconciliationCreate_RejectsGroupAndForeignAccounts()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();
        var leafAccId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyA, "1200", "Receivables Group", AccountType.Asset) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "1201", "Foreign Debtors", AccountType.Asset);
        var leafAcc = new Account(leafAccId, companyA, "1202", "Debtors", AccountType.Asset);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);
        accountRepo.FindAsync(leafAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafAcc);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new ProcessPaymentReconciliationAppService(
            Substitute.For<IRepository<ProcessPaymentReconciliation, Guid>>(),
            Substitute.For<IBackgroundJobManager>())
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateProcessPaymentReconciliationDto
        {
            CompanyId = companyA,
            PartyType = "Customer",
            PartyId = Guid.NewGuid(),
            ReceivablePayableAccountId = groupAccId,
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateProcessPaymentReconciliationDto
        {
            CompanyId = companyA,
            PartyType = "Customer",
            PartyId = Guid.NewGuid(),
            ReceivablePayableAccountId = leafAccId,
            DefaultAdvanceAccountId = foreignAccId,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task ShareTransferCreateAndUpdate_RejectsGroupAndForeignAccounts()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();
        var leafAccId = Guid.NewGuid();
        var transferId = Guid.NewGuid();
        var shareTypeId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyA, "3000", "Equity Group", AccountType.Equity) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "1100", "Foreign Bank", AccountType.Asset);
        var leafAcc = new Account(leafAccId, companyA, "3100", "Share Capital", AccountType.Equity);
        var draftTransfer = new ShareTransfer(
            transferId, companyA, ShareTransferType.Issue, new DateTime(2026, 6, 15),
            shareTypeId, 1, 100, 10m);

        var transferRepo = Substitute.For<IRepository<ShareTransfer, Guid>>();
        transferRepo.GetAsync(transferId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(draftTransfer);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);
        accountRepo.FindAsync(leafAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafAcc);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new ShareTransferAppService(
            transferRepo,
            Substitute.For<IRepository<Company, Guid>>(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exCreateGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateShareTransferDto
        {
            CompanyId = companyA,
            TransferType = ShareTransferType.Issue,
            Date = new DateTime(2026, 6, 15),
            ShareTypeId = shareTypeId,
            FromNo = 1,
            ToNo = 100,
            Rate = 10m,
            EquityOrLiabilityAccountId = groupAccId,
        }));
        exCreateGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exUpdateForeign = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(transferId, new CreateUpdateShareTransferDto
        {
            CompanyId = companyA,
            TransferType = ShareTransferType.Issue,
            Date = new DateTime(2026, 6, 15),
            ShareTypeId = shareTypeId,
            FromNo = 1,
            ToNo = 100,
            Rate = 10m,
            EquityOrLiabilityAccountId = leafAccId,
            AssetAccountId = foreignAccId,
        }));
        exUpdateForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task BatchPaymentCreate_RejectsGroupAndForeignAccounts()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();
        var leafAccId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyA, "1100", "Bank Group", AccountType.Asset) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "2100", "Foreign Creditors", AccountType.Liability);
        var leafAcc = new Account(leafAccId, companyA, "1101", "Maybank", AccountType.Asset);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);
        accountRepo.FindAsync(leafAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafAcc);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new BatchPaymentAppService(
            null!,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateBatchPaymentAsync(new CreateBatchPaymentDto
        {
            CompanyId = companyA,
            PaidFromAccountId = groupAccId,
            PaidToAccountId = leafAccId,
            Items = [new BatchPaymentItemDto { InvoiceId = Guid.NewGuid(), PartyId = Guid.NewGuid(), Amount = 100m }],
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateBatchPaymentAsync(new CreateBatchPaymentDto
        {
            CompanyId = companyA,
            PaidFromAccountId = leafAccId,
            PaidToAccountId = foreignAccId,
            Items = [new BatchPaymentItemDto { InvoiceId = Guid.NewGuid(), PartyId = Guid.NewGuid(), Amount = 100m }],
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task PaymentRequestCreate_RejectsForeignCompanyReferenceDocument()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var foreignInvoice = new SalesInvoice(invoiceId, companyB, Guid.NewGuid(), "SI-B-001", new DateTime(2026, 6, 15));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(invoiceId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignInvoice);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);

        var service = new PaymentRequestAppService(Substitute.For<IRepository<PaymentRequest, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePaymentRequestDto
        {
            CompanyId = companyA,
            ReferenceDoctype = "SalesInvoice",
            ReferenceId = invoiceId,
            PartyId = Guid.NewGuid(),
            PartyType = "Customer",
            GrandTotal = 100m,
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task ExchangeRateRevaluationCreate_ResolvesCompanyCurrencyInsteadOfHardcodedMyr()
    {
        var companyId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 30);

        // Company uses USD; its USD account must NOT be treated as foreign currency
        var company = new Company(companyId, "US Subsidiary") { CurrencyCode = "USD" };
        var usdBankAccount = new Account(Guid.NewGuid(), companyId, "1100", "USD Bank", AccountType.Asset)
        {
            Currency = "USD",
            IsGroup = false,
        };

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { usdBankAccount }.AsQueryable());

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var domainService = new ExchangeRateRevaluationService(
            accountRepo,
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntryLine, Guid>>(),
            null!);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Company, Guid>>().Returns(companyRepo);

        var service = new ExchangeRateRevaluationAppService(
            domainService,
            Substitute.For<IRepository<JournalEntry, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        // If "MYR" were still hardcoded, GetEligibleAccountsAsync would treat USD account as foreign
        // and attempt to query balances/exchange rates (null exchange service would throw).
        var result = await service.CreateRevaluationAsync(new CreateRevaluationDto
        {
            CompanyId = companyId,
            PostingDate = postingDate,
        });

        result.EntryCount.ShouldBe(0);
        result.TotalGainLoss.ShouldBe(0m);
    }
}
