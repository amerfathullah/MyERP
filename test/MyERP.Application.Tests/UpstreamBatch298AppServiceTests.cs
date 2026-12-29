using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch298AppServiceTests
{
    #region PR #66599 — CurrencyExchangeSettingsAppService.TestConnectionAsync

    [Fact]
    public async Task TestConnectionAsync_UsesDefaultCompanyCurrency_ParsesArrayStringRate_AndRedactsAccessKey()
    {
        var settings = new CurrencyExchangeSettings(
            Guid.NewGuid(),
            serviceProvider: "exchangerate.host",
            apiEndpoint: "https://api.exchangerate.host/v1/{transaction_date}",
            accessKey: "SUPER_SECRET_KEY");
        settings.AddParam(Guid.NewGuid(), "source", "{from_currency}");
        settings.AddParam(Guid.NewGuid(), "currencies", "{to_currency}");
        settings.AddResultKey(Guid.NewGuid(), "quotes");
        settings.AddResultKey(Guid.NewGuid(), "0");
        settings.AddResultKey(Guid.NewGuid(), "rate");

        var settingsRepo = Substitute.For<IRepository<CurrencyExchangeSettings, Guid>>();
        settingsRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { settings }.AsQueryable()));

        var company = new Company(Guid.NewGuid(), "US Corp") { CurrencyCode = "USD" };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { company }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<Company, Guid>>().Returns(companyRepo);

        Uri? capturedUri = null;
        var handler = new CaptureHttpMessageHandler(req =>
        {
            capturedUri = req.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"quotes":[{"rate":"1.0845"}]}""", Encoding.UTF8, "application/json")
            };
        });
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler));

        var appService = new CurrencyExchangeSettingsAppService(settingsRepo, httpFactory)
        {
            LazyServiceProvider = lazyProvider
        };

        var result = await appService.TestConnectionAsync(new TestCurrencyExchangeApiRequestDto
        {
            TransactionDate = new DateTime(2026, 12, 10)
        });

        result.Success.ShouldBeTrue();
        result.ExchangeRate.ShouldBe(1.0845m);
        capturedUri.ShouldNotBeNull();
        // Default company currency is USD -> test pair must be EUR -> USD, with access_key sent to API
        capturedUri!.Query.ShouldContain("source=EUR");
        capturedUri.Query.ShouldContain("currencies=USD");
        capturedUri.Query.ShouldContain("access_key=SUPER_SECRET_KEY");
        // Returned ResolvedUrl must NOT leak the access_key
        (result.ResolvedUrl ?? string.Empty).ShouldNotContain("SUPER_SECRET_KEY");
        (result.ResolvedUrl ?? string.Empty).ShouldNotContain("access_key");
    }

    [Fact]
    public async Task TestConnectionAsync_RejectsBooleanAndNonPositiveRates_AndRedactsUrlOnNetworkError()
    {
        var settings = new CurrencyExchangeSettings(
            Guid.NewGuid(),
            serviceProvider: "exchangerate.host",
            apiEndpoint: "https://api.exchangerate.host/v1/{transaction_date}",
            accessKey: "TOP_SECRET_99");
        settings.AddResultKey(Guid.NewGuid(), "rate");

        var settingsRepo = Substitute.For<IRepository<CurrencyExchangeSettings, Guid>>();
        settingsRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { settings }.AsQueryable()));

        var boolHandler = new CaptureHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"rate":true}""", Encoding.UTF8, "application/json")
        });
        var boolFactory = Substitute.For<IHttpClientFactory>();
        boolFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(boolHandler));

        var boolService = new CurrencyExchangeSettingsAppService(settingsRepo, boolFactory);
        var boolResult = await boolService.TestConnectionAsync(new TestCurrencyExchangeApiRequestDto
        {
            FromCurrency = "USD",
            ToCurrency = "MYR",
            TransactionDate = new DateTime(2026, 12, 10)
        });

        boolResult.Success.ShouldBeFalse();
        (boolResult.ErrorMessage ?? string.Empty).ShouldContain("positive finite number");
        (boolResult.ResolvedUrl ?? string.Empty).ShouldNotContain("TOP_SECRET_99");

        var errorHandler = new CaptureHttpMessageHandler(req =>
            throw new HttpRequestException($"Failed calling {req.RequestUri}"));
        var errorFactory = Substitute.For<IHttpClientFactory>();
        errorFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(errorHandler));

        var errorService = new CurrencyExchangeSettingsAppService(settingsRepo, errorFactory);
        var errorResult = await errorService.TestConnectionAsync(new TestCurrencyExchangeApiRequestDto
        {
            FromCurrency = "USD",
            ToCurrency = "MYR",
            TransactionDate = new DateTime(2026, 12, 10)
        });

        errorResult.Success.ShouldBeFalse();
        (errorResult.ErrorMessage ?? string.Empty).ShouldBe(nameof(HttpRequestException));
        (errorResult.ErrorMessage ?? string.Empty).ShouldNotContain("TOP_SECRET_99");
        (errorResult.ResolvedUrl ?? string.Empty).ShouldNotContain("TOP_SECRET_99");
    }

    #endregion

    #region PRs #69784, #69786, #69783, #69785, #69766, #69782 — Server-Side Report Filter Validations

    [Fact]
    public void ValidateBankReconciliationReportFilters_RejectsMissingCompanyAccountOrDate()
    {
        var companyId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var reportDate = new DateTime(2026, 12, 15);

        Should.Throw<BusinessException>(() => BankReconciliationAppService.ValidateBankReconciliationReportFilters(
            new GetBankReconciliationStatementInput { CompanyId = Guid.Empty, BankAccountId = accountId, ReportDate = reportDate }));

        Should.Throw<BusinessException>(() => BankReconciliationAppService.ValidateBankReconciliationReportFilters(
            new GetBankReconciliationStatementInput { CompanyId = companyId, BankAccountId = Guid.Empty, ReportDate = reportDate }));

        Should.Throw<BusinessException>(() => BankReconciliationAppService.ValidateBankReconciliationReportFilters(
            new GetBankReconciliationStatementInput { CompanyId = companyId, BankAccountId = accountId, ReportDate = default }));

        Should.NotThrow(() => BankReconciliationAppService.ValidateBankReconciliationReportFilters(
            new GetBankReconciliationStatementInput { CompanyId = companyId, BankAccountId = accountId, ReportDate = reportDate }));
    }

    [Fact]
    public void ValidateBankClearanceFilters_RejectsMissingAccountOrInvertedDateRange()
    {
        var accountId = Guid.NewGuid();

        Should.Throw<BusinessException>(() => BankClearanceAppService.ValidateBankClearanceFilters(
            new GetBankClearanceEntriesInput
            {
                BankAccountId = Guid.Empty,
                FromDate = new DateTime(2026, 12, 1),
                ToDate = new DateTime(2026, 12, 31)
            }));

        var rangeEx = Should.Throw<BusinessException>(() => BankClearanceAppService.ValidateBankClearanceFilters(
            new GetBankClearanceEntriesInput
            {
                BankAccountId = accountId,
                FromDate = new DateTime(2026, 12, 31),
                ToDate = new DateTime(2026, 12, 1)
            }));
        rangeEx.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        Should.NotThrow(() => BankClearanceAppService.ValidateBankClearanceFilters(
            new GetBankClearanceEntriesInput
            {
                BankAccountId = accountId,
                FromDate = new DateTime(2026, 12, 1),
                ToDate = new DateTime(2026, 12, 31)
            }));
    }

    [Fact]
    public async Task BilledItemsToBeReceived_RejectsEmptyCompanyId()
    {
        var service = new BilledItemsToBeReceivedAppService(
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseReceipt, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());

        await Should.ThrowAsync<BusinessException>(() => service.GetReportAsync(new GetBilledItemsToBeReceivedInput
        {
            CompanyId = Guid.Empty
        }));
    }

    [Fact]
    public void ValidateAssetReportFilters_RejectsMissingCompanyOrDatesOrInvertedRange()
    {
        var companyId = Guid.NewGuid();
        var from = new DateTime(2026, 1, 1);
        var to = new DateTime(2026, 12, 31);

        Should.Throw<BusinessException>(() => AssetReportingAppService.ValidateAssetReportFilters(Guid.Empty, from, to));
        Should.Throw<BusinessException>(() => AssetReportingAppService.ValidateAssetReportFilters(companyId, default, to));
        Should.Throw<BusinessException>(() => AssetReportingAppService.ValidateAssetReportFilters(companyId, from, default));

        var inverted = Should.Throw<BusinessException>(() => AssetReportingAppService.ValidateAssetReportFilters(companyId, to, from));
        inverted.Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        Should.NotThrow(() => AssetReportingAppService.ValidateAssetReportFilters(companyId, from, to));
    }

    #endregion

    #region PR #64840 — POS Register Subtotal Row CompanyId

    [Fact]
    public async Task PosRegister_SubtotalRowCarriesCompanyId()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var profileId = Guid.NewGuid();

        var invoice = new SalesInvoice(
            Guid.NewGuid(),
            companyId,
            customerId,
            "POS-2026-0001",
            new DateTime(2026, 12, 5))
        {
            IsPos = true,
            PosProfileId = profileId,
            AmountPaid = 150m,
            ExchangeRate = 1m,
            Notes = "Cash"
        };
        invoice.AddItem(Guid.NewGuid(), "Coffee", 1m, 150m, 0m);
        invoice.Submit();
        invoice.Post();

        var invoiceRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        invoiceRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { invoice }.AsQueryable()));

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.GetListAsync(
                Arg.Any<System.Linq.Expressions.Expression<Func<Customer, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Customer> { new Customer(customerId, companyId, "Walk-In Customer") }));

        var profileRepo = Substitute.For<IRepository<PosProfile, Guid>>();
        profileRepo.GetListAsync(
                Arg.Any<System.Linq.Expressions.Expression<Func<PosProfile, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<PosProfile> { new PosProfile(profileId, companyId, "Main Counter", Guid.NewGuid()) }));

        var service = new PosRegisterAppService(invoiceRepo, customerRepo, profileRepo);
        var report = await service.GetReportAsync(new PosRegisterRequestDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 31),
            GroupBy = "POS Profile"
        });

        report.Rows.Count.ShouldBe(2);
        report.Rows[0].IsSubtotal.ShouldBeFalse();
        report.Rows[0].CompanyId.ShouldBe(companyId);
        report.Rows[1].IsSubtotal.ShouldBeTrue();
        report.Rows[1].CompanyId.ShouldBe(companyId);
    }

    #endregion

    private sealed class CaptureHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public CaptureHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_responder(request));
        }
    }
}
