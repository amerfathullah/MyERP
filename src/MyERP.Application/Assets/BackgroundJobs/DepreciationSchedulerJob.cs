using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Assets.Entities;
using MyERP.Core.Entities;
using Microsoft.Extensions.Logging;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;

namespace MyERP.Assets.BackgroundJobs;

/// <summary>
/// Depreciation Scheduler — posts depreciation journal entries for assets
/// with schedule entries due on or before today.
/// 
/// ERPNext equivalent: assets/doctype/asset/depreciation.py (daily scheduled)
/// 
/// For each unbooked schedule entry where date <= today:
/// 1. Create JE: DR Depreciation Expense, CR Accumulated Depreciation
/// 2. Update DepreciationScheduleEntry.IsBooked = true
/// 3. Update Asset.ValueAfterDepreciation
/// 4. If fully depreciated → mark asset status
/// 
/// Skips: Draft assets, frozen period dates, already-booked entries
/// </summary>
public class DepreciationSchedulerJob : AsyncBackgroundJob<DepreciationSchedulerArgs>, ITransientDependency
{
    private readonly IRepository<Asset, Guid> _assetRepository;
    private readonly IRepository<AssetCategory, Guid> _assetCategoryRepository;
    private readonly IRepository<JournalEntry, Guid> _journalRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<FinanceBook, Guid> _financeBookRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<AccountsSettings, Guid> _accountsSettingsRepository;
    private readonly IGuidGenerator _guidGenerator;
    private readonly ILogger<DepreciationSchedulerJob> _logger;

    public DepreciationSchedulerJob(
        IRepository<Asset, Guid> assetRepository,
        IRepository<AssetCategory, Guid> assetCategoryRepository,
        IRepository<JournalEntry, Guid> journalRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<FinanceBook, Guid> financeBookRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<AccountsSettings, Guid> accountsSettingsRepository,
        IGuidGenerator guidGenerator,
        ILogger<DepreciationSchedulerJob> logger)
    {
        _assetRepository = assetRepository;
        _assetCategoryRepository = assetCategoryRepository;
        _journalRepository = journalRepository;
        _companyRepository = companyRepository;
        _financeBookRepository = financeBookRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _accountsSettingsRepository = accountsSettingsRepository;
        _guidGenerator = guidGenerator;
        _logger = logger;
    }

