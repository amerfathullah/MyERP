using System;
using System.Globalization;
using System.Threading.Tasks;
using MyERP.EInvoice.Services;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Volo.Abp.Application.Services;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;

namespace MyERP.EInvoice;

/// <summary>
/// Manages LHDN MyInvois e-Invoice connection settings and authentication.
/// Handles OAuth2 client credentials flow for obtaining API access tokens.
/// </summary>
[Authorize(MyERPPermissions.EInvoice.Default)]
public class EInvoiceSettingsAppService : ApplicationService, IEInvoiceSettingsAppService
{
    private readonly ISettingProvider _settingProvider;
    private readonly ISettingManager _settingManager;
    private readonly ILhdnApiClient _lhdnApiClient;

    public EInvoiceSettingsAppService(
        ISettingProvider settingProvider,
        ISettingManager settingManager,
        ILhdnApiClient lhdnApiClient)
    {
        _settingProvider = settingProvider;
        _settingManager = settingManager;
        _lhdnApiClient = lhdnApiClient;
    }

    /// <summary>
    /// Get current e-Invoice connection status and configuration.
    /// Does NOT return secrets (client_secret, certificate password).
    /// </summary>
    public async Task<EInvoiceConnectionStatusDto> GetConnectionStatusAsync()
    {
        var clientId = await _settingProvider.GetOrNullAsync("EInvoice.ClientId");
        var environment = await _settingProvider.GetOrNullAsync("EInvoice.Environment") ?? "Sandbox";
        var accessToken = await _settingProvider.GetOrNullAsync("EInvoice.AccessToken");
        var tokenExpiry = await _settingProvider.GetOrNullAsync("EInvoice.TokenExpiresAt");
        var pfxConfigured = await _settingProvider.GetOrNullAsync("EInvoice.CertificatePfxBase64");
        var configuredVersion = await _settingProvider.GetOrNullAsync("EInvoice.DocumentVersion");
        var hasCert = !string.IsNullOrEmpty(pfxConfigured);
        var documentVersion = string.IsNullOrWhiteSpace(configuredVersion)
            ? (hasCert ? "1.1" : "1.0")
            : NormalizeDocumentVersion(configuredVersion);

        var isConnected = !string.IsNullOrEmpty(accessToken);
        DateTime? expiresAt = null;
        if (DateTime.TryParse(tokenExpiry, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
            expiresAt = parsed;

        var isTokenExpired = expiresAt.HasValue && expiresAt.Value < DateTime.UtcNow;

        return new EInvoiceConnectionStatusDto
        {
            IsConfigured = !string.IsNullOrEmpty(clientId),
            IsConnected = isConnected && !isTokenExpired,
            IsTokenExpired = isTokenExpired,
            Environment = environment,
            ClientId = clientId,
            TokenExpiresAt = expiresAt,
            IsCertificateConfigured = hasCert,
            DocumentVersion = documentVersion,
        };
    }

    /// <summary>
    /// Save LHDN API credentials. Does NOT authenticate — call ConnectAsync after saving.
    /// Clears cached bearer token whenever Environment or ClientId changes so stale Sandbox tokens are never sent to Production.
    /// </summary>
    [Authorize(MyERPPermissions.EInvoice.Submit)]
    public async Task SaveCredentialsAsync(SaveEInvoiceCredentialsDto input)
    {
        if (string.IsNullOrWhiteSpace(input.ClientId))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "LHDN Client ID is required.");
        }

        var normalizedEnv = NormalizeEnvironment(input.Environment);
        var trimmedClientId = input.ClientId.Trim();

        var existingClientId = await _settingProvider.GetOrNullAsync("EInvoice.ClientId");
        var existingEnv = await _settingProvider.GetOrNullAsync("EInvoice.Environment");
        var secretUpdated = !string.IsNullOrWhiteSpace(input.ClientSecret);
        var credentialsChanged = !string.Equals(existingClientId?.Trim(), trimmedClientId, StringComparison.Ordinal)
            || !string.Equals(existingEnv?.Trim(), normalizedEnv, StringComparison.OrdinalIgnoreCase)
            || secretUpdated;

        await SetEInvoiceSettingAsync("EInvoice.ClientId", trimmedClientId);
        await SetEInvoiceSettingAsync("EInvoice.Environment", normalizedEnv);

        if (!string.IsNullOrWhiteSpace(input.DocumentVersion))
        {
            var normalizedVersion = NormalizeDocumentVersion(input.DocumentVersion);
            await SetEInvoiceSettingAsync("EInvoice.DocumentVersion", normalizedVersion);
        }

        if (secretUpdated)
        {
            await SetEInvoiceSettingAsync("EInvoice.ClientSecret", input.ClientSecret!.Trim());
        }

        if (credentialsChanged)
        {
            await SetEInvoiceSettingAsync("EInvoice.AccessToken", string.Empty);
            await SetEInvoiceSettingAsync("EInvoice.TokenExpiresAt", string.Empty);
        }

        if (LazyServiceProvider != null)
        {
            Logger.LogInformation("LHDN e-Invoice credentials saved for environment: {Env}", normalizedEnv);
        }
    }

