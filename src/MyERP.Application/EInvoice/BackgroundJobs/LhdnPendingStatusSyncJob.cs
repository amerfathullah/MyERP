using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.MultiTenancy;
using Volo.Abp.SettingManagement;
using Volo.Abp.Settings;
using Volo.Abp.Uow;

namespace MyERP.EInvoice.BackgroundJobs;

/// <summary>
/// Background job that polls LHDN MyInvois API to synchronize status on pending e-Invoice submissions.
/// Per LHDN MyInvois integration (myinvois get_status.py): updates validated timestamp, QR code URL,
/// longId, and propagates the refreshed status back to the source SalesInvoice / PurchaseInvoice.
/// </summary>
public class LhdnPendingStatusSyncJob : AsyncBackgroundJob<LhdnPendingStatusSyncJobArgs>, ITransientDependency
{
    private readonly IRepository<EInvoiceSubmission, Guid> _submissionRepository;
    private readonly EInvoiceService _eInvoiceService;
    private readonly ILhdnApiClient _lhdnApiClient;
    private readonly ISettingProvider _settingProvider;
    private readonly ILogger<LhdnPendingStatusSyncJob> _logger;
    private readonly IRepository<SalesInvoice, Guid>? _salesInvoiceRepository;
    private readonly IRepository<PurchaseInvoice, Guid>? _purchaseInvoiceRepository;
    private readonly ISettingManager? _settingManager;

    public LhdnPendingStatusSyncJob(
        IRepository<EInvoiceSubmission, Guid> submissionRepository,
        EInvoiceService eInvoiceService,
        ILhdnApiClient lhdnApiClient,
        ISettingProvider settingProvider,
        ILogger<LhdnPendingStatusSyncJob> logger)
        : this(submissionRepository, eInvoiceService, lhdnApiClient, settingProvider, logger, null, null, null)
    {
    }

    public LhdnPendingStatusSyncJob(
        IRepository<EInvoiceSubmission, Guid> submissionRepository,
        EInvoiceService eInvoiceService,
        ILhdnApiClient lhdnApiClient,
        ISettingProvider settingProvider,
        ILogger<LhdnPendingStatusSyncJob> logger,
        IRepository<SalesInvoice, Guid>? salesInvoiceRepository,
        IRepository<PurchaseInvoice, Guid>? purchaseInvoiceRepository)
        : this(submissionRepository, eInvoiceService, lhdnApiClient, settingProvider, logger, salesInvoiceRepository, purchaseInvoiceRepository, null)
    {
    }

    public LhdnPendingStatusSyncJob(
        IRepository<EInvoiceSubmission, Guid> submissionRepository,
        EInvoiceService eInvoiceService,
        ILhdnApiClient lhdnApiClient,
        ISettingProvider settingProvider,
        ILogger<LhdnPendingStatusSyncJob> logger,
        IRepository<SalesInvoice, Guid>? salesInvoiceRepository,
        IRepository<PurchaseInvoice, Guid>? purchaseInvoiceRepository,
        ISettingManager? settingManager)
    {
        _submissionRepository = submissionRepository;
        _eInvoiceService = eInvoiceService;
        _lhdnApiClient = lhdnApiClient;
        _settingProvider = settingProvider;
        _logger = logger;
        _salesInvoiceRepository = salesInvoiceRepository;
        _purchaseInvoiceRepository = purchaseInvoiceRepository;
        _settingManager = settingManager;
    }

