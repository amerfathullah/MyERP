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
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 92:
/// - SalesPartnerTargetVarianceAppService converts FX SO/SI amounts via ExchangeRate and
///   avoids double-negating negative-qty credit note lines.
/// - TerritoryTargetVarianceAppService rolls up child Item Group sales when filtered by
///   parent ItemGroupId and converts FX SO/SI amounts via ExchangeRate.
/// </summary>
public class UpstreamBatch92ParityTests
{
    [Fact]
    public async Task SalesPartnerTargetVariance_ConvertsFxAndDoesNotDoubleNegateReturnLines()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var partnerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 7, 15);

        var partner = new SalesPartner(partnerId, "Global Reseller", PartnerType.Reseller, 10m);
        partner.AddTarget(null, targetQty: 0m, targetAmount: 2000m);
        var item = new Item(itemId, companyId, "SKU-FX", "Cloud Seat", ItemType.Goods);

        // 200 USD @ 4.5 = 900 MYR
        var saleSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-SP-FX-1", today)
        {
            SalesPartnerId = partnerId,
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        saleSi.AddItem(itemId, "Cloud Seat", 2m, 100m, 0m);
        saleSi.Submit();
        saleSi.Post();

        // Credit note with negative qty -1 * 100 USD @ 4.5 = -450 MYR (must NOT double-negate to +450)
        var returnSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "CN-SP-FX-1", today)
        {
            SalesPartnerId = partnerId,
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            IsReturn = true,
            EInvoiceDocType = Sales.EInvoiceDocumentType.CreditNote,
        };
        returnSi.AddItem(itemId, "Cloud Seat", -1m, 100m, 0m);
        returnSi.Submit();
        returnSi.Post();

        var partnerRepo = Substitute.For<IRepository<SalesPartner, Guid>>();
        partnerRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesPartner, object>>[]>())
            .Returns(Task.FromResult(new[] { partner }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { saleSi, returnSi }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<ItemGroup>().AsQueryable()));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(new Company(companyId, "MY Co") { CurrencyCode = "MYR" }));

        var svc = new SalesPartnerTargetVarianceAppService(
            partnerRepo, siRepo, soRepo, itemRepo, igRepo, fyRepo, compRepo);

        var report = await svc.GetReportAsync(new GetSalesPartnerTargetVarianceInput
        {
            CompanyId = companyId,
            DocType = "Sales Invoice",
            FromDate = today.AddDays(-5),
            ToDate = today.AddDays(5),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].Achieved.ShouldBe(450m);
        report.Rows[0].Variance.ShouldBe(-1550m);
    }

    [Fact]
    public async Task TerritoryTargetVariance_RollsUpChildItemGroupAndConvertsFxAmount()
    {
        var companyId = Guid.NewGuid();
        var territoryId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 7, 15);

        var territory = new Territory(territoryId, "APAC");
        territory.AddTarget(null, targetQty: 0m, targetAmount: 1000m, itemGroupId: parentIgId);

        var parentIg = new ItemGroup(parentIgId, "Hardware", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Servers", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "SRV-1", "Rack Server", ItemType.Goods)
        {
            ItemGroupId = childIgId,
        };
        var customer = new Customer(customerId, companyId, "Singapore Client")
        {
            TerritoryId = territoryId,
        };

        // 200 USD @ 4.5 = 900 MYR in child item group
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-TERR-FX", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Rack Server", 2m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var terrRepo = Substitute.For<IRepository<Territory, Guid>>();
        terrRepo.WithDetailsAsync(Arg.Any<Expression<Func<Territory, object>>[]>())
            .Returns(Task.FromResult(new[] { territory }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(new Company(companyId, "MY Co") { CurrencyCode = "MYR" }));

        var svc = new TerritoryTargetVarianceAppService(
            terrRepo, custRepo, siRepo, soRepo, itemRepo, igRepo, fyRepo, compRepo);

        var report = await svc.GetReportAsync(new GetTerritoryTargetVarianceInput
        {
            CompanyId = companyId,
            DocType = "Sales Invoice",
            ItemGroupId = parentIgId,
            FromDate = today.AddDays(-5),
            ToDate = today.AddDays(5),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].Target.ShouldBe(1000m);
        report.Rows[0].Achieved.ShouldBe(900m);
        report.Rows[0].Variance.ShouldBe(-100m);
    }
}
