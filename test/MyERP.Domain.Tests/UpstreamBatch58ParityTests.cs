using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Authorization;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 58:
/// - JournalEntryAppService.GetJournalEntryTemplateAsync accepts Posted SalesInvoice/PurchaseInvoice
///   and deducts WriteOffAmount and TotalAdvance when calculating outstanding template amount.
/// - UpcomingPaymentsDueAppService deducts WriteOffAmount and TotalAdvance from PurchaseInvoice outstanding.
/// </summary>
public class UpstreamBatch58ParityTests
{
    private static IAbpAuthorizationService CreateAllowingAuth()
    {
        var auth = Substitute.For<IAbpAuthorizationService>();
        auth.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(AuthorizationResult.Success()));
        auth.CurrentPrincipal.Returns(new ClaimsPrincipal());
        return auth;
    }

    [Fact]
    public async Task JournalEntryTemplate_PostedSalesInvoice_UsesNetOutstandingAfterWriteOffAndAdvance()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var arAcc = Guid.NewGuid();
        var bankAcc = Guid.NewGuid();
        var fyId = Guid.NewGuid();

        var company = new Company(companyId, "Test Co")
        {
            DefaultReceivableAccountId = arAcc,
            DefaultBankAccountId = bankAcc,
        };
        var customer = new Customer(customerId, companyId, "Buyer Sdn Bhd");
        var fy = new FiscalYear(fyId, companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        // 1000 - 200 paid - 100 writeOff - 150 advance = 550 net outstanding
        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-POST-1", new DateTime(2026, 6, 1))
        {
            AmountPaid = 200m,
            WriteOffAmount = 100m,
            TotalAdvance = 150m,
        };
        si.AddItem(itemId, "Goods", 10m, 100m, 0m);
        si.Submit();
        si.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(si.Id).Returns(si);
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetAsync(customerId).Returns(customer);
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId).Returns(company);
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fy }.AsQueryable()));

        var auth = CreateAllowingAuth();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IAuthorizationService>().Returns(auth);
        lazy.LazyGetRequiredService<IAbpAuthorizationService>().Returns(auth);
        lazy.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IRepository<Customer, Guid>>().Returns(custRepo);

        var svc = new JournalEntryAppService(
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            companyRepo,
            Substitute.For<IRepository<AccountingPeriod, Guid>>(),
            fyRepo)
        {
            LazyServiceProvider = lazy,
        };

        var template = await svc.GetJournalEntryTemplateAsync("SalesInvoice", si.Id);

        template.Lines.Count.ShouldBe(2);
        template.Lines[0].Amount.ShouldBe(550m);
        template.Lines[1].Amount.ShouldBe(550m);
    }

    [Fact]
    public async Task JournalEntryTemplate_PostedPurchaseInvoice_UsesNetOutstandingAfterWriteOffAndAdvance()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var apAcc = Guid.NewGuid();
        var bankAcc = Guid.NewGuid();
        var fyId = Guid.NewGuid();

        var company = new Company(companyId, "Test Co")
        {
            DefaultPayableAccountId = apAcc,
            DefaultBankAccountId = bankAcc,
        };
        var supplier = new Supplier(supplierId, companyId, "Vendor Bhd");
        var fy = new FiscalYear(fyId, companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        // 800 - 100 paid - 50 writeOff - 250 advance = 400 net outstanding
        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-POST-1", new DateTime(2026, 6, 1))
        {
            AmountPaid = 100m,
            WriteOffAmount = 50m,
            TotalAdvance = 250m,
        };
        pi.AddItem(itemId, "Materials", 8m, 100m, 0m);
        pi.Submit();
        pi.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetAsync(pi.Id).Returns(pi);
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetAsync(supplierId).Returns(supplier);
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId).Returns(company);
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fy }.AsQueryable()));

        var auth = CreateAllowingAuth();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IAuthorizationService>().Returns(auth);
        lazy.LazyGetRequiredService<IAbpAuthorizationService>().Returns(auth);
        lazy.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>().Returns(piRepo);
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(suppRepo);

        var svc = new JournalEntryAppService(
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            companyRepo,
            Substitute.For<IRepository<AccountingPeriod, Guid>>(),
            fyRepo)
        {
            LazyServiceProvider = lazy,
        };

        var template = await svc.GetJournalEntryTemplateAsync("PurchaseInvoice", pi.Id);

        template.Lines.Count.ShouldBe(2);
        template.Lines[0].Amount.ShouldBe(400m);
        template.Lines[1].Amount.ShouldBe(400m);
    }

    [Fact]
    public async Task UpcomingPaymentsDue_ExcludesSettledByAdvanceAndWriteOff_AndReportsNetOutstanding()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var dueSoon = DateTime.UtcNow.Date.AddDays(3);

        // Fully settled via write-off + advance -> must be excluded
        var settledPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-SETTLED", DateTime.UtcNow.Date.AddDays(-10))
        {
            DueDate = dueSoon,
            WriteOffAmount = 200m,
            TotalAdvance = 300m,
        };
        settledPi.AddItem(itemId, "Supplies", 5m, 100m, 0m);
        settledPi.Submit();
        settledPi.Post();

        // Partially settled: 1000 - 100 paid - 50 writeOff - 250 advance = 600 net outstanding
        var partialPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-PARTIAL", DateTime.UtcNow.Date.AddDays(-5))
        {
            DueDate = dueSoon,
            AmountPaid = 100m,
            WriteOffAmount = 50m,
            TotalAdvance = 250m,
        };
        partialPi.AddItem(itemId, "Equipment", 10m, 100m, 0m);
        partialPi.Submit();
        partialPi.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { settledPi, partialPi }.AsQueryable()));
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Supplier(supplierId, companyId, "Acme Vendor") }.AsQueryable()));

        var svc = new UpcomingPaymentsDueAppService(piRepo, suppRepo);

        var report = await svc.GetReportAsync(new GetUpcomingPaymentsDueInput
        {
            CompanyId = companyId,
            DaysAhead = 30,
        });

        report.Invoices.ShouldHaveSingleItem();
        report.Invoices[0].InvoiceNumber.ShouldBe("PI-PARTIAL");
        report.Invoices[0].OutstandingAmount.ShouldBe(600m);
    }
}
