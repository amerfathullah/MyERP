using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyERP.EInvoice.Services;

/// <summary>
/// Interface for LHDN MyInvois API communication.
/// Migrated from myinvois taxpayerlogin.py / submit_purchase.py.
/// Isolated behind interface for testability and environment switching (Sandbox/Production).
/// </summary>
public interface ILhdnApiClient
{
    /// <summary>Get OAuth2 access token from LHDN using client credentials.</summary>
    Task<string> GetAccessTokenAsync(string clientId, string clientSecret, LhdnEnvironment environment);

    /// <summary>Submit a UBL 2.1 XML document to LHDN.</summary>
    Task<LhdnSubmissionResponse> SubmitDocumentAsync(string accessToken, string xmlDocument, LhdnEnvironment environment);

    /// <summary>Get the status of a previously submitted document.</summary>
    Task<LhdnStatusResponse> GetDocumentStatusAsync(string accessToken, string submissionUid, LhdnEnvironment environment);

    /// <summary>Cancel a submitted document within 72-hour window.</summary>
    Task<LhdnCancelResponse> CancelDocumentAsync(string accessToken, string documentUuid, string reason, LhdnEnvironment environment);

    /// <summary>Reject a received supplier document within 72-hour window (buyer-side rejection).</summary>
    Task<LhdnCancelResponse> RejectDocumentAsync(string accessToken, string documentUuid, string reason, LhdnEnvironment environment);

    /// <summary>Search for taxpayer TIN by ID type and value, or by taxpayer name.</summary>
    Task<LhdnTaxpayerSearchResponse> SearchTaxpayerAsync(string accessToken, string? idType, string? idValue, LhdnEnvironment environment, string? taxpayerName = null);

    /// <summary>Validate an existing taxpayer TIN + ID type/value pair against LHDN.</summary>
    Task<LhdnTinValidationResponse> ValidateTaxpayerTinAsync(string accessToken, string tin, string idType, string idValue, LhdnEnvironment environment);

    /// <summary>Retrieve recent sent and received documents from LHDN MyInvois portal.</summary>
    Task<LhdnRecentDocumentsResponse> GetRecentDocumentsAsync(
        string accessToken,
        LhdnEnvironment environment,
        int pageNo = 1,
        int pageSize = 20,
        string? direction = null,
        string? status = null);

    /// <summary>Search historical sent/received documents on LHDN MyInvois portal by date range, type, status, or UUID.</summary>
    Task<LhdnRecentDocumentsResponse> SearchDocumentsAsync(
        string accessToken,
        LhdnSearchDocumentsRequest request,
        LhdnEnvironment environment);

    /// <summary>Fetch the raw LHDN-validated document (UBL XML/JSON) by UUID.</summary>
    Task<LhdnDocumentRawResponse> GetDocumentRawAsync(string accessToken, string documentUuid, LhdnEnvironment environment);

    /// <summary>Fetch LHDN document metadata and per-step validation results by UUID.</summary>
    Task<LhdnDocumentDetailsResponse> GetDocumentDetailsAsync(string accessToken, string documentUuid, LhdnEnvironment environment);

    /// <summary>Fetch LHDN taxpayer notifications (validation, cancellation, rejection, received document alerts).</summary>
    Task<LhdnNotificationsResponse> GetNotificationsAsync(
        string accessToken,
        LhdnNotificationsRequest request,
        LhdnEnvironment environment);
}

public class LhdnSubmissionResponse
{
    public bool IsSuccess { get; set; }
    public int StatusCode { get; set; }
    public string? SubmissionUid { get; set; }
    public string? DocumentUuid { get; set; }
    public string? LongId { get; set; }
    public string? QrCodeUrl { get; set; }
    public string? RawJson { get; set; }
    public string? ErrorMessage { get; set; }
}

public class LhdnStatusResponse
{
    public bool IsSuccess { get; set; } = true;
    public int StatusCode { get; set; } = 200;
    public string Status { get; set; } = null!; // "Valid", "Invalid", "Cancelled"
    public string? DocumentUuid { get; set; }
    public string? LongId { get; set; }
    /// <summary>QR code validation URL returned by LHDN when document is validated.</summary>
    public string? QrCodeUrl { get; set; }
    public string? RawJson { get; set; }
    public string? ErrorMessage { get; set; }
}

public class LhdnCancelResponse
{
    public bool IsSuccess { get; set; }
    public int StatusCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? RawJson { get; set; }
}

public class LhdnTaxpayerSearchResponse
{
    public bool IsFound { get; set; }
    public int StatusCode { get; set; }
    public string? Tin { get; set; }
    public string? TaxpayerName { get; set; }
    public string? RawJson { get; set; }
    public string? ErrorMessage { get; set; }
}

