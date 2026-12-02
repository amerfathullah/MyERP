using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 65:
/// - SalesRegisterAppService &amp; PurchaseRegisterAppService convert TotalNet, TotalTax, TotalGrand
///   to company currency via ExchangeRate in both standard and ledger modes.
/// - SalesPipelineAppService converts OrdersThisMonthAmount to company currency via ExchangeRate.
/// - SupplierAppService.GetSupplierOverviewAsync converts FX position, trend, pipeline, and ageing
///   metrics to company currency.
/// </summary>
public class UpstreamBatch65ParityTests
{
    [Fact]
    public async Task SalesRegister_GetReport_ConvertsFxTotalsInStandardAndLedgerModes()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // 100 USD net + 10 USD tax = 110 USD grand @ 4.5 => 450 net, 45 tax, 495 grand
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-REG-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export Widget", 1m, 100m, 10m);
        usdSi.Submit();
        usdSi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));

        var svc = new SalesRegisterAppService(siRepo, peRepo);

        var standard = await svc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
            IncludePayments = false,
        });
        standard.TotalNet.ShouldBe(450m);
        standard.TotalTax.ShouldBe(45m);
        standard.TotalGrand.ShouldBe(495m);

        var ledger = await svc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            FromDate = today.AddDays(-1),
            ToDate = today,
            IncludePayments = true,
        });
        ledger.TotalNet.ShouldBe(450m);
        ledger.TotalTax.ShouldBe(45m);
        ledger.TotalGrand.ShouldBe(495m);
    }

    [Fact]
    public async Task PurchaseRegister_GetReport_ConvertsFxTotalsInStandardAndLedgerModes()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // 200 USD net + 20 USD tax = 220 USD grand @ 4.5 => 900 net, 90 tax, 990 grand
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-REG-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPi.AddItem(itemId, "Import Material", 1m, 200m, 20m);
        usdPi.Submit();
        usdPi.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));
        peRepo.WithDetailsAsync(Arg.Any<Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));

        var svc = new PurchaseRegisterAppService(piRepo, peRepo);

        var standard = await svc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-1),
            ToDate = today,
            IncludePayments = false,
        });
        standard.TotalNet.ShouldBe(900m);
        standard.TotalTax.ShouldBe(90m);
        standard.TotalGrand.ShouldBe(990m);

        var ledger = await svc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            FromDate = today.AddDays(-1),
            ToDate = today,
            IncludePayments = true,
        });
        ledger.TotalNet.ShouldBe(900m);
        ledger.TotalTax.ShouldBe(90m);
        ledger.TotalGrand.ShouldBe(990m);
    }

    [Fact]
    public async Task SalesPipeline_GetPipelineData_ConvertsOrdersThisMonthAmountViaExchangeRate()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var usdSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-PIPE-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSo.AddItem(itemId, "Export Order", 1m, 100m, 0m);
        usdSo.Submit();

        var leadRepo = Substitute.For<IRepository<Lead, Guid>>();
        leadRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Lead>().AsQueryable()));
        var oppRepo = Substitute.For<IRepository<Opportunity, Guid>>();
        oppRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Opportunity>().AsQueryable()));
        var qtnRepo = Substitute.For<IRepository<Quotation, Guid>>();
        qtnRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Quotation>().AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSo }.AsQueryable()));
        var stageRepo = Substitute.For<IRepository<SalesStage, Guid>>();
        stageRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesStage>().AsQueryable()));

        var svc = new SalesPipelineAppService(leadRepo, oppRepo, qtnRepo, soRepo, stageRepo);
        var pipeline = await svc.GetPipelineDataAsync(companyId);

        pipeline.OrdersThisMonth.ShouldBe(1);
        pipeline.OrdersThisMonthAmount.ShouldBe(450m);
    }

    [Fact]
    public async Task SupplierAppService_GetSupplierOverview_ConvertsFxTotalsToCompanyCurrency()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var supplier = new Supplier(supplierId, companyId, "US Vendor");

        // USD Purchase Invoice: 100 USD @ 4.5 = 450 MYR; 20 USD cash paid (90 MYR); 80 USD outstanding (360 MYR), overdue by 5 days
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-OV-USD", today)
        {
            DueDate = today.AddDays(-5),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 20m,
        };
        usdPi.AddItem(itemId, "Imported Part", 1m, 100m, 0m);
        usdPi.Submit();
        usdPi.Post();

        // USD PaymentEntry: 50 USD @ 4.5 => TotalSettledBaseAmount 225 MYR, UnallocatedAmount 50 USD => 225 MYR
        var usdPe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Pay, today, 50m, Guid.NewGuid(), Guid.NewGuid())
        {
            PaymentNumber = "PE-OV-USD",
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            PartyType = "Supplier",
            PartyId = supplierId,
        };
        usdPe.Submit();

        // USD SupplierQuotation: 200 USD @ 4.5 = 900 MYR
        var usdSq = new SupplierQuotation(Guid.NewGuid(), companyId, supplierId, today)
        {
            Currency = "USD",
            ExchangeRate = 4.5m,
        };
        usdSq.AddItem(itemId, 2m, 100m, "Part", "Nos");
        usdSq.Submit();

        // USD PurchaseOrder: 2 * 50 USD = 100 USD @ 4.5 = 450 MYR pending receipt
        var usdPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-OV-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdPo.AddItem(itemId, "Part", 2m, 50m, 0m);
        usdPo.Submit();

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId).Returns(Task.FromResult(supplier));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId).Returns(Task.FromResult(company));

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPe }.AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.WithDetailsAsync(Arg.Any<Expression<Func<JournalEntry, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<JournalEntry>().AsQueryable()));

        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { usdPo }.AsQueryable()));

        var scRepo = Substitute.For<IRepository<SupplierScorecard, Guid>>();
        scRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SupplierScorecard>().AsQueryable()));

        var sqRepo = Substitute.For<IRepository<SupplierQuotation, Guid>>();
        sqRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSq }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseInvoice, Guid>>().Returns(piRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazy.LazyGetRequiredService<IRepository<JournalEntry, Guid>>().Returns(jeRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>().Returns(poRepo);
        lazy.LazyGetRequiredService<IRepository<SupplierScorecard, Guid>>().Returns(scRepo);
        lazy.LazyGetRequiredService<IRepository<SupplierQuotation, Guid>>().Returns(sqRepo);

        var svc = new SupplierAppService(supplierRepo) { LazyServiceProvider = lazy };
        var overview = await svc.GetSupplierOverviewAsync(new GetSupplierOverviewInputDto
        {
            SupplierId = supplierId,
            CompanyId = companyId,
            Period = "Last 12 months",
        });

        overview.Position.NetPurchases.Value.ShouldBe(450m);
        overview.Position.Outstanding.Value.ShouldBe(360m);
        overview.Position.Overdue.Value.ShouldBe(360m);
        overview.Position.Advances.Value.ShouldBe(225m);
        overview.Trend.TotalPurchased.ShouldBe(450m);
        overview.Trend.TotalPaid.ShouldBe(315m); // 225 PE + 90 cash invoice
        overview.Pipeline.Quotations.Value.ShouldBe(900m);
        overview.Pipeline.Receipt.Value.ShouldBe(450m);
        overview.Ageing.Total.ShouldBe(360m);
        overview.Ageing.Overdue.ShouldBe(360m);
    }
}
