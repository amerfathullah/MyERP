using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.DomainServices;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Assets;

[Authorize(MyERPPermissions.AssetValueAdjustments.Default)]
public class AssetValueAdjustmentAppService : ApplicationService, IAssetValueAdjustmentAppService
{
    private readonly IRepository<AssetValueAdjustment, Guid> _repository;
    private readonly IRepository<Asset, Guid> _assetRepository;
    private readonly IRepository<AssetActivity, Guid> _activityRepository;
    private readonly AssetValueAdjustmentMapper _mapper;
    private readonly AssetLifecycleManager _lifecycleManager;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;

    public AssetValueAdjustmentAppService(
        IRepository<AssetValueAdjustment, Guid> repository,
        IRepository<Asset, Guid> assetRepository,
        IRepository<AssetActivity, Guid> activityRepository,
        AssetValueAdjustmentMapper mapper,
        AssetLifecycleManager lifecycleManager,
        DocumentPostingOrchestrator postingOrchestrator)
    {
        _repository = repository;
        _assetRepository = assetRepository;
        _activityRepository = activityRepository;
        _mapper = mapper;
        _lifecycleManager = lifecycleManager;
        _postingOrchestrator = postingOrchestrator;
    }

    public async Task<PagedResultDto<AssetValueAdjustmentDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.GetQueryableAsync())
            .WhereIf(input.CompanyId.HasValue, a => a.CompanyId == input.CompanyId)
            .WhereIf(input.FromDate.HasValue, a => a.Date >= input.FromDate!.Value.Date)
            .WhereIf(input.ToDate.HasValue, a => a.Date < input.ToDate!.Value.Date.AddDays(1));

        if (Enum.TryParse<Core.DocumentStatus>(input.Status, ignoreCase: true, out var status))
        {
            query = query.Where(a => a.Status == status);
        }

        if (!input.Filter.IsNullOrWhiteSpace())
        {
            var filter = input.Filter!.Trim().ToLower();
            var matchingAssets = (await _assetRepository.GetQueryableAsync())
                .Where(a => a.AssetName.ToLower().Contains(filter) || a.AssetNumber.ToLower().Contains(filter))
                .Select(a => a.Id);
            query = query.Where(a => a.AdjustmentNumber.ToLower().Contains(filter) || matchingAssets.Contains(a.AssetId));
        }

        var totalCount = await AsyncExecuter.CountAsync(query);
        var items = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(a => a.Date).ThenByDescending(a => a.CreationTime)
                .Skip(input.SkipCount)
                .Take(input.MaxResultCount));

        var dtos = items.Select(_mapper.Map).ToList();
        await FillAssetNamesAsync(dtos);
        return new PagedResultDto<AssetValueAdjustmentDto>(totalCount, dtos);
    }

    public async Task<AssetValueAdjustmentDto> GetAsync(Guid id)
    {
        var dto = _mapper.Map(await _repository.GetAsync(id));
        await FillAssetNamesAsync(new[] { dto });
        return dto;
    }

    /// <summary>
    /// Value the asset will have on <paramref name="date"/> once its due depreciation is posted
    /// (ERPNext <c>set_current_asset_value</c>), so the form shows the figure the adjustment is saved with.
    /// </summary>
    public async Task<AssetCurrentValueDto> GetCurrentValueAsync(Guid assetId, DateTime date, Guid? financeBookId = null)
    {
        var asset = await GetAssetWithDepreciationDetailsAsync(assetId);
        return new AssetCurrentValueDto
        {
            CurrentAssetValue = GetCurrentAssetValue(asset, date, financeBookId),
            DueDepreciation = GetDueDepreciation(asset, date, financeBookId),
            LastDepreciationDate = asset.GetLastBookedDepreciationDate(financeBookId),
        };
    }

    [Authorize(MyERPPermissions.AssetValueAdjustments.Create)]
    public async Task<AssetValueAdjustmentDto> CreateAsync(CreateUpdateAssetValueAdjustmentDto input)
    {
        var (asset, costCenterId) = await ValidateInputAsync(input, input.CompanyId);

        // GuidGenerator prefixes are timestamps and repeat, so take the random part.
        var adjNumber = $"AS-ADJ-{MalaysiaTime.Now:yyyyMMdd}-{GuidGenerator.Create().ToShortCode()}";
        var adj = new AssetValueAdjustment(
            GuidGenerator.Create(),
            adjNumber,
            input.CompanyId,
            input.AssetId,
            input.Date.Date,
            GetCurrentAssetValue(asset, input.Date, input.FinanceBookId),
            input.NewAssetValue,
            input.DifferenceAccountId,
            input.FinanceBookId,
            costCenterId,
            CurrentTenant.Id)
        {
            Notes = input.Notes,
        };
        adj.EnsureHasDifference();

        await _repository.InsertAsync(adj);
        await LogDocumentActivityAsync(adj, "Created", string.Empty, adj.Status.ToString(), $"Created Asset Value Adjustment {adj.AdjustmentNumber}");
        return MapWithAsset(adj, asset);
    }

    [Authorize(MyERPPermissions.AssetValueAdjustments.Edit)]
    public async Task<AssetValueAdjustmentDto> UpdateAsync(Guid id, CreateUpdateAssetValueAdjustmentDto input)
    {
        var adj = await _repository.GetAsync(id);
        if (adj.Status != Core.DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var (asset, costCenterId) = await ValidateInputAsync(input, adj.CompanyId);

        adj.AssetId = input.AssetId;
        adj.Date = input.Date.Date;
        adj.UpdateValues(GetCurrentAssetValue(asset, input.Date, input.FinanceBookId), input.NewAssetValue);
        adj.EnsureHasDifference();
        adj.DifferenceAccountId = input.DifferenceAccountId;
        adj.FinanceBookId = input.FinanceBookId;
        adj.CostCenterId = costCenterId;
        adj.Notes = input.Notes;

        await _repository.UpdateAsync(adj);
        return MapWithAsset(adj, asset);
    }

    /// <summary>Checks shared by create and update. Returns the asset and the effective cost center.</summary>
    private async Task<(Asset Asset, Guid? CostCenterId)> ValidateInputAsync(
        CreateUpdateAssetValueAdjustmentDto input, Guid companyId)
    {
        var asset = await GetAssetWithDepreciationDetailsAsync(input.AssetId);
        ValidateAssetForAdjustment(asset, companyId);
        ValidateDate(asset, input.Date, input.FinanceBookId);
        ValidateFinanceBook(asset, input.FinanceBookId);
        await ValidateDueDepreciationIsPostedAsync(asset, input.Date, input.FinanceBookId);

        // Per ERPNext PR #71727: inherit missing cost center from the Asset
        var costCenterId = input.CostCenterId.HasValue && input.CostCenterId.Value != Guid.Empty
            ? input.CostCenterId
            : asset.CostCenterId;
        await ValidateCostCenterAsync(companyId, costCenterId);
        await ValidateDifferenceAccountAsync(companyId, input.DifferenceAccountId);
        return (asset, costCenterId);
    }

    [Authorize(MyERPPermissions.AssetValueAdjustments.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var adj = await _repository.GetAsync(id);
        if (adj.Status != Core.DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        await _repository.DeleteAsync(id);
    }

    [Authorize(MyERPPermissions.AssetValueAdjustments.Edit)]
    public async Task<AssetValueAdjustmentDto> SubmitAsync(Guid id)
    {
        var adj = await _repository.GetAsync(id);
        var asset = await GetAssetWithDepreciationDetailsAsync(adj.AssetId);
        ValidateAssetForAdjustment(asset, adj.CompanyId);
        ValidateDate(asset, adj.Date, adj.FinanceBookId);
        ValidateFinanceBook(asset, adj.FinanceBookId);
        await ValidateDifferenceAccountAsync(adj.CompanyId, adj.DifferenceAccountId);
        await _postingOrchestrator.ValidatePostingPeriodAsync(adj.CompanyId, adj.Date, "AssetValueAdjustment");

        // Per ERPNext PR #71727: inherit missing cost center from Asset before posting
        if (!adj.CostCenterId.HasValue || adj.CostCenterId.Value == Guid.Empty)
        {
            adj.CostCenterId = asset.CostCenterId;
        }
        await ValidateCostCenterAsync(adj.CompanyId, adj.CostCenterId);

        // Per ERPNext PR #71724: post due depreciation entries on submit (or throw if manual booking / still unposted)
        await ValidateDueDepreciationIsPostedAsync(asset, adj.Date, adj.FinanceBookId);
        var dueEntries = AssetLifecycleManager.GetUnpostedDueDepreciationEntries(asset, adj.Date, adj.FinanceBookId);
        if (dueEntries.Count > 0)
        {
            await _lifecycleManager.PostDueDepreciationBeforeAdjustmentAsync(asset, adj.Date, adj.FinanceBookId);
            ThrowIfDueDepreciationIsUnposted(asset, adj.Date, adj.FinanceBookId);
        }

        // The value can have moved since the draft was saved (depreciation, repair, another adjustment).
        adj.UpdateValues(GetCurrentAssetValue(asset, adj.Date, adj.FinanceBookId), adj.NewAssetValue);
        adj.Submit();

        var journalEntryId = await _lifecycleManager.PostValueAdjustmentJournalEntryAsync(adj, asset);
        if (journalEntryId.HasValue)
        {
            adj.JournalEntryId = journalEntryId;
        }

        asset.ApplyValueAdjustment(adj.NewAssetValue, adj.FinanceBookId, adj.DifferenceAmount);
        await _assetRepository.UpdateAsync(asset);

        var activity = new AssetActivity(
            GuidGenerator.Create(),
            asset.Id,
            AssetActivityType.Adjusted,
            $"Asset Value Adjustment #{adj.AdjustmentNumber} submitted",
            adj.Date,
            $"Adjusted from {adj.CurrentAssetValue:N2} to {adj.NewAssetValue:N2} (Diff: {adj.DifferenceAmount:N2})",
            "AssetValueAdjustment",
            adj.Id.ToString(),
            CurrentTenant.Id);

        await _activityRepository.InsertAsync(activity);
        await _repository.UpdateAsync(adj);
        await LogDocumentActivityAsync(
            adj,
            "Submitted",
            "Draft",
            adj.Status.ToString(),
            $"Submitted Asset Value Adjustment {adj.AdjustmentNumber} ({adj.CurrentAssetValue:N2} to {adj.NewAssetValue:N2})");
        return MapWithAsset(adj, asset);
    }

    [Authorize(MyERPPermissions.AssetValueAdjustments.Edit)]
    public async Task<AssetValueAdjustmentDto> CancelAsync(Guid id)
    {
        var adj = await _repository.GetAsync(id);
        var asset = await GetAssetWithDepreciationDetailsAsync(adj.AssetId);

        // Per ERPNext PR #61459: block cancellation if asset has been disposed or split after this adjustment
        if (asset.Status is AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Capitalized)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot cancel Asset Value Adjustment because Asset {asset.AssetNumber} is {asset.Status}.");
        }

        var adjTimestamp = adj.LastModificationTime ?? adj.CreationTime;
        var assetQuery = await _assetRepository.GetQueryableAsync();
        if (assetQuery.Any(a => a.SplitFromAssetId == asset.Id && a.CreationTime >= adjTimestamp))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot cancel Asset Value Adjustment because Asset {asset.AssetNumber} was split after this adjustment.");
        }

        await _postingOrchestrator.ValidatePostingPeriodAsync(adj.CompanyId, adj.Date, "AssetValueAdjustment");
        adj.Cancel();

        if (adj.JournalEntryId.HasValue)
        {
            await _postingOrchestrator.ReverseGlForJournalEntryAsync(adj.JournalEntryId.Value);
        }

        asset.ApplyValueAdjustment(adj.CurrentAssetValue, adj.FinanceBookId, -adj.DifferenceAmount);
        await _assetRepository.UpdateAsync(asset);

        var activity = new AssetActivity(
            GuidGenerator.Create(),
            asset.Id,
            AssetActivityType.Adjusted,
            $"Asset Value Adjustment #{adj.AdjustmentNumber} cancelled",
            DateTime.UtcNow,
            $"Reversed difference of {adj.DifferenceAmount:N2}. Value: {asset.ValueAfterDepreciation:N2}",
            "AssetValueAdjustment",
            adj.Id.ToString(),
            CurrentTenant.Id);

        await _activityRepository.InsertAsync(activity);
        await _repository.UpdateAsync(adj);
        await LogDocumentActivityAsync(
            adj,
            "Cancelled",
            "Submitted",
            adj.Status.ToString(),
            $"Cancelled Asset Value Adjustment {adj.AdjustmentNumber}");
        return MapWithAsset(adj, asset);
    }

    private async Task LogDocumentActivityAsync(
        AssetValueAdjustment adj,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        var id = LazyServiceProvider?.LazyGetService<Volo.Abp.Guids.IGuidGenerator>()?.Create() ?? Guid.NewGuid();
        var userId = LazyServiceProvider?.LazyGetService<Volo.Abp.Users.ICurrentUser>()?.Id;
        var tenantId = LazyServiceProvider?.LazyGetService<Volo.Abp.MultiTenancy.ICurrentTenant>()?.Id;
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            id,
            "AssetValueAdjustment",
            adj.Id,
            action,
            adj.CompanyId,
            adj.AdjustmentNumber,
            fromStatus,
            toStatus,
            userId,
            description,
            tenantId));
    }

    private async Task<Asset> GetAssetWithDepreciationDetailsAsync(Guid assetId)
    {
        var withDetails = await _assetRepository.WithDetailsAsync(a => a.DepreciationDetails, a => a.DepreciationSchedule);
        return withDetails?.FirstOrDefault(a => a.Id == assetId)
            ?? await _assetRepository.GetAsync(assetId);
    }

    /// <summary>
    /// Per ERPNext PR #71724: when automatic depreciation booking is disabled in Accounts Settings,
    /// reject saving/submitting an Asset Value Adjustment while unposted depreciation rows are due
    /// on or before the adjustment date.
    /// </summary>
    private async Task ValidateDueDepreciationIsPostedAsync(Asset asset, DateTime adjustmentDate, Guid? financeBookId)
    {
        var settingsRepo = LazyServiceProvider?.LazyGetService<IRepository<Accounting.Entities.AccountsSettings, Guid>>();
        if (settingsRepo == null)
            return;

        var settingsQuery = await settingsRepo.GetQueryableAsync();
        var settings = settingsQuery?.FirstOrDefault();
        if (settings is { BookAssetDepreciationEntryAutomatically: false })
        {
            ThrowIfDueDepreciationIsUnposted(asset, adjustmentDate, financeBookId);
        }
    }

    private static void ThrowIfDueDepreciationIsUnposted(Asset asset, DateTime adjustmentDate, Guid? financeBookId)
    {
        var dueEntries = AssetLifecycleManager.GetUnpostedDueDepreciationEntries(asset, adjustmentDate, financeBookId);
        if (dueEntries.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("title", "Unposted Depreciation")
                .WithData("detail", $"Post the depreciation entries of Asset {asset.AssetName} due on or before {adjustmentDate:yyyy-MM-dd} first.");
        }
    }

    private static decimal GetDueDepreciation(Asset asset, DateTime date, Guid? financeBookId) =>
        AssetLifecycleManager.GetUnpostedDueDepreciationEntries(asset, date, financeBookId)
            .Sum(r => r.DepreciationAmount);

    /// <summary>Per ERPNext PR #71724: book value less the depreciation due by the date but not posted yet.</summary>
    private static decimal GetCurrentAssetValue(Asset asset, DateTime date, Guid? financeBookId)
    {
        var bookValue = asset.DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == financeBookId)?.ValueAfterDepreciation
            ?? asset.ValueAfterDepreciation;
        return Math.Round(bookValue - GetDueDepreciation(asset, date, financeBookId), 2, MidpointRounding.AwayFromZero);
    }

    private AssetValueAdjustmentDto MapWithAsset(AssetValueAdjustment adjustment, Asset asset)
    {
        var dto = _mapper.Map(adjustment);
        dto.AssetName = asset.AssetName;
        dto.AssetNumber = asset.AssetNumber;
        return dto;
    }

    private async Task FillAssetNamesAsync(IReadOnlyCollection<AssetValueAdjustmentDto> adjustments)
    {
        var assetIds = adjustments.Select(a => a.AssetId).Distinct().ToList();
        if (assetIds.Count == 0)
            return;

        var assets = (await AsyncExecuter.ToListAsync((await _assetRepository.GetQueryableAsync())
                .Where(a => assetIds.Contains(a.Id))
                .Select(a => new { a.Id, a.AssetName, a.AssetNumber })))
            .ToDictionary(a => a.Id);
        foreach (var adjustment in adjustments)
        {
            if (assets.TryGetValue(adjustment.AssetId, out var asset))
            {
                adjustment.AssetName = asset.AssetName;
                adjustment.AssetNumber = asset.AssetNumber;
            }
        }
    }

    /// <summary>Per ERPNext <c>AssetValueAdjustment.validate_date</c>.</summary>
    private static void ValidateDate(Asset asset, DateTime date, Guid? financeBookId)
    {
        if (date.Date < asset.PurchaseDate.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Asset Value Adjustment cannot be posted before the asset's purchase date {asset.PurchaseDate:yyyy-MM-dd}.");
        }

        var lastDepreciation = asset.GetLastBookedDepreciationDate(financeBookId);
        if (lastDepreciation.HasValue && date.Date < lastDepreciation.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Asset Value Adjustment cannot be posted before the last depreciation entry dated {lastDepreciation.Value:yyyy-MM-dd}.");
        }
    }

    /// <summary>
    /// Per ERPNext PR #70525: Asset Value Adjustment requires a submitted, non-disposed asset
    /// belonging to the same company.
    /// </summary>
    private static void ValidateAssetForAdjustment(Asset asset, Guid companyId)
    {
        if (asset.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetCompanyMismatch)
                .WithData("assetName", asset.AssetName);
        }

        if (asset.Status == AssetStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Asset {asset.AssetName} must be submitted before value adjustment.");
        }

        if (asset.Status is AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Capitalized or AssetStatus.Cancelled
            || asset.DisposalDate.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Asset {asset.AssetName} is in {asset.Status} status and cannot be adjusted.");
        }
    }

    private static void ValidateFinanceBook(Asset asset, Guid? financeBookId)
    {
        if (!asset.CalculateDepreciation)
            return;

        if (financeBookId.HasValue)
        {
            if (!asset.DepreciationDetails.Any(d => d.FinanceBookId == financeBookId.Value))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Selected Finance Book does not exist on the Asset.");
            }
        }
        else if (asset.DepreciationDetails.Any(d => d.FinanceBookId.HasValue))
        {
            // Without a book only the matching row would change, while the entry applies to every book.
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Select a Finance Book, as Asset {asset.AssetName} has named finance books.");
        }
    }

    private async Task ValidateDifferenceAccountAsync(Guid companyId, Guid differenceAccountId)
    {
        var account = differenceAccountId == Guid.Empty
            ? null
            : await LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.Account, Guid>>()!
                .FindAsync(differenceAccountId);
        if (account == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Difference Account is required for Asset Value Adjustment.");
        }

        if (companyId != Guid.Empty && account.CompanyId != Guid.Empty && account.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("accountCompany", account.CompanyId)
                .WithData("documentCompany", companyId);
        }
        if (account.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                .WithData("accountCode", account.AccountCode)
                .WithData("accountName", account.AccountName);
        }
    }

    private async Task ValidateCostCenterAsync(Guid companyId, Guid? costCenterId)
    {
        if (!costCenterId.HasValue || costCenterId.Value == Guid.Empty || LazyServiceProvider == null)
            return;

        var ccRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Accounting.Entities.CostCenter, Guid>>();
        if (ccRepo == null)
            return;

        var cc = await ccRepo.FindAsync(costCenterId.Value)
            ?? (await ccRepo.GetQueryableAsync())?.FirstOrDefault(c => c.Id == costCenterId.Value);
        if (cc == null)
            return;

        if (companyId != Guid.Empty && cc.CompanyId != Guid.Empty && cc.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("costCenterCompany", cc.CompanyId)
                .WithData("documentCompany", companyId);
        }
        if (cc.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
        }
    }
}
