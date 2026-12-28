using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting.DomainServices;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Permissions;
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

    public async Task<PagedResultDto<AssetValueAdjustmentDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var totalCount = await AsyncExecuter.CountAsync(query);
        var items = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(a => a.Date)
                .Skip(input.SkipCount)
                .Take(input.MaxResultCount));

        var dtos = items.Select(_mapper.Map).ToList();
        var assetIds = dtos.Select(d => d.AssetId).Distinct().ToList();
        if (assetIds.Count > 0)
        {
            var assets = await _assetRepository.GetListAsync(a => assetIds.Contains(a.Id));
            var nameMap = assets.ToDictionary(a => a.Id, a => a.AssetName);
            foreach (var dto in dtos)
            {
                if (nameMap.TryGetValue(dto.AssetId, out var name))
                {
                    dto.AssetName = name;
                }
            }
        }

        return new PagedResultDto<AssetValueAdjustmentDto>(totalCount, dtos);
    }

    public async Task<AssetValueAdjustmentDto> GetAsync(Guid id)
    {
        var adj = await _repository.GetAsync(id);
        var dto = _mapper.Map(adj);
        var asset = await _assetRepository.FindAsync(adj.AssetId);
        dto.AssetName = asset?.AssetName;
        return dto;
    }

    [Authorize(MyERPPermissions.AssetValueAdjustments.Create)]
    public async Task<AssetValueAdjustmentDto> CreateAsync(CreateUpdateAssetValueAdjustmentDto input)
    {
        var asset = await GetAssetWithDepreciationDetailsAsync(input.AssetId);
        ValidateAssetForAdjustment(asset, input.CompanyId);
        ValidateDate(asset, input.Date, input.FinanceBookId);
        ValidateFinanceBook(asset, input.FinanceBookId);
        await ValidateDueDepreciationIsPostedAsync(asset, input.Date, input.FinanceBookId);

        // Per ERPNext PR #71727: inherit missing cost center from the Asset
        var effectiveCostCenterId = (input.CostCenterId.HasValue && input.CostCenterId.Value != Guid.Empty)
            ? input.CostCenterId
            : asset.CostCenterId;

        await ValidateCostCenterAsync(input.CompanyId, effectiveCostCenterId);
        await ValidateDifferenceAccountAsync(input.CompanyId, input.DifferenceAccountId);

        // Per ERPNext PR #71724: deduct unposted due depreciation when computing current asset value
        var dueDepreciation = AssetLifecycleManager
            .GetUnpostedDueDepreciationEntries(asset, input.Date, input.FinanceBookId)
            .Sum(r => r.DepreciationAmount);
        var currentVal = input.CurrentAssetValue > 0
            ? input.CurrentAssetValue
            : Math.Max(0m, Math.Round(GetCurrentAssetValue(asset, input.FinanceBookId) - dueDepreciation, 2, MidpointRounding.AwayFromZero));

        var adjNumber = $"AS-ADJ-{DateTime.UtcNow:yyyyMMdd}-{GuidGenerator.Create().ToString()[..6].ToUpper()}";
        var adj = new AssetValueAdjustment(
            GuidGenerator.Create(),
            adjNumber,
            input.CompanyId,
            input.AssetId,
            input.Date,
            currentVal,
            input.NewAssetValue,
            input.DifferenceAccountId,
            input.FinanceBookId,
            effectiveCostCenterId,
            CurrentTenant.Id)
        {
            Notes = input.Notes,
        };

        await _repository.InsertAsync(adj);
        var dto = _mapper.Map(adj);
        dto.AssetName = asset.AssetName;
        return dto;
    }

    [Authorize(MyERPPermissions.AssetValueAdjustments.Edit)]
    public async Task<AssetValueAdjustmentDto> UpdateAsync(Guid id, CreateUpdateAssetValueAdjustmentDto input)
    {
        var adj = await _repository.GetAsync(id);
        if (adj.Status != Core.DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var asset = await GetAssetWithDepreciationDetailsAsync(input.AssetId);
        ValidateAssetForAdjustment(asset, adj.CompanyId);
        ValidateDate(asset, input.Date, input.FinanceBookId);
        ValidateFinanceBook(asset, input.FinanceBookId);
        await ValidateDueDepreciationIsPostedAsync(asset, input.Date, input.FinanceBookId);

        // Per ERPNext PR #71727: inherit missing cost center from the Asset
        var effectiveCostCenterId = (input.CostCenterId.HasValue && input.CostCenterId.Value != Guid.Empty)
            ? input.CostCenterId
            : asset.CostCenterId;

        await ValidateCostCenterAsync(adj.CompanyId, effectiveCostCenterId);
        await ValidateDifferenceAccountAsync(adj.CompanyId, input.DifferenceAccountId);

        adj.Date = input.Date;
        adj.UpdateValues(input.CurrentAssetValue, input.NewAssetValue);
        adj.DifferenceAccountId = input.DifferenceAccountId;
        adj.FinanceBookId = input.FinanceBookId;
        adj.CostCenterId = effectiveCostCenterId;
        adj.Notes = input.Notes;

        await _repository.UpdateAsync(adj);
        var dto = _mapper.Map(adj);
        dto.AssetName = asset.AssetName;
        return dto;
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

        // Per ERPNext PR #71727: inherit missing cost center from Asset before posting
        if (!adj.CostCenterId.HasValue || adj.CostCenterId.Value == Guid.Empty)
        {
            adj.CostCenterId = asset.CostCenterId;
        }

        await ValidateCostCenterAsync(adj.CompanyId, adj.CostCenterId);
        await ValidateDifferenceAccountAsync(adj.CompanyId, adj.DifferenceAccountId);
        if (_postingOrchestrator != null)
        {
            await _postingOrchestrator.ValidatePostingPeriodAsync(adj.CompanyId, adj.Date, "AssetValueAdjustment");
        }

        // Per ERPNext PR #71724: post due depreciation entries on submit (or throw if manual booking / still unposted)
        await ValidateDueDepreciationIsPostedAsync(asset, adj.Date, adj.FinanceBookId);
        var dueEntries = AssetLifecycleManager.GetUnpostedDueDepreciationEntries(asset, adj.Date, adj.FinanceBookId);
        if (dueEntries.Count > 0)
        {
            await _lifecycleManager.PostDueDepreciationBeforeAdjustmentAsync(asset, adj.Date, adj.FinanceBookId);
            ThrowIfDueDepreciationIsUnposted(asset, adj.Date, adj.FinanceBookId);
        }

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
        var dto = _mapper.Map(adj);
        dto.AssetName = asset.AssetName;
        return dto;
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

        if (_postingOrchestrator != null)
        {
            await _postingOrchestrator.ValidatePostingPeriodAsync(adj.CompanyId, adj.Date, "AssetValueAdjustment");
        }

        adj.Cancel();

        if (adj.JournalEntryId.HasValue && _postingOrchestrator != null)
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
            $"Reverted back to {adj.CurrentAssetValue:N2}",
            "AssetValueAdjustment",
            adj.Id.ToString(),
            CurrentTenant.Id);

        await _activityRepository.InsertAsync(activity);
        await _repository.UpdateAsync(adj);
        var dto = _mapper.Map(adj);
        dto.AssetName = asset.AssetName;
        return dto;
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

    private static decimal GetCurrentAssetValue(Asset asset, Guid? financeBookId)
    {
        if (financeBookId.HasValue)
        {
            var detail = asset.DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == financeBookId.Value);
            if (detail != null) return detail.ValueAfterDepreciation;
        }
        return asset.ValueAfterDepreciation;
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
        if (!asset.CalculateDepreciation || asset.DepreciationDetails.Count == 0)
            return;

        if (financeBookId.HasValue)
        {
            if (!asset.DepreciationDetails.Any(d => d.FinanceBookId == financeBookId.Value))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Selected Finance Book does not exist on the Asset.");
            }
        }
        else if (asset.DepreciationDetails.All(d => d.FinanceBookId.HasValue))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please select a Finance Book, as the Asset only has named finance books.");
        }
    }

    /// <summary>
    /// Per ERPNext asset_value_adjustment.py validate_date: adjustment date cannot precede the
    /// asset's purchase date or the last booked depreciation entry for the selected finance book.
    /// </summary>
    private static void ValidateDate(Asset asset, DateTime adjustmentDate, Guid? financeBookId)
    {
        if (adjustmentDate.Date < asset.PurchaseDate.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("title", "Incorrect Date")
                .WithData("detail", $"Asset Value Adjustment cannot be posted before Asset's purchase date {asset.PurchaseDate:yyyy-MM-dd}.");
        }

        var lastBookedDate = asset.DepreciationSchedule
            .Where(s => s.IsBooked && (!financeBookId.HasValue || s.FinanceBookId == financeBookId.Value))
            .Select(s => (DateTime?)s.ScheduleDate)
            .Max();
        if (lastBookedDate.HasValue && adjustmentDate.Date < lastBookedDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("title", "Incorrect Date")
                .WithData("detail", $"Asset Value Adjustment cannot be posted before the last depreciation entry dated {lastBookedDate.Value:yyyy-MM-dd}.");
        }
    }

    private async Task ValidateDifferenceAccountAsync(Guid companyId, Guid? differenceAccountId)
    {
        if (!differenceAccountId.HasValue || differenceAccountId.Value == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Difference Account is required for Asset Value Adjustment.");
        }

        if (LazyServiceProvider == null)
            return;

        var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.Account, Guid>>();
        if (accountRepo == null)
            return;

        var account = await accountRepo.FindAsync(differenceAccountId.Value)
            ?? (await accountRepo.GetQueryableAsync())?.FirstOrDefault(a => a.Id == differenceAccountId.Value);
        if (account == null)
            return;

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
