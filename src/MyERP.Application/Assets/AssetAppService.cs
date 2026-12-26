using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Permissions;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Assets;

[Authorize(MyERPPermissions.Assets.Default)]
public class AssetAppService : ApplicationService, IAssetAppService
{
    private readonly IRepository<Asset, Guid> _assetRepository;
    private readonly IRepository<AssetCategory, Guid> _categoryRepository;
    private readonly IRepository<AssetActivity, Guid> _activityRepository;
    private readonly IRepository<Location, Guid> _locationRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly AssetLifecycleManager _lifecycleManager;
    private readonly AssetMapper _assetMapper;
    private readonly AssetCategoryMapper _categoryMapper;

    public AssetAppService(
        IRepository<Asset, Guid> assetRepository,
        IRepository<AssetCategory, Guid> categoryRepository,
        IRepository<AssetActivity, Guid> activityRepository,
        IRepository<Location, Guid> locationRepository,
        IDocumentNumberGenerator numberGenerator,
        AssetLifecycleManager lifecycleManager,
        AssetMapper assetMapper,
        AssetCategoryMapper categoryMapper)
    {
        _assetRepository = assetRepository;
        _categoryRepository = categoryRepository;
        _activityRepository = activityRepository;
        _locationRepository = locationRepository;
        _numberGenerator = numberGenerator;
        _lifecycleManager = lifecycleManager;
        _assetMapper = assetMapper;
        _categoryMapper = categoryMapper;
    }

    /// <summary>Resolves LocationId to the Location master's name for the denormalized display field.</summary>
    private async Task<string?> ResolveLocationNameAsync(Guid? locationId, string? fallback)
    {
        if (!locationId.HasValue) return fallback;
        var location = await _locationRepository.FindAsync(locationId.Value);
        return location?.LocationName ?? fallback;
    }

    public async Task<AssetDto> GetAsync(Guid id)
    {
        var asset = await _assetRepository.GetAsync(id, includeDetails: true);
        return _assetMapper.Map(asset);
    }

