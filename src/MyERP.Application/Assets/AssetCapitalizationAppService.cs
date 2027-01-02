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

[Authorize(MyERPPermissions.AssetCapitalizations.Default)]
public class AssetCapitalizationAppService : ApplicationService, IAssetCapitalizationAppService
{
    private readonly IRepository<AssetCapitalization, Guid> _repository;
    private readonly IRepository<Asset, Guid> _assetRepository;
    private readonly IRepository<AssetActivity, Guid> _activityRepository;
    private readonly AssetCapitalizationMapper _mapper;
    private readonly AssetCapitalizationPostingService _postingService;
    private readonly DocumentPostingOrchestrator _postingOrchestrator;

    public AssetCapitalizationAppService(
        IRepository<AssetCapitalization, Guid> repository,
        IRepository<Asset, Guid> assetRepository,
        IRepository<AssetActivity, Guid> activityRepository,
        AssetCapitalizationMapper mapper,
        AssetCapitalizationPostingService postingService,
        DocumentPostingOrchestrator postingOrchestrator)
    {
        _repository = repository;
        _assetRepository = assetRepository;
        _activityRepository = activityRepository;
        _mapper = mapper;
        _postingService = postingService;
        _postingOrchestrator = postingOrchestrator;
    }

    public async Task<PagedResultDto<AssetCapitalizationDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<AssetCapitalizationStatus>(input.Status, ignoreCase: true, out var status))
            query = query.Where(x => x.Status == status);

        if (input.FromDate.HasValue)
            query = query.Where(x => x.PostingDate >= input.FromDate.Value.Date);

        if (input.ToDate.HasValue)
            query = query.Where(x => x.PostingDate < input.ToDate.Value.Date.AddDays(1));

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var term = input.Filter.Trim().ToLower();
            query = query.Where(x =>
                x.CapitalizationNumber.ToLower().Contains(term)
                || (x.TargetAssetName != null && x.TargetAssetName.ToLower().Contains(term)));
        }

        var totalCount = await AsyncExecuter.CountAsync(query);
        var items = await AsyncExecuter.ToListAsync(
            query.OrderByDescending(x => x.PostingDate)
                .Skip(input.SkipCount)
                .Take(input.MaxResultCount));

        return new PagedResultDto<AssetCapitalizationDto>(totalCount, items.Select(_mapper.Map).ToList());
    }

    public async Task<AssetCapitalizationDto> GetAsync(Guid id)
    {
        var cap = (await _repository.WithDetailsAsync(c => c.ConsumedAssets)).First(c => c.Id == id);
        return _mapper.Map(cap);
    }

    [Authorize(MyERPPermissions.AssetCapitalizations.Create)]
    public async Task<AssetCapitalizationDto> CreateAsync(CreateUpdateAssetCapitalizationDto input)
    {
        var targetAsset = await _assetRepository.GetAsync(input.TargetAssetId);
        if (targetAsset.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetCompanyMismatch)
                .WithData("assetName", targetAsset.AssetName);
        }
        if (targetAsset.Status is AssetStatus.Sold or AssetStatus.Scrapped)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetCannotBeMoved)
                .WithData("assetName", targetAsset.AssetName)
                .WithData("status", targetAsset.Status.ToString());
        }

        if (input.StockItems != null && input.StockItems.Any())
        {
            var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
            await itemValidation.ValidateItemsForTransactionAsync(input.StockItems.Select(i => i.ItemId).ToArray());
        }

        if (input.ConsumedAssets != null)
        {
            foreach (var ca in input.ConsumedAssets)
            {
                if (ca.AssetId == input.TargetAssetId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ConsumedAssetCannotBeTargetAsset);
                }
                var consumedAsset = await _assetRepository.GetAsync(ca.AssetId);
                if (consumedAsset.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.AssetCompanyMismatch)
                        .WithData("assetName", consumedAsset.AssetName);
                }
                // Per ERPNext asset_capitalization.py validate_consumed_asset_item: a Draft asset has
                // no real value/depreciation schedule to consume, and one already Capitalized has
                // already been consumed into a different target — allowing either here would let the
                // same underlying value get capitalized twice, or a phantom asset capitalized once.
                if (consumedAsset.Status is AssetStatus.Sold or AssetStatus.Scrapped
                    or AssetStatus.Draft or AssetStatus.Capitalized or AssetStatus.Cancelled)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.AssetCannotBeMoved)
                        .WithData("assetName", consumedAsset.AssetName)
                        .WithData("status", consumedAsset.Status.ToString());
                }
            }
        }

        await ValidateStockItemWarehousesAsync(input.CompanyId, input.StockItems?.Select(i => i.WarehouseId));

        var capNumber = $"AS-CAP-{MalaysiaTime.Now:yyyyMMdd}-{GuidGenerator.Create().ToShortCode()}";
        var cap = new AssetCapitalization(
            GuidGenerator.Create(),
            input.CompanyId,
            capNumber,
            input.PostingDate,
            input.TargetAssetId,
            CurrentTenant.Id)
        {
            TargetAssetName = string.IsNullOrWhiteSpace(input.TargetAssetName) ? targetAsset.AssetName : input.TargetAssetName,
        };

        if (input.StockItems != null)
        {
            foreach (var item in input.StockItems)
            {
                cap.AddStockItem(item.ItemId, item.ItemName, item.Qty, item.Rate, item.WarehouseId);
            }
        }

        if (input.ServiceItems != null)
        {
            foreach (var item in input.ServiceItems)
            {
                cap.AddServiceItem(item.ItemId, item.ItemName, item.Amount, item.ExpenseAccountId);
            }
        }

        if (input.ConsumedAssets != null)
        {
            foreach (var item in input.ConsumedAssets)
            {
                cap.AddConsumedAsset(item.AssetId, item.AssetName, item.CurrentValue);
            }
        }

        await _repository.InsertAsync(cap);
        await LogDocumentActivityAsync(cap, "Created", string.Empty, cap.Status.ToString(), $"Created Asset Capitalization {cap.CapitalizationNumber}");
        return _mapper.Map(cap);
    }

    [Authorize(MyERPPermissions.AssetCapitalizations.Edit)]
    public async Task<AssetCapitalizationDto> UpdateAsync(Guid id, CreateUpdateAssetCapitalizationDto input)
    {
        var cap = (await _repository.WithDetailsAsync(c => c.ConsumedAssets))
            .FirstOrDefault(c => c.Id == id)
            ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound);
        if (cap.Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var targetAsset = await _assetRepository.GetAsync(input.TargetAssetId);
        if (targetAsset.CompanyId != cap.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetCompanyMismatch)
                .WithData("assetName", targetAsset.AssetName);
        }
        if (targetAsset.Status is AssetStatus.Sold or AssetStatus.Scrapped)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetCannotBeMoved)
                .WithData("assetName", targetAsset.AssetName)
                .WithData("status", targetAsset.Status.ToString());
        }

        if (input.ConsumedAssets != null)
        {
            foreach (var ca in input.ConsumedAssets)
            {
                if (ca.AssetId == input.TargetAssetId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ConsumedAssetCannotBeTargetAsset);
                }
                var consumedAsset = await _assetRepository.GetAsync(ca.AssetId);
                if (consumedAsset.CompanyId != cap.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.AssetCompanyMismatch)
                        .WithData("assetName", consumedAsset.AssetName);
                }
                if (consumedAsset.Status is AssetStatus.Sold or AssetStatus.Scrapped
                    or AssetStatus.Draft or AssetStatus.Capitalized or AssetStatus.Cancelled)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.AssetCannotBeMoved)
                        .WithData("assetName", consumedAsset.AssetName)
                        .WithData("status", consumedAsset.Status.ToString());
                }
            }
        }

        await ValidateStockItemWarehousesAsync(cap.CompanyId, input.StockItems?.Select(i => i.WarehouseId));

        cap.PostingDate = input.PostingDate;
        cap.TargetAssetId = input.TargetAssetId;
        cap.TargetAssetName = input.TargetAssetName;

        if (input.StockItems != null || input.ServiceItems != null || input.ConsumedAssets != null)
        {
            cap.ClearItems();
            if (input.StockItems != null)
            {
                foreach (var item in input.StockItems)
                {
                    cap.AddStockItem(item.ItemId, item.ItemName, item.Qty, item.Rate, item.WarehouseId);
                }
            }
            if (input.ServiceItems != null)
            {
                foreach (var item in input.ServiceItems)
                {
                    cap.AddServiceItem(item.ItemId, item.ItemName, item.Amount, item.ExpenseAccountId);
                }
            }
            if (input.ConsumedAssets != null)
            {
                foreach (var item in input.ConsumedAssets)
                {
                    cap.AddConsumedAsset(item.AssetId, item.AssetName, item.CurrentValue);
                }
            }
        }

        await _repository.UpdateAsync(cap);
        return _mapper.Map(cap);
    }

    private async Task ValidateStockItemWarehousesAsync(Guid companyId, System.Collections.Generic.IEnumerable<Guid?>? rawWarehouseIds)
    {
        if (rawWarehouseIds == null) return;

        var warehouseIds = rawWarehouseIds
            .Where(w => w.HasValue && w.Value != Guid.Empty)
            .Select(w => w!.Value)
            .Distinct()
            .ToList();
        if (warehouseIds.Count == 0) return;

        var whRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
        if (whRepo == null) return;

        foreach (var warehouseId in warehouseIds)
        {
            var warehouse = await whRepo.FindAsync(warehouseId)
                ?? (await whRepo.GetQueryableAsync()).FirstOrDefault(w => w.Id == warehouseId);
            if (warehouse == null) continue;

            // Per ERPNext PR #65938: stock item warehouse must belong to the capitalization's company
            if (companyId != Guid.Empty && warehouse.CompanyId != Guid.Empty && warehouse.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("warehouseCompany", warehouse.CompanyId)
                    .WithData("capitalizationCompany", companyId);
            }

            // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
            if (warehouse.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group warehouse '{warehouse.Name}' cannot be used in stock transactions.");
            }
        }
    }

    [Authorize(MyERPPermissions.AssetCapitalizations.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var cap = await _repository.GetAsync(id);
        if (cap.Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        await _repository.DeleteAsync(id);
    }

    [Authorize(MyERPPermissions.AssetCapitalizations.Edit)]
    public async Task<AssetCapitalizationDto> SubmitAsync(Guid id)
    {
        // Plain GetAsync never loaded StockItems/ServiceItems/ConsumedAssets (no AutoInclude
        // configured on those navigations) — SubmitAsync's own item-count guard right below always
        // saw them as empty and threw DocumentMustHaveItems for every capitalization, regardless of
        // its real content. Submitting one had never actually worked.
        var cap = (await _repository.WithDetailsAsync(c => c.ConsumedAssets)).First(c => c.Id == id);
        if (cap.Status != AssetCapitalizationStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!cap.StockItems.Any() && !cap.ServiceItems.Any() && !cap.ConsumedAssets.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        if (_postingOrchestrator != null)
        {
            await _postingOrchestrator.ValidatePostingPeriodAsync(cap.CompanyId, cap.PostingDate, "AssetCapitalization");
        }

        // Re-validate target & consumed asset lifecycle at Submit time (prevents double-consumption across concurrent drafts)
        var targetAsset = await _assetRepository.FindAsync(cap.TargetAssetId);
        if (targetAsset != null && targetAsset.Status is AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Capitalized or AssetStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Target asset '{targetAsset.AssetName}' cannot be capitalized in status {targetAsset.Status}.");
        }

        var loadedConsumedAssets = new List<(AssetCapitalizationAsset Row, Asset Asset)>();
        foreach (var consumedRow in cap.ConsumedAssets)
        {
            var consumedAsset = await _assetRepository.FindAsync(consumedRow.AssetId);
            if (consumedAsset != null)
            {
                if (consumedAsset.Status is AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Capitalized or AssetStatus.Cancelled)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                        .WithData("detail", $"Consumed asset '{consumedAsset.AssetName}' is already {consumedAsset.Status} and cannot be consumed again.");
                }
                loadedConsumedAssets.Add((consumedRow, consumedAsset));
            }
        }

        cap.Submit();

        if (targetAsset != null)
        {
            // Consumes stock items for real (StockLedgerEntry per item) and posts GL, returning the
            // total recomputed at true stock-consumption cost — applied to the target asset's book
            // value below instead of the row-level estimate so GL and asset value stay consistent.
            var (journalEntryId, postedTotal) = await _postingService.PostAsync(cap, targetAsset);
            if (journalEntryId.HasValue)
            {
                cap.JournalEntryId = journalEntryId;
                cap.TotalCapitalizedAmount = postedTotal;
            }

            targetAsset.ApplyRepairCapitalization(cap.TotalCapitalizedAmount, 0);
            await _assetRepository.UpdateAsync(targetAsset);

            var activity = new AssetActivity(
                GuidGenerator.Create(),
                targetAsset.Id,
                AssetActivityType.Capitalized,
                $"Asset Capitalization #{cap.CapitalizationNumber} submitted",
                cap.PostingDate,
                $"Capitalized amount: {cap.TotalCapitalizedAmount:N2}",
                "AssetCapitalization",
                cap.Id.ToString(),
                CurrentTenant.Id);

            await _activityRepository.InsertAsync(activity);
        }

        // Mark consumed assets as capitalized (ERPNext commit 2391c859b2 / a121c30b56)
        foreach (var (_, consumedAsset) in loadedConsumedAssets)
        {
            consumedAsset.MarkAsCapitalized(cap.PostingDate);
            await _assetRepository.UpdateAsync(consumedAsset);

            var activity = new AssetActivity(
                GuidGenerator.Create(),
                consumedAsset.Id,
                AssetActivityType.Capitalized,
                $"Asset consumed in Capitalization #{cap.CapitalizationNumber}",
                cap.PostingDate,
                $"Consumed into target asset {targetAsset?.AssetName ?? cap.TargetAssetName}",
                "AssetCapitalization",
                cap.Id.ToString(),
                CurrentTenant.Id);
            await _activityRepository.InsertAsync(activity);
        }

        await _repository.UpdateAsync(cap);
        await LogDocumentActivityAsync(
            cap,
            "Submitted",
            "Draft",
            cap.Status.ToString(),
            $"Submitted Asset Capitalization {cap.CapitalizationNumber} (Total: {cap.TotalCapitalizedAmount:N2})");
        return _mapper.Map(cap);
    }

    [Authorize(MyERPPermissions.AssetCapitalizations.Edit)]
    public async Task<AssetCapitalizationDto> CancelAsync(Guid id)
    {
        // StockItems is a computed view over _items (configured with AutoInclude and Ignored in EF Core);
        // passing it to WithDetailsAsync throws InvalidOperationException on EF Core.
        var cap = (await _repository.WithDetailsAsync(c => c.ConsumedAssets)).First(c => c.Id == id);
        if (cap.Status != AssetCapitalizationStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (_postingOrchestrator != null)
        {
            await _postingOrchestrator.ValidatePostingPeriodAsync(cap.CompanyId, cap.PostingDate, "AssetCapitalization");
        }

        // ERPNext before_cancel: cannot cancel capitalization once target asset has been disposed
        var targetAsset = await _assetRepository.FindAsync(cap.TargetAssetId);
        if (targetAsset != null && targetAsset.Status is AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Capitalized)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Cannot cancel Asset Capitalization because target asset '{targetAsset.AssetName}' is already {targetAsset.Status}.");
        }

        cap.Cancel();

        if (cap.JournalEntryId.HasValue && _postingOrchestrator != null)
        {
            await _postingOrchestrator.ReverseGlForJournalEntryAsync(cap.JournalEntryId.Value);
        }

        // Always reverse stock consumption even when JournalEntryId is null (e.g. zero-value stock capitalization)
        if (cap.StockItems.Any())
        {
            await _postingService.ReverseStockAsync(cap, CurrentTenant.Id);
        }

        if (targetAsset != null)
        {
            targetAsset.ApplyRepairCapitalization(-1 * cap.TotalCapitalizedAmount, 0);
            await _assetRepository.UpdateAsync(targetAsset);

            var activity = new AssetActivity(
                GuidGenerator.Create(),
                targetAsset.Id,
                AssetActivityType.Capitalized,
                $"Asset Capitalization #{cap.CapitalizationNumber} cancelled",
                DateTime.UtcNow,
                $"Reverted capitalization of {cap.TotalCapitalizedAmount:N2}",
                "AssetCapitalization",
                cap.Id.ToString(),
                CurrentTenant.Id);

            await _activityRepository.InsertAsync(activity);
        }

        // Restore consumed assets (ERPNext commit 2391c859b2 / a121c30b56)
        foreach (var consumedRow in cap.ConsumedAssets)
        {
            var consumedAsset = await _assetRepository.FindAsync(consumedRow.AssetId);
            if (consumedAsset != null)
            {
                consumedAsset.RestoreFromCapitalization();
                await _assetRepository.UpdateAsync(consumedAsset);

                var activity = new AssetActivity(
                    GuidGenerator.Create(),
                    consumedAsset.Id,
                    AssetActivityType.Capitalized,
                    $"Asset consumption reverted (Capitalization #{cap.CapitalizationNumber} cancelled)",
                    DateTime.UtcNow,
                    $"Restored from target asset {targetAsset?.AssetName ?? cap.TargetAssetName}",
                    "AssetCapitalization",
                    cap.Id.ToString(),
                    CurrentTenant.Id);
                await _activityRepository.InsertAsync(activity);
            }
        }

        await _repository.UpdateAsync(cap);
        await LogDocumentActivityAsync(cap, "Cancelled", "Submitted", cap.Status.ToString(), $"Cancelled Asset Capitalization {cap.CapitalizationNumber}");
        return _mapper.Map(cap);
    }

    private async Task LogDocumentActivityAsync(
        AssetCapitalization cap,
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
            "AssetCapitalization",
            cap.Id,
            action,
            cap.CompanyId,
            cap.CapitalizationNumber,
            fromStatus,
            toStatus,
            userId,
            description,
            tenantId));
    }
}