public class LhdnTinValidationResponse
{
    public bool IsValid { get; set; }
    public int StatusCode { get; set; }
    public string? Tin { get; set; }
    public string? IdType { get; set; }
    public string? IdValue { get; set; }
    public string? RawJson { get; set; }
    public string? ErrorMessage { get; set; }
}

public class LhdnRecentDocumentsResponse
{
    public bool IsSuccess { get; set; }
    public int StatusCode { get; set; }
    public int TotalCount { get; set; }
    public List<LhdnRecentDocumentItem> Documents { get; set; } = new();
    public string? RawJson { get; set; }
    public string? ErrorMessage { get; set; }
}

public class LhdnRecentDocumentItem
{
    public string? Uuid { get; set; }
    public string? SubmissionUid { get; set; }
    public string? LongId { get; set; }
    public string? InternalId { get; set; }
    public string? TypeName { get; set; }
    public string? TypeVersionName { get; set; }
    public string? IssuerTin { get; set; }
    public string? IssuerName { get; set; }
    public string? ReceiverId { get; set; }
    public string? ReceiverName { get; set; }
    public DateTime? DateTimeIssued { get; set; }
    public DateTime? DateTimeReceived { get; set; }
    public DateTime? DateTimeValidated { get; set; }
    public decimal? TotalExcludingTax { get; set; }
    public decimal? TotalDiscount { get; set; }
    public decimal? TotalNetAmount { get; set; }
    public decimal? TotalPayableAmount { get; set; }
    public string? Status { get; set; }
    public string? Direction { get; set; }
    public string? DocumentStatusReason { get; set; }
    public string? QrCodeUrl { get; set; }
}

public class LhdnSearchDocumentsRequest
{
    public string? Uuid { get; set; }
    public DateTime? SubmissionDateFrom { get; set; }
    public DateTime? SubmissionDateTo { get; set; }
    public DateTime? IssueDateFrom { get; set; }
    public DateTime? IssueDateTo { get; set; }
    public string? Direction { get; set; }
    public string? Status { get; set; }
    public string? DocumentType { get; set; }
    public string? ReceiverId { get; set; }
    public string? IssuerId { get; set; }
    public int PageNo { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}

public class LhdnDocumentRawResponse
{
    public bool IsSuccess { get; set; }
    public int StatusCode { get; set; }
    public string? Uuid { get; set; }
    public string? InternalId { get; set; }
    public string? Status { get; set; }
    public string? Document { get; set; }
    public string? RawJson { get; set; }
    public string? ErrorMessage { get; set; }
}

public class LhdnDocumentDetailsResponse
{
    public bool IsSuccess { get; set; }
    public int StatusCode { get; set; }
    public string? Uuid { get; set; }
    public string? SubmissionUid { get; set; }
    public string? LongId { get; set; }
    public string? InternalId { get; set; }
    public string? Status { get; set; }
    public string? DocumentStatusReason { get; set; }
    public DateTime? DateTimeIssued { get; set; }
    public DateTime? DateTimeValidated { get; set; }
    public string? QrCodeUrl { get; set; }
    public List<LhdnValidationStepItem> ValidationSteps { get; set; } = new();
    public string? RawJson { get; set; }
    public string? ErrorMessage { get; set; }
}

public class LhdnValidationStepItem
{
    public string? Name { get; set; }
    public string? Status { get; set; }
    public string? ErrorMessage { get; set; }
}

public class LhdnNotificationsRequest
{
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public string? Type { get; set; }
    public string? Language { get; set; }
    public string? Status { get; set; }
    public string? Channel { get; set; }
    public int PageNo { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}

public class LhdnNotificationItem
{
    public string? NotificationId { get; set; }
    public string? ReceiverName { get; set; }
    public string? NotificationDeliveryId { get; set; }
    public DateTime? CreationDateTime { get; set; }
    public DateTime? ReceivedDateTime { get; set; }
    public DateTime? DeliveredDateTime { get; set; }
    public string? NotificationSubject { get; set; }
    public string? TypeId { get; set; }
    public string? TypeName { get; set; }
    public string? FinalMessage { get; set; }
    public string? Address { get; set; }
    public string? Language { get; set; }
    public string? Status { get; set; }
}

public class LhdnNotificationsResponse
{
    public bool IsSuccess { get; set; }
    public int StatusCode { get; set; }
    public bool HasNext { get; set; }
    public List<LhdnNotificationItem> Notifications { get; set; } = new();
    public string? RawJson { get; set; }
    public string? ErrorMessage { get; set; }
}