    public async Task<PagedResultDto<AssetDto>> GetListAsync(GetAssetListDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid)
                .WithData("detail", "From Date cannot be greater than To Date.");
        }

        var query = await _assetRepository.GetQueryableAsync();

        if (input.Status.HasValue)
            query = query.Where(a => a.Status == input.Status.Value);
        if (input.CompanyId.HasValue)
            query = query.Where(a => a.CompanyId == input.CompanyId.Value);
        if (input.AssetCategoryId.HasValue)
            query = query.Where(a => a.AssetCategoryId == input.AssetCategoryId.Value);
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            query = query.Where(a => a.PurchaseDate >= fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            query = query.Where(a => a.PurchaseDate < toDateExclusive);
        }
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter;
            query = query.Where(a =>
                a.AssetName.Contains(filter) ||
                a.AssetNumber.Contains(filter));
        }

        var totalCount = await AsyncExecuter.CountAsync(query);
        query = SortingHelper.ApplySorting(query, input.Sorting,
            q => q.OrderByDescending(a => a.CreationTime),
            ("assetNumber", a => a.AssetNumber),
            ("assetName", a => a.AssetName),
            ("purchaseDate", a => a.PurchaseDate),
            ("purchaseAmount", a => a.PurchaseAmount));

        var items = await AsyncExecuter.ToListAsync(
            query.Skip(input.SkipCount).Take(input.MaxResultCount));

        return new PagedResultDto<AssetDto>(totalCount, items.Select(_assetMapper.Map).ToList());
    }

    [Authorize(MyERPPermissions.Assets.Create)]
    public async Task<AssetDto> CreateAsync(CreateAssetDto input)
    {
        if (input.CalculateDepreciation && !input.IsCompositeComponent && !input.AvailableForUseDate.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetMissingRequiredField)
                .WithData("assetName", input.AssetName)
                .WithData("fieldName", "AvailableForUseDate");
        }

        var number = await _numberGenerator.GenerateAsync("Asset", input.CompanyId);
        var accountsSettingsRepo = LazyServiceProvider?.LazyGetService<IRepository<Accounting.Entities.AccountsSettings, Guid>>();
        var useTotalDays = accountsSettingsRepo != null
            && ((await accountsSettingsRepo.GetQueryableAsync()).FirstOrDefault()?.CalculateDeprUsingTotalDays ?? false);
        var asset = new Asset(
            GuidGenerator.Create(), input.CompanyId, number, input.AssetName,
            input.PurchaseDate, input.PurchaseAmount, CurrentTenant.Id)
        {
            AssetCategoryId = input.AssetCategoryId,
            ItemId = input.ItemId,
            Location = await ResolveLocationNameAsync(input.LocationId, input.Location),
            LocationId = input.LocationId,
            CustodianEmployeeId = input.CustodianEmployeeId,
            CostCenterId = input.CostCenterId,
            PurchaseReceiptId = input.PurchaseReceiptId,
            PurchaseReceiptItemId = input.PurchaseReceiptItemId,
            PurchaseInvoiceId = input.PurchaseInvoiceId,
            PurchaseInvoiceItemId = input.PurchaseInvoiceItemId,
            AdditionalCost = input.AdditionalCost,
            CalculateDepreciation = input.CalculateDepreciation,
            DepreciationMethod = input.DepreciationMethod,
            UsefulLifeMonths = input.UsefulLifeMonths,
            DepreciationRate = input.DepreciationRate,
            FrequencyMonths = input.FrequencyMonths > 0 ? input.FrequencyMonths : 12,
            AvailableForUseDate = input.AvailableForUseDate,
            OpeningAccumulatedDepreciation = input.OpeningAccumulatedDepreciation,
            OpeningNumberOfBookedDepreciations = input.OpeningNumberOfBookedDepreciations,
            DepreciationStartDate = input.DepreciationStartDate,
            ExpectedValueAfterUsefulLife = input.ExpectedValueAfterUsefulLife,
            AssetQuantity = input.AssetQuantity > 0 ? input.AssetQuantity : 1,
            Notes = input.Notes,
            IsCompositeAsset = input.IsCompositeAsset,
            IsCompositeComponent = input.IsCompositeComponent,
            UseTotalDaysForDepreciation = useTotalDays,
        };

        ValidateAvailableForUseDate(asset);
        await ValidateDepreciationAccountsAsync(asset);
        await ValidateCostCenterAsync(asset);
        await ValidateLinkedPurchaseDocumentsAsync(asset);

        asset.SetDepreciationRateAndValueAfterDepreciation();
        if (asset.CalculateDepreciation)
            asset.GenerateDepreciationSchedule();

        await _assetRepository.InsertAsync(asset);

        var activity = new AssetActivity(
            GuidGenerator.Create(),
            asset.Id,
            AssetActivityType.Created,
            $"Asset created: {asset.AssetNumber} ({asset.AssetName})",
            DateTime.UtcNow,
            $"Purchase amount: {asset.PurchaseAmount:N2}",
            "Asset",
            asset.Id.ToString(),
            CurrentTenant.Id);

        await _activityRepository.InsertAsync(activity);

        return _assetMapper.Map(asset);
    }

    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<AssetDto> UpdateAsync(Guid id, UpdateAssetDto input)
    {
        var asset = await _assetRepository.GetAsync(id);

        if (asset.Status is AssetStatus.Cancelled or AssetStatus.Sold or AssetStatus.Scrapped)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("status", asset.Status);
        }

        // Per ERPNext PR #47093 / commit e41720f1a3: allow_on_submit enabled for asset_name field
        asset.AssetName = input.AssetName;
        asset.Notes = input.Notes;

        if (asset.Status != AssetStatus.Draft)
        {
            // When already submitted, financial/depreciation parameters are locked; only allow_on_submit fields are updated
            await _assetRepository.UpdateAsync(asset);
            return _assetMapper.Map(asset);
        }

        asset.AssetCategoryId = input.AssetCategoryId;
        asset.ItemId = input.ItemId;
        asset.Location = await ResolveLocationNameAsync(input.LocationId, input.Location);
        asset.LocationId = input.LocationId;
        asset.CustodianEmployeeId = input.CustodianEmployeeId;
        asset.CostCenterId = input.CostCenterId;
        asset.AdditionalCost = input.AdditionalCost;
        asset.CalculateDepreciation = input.CalculateDepreciation;
        asset.DepreciationMethod = input.DepreciationMethod;
        asset.UsefulLifeMonths = input.UsefulLifeMonths;
        asset.DepreciationRate = input.DepreciationRate;
        asset.FrequencyMonths = input.FrequencyMonths > 0 ? input.FrequencyMonths : 12;
        asset.AvailableForUseDate = input.AvailableForUseDate;
        asset.OpeningAccumulatedDepreciation = input.OpeningAccumulatedDepreciation;
        asset.OpeningNumberOfBookedDepreciations = input.OpeningNumberOfBookedDepreciations;
        asset.DepreciationStartDate = input.DepreciationStartDate;
        asset.ExpectedValueAfterUsefulLife = input.ExpectedValueAfterUsefulLife;
        asset.IsCompositeAsset = input.IsCompositeAsset;
        asset.IsCompositeComponent = input.IsCompositeComponent;

        ValidateAvailableForUseDate(asset);
        await ValidateDepreciationAccountsAsync(asset);
        await ValidateCostCenterAsync(asset);
        await ValidateLinkedPurchaseDocumentsAsync(asset);

        asset.SetDepreciationRateAndValueAfterDepreciation();
        if (asset.CalculateDepreciation)
            asset.GenerateDepreciationSchedule();

        await _assetRepository.UpdateAsync(asset);
        return _assetMapper.Map(asset);
    }

    /// <summary>
    /// Per ERPNext PR #70038 &amp; PR #71720: Available for Use Date is mandatory on save when Calculate
    /// Depreciation is enabled, and Depreciation Posting Date cannot be more than one period after it.
    /// </summary>
    private static void ValidateAvailableForUseDate(Asset asset)
    {
        if (asset.CalculateDepreciation && !asset.AvailableForUseDate.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetMissingRequiredField)
                .WithData("assetName", asset.AssetName)
                .WithData("fieldName", "AvailableForUseDate");
        }

        asset.ValidateFirstDepreciationPeriod();
    }

    /// <summary>
    /// Validates linked Purchase Receipt or Purchase Invoice is submitted and asset qty does not exceed purchased qty.
    /// Per ERPNext PR #50941 / commit 2db09b3840.
    /// </summary>
    private async Task ValidateLinkedPurchaseDocumentsAsync(Asset asset)
    {
        if (asset.PurchaseReceiptId.HasValue)
        {
            var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseReceipt, Guid>>();
            var pr = await prRepo.FindAsync(asset.PurchaseReceiptId.Value);
            if (pr != null)
            {
                if (pr.Status != Core.DocumentStatus.Submitted)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Purchase Receipt '{pr.ReceiptNumber}' is not submitted. Please submit it before creating the Asset.");
                }

                if (asset.PurchaseReceiptItemId.HasValue)
                {
                    var prItem = pr.Items.FirstOrDefault(i => i.Id == asset.PurchaseReceiptItemId.Value);
                    if (prItem != null)
                    {
                        var purchasedQty = prItem.Quantity * (prItem.ConversionFactor > 0 ? prItem.ConversionFactor : 1m);
                        var assetQuery = await _assetRepository.GetQueryableAsync();
                        var existingAssetQty = assetQuery
                            .Where(a => a.PurchaseReceiptItemId == asset.PurchaseReceiptItemId.Value && a.Id != asset.Id && a.Status != AssetStatus.Cancelled)
                            .Sum(a => (decimal?)a.AssetQuantity) ?? 0m;

                        if ((existingAssetQty + asset.AssetQuantity) > purchasedQty)
                        {
                            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                                .WithData("detail", $"Created asset quantity ({existingAssetQty + asset.AssetQuantity}) exceeds purchased row quantity ({purchasedQty}) in Purchase Receipt '{pr.ReceiptNumber}'.");
                        }
                    }
                }
                else if (asset.ItemId.HasValue)
                {
                    var purchasedQty = pr.Items
                        .Where(i => i.ItemId == asset.ItemId.Value)
                        .Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));

                    var assetQuery = await _assetRepository.GetQueryableAsync();
                    var existingAssetQty = assetQuery
                        .Where(a => a.PurchaseReceiptId == pr.Id && a.ItemId == asset.ItemId.Value && a.Id != asset.Id && a.Status != AssetStatus.Cancelled)
                        .Sum(a => (decimal?)a.AssetQuantity) ?? 0m;

                    if ((existingAssetQty + asset.AssetQuantity) > purchasedQty)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Created asset quantity ({existingAssetQty + asset.AssetQuantity}) exceeds purchased quantity ({purchasedQty}) in Purchase Receipt '{pr.ReceiptNumber}'.");
                    }
                }
            }
        }

        if (asset.PurchaseInvoiceId.HasValue)
        {
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var pi = await piRepo.FindAsync(asset.PurchaseInvoiceId.Value);
            if (pi != null)
            {
                if (pi.Status != Core.DocumentStatus.Submitted && pi.Status != Core.DocumentStatus.Posted)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Purchase Invoice '{pi.InvoiceNumber}' is not submitted. Please submit it before creating the Asset.");
                }

                if (asset.PurchaseInvoiceItemId.HasValue)
                {
                    var piItem = pi.Items.FirstOrDefault(i => i.Id == asset.PurchaseInvoiceItemId.Value);
                    if (piItem != null)
                    {
                        var purchasedQty = piItem.Quantity * (piItem.ConversionFactor > 0 ? piItem.ConversionFactor : 1m);
                        var assetQuery = await _assetRepository.GetQueryableAsync();
                        var existingAssetQty = assetQuery
                            .Where(a => a.PurchaseInvoiceItemId == asset.PurchaseInvoiceItemId.Value && a.Id != asset.Id && a.Status != AssetStatus.Cancelled)
                            .Sum(a => (decimal?)a.AssetQuantity) ?? 0m;

                        if ((existingAssetQty + asset.AssetQuantity) > purchasedQty)
                        {
                            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                                .WithData("detail", $"Created asset quantity ({existingAssetQty + asset.AssetQuantity}) exceeds purchased row quantity ({purchasedQty}) in Purchase Invoice '{pi.InvoiceNumber}'.");
                        }
                    }
                }
                else if (asset.ItemId.HasValue)
                {
                    var purchasedQty = pi.Items
                        .Where(i => i.ItemId == asset.ItemId.Value)
                        .Sum(i => i.Quantity * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m));

                    var assetQuery = await _assetRepository.GetQueryableAsync();
                    var existingAssetQty = assetQuery
                        .Where(a => a.PurchaseInvoiceId == pi.Id && a.ItemId == asset.ItemId.Value && a.Id != asset.Id && a.Status != AssetStatus.Cancelled)
                        .Sum(a => (decimal?)a.AssetQuantity) ?? 0m;

                    if ((existingAssetQty + asset.AssetQuantity) > purchasedQty)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Created asset quantity ({existingAssetQty + asset.AssetQuantity}) exceeds purchased quantity ({purchasedQty}) in Purchase Invoice '{pi.InvoiceNumber}'.");
                    }
                }
            }
        }
    }

    /// <summary>
    /// Validates depreciation accounts exist for depreciable assets (ERPNext PR #52619 / commit 464e1929db).
    /// </summary>
    private async Task ValidateDepreciationAccountsAsync(Asset asset)
    {
        if (!asset.CalculateDepreciation) return;

        if (asset.AssetCategoryId.HasValue)
        {
            var categoryRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<AssetCategory, Guid>>();
            var categoryQuery = await categoryRepo.WithDetailsAsync(c => c.Accounts);
            var category = await AsyncExecuter.FirstOrDefaultAsync(categoryQuery, c => c.Id == asset.AssetCategoryId.Value);

            if (category != null)
            {
                if (category.NonDepreciableCategory)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "This asset category is marked as non-depreciable. Please disable depreciation calculation or choose a different category.");
                }

                var accRow = category.Accounts.FirstOrDefault(a => a.CompanyId == asset.CompanyId);
                var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.Company, Guid>>();
                var comp = await companyRepo.FindAsync(asset.CompanyId);

                var hasAccumDep = accRow?.AccumulatedDepreciationAccountId != null
                    || category.AccumulatedDepreciationAccountId != null
                    || comp?.AccumulatedDepreciationAccountId != null;

                var hasDepExp = accRow?.DepreciationExpenseAccountId != null
                    || category.DepreciationAccountId != null
                    || comp?.DepreciationExpenseAccountId != null;

                if (!hasAccumDep || !hasDepExp)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Please set Depreciation related Accounts in Asset Category '{category.CategoryName}' or Company '{comp?.Name ?? asset.CompanyId.ToString()}'.");
                }
            }
        }
    }

    /// <summary>
    /// Validates cost center belongs to company, is not a group, and is active.
    /// Per ERPNext assets/doctype/asset/asset.py validate_cost_center.
    /// </summary>
    private async Task ValidateCostCenterAsync(Asset asset)
    {
        if (asset.CostCenterId.HasValue)
        {
            var costCenterRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.CostCenter, Guid>>();
            var costCenter = await costCenterRepo.FindAsync(asset.CostCenterId.Value);
            if (costCenter == null || costCenter.CompanyId != asset.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cost Center does not belong to Company.");
            }
            if (costCenter.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cost Center '{costCenter.Name}' cannot be a group.");
            }
            if (!costCenter.IsActive)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cost Center '{costCenter.Name}' is inactive.");
            }
        }
    }

    [Authorize(MyERPPermissions.Assets.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var asset = (await _assetRepository.WithDetailsAsync(a => a.DepreciationSchedule, a => a.DepreciationDetails))
            .FirstOrDefault(a => a.Id == id)
            ?? await _assetRepository.FindAsync(id);
        if (asset != null)
        {
            if (asset.Status is not (AssetStatus.Draft or AssetStatus.WorkInProgress or AssetStatus.Cancelled))
            {
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                    .WithData("status", asset.Status);
            }

            // Per ERPNext commit 0123e5fec8: delete draft depreciation schedules and activities when draft asset is deleted
            asset.DepreciationSchedule.Clear();
            asset.DepreciationDetails.Clear();
            await _activityRepository.DeleteAsync(a => a.AssetId == id);
        }
        await _assetRepository.DeleteAsync(id);
    }

    [Authorize(MyERPPermissions.Assets.Submit)]
    public async Task<AssetDto> SubmitAsync(Guid id)
    {
        var asset = await _assetRepository.GetAsync(id, includeDetails: true);
        _lifecycleManager.ValidateForSubmission(asset);
        asset.Submit();
        await _assetRepository.UpdateAsync(asset);
        return _assetMapper.Map(asset);
    }

    /// <summary>
    /// Cancels the asset (Draft, Submitted, or PartiallyDepreciated/FullyDepreciated). There
    /// was previously no way to cancel an asset via the API at all — Asset.Cancel() existed
    /// but had zero call sites. PartiallyDepreciated/FullyDepreciated assets have real
    /// GL-posted depreciation Journal Entries — each booked entry's JE is reversed first
    /// (DocumentPostingOrchestrator.ReverseGlForJournalEntryAsync), then the asset's own
    /// schedule/value state is reset (Asset.ReverseAllBookedDepreciation) before Cancel()'s
    /// guard, which by then sees no booked entries left, passes.
    /// </summary>
    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<AssetDto> CancelAsync(Guid id)
    {
        // Plain GetAsync(includeDetails: true) does NOT eager-load DepreciationSchedule/
        // DepreciationDetails — neither has AutoInclude configured, and ABP's default
        // IncludeDetails() is a no-op unless a custom repository overrides it (none exists here).
        // Both collections came back empty, so bookedEntries was always empty and GL reversal was
        // silently skipped for every cancel of a Partially/FullyDepreciated asset — Asset.Cancel()'s
        // own booked-entry guard (checking the same empty collection) then let the cancel through
        // anyway, leaving previously-posted depreciation Journal Entries permanently orphaned in GL.
        var asset = (await _assetRepository.WithDetailsAsync(a => a.DepreciationSchedule, a => a.DepreciationDetails))
            .First(a => a.Id == id);

        var bookedEntries = asset.DepreciationSchedule.Where(e => e.IsBooked && e.JournalEntryId.HasValue).ToList();
        if (bookedEntries.Count > 0)
        {
            var postingOrchestrator = LazyServiceProvider
                .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
            foreach (var entry in bookedEntries)
            {
                await postingOrchestrator.ReverseGlForJournalEntryAsync(entry.JournalEntryId!.Value);
            }

            asset.ReverseAllBookedDepreciation();
        }

        asset.Cancel();
        await _assetRepository.UpdateAsync(asset);

        var activity = new AssetActivity(
            GuidGenerator.Create(),
            asset.Id,
            AssetActivityType.Cancelled,
            $"Asset cancelled: {asset.AssetNumber}",
            DateTime.UtcNow,
            null,
            "Asset",
            asset.Id.ToString(),
            CurrentTenant.Id);

        await _activityRepository.InsertAsync(activity);

        return _assetMapper.Map(asset);
    }

    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<AssetDto> SellAsync(Guid id, DateTime disposalDate, decimal amount, Guid? settlementAccountId)
    {
        var asset = await _assetRepository.GetAsync(id);

        var lifecycleManager = LazyServiceProvider.LazyGetRequiredService<MyERP.Assets.DomainServices.AssetLifecycleManager>();
        var gainLoss = lifecycleManager.CalculateDisposalGainLoss(asset, disposalDate, amount);
        var preDisposalValue = asset.SimulateBookValueAtDate(disposalDate);

        asset.Sell(disposalDate, amount);

        // Remove the asset from the books: CR Fixed Asset, DR Accumulated Depreciation,
        // DR settlement account for proceeds, DR/CR Disposal Account for gain/loss.
        // Without this, a sold asset's cost/accumulated-depreciation stayed on the balance
        // sheet forever and the gain/loss on sale never hit the P&L.
        await lifecycleManager.PostDisposalJournalEntryAsync(asset, amount, preDisposalValue, settlementAccountId);

        await _assetRepository.UpdateAsync(asset);

        var activity = new AssetActivity(
            GuidGenerator.Create(),
            asset.Id,
            AssetActivityType.Sold,
            $"Asset sold: {asset.AssetNumber}",
            disposalDate,
            $"Disposed for {amount:N2}, Gain/Loss: {gainLoss:N2}",
            "Asset",
            asset.Id.ToString(),
            CurrentTenant.Id);

        await _activityRepository.InsertAsync(activity);

        return _assetMapper.Map(asset);
    }

    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<AssetDto> ScrapAsync(Guid id, DateTime disposalDate)
    {
        var asset = await _assetRepository.GetAsync(id);

        var lifecycleManager = LazyServiceProvider.LazyGetRequiredService<MyERP.Assets.DomainServices.AssetLifecycleManager>();
        var gainLoss = lifecycleManager.CalculateDisposalGainLoss(asset, disposalDate, 0);
        var preDisposalValue = asset.SimulateBookValueAtDate(disposalDate);

        asset.Scrap(disposalDate);

        // Remove the asset from the books: CR Fixed Asset, DR Accumulated Depreciation,
        // DR Disposal Account for the full remaining book value (scrap proceeds are always 0).
        await lifecycleManager.PostDisposalJournalEntryAsync(asset, 0, preDisposalValue, settlementAccountId: null);

        await _assetRepository.UpdateAsync(asset);

        var activity = new AssetActivity(
            GuidGenerator.Create(),
            asset.Id,
            AssetActivityType.Scrapped,
            $"Asset scrapped: {asset.AssetNumber}",
            disposalDate,
            $"Scrapped. Book value loss: {Math.Abs(gainLoss):N2}",
            "Asset",
            asset.Id.ToString(),
            CurrentTenant.Id);

        await _activityRepository.InsertAsync(activity);

        return _assetMapper.Map(asset);
    }

    /// <summary>
    /// Reverses a scrap: reverses the disposal GL entry (a genuine contra entry, not a mutation
    /// of the original — per the accounts-controller "immutable audit trail" rule) and restores
    /// the asset's pre-disposal status. Sale is not reversible this way — a sold asset has real
    /// external proceeds/counterparty, matching ERPNext's restore_asset (scrap-only).
    /// </summary>
    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<AssetDto> RestoreAsync(Guid id)
    {
        var asset = await _assetRepository.GetAsync(id);

        var postingOrchestrator = LazyServiceProvider
            .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        await postingOrchestrator.ReverseGlForDocumentAsync("Asset", asset.Id);

        asset.Restore();
        await _assetRepository.UpdateAsync(asset);

        var activity = new AssetActivity(
            GuidGenerator.Create(),
            asset.Id,
            AssetActivityType.Restored,
            $"Asset restored: {asset.AssetNumber}",
            DateTime.UtcNow,
            $"Scrap reversed. Status reset to {asset.Status}.",
            "Asset",
            asset.Id.ToString(),
            CurrentTenant.Id);

        await _activityRepository.InsertAsync(activity);

        return _assetMapper.Map(asset);
    }

    public async Task<AssetCategoryDto[]> GetCategoriesAsync()
    {
        var query = await _categoryRepository.WithDetailsAsync(c => c.Accounts);
        var categories = await AsyncExecuter.ToListAsync(query);
        return categories.Select(_categoryMapper.Map).ToArray();
    }

    [Authorize(MyERPPermissions.Assets.Create)]
    public async Task<AssetCategoryDto> CreateCategoryAsync(CreateUpdateAssetCategoryDto input)
    {
        var category = new AssetCategory(GuidGenerator.Create(), input.CategoryName, CurrentTenant.Id)
        {
            IsDepreciable = input.IsDepreciable,
            EnableCwipAccounting = input.EnableCwipAccounting,
            NonDepreciableCategory = input.NonDepreciableCategory,
            DefaultDepreciationMethod = input.DefaultDepreciationMethod,
            DefaultUsefulLifeMonths = input.DefaultUsefulLifeMonths,
            DefaultDepreciationRate = input.DefaultDepreciationRate,
            DefaultFrequencyMonths = input.DefaultFrequencyMonths,
            AssetAccountId = input.AssetAccountId,
            DepreciationAccountId = input.DepreciationAccountId,
            AccumulatedDepreciationAccountId = input.AccumulatedDepreciationAccountId,
        };

        if (input.Accounts != null)
        {
            foreach (var acc in input.Accounts)
            {
                category.AddAccount(
                    GuidGenerator.Create(),
                    acc.CompanyId,
                    acc.FixedAssetAccountId,
                    acc.AccumulatedDepreciationAccountId,
                    acc.DepreciationExpenseAccountId,
                    acc.CapitalWorkInProgressAccountId);
            }
        }

        await _categoryRepository.InsertAsync(category);
        return _categoryMapper.Map(category);
    }

    [Authorize(MyERPPermissions.Assets.Create)]
    public async Task<AssetDto> SplitAsync(Guid id, int splitQty)
    {
        var splitAsset = await _lifecycleManager.SplitAssetAsync(id, splitQty);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Asset", splitAsset.Id,
            "Created", splitAsset.CompanyId,
            splitAsset.AssetNumber, "Draft", splitAsset.Status.ToString(), CurrentUser.Id,
            $"Asset '{splitAsset.AssetName}' created by splitting from asset ID {id} with quantity {splitQty}", CurrentTenant.Id));

        return _assetMapper.Map(splitAsset);
    }

    /// <summary>
    /// Fetches asset header and item values from a Purchase Receipt or Purchase Invoice
    /// for manually or semi-automatically creating an asset (per ERPNext PR #57618 / commit 46e01c2d92).
    /// Per ERPNext PR #59788 (commit 04d0bb5492): verifies caller has Asset.Create and read on purchase doc.
    /// Per ERPNext PR #62091 (commit f8de444ca5): preserves purchase row links, subtracts linked qty per row,
    /// and excludes current asset if provided.
    /// </summary>
    public async Task<AssetPurchaseDocValuesDto> GetValuesFromPurchaseDocAsync(string purchaseDocType, Guid purchaseDocId, Guid? itemId = null, Guid? assetId = null)
    {
        await CheckPolicyAsync(MyERPPermissions.Assets.Create);

        if (string.Equals(purchaseDocType, "PurchaseReceipt", StringComparison.OrdinalIgnoreCase))
        {
            await CheckPolicyAsync(MyERPPermissions.PurchaseReceipts.Default);
            var prRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseReceipt, Guid>>();
            var pr = await prRepo.GetAsync(purchaseDocId, includeDetails: true);

            var matchingItems = itemId.HasValue
                ? pr.Items.Where(i => i.ItemId == itemId.Value).ToList()
                : pr.Items.ToList();

            if (!matchingItems.Any())
                throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

            var assetQuery = await _assetRepository.GetQueryableAsync();
            var existingAssets = assetQuery
                .Where(a => a.PurchaseReceiptId == pr.Id && a.Status != AssetStatus.Cancelled)
                .ToList();

            if (assetId.HasValue)
            {
                existingAssets = existingAssets.Where(a => a.Id != assetId.Value).ToList();
                var currentAsset = await _assetRepository.FindAsync(assetId.Value);
                if (currentAsset?.PurchaseReceiptItemId.HasValue == true)
                {
                    matchingItems = matchingItems
                        .OrderByDescending(i => i.Id == currentAsset.PurchaseReceiptItemId.Value)
                        .ToList();
                }
            }

            Purchasing.Entities.PurchaseReceiptItem? selectedItem = null;
            int availableQty = 0;
            decimal proportionalAmount = 0m;

            foreach (var candidate in matchingItems)
            {
                var candStockQty = candidate.Quantity * (candidate.ConversionFactor > 0 ? candidate.ConversionFactor : 1m);
                var candTotalQty = (int)Math.Max(1, Math.Round(candStockQty));

                var linkedQty = existingAssets
                    .Where(a => (a.PurchaseReceiptItemId.HasValue && a.PurchaseReceiptItemId.Value == candidate.Id)
                             || (!a.PurchaseReceiptItemId.HasValue && a.ItemId == candidate.ItemId))
                    .Sum(a => a.AssetQuantity);

                var remaining = candTotalQty - linkedQty;
                if (remaining > 0)
                {
                    selectedItem = candidate;
                    availableQty = remaining;
                    var candAmount = (candidate.LineTotal * (pr.ExchangeRate > 0 ? pr.ExchangeRate : 1m)) + candidate.LandedCostVoucherAmount;
                    proportionalAmount = candTotalQty > 0 ? (candAmount / candTotalQty) * availableQty : candAmount;
                    break;
                }
            }

            if (selectedItem == null || availableQty <= 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"All quantities of Item '{(itemId.HasValue ? itemId.Value.ToString() : pr.ReceiptNumber)}' in Purchase Receipt are already linked to Assets.");
            }

            return new AssetPurchaseDocValuesDto
            {
                CompanyId = pr.CompanyId,
                PurchaseDate = pr.PostingDate,
                PurchaseAmount = proportionalAmount,
                AssetQuantity = availableQty,
                ItemId = selectedItem.ItemId,
                ItemName = selectedItem.Description,
                PurchaseReceiptId = pr.Id,
                PurchaseReceiptItemId = selectedItem.Id,
            };
        }
        else if (string.Equals(purchaseDocType, "PurchaseInvoice", StringComparison.OrdinalIgnoreCase))
        {
            await CheckPolicyAsync(MyERPPermissions.PurchaseInvoices.Default);
            var piRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseInvoice, Guid>>();
            var pi = await piRepo.GetAsync(purchaseDocId, includeDetails: true);

            var matchingItems = itemId.HasValue
                ? pi.Items.Where(i => i.ItemId == itemId.Value).ToList()
                : pi.Items.ToList();

            if (!matchingItems.Any())
                throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

            var assetQuery = await _assetRepository.GetQueryableAsync();
            var existingAssets = assetQuery
                .Where(a => a.PurchaseInvoiceId == pi.Id && a.Status != AssetStatus.Cancelled)
                .ToList();

            if (assetId.HasValue)
            {
                existingAssets = existingAssets.Where(a => a.Id != assetId.Value).ToList();
                var currentAsset = await _assetRepository.FindAsync(assetId.Value);
                if (currentAsset?.PurchaseInvoiceItemId.HasValue == true)
                {
                    matchingItems = matchingItems
                        .OrderByDescending(i => i.Id == currentAsset.PurchaseInvoiceItemId.Value)
                        .ToList();
                }
            }

            Purchasing.Entities.PurchaseInvoiceItem? selectedItem = null;
            int availableQty = 0;
            decimal proportionalAmount = 0m;

            foreach (var candidate in matchingItems)
            {
                var candStockQty = candidate.Quantity * (candidate.ConversionFactor > 0 ? candidate.ConversionFactor : 1m);
                var candTotalQty = (int)Math.Max(1, Math.Round(candStockQty));

                var linkedQty = existingAssets
                    .Where(a => (a.PurchaseInvoiceItemId.HasValue && a.PurchaseInvoiceItemId.Value == candidate.Id)
                             || (!a.PurchaseInvoiceItemId.HasValue && a.ItemId == candidate.ItemId))
                    .Sum(a => a.AssetQuantity);

                var remaining = candTotalQty - linkedQty;
                if (remaining > 0)
                {
                    selectedItem = candidate;
                    availableQty = remaining;
                    var candAmount = (candidate.LineTotal * (pi.ExchangeRate > 0 ? pi.ExchangeRate : 1m)) + candidate.LandedCostVoucherAmount;
                    proportionalAmount = candTotalQty > 0 ? (candAmount / candTotalQty) * availableQty : candAmount;
                    break;
                }
            }

            if (selectedItem == null || availableQty <= 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"All quantities of Item '{(itemId.HasValue ? itemId.Value.ToString() : pi.InvoiceNumber)}' in Purchase Invoice are already linked to Assets.");
            }

            return new AssetPurchaseDocValuesDto
            {
                CompanyId = pi.CompanyId,
                PurchaseDate = pi.IssueDate,
                PurchaseAmount = proportionalAmount,
                AssetQuantity = availableQty,
                ItemId = selectedItem.ItemId,
                ItemName = selectedItem.Description,
                PurchaseInvoiceId = pi.Id,
                PurchaseInvoiceItemId = selectedItem.Id,
                CostCenterId = pi.CostCenterId,
            };
        }
        else
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Unsupported purchase document type '{purchaseDocType}'.");
        }
    }
}
