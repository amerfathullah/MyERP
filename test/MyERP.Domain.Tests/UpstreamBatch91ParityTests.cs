using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 91:
/// - SalesPersonCommissionSummaryAppService excludes Draft SO/SI (ERPNext docstatus == 1)
///   and rejects invalid date range (FromDate > ToDate).
/// - SalesCommissionReportAppService rejects FromDate > ToDate and resolves without
///   LazyServiceProvider NRE.
/// - SalesPersonTargetVarianceAppService rolls up child Item Group sales into parent
///   Item Group target when filtered by parent ItemGroupId (ERPNext PR #62324).
/// </summary>
public class UpstreamBatch91ParityTests
{
    [Fact]
    public async Task SalesPersonCommissionSummary_ExcludesDraftDocsAndValidatesDateRange()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var spId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 7, 15);

        var draftSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-DRAFT-91", today);
        draftSo.AddItem(itemId, "Draft Widget", 1m, 1000m, 0m);

        var submittedSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-SUB-91", today);
        submittedSo.AddItem(itemId, "Submitted Widget", 1m, 500m, 0m);
        submittedSo.Submit();

        var draftSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-DRAFT-91", today);
        draftSi.AddItem(itemId, "Draft Inv", 1m, 2000m, 0m);

        var postedSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-POST-91", today);
        postedSi.AddItem(itemId, "Posted Inv", 1m, 800m, 0m);
        postedSi.Submit();
        postedSi.Post();

        var teamEntries = new[]
        {
            new SalesTeamEntry(Guid.NewGuid(), spId, "SalesOrder", draftSo.Id, 100m, 1000m, 5m),
            new SalesTeamEntry(Guid.NewGuid(), spId, "SalesOrder", submittedSo.Id, 100m, 500m, 5m),
            new SalesTeamEntry(Guid.NewGuid(), spId, "SalesInvoice", draftSi.Id, 100m, 2000m, 5m),
            new SalesTeamEntry(Guid.NewGuid(), spId, "SalesInvoice", postedSi.Id, 100m, 800m, 5m),
        };

        var teamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        teamRepo.GetQueryableAsync().Returns(Task.FromResult(teamEntries.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { draftSi, postedSi }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { draftSo, submittedSo }.AsQueryable()));
        var spRepo = Substitute.For<IRepository<SalesPerson, Guid>>();
        spRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new SalesPerson(spId, "Alice") }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Customer(customerId, companyId, "Acme") }.AsQueryable()));
        var terrRepo = Substitute.For<IRepository<Territory, Guid>>();
        terrRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Territory>().AsQueryable()));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(new Company(companyId, "MY Co") { CurrencyCode = "MYR" }));

        var svc = new SalesPersonCommissionSummaryAppService(
            teamRepo, siRepo, soRepo, spRepo, custRepo, terrRepo, compRepo);

        var badRangeEx = await Should.ThrowAsync<BusinessException>(() => svc.GetReportAsync(new GetSalesPersonCommissionSummaryInput
        {
            CompanyId = companyId,
            DocType = "Sales Invoice",
            FromDate = today.AddDays(5),
            ToDate = today,
        }));
        badRangeEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);

        var soReport = await svc.GetReportAsync(new GetSalesPersonCommissionSummaryInput
        {
            CompanyId = companyId,
            DocType = "Sales Order",
        });
        soReport.Rows.ShouldHaveSingleItem();
        soReport.Rows[0].TransactionNumber.ShouldBe("SO-SUB-91");

        var siReport = await svc.GetReportAsync(new GetSalesPersonCommissionSummaryInput
        {
            CompanyId = companyId,
            DocType = "Sales Invoice",
        });
        siReport.Rows.ShouldHaveSingleItem();
        siReport.Rows[0].TransactionNumber.ShouldBe("SI-POST-91");
    }

    [Fact]
    public async Task SalesCommissionReport_ValidatesDateRangeAndHandlesNullLazyServiceProvider()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var spId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 7, 15);

        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-COMM-91", today);
        si.AddItem(itemId, "Widget", 1m, 1000m, 0m);
        si.Submit();
        si.Post();

        var entry = new SalesTeamEntry(Guid.NewGuid(), spId, "SalesInvoice", si.Id, 100m, 1000m, 5m);

        var teamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        teamRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { entry }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { si }.AsQueryable()));

        var svc = new SalesCommissionReportAppService(teamRepo, siRepo);

        var badEx = await Should.ThrowAsync<BusinessException>(
            () => svc.GetReportAsync(companyId, today.AddDays(1), today));
        badEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);

        var report = await svc.GetReportAsync(companyId, today.AddDays(-1), today.AddDays(1));
        report.Rows.ShouldHaveSingleItem();
        report.TotalCommission.ShouldBe(50m);
    }

    [Fact]
    public async Task SalesPersonTargetVariance_ParentItemGroupFilter_RollsUpChildItemGroupSales()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var spId = Guid.NewGuid();
        var parentGroupId = Guid.NewGuid();
        var childGroupId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 7, 15);

        var parentGroup = new ItemGroup(parentGroupId, "Electronics", isGroup: true);
        var childGroup = new ItemGroup(childGroupId, "Laptops", isGroup: false, parentId: parentGroupId);
        var item = new Item(itemId, companyId, "LAP-01", "Pro Laptop", ItemType.Goods)
        {
            ItemGroupId = childGroupId,
        };

        var sp = new SalesPerson(spId, "Alice");
        sp.AddTarget(null, targetQty: 0m, targetAmount: 2000m, itemGroupId: parentGroupId);

        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-IG-91", today);
        si.AddItem(itemId, "Pro Laptop", 1m, 1500m, 0m);
        si.Submit();
        si.Post();

        var entry = new SalesTeamEntry(Guid.NewGuid(), spId, "SalesInvoice", si.Id, 100m, 1500m, 5m);

        var spRepo = Substitute.For<IRepository<SalesPerson, Guid>>();
        spRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesPerson, object>>[]>())
            .Returns(Task.FromResult(new[] { sp }.AsQueryable()));
        var teamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        teamRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { entry }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { si }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentGroup, childGroup }.AsQueryable()));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(new Company(companyId, "MY Co") { CurrencyCode = "MYR" }));

        var svc = new SalesPersonTargetVarianceAppService(
            spRepo, teamRepo, siRepo, soRepo, itemRepo, igRepo, fyRepo, compRepo);

        var report = await svc.GetReportAsync(new GetSalesPersonTargetVarianceInput
        {
            CompanyId = companyId,
            DocType = "Sales Invoice",
            ItemGroupId = parentGroupId,
            FromDate = today.AddDays(-5),
            ToDate = today.AddDays(5),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].Target.ShouldBe(2000m);
        report.Rows[0].Achieved.ShouldBe(1500m);
        report.Rows[0].Variance.ShouldBe(-500m);
    }
}
