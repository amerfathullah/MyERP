using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP.Accounting;

/// <summary>
/// Regression tests for Payment Reconciliation, Payment Ledger Entry invariants,
/// ProcessPaymentReconciliationJob, and UnreconcilePaymentAppService.
/// </summary>
public class PaymentReconciliationParityTests
{
    [Fact]
    public async Task Reconcile_ShrinksSelfPle_NoDoubleCounting_NoInfiniteLoop_AndUnreconcileRestoresSelfPle()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var arId = Guid.NewGuid();
        var peId = Guid.NewGuid();
        var si1Id = Guid.NewGuid();
        var si2Id = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        var arAcc = new Account(arId, companyId, "1200", "Debtors", AccountType.Asset) { AccountSubType = AccountSubType.AccountsReceivable, Currency = "MYR" };
        var company = new Company(companyId, "Recon Co") { CurrencyCode = "MYR" };
        var pe = new PaymentEntry(peId, companyId, PaymentType.Receive, postingDate, 1000m, arId, Guid.NewGuid())
        {
            PartyType = "Customer",
            PartyId = customerId,
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
            PaymentNumber = "PE-001",
        };
        var si1 = new SalesInvoice(si1Id, companyId, customerId, "SI-001", postingDate);
        si1.AddItem(Guid.NewGuid(), "Item", 1m, 600m, 0m);
        var si2 = new SalesInvoice(si2Id, companyId, customerId, "SI-002", postingDate);
        si2.AddItem(Guid.NewGuid(), "Item", 1m, 500m, 0m);

        var ples = new List<PaymentLedgerEntry>
        {
            new(Guid.NewGuid(), companyId, postingDate, arId, "Customer", customerId,
                "SalesInvoice", si1Id, "SalesInvoice", si1Id, 600m, 600m, "MYR"),
            new(Guid.NewGuid(), companyId, postingDate, arId, "Customer", customerId,
                "SalesInvoice", si2Id, "SalesInvoice", si2Id, 500m, 500m, "MYR"),
            new(Guid.NewGuid(), companyId, postingDate, arId, "Customer", customerId,
                "PaymentEntry", peId, "PaymentEntry", peId, -1000m, -1000m, "MYR"),
        };

