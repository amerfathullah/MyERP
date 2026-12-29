using System;
using System.Globalization;
using System.Threading.Tasks;
using Volo.Abp.DependencyInjection;
using Volo.Abp.MultiTenancy;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;

namespace MyERP.EInvoice.Services;

/// <summary>
/// Validates Taxpayer Information (TIN/BRN) using the LHDN MyInvois API.
/// Migrated from myinvois search_taxpayer.py.
/// </summary>
public class TaxpayerValidationService : ITransientDependency
{
    private readonly ILhdnApiClient _lhdnApiClient;
    private readonly ISettingProvider _settingProvider;
    private readonly ISettingManager? _settingManager;
    private readonly ICurrentTenant? _currentTenant;

    public TaxpayerValidationService(ILhdnApiClient lhdnApiClient, ISettingProvider settingProvider)
        : this(lhdnApiClient, settingProvider, null, null)
    {
    }

    public TaxpayerValidationService(
        ILhdnApiClient lhdnApiClient,
        ISettingProvider settingProvider,
        ISettingManager? settingManager)
        : this(lhdnApiClient, settingProvider, settingManager, null)
    {
    }

    public TaxpayerValidationService(
        ILhdnApiClient lhdnApiClient,
        ISettingProvider settingProvider,
        ISettingManager? settingManager,
        ICurrentTenant? currentTenant)
    {
        _lhdnApiClient = lhdnApiClient;
        _settingProvider = settingProvider;
        _settingManager = settingManager;
        _currentTenant = currentTenant;
    }

    /// <summary>
    /// Validates a taxpayer's TIN against the LHDN database.
    /// Uses ID Type (e.g. BRN, NRIC, PASSPORT, ARMY) and ID Value, or Taxpayer Name.
    /// Per MyInvois search_taxpayer.py: requires either (idType + idValue) or taxpayerName before calling LHDN.
    /// </summary>
    public async Task<LhdnTaxpayerSearchResponse> ValidateTaxpayerAsync(string? idType, string? idValue, string? taxpayerName = null)
    {
        ValidateTaxpayerSearchInputs(idType, idValue, taxpayerName);

        var (environment, accessToken) = await ResolveEnvironmentAndTokenAsync();

        var result = await _lhdnApiClient.SearchTaxpayerAsync(accessToken, idType, idValue, environment, taxpayerName);

        // Per MyInvois search_taxpayer.py: retry once after refreshing bearer token on 401 or 500
        if (!result.IsFound && result.StatusCode is 401 or 500)
        {
            var refreshedToken = await TryRefreshAccessTokenAsync(environment);
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                result = await _lhdnApiClient.SearchTaxpayerAsync(refreshedToken, idType, idValue, environment, taxpayerName);
            }
        }

        if (!result.IsFound && (!string.IsNullOrEmpty(result.ErrorMessage) || result.StatusCode >= 400))
        {
            var hasStatusPrefix = !string.IsNullOrWhiteSpace(result.ErrorMessage)
                && result.ErrorMessage.TrimStart().StartsWith("Status code:", StringComparison.OrdinalIgnoreCase);

            var formatted = result.StatusCode >= 400 && !hasStatusPrefix
                ? FormatTaxpayerSearchFailureMessage(result.StatusCode, result.ErrorMessage)
                : $"API request failed: {result.ErrorMessage}";

            throw new Volo.Abp.UserFriendlyException(formatted);
        }

