using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 71:
/// - CashFlowForecastAppService converts FX inflows and outflows to company currency via ExchangeRate.
/// - TerritoryWiseSalesAppService converts FX OrderAmount and BillingAmount via ExchangeRate.
/// - SalesCommissionReportAppService converts FX TotalRevenue via ExchangeRate.
/// - SalesPipelineAppService converts FX Opportunity amounts via ConversionRate.
/// </summary>
public class UpstreamBatch71ParityTests
{
    [Fact]
    public async Task CashFlowForecast_GetForecast_ConvertsFxInflowsAndOutflows()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var customer = new Customer(customerId, companyId, "US Buyer");
        var supplier = new Supplier(supplierId, companyId, "US Vendor");

        // 80 USD @ 4.5 = 360 MYR inflow
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CF-USD", today)
        {
            DueDate = today.AddDays(5),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        // 50 USD @ 4.5 = 225 MYR outflow
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-CF-USD", today)
        {
            DueDate = today.AddDays(10),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPi.AddItem(itemId, "Import", 1m, 50m, 0m);
        usdPi.Submit();
        usdPi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));
        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Account>()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));

        var svc = new CashFlowForecastAppService(siRepo, piRepo, jeRepo, accRepo, custRepo, suppRepo);
        var forecast = await svc.GetForecastAsync(new CashFlowForecastRequestDto
        {
            CompanyId = companyId,
            AsOfDate = today,
            ForecastDays = 30,
        });

        forecast.TotalExpectedInflows.ShouldBe(360m);
        forecast.TotalExpectedOutflows.ShouldBe(225m);
        forecast.NetCashFlow.ShouldBe(135m);
    }

    [Fact]
    public async Task TerritoryWiseSales_GetReport_ConvertsFxOrderAndBillingAmounts()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var territory = new Territory(Guid.NewGuid(), "Export");

        var opp = new Opportunity(Guid.NewGuid(), companyId, "OPP-EXP-1", "US Deal")
        {
            Territory = "Export",
            OpportunityAmount = 100m,
            ConversionRate = 4.5m,
        };

        var quote = new Quotation(Guid.NewGuid(), companyId, customerId, "QTN-EXP-1", today)
        {
            OpportunityId = opp.Id,
        };
        quote.AddItem(itemId, "Export", 1m, 450m, 0m);

        var usdSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-EXP-USD", today)
        {
            QuotationId = quote.Id,
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSo.AddItem(itemId, "Export", 1m, 100m, 0m);
        var soItemId = usdSo.Items.Single().Id;

        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-EXP-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Items.Single().SalesOrderItemId = soItemId;

        var territoryRepo = Substitute.For<IRepository<Territory, Guid>>();
        territoryRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { territory }.AsQueryable()));
        var oppRepo = Substitute.For<IRepository<Opportunity, Guid>>();
        oppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { opp }.AsQueryable()));
        var quoteRepo = Substitute.For<IRepository<Quotation, Guid>>();
        quoteRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { quote }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSo }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));

        var svc = new TerritoryWiseSalesAppService(territoryRepo, oppRepo, quoteRepo, soRepo, siRepo, companyRepo);
        var report = await svc.GetReportAsync(new GetTerritoryWiseSalesInput { CompanyId = companyId });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].OpportunityAmount.ShouldBe(450m);
        report.Rows[0].OrderAmount.ShouldBe(450m);
        report.Rows[0].BillingAmount.ShouldBe(450m);
        report.TotalOrderAmount.ShouldBe(450m);
        report.TotalBillingAmount.ShouldBe(450m);
    }

    [Fact]
    public async Task SalesCommissionReport_GetReport_ConvertsFxTotalRevenue()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-COMM-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var teamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        teamRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesTeamEntry>().AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));

        var svc = new SalesCommissionReportAppService(teamRepo, siRepo);
        var report = await svc.GetReportAsync(companyId, today.AddDays(-1), today);

        report.TotalRevenue.ShouldBe(450m);
        report.InvoiceCount.ShouldBe(1);
    }

    [Fact]
    public async Task SalesPipeline_GetPipelineData_ConvertsFxOpportunityAmountsViaConversionRate()
    {
        var companyId = Guid.NewGuid();

        var openOpp = new Opportunity(Guid.NewGuid(), companyId, "OPP-OPEN-USD", "US Proposal")
        {
            OpportunityAmount = 100m,
            ConversionRate = 4.5m,
            Probability = 50,
            SalesStage = "Proposal",
        };
        var wonOpp = new Opportunity(Guid.NewGuid(), companyId, "OPP-WON-USD", "US Closed Won")
        {
            OpportunityAmount = 200m,
            ConversionRate = 4.5m,
            Probability = 100,
        };
        wonOpp.Convert();

        var leadRepo = Substitute.For<IRepository<Lead, Guid>>();
        leadRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Lead>().AsQueryable()));
        var oppRepo = Substitute.For<IRepository<Opportunity, Guid>>();
        oppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { openOpp, wonOpp }.AsQueryable()));
        var qtnRepo = Substitute.For<IRepository<Quotation, Guid>>();
        qtnRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Quotation>().AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesOrder>().AsQueryable()));
        var stageRepo = Substitute.For<IRepository<SalesStage, Guid>>();
        stageRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesStage>().AsQueryable()));

        var svc = new SalesPipelineAppService(leadRepo, oppRepo, qtnRepo, soRepo, stageRepo);
        var pipeline = await svc.GetPipelineDataAsync(companyId);

        pipeline.OpenOpportunitiesAmount.ShouldBe(450m);
        pipeline.WeightedPipelineValue.ShouldBe(225m);
        pipeline.WonAmount.ShouldBe(900m);
        pipeline.StageBreakdown.ShouldHaveSingleItem();
        pipeline.StageBreakdown[0].TotalAmount.ShouldBe(450m);
        pipeline.StageBreakdown[0].WeightedAmount.ShouldBe(225m);
    }
}
