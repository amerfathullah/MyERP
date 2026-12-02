using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice.BackgroundJobs;
using MyERP.EInvoice.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.Entities;
using MyERP.Workflow.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Caching;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Identity;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 62:
/// - SalesInvoiceAppService.CancelAsync blocks cancelling a child invoice while its consolidated parent is active.
/// - DashboardAppService converts multi-currency invoices via ExchangeRate in summary, trends, operational AR/AP, and top customers.
/// - MonthlySalesCacheJob and LhdnConsolidationReminderJob convert multi-currency invoices via ExchangeRate.
/// </summary>
public class UpstreamBatch62ParityTests
{
    [Fact]
    public async Task SalesInvoice_CancelAsync_RejectsChildMergedIntoActiveConsolidatedInvoice()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var parentConsolidated = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CONS-100", DateTime.UtcNow.Date)
        {
            IsConsolidated = true,
        };
        parentConsolidated.AddItem(itemId, "Bundle", 1m, 200m, 0m);
        parentConsolidated.Submit();
        parentConsolidated.Post();

        var child = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CHILD-100", DateTime.UtcNow.Date)
        {
            ConsolidatedSalesInvoiceId = parentConsolidated.Id,
        };
        child.AddItem(itemId, "Item", 1m, 100m, 0m);
        child.Submit();
        child.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(child.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(child);
        siRepo.FindAsync(parentConsolidated.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(parentConsolidated);

        var svc = new SalesInvoiceAppService(
            siRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<MyERP.Tax.Entities.TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<MyERP.Accounting.Entities.PaymentTermsTemplate, Guid>>(),
            Substitute.For<IRepository<MyERP.Accounting.Entities.PaymentScheduleEntry, Guid>>(),
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!);

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CancelAsync(child.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("SI-CONS-100");
    }

    [Fact]
    public async Task Dashboard_SummaryTrendsOperationalAndTopCustomers_ConvertFxToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var now = DateTime.UtcNow.Date;
        var monthKey = $"{now.Year}-{now.Month:D2}";

        // USD Sales Invoice: 100 USD * 4.5 = 450 MYR (20 USD paid -> 80 USD * 4.5 = 360 MYR AR)
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-USD-DASH", now)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        // USD Purchase Invoice: 200 USD * 4.5 = 900 MYR (50 USD paid -> 150 USD * 4.5 = 675 MYR AP)
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-USD-DASH", now)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 50m,
        };
        usdPi.AddItem(itemId, "Import", 2m, 100m, 0m);
        usdPi.Submit();
        usdPi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Customer(customerId, companyId, "USD Buyer") }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item>()));

        var svc = new DashboardAppService(
            custRepo,
            Substitute.For<IRepository<Supplier, Guid>>(),
            itemRepo,
            Substitute.For<IRepository<Bin, Guid>>(),
            siRepo,
            piRepo,
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<ApprovalRequest, Guid>>())
        {
            LazyServiceProvider = Substitute.For<IAbpLazyServiceProvider>(),
        };

        var summary = await svc.GetSummaryAsync();
        summary.MonthlyRevenue.ShouldBe(450m);
        summary.MonthlyExpenses.ShouldBe(900m);

        var revTrend = await svc.GetRevenueTrendAsync();
        revTrend.First(r => r.Month == monthKey).Amount.ShouldBe(450m);

        var revVsExp = await svc.GetRevenueVsExpenseTrendAsync();
        var currentMonth = revVsExp.First(r => r.Month == monthKey);
        currentMonth.Revenue.ShouldBe(450m);
        currentMonth.Expenses.ShouldBe(900m);

        var opMetrics = await svc.GetOperationalMetricsAsync(companyId);
        opMetrics.TotalArOutstanding.ShouldBe(360m);
        opMetrics.TotalApOutstanding.ShouldBe(675m);

        var topCustomers = await svc.GetTopCustomersAsync(companyId);
        topCustomers.ShouldHaveSingleItem();
        topCustomers[0].Revenue.ShouldBe(450m);
    }

    [Fact]
    public async Task MonthlySalesCacheJob_AndLhdnConsolidationReminderJob_ConvertFxToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var asOf = new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc);
        var prevMonthDate = new DateTime(2026, 5, 15, 0, 0, 0, DateTimeKind.Utc);

        var usdB2c = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-B2C-USD", prevMonthDate)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdB2c.AddItem(itemId, "Retail FX", 1m, 100m, 0m); // 450 MYR
        usdB2c.Submit();
        usdB2c.Post();

        // 1) MonthlySalesCacheJob
        MonthlySalesCacheItem? cached = null;
        var cache = Substitute.For<IDistributedCache<MonthlySalesCacheItem>>();
        cache.SetAsync(
                Arg.Any<string>(),
                Arg.Do<MonthlySalesCacheItem>(item => cached = item),
                Arg.Any<DistributedCacheEntryOptions?>(),
                Arg.Any<bool?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdB2c }.AsQueryable()));

        var cacheJob = new MonthlySalesCacheJob(siRepo, cache, NullLogger<MonthlySalesCacheJob>.Instance);
        await cacheJob.ExecuteAsync(new MonthlySalesCacheJobArgs { CompanyId = companyId, AsOfDate = asOf });

        cached.ShouldNotBeNull();
        cached!.Buckets.ShouldHaveSingleItem();
        cached.Buckets[0].TotalAmount.ShouldBe(450m);

        // 2) LhdnConsolidationReminderJob
        var company = new Company(companyId, "Retail Co") { EnableLhdnInvoice = true };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var consRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        consRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<EInvoiceConsolidation>().AsQueryable()));

        var b2cCustomer = new Customer(customerId, companyId, "Walk-in"); // no TIN -> B2C
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { b2cCustomer }.AsQueryable()));

        var financeUser = new IdentityUser(Guid.NewGuid(), "fin", "fin@example.com");
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { financeUser }.AsQueryable()));

        string? sentBody = null;
        var emailSender = Substitute.For<IEmailSender>();
        emailSender.SendAsync(
                "fin@example.com",
                Arg.Any<string>(),
                Arg.Do<string>(b => sentBody = b),
                Arg.Any<bool>(),
                Arg.Any<AdditionalEmailSendingArgs?>())
            .Returns(Task.CompletedTask);

        var reminderJob = new LhdnConsolidationReminderJob(
            siRepo,
            consRepo,
            companyRepo,
            userRepo,
            custRepo,
            emailSender,
            NullLogger<LhdnConsolidationReminderJob>.Instance);
        await reminderJob.ExecuteAsync(new LhdnConsolidationReminderJobArgs { CompanyId = companyId, AsOfDate = asOf });

        sentBody.ShouldNotBeNull();
        sentBody!.ShouldContain("MYR 450.00");
    }
}