        var pleRepo = CreateInMemoryPleRepo(ples);
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(arId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(arAcc);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(si1Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(si1);
        siRepo.GetAsync(si2Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(si2);

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.FindAsync(peId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pe);
        peRepo.GetAsync(peId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pe);
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(_ => Task.FromResult(new List<PaymentEntry> { pe }.AsQueryable()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var pleService = new PaymentLedgerService(pleRepo, accountRepo);
        var engine = new PaymentReconciliationEngine(
            pleService, pleRepo, siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            peRepo,
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            companyRepo, accountRepo);

        // Initial party balance = 600 + 500 - 1000 = +100
        ples.Where(p => !p.Delinked).Sum(p => p.AmountInAccountCurrency).ShouldBe(100m);

        // Step 1: Reconcile 600 against SI-1
        var res1 = await engine.ReconcileAndApplyAsync(companyId, "Customer", customerId, arId, "MYR",
            new[]
            {
                new ReconciliationAllocation
                {
                    PaymentVoucherType = "PaymentEntry",
                    PaymentVoucherId = peId,
                    InvoiceVoucherType = "SalesInvoice",
                    InvoiceVoucherId = si1Id,
                    AllocatedAmount = 600m,
                }
            });
        res1.ReconciledCount.ShouldBe(1);
        (await pleService.GetOutstandingAsync("SalesInvoice", si1Id, arId)).ShouldBe(0m);

        // Party balance must remain +100 (no double counting!)
        ples.Where(p => !p.Delinked).Sum(p => p.AmountInAccountCurrency).ShouldBe(100m);

        // Remaining unallocated payment must be 400 (not 1000!)
        var remainingPayments = await engine.GetUnreconciledPaymentsAsync("Customer", customerId, arId);
        remainingPayments.Count.ShouldBe(1);
        remainingPayments[0].UnallocatedAmount.ShouldBe(400m);

        // Step 2: Trying to over-allocate 500 from remaining 400 must be blocked
        var overRes = await engine.ReconcileBatchAsync(companyId, "Customer", customerId, arId, "MYR",
            new[]
            {
                new ReconciliationAllocation
                {
                    PaymentVoucherType = "PaymentEntry",
                    PaymentVoucherId = peId,
                    InvoiceVoucherType = "SalesInvoice",
                    InvoiceVoucherId = si2Id,
                    AllocatedAmount = 500m,
                }
            });
        overRes.ReconciledCount.ShouldBe(0);
        overRes.HasErrors.ShouldBeTrue();

        // Step 3: Reconcile exact remaining 400 against SI-2 -> unallocated becomes 0 (terminates loop)
        var res2 = await engine.ReconcileAndApplyAsync(companyId, "Customer", customerId, arId, "MYR",
            new[]
            {
                new ReconciliationAllocation
                {
                    PaymentVoucherType = "PaymentEntry",
                    PaymentVoucherId = peId,
                    InvoiceVoucherType = "SalesInvoice",
                    InvoiceVoucherId = si2Id,
                    AllocatedAmount = 400m,
                }
            });
        res2.ReconciledCount.ShouldBe(1);
        (await pleService.GetOutstandingAsync("SalesInvoice", si2Id, arId)).ShouldBe(100m);
        ples.Where(p => !p.Delinked).Sum(p => p.AmountInAccountCurrency).ShouldBe(100m);
        (await engine.GetUnreconciledPaymentsAsync("Customer", customerId, arId)).ShouldBeEmpty();

        // Step 4: Unreconcile SI-1 (600) -> restores self-PLE of -600 and preserves party total +100
        var unlinked = await engine.UnreconcileAsync("PaymentEntry", peId, "SalesInvoice", si1Id);
        unlinked.ShouldBe(600m);
        (await pleService.GetOutstandingAsync("SalesInvoice", si1Id, arId)).ShouldBe(600m);
        ples.Where(p => !p.Delinked).Sum(p => p.AmountInAccountCurrency).ShouldBe(100m);
        var restoredPayments = await engine.GetUnreconciledPaymentsAsync("Customer", customerId, arId);
        restoredPayments.Count.ShouldBe(1);
        restoredPayments[0].UnallocatedAmount.ShouldBe(600m);
    }

    [Fact]
    public async Task Reconcile_MultiCurrency_PostsBaseCurrencyPleAtPaymentRate_AndUpdatesPaymentScheduleFifo()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var arUsdId = Guid.NewGuid();
        var fxGainAccId = Guid.NewGuid();
        var peId = Guid.NewGuid();
        var siId = Guid.NewGuid();
        var siDate = new DateTime(2026, 5, 10, 0, 0, 0, DateTimeKind.Utc);
        var peDate = new DateTime(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc);

        var arUsd = new Account(arUsdId, companyId, "1201", "Debtors USD", AccountType.Asset) { AccountSubType = AccountSubType.AccountsReceivable, Currency = "USD" };
        var company = new Company(companyId, "FX Co")
        {
            CurrencyCode = "MYR",
            ExchangeGainLossAccountId = fxGainAccId,
            ReconciliationTakesEffectOn = "Oldest Of Invoice Or Advance",
        };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        var pe = new PaymentEntry(peId, companyId, PaymentType.Receive, peDate, 100m, arUsdId, Guid.NewGuid())
        {
            PartyType = "Customer",
            PartyId = customerId,
            CurrencyCode = "USD",
            ExchangeRate = 4.6m,
            PaymentNumber = "PE-USD-001",
        };
        var si = new SalesInvoice(siId, companyId, customerId, "SI-USD-001", siDate)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        si.AddItem(Guid.NewGuid(), "Item", 1m, 100m, 0m);

        var sched1 = new PaymentScheduleEntry(Guid.NewGuid(), "SalesInvoice", siId, siDate.AddDays(15), 60m, 60m);
        var sched2 = new PaymentScheduleEntry(Guid.NewGuid(), "SalesInvoice", siId, siDate.AddDays(30), 40m, 40m);

        var ples = new List<PaymentLedgerEntry>
        {
            new(Guid.NewGuid(), companyId, siDate, arUsdId, "Customer", customerId,
                "SalesInvoice", siId, "SalesInvoice", siId, 450m, 100m, "USD"),
            new(Guid.NewGuid(), companyId, peDate, arUsdId, "Customer", customerId,
                "PaymentEntry", peId, "PaymentEntry", peId, -460m, -100m, "USD"),
        };

        var insertedJes = new List<JournalEntry>();
        var pleRepo = CreateInMemoryPleRepo(ples);
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(arUsdId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(arUsd);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(siId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(si);

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.FindAsync(peId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pe);
        peRepo.GetAsync(peId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pe);
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(_ => Task.FromResult(new List<PaymentEntry> { pe }.AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var je = ci.ArgAt<JournalEntry>(0); insertedJes.Add(je); return Task.FromResult(je); });

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fy }.AsQueryable()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var schedRepo = Substitute.For<IRepository<PaymentScheduleEntry, Guid>>();
        schedRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sched1, sched2 }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<PaymentScheduleEntry, Guid>>().Returns(schedRepo);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(SimpleGuidGenerator.Instance);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(SimpleGuidGenerator.Instance);

        var pleService = new PaymentLedgerService(pleRepo, accountRepo) { LazyServiceProvider = lazy };
        var engine = new PaymentReconciliationEngine(
            pleService, pleRepo, siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            peRepo, jeRepo, fyRepo, companyRepo, accountRepo)
        {
            LazyServiceProvider = lazy,
        };

        var res = await engine.ReconcileAndApplyAsync(companyId, "Customer", customerId, arUsdId, "USD",
            new[]
            {
                new ReconciliationAllocation
                {
                    PaymentVoucherType = "PaymentEntry",
                    PaymentVoucherId = peId,
                    InvoiceVoucherType = "SalesInvoice",
                    InvoiceVoucherId = siId,
                    AllocatedAmount = 80m,
                }
            });

        res.ReconciledCount.ShouldBe(1);

        // Allocation PLE base amount must use payment rate (80 * 4.6 = 368 MYR), not 80 MYR
        var allocPle = ples.Single(p => !p.Delinked && p.AgainstVoucherId == siId && p.VoucherId == peId);
        allocPle.AmountInAccountCurrency.ShouldBe(-80m);
        allocPle.Amount.ShouldBe(-368m);

        // Remaining self-PLE must be -20 USD / -92 MYR
        var remPle = ples.Single(p => !p.Delinked && p.VoucherId == peId && p.AgainstVoucherId == peId);
        remPle.AmountInAccountCurrency.ShouldBe(-20m);
        remPle.Amount.ShouldBe(-92m);

        // Payment schedule updated FIFO: sched1 (60) full, sched2 (20 of 40)
        sched1.PaidAmount.ShouldBe(60m);
        sched2.PaidAmount.ShouldBe(20m);

        // FX JE posted on reconcileEffectOn (max(siDate, peDate) = peDate) for 80 * (4.6 - 4.5) = 8 MYR gain
        insertedJes.Count.ShouldBe(1);
        insertedJes[0].PostingDate.ShouldBe(peDate);
        insertedJes[0].Lines.Single(l => l.AccountId == fxGainAccId).Amount.ShouldBe(8m);
    }

    [Fact]
    public async Task CreditNote_IncludedInUnreconciledPayments_ExcludedFromOutstandingInvoices()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var arId = Guid.NewGuid();
        var siId = Guid.NewGuid();
        var cnId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        var arAcc = new Account(arId, companyId, "1200", "Debtors", AccountType.Asset) { AccountSubType = AccountSubType.AccountsReceivable, Currency = "MYR" };
        var cn = new SalesInvoice(cnId, companyId, customerId, "CN-001", postingDate) { IsReturn = true, CurrencyCode = "MYR", ExchangeRate = 1m };

        var ples = new List<PaymentLedgerEntry>
        {
            new(Guid.NewGuid(), companyId, postingDate, arId, "Customer", customerId,
                "SalesInvoice", siId, "SalesInvoice", siId, 1000m, 1000m, "MYR"),
            new(Guid.NewGuid(), companyId, postingDate, arId, "Customer", customerId,
                "SalesInvoice", cnId, "SalesInvoice", cnId, -250m, -250m, "MYR"),
        };

        var pleRepo = CreateInMemoryPleRepo(ples);
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(arId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(arAcc);
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(cnId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cn);

        var pleService = new PaymentLedgerService(pleRepo, accountRepo);
        var engine = new PaymentReconciliationEngine(
            pleService, pleRepo, siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            accountRepo);

        var appService = new PaymentReconciliationAppService(
            engine, pleService, pleRepo, siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());

        var unreconciled = await appService.GetUnreconciledPaymentsAsync("Customer", customerId, arId);
        unreconciled.Count.ShouldBe(1);
        unreconciled[0].VoucherType.ShouldBe("SalesInvoice");
        unreconciled[0].VoucherId.ShouldBe(cnId);
        unreconciled[0].DocumentNumber.ShouldBe("CN-001");
        unreconciled[0].UnallocatedAmount.ShouldBe(250m);

        var invoices = await appService.GetOutstandingInvoicesAsync("Customer", customerId, arId);
        invoices.Count.ShouldBe(1);
        invoices[0].VoucherId.ShouldBe(siId);
    }

    [Fact]
    public async Task ProcessPaymentReconciliationJob_ScopesPaymentsByAccountId_AndUsesAccountCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var usdArId = Guid.NewGuid();
        var myrArId = Guid.NewGuid();
        var usdInvoiceId = Guid.NewGuid();
        var myrPaymentId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        var request = new ProcessPaymentReconciliation(Guid.NewGuid(), companyId, "Customer", customerId, usdArId);

        // Invoice is on USD AR, payment is on MYR AR -> must NOT cross-reconcile
        var ples = new List<PaymentLedgerEntry>
        {
            new(Guid.NewGuid(), companyId, postingDate, usdArId, "Customer", customerId,
                "SalesInvoice", usdInvoiceId, "SalesInvoice", usdInvoiceId, 450m, 100m, "USD"),
            new(Guid.NewGuid(), companyId, postingDate, myrArId, "Customer", customerId,
                "PaymentEntry", myrPaymentId, "PaymentEntry", myrPaymentId, -100m, -100m, "MYR"),
        };

        var reqRepo = Substitute.For<IRepository<ProcessPaymentReconciliation, Guid>>();
        reqRepo.FindAsync(request.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ProcessPaymentReconciliation?>(request));
        var pleRepo = CreateInMemoryPleRepo(ples);
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(usdArId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Account(usdArId, companyId, "1201", "Debtors USD", AccountType.Asset) { AccountSubType = AccountSubType.AccountsReceivable, Currency = "USD" });

        var pleService = new PaymentLedgerService(pleRepo, accountRepo);
        var engine = new PaymentReconciliationEngine(
            pleService, pleRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            accountRepo);
        var jobManager = Substitute.For<IBackgroundJobManager>();

        var job = new ProcessPaymentReconciliationJob(
            reqRepo, engine, pleService,
            Substitute.For<IRepository<Company, Guid>>(),
            jobManager,
            NullLogger<ProcessPaymentReconciliationJob>.Instance,
            accountRepo);

        await job.ExecuteAsync(new ProcessPaymentReconciliationJobArgs { RequestId = request.Id });

        request.Status.ShouldBe(ProcessPaymentReconciliationStatus.Completed);
        (await pleService.GetOutstandingAsync("SalesInvoice", usdInvoiceId, usdArId)).ShouldBe(100m);
        await jobManager.DidNotReceive().EnqueueAsync(Arg.Any<ProcessPaymentReconciliationJobArgs>(), Arg.Any<BackgroundJobPriority>(), Arg.Any<TimeSpan?>());
    }

    [Fact]
    public async Task UnreconcilePaymentAppService_ExcludesSelfPle_AndUpdatesInvoiceAndPeOnSubmitAndCancel()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var arId = Guid.NewGuid();
        var peId = Guid.NewGuid();
        var siId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var prId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc);

        var allocPle = new PaymentLedgerEntry(Guid.NewGuid(), companyId, postingDate, arId, "Customer", customerId,
            "PaymentEntry", peId, "SalesInvoice", siId, -400m, -400m, "MYR");
        var selfPle = new PaymentLedgerEntry(Guid.NewGuid(), companyId, postingDate, arId, "Customer", customerId,
            "PaymentEntry", peId, "PaymentEntry", peId, -100m, -100m, "MYR");
        var ples = new List<PaymentLedgerEntry> { allocPle, selfPle };

        var si = new SalesInvoice(siId, companyId, customerId, "SI-UNR-1", postingDate) { AmountPaid = 400m };
        si.AddItem(Guid.NewGuid(), "Item", 1m, 400m, 0m);
        var sched = new PaymentScheduleEntry(Guid.NewGuid(), "SalesInvoice", siId, postingDate.AddDays(30), 100m, 400m) { PaidAmount = 400m };

        var pe = new PaymentEntry(peId, companyId, PaymentType.Receive, postingDate, 500m, arId, Guid.NewGuid())
        {
            PartyType = "Customer",
            PartyId = customerId,
        };
        pe.References.Add(new PaymentEntryReference(Guid.NewGuid(), peId, "SalesInvoice", siId, 400m, 0m, 400m)
        {
            AdvanceVoucherType = "SalesOrder",
            AdvanceVoucherId = soId,
            PaymentRequestId = prId,
        });

        var unrecon = new UnreconcilePayment(Guid.NewGuid(), companyId, UnreconcileVoucherType.PaymentEntry, peId);
        unrecon.AddAllocation(allocPle.Id, "SalesInvoice", siId, -400m);

        var unreconRepo = Substitute.For<IRepository<UnreconcilePayment, Guid>>();
        unreconRepo.WithDetailsAsync().Returns(_ => Task.FromResult(new[] { unrecon }.AsQueryable()));

        var pleRepo = CreateInMemoryPleRepo(ples);
        pleRepo.GetAsync(allocPle.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(allocPle);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(siId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(si);

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(_ => Task.FromResult(new[] { pe }.AsQueryable()));

        var schedRepo = Substitute.For<IRepository<PaymentScheduleEntry, Guid>>();
        schedRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sched }.AsQueryable()));