        return result;
    }

    /// <summary>
    /// Verifies an existing TIN + ID Type/Value pair via LHDN <c>GET /api/v1.0/taxpayer/validate/{tin}</c>.
    /// Retries once with a refreshed token on 401/500 and returns a non-throwing result for 200 (valid) / 404 (invalid).
    /// </summary>
    public async Task<LhdnTinValidationResponse> ValidateTaxpayerTinAsync(string tin, string idType, string idValue)
    {
        if (string.IsNullOrWhiteSpace(tin) || string.IsNullOrWhiteSpace(idType) || string.IsNullOrWhiteSpace(idValue))
        {
            throw new Volo.Abp.UserFriendlyException("TIN, ID Type, and ID Value are all required for LHDN TIN validation.");
        }

        var (environment, accessToken) = await ResolveEnvironmentAndTokenAsync();

        var result = await _lhdnApiClient.ValidateTaxpayerTinAsync(accessToken, tin, idType, idValue, environment);

        if (!result.IsValid && result.StatusCode is 401 or 500)
        {
            var refreshedToken = await TryRefreshAccessTokenAsync(environment);
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                result = await _lhdnApiClient.ValidateTaxpayerTinAsync(refreshedToken, tin, idType, idValue, environment);
            }
        }

        return result;
    }

    private async Task<(LhdnEnvironment Environment, string AccessToken)> ResolveEnvironmentAndTokenAsync()
    {
        var environment = ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));
        var accessToken = await _settingProvider.GetOrNullAsync("EInvoice.AccessToken");
        var tokenExpiry = await _settingProvider.GetOrNullAsync("EInvoice.TokenExpiresAt");
        var isTokenExpired = DateTime.TryParse(
            tokenExpiry,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsedExpiry) && parsedExpiry < DateTime.UtcNow;

        if (string.IsNullOrWhiteSpace(accessToken) || isTokenExpired)
        {
            var refreshed = await TryRefreshAccessTokenAsync(environment);
            if (!string.IsNullOrWhiteSpace(refreshed))
            {
                accessToken = refreshed;
            }
            else if (isTokenExpired)
            {
                accessToken = null;
            }
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new Volo.Abp.UserFriendlyException("Cannot validate taxpayer. E-Invoice API is not connected or token is missing.");
        }

        return (environment, accessToken);
    }

    private async Task<string?> TryRefreshAccessTokenAsync(LhdnEnvironment environment)
    {
        var clientId = await _settingProvider.GetOrNullAsync("EInvoice.ClientId");
        var clientSecret = await _settingProvider.GetOrNullAsync("EInvoice.ClientSecret");
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            return null;
        }

        var token = await _lhdnApiClient.GetAccessTokenAsync(clientId, clientSecret, environment);
        if (!string.IsNullOrWhiteSpace(token) && _settingManager != null)
        {
            var expiry = DateTime.UtcNow.AddMinutes(55).ToString("O");
            if (_currentTenant != null && _currentTenant.IsAvailable)
            {
                await _settingManager.SetForCurrentTenantAsync("EInvoice.AccessToken", token);
                await _settingManager.SetForCurrentTenantAsync("EInvoice.TokenExpiresAt", expiry);
            }
            else
            {
                await _settingManager.SetGlobalAsync("EInvoice.AccessToken", token);
                await _settingManager.SetGlobalAsync("EInvoice.TokenExpiresAt", expiry);
            }
        }

        return token;
    }

    public static LhdnEnvironment ParseEnvironment(string? envString) =>
        Enum.TryParse<LhdnEnvironment>(envString, ignoreCase: true, out var parsed)
            ? parsed
            : LhdnEnvironment.Sandbox;

    /// <summary>
    /// Formats LHDN taxpayer search failure message for customer/supplier TIN validation
    /// per MyInvois commit 7552df2 (<c>search_taxpayer.py: search_purchase_tin</c>).
    /// </summary>
    public static string FormatTaxpayerSearchFailureMessage(int statusCode, string? responseText)
    {
        var msg = !string.IsNullOrWhiteSpace(responseText)
            ? $"Status code: {statusCode} {responseText.Trim()}"
            : $"Status code: {statusCode} As per LHDN,either type or value or taxpayer data is wrong";
        return $"API request failed: {msg}";
    }

    /// <summary>
    /// Enforces MyInvois <c>search_taxpayer.py</c> input precondition before issuing LHDN API calls:
    /// either both <paramref name="idType"/> and <paramref name="idValue"/>, or <paramref name="taxpayerName"/>
    /// must be non-blank.
    /// </summary>
    public static void ValidateTaxpayerSearchInputs(string? idType, string? idValue, string? taxpayerName)
    {
        var hasIdPair = !string.IsNullOrWhiteSpace(idType) && !string.IsNullOrWhiteSpace(idValue);
        var hasName = !string.IsNullOrWhiteSpace(taxpayerName);
        if (!hasIdPair && !hasName)
        {
            throw new Volo.Abp.UserFriendlyException(
                "As per LHDN Regulations, Either ID Type and Value or Taxpayer Name must be present.");
        }
    }
}
