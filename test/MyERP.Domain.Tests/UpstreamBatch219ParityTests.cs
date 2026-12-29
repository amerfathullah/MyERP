using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.BackgroundJobs;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Caching;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 219:
/// - MonthlySalesCacheJob includes posted credit notes/returns to compute net monthly sales.
/// - StatementAutoEmailJob excludes future-dated invoices (IssueDate > asOfDate) and inactive customers.
/// - ProductionPlanningReportAppService scopes active BOMs by company and prefers the default BOM.
/// - EInvoiceConsolidationService skips consolidated-parent linking for invoices whose items all exceed RM 10,000.
/// </summary>
public class UpstreamBatch219ParityTests
{
    [Fact]
    public async Task MonthlySalesCacheJob_IncludesPostedReturnsToComputeNetMonthlySales()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var asOf = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);
        var postingDate = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var sale = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-219-1", postingDate);
        sale.AddItem(itemId, "Widget", 5m, 100m, 0m); // +500
        sale.Submit();
        sale.Post();

        var creditNote = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "CN-219-1", postingDate)
        {
            IsReturn = true,
        };
        creditNote.AddItem(itemId, "Widget Return", -1m, 120m, 0m); // -120
        creditNote.Submit();
        creditNote.Post();

        MonthlySalesCacheItem? cached = null;
        var cache = Substitute.For<IDistributedCache<MonthlySalesCacheItem>>();
        cache.SetAsync(
                Arg.Any<string>(),
                Arg.Do<MonthlySalesCacheItem>(item => cached = item),
                Arg.Any<DistributedCacheEntryOptions?>(),
                Arg.Any<bool?>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sale, creditNote }.AsQueryable()));

        var job = new MonthlySalesCacheJob(siRepo, cache, NullLogger<MonthlySalesCacheJob>.Instance);
        await job.ExecuteAsync(new MonthlySalesCacheJobArgs { CompanyId = companyId, AsOfDate = asOf });

        cached.ShouldNotBeNull();
        cached!.Buckets.ShouldHaveSingleItem();
        cached.Buckets[0].TotalAmount.ShouldBe(380m);
        cached.Buckets[0].InvoiceCount.ShouldBe(2);
    }

    [Fact]
    public async Task StatementAutoEmailJob_ExcludesFutureDatedInvoicesAndInactiveCustomers()
    {
        var companyId = Guid.NewGuid();
        var activeCustomerId = Guid.NewGuid();
        var inactiveCustomerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var asOfDate = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "MY Corp") { CurrencyCode = "MYR" };
        var activeCustomer = new Customer(activeCustomerId, companyId, "Active Buyer")
        {
            Email = "active@example.com",
            IsActive = true,
        };
        var inactiveCustomer = new Customer(inactiveCustomerId, companyId, "Inactive Buyer")
        {
            Email = "inactive@example.com",
            IsActive = false,
        };

        activeCustomer.SetStatementSchedule(StatementFrequency.Monthly, asOfDate);
        inactiveCustomer.SetStatementSchedule(StatementFrequency.Monthly, asOfDate);

        var currentInvoice = new SalesInvoice(Guid.NewGuid(), companyId, activeCustomerId, "SI-219-CURR", asOfDate.AddDays(-5));
        currentInvoice.AddItem(itemId, "Service", 1m, 250m, 0m);
        currentInvoice.Submit();
        currentInvoice.Post();

        var futureInvoice = new SalesInvoice(Guid.NewGuid(), companyId, activeCustomerId, "SI-219-FUT", asOfDate.AddDays(5));
        futureInvoice.AddItem(itemId, "Future Service", 1m, 999m, 0m);
        futureInvoice.Submit();
        futureInvoice.Post();

        var inactiveCustomerInvoice = new SalesInvoice(Guid.NewGuid(), companyId, inactiveCustomerId, "SI-219-INACT", asOfDate.AddDays(-3));
        inactiveCustomerInvoice.AddItem(itemId, "Legacy", 1m, 400m, 0m);
        inactiveCustomerInvoice.Submit();
        inactiveCustomerInvoice.Post();

        var template = new EmailTemplate(
            Guid.NewGuid(),
            "DefaultStatement",
            "Statement {{company_name}}",
            "Outstanding: {{total_outstanding}} ({{invoice_count}})")
        {
            DocumentType = "StatementOfAccounts",
            IsEnabled = true,
        };

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetQueryableAsync()
            .Returns(Task.FromResult(new[] { activeCustomer, inactiveCustomer }.AsQueryable()));
        customerRepo.GetAsync(activeCustomerId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(activeCustomer));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync()
            .Returns(Task.FromResult(new[] { currentInvoice, futureInvoice, inactiveCustomerInvoice }.AsQueryable()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));

        var templateRepo = Substitute.For<IRepository<EmailTemplate, Guid>>();
        templateRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { template }.AsQueryable()));

        var emailSender = Substitute.For<IEmailSender>();
        var pdfService = Substitute.For<IDocumentPdfService>();
        var emailService = new DocumentEmailService(emailSender, templateRepo, companyRepo, pdfService);

        var paymentRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        paymentRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<PaymentEntry, object>>[]>())
            .Returns(Array.Empty<PaymentEntry>().AsQueryable());
        var statementSender = new StatementEmailSender(siRepo, paymentRepo, emailService);
        var job = new StatementAutoEmailJob(
            customerRepo, siRepo, companyRepo, statementSender,
            Substitute.For<Volo.Abp.Uow.IUnitOfWorkManager>(), Substitute.For<ILogger<StatementAutoEmailJob>>());

        await job.ExecuteAsync(new StatementAutoEmailJobArgs { CompanyId = companyId, AsOfDate = asOfDate });

        await emailSender.Received(1).SendAsync(
            "active@example.com",
            Arg.Any<string>(),
            Arg.Is<string>(body => body.Contains("250.00") && body.Contains("(1)")),
            Arg.Any<bool>(),
            Arg.Any<AdditionalEmailSendingArgs?>());

        await emailSender.DidNotReceive().SendAsync(
            "inactive@example.com",
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<AdditionalEmailSendingArgs?>());
    }

    [Fact]
    public async Task ProductionPlanningReportAppService_ScopesBomByCompanyAndPrefersDefaultBom()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var fgId = Guid.NewGuid();
        var rmWrongCompanyId = Guid.NewGuid();
        var rmNonDefaultId = Guid.NewGuid();
        var rmDefaultId = Guid.NewGuid();
        var whId = Guid.NewGuid();

        var fg = new Item(fgId, companyA, "FG-219", "Finished Pump", ItemType.Goods);
        var rmWrongCompany = new Item(rmWrongCompanyId, companyB, "RM-OTHER-CO", "Other Co Raw", ItemType.Goods);
        var rmNonDefault = new Item(rmNonDefaultId, companyA, "RM-ALT", "Alt Raw", ItemType.Goods);
        var rmDefault = new Item(rmDefaultId, companyA, "RM-DEFAULT", "Default Raw", ItemType.Goods);
        var wh = new Warehouse(whId, companyA, "Main Store");

        var bomOtherCompanyId = Guid.NewGuid();
        var bomOtherCompany = new BillOfMaterials(bomOtherCompanyId, companyB, "BOM-A-OTHER", fgId)
        {
            IsActive = true,
            IsDefault = true,
        };
        bomOtherCompany.AddItem(new BomItem(Guid.NewGuid(), bomOtherCompanyId, rmWrongCompanyId, "Other Co Raw", 9m, 10m));

        var bomNonDefaultId = Guid.NewGuid();
        var bomNonDefault = new BillOfMaterials(bomNonDefaultId, companyA, "BOM-B-NONDEF", fgId)
        {
            IsActive = true,
            IsDefault = false,
        };
        bomNonDefault.AddItem(new BomItem(Guid.NewGuid(), bomNonDefaultId, rmNonDefaultId, "Alt Raw", 5m, 10m));

        var bomDefaultId = Guid.NewGuid();
        var bomDefault = new BillOfMaterials(bomDefaultId, companyA, "BOM-Z-DEFAULT", fgId)
        {
            IsActive = true,
            IsDefault = true,
        };
        bomDefault.AddItem(new BomItem(Guid.NewGuid(), bomDefaultId, rmDefaultId, "Default Raw", 2m, 10m));

        var so = new SalesOrder(Guid.NewGuid(), companyA, customerId, "SO-219-1", new DateTime(2026, 12, 1));
        so.AddItem(fgId, "Finished Pump", 4m, 200m, 0m);
        so.Submit();

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(new[] { so }.AsQueryable());
        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.WithDetailsAsync(Arg.Any<Expression<Func<BillOfMaterials, object>>[]>())
            .Returns(new[] { bomOtherCompany, bomNonDefault, bomDefault }.AsQueryable());
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseOrder, object>>[]>())
            .Returns(Array.Empty<PurchaseOrder>().AsQueryable());
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetListAsync().Returns(new List<Bin>());
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync().Returns(new List<Item> { fg, rmWrongCompany, rmNonDefault, rmDefault });
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync().Returns(new List<Warehouse> { wh });

        var service = new ProductionPlanningReportAppService(
            woRepo, soRepo, mrRepo, bomRepo, poRepo, binRepo, itemRepo, whRepo);

        var report = await service.GetReportAsync(new ProductionPlanningReportFilterDto
        {
            CompanyId = companyA,
            BasedOn = "SalesOrder",
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].RawMaterialCode.ShouldBe("RM-DEFAULT");
        report.Rows[0].RequiredQty.ShouldBe(8m);
    }

    [Fact]
    public async Task EInvoiceConsolidationService_DoesNotLinkFullyExcludedHighValueInvoiceToConsolidatedInvoice()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemHighId = Guid.NewGuid();
        var itemLowId = Guid.NewGuid();
        var today = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var highValueOnlyInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-219-HIGH", today);
        highValueOnlyInv.AddItem(itemHighId, "Industrial Server", 1m, 15000m, 0m);
        highValueOnlyInv.Submit();
        highValueOnlyInv.Post();

        var lowValueInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-219-LOW", today);
        lowValueInv.AddItem(itemLowId, "Cable", 1m, 500m, 0m);
        lowValueInv.Submit();
        lowValueInv.Post();

        var b2cCustomer = new Customer(customerId, companyId, "Walk-In Customer");

        var insertedInvoices = new List<SalesInvoice>();
        var updatedInvoices = new List<SalesInvoice>();
        var insertedLinks = new List<EInvoiceConsolidation>();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { highValueOnlyInv, lowValueInv }.AsQueryable()));
        siRepo.InsertAsync(Arg.Do<SalesInvoice>(si => insertedInvoices.Add(si)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<SalesInvoice>()));
        siRepo.UpdateAsync(Arg.Do<SalesInvoice>(si => updatedInvoices.Add(si)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<SalesInvoice>()));

        var consRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();
        consRepo.GetListAsync(Arg.Any<Expression<Func<EInvoiceConsolidation, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<EInvoiceConsolidation>()));
        consRepo.InsertAsync(Arg.Do<EInvoiceConsolidation>(c => insertedLinks.Add(c)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<EInvoiceConsolidation>()));

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { b2cCustomer }.AsQueryable()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var service = new EInvoiceConsolidationService(siRepo, consRepo, custRepo, guidGen, new MyERP.EInvoice.SequentialDocumentNumberGenerator());
        var createdIds = await service.ConsolidateInvoicesAsync(
            new List<Guid> { highValueOnlyInv.Id, lowValueInv.Id },
            companyId);

        createdIds.Count.ShouldBe(2); // 1 consolidated invoice + 1 single split invoice
        var consolidatedInv = insertedInvoices.Single(i => i.IsConsolidated);
        var splitSingleInv = insertedInvoices.Single(i => !i.IsConsolidated);

        highValueOnlyInv.ConsolidatedSalesInvoiceId.ShouldBeNull();
        lowValueInv.ConsolidatedSalesInvoiceId.ShouldBe(consolidatedInv.Id);
        updatedInvoices.ShouldHaveSingleItem();
        updatedInvoices[0].Id.ShouldBe(lowValueInv.Id);

        insertedLinks.Count.ShouldBe(2);
        insertedLinks.ShouldContain(l => l.ConsolidatedInvoiceId == consolidatedInv.Id && l.OriginalInvoiceId == lowValueInv.Id);
        insertedLinks.ShouldContain(l => l.ConsolidatedInvoiceId == splitSingleInv.Id && l.OriginalInvoiceId == highValueOnlyInv.Id);
        insertedLinks.ShouldNotContain(l => l.ConsolidatedInvoiceId == consolidatedInv.Id && l.OriginalInvoiceId == highValueOnlyInv.Id);
    }
}
