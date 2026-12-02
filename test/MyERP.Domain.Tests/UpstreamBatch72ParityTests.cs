using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 72:
/// - GrossProfitReportAppService converts FX PI/PO buying rates via ExchangeRate.
/// - SalesPersonCommissionSummaryAppService converts FX SO/SI NetAmount via ExchangeRate.
/// - SalesPersonWiseTransactionSummaryAppService converts FX SO/DN/SI Rate, BaseNetAmount, ContributionAmount.
/// </summary>
public class UpstreamBatch72ParityTests
{
    [Fact]
    public async Task GrossProfitReport_FxNonStockPurchaseInvoice_ConvertsLastNetPurchaseRateToBaseCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var customer = new Customer(customerId, companyId, "US Buyer");
        var serviceItem = new Item(itemId, companyId, "SVC-CLOUD", "Cloud License", ItemType.Service);

        // USD Purchase Invoice: 1 * 50 USD @ 4.5 = 225 MYR buying cost
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-GP-USD", today.AddDays(-2))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPi.AddItem(itemId, "Cloud License", 1m, 50m, 0m);
        usdPi.Submit();
        usdPi.Post();

        // USD Sales Invoice: 1 * 100 USD @ 4.5 = 450 MYR selling => 225 MYR gross profit (50%)
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-GP-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Cloud License", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetListAsync(Arg.Any<Expression<Func<Customer, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Customer> { customer }));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { serviceItem }));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(Arg.Any<Expression<Func<Warehouse, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse>()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetListAsync(Arg.Any<Expression<Func<PurchaseInvoice, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<PurchaseInvoice> { usdPi }));

        var svc = new GrossProfitReportAppService(
            siRepo, new GrossProfitService(null!), custRepo, itemRepo, whRepo, piRepo);

        var report = await svc.GetReportAsync(new GrossProfitRequestDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
        });

        report.TotalRevenue.ShouldBe(450m);
        report.TotalCost.ShouldBe(225m);
        report.GrossProfit.ShouldBe(225m);
        report.GrossProfitPercentage.ShouldBe(50m);
    }

    [Fact]
    public async Task SalesPersonCommissionSummary_FxSalesOrderAndInvoice_ConvertsNetAmountToBaseCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var spId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var customer = new Customer(customerId, companyId, "US Buyer");
        var sp = new SalesPerson(spId, "Alice");

        var usdSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-SP-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSo.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSo.Submit();

        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-SP-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export", 2m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var soEntry = new SalesTeamEntry(Guid.NewGuid(), spId, "SalesOrder", usdSo.Id, 100m, 450m, 5m);
        var siEntry = new SalesTeamEntry(Guid.NewGuid(), spId, "SalesInvoice", usdSi.Id, 100m, 900m, 5m);

        var teamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        teamRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { soEntry, siEntry }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSo }.AsQueryable()));
        var spRepo = Substitute.For<IRepository<SalesPerson, Guid>>();
        spRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sp }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var terrRepo = Substitute.For<IRepository<Territory, Guid>>();
        terrRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Territory>().AsQueryable()));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));

        var svc = new SalesPersonCommissionSummaryAppService(
            teamRepo, siRepo, soRepo, spRepo, custRepo, terrRepo, compRepo);

        var soReport = await svc.GetReportAsync(new GetSalesPersonCommissionSummaryInput
        {
            CompanyId = companyId,
            DocType = "Sales Order",
        });
        soReport.Rows.ShouldHaveSingleItem();
        soReport.Rows[0].NetAmount.ShouldBe(450m);
        soReport.TotalNetAmount.ShouldBe(450m);

        var siReport = await svc.GetReportAsync(new GetSalesPersonCommissionSummaryInput
        {
            CompanyId = companyId,
            DocType = "Sales Invoice",
        });
        siReport.Rows.ShouldHaveSingleItem();
        siReport.Rows[0].NetAmount.ShouldBe(900m);
        siReport.TotalNetAmount.ShouldBe(900m);
    }

    [Fact]
    public async Task SalesPersonWiseTransactionSummary_FxOrderDeliveryInvoice_ConvertsRateAndBaseNetAmount()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var spId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var customer = new Customer(customerId, companyId, "US Buyer");
        var sp = new SalesPerson(spId, "Alice");
        var item = new Item(itemId, companyId, "ITEM-EXP", "Export Widget", ItemType.Goods);

        var usdSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-TX-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSo.AddItem(itemId, "Export Widget", 2m, 100m, 0m);
        usdSo.Submit();

        var usdDn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-TX-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdDn.AddItem(itemId, "Export Widget", 2m, 100m, 0m);
        usdDn.Submit();

        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-TX-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export Widget", 2m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var entries = new[]
        {
            new SalesTeamEntry(Guid.NewGuid(), spId, "SalesOrder", usdSo.Id, 50m, 900m, 5m),
            new SalesTeamEntry(Guid.NewGuid(), spId, "DeliveryNote", usdDn.Id, 50m, 900m, 5m),
            new SalesTeamEntry(Guid.NewGuid(), spId, "SalesInvoice", usdSi.Id, 50m, 900m, 5m),
        };

        var teamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        teamRepo.GetQueryableAsync().Returns(Task.FromResult(entries.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSo }.AsQueryable()));
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.WithDetailsAsync(Arg.Any<Expression<Func<DeliveryNote, object>>[]>())
            .Returns(Task.FromResult(new[] { usdDn }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var terrRepo = Substitute.For<IRepository<Territory, Guid>>();
        terrRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Territory>().AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Warehouse>().AsQueryable()));
        var spRepo = Substitute.For<IRepository<SalesPerson, Guid>>();
        spRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sp }.AsQueryable()));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));

        var svc = new SalesPersonWiseTransactionSummaryAppService(
            teamRepo, siRepo, soRepo, dnRepo, itemRepo, custRepo, terrRepo, whRepo, spRepo, compRepo);

        foreach (var dt in new[] { "Sales Order", "Delivery Note", "Sales Invoice" })
        {
            var report = await svc.GetReportAsync(new GetSalesPersonWiseTransactionSummaryInput
            {
                CompanyId = companyId,
                DocType = dt,
            });
            report.Rows.ShouldHaveSingleItem();
            report.Rows[0].Rate.ShouldBe(450m);
            report.Rows[0].BaseNetAmount.ShouldBe(900m);
            report.Rows[0].ContributionAmount.ShouldBe(450m);
        }
    }
}