    /// <remarks>Without a unit of work the query below outlives its DbContext and the job always throws.</remarks>
    [UnitOfWork]
    public override async Task ExecuteAsync(LhdnPendingStatusSyncJobArgs args)
    {
        _logger.LogInformation("LhdnPendingStatusSyncJob: Checking pending LHDN submissions for company {CompanyId}",
            args.CompanyId);

        var query = await _submissionRepository.GetQueryableAsync();
        var pendingSubmissions = query
            .Where(s => s.CompanyId == args.CompanyId &&
                        EInvoiceConsts.AwaitingValidationStatuses.Contains(s.Status) &&
                        !string.IsNullOrEmpty(s.SubmissionUid))
            .ToList();

        if (!pendingSubmissions.Any())
            return;

        var clientId = await _settingProvider.GetOrNullAsync("EInvoice.ClientId");
        var clientSecret = await _settingProvider.GetOrNullAsync("EInvoice.ClientSecret");
        var envString = await _settingProvider.GetOrNullAsync("EInvoice.Environment") ?? "Sandbox";

        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
        {
            _logger.LogDebug("LhdnPendingStatusSyncJob: LHDN credentials not configured for company {CompanyId}. Skipping sync.",
                args.CompanyId);
            return;
        }

        var environment = TaxpayerValidationService.ParseEnvironment(envString);

        string accessToken;
        try
        {
            var cachedToken = await _settingProvider.GetOrNullAsync("EInvoice.AccessToken");
            var tokenExpiry = await _settingProvider.GetOrNullAsync("EInvoice.TokenExpiresAt");
            if (!string.IsNullOrWhiteSpace(cachedToken)
                && DateTime.TryParse(tokenExpiry, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt)
                && expiresAt.ToUniversalTime() > DateTime.UtcNow.AddMinutes(5))
            {
                accessToken = cachedToken;
            }
            else
            {
                accessToken = await _lhdnApiClient.GetAccessTokenAsync(clientId, clientSecret, environment);
                await PersistTokenAsync(accessToken, args.TenantId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LhdnPendingStatusSyncJob: Failed to authenticate with LHDN for company {CompanyId}", args.CompanyId);
            return;
        }

        var syncedCount = 0;
        foreach (var sub in pendingSubmissions)
        {
            try
            {
                var updated = await _eInvoiceService.RefreshStatusAsync(
                    sub.Id,
                    accessToken,
                    environment,
                    refreshTokenAsync: async () =>
                    {
                        accessToken = await _lhdnApiClient.GetAccessTokenAsync(clientId, clientSecret, environment);
                        await PersistTokenAsync(accessToken, args.TenantId);
                        return accessToken;
                    });
                await PropagateStatusToSourceAsync(updated);
                syncedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LhdnPendingStatusSyncJob: Failed to refresh submission {SubmissionId} (UID: {Uid})",
                    sub.Id, sub.SubmissionUid);
            }
        }

        _logger.LogInformation("LhdnPendingStatusSyncJob: Synced {Count} of {Total} pending LHDN submissions for company {CompanyId}",
            syncedCount, pendingSubmissions.Count, args.CompanyId);
    }

    private async Task PersistTokenAsync(string token, Guid? tenantId)
    {
        if (_settingManager == null || string.IsNullOrWhiteSpace(token))
            return;

        try
        {
            var expiry = DateTime.UtcNow.AddMinutes(55).ToString("O");
            if (tenantId.HasValue)
            {
                await _settingManager.SetForTenantAsync(tenantId.Value, "EInvoice.AccessToken", token);
                await _settingManager.SetForTenantAsync(tenantId.Value, "EInvoice.TokenExpiresAt", expiry);
            }
            else
            {
                await _settingManager.SetGlobalAsync("EInvoice.AccessToken", token);
                await _settingManager.SetGlobalAsync("EInvoice.TokenExpiresAt", expiry);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "LhdnPendingStatusSyncJob: Failed to persist refreshed LHDN access token.");
        }
    }

    private async Task PropagateStatusToSourceAsync(EInvoiceSubmission submission)
    {
        var normalizedStatus = submission.Status?.Trim().ToUpperInvariant();
        if (submission.SourceDocumentType == "SalesInvoice" && _salesInvoiceRepository != null)
        {
            var invoice = await _salesInvoiceRepository.FindAsync(submission.SourceDocumentId);
            if (invoice == null) return;

            invoice.EInvoiceStatus = normalizedStatus switch
            {
                "VALID" => Sales.EInvoiceStatus.Valid,
                "CANCELLED" => Sales.EInvoiceStatus.Cancelled,
                "REJECTED" => Sales.EInvoiceStatus.Rejected,
                "INVALID" => Sales.EInvoiceStatus.Invalid,
                _ => invoice.EInvoiceStatus,
            };
            if (!string.IsNullOrWhiteSpace(submission.DocumentUuid))
                invoice.LhdnUuid = submission.DocumentUuid;
            if (!string.IsNullOrWhiteSpace(submission.LongId))
                invoice.LhdnLongId = submission.LongId;
            if (!string.IsNullOrWhiteSpace(submission.QrCodeUrl))
                invoice.QrCodeUrl = submission.QrCodeUrl;
            if (submission.ValidatedAt.HasValue)
                invoice.LhdnValidationDate = submission.ValidatedAt;
            await _salesInvoiceRepository.UpdateAsync(invoice);

            if (invoice.IsConsolidated)
            {
                var siQuery = await _salesInvoiceRepository.GetQueryableAsync();
                var children = siQuery
                    .Where(i => i.ConsolidatedSalesInvoiceId == invoice.Id)
                    .ToList();
                foreach (var child in children)
                {
                    if (invoice.EInvoiceStatus == Sales.EInvoiceStatus.Cancelled)
                    {
                        // Match EInvoiceAppService.PropagateConsolidatedStatusToChildrenAsync:
                        // release child invoices and clear stale LHDN artifacts so they can be re-consolidated.
                        child.EInvoiceStatus = Sales.EInvoiceStatus.Cancelled;
                        child.ConsolidatedSalesInvoiceId = null;
                        child.LhdnUuid = null;
                        child.LhdnLongId = null;
                        child.QrCodeUrl = null;
                        child.LhdnValidationDate = null;
                    }
                    else
                    {
                        child.EInvoiceStatus = invoice.EInvoiceStatus;
                        if (!string.IsNullOrWhiteSpace(submission.DocumentUuid))
                            child.LhdnUuid = submission.DocumentUuid;
                        if (!string.IsNullOrWhiteSpace(submission.LongId))
                            child.LhdnLongId = submission.LongId;
                        if (!string.IsNullOrWhiteSpace(submission.QrCodeUrl))
                            child.QrCodeUrl = submission.QrCodeUrl;
                        if (submission.ValidatedAt.HasValue)
                            child.LhdnValidationDate = submission.ValidatedAt;
                    }
                    await _salesInvoiceRepository.UpdateAsync(child);
                }
            }
        }
        else if (submission.SourceDocumentType == "PurchaseInvoice" && _purchaseInvoiceRepository != null)
        {
            var invoice = await _purchaseInvoiceRepository.FindAsync(submission.SourceDocumentId);
            if (invoice == null) return;

            invoice.EInvoiceStatus = normalizedStatus switch
            {
                "VALID" => Sales.EInvoiceStatus.Valid,
                "CANCELLED" => Sales.EInvoiceStatus.Cancelled,
                "REJECTED" => Sales.EInvoiceStatus.Rejected,
                "INVALID" => Sales.EInvoiceStatus.Invalid,
                _ => invoice.EInvoiceStatus,
            };
            if (!string.IsNullOrWhiteSpace(submission.DocumentUuid))
                invoice.LhdnUuid = submission.DocumentUuid;
            if (!string.IsNullOrWhiteSpace(submission.LongId))
                invoice.LhdnLongId = submission.LongId;
            if (!string.IsNullOrWhiteSpace(submission.QrCodeUrl))
                invoice.QrCodeUrl = submission.QrCodeUrl;
            await _purchaseInvoiceRepository.UpdateAsync(invoice);
        }
    }
}

/// <summary>
/// <see cref="IMultiTenant"/> makes ABP run the job inside the tenant, without which the data filter hides the
/// tenant's submissions and its LHDN credentials are not found.
/// </summary>
public class LhdnPendingStatusSyncJobArgs : IMultiTenant
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
}