    public override async Task ExecuteAsync(DepreciationSchedulerArgs args)
    {
        var today = (args.AsOfDate ?? DateTime.UtcNow).Date;
        _logger.LogInformation("Running depreciation scheduler for date {Date}, company {CompanyId}", today, args.CompanyId);

        // Per ERPNext post_depreciation_entries: skip when automatic depreciation booking is switched off
        var accountsSettings = (await _accountsSettingsRepository.GetQueryableAsync()).FirstOrDefault();
        if (accountsSettings is { BookAssetDepreciationEntryAutomatically: false })
        {
            _logger.LogInformation("Depreciation scheduler: automatic depreciation booking is switched off; skipping company {CompanyId}", args.CompanyId);
            return;
        }

        // Check frozen date — skip entries within frozen period
        var company = await _companyRepository.GetAsync(args.CompanyId);

        // Load open fiscal years for this company so each schedule entry posts to the FY
        // covering entry.ScheduleDate (not today's FY) and skips closed prior fiscal years.
        var openFiscalYears = args.FiscalYearId.HasValue
            ? null
            : await _fiscalYearRepository.GetListAsync(fy => fy.CompanyId == args.CompanyId && !fy.IsClosed);

        if (!args.FiscalYearId.HasValue && (openFiscalYears == null || openFiscalYears.Count == 0))
        {
            _logger.LogWarning("Depreciation scheduler: no open fiscal year for company {CompanyId} on {Date}, skipping", args.CompanyId, today);
            return;
        }

        // The Where(...DepreciationSchedule.Any(...)) below translates to a SQL EXISTS subquery —
        // it correctly finds the right assets without needing the navigation loaded. But without
        // these Includes, the DepreciationSchedule/DepreciationDetails collections on the assets
        // THEMSELVES come back empty once materialized (a different manifestation of the same
        // missing-eager-load bug class as AssetCategory.Accounts/Asset.DepreciationSchedule
        // elsewhere this session) — so unbookedEntries below was always empty and this job posted
        // literally nothing for any asset, ever, despite correctly identifying candidates.
        var assetQuery = await _assetRepository.WithDetailsAsync(a => a.DepreciationSchedule, a => a.DepreciationDetails);
        // Per ERPNext PR #70286: include FullyDepreciated assets because asset status follows only the
        // default finance book, while other finance books may still have unbooked schedule entries.
        var assets = assetQuery
            .Where(a => a.CompanyId == args.CompanyId
                && a.CalculateDepreciation
                && (a.Status == AssetStatus.Submitted
                    || a.Status == AssetStatus.PartiallyDepreciated
                    || a.Status == AssetStatus.FullyDepreciated
                    || a.Status == AssetStatus.InMaintenance)
                && a.DepreciationSchedule.Any(d => !d.IsBooked && d.ScheduleDate <= today))
            .ToList();

        int entriesPosted = 0;

        foreach (var asset in assets)
        {
            try
            {
            // Group unbooked entries by finance book for multi-book depreciation
            var unbookedEntries = asset.DepreciationSchedule
                .Where(d => !d.IsBooked && d.ScheduleDate <= today)
                .OrderBy(d => d.ScheduleDate)
                .ToList();

            // Group by FinanceBookId to create separate JEs per book (per gotcha #636)
            var entriesByBook = unbookedEntries.GroupBy(e => e.FinanceBookId);

            // Resolve accounts once per asset (not per entry) to avoid N+1
            Guid? depreciationExpenseAccountId;
            Guid? accumulatedDepAccountId;
            if (asset.AssetCategoryId.HasValue)
            {
                var category = await _assetCategoryRepository.GetAsync(asset.AssetCategoryId.Value);
                var companyAccounts = category.GetAccountForCompany(asset.CompanyId);
                depreciationExpenseAccountId = companyAccounts?.DepreciationExpenseAccountId
                    ?? category.DepreciationAccountId
                    ?? company.DepreciationExpenseAccountId;
                accumulatedDepAccountId = companyAccounts?.AccumulatedDepreciationAccountId
                    ?? category.AccumulatedDepreciationAccountId
                    ?? company.AccumulatedDepreciationAccountId;
            }
            else
            {
                depreciationExpenseAccountId = company.DepreciationExpenseAccountId;
                accumulatedDepAccountId = company.AccumulatedDepreciationAccountId;
            }

            // Skip this asset if depreciation accounts are not configured
            if (!depreciationExpenseAccountId.HasValue || !accumulatedDepAccountId.HasValue)
            {
                Logger.LogWarning("Skipping depreciation for asset {AssetId}: depreciation accounts not configured", asset.Id);
                continue;
            }

            foreach (var bookGroup in entriesByBook)
            {
                // Per ERPNext PR #71823: skip finance books already written down to salvage value
                // (e.g. by a manual Depreciation Entry that did not link schedule rows).
                if (ShouldSkipWrittenOffFinanceBook(asset, bookGroup.Key))
                {
                    continue;
                }

                // Resolve finance book name for JE tagging
                string? financeBookName = null;
                if (bookGroup.Key.HasValue)
                {
                    var fb = await _financeBookRepository.FindAsync(bookGroup.Key.Value);
                    financeBookName = fb?.Name;
                }

                // Find matching DepreciationDetail for this book (for per-book ValueAfterDepreciation)
                var detail = asset.DepreciationDetails?
                    .FirstOrDefault(d => d.FinanceBookId == bookGroup.Key);

                foreach (var entry in bookGroup.OrderBy(e => e.ScheduleDate))
                {
                    // Per ERPNext PR #59883 / commit 0b755e0ba8: check booked and due status of every row
                    if (entry.IsBooked || entry.ScheduleDate.Date > today)
                        continue;

                    // Skip if schedule date falls in frozen accounting period
                    if (company.AccountsFrozenTillDate.HasValue && entry.ScheduleDate.Date <= company.AccountsFrozenTillDate.Value.Date)
                        continue;

                    // Resolve open fiscal year covering entry.ScheduleDate (skip closed/missing prior FY)
                    var entryFiscalYearId = args.FiscalYearId
                        ?? openFiscalYears!.FirstOrDefault(fy =>
                            fy.StartDate.Date <= entry.ScheduleDate.Date && fy.EndDate.Date >= entry.ScheduleDate.Date)?.Id;
                    if (!entryFiscalYearId.HasValue)
                    {
                        _logger.LogWarning(
                            "Depreciation scheduler: no open fiscal year covers schedule date {ScheduleDate} for asset {AssetId}, skipping entry",
                            entry.ScheduleDate.ToString("yyyy-MM-dd"), asset.Id);
                        continue;
                    }

                    var journal = new JournalEntry(
                        _guidGenerator.Create(),
                        asset.CompanyId,
                        entryFiscalYearId.Value,
                        entry.ScheduleDate,
                        asset.TenantId);

                    // Round depreciation amount to currency precision (2 decimal places) to match JE debit (ERPNext PR #56964)
                    var deprAmount = Math.Round(entry.DepreciationAmount, 2);

                    // Tag JE lines with finance book for multi-book GL separation and cost center
                    var effectiveCostCenterId = asset.CostCenterId ?? company.DefaultCostCenterId;
                    journal.AddLine(depreciationExpenseAccountId.Value, deprAmount, true,
                        $"Depreciation of {asset.AssetName}" + (financeBookName != null ? $" [{financeBookName}]" : ""),
                        costCenterId: effectiveCostCenterId);
                    journal.AddLine(accumulatedDepAccountId.Value, deprAmount, false,
                        $"Accumulated depreciation - {asset.AssetName}" + (financeBookName != null ? $" [{financeBookName}]" : ""),
                        costCenterId: effectiveCostCenterId);

                    // Set finance book on all lines (after AddLine, which returns void)
                    if (financeBookName != null)
                    {
                        foreach (var line in journal.Lines)
                            line.FinanceBook = financeBookName;
                    }

                    journal.Post();
                    await _journalRepository.InsertAsync(journal);

                    // Mark entry as booked
                    entry.IsBooked = true;
                    entry.JournalEntryId = journal.Id;

                    // Update per-book book value if DepreciationDetail exists
                    if (detail != null)
                    {
                        detail.ValueAfterDepreciation -= deprAmount;
                        if (detail.ValueAfterDepreciation < 0) detail.ValueAfterDepreciation = 0;
                    }
                    else
                    {
                        // Fallback when asset has no separate finance books
                        asset.ValueAfterDepreciation -= deprAmount;
                        if (asset.ValueAfterDepreciation <= 0)
                        {
                            asset.ValueAfterDepreciation = 0;
                            asset.MarkFullyDepreciated();
                        }
                        else if (asset.Status is AssetStatus.Submitted or AssetStatus.PartiallyDepreciated)
                        {
                            // Fully depreciated once the salvage value is reached, not only at zero.
                            asset.RecalculateStatus();
                        }
                    }

                    entriesPosted++;
                }
            }

            // Per ERPNext PR #59883 / commit a1ff01724d: keep asset value in step with default finance book
            if (asset.DepreciationDetails != null && asset.DepreciationDetails.Count > 0)
            {
                asset.SyncValueAfterDepreciation();
            }

            await _assetRepository.UpdateAsync(asset);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Depreciation failed for asset {AssetId}, skipping to next", asset.Id);
            }
        }

        _logger.LogInformation("Depreciation scheduler posted {Count} entries for company {CompanyId}", entriesPosted, args.CompanyId);
    }

    /// <summary>
    /// Returns true when a finance book of a Fully Depreciated asset has already been written down to
    /// (or below) its salvage value (e.g. via a manual Depreciation Entry that did not link schedule rows)
    /// per ERPNext PR #71823 (<c>depreciation.get_depreciable_assets_data</c>).
    /// </summary>
    public static bool ShouldSkipWrittenOffFinanceBook(Asset asset, Guid? financeBookId)
    {
        if (asset.Status != AssetStatus.FullyDepreciated)
        {
            return false;
        }

        var detail = asset.DepreciationDetails?
            .FirstOrDefault(d => d.FinanceBookId == financeBookId);

        if (detail != null)
        {
            return detail.ValueAfterDepreciation <= detail.ExpectedValueAfterUsefulLife;
        }

        return asset.ValueAfterDepreciation <= asset.ExpectedValueAfterUsefulLife;
    }
}

public class DepreciationSchedulerArgs
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime? AsOfDate { get; set; }
    public Guid? FiscalYearId { get; set; }
}
