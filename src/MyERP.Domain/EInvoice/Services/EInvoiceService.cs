using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.EInvoice.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.EInvoice.Services;

/// <summary>
/// Orchestrates e-Invoice submission, status checking, and cancellation.
/// Migrated from myinvois submit_purchase.py, get_status.py, cancel_doc.py.
/// </summary>
public class EInvoiceService : DomainService
{
    private readonly ILhdnApiClient _lhdnApiClient;
    private readonly IRepository<EInvoiceSubmission, Guid> _submissionRepository;
    private readonly IRepository<LhdnSuccessLog, Guid> _successLogRepository;

    public EInvoiceService(
        ILhdnApiClient lhdnApiClient,
        IRepository<EInvoiceSubmission, Guid> submissionRepository,
        IRepository<LhdnSuccessLog, Guid> successLogRepository)
    {
        _lhdnApiClient = lhdnApiClient;
        _submissionRepository = submissionRepository;
        _successLogRepository = successLogRepository;
    }

    /// <summary>
    /// Submit an invoice document to LHDN MyInvois.
    /// Per myinvois original.py: retries once with a refreshed bearer token on HTTP 401/500.
    /// </summary>
    public async Task<EInvoiceSubmission> SubmitAsync(
        Guid companyId,
        string sourceDocumentType,
        Guid sourceDocumentId,
        string xmlDocument,
        string accessToken,
        LhdnEnvironment environment,
        Guid? tenantId = null,
        Func<Task<string?>>? refreshTokenAsync = null,
        string? sourceDocumentNumber = null,
        string? documentTypeCode = null,
        decimal grandTotal = 0m,
        string? currencyCode = null)
    {
        if (string.IsNullOrWhiteSpace(xmlDocument))
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "E-Invoice UBL XML payload cannot be empty.");
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "LHDN access token is required for e-Invoice submission.");
        }

        var nextId = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var submission = new EInvoiceSubmission(
            nextId,
            companyId,
            sourceDocumentType,
            sourceDocumentId,
            tenantId);
        if (!string.IsNullOrWhiteSpace(documentTypeCode))
        {
            submission.DocumentTypeCode = documentTypeCode;
        }

        await _submissionRepository.InsertAsync(submission);

        LhdnSubmissionResponse response;
        try
        {
            response = await _lhdnApiClient.SubmitDocumentAsync(accessToken, xmlDocument, environment);

            // Per myinvois original.py lines 408-415: retry once with refreshed bearer token on 401/500
            if (!response.IsSuccess && (response.StatusCode == 401 || response.StatusCode == 500) && refreshTokenAsync != null)
            {
                var refreshedToken = await refreshTokenAsync();
                if (!string.IsNullOrWhiteSpace(refreshedToken))
                {
                    accessToken = refreshedToken;
                    response = await _lhdnApiClient.SubmitDocumentAsync(refreshedToken, xmlDocument, environment);
                }
            }
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            // Throwing here would roll back the unit of work and with it the only trace of the attempt.
            submission.MarkFailed($"LHDN could not be reached: {ex.Message}");
            await _submissionRepository.UpdateAsync(submission);
            return submission;
        }

        if (response.IsSuccess && !string.IsNullOrWhiteSpace(response.DocumentUuid))
        {
            var qrCodeUrl = response.QrCodeUrl
                ?? LhdnApiClient.BuildQrVerificationUrl(environment, response.DocumentUuid, response.LongId);

            submission.MarkAccepted(
                response.SubmissionUid!,
                response.DocumentUuid,
                response.LongId,
                qrCodeUrl,
                response.RawJson);

            await TryReadInitialStatusAsync(submission, accessToken, environment);

            var logId = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
            var log = new LhdnSuccessLog(
                logId,
                companyId,
                submission.Id,
                response.DocumentUuid,
                sourceDocumentType,
                sourceDocumentId,
                tenantId)
            {
                SourceDocumentNumber = sourceDocumentNumber,
                DocumentTypeCode = !string.IsNullOrWhiteSpace(documentTypeCode) ? documentTypeCode : submission.DocumentTypeCode,
                LongId = submission.LongId,
                QrCodeUrl = submission.QrCodeUrl,
                ResponseJson = response.RawJson,
                ValidatedAt = submission.ValidatedAt,
                GrandTotal = grandTotal,
                CurrencyCode = !string.IsNullOrWhiteSpace(currencyCode) ? currencyCode : "MYR",
            };
            await _successLogRepository.InsertAsync(log);
        }
        else
        {
            submission.MarkRejected(response.ErrorMessage ?? "Unknown error", response.RawJson);
        }

        await _submissionRepository.UpdateAsync(submission);
        return submission;
    }

    private static bool IsTransportFailure(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or JsonException;

    /// <summary>
    /// Per myinvois original.py <c>status_submission</c>: ask for the status once straight after submitting.
    /// LHDN is often still validating at this point, and the document is already theirs, so no answer here is
    /// not an error; the periodic sync picks it up.
    /// </summary>
    private async Task TryReadInitialStatusAsync(
        EInvoiceSubmission submission, string accessToken, LhdnEnvironment environment)
    {
        if (string.IsNullOrWhiteSpace(submission.SubmissionUid))
            return;

        try
        {
            var response = await _lhdnApiClient.GetDocumentStatusAsync(accessToken, submission.SubmissionUid, environment);
            if (response is { IsSuccess: true } && !string.IsNullOrWhiteSpace(response.Status))
                ApplyStatus(submission, response, environment);
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            if (LazyServiceProvider != null)
                Logger.LogWarning(ex, "LHDN accepted submission {SubmissionUid} but its status could not be read yet.", submission.SubmissionUid);
        }
    }

    private static void ApplyStatus(EInvoiceSubmission submission, LhdnStatusResponse response, LhdnEnvironment environment)
    {
        // Per myinvois get_status.py: case-insensitive status match
        var previousStatus = submission.Status;
        var status = EInvoiceConsts.NormalizeStatus(response.Status);
        submission.Status = status;
        if (response.DocumentUuid != null) submission.DocumentUuid = response.DocumentUuid;
        if (!string.IsNullOrWhiteSpace(response.LongId)) submission.LongId = response.LongId;
        if (response.QrCodeUrl != null)
        {
            submission.QrCodeUrl = response.QrCodeUrl;
        }
        else if (string.IsNullOrWhiteSpace(submission.QrCodeUrl))
        {
            submission.QrCodeUrl = LhdnApiClient.BuildQrVerificationUrl(
                environment, submission.DocumentUuid, submission.LongId);
        }

        // Per myinvois get_status.py line 92: mark validated timestamp when LHDN confirms "Valid"
        if (status == EInvoiceConsts.ValidStatus && submission.ValidatedAt == null)
            submission.ValidatedAt = DateTime.UtcNow;

        // Per myinvois: detect cancellation by LHDN (counter-party reject)
        if (status == EInvoiceConsts.CancelledStatus && previousStatus != EInvoiceConsts.CancelledStatus)
            submission.CancelledAt = DateTime.UtcNow;

        if (status is EInvoiceConsts.InvalidStatus or EInvoiceConsts.RejectedStatus or EInvoiceConsts.CancelledStatus
            && !string.IsNullOrWhiteSpace(response.ErrorMessage))
        {
            submission.Reason = response.ErrorMessage;
        }
    }

    /// <summary>
    /// Refresh the status of a submission from LHDN.
    /// Per myinvois get_status.py: retries once on HTTP 401/500 with a refreshed bearer token,
    /// updates QR code URL, document UUID, longId, and marks validated time when status = "Valid".
    /// </summary>
    public async Task<EInvoiceSubmission> RefreshStatusAsync(
        Guid submissionId,
        string accessToken,
        LhdnEnvironment environment,
        Func<Task<string?>>? refreshTokenAsync = null)
    {
        var submission = await _submissionRepository.GetAsync(submissionId);

        if (string.IsNullOrWhiteSpace(submission.SubmissionUid))
        {
            // Per myinvois get_status.py lines 38-53: mark status Failed and persist before throwing
            submission.Status = "Failed";
            await _submissionRepository.UpdateAsync(submission);
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceSubmissionFailed)
                .WithData("reason", "As per LHDN Regulation, Submission UID is missing from the document's submission response.");
        }

        var response = await _lhdnApiClient.GetDocumentStatusAsync(
            accessToken, submission.SubmissionUid, environment);

        // Per myinvois get_status.py lines 65-70: retry once with refreshed bearer token on 401/500
        if (!response.IsSuccess && (response.StatusCode == 401 || response.StatusCode == 500) && refreshTokenAsync != null)
        {
            var refreshedToken = await refreshTokenAsync();
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                response = await _lhdnApiClient.GetDocumentStatusAsync(
                    refreshedToken, submission.SubmissionUid, environment);
            }
        }

        if (!response.IsSuccess)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceSubmissionFailed)
                .WithData("reason", response.ErrorMessage ?? $"Failed to retrieve LHDN status (HTTP {response.StatusCode}).");
        }

        ApplyStatus(submission, response, environment);

        await _submissionRepository.UpdateAsync(submission);

        var existingLog = await _successLogRepository.FindAsync(l => l.SubmissionId == submission.Id);
        if (existingLog != null)
        {
            var logChanged = false;
            if (submission.ValidatedAt.HasValue && existingLog.ValidatedAt == null)
            {
                existingLog.ValidatedAt = submission.ValidatedAt;
                logChanged = true;
            }
            if (!string.IsNullOrWhiteSpace(submission.LongId) && existingLog.LongId != submission.LongId)
            {
                existingLog.LongId = submission.LongId;
                logChanged = true;
            }
            if (!string.IsNullOrWhiteSpace(submission.QrCodeUrl) && existingLog.QrCodeUrl != submission.QrCodeUrl)
            {
                existingLog.QrCodeUrl = submission.QrCodeUrl;
                logChanged = true;
            }
            if (!string.IsNullOrWhiteSpace(response.RawJson) && existingLog.ResponseJson != response.RawJson)
            {
                existingLog.ResponseJson = response.RawJson;
                logChanged = true;
            }
            if (logChanged)
            {
                await _successLogRepository.UpdateAsync(existingLog);
            }
        }

        return submission;
    }

    /// <summary>
    /// Cancel a submitted document within the 72-hour window.
    /// Mirrors myinvois cancel_doc.py logic.
    /// </summary>
    public async Task<EInvoiceSubmission> CancelAsync(
        Guid submissionId,
        string reason,
        string accessToken,
        LhdnEnvironment environment,
        Func<Task<string?>>? refreshTokenAsync = null)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceCancellationFailed)
                .WithData("reason", "Cancellation reason is required by LHDN MyInvois.");
        }

        var trimmedReason = reason.Trim();
        if (trimmedReason.Length > 300)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceCancellationFailed)
                .WithData("reason", "LHDN cancellation reason must be 300 characters or fewer.");
        }

        var submission = await _submissionRepository.GetAsync(submissionId);

        if (string.IsNullOrEmpty(submission.SubmissionUid) || string.IsNullOrEmpty(submission.DocumentUuid))
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceCancellationFailed)
                .WithData("reason", "Missing submission UID or UUID. Cannot proceed with cancellation.");
        }

        if (string.Equals(submission.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceCancellationFailed)
                .WithData("reason", "Document is already cancelled.");
        }

        if (!string.Equals(submission.Status, EInvoiceConsts.ValidStatus, StringComparison.OrdinalIgnoreCase)
            && !EInvoiceConsts.AwaitingValidationStatuses.Contains(submission.Status, StringComparer.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceCancellationFailed)
                .WithData("reason", $"Cannot cancel e-Invoice with status '{submission.Status}'. Only submitted, accepted, pending, in-progress, or valid documents can be cancelled.");
        }

        if (!submission.SubmittedAt.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceCancellationFailed)
                .WithData("reason", "Submission time not found. Cannot validate cancellation window.");
        }

        // Enforce 72-hour cancellation window per LHDN regulation
        var elapsed = DateTime.UtcNow - submission.SubmittedAt.Value;
        if (elapsed.TotalHours > 72)
        {
            throw new BusinessException(MyERPDomainErrorCodes.LhdnCancellationWindowExpired)
                .WithData("reason", "As per LHDN Regulation, Cancellation not allowed after 72 hours of submission.");
        }

        var response = await _lhdnApiClient.CancelDocumentAsync(
            accessToken, submission.DocumentUuid, trimmedReason, environment);

        // Per myinvois cancel_doc.py: retry once with a refreshed bearer token on 401/500
        if (!response.IsSuccess && (response.StatusCode == 401 || response.StatusCode == 500) && refreshTokenAsync != null)
        {
            var refreshedToken = await refreshTokenAsync();
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                response = await _lhdnApiClient.CancelDocumentAsync(
                    refreshedToken, submission.DocumentUuid, trimmedReason, environment);
            }
        }

        if (response.IsSuccess)
        {
            submission.MarkCancelled(trimmedReason);
        }
        else
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceCancellationFailed)
                .WithData("reason", response.ErrorMessage ?? "Cancellation failed");
        }

        await _submissionRepository.UpdateAsync(submission);
        return submission;
    }

    /// <summary>
    /// Buyer-side rejection of a received supplier e-Invoice within the 72-hour LHDN window.
    /// Calls <c>PUT /api/v1.0/documents/state/{uuid}/state</c> with <c>status = "rejected"</c>.
    /// </summary>
    public async Task<EInvoiceSubmission> RejectAsync(
        Guid submissionId,
        string reason,
        string accessToken,
        LhdnEnvironment environment,
        Func<Task<string?>>? refreshTokenAsync = null)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Rejection reason is required by LHDN MyInvois.");
        }

        var trimmedReason = reason.Trim();
        if (trimmedReason.Length > 300)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "LHDN rejection reason must be 300 characters or fewer.");
        }

        var submission = await _submissionRepository.GetAsync(submissionId);

        if (string.IsNullOrEmpty(submission.DocumentUuid))
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", "Missing LHDN document UUID. Cannot reject document.");
        }

        if (string.Equals(submission.Status, "Rejected", StringComparison.OrdinalIgnoreCase)
            || string.Equals(submission.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", $"Document is already {submission.Status}.");
        }

        if (!string.Equals(submission.Status, EInvoiceConsts.ValidStatus, StringComparison.OrdinalIgnoreCase)
            && !EInvoiceConsts.AwaitingValidationStatuses.Contains(submission.Status, StringComparer.OrdinalIgnoreCase))
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", $"Cannot reject e-Invoice with status '{submission.Status}'.");
        }

        if (submission.SubmittedAt.HasValue && (DateTime.UtcNow - submission.SubmittedAt.Value).TotalHours > 72)
        {
            throw new BusinessException(MyERPDomainErrorCodes.LhdnCancellationWindowExpired)
                .WithData("reason", "As per LHDN Regulation, rejection is not allowed after 72 hours of submission.");
        }

        var response = await _lhdnApiClient.RejectDocumentAsync(
            accessToken, submission.DocumentUuid, trimmedReason, environment);

        if (!response.IsSuccess && (response.StatusCode == 401 || response.StatusCode == 500) && refreshTokenAsync != null)
        {
            var refreshedToken = await refreshTokenAsync();
            if (!string.IsNullOrWhiteSpace(refreshedToken))
            {
                response = await _lhdnApiClient.RejectDocumentAsync(
                    refreshedToken, submission.DocumentUuid, trimmedReason, environment);
            }
        }

        if (response.IsSuccess)
        {
            submission.MarkBuyerRejected(trimmedReason, response.RawJson);
        }
        else
        {
            throw new BusinessException(MyERPDomainErrorCodes.EInvoiceValidationFailed)
                .WithData("reason", response.ErrorMessage ?? "Rejection failed");
        }

        await _submissionRepository.UpdateAsync(submission);
        return submission;
    }
}
