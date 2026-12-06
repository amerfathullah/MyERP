using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 85:
/// - SalesPipelineAppService.GetTopOpportunitiesAsync converts FX OpportunityAmount via
///   ConversionRate before ranking by weighted value and reporting Amount/WeightedAmount.
/// - SalesPipelineAppService.GetLostOpportunityReportAsync converts FX OpportunityAmount
///   via ConversionRate to company base currency.
/// </summary>
public class UpstreamBatch85ParityTests
{
    [Fact]
    public async Task GetTopOpportunities_RanksAndReportsInCompanyBaseCurrency()
    {
        var companyId = Guid.NewGuid();

        // 10,000 USD @ 4.5 = 45,000 MYR, 50% => 22,500 MYR weighted (must rank #1)
        var usdOpp = new Opportunity(Guid.NewGuid(), companyId, "OPP-USD-85", "US Enterprise Deal")
        {
            SalesStage = "Proposal",
            OpportunityAmount = 10000m,
            ConversionRate = 4.5m,
            Probability = 50,
        };

        // 20,000 MYR @ 1.0 = 20,000 MYR, 50% => 10,000 MYR weighted (ranks #2)
        var myrOpp = new Opportunity(Guid.NewGuid(), companyId, "OPP-MYR-85", "Local Deal")
        {
            SalesStage = "Proposal",
            OpportunityAmount = 20000m,
            ConversionRate = 1.0m,
            Probability = 50,
        };

        var oppRepo = Substitute.For<IRepository<Opportunity, Guid>>();
        oppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { myrOpp, usdOpp }.AsQueryable()));

        var svc = new SalesPipelineAppService(
            Substitute.For<IRepository<Lead, Guid>>(),
            oppRepo,
            Substitute.For<IRepository<Quotation, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<SalesStage, Guid>>());

        var top = await svc.GetTopOpportunitiesAsync(companyId, maxCount: 2);

        top.Count.ShouldBe(2);
        top[0].Id.ShouldBe(usdOpp.Id);
        top[0].Amount.ShouldBe(45000m);
        top[0].WeightedAmount.ShouldBe(22500m);
        top[1].Id.ShouldBe(myrOpp.Id);
        top[1].Amount.ShouldBe(20000m);
        top[1].WeightedAmount.ShouldBe(10000m);
    }

    [Fact]
    public async Task GetLostOpportunityReport_ConvertsForeignCurrencyOpportunityAmountToBaseCurrency()
    {
        var companyId = Guid.NewGuid();

        var lostUsdOpp = new Opportunity(Guid.NewGuid(), companyId, "OPP-LOST-85", "Lost US Deal")
        {
            OpportunityAmount = 5000m,
            ConversionRate = 4.4m,
        };
        lostUsdOpp.DeclareLost("Price");

        var oppRepo = Substitute.For<IRepository<Opportunity, Guid>>();
        oppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { lostUsdOpp }.AsQueryable()));

        var svc = new SalesPipelineAppService(
            Substitute.For<IRepository<Lead, Guid>>(),
            oppRepo,
            Substitute.For<IRepository<Quotation, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<SalesStage, Guid>>());

        var report = await svc.GetLostOpportunityReportAsync(new GetLostOpportunityReportRequestDto
        {
            CompanyId = companyId,
        });

        report.Data.ShouldHaveSingleItem();
        report.Data[0].OpportunityAmount.ShouldBe(22000m);
    }
}
