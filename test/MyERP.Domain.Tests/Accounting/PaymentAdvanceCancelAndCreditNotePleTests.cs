using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP.Domain.Tests.Accounting;

/// <summary>
/// Regression tests for ERPNext accounting &amp; payment parity:
/// - Advance PaymentEntry separate-account auto-switch switches the PARTY leg (not Bank leg)
///   for Receive (PaidFrom = AdvanceReceived) and Pay (PaidTo = AdvancePaid), including unallocated advances.
/// - Cancelling a direct invoice-allocated PaymentEntry is permitted and reverses PLE, GL, AmountPaid,
///   and PaymentScheduleEntry; external reconciliation PLEs remain guarded.
/// - PaymentReconciliationAppService.UnreconcileAsync reverses PaymentScheduleEntry.PaidAmount in LIFO order.
/// - Credit Note (SalesInvoice.IsReturn) and Purchase Return (PurchaseInvoice.IsReturn) stamp AgainstVoucherId
///   on both GL party leg and PLE so real-time PLE outstanding settles against the original invoice.
/// </summary>
public class PaymentAdvanceCancelAndCreditNotePleTests
{
    private static DocumentPostingOrchestrator CreateOrchestrator(
        Company company,
        FiscalYear fiscalYear,
        List<AccountingRule> rules,
        List<JournalEntry> insertedJes,
        List<PaymentLedgerEntry> insertedPles)
    {
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(company.Id).Returns(company);
        companyRepo.FindAsync(company.Id).Returns(company);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new List<FiscalYear> { fiscalYear }.AsQueryable()));
        fyRepo.FindAsync(Arg.Any<Expression<Func<FiscalYear, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<FiscalYear?>(fiscalYear));
        fyRepo.GetListAsync(Arg.Any<Expression<Func<FiscalYear, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<FiscalYear> { fiscalYear }));

        var ruleRepo = Substitute.For<IRepository<AccountingRule, Guid>>();
        ruleRepo.GetQueryableAsync().Returns(Task.FromResult(rules.AsQueryable()));
        ruleRepo.GetListAsync(Arg.Any<Expression<Func<AccountingRule, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.ArgAt<Expression<Func<AccountingRule, bool>>>(0).Compile();
                return Task.FromResult(rules.Where(pred).ToList());
            });

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.InsertAsync(Arg.Do<JournalEntry>(j => insertedJes.Add(j)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<JournalEntry>(0)));
        jeRepo.GetQueryableAsync().Returns(_ => Task.FromResult(insertedJes.AsQueryable()));
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(_ => Task.FromResult(insertedJes.AsQueryable()));

        var ccAllocRepo = Substitute.For<IRepository<CostCenterAllocation, Guid>>();
        ccAllocRepo.GetQueryableAsync().Returns(Task.FromResult(new List<CostCenterAllocation>().AsQueryable()));
        var ccAllocService = new CostCenterAllocationService(ccAllocRepo, jeRepo);

        var ruleEngine = new AccountingRuleEngine(ruleRepo, fyRepo, companyRepo, ccAllocService);

        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.InsertAsync(Arg.Do<PaymentLedgerEntry>(p => insertedPles.Add(p)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<PaymentLedgerEntry>(0)));
        pleRepo.GetQueryableAsync().Returns(_ => Task.FromResult(insertedPles.AsQueryable()));
        pleRepo.GetListAsync(Arg.Any<Expression<Func<PaymentLedgerEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.ArgAt<Expression<Func<PaymentLedgerEntry, bool>>>(0).Compile();
                return Task.FromResult(insertedPles.Where(pred).ToList());
            });

        var pleService = new PaymentLedgerService(pleRepo);

        var dimRepo = Substitute.For<IRepository<AccountingDimension, Guid>>();
        dimRepo.GetQueryableAsync().Returns(Task.FromResult(new List<AccountingDimension>().AsQueryable()));
        dimRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<AccountingDimension>()));
        dimRepo.GetListAsync(Arg.Any<Expression<Func<AccountingDimension, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<AccountingDimension>()));
        var dimFilterRepo = Substitute.For<IRepository<AccountingDimensionFilter, Guid>>();
        dimFilterRepo.GetQueryableAsync().Returns(Task.FromResult(new List<AccountingDimensionFilter>().AsQueryable()));
        var dimService = new AccountingDimensionService(
            dimRepo, dimFilterRepo,
            Substitute.For<IRepository<GlDimensionValue, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            companyRepo);

        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetQueryableAsync().Returns(Task.FromResult(new List<AccountingPeriod>().AsQueryable()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);

        pleService.LazyServiceProvider = lazy;
        ruleEngine.LazyServiceProvider = lazy;

        var settingsCache = Substitute.For<Volo.Abp.Caching.IDistributedCache<CompanySettingsCacheItem>>();
        settingsCache.GetOrAddAsync(
                Arg.Any<string>(),
                Arg.Any<Func<Task<CompanySettingsCacheItem>>>(),
                Arg.Any<Func<Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions>?>(),
                Arg.Any<bool?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(async ci => (CompanySettingsCacheItem?)await ci.ArgAt<Func<Task<CompanySettingsCacheItem>>>(1)());

        var orchestrator = new DocumentPostingOrchestrator(
            ruleEngine,
            pleService,
            null!,
            dimService,
            new CompanySettingsCache(companyRepo, settingsCache),
            jeRepo,
            pleRepo,
            periodRepo,
            fyRepo,
            companyRepo,
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            Substitute.For<IRepository<StockEntry, Guid>>(),
            null!,
            guidGen)
        {
            LazyServiceProvider = lazy,
        };
        return orchestrator;
    }

    [Fact]
    public async Task PostAsync_CustomerAndSupplierAdvance_SwitchesPartyLegNotBankLeg()
    {
        var companyId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var arAccountId = Guid.NewGuid();
        var apAccountId = Guid.NewGuid();
        var advReceivedAccountId = Guid.NewGuid();
        var advPaidAccountId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "Acme Sdn Bhd")
        {
            CurrencyCode = "MYR",
            DefaultReceivableAccountId = arAccountId,
            DefaultPayableAccountId = apAccountId,
            BookAdvancePaymentsInSeparatePartyAccount = true,
            DefaultAdvanceReceivedAccountId = advReceivedAccountId,
            DefaultAdvancePaidAccountId = advPaidAccountId,
        };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        var insertedJes = new List<JournalEntry>();
        var insertedPles = new List<PaymentLedgerEntry>();
        var orchestrator = CreateOrchestrator(company, fy, new List<AccountingRule>(), insertedJes, insertedPles);

        // 1. Customer unallocated advance (Receive): PaidFrom = AR (party), PaidTo = Bank
        var custAdvance = new PaymentEntry(
            Guid.NewGuid(), companyId, PaymentType.Receive, postingDate, 2000m,
            paidFromAccountId: arAccountId, paidToAccountId: bankAccountId)
        {
            PartyType = "Customer",
            PartyId = customerId,
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
        };
        custAdvance.Submit();

        // 2. Supplier unallocated advance (Pay): PaidFrom = Bank, PaidTo = AP (party)
        var suppAdvance = new PaymentEntry(
            Guid.NewGuid(), companyId, PaymentType.Pay, postingDate, 1500m,
            paidFromAccountId: bankAccountId, paidToAccountId: apAccountId)
        {
            PartyType = "Supplier",
            PartyId = supplierId,
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
        };
        suppAdvance.Submit();

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Task.FromResult(new List<PaymentEntry> { custAdvance, suppAdvance }.AsQueryable()));
        peRepo.UpdateAsync(Arg.Any<PaymentEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<PaymentEntry>(0)));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId).Returns(company);
        companyRepo.FindAsync(companyId).Returns(company);

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var supplier = new Supplier(supplierId, companyId, "Vendor A");
        supplierRepo.GetAsync(supplierId).Returns(supplier);
        supplierRepo.FindAsync(supplierId).Returns(supplier);

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        var customer = new Customer(customerId, companyId, "Customer A");
        customerRepo.GetAsync(customerId).Returns(customer);
        customerRepo.FindAsync(customerId).Returns(customer);

        var partyTypeRepo = Substitute.For<IRepository<PartyType, Guid>>();
        partyTypeRepo.GetQueryableAsync().Returns(Task.FromResult(new List<PartyType>
        {
            new(Guid.NewGuid(), "Customer", PartyAccountType.Receivable),
            new(Guid.NewGuid(), "Supplier", PartyAccountType.Payable),
        }.AsQueryable()));

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(arAccountId).Returns(new Account(arAccountId, companyId, "1200", "AR", AccountType.Asset) { AccountSubType = AccountSubType.AccountsReceivable });
        accountRepo.FindAsync(apAccountId).Returns(new Account(apAccountId, companyId, "2100", "AP", AccountType.Liability) { AccountSubType = AccountSubType.AccountsPayable });

        var partyValidation = new PartyValidationService();
        var partyLazy = Substitute.For<IAbpLazyServiceProvider>();
        partyLazy.LazyGetService<IRepository<PartyType, Guid>>().Returns(partyTypeRepo);
        partyLazy.LazyGetRequiredService<IRepository<PartyType, Guid>>().Returns(partyTypeRepo);
        partyLazy.LazyGetService<IRepository<Customer, Guid>>().Returns(customerRepo);
        partyLazy.LazyGetRequiredService<IRepository<Customer, Guid>>().Returns(customerRepo);
        partyLazy.LazyGetService<IRepository<Supplier, Guid>>().Returns(supplierRepo);
        partyLazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);
        partyValidation.LazyServiceProvider = partyLazy;

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<PaymentEntry, PaymentEntryDto>(Arg.Any<PaymentEntry>()).Returns(new PaymentEntryDto());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);
        lazy.LazyGetRequiredService<IRepository<Customer, Guid>>().Returns(customerRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetRequiredService<PartyValidationService>().Returns(partyValidation);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);

        var appService = new PaymentEntryAppService(
            peRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IRepository<PaymentLedgerEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            orchestrator,
            Substitute.For<IRepository<DocumentActivityLog, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        await appService.PostAsync(custAdvance.Id);
        await appService.PostAsync(suppAdvance.Id);

        // Receive advance: Bank stays on PaidTo (DR), party leg PaidFrom switches to Advance Received (CR)
        custAdvance.PaidToAccountId.ShouldBe(bankAccountId);
        custAdvance.PaidFromAccountId.ShouldBe(advReceivedAccountId);
        var custJe = insertedJes[0];
        custJe.Lines.Single(l => l.IsDebit).AccountId.ShouldBe(bankAccountId);
        custJe.Lines.Single(l => !l.IsDebit).AccountId.ShouldBe(advReceivedAccountId);
        insertedPles.Single(p => p.VoucherId == custAdvance.Id).AccountId.ShouldBe(advReceivedAccountId);

        // Pay advance: Bank stays on PaidFrom (CR), party leg PaidTo switches to Advance Paid (DR)
        suppAdvance.PaidFromAccountId.ShouldBe(bankAccountId);
        suppAdvance.PaidToAccountId.ShouldBe(advPaidAccountId);
        var suppJe = insertedJes[1];
        suppJe.Lines.Single(l => l.IsDebit).AccountId.ShouldBe(advPaidAccountId);
        suppJe.Lines.Single(l => !l.IsDebit).AccountId.ShouldBe(bankAccountId);
        insertedPles.Single(p => p.VoucherId == suppAdvance.Id).AccountId.ShouldBe(advPaidAccountId);
    }

    [Fact]
    public async Task CancelAsync_AllowsDirectInvoiceAllocation_AndStillBlocksExternalReconciliation()
    {
        var companyId = Guid.NewGuid();
        var bankId = Guid.NewGuid();
        var arId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var externalInvoiceId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "Acme Sdn Bhd") { CurrencyCode = "MYR" };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        var si = new SalesInvoice(invoiceId, companyId, customerId, "SI-001", postingDate);
        si.AddItem(Guid.NewGuid(), "Item", 1m, 1000m, 0m);
        si.AmountPaid = 600m;
        si.Submit();
        si.Post();

        var sched1 = new PaymentScheduleEntry(Guid.NewGuid(), "SalesInvoice", invoiceId, postingDate.AddDays(15), 50m, 500m) { PaidAmount = 500m };
        var sched2 = new PaymentScheduleEntry(Guid.NewGuid(), "SalesInvoice", invoiceId, postingDate.AddDays(30), 50m, 500m) { PaidAmount = 100m };

        var directPe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Receive, postingDate, 600m, arId, bankId)
        {
            PartyType = "Customer",
            PartyId = customerId,
            AgainstInvoiceType = "SalesInvoice",
            AgainstInvoiceId = invoiceId,
        };
        directPe.Submit();
        directPe.Post();

        var externalPe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Receive, postingDate, 300m, arId, bankId)
        {
            PartyType = "Customer",
            PartyId = customerId,
        };
        externalPe.Submit();
        externalPe.Post();

        var ples = new List<PaymentLedgerEntry>
        {
            new(Guid.NewGuid(), companyId, postingDate, arId, "Customer", customerId,
                "PaymentEntry", directPe.Id, "SalesInvoice", invoiceId, -600m, -600m, "MYR"),
            new(Guid.NewGuid(), companyId, postingDate, arId, "Customer", customerId,
                "PaymentEntry", externalPe.Id, "SalesInvoice", externalInvoiceId, -300m, -300m, "MYR"),
        };

        var insertedJes = new List<JournalEntry>();
        var orchestrator = CreateOrchestrator(company, fy, new List<AccountingRule>(), insertedJes, ples);

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Task.FromResult(new List<PaymentEntry> { directPe, externalPe }.AsQueryable()));
        peRepo.UpdateAsync(Arg.Any<PaymentEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<PaymentEntry>(0)));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(invoiceId).Returns(si);

        var schedRepo = Substitute.For<IRepository<PaymentScheduleEntry, Guid>>();
        schedRepo.GetQueryableAsync().Returns(Task.FromResult(new List<PaymentScheduleEntry> { sched1, sched2 }.AsQueryable()));

        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.GetQueryableAsync().Returns(_ => Task.FromResult(ples.AsQueryable()));

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<PaymentEntry, PaymentEntryDto>(Arg.Any<PaymentEntry>()).Returns(new PaymentEntryDto());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);

        var appService = new PaymentEntryAppService(
            peRepo, siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            schedRepo, pleRepo,
            Substitute.For<IDocumentNumberGenerator>(),
            orchestrator,
            Substitute.For<IRepository<DocumentActivityLog, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        // Direct invoice-allocated PE cancels cleanly and reverses AmountPaid + PaymentScheduleEntry LIFO
        await appService.CancelAsync(directPe.Id);
        directPe.Status.ShouldBe(DocumentStatus.Cancelled);
        si.AmountPaid.ShouldBe(0m);
        sched2.PaidAmount.ShouldBe(0m);
        sched1.PaidAmount.ShouldBe(0m);

        // Externally reconciled PE (against invoice not on pe) is still guarded
        var ex = await Should.ThrowAsync<BusinessException>(() => appService.CancelAsync(externalPe.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.PaymentEntryUsedInReconciliation);
    }

    [Fact]
    public async Task UnreconcileAsync_ReversesPaymentScheduleEntriesInLifoOrder()
    {
        var companyId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var peId = Guid.NewGuid();
        var arId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var si = new SalesInvoice(invoiceId, companyId, customerId, "SI-002", postingDate);
        si.AddItem(Guid.NewGuid(), "Item", 1m, 1000m, 0m);
        si.AmountPaid = 700m;

        var sched1 = new PaymentScheduleEntry(Guid.NewGuid(), "SalesInvoice", invoiceId, postingDate.AddDays(15), 50m, 500m) { PaidAmount = 500m };
        var sched2 = new PaymentScheduleEntry(Guid.NewGuid(), "SalesInvoice", invoiceId, postingDate.AddDays(30), 50m, 500m) { PaidAmount = 200m };

        var ple = new PaymentLedgerEntry(Guid.NewGuid(), companyId, postingDate, arId, "Customer", customerId,
            "PaymentEntry", peId, "SalesInvoice", invoiceId, -400m, -400m, "MYR");

        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.GetQueryableAsync().Returns(Task.FromResult(new List<PaymentLedgerEntry> { ple }.AsQueryable()));
        var pleService = new PaymentLedgerService(pleRepo);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(invoiceId).Returns(si);

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Task.FromResult(new List<PaymentEntry>().AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(new List<JournalEntry>().AsQueryable()));
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new List<JournalEntry>().AsQueryable()));

        var engine = new PaymentReconciliationEngine(
            pleService, pleRepo, siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            peRepo, jeRepo,
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());

        var schedRepo = Substitute.For<IRepository<PaymentScheduleEntry, Guid>>();
        schedRepo.GetQueryableAsync().Returns(Task.FromResult(new List<PaymentScheduleEntry> { sched1, sched2 }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<PaymentScheduleEntry, Guid>>().Returns(schedRepo);

        var reconService = new PaymentReconciliationAppService(
            engine, pleService, pleRepo, siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            peRepo, jeRepo,
            Substitute.For<IRepository<Company, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        await reconService.UnreconcileAsync(new UnreconcileDto
        {
            PaymentVoucherType = "PaymentEntry",
            PaymentVoucherId = peId,
            InvoiceVoucherType = "SalesInvoice",
            InvoiceVoucherId = invoiceId,
        });

        si.AmountPaid.ShouldBe(300m);
        // LIFO: sched2 (200) cleared first, then 200 reversed from sched1 (500 -> 300)
        sched2.PaidAmount.ShouldBe(0m);
        sched1.PaidAmount.ShouldBe(300m);
    }

    [Fact]
    public async Task PostSalesInvoiceCreditNote_AndPurchaseReturn_SettlePleAndGlAgainstOriginalInvoice()
    {
        var companyId = Guid.NewGuid();
        var arId = Guid.NewGuid();
        var revId = Guid.NewGuid();
        var apId = Guid.NewGuid();
        var expId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 20, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "Acme Sdn Bhd")
        {
            CurrencyCode = "MYR",
            DefaultReceivableAccountId = arId,
            DefaultIncomeAccountId = revId,
            DefaultPayableAccountId = apId,
            DefaultExpenseAccountId = expId,
        };
        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        var rules = new List<AccountingRule>
        {
            new(Guid.NewGuid(), companyId, "SI - DR AR", "SalesInvoice", isDebit: true, AccountSource.CustomerReceivable, AmountSource.GrandTotal) { SortOrder = 1 },
            new(Guid.NewGuid(), companyId, "SI - CR Rev", "SalesInvoice", isDebit: false, AccountSource.ItemIncome, AmountSource.NetTotal) { SortOrder = 2 },
            new(Guid.NewGuid(), companyId, "PI - DR Exp", "PurchaseInvoice", isDebit: true, AccountSource.ItemExpense, AmountSource.PurchaseExpenseTotal) { SortOrder = 1 },
            new(Guid.NewGuid(), companyId, "PI - CR AP", "PurchaseInvoice", isDebit: false, AccountSource.SupplierPayable, AmountSource.GrandTotal) { SortOrder = 2 },
        };

        var insertedJes = new List<JournalEntry>();
        var insertedPles = new List<PaymentLedgerEntry>();
        var orchestrator = CreateOrchestrator(company, fy, rules, insertedJes, insertedPles);

        // Sales Invoice + Credit Note
        var origSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-100", postingDate);
        origSi.AddItem(Guid.NewGuid(), "Widget", 10m, 100m, 0m);
        origSi.Submit();
        origSi.Post();

        var creditNote = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "CN-100", postingDate)
        {
            IsReturn = true,
            ReturnAgainstId = origSi.Id,
        };
        creditNote.AddItem(Guid.NewGuid(), "Widget", -4m, 100m, 0m);
        creditNote.Submit();
        creditNote.Post();

        await orchestrator.PostSalesInvoiceAsync(origSi, arId);
        var cnJe = await orchestrator.PostSalesInvoiceAsync(creditNote, arId);

        var cnPartyLine = cnJe.Lines.Single(l => l.AccountId == arId);
        cnPartyLine.AgainstVoucherType.ShouldBe("SalesInvoice");
        cnPartyLine.AgainstVoucherId.ShouldBe(origSi.Id);

        var cnPle = insertedPles.Single(p => p.VoucherId == creditNote.Id);
        cnPle.AgainstVoucherType.ShouldBe("SalesInvoice");
        cnPle.AgainstVoucherId.ShouldBe(origSi.Id);
        cnPle.Amount.ShouldBe(-400m);

        // Net PLE outstanding for original invoice is 1000 - 400 = 600
        insertedPles.Where(p => p.AgainstVoucherId == origSi.Id).Sum(p => p.Amount).ShouldBe(600m);

        // Purchase Invoice + Purchase Return
        var origPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-100", postingDate);
        origPi.AddItem(Guid.NewGuid(), "Part", 5m, 200m, 0m);
        origPi.Submit();
        origPi.Post();

        var piReturn = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "DN-100", postingDate)
        {
            IsReturn = true,
            ReturnAgainstId = origPi.Id,
        };
        piReturn.AddItem(Guid.NewGuid(), "Part", -2m, 200m, 0m);
        piReturn.Submit();
        piReturn.Post();

        await orchestrator.PostPurchaseInvoiceAsync(origPi, apId);
        var piRetJe = await orchestrator.PostPurchaseInvoiceAsync(piReturn, apId);

        var piRetPartyLine = piRetJe.Lines.Single(l => l.AccountId == apId);
        piRetPartyLine.AgainstVoucherType.ShouldBe("PurchaseInvoice");
        piRetPartyLine.AgainstVoucherId.ShouldBe(origPi.Id);

        var piRetPle = insertedPles.Single(p => p.VoucherId == piReturn.Id);
        piRetPle.AgainstVoucherType.ShouldBe("PurchaseInvoice");
        piRetPle.AgainstVoucherId.ShouldBe(origPi.Id);
        piRetPle.Amount.ShouldBe(400m);
        insertedPles.Where(p => p.AgainstVoucherId == origPi.Id).Sum(p => p.Amount).ShouldBe(-600m);
    }
}
