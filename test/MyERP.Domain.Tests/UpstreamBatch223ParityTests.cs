using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.BackgroundJobs;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 223:
/// - ExchangeRateAutoFetchJob refreshes stale currency pairs from external provider instead of returning old DB rows.
/// - RecurringJournalEntryJob disables expired repeats as of AsOfDate, skips closed fiscal years, and copies PartyType/PartyId.
/// - RecurringSalesOrderJob disables expired repeats relative to args.AsOfDate (not wall clock).
/// - EInvoiceAppService honors EInvoice.DocumentVersion="1.0" even when a certificate is configured (skips XAdES signing).
/// </summary>
public class UpstreamBatch223ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        return lazy;
    }

    [Fact]
    public async Task ExchangeRateAutoFetchJob_RefreshesStalePairFromExternalProviderAndPersistsNewRate()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        var staleEntry = new CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 4.40m, asOf.AddDays(-5));

        var inserted = new List<CurrencyExchange>();
        var repo = Substitute.For<IRepository<CurrencyExchange, Guid>>();
        repo.GetQueryableAsync().Returns(Task.FromResult(new[] { staleEntry }.AsQueryable()));
        repo.InsertAsync(Arg.Do<CurrencyExchange>(e => inserted.Add(e)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<CurrencyExchange>()));

        var provider = Substitute.For<ICurrencyExchangeProvider>();
        provider.FetchRateAsync("USD", "MYR", asOf).Returns(Task.FromResult<decimal?>(4.52m));

        var exchangeService = new CurrencyExchangeService(repo, provider, NullLogger<CurrencyExchangeService>.Instance)
        {
            LazyServiceProvider = BuildLazy(),
        };

        var job = new ExchangeRateAutoFetchJob(exchangeService, NullLogger<ExchangeRateAutoFetchJob>.Instance);
        await job.ExecuteAsync(new ExchangeRateAutoFetchJobArgs
        {
            CompanyId = companyId,
            MaxStaleDays = 1,
            AsOfDate = asOf,
        });

        await provider.Received(1).FetchRateAsync("USD", "MYR", asOf);
        inserted.ShouldHaveSingleItem();
        inserted[0].FromCurrency.ShouldBe("USD");
        inserted[0].ToCurrency.ShouldBe("MYR");
        inserted[0].ExchangeRate.ShouldBe(4.52m);
        inserted[0].Date.ShouldBe(asOf);
    }

    [Fact]
    public async Task RecurringJournalEntryJob_SkipsClosedFiscalYearAndCopiesPartyFieldsOnOpenFiscalYear()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026-CLOSED", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))
        {
            IsClosed = true,
        };
        var openFy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026-OPEN", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        var acc1 = Guid.NewGuid();
        var acc2 = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var templateJe = new JournalEntry(Guid.NewGuid(), companyId, openFy.Id, new DateTime(2026, 5, 15));
        templateJe.AddLine(acc1, 500m, true, "Rent");
        templateJe.AddLine(acc2, 500m, false, "Payable");
        templateJe.Lines.Last().PartyType = "Supplier";
        templateJe.Lines.Last().PartyId = partyId;

        var dueRepeat = new AutoRepeat(
            Guid.NewGuid(), companyId, "JournalEntry", templateJe.Id,
            RepeatFrequency.Monthly, asOf, asOf.AddYears(1));

        var arRepo = Substitute.For<IRepository<AutoRepeat, Guid>>();
        arRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { dueRepeat }.AsQueryable()));
        arRepo.GetAsync(dueRepeat.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(dueRepeat));
        arRepo.UpdateAsync(Arg.Any<AutoRepeat>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<AutoRepeat>()));

        var insertedJes = new List<JournalEntry>();
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.FindAsync(templateJe.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<JournalEntry?>(templateJe));
        jeRepo.InsertAsync(Arg.Do<JournalEntry>(j => insertedJes.Add(j)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<JournalEntry>()));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetListAsync(Arg.Any<Expression<Func<FiscalYear, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.Arg<Expression<Func<FiscalYear, bool>>>().Compile();
                return Task.FromResult(new[] { closedFy }.Where(pred).ToList());
            });

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var arService = new AutoRepeatService(arRepo);
        var job = new RecurringJournalEntryJob(
            arRepo, jeRepo, fyRepo, arService, guidGen, NullLogger<RecurringJournalEntryJob>.Instance);

        // 1) Closed FY only -> must NOT generate JE
        await job.ExecuteAsync(new RecurringJournalEntryJobArgs { CompanyId = companyId, AsOfDate = asOf });
        insertedJes.ShouldBeEmpty();

        // 2) Open FY present -> generates JE and preserves PartyType/PartyId
        fyRepo.GetListAsync(Arg.Any<Expression<Func<FiscalYear, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.Arg<Expression<Func<FiscalYear, bool>>>().Compile();
                return Task.FromResult(new[] { closedFy, openFy }.Where(pred).ToList());
            });

        await job.ExecuteAsync(new RecurringJournalEntryJobArgs { CompanyId = companyId, AsOfDate = asOf });
        insertedJes.ShouldHaveSingleItem();
        insertedJes[0].FiscalYearId.ShouldBe(openFy.Id);
        insertedJes[0].Lines.Last().PartyType.ShouldBe("Supplier");
        insertedJes[0].Lines.Last().PartyId.ShouldBe(partyId);
    }

    [Fact]
    public async Task RecurringSalesOrderJob_DisablesExpiredRepeatRelativeToAsOfDate()
    {
        var companyId = Guid.NewGuid();
        var futureAsOf = new DateTime(2030, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        var expiredRepeat = new AutoRepeat(
            Guid.NewGuid(), companyId, "SalesOrder", Guid.NewGuid(),
            RepeatFrequency.Monthly, new DateTime(2030, 1, 1), new DateTime(2030, 5, 31));

        var arRepo = Substitute.For<IRepository<AutoRepeat, Guid>>();
        arRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { expiredRepeat }.AsQueryable()));
        arRepo.UpdateAsync(Arg.Any<AutoRepeat>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<AutoRepeat>()));

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        var fxService = new CurrencyExchangeService(
            Substitute.For<IRepository<CurrencyExchange, Guid>>(),
            Substitute.For<ICurrencyExchangeProvider>(),
            NullLogger<CurrencyExchangeService>.Instance);
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var job = new RecurringSalesOrderJob(
            arRepo, soRepo, compRepo, fxService, numGen, guidGen,
            NullLogger<RecurringSalesOrderJob>.Instance, new AutoRepeatService(arRepo));

        await job.ExecuteAsync(new RecurringSalesOrderJobArgs { CompanyId = companyId, AsOfDate = futureAsOf });

        expiredRepeat.IsEnabled.ShouldBeFalse();
        await soRepo.DidNotReceive().InsertAsync(Arg.Any<SalesOrder>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EInvoiceAppService_RespectsDocumentVersion10SettingAndSkipsSigningWhenPinned()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var company = new Company(companyId, "MY Corp")
        {
            EnableLhdnInvoice = true,
            TaxId = "C1234567890",
            MsicCode = "62010",
            RegistrationNumber = "202001012345",
            CurrencyCode = "MYR",
        };
        var customer = new Customer(customerId, companyId, "Acme Buyer") { Tin = "C9876543210" };
        var invoice = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-V10-001", today)
        {
            IsSubmitToLhdn = true,
            BuyerTin = "C9876543210",
            CurrencyCode = "MYR",
        };
        invoice.AddItem(itemId, "Consulting", 1m, 100m, 0m);
        invoice.Submit();
        invoice.Post();

        string? submittedXml = null;
        var lhdnClient = Substitute.For<ILhdnApiClient>();
        lhdnClient.SubmitDocumentAsync(Arg.Any<string>(), Arg.Do<string>(x => submittedXml = x), Arg.Any<LhdnEnvironment>())
            .Returns(Task.FromResult(new LhdnSubmissionResponse
            {
                IsSuccess = true,
                StatusCode = 202,
                SubmissionUid = "SUB-V10",
                DocumentUuid = "UUID-V10",
            }));

        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        subRepo.InsertAsync(Arg.Any<EInvoiceSubmission>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<EInvoiceSubmission>()));
        var logRepo = Substitute.For<IRepository<LhdnSuccessLog, Guid>>();
        logRepo.InsertAsync(Arg.Any<LhdnSuccessLog>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<LhdnSuccessLog>()));
        var consRepo = Substitute.For<IRepository<EInvoiceConsolidation, Guid>>();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(invoice.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(invoice));
        siRepo.UpdateAsync(Arg.Any<SalesInvoice>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<SalesInvoice>()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(customer));
        custRepo.FindAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Customer?>(customer));
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(company));

        var settings = Substitute.For<ISettingProvider>();
        // Certificate configured (invalid base64 would throw if Sign were erroneously called!)
        settings.GetOrNullAsync("EInvoice.CertificatePfxBase64").Returns(Task.FromResult<string?>("NOT_BASE64_SHOULD_NOT_SIGN"));
        settings.GetOrNullAsync("EInvoice.CertificatePassword").Returns(Task.FromResult<string?>("secret"));
        settings.GetOrNullAsync("EInvoice.DocumentVersion").Returns(Task.FromResult<string?>("1.0"));
        settings.GetOrNullAsync("EInvoice.Environment").Returns(Task.FromResult<string?>("Sandbox"));
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns(Task.FromResult<string?>("valid-token"));
        settings.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(Task.FromResult<string?>(DateTime.UtcNow.AddHours(1).ToString("O")));

        var itemRepo = Substitute.For<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<MyERP.Inventory.Entities.Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<MyERP.Inventory.Entities.Item>()));

        var lazy = BuildLazy();
        lazy.LazyGetService<IRepository<DocumentActivityLog, Guid>>().Returns((IRepository<DocumentActivityLog, Guid>?)null);
        var mapper = Substitute.For<Volo.Abp.ObjectMapping.IObjectMapper>();
        mapper.Map<EInvoiceSubmission, EInvoiceSubmissionDto>(Arg.Any<EInvoiceSubmission>())
            .Returns(ci => new EInvoiceSubmissionDto { Id = ci.Arg<EInvoiceSubmission>().Id, Status = ci.Arg<EInvoiceSubmission>().Status });
        lazy.LazyGetService<Volo.Abp.ObjectMapping.IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<Volo.Abp.ObjectMapping.IObjectMapper>().Returns(mapper);

        var eInvoiceService = new EInvoiceService(lhdnClient, subRepo, logRepo) { LazyServiceProvider = lazy };
        var validationService = new EInvoiceValidationService(compRepo, custRepo, suppRepo, siRepo, piRepo, consRepo);
        var consolidationService = new EInvoiceConsolidationService(siRepo, consRepo, custRepo, Substitute.For<IGuidGenerator>(), new MyERP.EInvoice.SequentialDocumentNumberGenerator());
        var taxpayerService = new TaxpayerValidationService(lhdnClient, settings);

        var appService = new EInvoiceAppService(
            eInvoiceService,
            new InvoiceDocumentBuilder(),
            new InvoiceDocumentSigner(),
            validationService,
            consolidationService,
            taxpayerService,
            subRepo,
            consRepo,
            logRepo,
            siRepo,
            piRepo,
            custRepo,
            suppRepo,
            compRepo,
            settings,
            itemRepo)
        {
            LazyServiceProvider = lazy,
        };

        await appService.SubmitAsync(new SubmitEInvoiceDto
        {
            CompanyId = companyId,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = invoice.Id,
        });

        submittedXml.ShouldNotBeNull();
        submittedXml!.ShouldContain("listVersionID=\"1.0\"");
        submittedXml.ShouldNotContain("ds:Signature");
    }
}
