using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 79:
/// - ExponentialSmoothingForecastingAppService converts FX SalesOrder, DeliveryNote, and
///   SalesInvoice LineTotal amounts via ExchangeRate when forecasting by Amount.
/// - ItemAppService.GetTransactionSummaryAsync excludes Cancelled POs/SOs and converts FX
///   TotalPurchasedValue, LastPurchaseRate, TotalSoldValue, and AverageSellingRate via ExchangeRate.
/// </summary>
public class UpstreamBatch79ParityTests
{
    [Fact]
    public async Task ExponentialSmoothingForecasting_AmountMode_ConvertsFxLineTotalsAcrossDocuments()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var fromDate = new DateTime(2026, 7, 1);
        var toDate = new DateTime(2026, 9, 30);
        var histDate = new DateTime(2026, 6, 15);

        var item = new Item(itemId, companyId, "ITEM-FC", "Forecast Widget", ItemType.Goods);
        var wh = new Warehouse(warehouseId, companyId, "Main Warehouse");

        // USD SalesOrder: 2 * 100 USD @ 4.5 = 900 MYR
        var usdSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-FC-USD", histDate)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSo.AddItem(itemId, "Forecast Widget", 2m, 100m, 0m);
        usdSo.Submit();

        // USD DeliveryNote: 2 * 100 USD @ 4.0 = 800 MYR
        var usdDn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-FC-USD", histDate)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        usdDn.AddItem(itemId, "Forecast Widget", 2m, 100m, 0m);
        usdDn.Submit();

        // USD SalesInvoice: 1 * 100 USD @ 4.5 = 450 MYR
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-FC-USD", histDate)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Forecast Widget", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSo }.AsQueryable()));
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.WithDetailsAsync(Arg.Any<Expression<Func<DeliveryNote, object>>[]>())
            .Returns(Task.FromResult(new[] { usdDn }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse> { wh }));

        var svc = new ExponentialSmoothingForecastingAppService(soRepo, dnRepo, siRepo, itemRepo, whRepo);

        var soFc = await svc.GetForecastAsync(new ExponentialSmoothingForecastingFilterDto
        {
            CompanyId = companyId,
            FromDate = fromDate,
            ToDate = toDate,
            BasedOnDocument = "Sales Order",
            BasedOnField = "Amount",
            Periodicity = "Monthly",
            SmoothingConstant = 1.0m,
            NoOfYears = 1,
        });
        soFc.Rows.ShouldHaveSingleItem().PeriodValues["2026-06"].ShouldBe(900m);

        var dnFc = await svc.GetForecastAsync(new ExponentialSmoothingForecastingFilterDto
        {
            CompanyId = companyId,
            FromDate = fromDate,
            ToDate = toDate,
            BasedOnDocument = "Delivery Note",
            BasedOnField = "Amount",
            Periodicity = "Monthly",
            SmoothingConstant = 1.0m,
            NoOfYears = 1,
        });
        dnFc.Rows.ShouldHaveSingleItem().PeriodValues["2026-06"].ShouldBe(800m);

        var siFc = await svc.GetForecastAsync(new ExponentialSmoothingForecastingFilterDto
        {
            CompanyId = companyId,
            FromDate = fromDate,
            ToDate = toDate,
            BasedOnDocument = "Sales Invoice",
            BasedOnField = "Amount",
            Periodicity = "Monthly",
            SmoothingConstant = 1.0m,
            NoOfYears = 1,
        });
        siFc.Rows.ShouldHaveSingleItem().PeriodValues["2026-06"].ShouldBe(450m);
    }

    [Fact]
    public async Task ItemAppService_GetTransactionSummary_ExcludesCancelledAndConvertsFxToBase()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var item = new Item(itemId, companyId, "ITEM-360", "Export Part", ItemType.Goods);

        // Submitted USD PO: 2 * 50 USD @ 4.5 => TotalPurchasedValue = 450, LastPurchaseRate = 225
        var usdPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-360-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPo.AddItem(itemId, "Export Part", 2m, 50m, 0m);
        usdPo.Submit();

        // Cancelled PO must be excluded!
        var cancelledPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-360-CANC", today.AddDays(1))
        {
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
        };
        cancelledPo.AddItem(itemId, "Export Part", 10m, 999m, 0m);
        cancelledPo.Submit();
        cancelledPo.Cancel();

        // Submitted USD SO: 4 * 100 USD @ 4.0 => TotalSoldValue = 1600, AvgSellingRate = 400
        var usdSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-360-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        usdSo.AddItem(itemId, "Export Part", 4m, 100m, 0m);
        usdSo.Submit();

        // Cancelled SO must be excluded!
        var cancelledSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-360-CANC", today.AddDays(1));
        cancelledSo.AddItem(itemId, "Export Part", 5m, 888m, 0m);
        cancelledSo.Submit();
        cancelledSo.Cancel();

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetAsync(itemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(item));

        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPo, cancelledPo }.AsQueryable()));
        var poItemRepo = Substitute.For<IRepository<PurchaseOrderItem, Guid>>();
        poItemRepo.GetQueryableAsync().Returns(Task.FromResult(usdPo.Items.Concat(cancelledPo.Items).AsQueryable()));

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSo, cancelledSo }.AsQueryable()));
        var soItemRepo = Substitute.For<IRepository<SalesOrderItem, Guid>>();
        soItemRepo.GetQueryableAsync().Returns(Task.FromResult(usdSo.Items.Concat(cancelledSo.Items).AsQueryable()));

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Bin>().AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<PurchaseOrderItem, Guid>>().Returns(poItemRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>().Returns(poRepo);
        lazy.LazyGetRequiredService<IRepository<SalesOrderItem, Guid>>().Returns(soItemRepo);
        lazy.LazyGetRequiredService<IRepository<SalesOrder, Guid>>().Returns(soRepo);
        lazy.LazyGetRequiredService<IRepository<Bin, Guid>>().Returns(binRepo);

        var svc = new ItemAppService(itemRepo) { LazyServiceProvider = lazy };
        var summary = await svc.GetTransactionSummaryAsync(itemId, companyId);

        summary.PurchaseOrderCount.ShouldBe(1);
        summary.TotalPurchasedQty.ShouldBe(2m);
        summary.TotalPurchasedValue.ShouldBe(450m);
        summary.LastPurchaseRate.ShouldBe(225m);

        summary.SalesOrderCount.ShouldBe(1);
        summary.TotalSoldQty.ShouldBe(4m);
        summary.TotalSoldValue.ShouldBe(1600m);
        summary.AverageSellingRate.ShouldBe(400m);
    }
}
