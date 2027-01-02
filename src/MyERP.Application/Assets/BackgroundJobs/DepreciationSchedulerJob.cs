using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using Microsoft.Extensions.Logging;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Uow;

namespace MyERP.Assets.BackgroundJobs;

/// <summary>
/// Posts the depreciation due in one company, per ERPNext <c>post_depreciation_entries</c>. Rows dated in a
/// frozen or closed period stay pending.
/// </summary>
public class DepreciationSchedulerJob : AsyncBackgroundJob<DepreciationSchedulerArgs>, ITransientDependency
{
    private readonly IRepository<Asset, Guid> _assetRepository;
    private readonly IRepository<AccountsSettings, Guid> _accountsSettingsRepository;
    private readonly AssetLifecycleManager _lifecycleManager;
    private readonly IUnitOfWorkManager _unitOfWorkManager;
    private readonly ILogger<DepreciationSchedulerJob> _logger;

    public DepreciationSchedulerJob(
        IRepository<Asset, Guid> assetRepository,
        IRepository<AccountsSettings, Guid> accountsSettingsRepository,
        AssetLifecycleManager lifecycleManager,
        IUnitOfWorkManager unitOfWorkManager,
        ILogger<DepreciationSchedulerJob> logger)
    {
        _assetRepository = assetRepository;
        _accountsSettingsRepository = accountsSettingsRepository;
        _lifecycleManager = lifecycleManager;
        _unitOfWorkManager = unitOfWorkManager;
        _logger = logger;
    }

    public override async Task ExecuteAsync(DepreciationSchedulerArgs args)
    {
        var asOfDate = (args.AsOfDate ?? MalaysiaTime.Now).Date;
        var assetIds = await GetAssetsWithDueDepreciationAsync(args.CompanyId, asOfDate);

        var posted = 0;
        foreach (var assetId in assetIds)
        {
            try
            {
                posted += await PostAsync(assetId, asOfDate);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Depreciation failed for asset {AssetId}, skipping to next", assetId);
            }
        }

        _logger.LogInformation("Depreciation scheduler posted {Count} entries for company {CompanyId} as of {Date}",
            posted, args.CompanyId, asOfDate);
    }

    private async Task<List<Guid>> GetAssetsWithDueDepreciationAsync(Guid companyId, DateTime asOfDate)
    {
        using var uow = _unitOfWorkManager.Begin(requiresNew: true);

        var settings = (await _accountsSettingsRepository.GetQueryableAsync()).FirstOrDefault();
        if (settings is { BookAssetDepreciationEntryAutomatically: false })
        {
            _logger.LogInformation("Automatic depreciation booking is switched off, skipping company {CompanyId}", companyId);
            return [];
        }

        // Fully depreciated assets are included: the status follows the default finance book only, and
        // another book may have rows left (ERPNext PR #70286). OutOfOrder assets also keep depreciating
        // during a pending repair (ERPNext PR #71740).
        var nextDay = asOfDate.AddDays(1);
        var ids = (await _assetRepository.GetQueryableAsync())
            .Where(a => a.CompanyId == companyId
                && a.CalculateDepreciation
                && (a.Status == AssetStatus.Submitted
                    || a.Status == AssetStatus.PartiallyDepreciated
                    || a.Status == AssetStatus.FullyDepreciated
                    || a.Status == AssetStatus.InMaintenance
                    || a.Status == AssetStatus.OutOfOrder)
                && a.DepreciationSchedule.Any(d => !d.IsBooked && d.ScheduleDate < nextDay))
            .Select(a => a.Id)
            .ToList();

        await uow.CompleteAsync();
        return ids;
    }

    /// <summary>Each asset has a transaction of its own, so one that fails leaves the others posted.</summary>
    private async Task<int> PostAsync(Guid assetId, DateTime asOfDate)
    {
        using var uow = _unitOfWorkManager.Begin(requiresNew: true, isTransactional: true);

        var asset = (await _assetRepository.WithDetailsAsync(a => a.DepreciationSchedule, a => a.DepreciationDetails))
            .First(a => a.Id == assetId);
        var posted = await _lifecycleManager.PostDueDepreciationAsync(asset, asOfDate, skipBlockedRows: true);
        await _assetRepository.UpdateAsync(asset);

        await uow.CompleteAsync();
        return posted;
    }
}

/// <remarks>The job server runs the job in its tenant only when the arguments implement <see cref="IMultiTenant"/>.</remarks>
public class DepreciationSchedulerArgs : IMultiTenant
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime? AsOfDate { get; set; }
}
