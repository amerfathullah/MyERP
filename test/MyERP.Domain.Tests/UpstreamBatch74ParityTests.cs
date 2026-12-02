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
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 74:
/// - DelayedOrderReportAppService converts FX DeliveryNote GrandTotal, UnitPrice, LineTotal,
///   and TotalDelayedAmount via ExchangeRate.
/// - LandedCostReportAppService converts FX PurchaseReceipt &amp; PurchaseInvoice ReceiptTotalAmount
///   via ExchangeRate to match base-currency landed cost charges.
/// </summary>
public class UpstreamBatch74ParityTests
{
    [Fact]
    public async Task DelayedOrderReport_FxDelayedDeliveryNote_ConvertsAmountsToBaseCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var customer = new Customer(customerId, companyId, "US Buyer");
        var item = new Item(itemId, companyId, "ITEM-DLY", "Export Widget", ItemType.Goods);

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-DLY-1", today.AddDays(-10))
        {
            DeliveryDate = today.AddDays(-3),
        };
        so.AddItem(itemId, "Export Widget", 2m, 100m, 0m);
        so.Submit();

        // Delayed by 3 days: 2 * 100 USD @ 4.5 = 900 MYR
        var usdDn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-DLY-USD", today)
        {
            SalesOrderId = so.Id,
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdDn.AddItem(itemId, "Export Widget", 2m, 100m, 0m);
        usdDn.Submit();

        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.WithDetailsAsync(Arg.Any<Expression<Func<DeliveryNote, object>>[]>())
            .Returns(Task.FromResult(new[] { usdDn }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { so }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));

        var svc = new DelayedOrderReportAppService(dnRepo, soRepo, custRepo, itemRepo, compRepo);
        var report = await svc.GetReportAsync(new DelayedOrderFilterDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
        });

        report.DelayedDeliveries.ShouldBe(1);
        report.TotalDelayedAmount.ShouldBe(900m);
        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].GrandTotal.ShouldBe(900m);
        report.Rows[0].Items.ShouldHaveSingleItem();
        report.Rows[0].Items[0].UnitPrice.ShouldBe(450m);
        report.Rows[0].Items[0].LineTotal.ShouldBe(900m);
    }

    [Fact]
    public async Task LandedCostReport_FxPurchaseReceiptAndInvoice_ConvertsReceiptTotalAmount()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var supplier = new Supplier(supplierId, companyId, "US Vendor");
        var item = new Item(itemId, companyId, "ITEM-IMP", "Import Part", ItemType.Goods);

        // USD PurchaseReceipt: 1 * 100 USD @ 4.5 = 450 MYR
        var usdPr = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, warehouseId, "PR-LCV-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPr.AddItem(itemId, "Import Part", 1m, 100m, 0m);
        usdPr.Submit();

        // USD PurchaseInvoice: 2 * 100 USD @ 4.5 = 900 MYR
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-LCV-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPi.AddItem(itemId, "Import Part", 2m, 100m, 0m);
        usdPi.Submit();
        usdPi.Post();

        var lcv = new LandedCostVoucher(Guid.NewGuid(), companyId, today)
        {
            VoucherNumber = "LCV-001",
        };
        lcv.AddItem(usdPr.Id, "PurchaseReceipt", itemId, 1m, 450m, "Import Part");
        lcv.AddItem(usdPi.Id, "PurchaseInvoice", itemId, 2m, 900m, "Import Part");
        lcv.AddCharge("Ocean Freight", Guid.NewGuid(), 150m);
        lcv.Submit();

        var lcvRepo = Substitute.For<IRepository<LandedCostVoucher, Guid>>();
        lcvRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { lcv }.AsQueryable()));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<PurchaseReceipt> { usdPr }));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<PurchaseInvoice> { usdPi }));
        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<StockEntry>()));
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Supplier> { supplier }));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));

        var svc = new LandedCostReportAppService(lcvRepo, prRepo, piRepo, seRepo, suppRepo, itemRepo);
        var report = await svc.GetReportAsync(new LandedCostReportFilterDto { CompanyId = companyId });

        report.Rows.Count.ShouldBe(2);
        report.Rows.Single(r => r.ReceiptDocumentType == "PurchaseReceipt").ReceiptTotalAmount.ShouldBe(450m);
        report.Rows.Single(r => r.ReceiptDocumentType == "PurchaseInvoice").ReceiptTotalAmount.ShouldBe(900m);
    }
}