    /// <summary>
    /// Authenticate with LHDN using stored credentials and obtain access token.
    /// Token is stored in settings for use by submission/status/cancel endpoints.
    /// </summary>
    [Authorize(MyERPPermissions.EInvoice.Submit)]
    public async Task<EInvoiceConnectResultDto> ConnectAsync()
    {
        var clientId = await _settingProvider.GetOrNullAsync("EInvoice.ClientId");
        var clientSecret = await _settingProvider.GetOrNullAsync("EInvoice.ClientSecret");
        var envString = await _settingProvider.GetOrNullAsync("EInvoice.Environment");

        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
        {
            return new EInvoiceConnectResultDto
            {
                IsSuccess = false,
                ErrorMessage = "LHDN credentials not configured. Please save Client ID and Secret first.",
            };
        }

        var environment = TaxpayerValidationService.ParseEnvironment(envString);

        try
        {
            var accessToken = await _lhdnApiClient.GetAccessTokenAsync(clientId, clientSecret, environment);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return new EInvoiceConnectResultDto
                {
                    IsSuccess = false,
                    ErrorMessage = "LHDN returned an empty access token. Please verify Client ID, Client Secret, and Environment.",
                };
            }

            // LHDN tokens typically expire in 1 hour
            var expiresAt = DateTime.UtcNow.AddMinutes(55); // 5-minute safety buffer

            await SetEInvoiceSettingAsync("EInvoice.AccessToken", accessToken);
            await SetEInvoiceSettingAsync("EInvoice.TokenExpiresAt", expiresAt.ToString("O"));

            if (LazyServiceProvider != null)
            {
                Logger.LogInformation("LHDN authentication successful. Token expires at {ExpiresAt}", expiresAt);
            }

            return new EInvoiceConnectResultDto
            {
                IsSuccess = true,
                TokenExpiresAt = expiresAt,
            };
        }
        catch (Exception ex)
        {
            if (LazyServiceProvider != null)
            {
                Logger.LogWarning(ex, "LHDN authentication failed");
            }
            return new EInvoiceConnectResultDto
            {
                IsSuccess = false,
                ErrorMessage = $"Authentication failed: {ex.Message}",
            };
        }
    }

    /// <summary>
    /// Upload digital signing certificate (PFX/P12) for XAdES document signing.
    /// </summary>
    [Authorize(MyERPPermissions.EInvoice.Submit)]
    public async Task SaveCertificateAsync(SaveEInvoiceCertificateDto input)
    {
        if (string.IsNullOrWhiteSpace(input.CertificateBase64))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Digital certificate content (Base64 PFX/P12) is required.");
        }

        var trimmedBase64 = input.CertificateBase64.Trim();
        var buffer = new Span<byte>(new byte[trimmedBase64.Length]);
        if (!Convert.TryFromBase64String(trimmedBase64, buffer, out var bytesWritten) || bytesWritten == 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Digital certificate must be valid Base64-encoded PFX/P12 data.");
        }

        await SetEInvoiceSettingAsync("EInvoice.CertificatePfxBase64", trimmedBase64);

        // Always update certificate password (clearing stale password when uploading a passwordless PFX)
        await SetEInvoiceSettingAsync("EInvoice.CertificatePassword", input.CertificatePassword ?? string.Empty);

        if (LazyServiceProvider != null)
        {
            Logger.LogInformation("LHDN digital signing certificate saved");
        }
    }

    private static string NormalizeEnvironment(string? environment)
    {
        if (string.IsNullOrWhiteSpace(environment) || string.Equals(environment.Trim(), "Sandbox", StringComparison.OrdinalIgnoreCase))
        {
            return "Sandbox";
        }

        if (string.Equals(environment.Trim(), "Production", StringComparison.OrdinalIgnoreCase))
        {
            return "Production";
        }

        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("detail", $"Invalid LHDN environment '{environment}'. Must be 'Sandbox' or 'Production'.");
    }

    private static string NormalizeDocumentVersion(string? version)
    {
        var trimmed = version?.Trim();
        if (string.Equals(trimmed, "1.0", StringComparison.Ordinal))
            return "1.0";
        if (string.Equals(trimmed, "1.1", StringComparison.Ordinal))
            return "1.1";

        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("detail", $"Invalid LHDN document version '{version}'. Must be '1.0' (unsigned) or '1.1' (signed XAdES).");
    }

    /// <summary>
    /// Search for taxpayer TIN using ID type and value.
    /// Useful for validating customer/supplier TIN before invoice submission.
    /// Per myinvois search_taxpayer.py: validates inputs, refreshes expired tokens, and retries once on HTTP 401/500.
    /// </summary>
    public async Task<TaxpayerSearchResultDto> SearchTaxpayerAsync(string? idType, string? idValue, string? taxpayerName = null)
    {
        var hasIdPair = !string.IsNullOrWhiteSpace(idType) && !string.IsNullOrWhiteSpace(idValue);
        var hasName = !string.IsNullOrWhiteSpace(taxpayerName);
        if (!hasIdPair && !hasName)
        {
            return new TaxpayerSearchResultDto
            {
                IsSuccess = false,
                IdType = idType,
                IdValue = idValue,
                ErrorMessage = "ID Type and ID Value (or Taxpayer Name) are required to search taxpayer TIN.",
            };
        }

        var normalizedIdType = hasIdPair ? idType!.Trim() : null;
        var normalizedIdValue = hasIdPair ? idValue!.Trim() : null;
        var normalizedName = hasName ? taxpayerName!.Trim() : null;
        var environment = TaxpayerValidationService.ParseEnvironment(await _settingProvider.GetOrNullAsync("EInvoice.Environment"));

        var accessToken = await _settingProvider.GetOrNullAsync("EInvoice.AccessToken");
        var tokenExpiry = await _settingProvider.GetOrNullAsync("EInvoice.TokenExpiresAt");
        var isTokenExpired = DateTime.TryParse(tokenExpiry, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedExpiry)
            && parsedExpiry < DateTime.UtcNow;

        if (string.IsNullOrEmpty(accessToken) || isTokenExpired)
        {
            var refreshed = await TryRefreshAccessTokenAsync(environment);
            if (!string.IsNullOrEmpty(refreshed))
            {
                accessToken = refreshed;
            }
            else if (isTokenExpired)
            {
                accessToken = null;
            }
        }

        if (string.IsNullOrEmpty(accessToken))
        {
            return new TaxpayerSearchResultDto
            {
                IsSuccess = false,
                IdType = normalizedIdType,
                IdValue = normalizedIdValue,
                ErrorMessage = "Not connected to LHDN. Please authenticate first.",
            };
        }

        try
        {
            var response = await _lhdnApiClient.SearchTaxpayerAsync(accessToken, normalizedIdType, normalizedIdValue, environment, normalizedName);

            // Per myinvois search_taxpayer.py lines 60-65 & 138-143: retry once with refreshed token on HTTP 401/500
            if (!response.IsFound && (response.StatusCode == 401 || response.StatusCode == 500))
            {
                var refreshed = await TryRefreshAccessTokenAsync(environment);
                if (!string.IsNullOrEmpty(refreshed))
                {
                    response = await _lhdnApiClient.SearchTaxpayerAsync(refreshed, normalizedIdType, normalizedIdValue, environment, normalizedName);
                }
            }

            return new TaxpayerSearchResultDto
            {
                IsSuccess = response.IsFound,
                Tin = response.Tin,
                Name = response.TaxpayerName,
                IdType = normalizedIdType,
                IdValue = normalizedIdValue,
                ErrorMessage = response.IsFound ? null : $"Status code: {response.StatusCode}. As per LHDN, either type or value or taxpayer data is wrong",
            };
        }
        catch (Exception ex)
        {
            if (LazyServiceProvider != null)
            {
                Logger.LogWarning(ex, "LHDN taxpayer search failed for {IdType}:{IdValue}", normalizedIdType, normalizedIdValue);
            }
            return new TaxpayerSearchResultDto
            {
                IsSuccess = false,
                IdType = normalizedIdType,
                IdValue = normalizedIdValue,
                ErrorMessage = ex.Message,
            };
        }
    }

    private async Task<string?> TryRefreshAccessTokenAsync(LhdnEnvironment environment)
    {
        var clientId = await _settingProvider.GetOrNullAsync("EInvoice.ClientId");
        var clientSecret = await _settingProvider.GetOrNullAsync("EInvoice.ClientSecret");
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            return null;
        }

        try
        {
            var accessToken = await _lhdnApiClient.GetAccessTokenAsync(clientId, clientSecret, environment);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return null;
            }

            var expiresAt = DateTime.UtcNow.AddMinutes(55);
            await SetEInvoiceSettingAsync("EInvoice.AccessToken", accessToken);
            await SetEInvoiceSettingAsync("EInvoice.TokenExpiresAt", expiresAt.ToString("O"));
            return accessToken;
        }
        catch (Exception ex)
        {
            if (LazyServiceProvider != null)
            {
                Logger.LogWarning(ex, "LHDN token refresh failed during taxpayer search");
            }
            return null;
        }
    }

    private Task SetEInvoiceSettingAsync(string name, string value)
    {
        if (LazyServiceProvider != null && CurrentTenant.IsAvailable)
        {
            return _settingManager.SetForCurrentTenantAsync(name, value);
        }
        return _settingManager.SetGlobalAsync(name, value);
    }
}
