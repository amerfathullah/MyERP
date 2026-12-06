using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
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
/// Parity tests for Batch 75:
/// - DashboardAppService converts FX amounts via ExchangeRate in FinancialKpis, OverdueAlerts,
///   TodaysActivity (TotalCollected via effective source FX rate), AgingSummaryWidget,
///   CashFlowSnapshot, and DeliveryDueAlerts order rows.
/// - SalesAnalyticsAppService and PurchaseAnalyticsAppService convert FX item amounts via
///   ExchangeRate for GroupBy.Item and GroupBy.ItemGroup.
/// </summary>
public class UpstreamBatch75ParityTests
{
    [Fact]
    public async Task DashboardAppService_KpisAlertsAgingCashFlowAndActivity_ConvertFxAmountsToBase()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var today = now.Date;
        var monthStart = new DateTime(now.Year, now.Month, 1);
        var prevMonthDate = monthStart.AddDays(-5);

        var customer = new Customer(customerId, companyId, "US Buyer");
        var supplier = new Supplier(supplierId, companyId, "US Vendor");

        // Current month USD SI: 100 USD @ 4.5 = 450 MYR; 20 paid => 80 USD = 360 MYR outstanding, due in 5 days
        var currSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-B75-CURR", monthStart.AddDays(1))
        {
            DueDate = today.AddDays(5),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        currSi.AddItem(itemId, "Export Widget", 1m, 100m, 0m);
        currSi.Submit();
        currSi.Post();

        // Previous month overdue USD SI: 50 USD @ 4.0 = 200 MYR, overdue by 45 days (31-60 bucket)
        var prevSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-B75-PREV", prevMonthDate)
        {
            DueDate = today.AddDays(-45),
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        prevSi.AddItem(itemId, "Export Widget", 1m, 50m, 0m);
        prevSi.Submit();
        prevSi.Post();

        // Current month USD PI: 40 USD @ 4.5 = 180 MYR, due in 10 days
        var currPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-B75-CURR", monthStart.AddDays(1))
        {
            DueDate = today.AddDays(10),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        currPi.AddItem(itemId, "Import Part", 1m, 40m, 0m);
        currPi.Submit();
        currPi.Post();

        // Overdue USD PI: 30 USD @ 4.5 = 135 MYR, overdue by 10 days (0-30 bucket)
        var overduePi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-B75-OVD", prevMonthDate)
        {
            DueDate = today.AddDays(-10),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        overduePi.AddItem(itemId, "Import Part", 1m, 30m, 0m);
        overduePi.Submit();
        overduePi.Post();

        // Today's posted Receive PaymentEntry: 100 USD @ SourceExchangeRate 4.5 = 450 MYR collected
        var fxPayment = new PaymentEntry(
            Guid.NewGuid(), companyId, PaymentType.Receive, today, 100m, Guid.NewGuid(), Guid.NewGuid())
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            SourceExchangeRate = 4.5m,
            TargetExchangeRate = 1m,
            CreationTime = today.AddHours(1),
        };
        fxPayment.Submit();
        fxPayment.Post();

        // Overdue & upcoming USD POs: 200 USD @ 4.5 = 900 MYR and 100 USD @ 4.5 = 450 MYR
        var overduePo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-B75-OVD", today.AddDays(-5))
        {
            ExpectedDeliveryDate = today.AddDays(-2),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        overduePo.AddItem(itemId, "Import Machine", 2m, 100m, 0m);
        overduePo.Submit();

        var upcomingPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-B75-UPC", today)
        {
            ExpectedDeliveryDate = today.AddDays(3),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        upcomingPo.AddItem(itemId, "Import Machine", 1m, 100m, 0m);
        upcomingPo.Submit();

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { currSi, prevSi }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { currPi, overduePi }.AsQueryable()));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { overduePo, upcomingPo }.AsQueryable()));
        var einvRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        var approvalRepo = Substitute.For<IRepository<ApprovalRequest, Guid>>();
        approvalRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<ApprovalRequest>().AsQueryable()));
        var approvalRuleRepo = Substitute.For<IRepository<ApprovalRule, Guid>>();
        approvalRuleRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<ApprovalRule>().AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fxPayment }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesOrder>().AsQueryable()));
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<DeliveryNote>().AsQueryable()));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseReceipt>().AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<ApprovalRequest, Guid>>().Returns(approvalRepo);
        lazy.LazyGetRequiredService<IRepository<ApprovalRule, Guid>>().Returns(approvalRuleRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazy.LazyGetRequiredService<IRepository<SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>().Returns(dnRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseReceipt, Guid>>().Returns(prRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>().Returns(poRepo);
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);

        var svc = new DashboardAppService(
            customerRepo, supplierRepo, itemRepo, binRepo, siRepo, piRepo, poRepo, einvRepo, approvalRepo)
        {
            LazyServiceProvider = lazy,
        };

        // 1. Financial KPIs
        var kpis = await svc.GetFinancialKpisAsync(companyId);
        kpis.MonthlyRevenue.ShouldBe(450m);
        kpis.MonthlyExpenses.ShouldBe(180m);
        kpis.NetProfit.ShouldBe(270m);
        kpis.ArOutstanding.ShouldBe(560m); // 360 + 200
        kpis.ApOutstanding.ShouldBe(315m); // 180 + 135
        kpis.RevenueGrowth.ShouldBe(125m); // (450 - 200) / 200 * 100

        // 2. Overdue Alerts
        var alerts = await svc.GetOverdueAlertsAsync(companyId);
        alerts.OverdueReceivableAmount.ShouldBe(200m);
        alerts.OverduePayableAmount.ShouldBe(135m);

        // 3. Today's Activity (TotalCollected in base currency)
        var activity = await svc.GetTodaysActivityAsync(companyId);
        activity.TotalCollected.ShouldBe(450m);

        // 4. Aging Summary Widget
        var aging = await svc.GetAgingSummaryWidgetAsync(companyId);
        aging.Receivables.Current.ShouldBe(360m);
        aging.Receivables.ThirtyOneToSixty.ShouldBe(200m);
        aging.Receivables.Total.ShouldBe(560m);
        aging.Payables.Current.ShouldBe(315m); // 180 (future => 0 days) + 135 (10 days overdue)
        aging.Payables.Total.ShouldBe(315m);

        // 5. Cash Flow Snapshot
        var cashFlow = await svc.GetCashFlowSnapshotAsync(companyId);
        cashFlow.ExpectedInflows30Days.ShouldBe(360m);
        cashFlow.ExpectedOutflows30Days.ShouldBe(180m);
        cashFlow.NetCashFlow30Days.ShouldBe(180m);
        cashFlow.OverdueReceivables.ShouldBe(200m);
        cashFlow.OverduePayables.ShouldBe(135m);

        // 6. Delivery Due Alerts row GrandTotals
        var dueAlerts = await svc.GetDeliveryDueAlertsAsync(companyId);
        dueAlerts.OverdueTotalValue.ShouldBe(900m);
        dueAlerts.OverdueOrders.ShouldHaveSingleItem().GrandTotal.ShouldBe(900m);
        dueAlerts.UpcomingOrders.ShouldHaveSingleItem().GrandTotal.ShouldBe(450m);
    }

    [Fact]
    public async Task SalesAndPurchaseAnalytics_GroupByItemAndItemGroup_ConvertFxAmountsToBase()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;
        var from = new DateTime(today.Year, today.Month, 1);
        var to = from.AddMonths(1).AddDays(-1);

        var customer = new Customer(customerId, companyId, "US Buyer");
        var supplier = new Supplier(supplierId, companyId, "US Vendor");
        var item = new Item(itemId, companyId, "ITEM-FX", "FX Widget", ItemType.Goods)
        {
            ItemGroup = "Export Goods",
        };

        // USD SI: 2 * 100 USD @ 4.5 = 900 MYR
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-ANL-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "FX Widget", 2m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        // USD PI: 3 * 50 USD @ 4.0 = 600 MYR
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-ANL-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        usdPi.AddItem(itemId, "FX Widget", 3m, 50m, 0m);
        usdPi.Submit();
        usdPi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));

        var salesSvc = new SalesAnalyticsAppService(siRepo, custRepo, itemRepo);
        var salesByItem = await salesSvc.GetReportAsync(new SalesAnalyticsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
            PeriodType = AnalyticsPeriodType.Monthly,
            GroupBy = AnalyticsGroupBy.Item,
        });
        salesByItem.GrandTotal.ShouldBe(900m);
        salesByItem.Rows.ShouldHaveSingleItem().Total.ShouldBe(900m);

        var salesByGroup = await salesSvc.GetReportAsync(new SalesAnalyticsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
            PeriodType = AnalyticsPeriodType.Monthly,
            GroupBy = AnalyticsGroupBy.ItemGroup,
        });
        salesByGroup.GrandTotal.ShouldBe(900m);
        salesByGroup.Rows.ShouldHaveSingleItem().Total.ShouldBe(900m);

        var purchaseSvc = new PurchaseAnalyticsAppService(piRepo, supRepo, itemRepo);
        var purchaseByItem = await purchaseSvc.GetReportAsync(new PurchaseAnalyticsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
            PeriodType = AnalyticsPeriodType.Monthly,
            GroupBy = AnalyticsGroupBy.Item,
        });
        purchaseByItem.GrandTotal.ShouldBe(600m);
        purchaseByItem.Rows.ShouldHaveSingleItem().Total.ShouldBe(600m);

        var purchaseByGroup = await purchaseSvc.GetReportAsync(new PurchaseAnalyticsRequestDto
        {
            CompanyId = companyId,
            FromDate = from,
            ToDate = to,
            PeriodType = AnalyticsPeriodType.Monthly,
            GroupBy = AnalyticsGroupBy.ItemGroup,
        });
        purchaseByGroup.GrandTotal.ShouldBe(600m);
        purchaseByGroup.Rows.ShouldHaveSingleItem().Total.ShouldBe(600m);
    }
}
