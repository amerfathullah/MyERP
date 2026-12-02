using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 60:
/// - EInvoiceAppService.SubmitConsolidatedAsync rejects draft, already-valid, and incomplete company metadata;
///   CancelAsync propagates Cancelled status to consolidated child SalesInvoices.
/// - BatchPaymentAppService.GetOutstandingInvoicesAsync returns each invoice's ExchangeRate.
/// - PartyPerformanceAppService counts write-off/advance settled invoices as paid and converts FX to company currency.
/// - SupplierPaymentSummaryAppService counts write-off/advance settled invoices in PaymentTimeliness.
/// - InvoiceStatusUpdateJob caps AmountPaid against net payable (GrandTotal - WriteOffAmount - TotalAdvance).
/// </summary>
public class UpstreamBatch60ParityTests
{
    [Fact]
    public async Task EInvoice_SubmitConsolidated_ValidatesStatusAndCompany_AndCancelSyncsChildren()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var company = new Company(companyId, "Retail Sdn Bhd")
        {
            EnableLhdnInvoice = true,
            TaxId = "", // missing TIN
            MsicCode = "47111",
            RegistrationNumber = "202001012345",
        };

        var draftConsolidated = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CONS-DRAFT", DateTime.UtcNow.Date)
        {
            IsConsolidated = true,
        };
        draftConsolidated.AddItem(itemId, "POS Bundle", 1m, 100m, 0m);

        var postedMissingTin = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CONS-POST", DateTime.UtcNow.Date)
        {
            IsConsolidated = true,
        };
        postedMissingTin.AddItem(itemId, "POS Bundle", 1m, 100m, 0m);
        postedMissingTin.Submit();
        postedMissingTin.Post();

        var parentConsolidated = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CONS-PARENT", DateTime.UtcNow.Date)
        {
            IsConsolidated = true,
            EInvoiceStatus = EInvoiceStatus.Valid,
            LhdnUuid = "UUID-CONS-1",
        };
        parentConsolidated.AddItem(itemId, "POS Bundle", 1m, 200m, 0m);
        parentConsolidated.Submit();
        parentConsolidated.Post();

        var child1 = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CHILD-1", DateTime.UtcNow.Date)
        {
            ConsolidatedSalesInvoiceId = parentConsolidated.Id,
            EInvoiceStatus = EInvoiceStatus.Valid,
        };
        child1.AddItem(itemId, "POS 1", 1m, 100m, 0m);
        child1.Submit();
        child1.Post();

        var child2 = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-CHILD-2", DateTime.UtcNow.Date)
        {
            ConsolidatedSalesInvoiceId = parentConsolidated.Id,
            EInvoiceStatus = EInvoiceStatus.Valid,
        };
        child2.AddItem(itemId, "POS 2", 1m, 100m, 0m);
        child2.Submit();
        child2.Post();

        var submission = new EInvoiceSubmission(Guid.NewGuid(), companyId, "SalesInvoice", parentConsolidated.Id)
        {
            Status = "Valid",
            SubmissionUid = "SUB-CONS-1",
            DocumentUuid = "UUID-CONS-1",
            SubmittedAt = DateTime.UtcNow.AddHours(-2),
        };

        var lhdnClient = Substitute.For<ILhdnApiClient>();
        lhdnClient.CancelDocumentAsync(Arg.Any<string>(), "UUID-CONS-1", "Wrong total", Arg.Any<LhdnEnvironment>())
            .Returns(Task.FromResult(new LhdnCancelResponse { IsSuccess = true }));

