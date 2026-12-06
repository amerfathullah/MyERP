using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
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
/// Parity tests for Batch 76:
/// - DelayedItemReportAppService converts FX DeliveryNote &amp; Posted SalesInvoice
///   UnitPrice, LineTotal, and TotalDelayedAmount via ExchangeRate, and includes Posted SIs.
/// - SalesRegisterAppService &amp; PurchaseRegisterAppService convert invoice row NetTotal,
///   TaxAmount, GrandTotal, AmountPaid, and Outstanding to company currency via ExchangeRate
///   in both standard and ledger modes.
/// </summary>
public class UpstreamBatch76ParityTests
{
    [Fact]
    public async Task DelayedItemReport_FxDeliveryNoteAndPostedSalesInvoice_ConvertsRateAndAmountToBase()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var customer = new Customer(customerId, companyId, "US Buyer");
        var item = new Item(itemId, companyId, "ITEM-DLY-FX", "Export Widget", ItemType.Goods);

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-DLY-FX", today.AddDays(-10))
        {
            DeliveryDate = today.AddDays(-4),
        };
        so.AddItem(itemId, "Export Widget", 5m, 100m, 0m, "Unit", deliveryDate: today.AddDays(-4));
        var soItemId = so.Items[0].Id;

        // Delayed USD DeliveryNote: 2 * 100 USD @ 4.5 => Rate = 450, Amount = 900
        var usdDn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-DLY-FX", today)
        {
            SalesOrderId = so.Id,
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdDn.AddItem(itemId, "Export Widget", 2m, 100m, 0m, "Unit", salesOrderItemId: soItemId);
        usdDn.Submit();

        // Delayed Posted USD SalesInvoice (UpdateStock=true): 3 * 100 USD @ 4.0 => Rate = 400, Amount = 1200
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-DLY-FX", today)
        {
            UpdateStock = true,
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        usdSi.AddItem(itemId, "Export Widget", 3m, 100m, 0m);
        usdSi.Items[0].SalesOrderItemId = soItemId;
        usdSi.Submit();
        usdSi.Post();

        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.WithDetailsAsync(Arg.Any<Expression<Func<DeliveryNote, object>>[]>())
            .Returns(Task.FromResult(new[] { usdDn }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { so }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var groupRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        groupRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<ItemGroup>().AsQueryable()));

        var svc = new DelayedItemReportAppService(dnRepo, siRepo, soRepo, custRepo, itemRepo, groupRepo);

        var dnReport = await svc.GetReportAsync(new DelayedItemFilterDto
        {
            CompanyId = companyId,
            BasedOn = "Delivery Note",
            FromDate = today.AddDays(-1),
            ToDate = today,
        });
        dnReport.TotalDelayedAmount.ShouldBe(900m);
        var dnRow = dnReport.Rows.ShouldHaveSingleItem();
        dnRow.Rate.ShouldBe(450m);
        dnRow.Amount.ShouldBe(900m);

        var siReport = await svc.GetReportAsync(new DelayedItemFilterDto
        {
            CompanyId = companyId,
            BasedOn = "Sales Invoice",
            FromDate = today.AddDays(-1),
            ToDate = today,
        });
        siReport.TotalDelayedAmount.ShouldBe(1200m);
        var siRow = siReport.Rows.ShouldHaveSingleItem();
        siRow.Rate.ShouldBe(400m);
        siRow.Amount.ShouldBe(1200m);
    }

    [Fact]
    public async Task SalesAndPurchaseRegisters_FxInvoiceRows_ConvertLineAmountsToBase()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // 100 USD net + 10 USD tax = 110 USD grand, 20 USD paid, 90 USD outstanding @ 4.5
        // => 450 net, 45 tax, 495 grand, 90 paid, 405 outstanding
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-B76-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdSi.AddItem(itemId, "Export Widget", 1m, 100m, 10m);
        usdSi.Submit();
        usdSi.Post();

        // 200 USD net + 20 USD tax = 220 USD grand, 50 USD paid, 170 USD outstanding @ 4.0
        // => 800 net, 80 tax, 880 grand, 200 paid, 680 outstanding
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-B76-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
            AmountPaid = 50m,
        };
        usdPi.AddItem(itemId, "Import Material", 1m, 200m, 20m);
        usdPi.Submit();
        usdPi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));

        var salesSvc = new SalesRegisterAppService(siRepo, peRepo);
        var salesStd = await salesSvc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
            IncludePayments = false,
        });
        var sRow = salesStd.Items.ShouldHaveSingleItem();
        sRow.NetTotal.ShouldBe(450m);
        sRow.TaxAmount.ShouldBe(45m);
        sRow.GrandTotal.ShouldBe(495m);
        sRow.AmountPaid.ShouldBe(90m);
        sRow.Outstanding.ShouldBe(405m);

        var salesLedger = await salesSvc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            FromDate = today.AddDays(-1),
            ToDate = today,
            IncludePayments = true,
        });
        var sLedgerRow = salesLedger.Items.Single(r => r.InvoiceId == usdSi.Id);
        sLedgerRow.NetTotal.ShouldBe(450m);
        sLedgerRow.TaxAmount.ShouldBe(45m);
        sLedgerRow.GrandTotal.ShouldBe(495m);
        sLedgerRow.AmountPaid.ShouldBe(90m);
        sLedgerRow.Outstanding.ShouldBe(405m);

        var purchaseSvc = new PurchaseRegisterAppService(piRepo, peRepo);
        var purchaseStd = await purchaseSvc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
            IncludePayments = false,
        });
        var pRow = purchaseStd.Items.ShouldHaveSingleItem();
        pRow.NetTotal.ShouldBe(800m);
        pRow.TaxAmount.ShouldBe(80m);
        pRow.GrandTotal.ShouldBe(880m);
        pRow.AmountPaid.ShouldBe(200m);
        pRow.Outstanding.ShouldBe(680m);

        var purchaseLedger = await purchaseSvc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            FromDate = today.AddDays(-1),
            ToDate = today,
            IncludePayments = true,
        });
        var pLedgerRow = purchaseLedger.Items.Single(r => r.InvoiceId == usdPi.Id);
        pLedgerRow.NetTotal.ShouldBe(800m);
        pLedgerRow.TaxAmount.ShouldBe(80m);
        pLedgerRow.GrandTotal.ShouldBe(880m);
        pLedgerRow.AmountPaid.ShouldBe(200m);
        pLedgerRow.Outstanding.ShouldBe(680m);
    }
}
