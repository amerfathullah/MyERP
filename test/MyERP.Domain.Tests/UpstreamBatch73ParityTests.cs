using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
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
/// Parity tests for Batch 73:
/// - SalesPersonTargetVarianceAppService converts FX SO/SI achieved amounts via ExchangeRate.
/// - CustomerLedgerSummaryAppService &amp; SupplierLedgerSummaryAppService convert FX invoice
///   amounts via ExchangeRate when BaseGrandTotal is zero.
/// </summary>
public class UpstreamBatch73ParityTests
{
    [Fact]
    public async Task SalesPersonTargetVariance_FxSalesOrderAndInvoice_ConvertsAchievedAmountToBaseCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var spId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var sp = new SalesPerson(spId, "Alice");
        var item = new Item(itemId, companyId, "ITEM-TV", "Export Widget", ItemType.Goods);

        var usdSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-TV-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSo.AddItem(itemId, "Export Widget", 1m, 100m, 0m);
        usdSo.Submit();

        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-TV-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export Widget", 2m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var entries = new[]
        {
            new SalesTeamEntry(Guid.NewGuid(), spId, "SalesOrder", usdSo.Id, 100m, 450m, 5m),
            new SalesTeamEntry(Guid.NewGuid(), spId, "SalesInvoice", usdSi.Id, 100m, 900m, 5m),
        };

        var spRepo = Substitute.For<IRepository<SalesPerson, Guid>>();
        spRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesPerson, object>>[]>())
            .Returns(Task.FromResult(new[] { sp }.AsQueryable()));
        var teamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        teamRepo.GetQueryableAsync().Returns(Task.FromResult(entries.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSo }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<ItemGroup>().AsQueryable()));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));

        var svc = new SalesPersonTargetVarianceAppService(
            spRepo, teamRepo, siRepo, soRepo, itemRepo, igRepo, fyRepo, compRepo);

        var soReport = await svc.GetReportAsync(new GetSalesPersonTargetVarianceInput
        {
            CompanyId = companyId,
            DocType = "Sales Order",
            TargetOn = "Amount",
            FromDate = today.AddDays(-1),
            ToDate = today,
        });
        soReport.Rows.ShouldHaveSingleItem();
        soReport.Rows[0].Achieved.ShouldBe(450m);

        var siReport = await svc.GetReportAsync(new GetSalesPersonTargetVarianceInput
        {
            CompanyId = companyId,
            DocType = "Sales Invoice",
            TargetOn = "Amount",
            FromDate = today.AddDays(-1),
            ToDate = today,
        });
        siReport.Rows.ShouldHaveSingleItem();
        siReport.Rows[0].Achieved.ShouldBe(900m);
    }

    [Fact]
    public async Task CustomerAndSupplierLedgerSummary_FxInvoices_ConvertViaExchangeRateWhenBaseTotalZero()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.Today;
        var fromDate = today.AddDays(-5);

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var customer = new Customer(customerId, companyId, "US Buyer");
        var supplier = new Supplier(supplierId, companyId, "US Vendor");

        // Prior USD SI: 100 USD @ 4.5 = 450 MYR opening (BaseGrandTotal left 0)
        var priorSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CLS-OPEN", fromDate.AddDays(-5))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        priorSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        priorSi.Submit();
        priorSi.Post();

        // Period USD SI: 200 USD @ 4.5 = 900 MYR invoiced
        var periodSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CLS-PER", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        periodSi.AddItem(itemId, "Export", 2m, 100m, 0m);
        periodSi.Submit();
        periodSi.Post();

        // Period USD customer receipt: 100 USD @ 4.5 = 450 MYR paid => closing = 450 + 900 - 450 = 900 MYR
        var custPay = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Receive, today, 100m, Guid.NewGuid(), Guid.NewGuid())
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            PartyType = "Customer",
            PartyId = customerId,
        };
        custPay.Submit();

        // Prior USD PI: 100 USD @ 4.5 = 450 MYR opening
        var priorPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-SLS-OPEN", fromDate.AddDays(-5))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        priorPi.AddItem(itemId, "Import", 1m, 100m, 0m);
        priorPi.Submit();
        priorPi.Post();

        // Period USD PI: 200 USD @ 4.5 = 900 MYR invoiced
        var periodPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-SLS-PER", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        periodPi.AddItem(itemId, "Import", 2m, 100m, 0m);
        periodPi.Submit();
        periodPi.Post();

        // Period USD supplier payment: 100 USD @ 4.5 = 450 MYR paid => closing = 900 MYR
        var suppPay = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Pay, today, 100m, Guid.NewGuid(), Guid.NewGuid())
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            PartyType = "Supplier",
            PartyId = supplierId,
        };
        suppPay.Submit();

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { priorSi, periodSi }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { priorPi, periodPi }.AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { custPay, suppPay }.AsQueryable()));
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));

        var clsSvc = new CustomerLedgerSummaryAppService(custRepo, siRepo, peRepo, jeRepo, compRepo);
        var clsReport = await clsSvc.GetReportAsync(new CustomerLedgerSummaryRequestDto
        {
            CompanyId = companyId,
            FromDate = fromDate,
            ToDate = today,
        });
        clsReport.Rows.ShouldHaveSingleItem();
        clsReport.Rows[0].OpeningBalance.ShouldBe(450m);
        clsReport.Rows[0].InvoicedAmount.ShouldBe(900m);
        clsReport.Rows[0].PaidAmount.ShouldBe(450m);
        clsReport.Rows[0].ClosingBalance.ShouldBe(900m);

        var slsSvc = new SupplierLedgerSummaryAppService(suppRepo, piRepo, peRepo, jeRepo, compRepo);
        var slsReport = await slsSvc.GetReportAsync(new SupplierLedgerSummaryRequestDto
        {
            CompanyId = companyId,
            FromDate = fromDate,
            ToDate = today,
        });
        slsReport.Rows.ShouldHaveSingleItem();
        slsReport.Rows[0].OpeningBalance.ShouldBe(450m);
        slsReport.Rows[0].InvoicedAmount.ShouldBe(900m);
        slsReport.Rows[0].PaidAmount.ShouldBe(450m);
        slsReport.Rows[0].ClosingBalance.ShouldBe(900m);
    }
}