        var activityRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(activityRepo);
        lazy.LazyGetService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazy.LazyGetService<IRepository<PaymentScheduleEntry, Guid>>().Returns(schedRepo);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(SimpleGuidGenerator.Instance);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(SimpleGuidGenerator.Instance);

        var orchestrator = Substitute.For<DocumentPostingOrchestrator>();
        var appService = new UnreconcilePaymentAppService(unreconRepo, pleRepo, orchestrator)
        {
            LazyServiceProvider = lazy,
        };

        await appService.SubmitAsync(unrecon.Id);

        allocPle.Delinked.ShouldBeTrue();
        selfPle.Delinked.ShouldBeFalse();
        // Restored self-PLE added so total active self-PLE = -100 + -400 = -500
        ples.Where(p => !p.Delinked && p.AgainstVoucherId == peId).Sum(p => p.AmountInAccountCurrency).ShouldBe(-500m);
        si.AmountPaid.ShouldBe(0m);
        sched.PaidAmount.ShouldBe(0m);
        // Advance allocation restored back onto SO reference row with PaymentRequestId intact
        pe.References.ShouldNotContain(r => r.ReferenceType == "SalesInvoice");
        var restoredOrderRef = pe.References.Single(r => r.ReferenceType == "SalesOrder" && r.ReferenceId == soId);
        restoredOrderRef.AllocatedAmount.ShouldBe(400m);
        restoredOrderRef.PaymentRequestId.ShouldBe(prId);

        // Cancel reverses the unreconcile cleanly
        await appService.CancelAsync(unrecon.Id);
        allocPle.Delinked.ShouldBeFalse();
        ples.Where(p => !p.Delinked && p.AgainstVoucherId == peId).Sum(p => p.AmountInAccountCurrency).ShouldBe(-100m);
        si.AmountPaid.ShouldBe(400m);
        sched.PaidAmount.ShouldBe(400m);
    }

    private static IRepository<PaymentLedgerEntry, Guid> CreateInMemoryPleRepo(List<PaymentLedgerEntry> store)
    {
        var repo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        repo.GetQueryableAsync().Returns(_ => Task.FromResult(store.AsQueryable()));
        repo.InsertAsync(Arg.Any<PaymentLedgerEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var entry = ci.ArgAt<PaymentLedgerEntry>(0);
                store.Add(entry);
                return Task.FromResult(entry);
            });
        repo.UpdateAsync(Arg.Any<PaymentLedgerEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<PaymentLedgerEntry>(0)));
        repo.UpdateManyAsync(Arg.Any<IEnumerable<PaymentLedgerEntry>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return repo;
    }
}
