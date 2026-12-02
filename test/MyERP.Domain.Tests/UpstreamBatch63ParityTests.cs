using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 63:
/// - StatementOfAccountsAppService uses Math.Abs for negative-GrandTotal return credit/debit notes
///   (no double-negation) and converts multi-currency invoice amounts via ExchangeRate to align with
///   company-currency payment settlements.
/// - PurchaseAnalyticsAppService and SalesAnalyticsAppService convert invoice GrandTotal via ExchangeRate.
/// </summary>
public class UpstreamBatch63ParityTests
{
    [Fact]
    public async Task StatementOfAccounts_CustomerAndSupplier_HandleNegativeReturnsAndFxRates()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var fromDate = new DateTime(2026, 6, 1);
        var toDate = new DateTime(2026, 6, 30);

        // Prior USD Sales Invoice: 100 USD * 4.5 = 450 MYR
        var priorSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-PRIOR-USD", new DateTime(2026, 5, 10))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        priorSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        priorSi.Submit();
        priorSi.Post();

        // Prior USD Credit Note (IsReturn = true -> GrandTotal = -20 USD * 4.5 = -90 MYR -> reduces opening balance to 360 MYR)
        var priorCn = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-PRIOR-CN", new DateTime(2026, 5, 15))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            IsReturn = true,
        };
        priorCn.AddItem(itemId, "Return", -1m, 20m, 0m);
        priorCn.Submit();
        priorCn.Post();

        // In-period USD Credit Note (-10 USD * 4.5 = -45 MYR -> closing balance 315 MYR)
        var periodCn = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-PERIOD-CN", new DateTime(2026, 6, 10))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            IsReturn = true,
        };
        periodCn.AddItem(itemId, "Return", -1m, 10m, 0m);
        periodCn.Submit();
        periodCn.Post();

        // Prior USD Purchase Invoice: 200 USD * 4.5 = 900 MYR
        var priorPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-PRIOR-USD", new DateTime(2026, 5, 10))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        priorPi.AddItem(itemId, "Import", 2m, 100m, 0m);
        priorPi.Submit();
        priorPi.Post();

        // Prior USD Debit Note (IsReturn = true -> GrandTotal = -50 USD * 4.5 = -225 MYR -> reduces opening AP to 675 MYR)
        var priorDn = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-PRIOR-DN", new DateTime(2026, 5, 18))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            IsReturn = true,
        };
        priorDn.AddItem(itemId, "Return", -1m, 50m, 0m);
        priorDn.Submit();
        priorDn.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { priorSi, priorCn, periodCn }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { priorPi, priorDn }.AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Customer(customerId, companyId, "USD Buyer") }.AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Supplier(supplierId, companyId, "USD Vendor") }.AsQueryable()));

        var svc = new StatementOfAccountsAppService(siRepo, piRepo, peRepo, custRepo, supRepo);

        // 1) Customer statement: opening 450 - 90 = 360, period credit 45, closing 315
        var custStmt = await svc.GetCustomerStatementAsync(customerId, companyId, fromDate, toDate);
        custStmt.OpeningBalance.ShouldBe(360m);
        custStmt.TotalCredit.ShouldBe(45m);
        custStmt.ClosingBalance.ShouldBe(315m);

        // 2) Supplier statement: opening 900 - 225 = 675
        var supStmt = await svc.GetSupplierStatementAsync(supplierId, companyId, fromDate, toDate);
        supStmt.OpeningBalance.ShouldBe(675m);
        supStmt.ClosingBalance.ShouldBe(675m);

        // 3) ProcessBatchStatementAsync (Customer + Supplier): no double-negation on returns, FX applied
        var batchCust = await svc.ProcessBatchStatementAsync(new BatchStatementOfAccountsInput
        {
            CompanyId = companyId,
            PartyType = "Customer",
            FromDate = fromDate,
            ToDate = toDate,
            IncludeAging = true,
        });
        batchCust.Statements.ShouldHaveSingleItem();
        batchCust.Statements[0].OpeningBalance.ShouldBe(360m);
        batchCust.Statements[0].InvoicedAmount.ShouldBe(-45m);
        batchCust.Statements[0].ClosingBalance.ShouldBe(315m);

        var batchSup = await svc.ProcessBatchStatementAsync(new BatchStatementOfAccountsInput
        {
            CompanyId = companyId,
            PartyType = "Supplier",
            FromDate = fromDate,
            ToDate = toDate,
            IncludeAging = true,
        });
        batchSup.Statements.ShouldHaveSingleItem();
        batchSup.Statements[0].OpeningBalance.ShouldBe(675m);
        batchSup.Statements[0].ClosingBalance.ShouldBe(675m);
    }

    [Fact]
    public async Task PurchaseAnalytics_AndSalesAnalytics_ConvertFxToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var fromDate = new DateTime(2026, 6, 1);
        var toDate = new DateTime(2026, 6, 30);

        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-ANA-USD", new DateTime(2026, 6, 10))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPi.AddItem(itemId, "Import", 1m, 100m, 0m); // 450 MYR
        usdPi.Submit();
        usdPi.Post();

        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-ANA-USD", new DateTime(2026, 6, 12))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export", 2m, 100m, 0m); // 900 MYR
        usdSi.Submit();
        usdSi.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Supplier(supplierId, companyId, "USD Vendor") }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Item>().AsQueryable()));

        var purchaseAnalytics = new PurchaseAnalyticsAppService(piRepo, supRepo, itemRepo);
        var piReport = await purchaseAnalytics.GetReportAsync(new PurchaseAnalyticsRequestDto
        {
            CompanyId = companyId,
            FromDate = fromDate,
            ToDate = toDate,
            GroupBy = AnalyticsGroupBy.Customer,
            PeriodType = AnalyticsPeriodType.Monthly,
            ValueField = "Amount",
        });
        piReport.GrandTotal.ShouldBe(450m);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Customer(customerId, companyId, "USD Buyer") }.AsQueryable()));

        var salesAnalytics = new SalesAnalyticsAppService(siRepo, custRepo, itemRepo);
        var siReport = await salesAnalytics.GetReportAsync(new SalesAnalyticsRequestDto
        {
            CompanyId = companyId,
            FromDate = fromDate,
            ToDate = toDate,
            GroupBy = AnalyticsGroupBy.Customer,
            PeriodType = AnalyticsPeriodType.Monthly,
            ValueField = "Amount",
        });
        siReport.GrandTotal.ShouldBe(900m);
    }
}
