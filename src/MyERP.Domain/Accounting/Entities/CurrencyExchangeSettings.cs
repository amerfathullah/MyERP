using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Accounting.Entities;

/// <summary>
/// Currency Exchange Settings — configuration for live exchange rate API providers.
/// Maps to ERPNext accounts/doctype/currency_exchange_settings.
/// </summary>
public class CurrencyExchangeSettings : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public string ServiceProvider { get; set; } = "frankfurter.dev";
    public string ApiEndpoint { get; set; } = "https://api.frankfurter.dev/v1/{transaction_date}";
    public string? AccessKey { get; set; }
    public string? Url { get; set; }
    public bool UseHttp { get; set; }
    public bool Disabled { get; set; }

    public virtual ICollection<CurrencyExchangeSettingsDetail> ReqParams { get; protected set; } = new Collection<CurrencyExchangeSettingsDetail>();
    public virtual ICollection<CurrencyExchangeSettingsResult> ResultKeys { get; protected set; } = new Collection<CurrencyExchangeSettingsResult>();

    protected CurrencyExchangeSettings() { }

    public CurrencyExchangeSettings(
        Guid id,
        string serviceProvider = "frankfurter.dev",
        string apiEndpoint = "https://api.frankfurter.dev/v1/{transaction_date}",
        string? accessKey = null,
        string? url = null,
        bool useHttp = false,
        bool disabled = false,
        Guid? tenantId = null)
        : base(id)
    {
        ServiceProvider = Check.NotNullOrWhiteSpace(serviceProvider, nameof(serviceProvider), CurrencyExchangeSettingsConsts.MaxServiceProviderLength);
        ApiEndpoint = Check.NotNullOrWhiteSpace(apiEndpoint, nameof(apiEndpoint), CurrencyExchangeSettingsConsts.MaxApiEndpointLength);
        AccessKey = accessKey;
        Url = url;
        UseHttp = useHttp;
        Disabled = disabled;
        TenantId = tenantId;
    }

    public void AddParam(Guid id, string key, string value)
    {
        ReqParams.Add(new CurrencyExchangeSettingsDetail(id, Id, key, value));
    }

    public void AddResultKey(Guid id, string key)
    {
        ResultKeys.Add(new CurrencyExchangeSettingsResult(id, Id, key));
    }

    public void ClearParamsAndResults()
    {
        ReqParams.Clear();
        ResultKeys.Clear();
    }

    /// <summary>
    /// Computes the provider test currency pair from the default company currency per ERPNext PR #66599
    /// (<c>currency_exchange_settings.py: get_test_args</c>): tests against the company's actual default currency
    /// (defaulting to MYR when none is set), using EUR when the default currency is USD and USD otherwise.
    /// </summary>
    public static (string FromCurrency, string ToCurrency) GetTestCurrencyPair(string? defaultCompanyCurrency)
    {
        var toCurrency = string.IsNullOrWhiteSpace(defaultCompanyCurrency)
            ? "MYR"
            : defaultCompanyCurrency.Trim().ToUpperInvariant();
        var fromCurrency = string.Equals(toCurrency, "USD", StringComparison.OrdinalIgnoreCase)
            ? "EUR"
            : "USD";
        return (fromCurrency, toCurrency);
    }

    /// <summary>
    /// Steps one level into a JSON response by result key per ERPNext PR #66599
    /// (<c>currency_exchange_settings.py: get_result_value</c>): supports both object property names
    /// and integer indices into JSON arrays.
    /// </summary>
    public static bool TryGetResultValue(JsonElement element, string key, out JsonElement next)
    {
        next = default;
        if (string.IsNullOrEmpty(key))
            return false;

        if (element.ValueKind == JsonValueKind.Array)
        {
            if (!int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                return false;
            var length = element.GetArrayLength();
            if (index < 0)
                index += length;
            if (index < 0 || index >= length)
                return false;
            next = element[index];
            return true;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            return element.TryGetProperty(key, out next);
        }

        return false;
    }

    /// <summary>
    /// Parses a positive finite exchange rate from a JSON number or numeric string (e.g. "1.4257")
    /// while rejecting booleans, non-finite values, and zero/negative rates per ERPNext PR #66599
    /// (<c>currency_exchange_settings.py: validate_result</c>).
    /// </summary>
    public static bool TryParsePositiveFiniteRate(JsonElement element, out decimal rate)
    {
        rate = 0m;
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return false;

        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetDecimal(out var dec) && dec > 0m)
            {
                rate = dec;
                return true;
            }

            if (element.TryGetDouble(out var dbl) && double.IsFinite(dbl) && dbl > 0d)
            {
                try
                {
                    var converted = Convert.ToDecimal(dbl, CultureInfo.InvariantCulture);
                    if (converted > 0m)
                    {
                        rate = converted;
                        return true;
                    }
                }
                catch (OverflowException)
                {
                    return false;
                }
            }

            return false;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw))
                return false;

            if (decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0m)
            {
                rate = parsed;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns provider authentication query parameters kept out of stored request parameters
    /// (e.g. <c>access_key</c> for <c>exchangerate.host</c>) per ERPNext PR #66599 (<c>get_auth_params</c>).
    /// </summary>
    public IReadOnlyDictionary<string, string> GetAuthParams()
    {
        if (string.Equals(ServiceProvider, "exchangerate.host", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(AccessKey))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["access_key"] = AccessKey.Trim()
            };
        }

        return new Dictionary<string, string>();
    }

    /// <summary>
    /// Removes sensitive API key query parameters (<c>access_key</c>, <c>api_key</c>, <c>apikey</c>, <c>token</c>)
    /// from a resolved provider URL before returning or storing it per ERPNext PR #66599 (<c>remove_access_key</c>).
    /// </summary>
    public static string? RedactAccessKeyFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return url;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Query))
            return url;

        var sensitiveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "access_key", "api_key", "apikey", "token"
        };

        var trimmedQuery = uri.Query.TrimStart('?');
        var keptPairs = trimmedQuery
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part =>
            {
                var eqIdx = part.IndexOf('=');
                var rawKey = eqIdx >= 0 ? part[..eqIdx] : part;
                var decodedKey = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
                return !sensitiveKeys.Contains(decodedKey);
            })
            .ToList();

        var builder = new UriBuilder(uri)
        {
            Query = keptPairs.Count > 0 ? string.Join("&", keptPairs) : string.Empty
        };

        // Omit default port numbers (:80 / :443) added by UriBuilder
        if ((uri.Scheme == Uri.UriSchemeHttp && builder.Port == 80)
            || (uri.Scheme == Uri.UriSchemeHttps && builder.Port == 443))
        {
            builder.Port = -1;
        }

        return builder.Uri.AbsoluteUri;
    }

    /// <summary>
    /// Describes a provider check failure without echoing the request URL (which may contain an access key)
    /// per ERPNext PR #66599 (<c>get_error_reason</c>).
    /// </summary>
    public static string GetSafeErrorReason(Exception error)
    {
        if (error is HttpRequestException httpEx)
        {
            return httpEx.StatusCode.HasValue
                ? $"{(int)httpEx.StatusCode.Value} {httpEx.StatusCode.Value}"
                : nameof(HttpRequestException);
        }

        if (error is TaskCanceledException or OperationCanceledException)
        {
            return error.GetType().Name;
        }

        return error.Message;
    }
}
