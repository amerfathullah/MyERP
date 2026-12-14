using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.CRM;
using MyERP.CRM.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 197):
/// - EInvoiceAppService auto-refreshes expired UTC tokens in ResolveAccessTokenAsync and persists EInvoice.TokenExpiresAt in ForceRefreshAccessTokenAsync
/// - TaxpayerValidationService proactively refreshes expired UTC tokens and rejects unrefreshable expired tokens
/// - OpportunityAppService.DeleteAsync blocks deleting Converted/Closed opportunities or opportunities with active quotations
/// - BankClearanceAppService.GetEntriesAsync rejects group and cross-company bank accounts
/// </summary>
public class UpstreamBatch197ParityTests
{
    private static IAbpLazyServiceProvider CreateBaseLazyProvider()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        var objectMapper = Substitute.For<IObjectMapper>();
        objectMapper.Map<EInvoiceSubmission, EInvoiceSubmissionDto>(Arg.Any<EInvoiceSubmission>())
            .Returns(ci =>
            {
                var sub = ci.Arg<EInvoiceSubmission>();
                return new EInvoiceSubmissionDto { Id = sub.Id, Status = sub.Status, DocumentUuid = sub.DocumentUuid };
            });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(objectMapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(objectMapper);
        return lazy;
    }

    private static bool IsFutureUtcTimestamp(string? value) =>
        DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var exp)
        && exp > DateTime.UtcNow.AddMinutes(45);

    [Fact]
    public async Task EInvoiceAppService_RefreshStatusAsync_RefreshesExpiredUtcToken_AndPersistsTokenExpiry()
    {
        var companyId = Guid.NewGuid();
        var subId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var submission = new EInvoiceSubmission(subId, companyId, "SalesInvoice", invoiceId)
        {
            SubmissionUid = "SUB-EXP-1",
            Status = "Pending",
        };
        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        subRepo.GetAsync(subId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(submission);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(invoiceId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns((SalesInvoice?)null);

        var apiClient = Substitute.For<ILhdnApiClient>();
        apiClient.GetAccessTokenAsync("cid", "csec", LhdnEnvironment.Sandbox).Returns("fresh-tok-197");
        apiClient.GetDocumentStatusAsync("fresh-tok-197", "SUB-EXP-1", LhdnEnvironment.Sandbox)
            .Returns(new LhdnStatusResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                Status = "Valid",
                DocumentUuid = "UUID-197",
                LongId = "LONG-197",
            });

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns("stale-tok");
        settings.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(DateTime.UtcNow.AddMinutes(-10).ToString("O"));
        settings.GetOrNullAsync("EInvoice.ClientId").Returns("cid");
        settings.GetOrNullAsync("EInvoice.ClientSecret").Returns("csec");

        var savedSettings = new Dictionary<string, string?>();
        var settingManager = Substitute.For<ISettingManager>();
        settingManager.When(x => x.SetAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<bool>()))
            .Do(ci => savedSettings[ci.ArgAt<string>(0)] = ci.ArgAt<string?>(1));
        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<ILhdnApiClient>().Returns(apiClient);
        lazy.LazyGetService<ISettingManager>().Returns(settingManager);

        var eInvoiceService = new EInvoiceService(
            apiClient,
            subRepo,
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>());

        var service = new EInvoiceAppService(
            eInvoiceService,
            null!, null!, null!, null!,
            new TaxpayerValidationService(apiClient, settings),
            subRepo,
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            settings)
        {
            LazyServiceProvider = lazy,
        };

        var dto = await service.RefreshStatusAsync(subId);

        dto.Status.ShouldBe("Valid");
        await apiClient.Received(1).GetAccessTokenAsync("cid", "csec", LhdnEnvironment.Sandbox);
        await apiClient.DidNotReceive().GetDocumentStatusAsync("stale-tok", Arg.Any<string>(), Arg.Any<LhdnEnvironment>());
        savedSettings.ShouldContainKey("EInvoice.AccessToken");
        savedSettings["EInvoice.AccessToken"].ShouldBe("fresh-tok-197");
        savedSettings.ShouldContainKey("EInvoice.TokenExpiresAt");
        IsFutureUtcTimestamp(savedSettings["EInvoice.TokenExpiresAt"]).ShouldBeTrue();
    }

    [Fact]
    public async Task EInvoiceAppService_RefreshStatusAsync_ReusesValidNonExpiredUtcToken()
    {
        var companyId = Guid.NewGuid();
        var subId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var submission = new EInvoiceSubmission(subId, companyId, "SalesInvoice", invoiceId)
        {
            SubmissionUid = "SUB-VALID-1",
            Status = "Pending",
        };
        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        subRepo.GetAsync(subId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(submission);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(invoiceId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns((SalesInvoice?)null);

        var apiClient = Substitute.For<ILhdnApiClient>();
        apiClient.GetDocumentStatusAsync("valid-tok", "SUB-VALID-1", LhdnEnvironment.Sandbox)
            .Returns(new LhdnStatusResponse { IsSuccess = true, StatusCode = 200, Status = "Valid", DocumentUuid = "UUID-V1", LongId = "LONG-V1" });

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns("valid-tok");
        settings.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(DateTime.UtcNow.AddMinutes(30).ToString("O"));

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<ILhdnApiClient>().Returns(apiClient);

        var service = new EInvoiceAppService(
            new EInvoiceService(apiClient, subRepo, Substitute.For<IRepository<LhdnSuccessLog, Guid>>()),
            null!, null!, null!, null!,
            new TaxpayerValidationService(apiClient, settings),
            subRepo,
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            settings)
        {
            LazyServiceProvider = lazy,
        };

        var dto = await service.RefreshStatusAsync(subId);

        dto.Status.ShouldBe("Valid");
        await apiClient.DidNotReceive().GetAccessTokenAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<LhdnEnvironment>());
        await apiClient.Received(1).GetDocumentStatusAsync("valid-tok", "SUB-VALID-1", LhdnEnvironment.Sandbox);
    }

    [Fact]
    public async Task TaxpayerValidationService_RefreshesExpiredUtcToken_AndRejectsUnrefreshableExpiredToken()
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var settings = Substitute.For<ISettingProvider>();

        settings.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns("expired-tok");
        settings.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(DateTime.UtcNow.AddMinutes(-5).ToString("O"));
        settings.GetOrNullAsync("EInvoice.ClientId").Returns("cid");
        settings.GetOrNullAsync("EInvoice.ClientSecret").Returns("csec");

        apiClient.GetAccessTokenAsync("cid", "csec", LhdnEnvironment.Sandbox).Returns("new-tok");
        apiClient.SearchTaxpayerAsync("new-tok", "BRN", "202001009876", LhdnEnvironment.Sandbox, null)
            .Returns(new LhdnTaxpayerSearchResponse { IsFound = true, StatusCode = 200, Tin = "C7777777770" });

        var svc = new TaxpayerValidationService(apiClient, settings);
        var res = await svc.ValidateTaxpayerAsync("BRN", "202001009876");

        res.IsFound.ShouldBeTrue();
        res.Tin.ShouldBe("C7777777770");
        await apiClient.DidNotReceive().SearchTaxpayerAsync("expired-tok", Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<LhdnEnvironment>(), Arg.Any<string?>());
        await apiClient.Received(1).GetAccessTokenAsync("cid", "csec", LhdnEnvironment.Sandbox);

        // Expired token without credentials must fail cleanly before calling LHDN
        var settingsNoCreds = Substitute.For<ISettingProvider>();
        settingsNoCreds.GetOrNullAsync("EInvoice.Environment").Returns("Sandbox");
        settingsNoCreds.GetOrNullAsync("EInvoice.AccessToken").Returns("expired-tok");
        settingsNoCreds.GetOrNullAsync("EInvoice.TokenExpiresAt").Returns(DateTime.UtcNow.AddMinutes(-5).ToString("O"));
        settingsNoCreds.GetOrNullAsync("EInvoice.ClientId").Returns((string?)null);
        settingsNoCreds.GetOrNullAsync("EInvoice.ClientSecret").Returns((string?)null);

        var svcNoCreds = new TaxpayerValidationService(apiClient, settingsNoCreds);
        await Should.ThrowAsync<UserFriendlyException>(() => svcNoCreds.ValidateTaxpayerAsync("BRN", "202001009876"));
    }

    [Fact]
    public async Task OpportunityAppService_DeleteAsync_RejectsConvertedClosedAndActiveQuotationOpportunities()
    {
        var companyId = Guid.NewGuid();
        var convertedId = Guid.NewGuid();
        var closedId = Guid.NewGuid();
        var quotedId = Guid.NewGuid();
        var openId = Guid.NewGuid();

        var convertedOpp = new Opportunity(convertedId, companyId, "OPP-1", "Won Deal");
        convertedOpp.Convert();
        var closedOpp = new Opportunity(closedId, companyId, "OPP-2", "Closed Deal");
        closedOpp.Close();
        var quotedOpp = new Opportunity(quotedId, companyId, "OPP-3", "Quoted Deal");
        var openOpp = new Opportunity(openId, companyId, "OPP-4", "Open Deal");

        var oppRepo = Substitute.For<IRepository<Opportunity, Guid>>();
        oppRepo.FindAsync(convertedId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(convertedOpp);
        oppRepo.FindAsync(closedId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(closedOpp);
        oppRepo.FindAsync(quotedId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(quotedOpp);
        oppRepo.FindAsync(openId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(openOpp);

        var activeQuote = new Quotation(Guid.NewGuid(), companyId, Guid.NewGuid(), "QTN-1", DateTime.UtcNow)
        {
            OpportunityId = quotedId,
        };
        activeQuote.AddItem(Guid.NewGuid(), "Widget", 1m, 100m, 0m);
        activeQuote.Submit();

        var quoteRepo = Substitute.For<IRepository<Quotation, Guid>>();
        quoteRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Quotation> { activeQuote }.AsQueryable()));

        var service = new OpportunityAppService(
            oppRepo,
            quoteRepo,
            Substitute.For<IRepository<CompetitorDetail, Guid>>(),
            Substitute.For<IRepository<CrmNote, Guid>>())
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        var exConverted = await Should.ThrowAsync<BusinessException>(() => service.DeleteAsync(convertedId));
        exConverted.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        var exClosed = await Should.ThrowAsync<BusinessException>(() => service.DeleteAsync(closedId));
        exClosed.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        var exQuoted = await Should.ThrowAsync<BusinessException>(() => service.DeleteAsync(quotedId));
        exQuoted.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        (exQuoted.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("active quotations");

        // Open opportunity with no active quotations deletes normally
        await service.DeleteAsync(openId);
        await oppRepo.Received(1).DeleteAsync(openId, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BankClearanceAppService_GetEntriesAsync_RejectsGroupAndCrossCompanyBankAccount()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Account(groupAccId, companyA, "1100", "Bank Accounts Group", AccountType.Asset) { IsGroup = true });
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Account(foreignAccId, companyB, "1120", "Company B Bank", AccountType.Asset) { IsGroup = false });

        var service = new BankClearanceAppService(
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntryLine, Guid>>(),
            accountRepo,
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<BankTransaction, Guid>>());

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.GetEntriesAsync(new GetBankClearanceEntriesInput
        {
            CompanyId = companyA,
            BankAccountId = groupAccId,
            FromDate = new DateTime(2026, 6, 1),
            ToDate = new DateTime(2026, 6, 30),
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.GetEntriesAsync(new GetBankClearanceEntriesInput
        {
            CompanyId = companyA,
            BankAccountId = foreignAccId,
            FromDate = new DateTime(2026, 6, 1),
            ToDate = new DateTime(2026, 6, 30),
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
