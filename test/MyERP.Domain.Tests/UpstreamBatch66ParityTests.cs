using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Workflow.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 66:
/// - CustomerAppService.GetCustomerOverviewAsync converts FX position, trend, ageing,
///   pipeline (delivery/billing), and unallocated advances to company currency.
/// - DashboardAppService widgets (TopDebtors, UpcomingPaymentDues, ProfitMarginTrend,
///   DeliveryDueAlerts, SupplierPerformanceWidget) convert FX amounts via ExchangeRate.
/// </summary>
public class UpstreamBatch66ParityTests
{
    [Fact]
    public async Task CustomerAppService_GetCustomerOverview_ConvertsFxTotalsToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var customer = new Customer(customerId, companyId, "US Buyer") { CreditLimit = 1000m };

        // USD Sales Invoice: 100 USD @ 4.5 = 450 MYR; 20 USD paid; 80 USD outstanding = 360 MYR (36.0% of 1000 MYR limit)
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-OV-USD", today)
        {
            DueDate = today.AddDays(-5),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export Product", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        // USD Sales Order: 200 USD @ 4.5 = 900 MYR pending delivery & billing
        var usdSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-OV-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSo.AddItem(itemId, "Export Order", 2m, 100m, 0m);
        usdSo.Submit();

        // USD PaymentEntry (Receive): 50 USD @ 4.5 => 225 MYR unallocated advance
        var usdPe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Receive, today, 50m, Guid.NewGuid(), Guid.NewGuid())
        {
            PaymentNumber = "PE-OV-CUST-USD",
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            PartyType = "Customer",
            PartyId = customerId,
        };
        usdPe.Submit();

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetAsync(customerId).Returns(Task.FromResult(customer));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId).Returns(Task.FromResult(company));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));

        var creditLimitRepo = Substitute.For<IRepository<CustomerCreditLimit, Guid>>();
        creditLimitRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CustomerCreditLimit>().AsQueryable()));

        var quoteRepo = Substitute.For<IRepository<Quotation, Guid>>();
        quoteRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Quotation>().AsQueryable()));

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSo }.AsQueryable()));

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPe }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IRepository<CustomerCreditLimit, Guid>>().Returns(creditLimitRepo);
        lazy.LazyGetRequiredService<IRepository<Quotation, Guid>>().Returns(quoteRepo);
        lazy.LazyGetRequiredService<IRepository<SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);

        var svc = new CustomerAppService(customerRepo) { LazyServiceProvider = lazy };
        var overview = await svc.GetCustomerOverviewAsync(new GetCustomerOverviewInputDto
        {
            CustomerId = customerId,
            CompanyId = companyId,
            Period = "Last 12 months",
        });

        overview.Position.NetSales.Value.ShouldBe(450m);
        overview.Position.Outstanding.Value.ShouldBe(360m);
        overview.Position.Overdue.Value.ShouldBe(360m);
        overview.Position.Credit.UsedPct.ShouldBe(36.0m);
        overview.Ageing.Total.ShouldBe(360m);
        overview.Ageing.Overdue.ShouldBe(360m);
        overview.Pipeline.Delivery.Value.ShouldBe(900m);
        overview.Pipeline.Billing.Value.ShouldBe(900m);
        overview.Pipeline.Invoices.Value.ShouldBe(360m);
        overview.UnallocatedAdvances.ShouldBe(225m);
    }

    [Fact]
    public async Task DashboardAppService_Widgets_ConvertFxAmountsToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var usdCustomerId = Guid.NewGuid();
        var myrCustomerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var usdCustomer = new Customer(usdCustomerId, companyId, "US Buyer");
        var myrCustomer = new Customer(myrCustomerId, companyId, "Local Buyer");
        var supplier = new Supplier(supplierId, companyId, "US Supplier");

        // USD SI due in 3 days: 100 USD @ 4.5 = 450 MYR net; 20 paid => 80 USD = 360 MYR outstanding; COGS = 270 MYR (40% margin)
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, usdCustomerId, "SI-DASH-USD", today)
        {
            DueDate = today.AddDays(3),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export Widget", 1m, 100m, 0m);
        usdSi.Items.Single().ValuationRate = 270m;
        usdSi.Submit();
        usdSi.Post();

        // MYR SI: 200 MYR outstanding (ranks below USD customer's 360 MYR)
        var myrSi = new SalesInvoice(Guid.NewGuid(), companyId, myrCustomerId, "SI-DASH-MYR", today.AddMonths(-2))
        {
            DueDate = today.AddDays(20),
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
        };
        myrSi.AddItem(itemId, "Local Widget", 1m, 200m, 0m);
        myrSi.Submit();
        myrSi.Post();

        // USD PI overdue by 2 days: 50 USD @ 4.5 = 225 MYR payable overdue
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-DASH-USD", today.AddDays(-10))
        {
            DueDate = today.AddDays(-2),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPi.AddItem(itemId, "Import Part", 1m, 50m, 0m);
        usdPi.Submit();
        usdPi.Post();

        // Overdue USD PO: 200 USD @ 4.5 = 900 MYR
        var usdPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-DASH-USD", today.AddDays(-5))
        {
            ExpectedDeliveryDate = today.AddDays(-1),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPo.AddItem(itemId, "Import Machine", 2m, 100m, 0m);
        usdPo.Submit();

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdCustomer, myrCustomer }.AsQueryable()));
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi, myrSi }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPo }.AsQueryable()));
        var einvRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        var approvalRepo = Substitute.For<IRepository<ApprovalRequest, Guid>>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>().Returns(poRepo);
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);

        var svc = new DashboardAppService(
            customerRepo, supplierRepo, itemRepo, binRepo, siRepo, piRepo, poRepo, einvRepo, approvalRepo)
        {
            LazyServiceProvider = lazy,
        };

        var debtors = await svc.GetTopDebtorsAsync(companyId);
        debtors.Count.ShouldBe(2);
        debtors[0].CustomerId.ShouldBe(usdCustomerId);
        debtors[0].TotalOutstanding.ShouldBe(360m);
        debtors[1].CustomerId.ShouldBe(myrCustomerId);
        debtors[1].TotalOutstanding.ShouldBe(200m);

        var dues = await svc.GetUpcomingPaymentDuesAsync(companyId);
        dues.ReceivablesDueIn7Days.ShouldBe(360m);
        dues.ReceivablesDueIn30Days.ShouldBe(560m);
        dues.PayablesOverdue.ShouldBe(225m);

        var margins = await svc.GetProfitMarginTrendAsync(companyId);
        var currentMonth = margins.Last();
        currentMonth.Revenue.ShouldBe(450m);
        currentMonth.Cost.ShouldBe(270m);
        currentMonth.GrossProfit.ShouldBe(180m);
        currentMonth.MarginPercentage.ShouldBe(40m);

        var alerts = await svc.GetDeliveryDueAlertsAsync(companyId);
        alerts.OverdueCount.ShouldBe(1);
        alerts.OverdueTotalValue.ShouldBe(900m);

        var perf = await svc.GetSupplierPerformanceWidgetAsync(companyId);
        perf.Suppliers.ShouldHaveSingleItem();
        perf.Suppliers[0].TotalValue.ShouldBe(900m);
    }
}
