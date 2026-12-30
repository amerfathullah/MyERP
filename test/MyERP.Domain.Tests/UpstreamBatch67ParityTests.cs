using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Identity;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 67:
/// - PartyPerformanceAppService converts FX SalesOrder/PurchaseOrder AverageOrderValue via ExchangeRate.
/// - PartyDashboardAppService converts FX YtdBilling and TotalUnpaid to company currency.
/// - CustomerCreditLimitSyncJob converts FX invoice outstanding to company currency when checking 90% limit.
/// - SupplierDeliveryPerformanceAppService converts FX PurchaseOrder TotalOrderValue via ExchangeRate.
/// </summary>
public class UpstreamBatch67ParityTests
{
    [Fact]
    public async Task PartyPerformance_AverageOrderValue_ConvertsFxSalesAndPurchaseOrders()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var customer = new Customer(customerId, companyId, "US Buyer");
        var supplier = new Supplier(supplierId, companyId, "US Vendor");

        var usdSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-PERF-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSo.AddItem(itemId, "Export Widget", 1m, 100m, 0m);
        usdSo.Submit();

        var usdPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-PERF-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPo.AddItem(itemId, "Import Part", 2m, 100m, 0m);
        usdPo.Submit();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesInvoice>().AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSo }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseInvoice>().AsQueryable()));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPo }.AsQueryable()));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseReceipt>().AsQueryable()));
        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetAsync(customerId).Returns(Task.FromResult(customer));
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId).Returns(Task.FromResult(supplier));

        var svc = new PartyPerformanceAppService(siRepo, soRepo, piRepo, poRepo, prRepo, customerRepo, supplierRepo);

        var custPerf = await svc.GetCustomerPerformanceAsync(customerId, companyId);
        custPerf.TotalOrders.ShouldBe(1);
        custPerf.AverageOrderValue.ShouldBe(450m);

        var suppPerf = await svc.GetSupplierPerformanceAsync(supplierId, companyId);
        suppPerf.TotalOrders.ShouldBe(1);
        suppPerf.AverageOrderValue.ShouldBe(900m);
    }

    [Fact]
    public async Task PartyDashboard_CustomerAndSupplier_ConvertFxBillingAndUnpaidToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = MalaysiaTime.Today;

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var customer = new Customer(customerId, companyId, "US Buyer");

        // 100 USD @ 4.5 = 450 MYR; 20 USD paid => 80 USD = 360 MYR unpaid
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-PD-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        // 200 USD @ 4.5 = 900 MYR; 50 USD paid => 150 USD = 675 MYR unpaid
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-PD-USD", today)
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
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetListAsync(Arg.Any<Expression<Func<Company, bool>>>())
            .Returns(Task.FromResult(new List<Company> { company }));
        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.FindAsync(customerId).Returns(Task.FromResult<Customer?>(customer));

        var svc = new PartyDashboardAppService(siRepo, piRepo, companyRepo, customerRepo, null!);

        var custDash = await svc.GetCustomerDashboardAsync(customerId);
        custDash.YtdBilling.ShouldBe(450m);
        custDash.TotalUnpaid.ShouldBe(360m);

        var suppDash = await svc.GetSupplierDashboardAsync(supplierId);
        suppDash.YtdBilling.ShouldBe(900m);
        suppDash.TotalUnpaid.ShouldBe(675m);
    }

    [Fact]
    public async Task CustomerCreditLimitSyncJob_FxInvoiceExceeding90PctLimit_SendsAlert()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // Limit = 400 MYR; USD invoice = 100 USD @ 4.5 = 450 MYR (112.5% utilization; raw 100 USD would be 25% and miss alert!)
        var customer = new Customer(customerId, companyId, "US Buyer") { CreditLimit = 400m };
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CL-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var officer = new IdentityUser(Guid.NewGuid(), "credit", "credit@company.my");
        officer.SetIsActive(true);

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var limitRepo = Substitute.For<IRepository<CustomerCreditLimit, Guid>>();
        limitRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CustomerCreditLimit>().AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var userRepo = Substitute.For<IRepository<IdentityUser, Guid>>();
        userRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { officer }.AsQueryable()));
        var emailSender = Substitute.For<IEmailSender>();
        var logger = Substitute.For<ILogger<CustomerCreditLimitSyncJob>>();

        var job = new CustomerCreditLimitSyncJob(custRepo, limitRepo, siRepo, userRepo, emailSender, logger);
        await job.ExecuteAsync(new CustomerCreditLimitSyncJobArgs { CompanyId = companyId });

        await emailSender.Received(1).SendAsync(
            "credit@company.my",
            Arg.Is<string>(s => s.Contains("CREDIT ALERT")),
            Arg.Is<string>(b => b.Contains("450.00")),
            true);
    }

    [Fact]
    public async Task SupplierDeliveryPerformance_GetReport_ConvertsFxTotalOrderValue()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var supplier = new Supplier(supplierId, companyId, "US Vendor");
        var usdPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-DEL-USD", today)
        {
            ExpectedDeliveryDate = today.AddDays(5),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPo.AddItem(itemId, "Import Material", 2m, 100m, 0m);
        usdPo.Submit();

        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPo }.AsQueryable()));
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));

        var svc = new SupplierDeliveryPerformanceAppService(poRepo, supplierRepo);
        var report = await svc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
        });

        report.Suppliers.ShouldHaveSingleItem();
        report.Suppliers[0].TotalOrderValue.ShouldBe(900m);
    }
}