        var submissionRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        submissionRepo.GetAsync(submission.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(submission);
        submissionRepo.FindAsync(submission.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(submission);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(draftConsolidated.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(draftConsolidated);
        siRepo.GetAsync(postedMissingTin.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(postedMissingTin);
        siRepo.GetAsync(parentConsolidated.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(parentConsolidated);
        siRepo.FindAsync(parentConsolidated.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(parentConsolidated);
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentConsolidated, child1, child2 }.AsQueryable()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns("tok-123");

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<EInvoiceSubmission, EInvoiceSubmissionDto>(Arg.Any<EInvoiceSubmission>())
            .Returns(ci => new EInvoiceSubmissionDto
            {
                Id = ci.Arg<EInvoiceSubmission>().Id,
                Status = ci.Arg<EInvoiceSubmission>().Status,
                DocumentUuid = ci.Arg<EInvoiceSubmission>().DocumentUuid,
            });
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var eInvoiceService = new EInvoiceService(
            lhdnClient,
            submissionRepo,
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>());

        var appService = new EInvoiceAppService(
            eInvoiceService,
            null!,
            null!,
            null!,
            null!,
            null!,
            submissionRepo,
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            companyRepo,
            settings)
        {
            LazyServiceProvider = lazy,
        };

        // 1) Draft consolidated invoice rejected
        var draftEx = await Should.ThrowAsync<BusinessException>(() =>
            appService.SubmitConsolidatedAsync(new SubmitEInvoiceDto { CompanyId = companyId, SourceDocumentId = draftConsolidated.Id }));
        draftEx.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);
        draftEx.Data["reason"]!.ToString()!.ShouldContain("Submitted or Posted");

        // 2) Already-Valid consolidated invoice rejected
        var validEx = await Should.ThrowAsync<BusinessException>(() =>
            appService.SubmitConsolidatedAsync(new SubmitEInvoiceDto { CompanyId = companyId, SourceDocumentId = parentConsolidated.Id }));
        validEx.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);
        validEx.Data["reason"]!.ToString()!.ShouldContain("Valid LHDN");

        // 3) Missing Company TIN rejected
        var tinEx = await Should.ThrowAsync<BusinessException>(() =>
            appService.SubmitConsolidatedAsync(new SubmitEInvoiceDto { CompanyId = companyId, SourceDocumentId = postedMissingTin.Id }));
        tinEx.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceValidationFailed);
        tinEx.Data["reason"]!.ToString()!.ShouldContain("TIN");

        // 4) CancelAsync propagates Cancelled status to parent AND child consolidated invoices
        var cancelResult = await appService.CancelAsync(new CancelEInvoiceDto
        {
            SubmissionId = submission.Id,
            Reason = "Wrong total",
        });
        cancelResult.Status.ShouldBe("Cancelled");
        parentConsolidated.EInvoiceStatus.ShouldBe(EInvoiceStatus.Cancelled);
        child1.EInvoiceStatus.ShouldBe(EInvoiceStatus.Cancelled);
        child2.EInvoiceStatus.ShouldBe(EInvoiceStatus.Cancelled);
    }

    [Fact]
    public async Task BatchPayment_GetOutstandingInvoices_PopulatesExchangeRateForSupplierAndCustomer()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var fxPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-USD-1", DateTime.UtcNow.Date)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.45m,
        };
        fxPi.AddItem(itemId, "Imported", 1m, 100m, 0m);
        fxPi.Submit();
        fxPi.Post();

