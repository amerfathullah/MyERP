using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.CRM.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Projects.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Tax;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 82:
/// - TaxSummaryReportAppService (GetTaxSummaryAsync &amp; GetSst02FilingDataAsync) converts
///   foreign-currency SalesInvoice and PurchaseInvoice amounts to company currency (MYR)
///   for Malaysian SST-02 reporting.
/// - DocumentConnectionsAppService converts FX amounts across SalesInvoice, Customer, and
///   GetExistingDraftsAsync to company currency.
/// </summary>
public class UpstreamBatch82ParityTests
{
    [Fact]
    public async Task TaxSummaryReport_ConvertsForeignCurrencyInvoicesToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // USD Sales Invoice: 100 USD net + 6 USD tax (6%) @ 4.50 = 450 MYR net, 27 MYR tax
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-SST-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Cloud Subscription", 1m, 100m, 6m);
        usdSi.Submit();
        usdSi.Post();

        // USD Credit Note: -20 USD net, -1.20 USD tax @ 4.50 = 5.40 MYR CN tax adjustment
        var usdCn = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "CN-SST-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            IsReturn = true,
            ReturnAgainstId = usdSi.Id,
            EInvoiceDocType = Sales.EInvoiceDocumentType.CreditNote,
        };
        usdCn.AddItem(itemId, "Credit Note", -1m, 20m, -1.2m);
        usdCn.Submit();
        usdCn.Post();

        // USD Purchase Invoice: 50 USD net + 5 USD tax (10%) @ 4.00 = 200 MYR net, 20 MYR input tax
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-SST-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        usdPi.AddItem(itemId, "Imported Parts", 1m, 50m, 5m);
        usdPi.Submit();
        usdPi.Post();

        // USD Debit Note: -10 USD net, -1 USD tax @ 4.00 = 4 MYR DN tax adjustment
        var usdDn = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "DN-SST-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
            IsReturn = true,
            ReturnAgainstId = usdPi.Id,
            EInvoiceDocType = Sales.EInvoiceDocumentType.CreditNote,
        };
        usdDn.AddItem(itemId, "Supplier Return", -1m, 10m, -1m);
        usdDn.Submit();
        usdDn.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi, usdCn }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi, usdDn }.AsQueryable()));
        var taxRowRepo = Substitute.For<IRepository<TransactionTaxRow, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var catRepo = Substitute.For<IRepository<TaxCategory, Guid>>();

        var svc = new TaxSummaryReportAppService(siRepo, piRepo, taxRowRepo, itemRepo, catRepo);
        var summary = await svc.GetTaxSummaryAsync(companyId, today.AddDays(-1), today.AddDays(1));

        summary.TotalSalesAmount.ShouldBe(450m);
        summary.OutputTax.ShouldBe(27m);
        summary.CreditNoteTaxAdjustment.ShouldBe(5.40m);
        summary.NetOutputTax.ShouldBe(21.60m);
        summary.TotalPurchaseAmount.ShouldBe(200m);
        summary.InputTax.ShouldBe(20m);
        summary.DebitNoteTaxAdjustment.ShouldBe(4m);
        summary.NetInputTax.ShouldBe(16m);
        summary.NetTaxPayable.ShouldBe(5.60m);
        summary.OutputTaxBreakdown.ShouldContain(b => b.TaxRate == "6%" && b.TaxableAmount == 450m && b.TaxAmount == 27m);
        summary.InputTaxBreakdown.ShouldContain(b => b.TaxRate == "10%" && b.TaxableAmount == 200m && b.TaxAmount == 20m);
    }

    [Fact]
    public async Task Sst02FilingData_ConvertsForeignCurrencySuppliesAndTaxToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var taxableItemId = Guid.NewGuid();
        var exportItemId = Guid.NewGuid();
        var exemptItemId = Guid.NewGuid();
        var zeroRatedCatId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var zeroRatedCat = new TaxCategory(zeroRatedCatId, "ZR-EXP", "Export Zero-Rated", TaxType.ZeroRated);
        var exportItem = new Item(exportItemId, companyId, "EXP-01", "Export Good", ItemType.Goods)
        {
            TaxCategoryId = zeroRatedCatId,
        };

        // 6% taxable USD SI: 100 USD + 6 USD @ 4.5 = 450 MYR taxable, 27 MYR tax
        var si6 = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-02-6", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        si6.AddItem(taxableItemId, "Consulting", 1m, 100m, 6m);
        si6.Submit();
        si6.Post();

        // Zero-rated export USD SI: 200 USD @ 4.5 = 900 MYR zero-rated
        var siZr = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-02-ZR", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        siZr.AddItem(exportItemId, "Export Good", 1m, 200m, 0m);
        siZr.Submit();
        siZr.Post();

        // Exempt USD SI: 50 USD @ 4.0 = 200 MYR exempt
        var siEx = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-02-EX", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        siEx.AddItem(exemptItemId, "Exempt Good", 1m, 50m, 0m);
        siEx.Submit();
        siEx.Post();

        // USD Credit Note: -10 USD, -0.60 USD tax @ 4.5 = 2.70 MYR CN adjustment
        var siCn = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "CN-02", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            IsReturn = true,
            ReturnAgainstId = si6.Id,
            EInvoiceDocType = Sales.EInvoiceDocumentType.CreditNote,
        };
        siCn.AddItem(taxableItemId, "Refund", -1m, 10m, -0.6m);
        siCn.Submit();
        siCn.Post();

        // USD PI: 40 USD + 4 USD tax @ 4.0 = 16 MYR input tax
        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-02", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        pi.AddItem(taxableItemId, "Material", 1m, 40m, 4m);
        pi.Submit();
        pi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { si6, siZr, siEx, siCn }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pi }.AsQueryable()));
        var taxRowRepo = Substitute.For<IRepository<TransactionTaxRow, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { exportItem }.AsQueryable()));
        var catRepo = Substitute.For<IRepository<TaxCategory, Guid>>();
        catRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { zeroRatedCat }.AsQueryable()));

        var svc = new TaxSummaryReportAppService(siRepo, piRepo, taxRowRepo, itemRepo, catRepo);
        var sst02 = await svc.GetSst02FilingDataAsync(companyId, today.AddDays(-1), today.AddDays(1));

        sst02.TaxableSupplies6Percent.ShouldBe(450m);
        sst02.OutputTax6Percent.ShouldBe(27m);
        sst02.ZeroRatedSupplies.ShouldBe(900m);
        sst02.ExemptSupplies.ShouldBe(200m);
        sst02.TotalOutputTax.ShouldBe(27m);
        sst02.InputTaxCredit.ShouldBe(16m);
        sst02.CreditNoteAdjustment.ShouldBe(2.70m);
        sst02.NetAdjustment.ShouldBe(-2.70m);
        sst02.NetTaxPayable.ShouldBe(8.30m);
    }

    [Fact]
    public async Task DocumentConnections_ConvertsForeignCurrencyAmountsForInvoiceCustomerAndDrafts()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // SO in USD: 100 USD @ 4.5 = 450 MYR
        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-FX-82", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        so.AddItem(itemId, "Widget", 1m, 100m, 0m);

        // SI in USD: 100 USD @ 4.5 = 450 MYR
        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-FX-82", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        si.AddItem(itemId, "Widget", 1m, 100m, 0m);
        si.Items[0].SalesOrderItemId = so.Items[0].Id;

        // PE in USD: 60 USD @ 4.5 = 270 MYR
        var pe = new PaymentEntry(
            Guid.NewGuid(), companyId, PaymentType.Receive, today, 60m, Guid.NewGuid(), Guid.NewGuid())
        {
            PaymentNumber = "PE-FX-82",
            PartyType = "Customer",
            PartyId = customerId,
            AgainstInvoiceId = si.Id,
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            SourceExchangeRate = 4.5m,
            TargetExchangeRate = 1m,
        };

        // Opportunity in USD: 200 USD @ 4.2 = 840 MYR
        var opp = new Opportunity(Guid.NewGuid(), companyId, "OPP-FX-82", "Enterprise Deal")
        {
            CustomerId = customerId,
            OpportunityAmount = 200m,
            ConversionRate = 4.2m,
        };

        // Dunning in USD: 50 USD @ 4.5 = 225 MYR
        var dunning = new Dunning(Guid.NewGuid(), companyId, customerId, today, 1)
        {
            ConversionRate = 4.5m,
        };
        dunning.AddOverduePayment(si.Id, 50m, today.AddDays(-10), 10);

        // Draft DN in USD: 80 USD @ 4.5 = 360 MYR
        var draftDn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-DRAFT-82", today)
        {
            SalesOrderId = so.Id,
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        draftDn.AddItem(itemId, "Widget", 1m, 80m, 0m);

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pe }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { si }.AsQueryable()));
        siRepo.GetAsync(si.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(si));
        var soItemRepo = Substitute.For<IRepository<SalesOrderItem, Guid>>();
        soItemRepo.GetQueryableAsync().Returns(Task.FromResult(so.Items.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { so }.AsQueryable()));
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { draftDn }.AsQueryable()));
        var tsRepo = Substitute.For<IRepository<Timesheet, Guid>>();
        tsRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Timesheet>().AsQueryable()));
        var dunRepo = Substitute.For<IRepository<Dunning, Guid>>();
        dunRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { dunning }.AsQueryable()));
        var oppRepo = Substitute.For<IRepository<Opportunity, Guid>>();
        oppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { opp }.AsQueryable()));
        var qRepo = Substitute.For<IRepository<Quotation, Guid>>();
        qRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Quotation>().AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazyProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);
        lazyProvider.LazyGetRequiredService<IRepository<SalesOrderItem, Guid>>().Returns(soItemRepo);
        lazyProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>().Returns(soRepo);
        lazyProvider.LazyGetRequiredService<IRepository<DeliveryNote, Guid>>().Returns(dnRepo);
        lazyProvider.LazyGetRequiredService<IRepository<Timesheet, Guid>>().Returns(tsRepo);
        lazyProvider.LazyGetRequiredService<IRepository<Dunning, Guid>>().Returns(dunRepo);
        lazyProvider.LazyGetRequiredService<IRepository<Opportunity, Guid>>().Returns(oppRepo);
        lazyProvider.LazyGetRequiredService<IRepository<Quotation, Guid>>().Returns(qRepo);

        var service = new DocumentConnectionsAppService { LazyServiceProvider = lazyProvider };

        var siConns = await service.GetConnectionsAsync("SalesInvoice", si.Id);
        siConns.Groups.SelectMany(g => g.Items).Single(i => i.DocumentType == "Payment Entry")
            .Documents.Single().Amount.ShouldBe(270m);
        siConns.Groups.SelectMany(g => g.Items).Single(i => i.DocumentType == "Sales Order")
            .Documents.Single().Amount.ShouldBe(450m);

        var custConns = await service.GetConnectionsAsync("Customer", customerId);
        custConns.Groups.SelectMany(g => g.Items).Single(i => i.DocumentType == "Opportunity")
            .Documents.Single().Amount.ShouldBe(840m);
        custConns.Groups.SelectMany(g => g.Items).Single(i => i.DocumentType == "SalesOrder")
            .Documents.Single().Amount.ShouldBe(450m);
        custConns.Groups.SelectMany(g => g.Items).Single(i => i.DocumentType == "SalesInvoice")
            .Documents.Single().Amount.ShouldBe(450m);
        custConns.Groups.SelectMany(g => g.Items).Single(i => i.DocumentType == "PaymentEntry")
            .Documents.Single().Amount.ShouldBe(270m);
        custConns.Groups.SelectMany(g => g.Items).Single(i => i.DocumentType == "Dunning")
            .Documents.Single().Amount.ShouldBe(225m);

        var drafts = await service.GetExistingDraftsAsync("SalesOrder", so.Id, "DeliveryNote");
        drafts.Single().Amount.ShouldBe(360m);
    }
}
