using System;
using System.Collections.Generic;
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
        var dto = _assetMapper.Map(asset);
        await FillReferenceNamesAsync(new[] { dto });
        await FillFinanceBookNamesAsync(dto);
        return dto;
    }

    private async Task FillReferenceNamesAsync(IReadOnlyCollection<AssetDto> assets)
    {
        var categoryIds = assets.Where(a => a.AssetCategoryId.HasValue).Select(a => a.AssetCategoryId!.Value).Distinct().ToList();
        if (categoryIds.Count > 0)
        {
            var names = (await AsyncExecuter.ToListAsync((await _categoryRepository.GetQueryableAsync())
                    .Where(c => categoryIds.Contains(c.Id)).Select(c => new { c.Id, c.CategoryName })))
                .ToDictionary(c => c.Id, c => c.CategoryName);
            foreach (var asset in assets.Where(a => a.AssetCategoryId.HasValue))
                asset.AssetCategoryName = names.GetValueOrDefault(asset.AssetCategoryId!.Value);
        }

        var costCenterIds = assets.Where(a => a.CostCenterId.HasValue).Select(a => a.CostCenterId!.Value).Distinct().ToList();
        if (costCenterIds.Count > 0)
        {
            var costCenters = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.CostCenter, Guid>>();
            var names = (await AsyncExecuter.ToListAsync((await costCenters.GetQueryableAsync())
                    .Where(c => costCenterIds.Contains(c.Id)).Select(c => new { c.Id, c.Name })))
                .ToDictionary(c => c.Id, c => c.Name);
            foreach (var asset in assets.Where(a => a.CostCenterId.HasValue))
                asset.CostCenterName = names.GetValueOrDefault(asset.CostCenterId!.Value);
        }
    }

    private async Task FillFinanceBookNamesAsync(AssetDto asset)
    {
        if (asset.FinanceBooks.Count == 0)
            return;

        var bookIds = asset.FinanceBooks.Select(b => b.FinanceBookId).ToList();
        var bookRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.FinanceBook, Guid>>();
        var names = (await bookRepository.GetListAsync(b => bookIds.Contains(b.Id))).ToDictionary(b => b.Id, b => b.Name);
        foreach (var book in asset.FinanceBooks.Where(b => b.FinanceBookId.HasValue))
            book.FinanceBookName = names.GetValueOrDefault(book.FinanceBookId!.Value);

        asset.FinanceBooks = asset.FinanceBooks
            .OrderByDescending(b => b.FinanceBookId == asset.DefaultFinanceBookId)
            .ThenBy(b => b.FinanceBookName)
            .ToList();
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
        if (input.ItemId.HasValue)
            query = query.Where(a => a.ItemId == input.ItemId.Value);
        if (input.OnlySellable)
        {
            query = query.Where(a => a.Status == AssetStatus.Submitted
                || a.Status == AssetStatus.PartiallyDepreciated
                || a.Status == AssetStatus.FullyDepreciated);
        }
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
            var filter = input.Filter.Trim().ToLower();
            query = query.Where(a =>
                a.AssetName.ToLower().Contains(filter) ||
                a.AssetNumber.ToLower().Contains(filter));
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

        var dtos = items.Select(_assetMapper.Map).ToList();
        await FillReferenceNamesAsync(dtos);
        return new PagedResultDto<AssetDto>(totalCount, dtos);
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

        await SetFinanceBooksAsync(asset, input.FinanceBooks);
        ValidateAvailableForUseDate(asset);
        ValidateSalvageValue(asset);
        await ValidateDepreciationAccountsAsync(asset);
        await ValidateCostCenterAsync(asset);
        await ValidateLinkedPurchaseDocumentsAsync(asset);

        asset.SetDepreciationRateAndValueAfterDepreciation();
        await GenerateDepreciationScheduleAsync(asset);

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

        // A rate derived from the old salvage value and life follows the new ones, per ERPNext
        // is_derived_rate_unchanged. Only a rate the user entered or changed is kept.
        var keepsDerivedRate = !asset.IsEnteredDepreciationRate()
            && Math.Round(input.DepreciationRate, 4) == Math.Round(asset.DepreciationRate, 4);

        asset.AssetCategoryId = input.AssetCategoryId;
        asset.ItemId = input.ItemId;
        asset.Location = await ResolveLocationNameAsync(input.LocationId, input.Location);
        asset.LocationId = input.LocationId;
        asset.CustodianEmployeeId = input.CustodianEmployeeId;
        asset.CostCenterId = input.CostCenterId;
        asset.PurchaseDate = input.PurchaseDate ?? throw MissingField(asset, nameof(input.PurchaseDate));
        asset.PurchaseAmount = input.PurchaseAmount ?? throw MissingField(asset, nameof(input.PurchaseAmount));
        asset.AdditionalCost = input.AdditionalCost;
        asset.CalculateDepreciation = input.CalculateDepreciation;
        asset.DepreciationMethod = input.DepreciationMethod;
        asset.UsefulLifeMonths = input.UsefulLifeMonths;
        asset.DepreciationRate = keepsDerivedRate ? 0m : input.DepreciationRate;
        asset.FrequencyMonths = input.FrequencyMonths > 0 ? input.FrequencyMonths : 12;
        asset.AvailableForUseDate = input.AvailableForUseDate;
        asset.OpeningAccumulatedDepreciation = input.OpeningAccumulatedDepreciation;
        asset.OpeningNumberOfBookedDepreciations = input.OpeningNumberOfBookedDepreciations;
        asset.DepreciationStartDate = input.DepreciationStartDate;
        asset.ExpectedValueAfterUsefulLife = input.ExpectedValueAfterUsefulLife;
        asset.IsCompositeAsset = input.IsCompositeAsset;
        asset.IsCompositeComponent = input.IsCompositeComponent;

        await SetFinanceBooksAsync(asset, input.FinanceBooks);
        ValidateAvailableForUseDate(asset);
        ValidateSalvageValue(asset);
        await ValidateDepreciationAccountsAsync(asset);
        await ValidateCostCenterAsync(asset);
        await ValidateLinkedPurchaseDocumentsAsync(asset);

        asset.SetDepreciationRateAndValueAfterDepreciation();
        await GenerateDepreciationScheduleAsync(asset);

        await _assetRepository.UpdateAsync(asset);
        return _assetMapper.Map(asset);
    }

    /// <summary>
    /// Sets the finance books of a draft; null keeps the ones it has, with the new cost and opening entries.
    /// </summary>
    private async Task SetFinanceBooksAsync(Asset asset, List<CreateUpdateAssetFinanceBookDto>? input)
    {
        var rows = input?.Select(b => new AssetFinanceBookTerms(
                b.FinanceBookId, b.DepreciationMethod, b.UsefulLifeMonths, b.FrequencyMonths, b.DepreciationRate,
                b.DepreciationStartDate, b.ExpectedValueAfterUsefulLife)).ToList()
            ?? asset.DepreciationDetails
                .OrderByDescending(d => d.FinanceBookId == asset.DefaultFinanceBookId)
                .Select(d => new AssetFinanceBookTerms(
                    d.FinanceBookId, d.DepreciationMethod, d.UsefulLifeMonths, d.FrequencyOfDepreciation, d.Rate,
                    d.DepreciationStartDate, d.ExpectedValueAfterUsefulLife)).ToList();

        Guid? defaultBookId = null;
        if (!asset.CalculateDepreciation)
        {
            rows.Clear();
        }
        else if (rows.Any(r => r.FinanceBookId.HasValue))
        {
            var bookRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<Accounting.Entities.FinanceBook, Guid>>();
            var books = await bookRepository.GetListAsync(b => b.CompanyId == asset.CompanyId);
            if (rows.Any(r => r.FinanceBookId.HasValue && books.All(b => b.Id != r.FinanceBookId)))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Selected Finance Book does not belong to the asset's company.");
            }

            defaultBookId = books.FirstOrDefault(b => b.IsDefault)?.Id;
        }

        asset.SetFinanceBooks(rows, defaultBookId);
    }

    private async Task GenerateDepreciationScheduleAsync(Asset asset)
    {
        if (!asset.CalculateDepreciation)
        {
            asset.DepreciationSchedule.Clear();
            return;
        }

        asset.FiscalYearStartMonth = await _lifecycleManager.GetFiscalYearStartMonthAsync(asset);
        asset.GenerateDepreciationSchedule();
    }

    /// <summary>
    /// Per ERPNext PR #70038 &amp; PR #71720: Available for Use Date is mandatory on save when Calculate
    /// Depreciation is enabled, and Depreciation Posting Date cannot be more than one period after it.
    /// </summary>
    private static void ValidateAvailableForUseDate(Asset asset)
    {
        if (asset.CalculateDepreciation && !asset.AvailableForUseDate.HasValue)
        {
            throw MissingField(asset, nameof(Asset.AvailableForUseDate));
        }

        asset.ValidateFirstDepreciationPeriod();
    }

    private static BusinessException MissingField(Asset asset, string fieldName) =>
        new BusinessException(MyERPDomainErrorCodes.AssetMissingRequiredField)
            .WithData("assetName", asset.AssetName)
            .WithData("fieldName", fieldName);

    /// <summary>Per ERPNext validate_asset_finance_books: otherwise nothing is left to depreciate.</summary>
    private static void ValidateSalvageValue(Asset asset)
    {
        if (asset.CalculateDepreciation && asset.TotalAssetCost > 0m
            && asset.ExpectedValueAfterUsefulLife >= asset.TotalAssetCost)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Expected Value After Useful Life must be less than the asset's cost.");
        }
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
        await _lifecycleManager.RefreshDepreciationScheduleAsync(asset);
        _lifecycleManager.ValidateForSubmission(asset);
        asset.Submit();
        await _assetRepository.UpdateAsync(asset);
        return _assetMapper.Map(asset);
    }

    /// <summary>
    /// Posts the depreciation due up to <paramref name="asOfDate"/>, per ERPNext
    /// <c>make_depreciation_entry</c>, for companies that do not leave it to the nightly job.
    /// </summary>
    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<AssetDto> BookDepreciationAsync(Guid id, DateTime asOfDate)
    {
        await AuthorizationService.CheckAsync(MyERPPermissions.JournalEntries.Post);
        EnsureNotFutureDate(asOfDate, "Depreciation date");

        var asset = (await _assetRepository.WithDetailsAsync(a => a.DepreciationSchedule, a => a.DepreciationDetails))
            .FirstOrDefault(a => a.Id == id)
            ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound);

        var posted = await _lifecycleManager.PostDueDepreciationAsync(asset, asOfDate, skipBlockedRows: false);
        if (posted == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Asset {asset.AssetName} has no depreciation due by {asOfDate:yyyy-MM-dd}.");
        }

        await _assetRepository.UpdateAsync(asset);
        await _activityRepository.InsertAsync(new AssetActivity(
            GuidGenerator.Create(), asset.Id, AssetActivityType.Depreciated,
            $"Depreciation posted: {asset.AssetNumber}", asOfDate,
            $"{posted} entries posted up to {asOfDate:yyyy-MM-dd}. Value after depreciation: {asset.ValueAfterDepreciation:N2}",
            "Asset", asset.Id.ToString(), CurrentTenant.Id));

        return _assetMapper.Map(asset);
    }

    /// <summary>"Today" is the user's local date, which can be a day ahead of UTC.</summary>
    private static void EnsureNotFutureDate(DateTime date, string label)
    {
        if (date.Date > DateTime.UtcNow.AddHours(14).Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"{label} cannot be in the future.");
        }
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

        await EnsureNoSubmittedValueAdjustmentAsync(asset);

        var bookedEntries = asset.DepreciationSchedule.Where(e => e.IsBooked && e.JournalEntryId.HasValue).ToList();
        if (bookedEntries.Count > 0)
        {
            var postingOrchestrator = LazyServiceProvider
                .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
            await EnsureDepreciationIsNotSharedAsync(asset, bookedEntries.Select(e => e.JournalEntryId!.Value).ToList());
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

    /// <summary>
    /// After a split both assets share the entries of the depreciation booked before it, so reversing
    /// them for one asset would also remove the depreciation of the other.
    /// </summary>
    private async Task EnsureDepreciationIsNotSharedAsync(Asset asset, List<Guid> journalEntryIds)
    {
        var query = await _assetRepository.GetQueryableAsync();
        var sharedWith = await AsyncExecuter.FirstOrDefaultAsync(query
            .Where(a => a.Id != asset.Id && a.Status != AssetStatus.Cancelled
                && a.DepreciationSchedule.Any(r =>
                    r.JournalEntryId.HasValue && journalEntryIds.Contains(r.JournalEntryId.Value)))
            .Select(a => a.AssetNumber));
        if (sharedWith != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Asset {asset.AssetName} cannot be cancelled, as its booked depreciation is shared with Asset {sharedWith} after a split. Scrap or sell it instead.");
        }
    }

    /// <summary>
    /// A submitted Asset Value Adjustment has its own revaluation entry, so it must be cancelled before
    /// the asset, as ERPNext's submitted-link check enforces.
    /// </summary>
    private async Task EnsureNoSubmittedValueAdjustmentAsync(Asset asset)
    {
        var adjustmentRepository = LazyServiceProvider
            .LazyGetRequiredService<IRepository<AssetValueAdjustment, Guid>>();
        var query = await adjustmentRepository.GetQueryableAsync();
        var number = await AsyncExecuter.FirstOrDefaultAsync(query
            .Where(a => a.AssetId == asset.Id && a.Status == Core.DocumentStatus.Submitted)
            .Select(a => a.AdjustmentNumber));
        if (number != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cancel Asset Value Adjustment {number} before cancelling Asset {asset.AssetName}.");
        }
    }

    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<AssetDto> SellAsync(Guid id, DateTime disposalDate, decimal amount, Guid? settlementAccountId)
    {
        var asset = await _assetRepository.GetAsync(id);
        var gainLoss = await DisposeAsync(asset, disposalDate, amount, settlementAccountId, () => asset.Sell(disposalDate, amount));

        await LogDisposalAsync(asset, AssetActivityType.Sold, disposalDate,
            $"Asset sold: {asset.AssetNumber}",
            $"Disposed for {amount:N2}, Gain/Loss: {gainLoss:N2}");

        return _assetMapper.Map(asset);
    }

    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<AssetDto> ScrapAsync(Guid id, DateTime disposalDate)
    {
        EnsureNotFutureDate(disposalDate, "Scrap date");

        var asset = await _assetRepository.GetAsync(id);
        var gainLoss = await DisposeAsync(asset, disposalDate, 0m, settlementAccountId: null, () => asset.Scrap(disposalDate));

        await LogDisposalAsync(asset, AssetActivityType.Scrapped, disposalDate,
            $"Asset scrapped: {asset.AssetNumber}",
            $"Scrapped. Book value loss: {Math.Abs(gainLoss):N2}");

        return _assetMapper.Map(asset);
    }

    /// <summary>
    /// Takes an asset off the books: depreciation up to the disposal date first, then CR Fixed Asset,
    /// DR Accumulated Depreciation, DR settlement account for proceeds and DR/CR Disposal Account for
    /// the loss or gain. Returns the gain (positive) or loss (negative).
    /// </summary>
    private async Task<decimal> DisposeAsync(
        Asset asset, DateTime disposalDate, decimal amount, Guid? settlementAccountId, Action markDisposed)
    {
        AssetLifecycleManager.ValidateForDisposal(asset, disposalDate);
        await LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>()
            .ValidatePostingPeriodAsync(asset.CompanyId, disposalDate, "JournalEntry");

        await _lifecycleManager.PostDepreciationOnDisposalAsync(asset, disposalDate);
        var bookValue = asset.ValueAfterDepreciation;

        markDisposed();
        asset.DisposalJournalEntryId = await _lifecycleManager.PostDisposalJournalEntryAsync(
            asset, amount, bookValue, settlementAccountId);
        await _assetRepository.UpdateAsync(asset);

        return amount - bookValue;
    }

    private async Task LogDisposalAsync(
        Asset asset, AssetActivityType type, DateTime date, string subject, string details)
    {
        await _activityRepository.InsertAsync(new AssetActivity(
            GuidGenerator.Create(), asset.Id, type, subject, date, details,
            "Asset", asset.Id.ToString(), CurrentTenant.Id));
    }

    /// <summary>
    /// Reverses a scrap: reverses the disposal GL entry (a genuine contra entry, not a mutation
    /// of the original — per the accounts-controller "immutable audit trail" rule) and restores
    /// the asset's pre-disposal status. Sale is not reversible this way — a sold asset has real
    /// external proceeds/counterparty, matching ERPNext's restore_asset (scrap-only).
    /// Depreciation booked on its regular schedule date stays; only the pro-rata entry made for the
    /// disposal is reversed with it.
    /// </summary>
    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<AssetDto> RestoreAsync(Guid id)
    {
        var asset = await _assetRepository.GetAsync(id);

        if (asset.Status != AssetStatus.Scrapped)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Asset {asset.AssetName} cannot be restored, as it is not scrapped.");
        }

        var postingOrchestrator = LazyServiceProvider
            .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        foreach (var journalEntryId in await GetDisposalJournalEntryIdsAsync(asset))
        {
            await postingOrchestrator.ReverseGlForJournalEntryAsync(journalEntryId);
        }

        asset.RemoveDisposalDepreciation();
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

    /// <summary>
    /// Entries to reverse on restore. Depreciation entries share the Asset reference with the disposal
    /// entry, so reversing by reference would also undo depreciation whose rows remain booked.
    /// </summary>
    private async Task<List<Guid>> GetDisposalJournalEntryIdsAsync(Asset asset)
    {
        var ids = asset.DepreciationSchedule
            .Where(r => r.IsDisposalEntry && r.JournalEntryId.HasValue)
            .Select(r => r.JournalEntryId!.Value)
            .ToList();

        if (asset.DisposalJournalEntryId.HasValue)
        {
            ids.Add(asset.DisposalJournalEntryId.Value);
            return ids;
        }

        // Assets scrapped before DisposalJournalEntryId existed: everything posted against the asset
        // that is not one of its depreciation rows. Already reversed entries are skipped on reversal.
        var bookedIds = asset.DepreciationSchedule
            .Where(r => r.JournalEntryId.HasValue)
            .Select(r => r.JournalEntryId!.Value)
            .ToList();
        var journalRepository = LazyServiceProvider
            .LazyGetRequiredService<IRepository<Accounting.Entities.JournalEntry, Guid>>();
        var query = await journalRepository.GetQueryableAsync();
        ids.AddRange(await AsyncExecuter.ToListAsync(query
            .Where(j => j.ReferenceType == "Asset" && j.ReferenceId == asset.Id
                && j.Status == Core.DocumentStatus.Posted
                && j.ReversalOfId == null
                && !bookedIds.Contains(j.Id))
            .Select(j => j.Id)));
        return ids;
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