        var fxSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-SGD-1", DateTime.UtcNow.Date)
        {
            CurrencyCode = "SGD",
            ExchangeRate = 3.35m,
        };
        fxSi.AddItem(itemId, "Exported", 1m, 200m, 0m);
        fxSi.Submit();
        fxSi.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetListAsync(Arg.Any<Expression<Func<PurchaseInvoice, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<PurchaseInvoice> { fxPi }));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetListAsync(Arg.Any<Expression<Func<SalesInvoice, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<SalesInvoice> { fxSi }));

        var svc = new BatchPaymentAppService(null!, siRepo, piRepo);

        var supplierInvoices = await svc.GetOutstandingInvoicesAsync(new GetOutstandingForBatchDto
        {
            CompanyId = companyId,
            PartyType = "Supplier",
            PartyId = supplierId,
        });
        supplierInvoices.ShouldHaveSingleItem();
        supplierInvoices[0].ExchangeRate.ShouldBe(4.45m);

        var customerInvoices = await svc.GetOutstandingInvoicesAsync(new GetOutstandingForBatchDto
        {
            CompanyId = companyId,
            PartyType = "Customer",
            PartyId = customerId,
        });
        customerInvoices.ShouldHaveSingleItem();
        customerInvoices[0].ExchangeRate.ShouldBe(3.35m);
    }

    [Fact]
    public async Task PartyPerformance_UsesFxCompanyCurrencyAndCountsAdvanceWriteOffSettledAsPaid()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var customer = new Customer(customerId, companyId, "Export Buyer") { CreditLimit = 1000m };

        // 1) USD invoice settled via advance + write-off (100 USD * 4.5 = 450 MYR revenue, 0 outstanding)
        var settledUsd = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-USD-PAID", today.AddDays(-20))
        {
            DueDate = today.AddDays(-5),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 50m,
            WriteOffAmount = 20m,
            TotalAdvance = 30m,
        };
        settledUsd.AddItem(itemId, "Goods", 1m, 100m, 0m);
        settledUsd.Submit();
        settledUsd.Post();

        // 2) USD open overdue invoice (200 USD * 4.5 = 900 MYR outstanding -> 90% of 1000 MYR credit limit)
        var openUsd = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-USD-OPEN", today.AddDays(-15))
        {
            DueDate = today.AddDays(-2),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        openUsd.AddItem(itemId, "Goods", 2m, 100m, 0m);
        openUsd.Submit();
        openUsd.Post();

        var fxPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-USD", today.AddDays(-10))
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        fxPi.AddItem(itemId, "Raw Mat", 1m, 300m, 0m);
        fxPi.Submit();
        fxPi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { settledUsd, openUsd }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SalesOrder>().AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fxPi }.AsQueryable()));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseOrder>().AsQueryable()));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseReceipt>().AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();

        var svc = new PartyPerformanceAppService(siRepo, soRepo, piRepo, poRepo, prRepo, custRepo, supRepo);

        var custPerf = await svc.GetCustomerPerformanceAsync(customerId, companyId);
        custPerf.TotalRevenue.ShouldBe(1350m);
        custPerf.CreditUsed.ShouldBe(900m);
        custPerf.CreditUtilizationPercent.ShouldBe(90);
        custPerf.OverdueInvoiceCount.ShouldBe(1);
        custPerf.TotalOverdueAmount.ShouldBe(900m);
        custPerf.AverageDaysToPayment.ShouldBe(15m); // settledUsd counted as paid via advance+writeOff
        custPerf.OnTimePaymentPercent.ShouldBe(100);

        var supPerf = await svc.GetSupplierPerformanceAsync(supplierId, companyId);
        supPerf.TotalSpend.ShouldBe(1350m);
    }

    [Fact]
    public async Task SupplierPaymentSummary_AndInvoiceStatusJob_RespectWriteOffAndAdvance()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        // Supplier invoice settled via 50% payment + 30% advance + 20% write-off -> 100% timely
        var settledPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-TIMELY", today.AddDays(-5))
        {
            DueDate = today.AddDays(10),
            AmountPaid = 500m,
            TotalAdvance = 300m,
            WriteOffAmount = 200m,
        };
        settledPi.AddItem(itemId, "Supply", 10m, 100m, 0m);
        settledPi.Submit();
        settledPi.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { settledPi }.AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Supplier(supplierId, companyId, "Vendor A") }.AsQueryable()));

        var summarySvc = new SupplierPaymentSummaryAppService(piRepo, supRepo);
        var report = await summarySvc.GetReportAsync(new RegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = today.AddDays(-30),
            ToDate = today,
        });
        report.Items.ShouldHaveSingleItem();
        report.Items[0].PaymentTimeliness.ShouldBe(100m);
        report.Items[0].TotalOutstanding.ShouldBe(0m);

        // InvoiceStatusUpdateJob: overpaid after write-off + advance must be capped so OutstandingAmount == 0
        var overpaidSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-OVER", today.AddDays(-5))
        {
            AmountPaid = 850m,
            WriteOffAmount = 100m,
            TotalAdvance = 200m,
        };
        overpaidSi.AddItem(itemId, "Goods", 10m, 100m, 0m); // GrandTotal = 1000, maxPaid = 700
        overpaidSi.Submit();
        overpaidSi.Post();

        var overpaidPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-OVER", today.AddDays(-5))
        {
            AmountPaid = 900m,
            WriteOffAmount = 50m,
            TotalAdvance = 250m,
        };
        overpaidPi.AddItem(itemId, "Supply", 10m, 100m, 0m); // GrandTotal = 1000, maxPaid = 700
        overpaidPi.Submit();
        overpaidPi.Post();

        var jobSiRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        jobSiRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { overpaidSi }.AsQueryable()));
        var jobPiRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        jobPiRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { overpaidPi }.AsQueryable()));

        var job = new InvoiceStatusUpdateJob(jobSiRepo, jobPiRepo, NullLogger<InvoiceStatusUpdateJob>.Instance);
        await job.ExecuteAsync(new InvoiceStatusUpdateJobArgs { CompanyId = companyId });

        overpaidSi.AmountPaid.ShouldBe(700m);
        overpaidSi.OutstandingAmount.ShouldBe(0m);
        overpaidPi.AmountPaid.ShouldBe(700m);
        overpaidPi.OutstandingAmount.ShouldBe(0m);
    }
}
