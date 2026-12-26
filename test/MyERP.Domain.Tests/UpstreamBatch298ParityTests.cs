using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using NSubstitute;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch298ParityTests
{
    #region PR #66599 — Currency Exchange Settings default company currency pair, array/string parsing, & access key redaction

    [Theory]
    [InlineData(null, "USD", "MYR")]
    [InlineData("", "USD", "MYR")]
    [InlineData("MYR", "USD", "MYR")]
    [InlineData("eur", "USD", "EUR")]
    [InlineData("USD", "EUR", "USD")]
    [InlineData(" usd ", "EUR", "USD")]
    public void GetTestCurrencyPair_UsesDefaultCompanyCurrency_AndSwitchesFromToEurForUsd(
        string? defaultCompanyCurrency,
        string expectedFrom,
        string expectedTo)
    {
        var (from, to) = CurrencyExchangeSettings.GetTestCurrencyPair(defaultCompanyCurrency);

        from.ShouldBe(expectedFrom);
        to.ShouldBe(expectedTo);
    }

    [Fact]
    public void TryGetResultValue_SupportsNestedObjectKeysAndArrayIndices()
    {
        using var doc = JsonDocument.Parse("""{"rates":[{"code":"MYR","value":"4.425"},{"code":"EUR","value":0.91}]}""");

        CurrencyExchangeSettings.TryGetResultValue(doc.RootElement, "rates", out var ratesEl).ShouldBeTrue();
        CurrencyExchangeSettings.TryGetResultValue(ratesEl, "0", out var firstEl).ShouldBeTrue();
        CurrencyExchangeSettings.TryGetResultValue(firstEl, "value", out var valueEl).ShouldBeTrue();
        CurrencyExchangeSettings.TryParsePositiveFiniteRate(valueEl, out var rate).ShouldBeTrue();
        rate.ShouldBe(4.425m);

        // Negative Python-style array index picks last item
        CurrencyExchangeSettings.TryGetResultValue(ratesEl, "-1", out var lastEl).ShouldBeTrue();
        CurrencyExchangeSettings.TryGetResultValue(lastEl, "value", out var lastVal).ShouldBeTrue();
        CurrencyExchangeSettings.TryParsePositiveFiniteRate(lastVal, out var lastRate).ShouldBeTrue();
        lastRate.ShouldBe(0.91m);

        // Out-of-bounds and non-numeric keys on array fail cleanly
        CurrencyExchangeSettings.TryGetResultValue(ratesEl, "5", out _).ShouldBeFalse();
        CurrencyExchangeSettings.TryGetResultValue(ratesEl, "bad", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("4.42", true, 4.42)]
    [InlineData("\"1.4257\"", true, 1.4257)]
    [InlineData("true", false, 0)]
    [InlineData("false", false, 0)]
    [InlineData("0", false, 0)]
    [InlineData("-2.5", false, 0)]
    [InlineData("\"0\"", false, 0)]
    [InlineData("\"-1.2\"", false, 0)]
    [InlineData("\"not-a-number\"", false, 0)]
    [InlineData("null", false, 0)]
    public void TryParsePositiveFiniteRate_AcceptsPositiveNumbersAndNumericStrings_RejectsBooleansAndNonPositive(
        string jsonLiteral,
        bool expectedValid,
        decimal expectedRate)
    {
        using var doc = JsonDocument.Parse(jsonLiteral);

        var ok = CurrencyExchangeSettings.TryParsePositiveFiniteRate(doc.RootElement, out var rate);

        ok.ShouldBe(expectedValid);
        rate.ShouldBe(expectedRate);
    }

    [Fact]
    public void RedactAccessKeyFromUrl_And_GetSafeErrorReason_DoNotLeakCredentials()
    {
        var rawUrl = "https://api.exchangerate.host/live?base=USD&access_key=SECRET_KEY_123&symbols=MYR&token=TOK999";
        var redacted = CurrencyExchangeSettings.RedactAccessKeyFromUrl(rawUrl) ?? string.Empty;

        redacted.ShouldContain("base=USD");
        redacted.ShouldContain("symbols=MYR");
        redacted.ShouldNotContain("SECRET_KEY_123");
        redacted.ShouldNotContain("access_key");
        redacted.ShouldNotContain("TOK999");

        var settings = new CurrencyExchangeSettings(
            Guid.NewGuid(),
            serviceProvider: "exchangerate.host",
            apiEndpoint: "https://api.exchangerate.host/live",
            accessKey: "SECRET_KEY_123");
        var authParams = settings.GetAuthParams();
        authParams.ShouldContainKeyAndValue("access_key", "SECRET_KEY_123");

        var httpWithStatus = new HttpRequestException(
            $"Request to {rawUrl} failed",
            inner: null,
            statusCode: HttpStatusCode.Unauthorized);
        var reasonWithStatus = CurrencyExchangeSettings.GetSafeErrorReason(httpWithStatus);
        reasonWithStatus.ShouldBe("401 Unauthorized");
        reasonWithStatus.ShouldNotContain("SECRET_KEY_123");

        var httpWithoutStatus = new HttpRequestException($"Connection refused for {rawUrl}");
        var reasonWithoutStatus = CurrencyExchangeSettings.GetSafeErrorReason(httpWithoutStatus);
        reasonWithoutStatus.ShouldBe(nameof(HttpRequestException));
        reasonWithoutStatus.ShouldNotContain("SECRET_KEY_123");
    }

    [Fact]
    public async Task FrankfurterExchangeProvider_ParsesNumericStringRate_AndRejectsBooleanRate()
    {
        var stringHandler = new StubHttpMessageHandler("""{"rate":"4.4257"}""");
        var stringFactory = Substitute.For<IHttpClientFactory>();
        stringFactory.CreateClient("CurrencyExchange").Returns(new HttpClient(stringHandler));

        var provider = new FrankfurterExchangeProvider(stringFactory, NullLogger<FrankfurterExchangeProvider>.Instance);
        var rate = await provider.FetchRateAsync("USD", "MYR", new DateTime(2026, 12, 1));
        rate.ShouldBe(4.4257m);

        var boolHandler = new StubHttpMessageHandler("""{"rate":true}""");
        var boolFactory = Substitute.For<IHttpClientFactory>();
        boolFactory.CreateClient("CurrencyExchange").Returns(new HttpClient(boolHandler));

        var boolProvider = new FrankfurterExchangeProvider(boolFactory, NullLogger<FrankfurterExchangeProvider>.Instance);
        var boolRate = await boolProvider.FetchRateAsync("USD", "MYR", new DateTime(2026, 12, 1));
        boolRate.ShouldBeNull();
    }

    #endregion

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly string _body;
        private readonly HttpStatusCode _status;

        public StubHttpMessageHandler(string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            _body = body;
            _status = status;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
        }
    }
}
