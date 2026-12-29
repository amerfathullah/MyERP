using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Volo.Abp.DependencyInjection;

namespace MyERP.EInvoice.Services;

/// <summary>
/// HTTP client implementation for LHDN MyInvois API.
/// Migrated from myinvois taxpayerlogin.py, submit_purchase.py, cancel_doc.py, get_status.py.
/// </summary>
public class LhdnApiClient : ILhdnApiClient, ITransientDependency
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<LhdnApiClient> _logger;

    private readonly LhdnApiOptions _options;

    private const string SandboxPortalBaseUrl = "https://preprod.myinvois.hasil.gov.my";
    private const string ProductionPortalBaseUrl = "https://myinvois.hasil.gov.my";

    public LhdnApiClient(
        IHttpClientFactory httpClientFactory,
        ILogger<LhdnApiClient> logger,
        IOptions<LhdnApiOptions>? options = null)
    {
        _options = options?.Value ?? new LhdnApiOptions();
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private string GetBaseUrl(LhdnEnvironment environment) =>
        (environment == LhdnEnvironment.Production ? _options.ProductionBaseUrl : _options.SandboxBaseUrl).TrimEnd('/');

    /// <summary>
    /// Builds the official LHDN MyInvois QR verification URL when both DocumentUuid and LongId are available.
    /// Mirrors myinvois createxml.py lines 1279-1283.
    /// </summary>
    public static string? BuildQrVerificationUrl(LhdnEnvironment environment, string? documentUuid, string? longId)
    {
        if (string.IsNullOrWhiteSpace(documentUuid) || string.IsNullOrWhiteSpace(longId))
            return null;

        var portalBase = environment == LhdnEnvironment.Production ? ProductionPortalBaseUrl : SandboxPortalBaseUrl;
        return $"{portalBase}/{documentUuid}/share/{longId}";
    }

    public async Task<string> GetAccessTokenAsync(string clientId, string clientSecret, LhdnEnvironment environment)
    {
        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        var url = $"{GetBaseUrl(environment)}/connect/token";

        var content = new FormUrlEncodedContent(new[]
        {
            new System.Collections.Generic.KeyValuePair<string, string>("client_id", clientId),
            new System.Collections.Generic.KeyValuePair<string, string>("client_secret", clientSecret),
            new System.Collections.Generic.KeyValuePair<string, string>("grant_type", "client_credentials"),
            new System.Collections.Generic.KeyValuePair<string, string>("scope", "InvoicingAPI"),
        });

        var response = await client.PostAsync(url, content);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var token = doc.RootElement.TryGetProperty("access_token", out var tokenProp) && tokenProp.ValueKind == JsonValueKind.String
            ? tokenProp.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("LHDN token endpoint response did not include a valid access_token.");
        }

        return token;
    }

    /// <summary>
    /// Builds the LHDN MyInvois <c>/api/v1.0/documentsubmissions</c> JSON envelope wrapping Base64 XML,
    /// lowercase SHA-256 hex digest, and invoice code number per myinvois <c>original.py</c> lines 377-395.
    /// </summary>
    public static string BuildSubmissionPayloadJson(string xmlDocument, string? codeNumber = null)
    {
        var xmlBytes = Encoding.UTF8.GetBytes(xmlDocument ?? string.Empty);
        var sha256Hex = Convert.ToHexString(SHA256.HashData(xmlBytes)).ToLowerInvariant();
        var encodedXml = Convert.ToBase64String(xmlBytes);
        var resolvedCodeNumber = !string.IsNullOrWhiteSpace(codeNumber)
            ? codeNumber.Trim()
            : (TryExtractInvoiceCodeNumber(xmlDocument) ?? sha256Hex[..16]);

        return JsonSerializer.Serialize(new
        {
            documents = new[]
            {
                new
                {
                    format = "XML",
                    documentHash = sha256Hex,
                    codeNumber = resolvedCodeNumber,
                    document = encodedXml
                }
            }
        });
    }

    private static string? TryExtractInvoiceCodeNumber(string? xmlDocument)
    {
        if (string.IsNullOrWhiteSpace(xmlDocument))
        {
            return null;
        }

        try
        {
            var root = XDocument.Parse(xmlDocument).Root;
            var idElem = root?.Elements().FirstOrDefault(e => e.Name.LocalName == "ID");
            var val = idElem?.Value?.Trim();
            return string.IsNullOrWhiteSpace(val) ? null : val;
        }
        catch
        {
            return null;
        }
    }

    public async Task<LhdnSubmissionResponse> SubmitDocumentAsync(string accessToken, string xmlDocument, LhdnEnvironment environment)
    {
        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        var url = $"{GetBaseUrl(environment)}/api/v1.0/documentsubmissions";

        var payloadJson = BuildSubmissionPayloadJson(xmlDocument);
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

        var response = await client.SendAsync(request);
        var rawJson = await response.Content.ReadAsStringAsync();
        var statusCode = (int)response.StatusCode;

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("LHDN submission failed: {StatusCode} {Body}", response.StatusCode, rawJson);
            return new LhdnSubmissionResponse { IsSuccess = false, StatusCode = statusCode, ErrorMessage = rawJson, RawJson = rawJson };
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        string? submissionUid = root.TryGetProperty("submissionUid", out var suidProp) ? suidProp.GetString() : null;
        string? documentUuid = null;
        string? longId = null;

        if (root.TryGetProperty("acceptedDocuments", out var accepted) && accepted.GetArrayLength() > 0)
        {
            var first = accepted[0];
            if (first.TryGetProperty("uuid", out var u))
                documentUuid = u.GetString();
            if (first.TryGetProperty("longId", out var lid))
                longId = lid.GetString();
        }

        // LHDN returns HTTP 202 even when documents are rejected in rejectedDocuments[]
        if (string.IsNullOrWhiteSpace(documentUuid))
        {
            string? rejectionReason = null;
            if (root.TryGetProperty("rejectedDocuments", out var rejected) && rejected.GetArrayLength() > 0)
            {
                var firstRejected = rejected[0];
                if (firstRejected.TryGetProperty("error", out var errProp))
                {
                    var topMessage = errProp.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String
                        ? msgProp.GetString()
                        : null;

                    var detailMessages = new System.Collections.Generic.List<string>();
                    if (errProp.TryGetProperty("details", out var detailsProp) && detailsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var detail in detailsProp.EnumerateArray())
                        {
                            var detailMsg = detail.TryGetProperty("message", out var dMsg) && dMsg.ValueKind == JsonValueKind.String
                                ? dMsg.GetString()
                                : null;
                            if (!string.IsNullOrWhiteSpace(detailMsg))
                            {
                                detailMessages.Add(detailMsg.Trim());
                            }
                        }
                    }

                    if (detailMessages.Count > 0)
                    {
                        var joinedDetails = string.Join("; ", detailMessages);
                        rejectionReason = !string.IsNullOrWhiteSpace(topMessage)
                            ? $"{topMessage.Trim()}: {joinedDetails}"
                            : joinedDetails;
                    }
                    else
                    {
                        rejectionReason = !string.IsNullOrWhiteSpace(topMessage)
                            ? topMessage
                            : errProp.GetRawText();
                    }
                }
                else
                {
                    rejectionReason = firstRejected.GetRawText();
                }
            }

            _logger.LogWarning("LHDN submission returned no accepted document UUID: {Body}", rawJson);
            return new LhdnSubmissionResponse
            {
                IsSuccess = false,
                StatusCode = statusCode,
                SubmissionUid = submissionUid,
                ErrorMessage = rejectionReason ?? "LHDN rejected document (no accepted document UUID).",
                RawJson = rawJson
            };
        }

        return new LhdnSubmissionResponse
        {
            IsSuccess = true,
            StatusCode = statusCode,
            SubmissionUid = submissionUid,
            DocumentUuid = documentUuid,
            LongId = longId,
            QrCodeUrl = BuildQrVerificationUrl(environment, documentUuid, longId),
            RawJson = rawJson
        };
    }

    public async Task<LhdnStatusResponse> GetDocumentStatusAsync(string accessToken, string submissionUid, LhdnEnvironment environment)
    {
        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        var url = $"{GetBaseUrl(environment)}/api/v1.0/documentsubmissions/{submissionUid}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var response = await client.SendAsync(request);
        var rawJson = await response.Content.ReadAsStringAsync();
        var statusCode = (int)response.StatusCode;

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("LHDN status query failed: {StatusCode} {Body}", response.StatusCode, rawJson);
            return new LhdnStatusResponse
            {
                IsSuccess = false,
                StatusCode = statusCode,
                Status = "Unknown",
                ErrorMessage = rawJson,
                RawJson = rawJson
            };
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        var status = "Submitted";
        string? uuid = null;
        string? lid = null;
        string? errorMessage = null;

        if (root.TryGetProperty("documentSummary", out var summary) && summary.GetArrayLength() > 0)
        {
            var first = summary[0];
            if (first.TryGetProperty("status", out var st) && !string.IsNullOrWhiteSpace(st.GetString()))
                status = st.GetString()!;
            if (first.TryGetProperty("uuid", out var u)) uuid = u.GetString();
            if (first.TryGetProperty("longId", out var l)) lid = l.GetString();
            if (first.TryGetProperty("statusReason", out var sr) && sr.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sr.GetString()))
                errorMessage = sr.GetString();
            else if (first.TryGetProperty("documentStatusReason", out var dsr) && dsr.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dsr.GetString()))
                errorMessage = dsr.GetString();
            else if (first.TryGetProperty("cancelReason", out var cr) && cr.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cr.GetString()))
                errorMessage = cr.GetString();
        }
        else if (root.TryGetProperty("overallStatus", out var overall) && !string.IsNullOrWhiteSpace(overall.GetString()))
        {
            // Per myinvois original.py:665-672 — when documentSummary is empty right after submission,
            // fall back to overallStatus if present, otherwise "Submitted" (never "Unknown").
            status = overall.GetString()!;
        }

        // When async validation returns Invalid without a summary reason, fetch /documents/{uuid}/details
        // to surface LHDN validationSteps[].error messages.
        if (string.Equals(status, "Invalid", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(errorMessage)
            && !string.IsNullOrWhiteSpace(uuid))
        {
            errorMessage = await TryFetchInvalidDocumentDetailsReasonAsync(client, accessToken, uuid!, environment);
        }

        return new LhdnStatusResponse
        {
            IsSuccess = true,
            StatusCode = statusCode,
            Status = status,
            DocumentUuid = uuid,
            LongId = lid,
            QrCodeUrl = BuildQrVerificationUrl(environment, uuid, lid),
            ErrorMessage = errorMessage,
            RawJson = rawJson
        };
    }

    private async Task<string?> TryFetchInvalidDocumentDetailsReasonAsync(
        HttpClient client,
        string accessToken,
        string documentUuid,
        LhdnEnvironment environment)
    {
        try
        {
            var detailsUrl = $"{GetBaseUrl(environment)}/api/v1.0/documents/{documentUuid}/details";
            var detailsReq = new HttpRequestMessage(HttpMethod.Get, detailsUrl);
            detailsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var detailsResp = await client.SendAsync(detailsReq);
            if (!detailsResp.IsSuccessStatusCode)
                return null;

            var detailsJson = await detailsResp.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(detailsJson))
                return null;

            using var detailsDoc = JsonDocument.Parse(detailsJson);
            var root = detailsDoc.RootElement;
            if (!root.TryGetProperty("validationResults", out var vr)
                || !vr.TryGetProperty("validationSteps", out var steps)
                || steps.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var messages = new List<string>();
            foreach (var step in steps.EnumerateArray())
            {
                if (!step.TryGetProperty("error", out var err) || err.ValueKind != JsonValueKind.Object)
                    continue;

                if (err.TryGetProperty("innerError", out var inner) && inner.ValueKind == JsonValueKind.Array && inner.GetArrayLength() > 0)
                {
                    foreach (var ie in inner.EnumerateArray())
                    {
                        var msg = ie.TryGetProperty("message", out var im) ? im.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(msg))
                            messages.Add(msg!);
                    }
                }
                else if (err.TryGetProperty("message", out var m) && !string.IsNullOrWhiteSpace(m.GetString()))
                {
                    messages.Add(m.GetString()!);
                }
            }

            return messages.Count > 0 ? string.Join("; ", messages.Distinct()) : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not fetch LHDN validation details for invalid document {Uuid}", documentUuid);
            return null;
        }
    }

    public async Task<LhdnCancelResponse> CancelDocumentAsync(string accessToken, string documentUuid, string reason, LhdnEnvironment environment)
    {
        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        var url = $"{GetBaseUrl(environment)}/api/v1.0/documents/state/{documentUuid}/state";

        // Per myinvois cancel_doc.py:94 — default reason when blank
        var effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Cancelled from ERP system by user" : reason;
        var payload = JsonSerializer.Serialize(new { status = "cancelled", reason = effectiveReason });
        var request = new HttpRequestMessage(HttpMethod.Put, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        var response = await client.SendAsync(request);
        var rawJson = await response.Content.ReadAsStringAsync();

        return new LhdnCancelResponse
        {
            IsSuccess = response.IsSuccessStatusCode,
            StatusCode = (int)response.StatusCode,
            ErrorMessage = response.IsSuccessStatusCode ? null : rawJson,
            RawJson = rawJson
        };
    }

    public async Task<LhdnCancelResponse> RejectDocumentAsync(string accessToken, string documentUuid, string reason, LhdnEnvironment environment)
    {
        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        var url = $"{GetBaseUrl(environment)}/api/v1.0/documents/state/{documentUuid}/state";

        var effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Rejected from ERP system by buyer" : reason.Trim();
        var payload = JsonSerializer.Serialize(new { status = "rejected", reason = effectiveReason });
        var request = new HttpRequestMessage(HttpMethod.Put, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        var response = await client.SendAsync(request);
        var rawJson = await response.Content.ReadAsStringAsync();

        return new LhdnCancelResponse
        {
            IsSuccess = response.IsSuccessStatusCode,
            StatusCode = (int)response.StatusCode,
            ErrorMessage = response.IsSuccessStatusCode ? null : rawJson,
            RawJson = rawJson
        };
    }

    public async Task<LhdnTaxpayerSearchResponse> SearchTaxpayerAsync(
        string accessToken, string? idType, string? idValue, LhdnEnvironment environment, string? taxpayerName = null)
    {
        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        string url;
        if (!string.IsNullOrWhiteSpace(idType) && !string.IsNullOrWhiteSpace(idValue))
        {
            url = $"{GetBaseUrl(environment)}/api/v1.0/taxpayer/search/tin?idType={Uri.EscapeDataString(idType)}&idValue={Uri.EscapeDataString(idValue)}";
        }
        else if (!string.IsNullOrWhiteSpace(taxpayerName))
        {
            url = $"{GetBaseUrl(environment)}/api/v1.0/taxpayer/search/tin?taxpayerName={Uri.EscapeDataString(taxpayerName)}";
        }
        else
        {
            return new LhdnTaxpayerSearchResponse
            {
                IsFound = false,
                StatusCode = 400,
                ErrorMessage = "As per LHDN Regulations, either ID Type and Value or Taxpayer Name must be present."
            };
        }

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            var response = await client.SendAsync(request);
            var rawJson = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                var msg = response.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "Taxpayer not found in LHDN database"
                    : (!string.IsNullOrWhiteSpace(idType)
                        ? $"Status code: {(int)response.StatusCode} As per LHDN, either idType or idValue is wrong"
                        : $"Status code: {(int)response.StatusCode} As per LHDN, either type or value or taxpayer data is wrong");
                _logger.LogWarning("LHDN SearchTaxpayer failed: {StatusCode} {Body}", response.StatusCode, rawJson);
                return new LhdnTaxpayerSearchResponse { IsFound = false, StatusCode = (int)response.StatusCode, RawJson = rawJson, ErrorMessage = msg };
            }

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            // Per Gotcha #3957 / myinvois search_taxpayer.py:78 — data.get("tin") or data.get("data", {}).get("tin")
            string? tinVal = null;
            if (root.TryGetProperty("tin", out var tinProp) && tinProp.ValueKind == JsonValueKind.String)
                tinVal = tinProp.GetString();
            if (string.IsNullOrWhiteSpace(tinVal)
                && root.TryGetProperty("data", out var dataProp)
                && dataProp.ValueKind == JsonValueKind.Object
                && dataProp.TryGetProperty("tin", out var dataTinProp)
                && dataTinProp.ValueKind == JsonValueKind.String)
                tinVal = dataTinProp.GetString();

            string? nameVal = null;
            if (root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                nameVal = nameProp.GetString();
            if (string.IsNullOrWhiteSpace(nameVal)
                && root.TryGetProperty("data", out var dataNameProp)
                && dataNameProp.ValueKind == JsonValueKind.Object
                && dataNameProp.TryGetProperty("name", out var dataNameVal)
                && dataNameVal.ValueKind == JsonValueKind.String)
                nameVal = dataNameVal.GetString();

            if (string.IsNullOrWhiteSpace(tinVal))
            {
                return new LhdnTaxpayerSearchResponse
                {
                    IsFound = false,
                    StatusCode = (int)response.StatusCode,
                    Tin = null,
                    TaxpayerName = nameVal,
                    RawJson = rawJson,
                    ErrorMessage = "TIN not found in API response."
                };
            }

            return new LhdnTaxpayerSearchResponse
            {
                IsFound = true,
                StatusCode = (int)response.StatusCode,
                Tin = tinVal,
                TaxpayerName = nameVal,
                RawJson = rawJson
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LHDN SearchTaxpayer exception");
            return new LhdnTaxpayerSearchResponse
            {
                IsFound = false,
                StatusCode = 500,
                ErrorMessage = $"API request failed: {ex.Message}"
            };
        }
    }

    public async Task<LhdnTinValidationResponse> ValidateTaxpayerTinAsync(
        string accessToken, string tin, string idType, string idValue, LhdnEnvironment environment)
    {
        if (string.IsNullOrWhiteSpace(tin) || string.IsNullOrWhiteSpace(idType) || string.IsNullOrWhiteSpace(idValue))
        {
            return new LhdnTinValidationResponse
            {
                IsValid = false,
                StatusCode = 400,
                Tin = tin,
                IdType = idType,
                IdValue = idValue,
                ErrorMessage = "TIN, ID Type, and ID Value are all required for LHDN TIN validation."
            };
        }

        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        var url = $"{GetBaseUrl(environment)}/api/v1.0/taxpayer/validate/{Uri.EscapeDataString(tin.Trim())}?idType={Uri.EscapeDataString(idType.Trim())}&idValue={Uri.EscapeDataString(idValue.Trim())}";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            var response = await client.SendAsync(request);
            var rawJson = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                return new LhdnTinValidationResponse
                {
                    IsValid = true,
                    StatusCode = (int)response.StatusCode,
                    Tin = tin.Trim(),
                    IdType = idType.Trim(),
                    IdValue = idValue.Trim(),
                    RawJson = rawJson
                };
            }

            var errorMsg = response.StatusCode == System.Net.HttpStatusCode.NotFound
                ? "TIN and ID combination is not valid in LHDN."
                : $"Status code: {(int)response.StatusCode} {(string.IsNullOrWhiteSpace(rawJson) ? "LHDN TIN validation failed." : rawJson.Trim())}";

            return new LhdnTinValidationResponse
            {
                IsValid = false,
                StatusCode = (int)response.StatusCode,
                Tin = tin.Trim(),
                IdType = idType.Trim(),
                IdValue = idValue.Trim(),
                RawJson = rawJson,
                ErrorMessage = errorMsg
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LHDN ValidateTaxpayerTin exception");
            return new LhdnTinValidationResponse
            {
                IsValid = false,
                StatusCode = 500,
                Tin = tin.Trim(),
                IdType = idType.Trim(),
                IdValue = idValue.Trim(),
                ErrorMessage = $"API request failed: {ex.Message}"
            };
        }
    }

    public async Task<LhdnRecentDocumentsResponse> GetRecentDocumentsAsync(
        string accessToken,
        LhdnEnvironment environment,
        int pageNo = 1,
        int pageSize = 20,
        string? direction = null,
        string? status = null)
    {
        var safePageNo = Math.Max(1, pageNo);
        var safePageSize = Math.Clamp(pageSize, 1, 100);
        var queryParts = new List<string>
        {
            $"pageNo={safePageNo}",
            $"pageSize={safePageSize}"
        };
        if (!string.IsNullOrWhiteSpace(direction))
            queryParts.Add($"direction={Uri.EscapeDataString(direction.Trim())}");
        if (!string.IsNullOrWhiteSpace(status))
            queryParts.Add($"status={Uri.EscapeDataString(status.Trim())}");

        var url = $"{GetBaseUrl(environment)}/api/v1.0/documents/recent?{string.Join("&", queryParts)}";
        return await FetchDocumentListAsync(accessToken, url, environment, "GetRecentDocuments");
    }

    public async Task<LhdnRecentDocumentsResponse> SearchDocumentsAsync(
        string accessToken,
        LhdnSearchDocumentsRequest request,
        LhdnEnvironment environment)
    {
        var safePageNo = Math.Max(1, request.PageNo);
        var safePageSize = Math.Clamp(request.PageSize, 1, 100);
        var queryParts = new List<string>
        {
            $"pageNo={safePageNo}",
            $"pageSize={safePageSize}"
        };
        if (!string.IsNullOrWhiteSpace(request.Uuid))
            queryParts.Add($"uuid={Uri.EscapeDataString(request.Uuid.Trim())}");
        if (request.SubmissionDateFrom.HasValue)
            queryParts.Add($"submissionDateFrom={Uri.EscapeDataString(request.SubmissionDateFrom.Value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture))}");
        if (request.SubmissionDateTo.HasValue)
            queryParts.Add($"submissionDateTo={Uri.EscapeDataString(request.SubmissionDateTo.Value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture))}");
        if (request.IssueDateFrom.HasValue)
            queryParts.Add($"issueDateFrom={Uri.EscapeDataString(request.IssueDateFrom.Value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture))}");
        if (request.IssueDateTo.HasValue)
            queryParts.Add($"issueDateTo={Uri.EscapeDataString(request.IssueDateTo.Value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture))}");
        if (!string.IsNullOrWhiteSpace(request.Direction))
            queryParts.Add($"direction={Uri.EscapeDataString(request.Direction.Trim())}");
        if (!string.IsNullOrWhiteSpace(request.Status))
            queryParts.Add($"status={Uri.EscapeDataString(request.Status.Trim())}");
        if (!string.IsNullOrWhiteSpace(request.DocumentType))
            queryParts.Add($"documentType={Uri.EscapeDataString(request.DocumentType.Trim())}");
        if (!string.IsNullOrWhiteSpace(request.ReceiverId))
            queryParts.Add($"receiverId={Uri.EscapeDataString(request.ReceiverId.Trim())}");
        if (!string.IsNullOrWhiteSpace(request.IssuerId))
            queryParts.Add($"issuerId={Uri.EscapeDataString(request.IssuerId.Trim())}");

        var url = $"{GetBaseUrl(environment)}/api/v1.0/documents/search?{string.Join("&", queryParts)}";
        return await FetchDocumentListAsync(accessToken, url, environment, "SearchDocuments");
    }

    private async Task<LhdnRecentDocumentsResponse> FetchDocumentListAsync(
        string accessToken,
        string url,
        LhdnEnvironment environment,
        string operationLabel)
    {
        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            var response = await client.SendAsync(request);
            var rawJson = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                return new LhdnRecentDocumentsResponse
                {
                    IsSuccess = false,
                    StatusCode = (int)response.StatusCode,
                    RawJson = rawJson,
                    ErrorMessage = string.IsNullOrWhiteSpace(rawJson)
                        ? $"LHDN {operationLabel} request failed ({(int)response.StatusCode})."
                        : rawJson.Trim()
                };
            }

            var items = new List<LhdnRecentDocumentItem>();
            var totalCount = 0;

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("metadata", out var meta)
                && meta.ValueKind == JsonValueKind.Object
                && meta.TryGetProperty("totalCount", out var tc)
                && tc.TryGetInt32(out var parsedTotal))
            {
                totalCount = parsedTotal;
            }

            if (root.TryGetProperty("result", out var resultArr) && resultArr.ValueKind == JsonValueKind.Array)
            {
                var shareBase = environment == LhdnEnvironment.Production
                    ? "https://myinvois.hasil.gov.my"
                    : "https://preprod.myinvois.hasil.gov.my";

                foreach (var el in resultArr.EnumerateArray())
                {
                    var uuid = GetJsonString(el, "uuid");
                    var longId = GetJsonString(el, "longId");
                    items.Add(new LhdnRecentDocumentItem
                    {
                        Uuid = uuid,
                        SubmissionUid = GetJsonString(el, "submissionUID") ?? GetJsonString(el, "submissionUid"),
                        LongId = longId,
                        InternalId = GetJsonString(el, "internalId"),
                        TypeName = GetJsonString(el, "typeName"),
                        TypeVersionName = GetJsonString(el, "typeVersionName"),
                        IssuerTin = GetJsonString(el, "issuerTin"),
                        IssuerName = GetJsonString(el, "issuerName"),
                        ReceiverId = GetJsonString(el, "receiverId"),
                        ReceiverName = GetJsonString(el, "receiverName"),
                        DateTimeIssued = GetJsonDateTime(el, "dateTimeIssued"),
                        DateTimeReceived = GetJsonDateTime(el, "dateTimeReceived"),
                        DateTimeValidated = GetJsonDateTime(el, "dateTimeValidated"),
                        TotalExcludingTax = GetJsonDecimal(el, "totalExcludingTax"),
                        TotalDiscount = GetJsonDecimal(el, "totalDiscount"),
                        TotalNetAmount = GetJsonDecimal(el, "totalNetAmount"),
                        TotalPayableAmount = GetJsonDecimal(el, "totalPayableAmount") ?? GetJsonDecimal(el, "total"),
                        Status = GetJsonString(el, "status"),
                        Direction = GetJsonString(el, "direction"),
                        DocumentStatusReason = GetJsonString(el, "documentStatusReason"),
                        QrCodeUrl = !string.IsNullOrWhiteSpace(uuid) && !string.IsNullOrWhiteSpace(longId)
                            ? $"{shareBase}/{uuid}/share/{longId}"
                            : null
                    });
                }
            }

            if (totalCount == 0) totalCount = items.Count;

            return new LhdnRecentDocumentsResponse
            {
                IsSuccess = true,
                StatusCode = (int)response.StatusCode,
                TotalCount = totalCount,
                Documents = items,
                RawJson = rawJson
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LHDN {Operation} exception", operationLabel);
            return new LhdnRecentDocumentsResponse
            {
                IsSuccess = false,
                StatusCode = 500,
                ErrorMessage = $"API request failed: {ex.Message}"
            };
        }
    }

    private static string? GetJsonString(JsonElement el, string propName) =>
        el.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static DateTime? GetJsonDateTime(JsonElement el, string propName) =>
        el.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.String && DateTime.TryParse(p.GetString(), out var dt) ? dt : null;

    private static decimal? GetJsonDecimal(JsonElement el, string propName) =>
        el.TryGetProperty(propName, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDecimal(out var d) ? d : null;

    public async Task<LhdnDocumentRawResponse> GetDocumentRawAsync(
        string accessToken, string documentUuid, LhdnEnvironment environment)
    {
        if (string.IsNullOrWhiteSpace(documentUuid))
        {
            return new LhdnDocumentRawResponse
            {
                IsSuccess = false,
                StatusCode = 400,
                ErrorMessage = "Document UUID is required."
            };
        }

        var url = $"{GetBaseUrl(environment)}/api/v1.0/documents/{Uri.EscapeDataString(documentUuid.Trim())}/raw";
        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            var response = await client.SendAsync(request);
            var rawJson = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                return new LhdnDocumentRawResponse
                {
                    IsSuccess = false,
                    StatusCode = (int)response.StatusCode,
                    Uuid = documentUuid.Trim(),
                    RawJson = rawJson,
                    ErrorMessage = string.IsNullOrWhiteSpace(rawJson)
                        ? $"LHDN raw document fetch failed ({(int)response.StatusCode})."
                        : rawJson.Trim()
                };
            }

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            return new LhdnDocumentRawResponse
            {
                IsSuccess = true,
                StatusCode = (int)response.StatusCode,
                Uuid = GetJsonString(root, "uuid") ?? documentUuid.Trim(),
                InternalId = GetJsonString(root, "internalId"),
                Status = GetJsonString(root, "status"),
                Document = GetJsonString(root, "document"),
                RawJson = rawJson
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LHDN GetDocumentRaw exception for {Uuid}", documentUuid);
            return new LhdnDocumentRawResponse
            {
                IsSuccess = false,
                StatusCode = 500,
                Uuid = documentUuid.Trim(),
                ErrorMessage = $"API request failed: {ex.Message}"
            };
        }
    }

    public async Task<LhdnDocumentDetailsResponse> GetDocumentDetailsAsync(
        string accessToken,
        string documentUuid,
        LhdnEnvironment environment)
    {
        if (string.IsNullOrWhiteSpace(documentUuid))
        {
            return new LhdnDocumentDetailsResponse
            {
                IsSuccess = false,
                StatusCode = 400,
                ErrorMessage = "Document UUID is required."
            };
        }

        var url = $"{GetBaseUrl(environment)}/api/v1.0/documents/{Uri.EscapeDataString(documentUuid.Trim())}/details";
        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            var response = await client.SendAsync(request);
            var rawJson = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                return new LhdnDocumentDetailsResponse
                {
                    IsSuccess = false,
                    StatusCode = (int)response.StatusCode,
                    RawJson = rawJson,
                    ErrorMessage = string.IsNullOrWhiteSpace(rawJson)
                        ? $"LHDN document details request failed ({(int)response.StatusCode})."
                        : rawJson.Trim()
                };
            }

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var uuid = GetJsonString(root, "uuid") ?? documentUuid.Trim();
            var longId = GetJsonString(root, "longId");
            var steps = new List<LhdnValidationStepItem>();

            if (root.TryGetProperty("validationResults", out var vr)
                && vr.ValueKind == JsonValueKind.Object
                && vr.TryGetProperty("validationSteps", out var stepsArr)
                && stepsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in stepsArr.EnumerateArray())
                {
                    string? errMsg = null;
                    if (step.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                    {
                        var msgs = new List<string>();
                        if (err.TryGetProperty("innerError", out var inner) && inner.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var ie in inner.EnumerateArray())
                            {
                                var im = GetJsonString(ie, "message");
                                if (!string.IsNullOrWhiteSpace(im)) msgs.Add(im!);
                            }
                        }
                        if (msgs.Count == 0)
                        {
                            var m = GetJsonString(err, "message");
                            if (!string.IsNullOrWhiteSpace(m)) msgs.Add(m!);
                        }
                        if (msgs.Count > 0) errMsg = string.Join("; ", msgs.Distinct());
                    }

                    steps.Add(new LhdnValidationStepItem
                    {
                        Name = GetJsonString(step, "name"),
                        Status = GetJsonString(step, "status"),
                        ErrorMessage = errMsg,
                    });
                }
            }

            return new LhdnDocumentDetailsResponse
            {
                IsSuccess = true,
                StatusCode = (int)response.StatusCode,
                Uuid = uuid,
                SubmissionUid = GetJsonString(root, "submissionUID") ?? GetJsonString(root, "submissionUid"),
                LongId = longId,
                InternalId = GetJsonString(root, "internalId"),
                Status = GetJsonString(root, "status"),
                DocumentStatusReason = GetJsonString(root, "documentStatusReason"),
                DateTimeIssued = GetJsonDateTime(root, "dateTimeIssued"),
                DateTimeValidated = GetJsonDateTime(root, "dateTimeValidated"),
                QrCodeUrl = BuildQrVerificationUrl(environment, uuid, longId),
                ValidationSteps = steps,
                RawJson = rawJson,
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LHDN GetDocumentDetails exception for {Uuid}", documentUuid);
            return new LhdnDocumentDetailsResponse
            {
                IsSuccess = false,
                StatusCode = 500,
                ErrorMessage = $"API request failed: {ex.Message}"
            };
        }
    }

    public async Task<LhdnNotificationsResponse> GetNotificationsAsync(
        string accessToken,
        LhdnNotificationsRequest request,
        LhdnEnvironment environment)
    {
        var req = request ?? new LhdnNotificationsRequest();
        var pageNo = Math.Max(1, req.PageNo);
        var pageSize = Math.Clamp(req.PageSize, 1, 100);
        var queryParts = new List<string> { $"pageNo={pageNo}", $"pageSize={pageSize}" };

        if (req.DateFrom.HasValue)
            queryParts.Add($"dateFrom={Uri.EscapeDataString(req.DateFrom.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture))}");
        if (req.DateTo.HasValue)
            queryParts.Add($"dateTo={Uri.EscapeDataString(req.DateTo.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture))}");
        if (!string.IsNullOrWhiteSpace(req.Type))
            queryParts.Add($"type={Uri.EscapeDataString(req.Type.Trim())}");
        if (!string.IsNullOrWhiteSpace(req.Language))
            queryParts.Add($"language={Uri.EscapeDataString(req.Language.Trim())}");
        if (!string.IsNullOrWhiteSpace(req.Status))
            queryParts.Add($"status={Uri.EscapeDataString(req.Status.Trim())}");
        if (!string.IsNullOrWhiteSpace(req.Channel))
            queryParts.Add($"channel={Uri.EscapeDataString(req.Channel.Trim())}");

        var url = $"{GetBaseUrl(environment)}/api/v1.0/notifications/get?{string.Join("&", queryParts)}";
        var client = _httpClientFactory.CreateClient(LhdnApiOptions.HttpClientName);
        var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            var response = await client.SendAsync(httpRequest);
            var rawJson = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                return new LhdnNotificationsResponse
                {
                    IsSuccess = false,
                    StatusCode = (int)response.StatusCode,
                    RawJson = rawJson,
                    ErrorMessage = string.IsNullOrWhiteSpace(rawJson)
                        ? $"LHDN notifications request failed ({(int)response.StatusCode})."
                        : rawJson.Trim()
                };
            }

            var items = new List<LhdnNotificationItem>();
            var hasNext = false;

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("metadata", out var meta)
                && meta.ValueKind == JsonValueKind.Object
                && meta.TryGetProperty("hasNext", out var hn)
                && (hn.ValueKind == JsonValueKind.True || hn.ValueKind == JsonValueKind.False))
            {
                hasNext = hn.GetBoolean();
            }

            if (root.TryGetProperty("result", out var resultArr) && resultArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in resultArr.EnumerateArray())
                {
                    string? typeId = null;
                    if (el.TryGetProperty("typeId", out var tid))
                    {
                        typeId = tid.ValueKind == JsonValueKind.Number
                            ? tid.GetRawText()
                            : (tid.ValueKind == JsonValueKind.String ? tid.GetString() : null);
                    }

                    items.Add(new LhdnNotificationItem
                    {
                        NotificationId = GetJsonString(el, "notificationId"),
                        ReceiverName = GetJsonString(el, "receiverName"),
                        NotificationDeliveryId = GetJsonString(el, "notificationDeliveryId"),
                        CreationDateTime = GetJsonDateTime(el, "creationDateTime"),
                        ReceivedDateTime = GetJsonDateTime(el, "receivedDateTime"),
                        DeliveredDateTime = GetJsonDateTime(el, "deliveredDateTime"),
                        NotificationSubject = GetJsonString(el, "notificationSubject"),
                        TypeId = typeId,
                        TypeName = GetJsonString(el, "typeName"),
                        FinalMessage = GetJsonString(el, "finalMessage"),
                        Address = GetJsonString(el, "address"),
                        Language = GetJsonString(el, "language"),
                        Status = GetJsonString(el, "status"),
                    });
                }
            }

            return new LhdnNotificationsResponse
            {
                IsSuccess = true,
                StatusCode = (int)response.StatusCode,
                HasNext = hasNext,
                Notifications = items,
                RawJson = rawJson,
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LHDN GetNotifications exception");
            return new LhdnNotificationsResponse
            {
                IsSuccess = false,
                StatusCode = 500,
                ErrorMessage = $"API request failed: {ex.Message}"
            };
        }
    }
}
