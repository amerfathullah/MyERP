using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Assets.DomainServices;

/// <summary>
/// Domain service for Asset lifecycle rules.
/// Handles depreciation validation, disposal GL calculations, and repair cost capitalization.
/// Per ERPNext: assets/doctype/asset + asset_depreciation.instructions.md.
/// </summary>
public class AssetLifecycleManager : DomainService
{
    private readonly IRepository<Asset, Guid> _assetRepository;
    private readonly IRepository<AssetCategory, Guid> _categoryRepository;
    private readonly IRepository<Company, Guid> _companyRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IRepository<JournalEntry, Guid> _journalEntryRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public AssetLifecycleManager(
        IRepository<Asset, Guid> assetRepository,
        IRepository<AssetCategory, Guid> categoryRepository,
        IRepository<Company, Guid> companyRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IRepository<JournalEntry, Guid> journalEntryRepository,
        IDocumentNumberGenerator numberGenerator)
    {
        _assetRepository = assetRepository;
        _categoryRepository = categoryRepository;
        _companyRepository = companyRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _journalEntryRepository = journalEntryRepository;
        _numberGenerator = numberGenerator;
    }

    /// <summary>
    /// Calculates gain or loss on asset disposal.
    /// Per ERPNext: gain/loss = disposal_amount - value_after_depreciation_on_disposal_date.
    /// Positive = gain (profit), negative = loss (write-off).
    /// Takes disposalDate/disposalAmount explicitly rather than reading them off the asset —
    /// callers invoke this before Asset.Sell()/Scrap() sets those fields, so asset.DisposalAmount
    /// is still null at call time (a pre-existing bug: it silently evaluated as disposalAmount=0
    /// every time, found while touching this method for the book-value-simulation fix below).
    /// Also uses Asset.SimulateBookValueAtDate instead of the last-booked ValueAfterDepreciation,
    /// which can be stale by up to a full depreciation period if disposal happens between
    /// scheduler runs.
    /// </summary>
    public decimal CalculateDisposalGainLoss(Asset asset, DateTime disposalDate, decimal disposalAmount)
    {
        return disposalAmount - asset.SimulateBookValueAtDate(disposalDate);
    }

    /// <summary>
    /// Posts the GL entry removing a disposed (sold or scrapped) asset from the books.
    /// Per ERPNext get_gl_entries_on_asset_disposal: CR Fixed Asset for the full original cost,
    /// DR Accumulated Depreciation for depreciation booked to date, DR/CR Disposal Account for
    /// the gain/loss (disposalAmount - book value), plus DR the settlement account for any real
    /// proceeds received (0 for scrap). Call AFTER Asset.Sell()/Scrap() has set DisposalAmount.
    /// Must be called before the asset entity is saved so the pre-disposal ValueAfterDepreciation
    /// is still available for the accumulated-depreciation calculation.
    /// </summary>
    /// <param name="settlementAccountId">
    /// Account receiving the disposal proceeds (cash/bank/debtor). Required whenever
    /// disposalAmount > 0 — there is no invoice booking that leg for a standalone disposal,
    /// so without it the entry cannot balance. Pass null for a pure scrap (disposalAmount = 0).
    /// </param>
    public async Task<Guid> PostDisposalJournalEntryAsync(
        Asset asset, decimal disposalAmount, decimal preDisposalValueAfterDepreciation, Guid? settlementAccountId)
    {
        if (disposalAmount > 0 && !settlementAccountId.HasValue)
            throw new BusinessException(MyERPDomainErrorCodes.AssetDisposalAccountMissing)
                .WithData("assetName", asset.AssetName)
                .WithData("accountField", "SettlementAccountId");

        var grossAssetValue = asset.GrossAssetValue;
        var accumulatedDepreciation = grossAssetValue - preDisposalValueAfterDepreciation;
        var profitAmount = disposalAmount - preDisposalValueAfterDepreciation;
        var accounts = await GetDisposalAccountsAsync(
            asset,
            needsAccumulatedDepreciation: accumulatedDepreciation != 0,
            needsDisposalAccount: profitAmount != 0);
        var accumulatedDepreciationAccountId = accounts.AccumulatedDepreciationAccountId;
        var costCenterId = accounts.CostCenterId;

        var disposalDate = asset.DisposalDate ?? MalaysiaTime.Now;
        var disposalDay = disposalDate.Date;
        var disposalNextDay = disposalDay == DateTime.MaxValue.Date ? DateTime.MaxValue : disposalDay.AddDays(1);
        var fiscalYear = (await _fiscalYearRepository.GetQueryableAsync())
            .FirstOrDefault(fy => fy.CompanyId == asset.CompanyId
                && !fy.IsClosed
                && fy.StartDate < disposalNextDay
                && fy.EndDate >= disposalDay);
        if (fiscalYear == null)
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", disposalDate.ToString("yyyy-MM-dd"));
        var jeNumber = await _numberGenerator.GenerateAsync("JE", asset.CompanyId);
        var je = new JournalEntry(GuidGenerator.Create(), asset.CompanyId, fiscalYear.Id,
            disposalDate, asset.TenantId)
        {
            EntryNumber = jeNumber,
            ReferenceType = "Asset",
            ReferenceId = asset.Id,
            Narration = $"Asset disposal ({asset.AssetNumber})",
        };

        je.AddLine(accounts.FixedAssetAccountId, grossAssetValue, isDebit: false,
            description: "Asset disposal — remove original cost", costCenterId: costCenterId);
        if (accumulatedDepreciation != 0 && accumulatedDepreciationAccountId.HasValue)
            je.AddLine(accumulatedDepreciationAccountId.Value, accumulatedDepreciation, isDebit: true,
                description: "Asset disposal — clear accumulated depreciation", costCenterId: costCenterId);
        if (disposalAmount != 0)
            je.AddLine(settlementAccountId!.Value, disposalAmount, isDebit: true,
                description: "Asset disposal — proceeds received", costCenterId: costCenterId);
        if (profitAmount > 0)
            je.AddLine(accounts.DisposalAccountId!.Value, profitAmount, isDebit: false,
                description: "Asset disposal — gain", costCenterId: costCenterId);
        else if (profitAmount < 0)
            je.AddLine(accounts.DisposalAccountId!.Value, -profitAmount, isDebit: true,
                description: "Asset disposal — loss", costCenterId: costCenterId);

        je.Validate();
        je.Post();
        await _journalEntryRepository.InsertAsync(je);
        return je.Id;
    }

    /// <summary>
    /// Accounts and cost center a disposal posts to. Throws when a needed one is not configured.
    /// </summary>
    public async Task<AssetDisposalAccounts> GetDisposalAccountsAsync(
        Asset asset, bool needsAccumulatedDepreciation, bool needsDisposalAccount)
    {
        var category = asset.AssetCategoryId.HasValue
            ? (await _categoryRepository.WithDetailsAsync(c => c.Accounts))
                .FirstOrDefault(c => c.Id == asset.AssetCategoryId.Value)
            : null;
        var accounts = category?.GetAccountForCompany(asset.CompanyId)
            ?? throw MissingDisposalAccount(asset, "AssetCategoryAccount");
        var company = await _companyRepository.GetAsync(asset.CompanyId);

        // Clear the same account depreciation was credited to, or the asset leaves a balance behind.
        var accumulatedDepreciationAccountId = accounts.AccumulatedDepreciationAccountId
            ?? category!.AccumulatedDepreciationAccountId
            ?? company.AccumulatedDepreciationAccountId;
        // Per ERPNext PR #47427 / commit 51ea33e743:
        // Do not mandate depreciation account for assets without depreciation.
        if (needsAccumulatedDepreciation && !accumulatedDepreciationAccountId.HasValue)
            throw MissingDisposalAccount(asset, "AccumulatedDepreciationAccountId");
        if (needsDisposalAccount && !company.DisposalAccountId.HasValue)
            throw MissingDisposalAccount(asset, "Company.DisposalAccountId");

        return new AssetDisposalAccounts(
            accounts.FixedAssetAccountId,
            accumulatedDepreciationAccountId,
            company.DisposalAccountId,
            asset.CostCenterId ?? company.DefaultCostCenterId);
    }

    private static BusinessException MissingDisposalAccount(Asset asset, string accountField) =>
        new BusinessException(MyERPDomainErrorCodes.AssetDisposalAccountMissing)
            .WithData("assetName", asset.AssetName)
            .WithData("accountField", accountField);

    /// <summary>
    /// Posts the GL journal entry for an Asset Value Adjustment (revaluation/impairment).
    /// Per ERPNext asset_value_adjustment.py: value increase -> DR Fixed Asset, CR Difference
    /// Account; value decrease -> DR Difference Account, CR Fixed Asset. No-op when the adjustment
    /// nets to zero.
    /// </summary>
    public async Task<Guid?> PostValueAdjustmentJournalEntryAsync(AssetValueAdjustment adjustment, Asset asset)
    {
        if (adjustment.DifferenceAmount == 0)
            return null;

        if (adjustment.DifferenceAccountId == Guid.Empty)
            throw new BusinessException(MyERPDomainErrorCodes.AssetValueAdjustmentAccountMissing)
                .WithData("assetName", asset.AssetName)
                .WithData("accountField", "DifferenceAccountId");

        var category = asset.AssetCategoryId.HasValue
            ? (await _categoryRepository.WithDetailsAsync(c => c.Accounts))
                .FirstOrDefault(c => c.Id == asset.AssetCategoryId.Value)
            : null;
        var accounts = category?.GetAccountForCompany(asset.CompanyId);
        if (accounts == null)
            throw new BusinessException(MyERPDomainErrorCodes.AssetValueAdjustmentAccountMissing)
                .WithData("assetName", asset.AssetName)
                .WithData("accountField", "AssetCategoryAccount");

        var adjustmentDay = adjustment.Date.Date;
        var adjustmentNextDay = adjustmentDay == DateTime.MaxValue.Date ? DateTime.MaxValue : adjustmentDay.AddDays(1);
        var fiscalYear = (await _fiscalYearRepository.GetQueryableAsync())
            .FirstOrDefault(fy => fy.CompanyId == adjustment.CompanyId
                && !fy.IsClosed
                && fy.StartDate < adjustmentNextDay
                && fy.EndDate >= adjustmentDay);
        if (fiscalYear == null)
            throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                .WithData("postingDate", adjustment.Date.ToString("yyyy-MM-dd"));

        var jeNumber = await _numberGenerator.GenerateAsync("JE", adjustment.CompanyId);
        var je = new JournalEntry(GuidGenerator.Create(), adjustment.CompanyId, fiscalYear.Id,
            adjustment.Date, asset.TenantId)
        {
            EntryNumber = jeNumber,
            ReferenceType = "AssetValueAdjustment",
            ReferenceId = adjustment.Id,
            Narration = $"Asset value adjustment ({adjustment.AdjustmentNumber})",
        };

        var amount = Math.Abs(adjustment.DifferenceAmount);
        // Per ERPNext PR #71727: fall back to the asset's cost center when adjustment cost center is unset
        var effectiveCostCenterId = adjustment.CostCenterId ?? asset.CostCenterId;
        var financeBook = await GetFinanceBookNameAsync(adjustment.FinanceBookId);
        if (adjustment.DifferenceAmount > 0)
        {
            je.AddLineWithDimensions(accounts.FixedAssetAccountId, amount, isDebit: true,
                description: "Asset value adjustment — value increase",
                costCenterId: effectiveCostCenterId, financeBook: financeBook);
            je.AddLineWithDimensions(adjustment.DifferenceAccountId, amount, isDebit: false,
                description: "Asset value adjustment — value increase",
                costCenterId: effectiveCostCenterId, financeBook: financeBook);
        }
        else
        {
            je.AddLineWithDimensions(adjustment.DifferenceAccountId, amount, isDebit: true,
                description: "Asset value adjustment — value decrease",
                costCenterId: effectiveCostCenterId, financeBook: financeBook);
            je.AddLineWithDimensions(accounts.FixedAssetAccountId, amount, isDebit: false,
                description: "Asset value adjustment — value decrease",
                costCenterId: effectiveCostCenterId, financeBook: financeBook);
        }

        je.Validate();
        je.Post();
        await _journalEntryRepository.InsertAsync(je);
        return je.Id;
    }

    /// <summary>
    /// Validates that an asset can be submitted for depreciation.
    /// Checks: has depreciation settings, has category, available-for-use date is set.
    /// </summary>
    public void ValidateForSubmission(Asset asset)
    {
        // Per ERPNext commit 0f5be4b245: composite component assets cannot calculate depreciation
        // and do not require AvailableForUseDate.
        if (asset.IsCompositeComponent)
        {
            if (asset.CalculateDepreciation)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Composite component asset cannot calculate depreciation.");
            return;
        }

        if (asset.CalculateDepreciation)
        {
            if (asset.UsefulLifeMonths <= 0)
                throw new BusinessException(MyERPDomainErrorCodes.AssetMissingRequiredField)
                    .WithData("assetName", asset.AssetName)
                    .WithData("fieldName", "UsefulLifeMonths");

            if (!asset.AvailableForUseDate.HasValue)
                throw new BusinessException(MyERPDomainErrorCodes.AssetMissingRequiredField)
                    .WithData("assetName", asset.AssetName)
                    .WithData("fieldName", "AvailableForUseDate");

            // Per ERPNext PR #59883 / commit bf7c7b7da9: WDV requires rate or salvage value
            if (asset.DepreciationMethod == DepreciationMethod.WrittenDownValue
                && asset.DepreciationRate <= 0
                && asset.ExpectedValueAfterUsefulLife <= 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Set a Rate of Depreciation or an Expected Value After Useful Life for the Written Down Value method");
            }

            foreach (var detail in asset.DepreciationDetails)
            {
                detail.Validate();
            }

            asset.ValidateFirstDepreciationPeriod();
            asset.ValidateManualSchedule();
        }
    }

    /// <summary>
    /// Resolves GL accounts for depreciation journal entries.
    /// Priority: AssetCategory → Company defaults.
    /// Returns (depreciationExpenseAccountId, accumulatedDepreciationAccountId).
    /// </summary>
    public async Task<(Guid? DepreciationExpenseAccount, Guid? AccumulatedDepreciationAccount)>
        ResolveDepreciationAccountsAsync(Guid? categoryId, Guid companyId)
    {
        Guid? depExpenseAccount = null;
        Guid? accDepAccount = null;

        // Try category first (per-company AssetCategoryAccount row takes precedence over legacy fallback fields)
        if (categoryId.HasValue)
        {
            var category = await _categoryRepository.FindAsync(categoryId.Value);
            if (category != null)
            {
                var companyAccounts = category.GetAccountForCompany(companyId);
                depExpenseAccount = companyAccounts?.DepreciationExpenseAccountId ?? category.DepreciationAccountId;
                accDepAccount = companyAccounts?.AccumulatedDepreciationAccountId ?? category.AccumulatedDepreciationAccountId;
            }
        }

        // Fall back to company defaults
        if (!depExpenseAccount.HasValue || !accDepAccount.HasValue)
        {
            var company = await _companyRepository.FindAsync(companyId);
            if (company != null)
            {
                depExpenseAccount ??= company.DepreciationExpenseAccountId;
                accDepAccount ??= company.AccumulatedDepreciationAccountId;
            }
        }

        return (depExpenseAccount, accDepAccount);
    }

    /// <summary>
    /// Validates asset repair capitalization rules.
    /// Per gotcha #35: fully depreciated assets CAN be repaired but
    /// capitalize_repair_cost and increase_in_asset_life are forced to 0.
    /// </summary>
    public (bool CanCapitalize, bool CanExtendLife) GetRepairOptions(Asset asset)
    {
        if (asset.IsFullyDepreciated || asset.Status == AssetStatus.FullyDepreciated)
        {
            // Fully depreciated: repair tracked but no accounting/schedule impact
            return (false, false);
        }

        return (true, true);
    }

    /// <summary>
    /// Calculates net purchase amount for asset creation from purchase document item.
    /// Per ERPNext commit 46e01c2d92 / PR #57618:
    /// Uses ValuationRate * Quantity so capitalized landed costs are included in the asset purchase amount.
    /// </summary>
    public decimal CalculateAssetPurchaseAmount(decimal valuationRate, decimal qty)
    {
        return valuationRate * qty;
    }

    /// <summary>
    /// Splits a purchase row's total amount across one or more assets using running-total rounding so
    /// each asset stays within one rounding step and the sum equals the purchase row total exactly.
    /// Per ERPNext PR #71734 (<c>buying_controller.py: get_asset_purchase_amounts</c>).
    /// </summary>
    public static List<decimal> AllocateAssetPurchaseAmounts(
        decimal unitAmount,
        IReadOnlyList<decimal> assetQuantities,
        int precision = 2)
    {
        var amounts = new List<decimal>(assetQuantities.Count);
        var allotted = 0m;
        var cumulativeQty = 0m;
        foreach (var qty in assetQuantities)
        {
            cumulativeQty += qty;
            var total = Math.Round(unitAmount * cumulativeQty, precision, MidpointRounding.AwayFromZero);
            amounts.Add(Math.Round(total - allotted, precision, MidpointRounding.AwayFromZero));
            allotted = total;
        }
        return amounts;
    }

    /// <summary>
    /// Splits an asset with quantity > 1 into two separate assets with proportional cost scaling.
    /// Per ERPNext: split_asset() in assets/doctype/asset/mapper.py (Gotcha #969).
    /// </summary>
    public async Task<Asset> SplitAssetAsync(Guid assetId, int splitQty)
    {
        if (splitQty <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Split quantity must be greater than zero.");

        // Plain GetAsync(includeDetails: true) does not eager-load DepreciationDetails (no
        // AutoInclude configured) — every split silently copied zero finance-book/depreciation-
        // detail rows onto the new asset.
        var existingAsset = (await _assetRepository.WithDetailsAsync(a => a.DepreciationDetails, a => a.DepreciationSchedule))
            .First(a => a.Id == assetId);

        if (splitQty >= existingAsset.AssetQuantity)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Split Quantity must be less than Asset Quantity.");

        if (existingAsset.Status is AssetStatus.Draft or AssetStatus.Cancelled or AssetStatus.Scrapped or AssetStatus.Sold or AssetStatus.Capitalized)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", existingAsset.Status.ToString())
                .WithData("detail", "Only active submitted assets can be split.");

        var totalQty = existingAsset.AssetQuantity;
        var remainingQty = totalQty - splitQty;
        var splitScale = (decimal)splitQty / totalQty;

        // Generate new asset number
        var newAssetNumber = await _numberGenerator.GenerateAsync("Asset", existingAsset.CompanyId);

        // Create split asset
        var enteredRate = existingAsset.IsEnteredDepreciationRate();
        existingAsset.IsRateOfDepreciationEntered = enteredRate;

        var newAsset = new Asset(
            Guid.NewGuid(),
            existingAsset.CompanyId,
            newAssetNumber,
            $"{existingAsset.AssetName} (Split)",
            existingAsset.PurchaseDate,
            existingAsset.PurchaseAmount,
            existingAsset.TenantId)
        {
            AssetCategoryId = existingAsset.AssetCategoryId,
            ItemId = existingAsset.ItemId,
            Location = existingAsset.Location,
            LocationId = existingAsset.LocationId,
            CustodianEmployeeId = existingAsset.CustodianEmployeeId,
            CostCenterId = existingAsset.CostCenterId,
            PurchaseReceiptId = existingAsset.PurchaseReceiptId,
            PurchaseReceiptItemId = existingAsset.PurchaseReceiptItemId,
            PurchaseInvoiceId = existingAsset.PurchaseInvoiceId,
            PurchaseInvoiceItemId = existingAsset.PurchaseInvoiceItemId,
            AdditionalCost = existingAsset.AdditionalCost,
            OpeningAccumulatedDepreciation = existingAsset.OpeningAccumulatedDepreciation,
            ValueAfterDepreciation = existingAsset.ValueAfterDepreciation,
            ValueAdjustmentAmount = existingAsset.ValueAdjustmentAmount,
            IsRateOfDepreciationEntered = enteredRate,
            CalculateDepreciation = existingAsset.CalculateDepreciation,
            DepreciationMethod = existingAsset.DepreciationMethod,
            UsefulLifeMonths = existingAsset.UsefulLifeMonths,
            DepreciationRate = existingAsset.DepreciationRate,
            FrequencyMonths = existingAsset.FrequencyMonths,
            AvailableForUseDate = existingAsset.AvailableForUseDate,
            DepreciationStartDate = existingAsset.DepreciationStartDate,
            OpeningNumberOfBookedDepreciations = existingAsset.OpeningNumberOfBookedDepreciations,
            ExpectedValueAfterUsefulLife = existingAsset.ExpectedValueAfterUsefulLife,
            UseTotalDaysForDepreciation = existingAsset.UseTotalDaysForDepreciation,
            FiscalYearStartMonth = existingAsset.FiscalYearStartMonth,
            Notes = $"Split from {existingAsset.AssetNumber}",
            DefaultFinanceBookId = existingAsset.DefaultFinanceBookId,
            SplitFromAssetId = existingAsset.Id
        };

        // Copy depreciation details / finance books
        foreach (var d in existingAsset.DepreciationDetails)
        {
            var newDetail = new AssetDepreciationDetail(
                Guid.NewGuid(),
                newAsset.Id,
                d.DepreciationMethod,
                d.TotalNumberOfDepreciations,
                d.FrequencyOfDepreciation,
                d.NetPurchaseAmount)
            {
                FinanceBookId = d.FinanceBookId,
                Rate = d.Rate,
                OpeningAccumulatedDepreciation = d.OpeningAccumulatedDepreciation,
                OpeningNumberOfBookedDepreciations = d.OpeningNumberOfBookedDepreciations,
                ValueAfterDepreciation = d.ValueAfterDepreciation,
                ValueAdjustmentAmount = d.ValueAdjustmentAmount,
                IsRateOfDepreciationEntered = d.IsRateOfDepreciationEntered,
                ExpectedValueAfterUsefulLife = d.ExpectedValueAfterUsefulLife,
                DepreciationStartDate = d.DepreciationStartDate
            };
            newAsset.DepreciationDetails.Add(newDetail);
        }

        newAsset.Submit();

        // The split asset keeps its share of the depreciation already booked, per ERPNext
        // update_depreciation_terms. Both assets then point at the same Journal Entry.
        foreach (var row in existingAsset.DepreciationSchedule.Where(r => r.IsBooked))
        {
            var bookedRow = new DepreciationScheduleEntry(
                Guid.NewGuid(), newAsset.Id, row.ScheduleDate, row.DepreciationAmount, row.AccumulatedDepreciation)
            {
                FinanceBookId = row.FinanceBookId,
                ShiftFactorId = row.ShiftFactorId,
                BaseDepreciationAmount = row.BaseDepreciationAmount,
            };
            if (row.JournalEntryId.HasValue)
                bookedRow.Book(row.JournalEntryId.Value);
            else
                bookedRow.IsBooked = true;
            newAsset.DepreciationSchedule.Add(bookedRow);
        }

        newAsset.ApplySplitScale(splitScale, splitQty);

        // Remaining asset keeps exact remainder so split + remaining strictly equals original (ERPNext PR #71737)
        existingAsset.ApplySplitRemainder(newAsset, remainingQty);

        await _assetRepository.InsertAsync(newAsset);
        await _assetRepository.UpdateAsync(existingAsset);

        return newAsset;
    }

    /// <summary>
    /// Recomputes an Asset's expected salvage value (<c>ExpectedValueAfterUsefulLife</c>) from
    /// <paramref name="salvageValuePercentage"/> whenever <paramref name="netPurchaseAmount"/> changes;
    /// preserves <paramref name="currentSalvageValue"/> when no percentage is configured.
    /// Per ERPNext commit <c>1211552f18</c>.
    /// </summary>
    public static decimal RecomputeSalvageValueFromPercentage(
        decimal netPurchaseAmount,
        decimal salvageValuePercentage,
        decimal currentSalvageValue,
        int precision = 2)
    {
        if (salvageValuePercentage <= 0m)
        {
            return currentSalvageValue;
        }

        return Math.Round(netPurchaseAmount * (salvageValuePercentage / 100m), precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Synchronizes an Asset's salvage value (<c>ExpectedValueAfterUsefulLife</c>) and salvage percentage
    /// on create/update per ERPNext commits 71762b9175, 190491a7c2, 7e48878f35, and 96e2cd1a3e:
    /// - Skips split assets, non-depreciable assets, or non-positive purchase amounts.
    /// - Keeps both fields as sent when both changed together.
    /// - Lets an explicit salvage value change win over a purchase amount change (and clears percentage when zeroed).
    /// - Recomputes salvage value from percentage when percentage changes (including clearing to 0) or purchase amount changes.
    /// </summary>
    public static (decimal SalvageValue, decimal SalvagePercentage) SyncSalvageValues(
        decimal netPurchaseAmount,
        bool purchaseAmountChanged,
        bool calculateDepreciation,
        bool isSplitAsset,
        decimal currentSalvageValue,
        decimal currentSalvagePercentage,
        decimal previousSalvageValue = 0m,
        decimal previousSalvagePercentage = 0m,
        int valuePrecision = 2,
        int percentagePrecision = 2)
    {
        if (isSplitAsset || !calculateDepreciation || netPurchaseAmount <= 0m)
        {
            return (currentSalvageValue, currentSalvagePercentage);
        }

        var valueChanged = previousSalvageValue != currentSalvageValue;
        var percentageChanged = previousSalvagePercentage != currentSalvagePercentage;
        if (valueChanged && percentageChanged)
        {
            return (currentSalvageValue, currentSalvagePercentage);
        }

        var valueFromPercentage = Math.Round(
            netPurchaseAmount * currentSalvagePercentage / 100m,
            valuePrecision,
            MidpointRounding.AwayFromZero);

        if (valueChanged
            && Math.Round(currentSalvageValue, valuePrecision, MidpointRounding.AwayFromZero) != valueFromPercentage)
        {
            var derivedPct = Math.Round(
                currentSalvageValue * 100m / netPurchaseAmount,
                percentagePrecision,
                MidpointRounding.AwayFromZero);
            return (currentSalvageValue, derivedPct);
        }

        if (percentageChanged || (purchaseAmountChanged && currentSalvagePercentage > 0m))
        {
            return (valueFromPercentage, currentSalvagePercentage);
        }

        return (currentSalvageValue, currentSalvagePercentage);
    }

    /// <summary>
    /// Computes disposal depreciation amount for a finance book schedule row, handling disposal in the
    /// final pro-rata period linearly against remaining depreciable balance and always capping depreciation
    /// so net book value never drops below <paramref name="expectedValueAfterUsefulLife"/> (salvage value)
    /// per ERPNext PR #66288 (<c>deppreciation_schedule_controller.py</c>).
    /// </summary>
    public static decimal CalculateDisposalDepreciationAmount(
        decimal pendingDepreciationAmount,
        decimal expectedValueAfterUsefulLife,
        DateTime fromDate,
        DateTime disposalDate,
        DateTime scheduleDate,
        bool hasProRata,
        int rowIndex,
        int finalNumberOfDepreciations,
        decimal proRataFallbackAmount,
        int precision = 2)
    {
        var remainingDepreciation = Math.Max(0m, pendingDepreciationAmount - expectedValueAfterUsefulLife);

        decimal rawDepreciation;
        if (hasProRata && rowIndex == finalNumberOfDepreciations - 1)
        {
            var totalDays = Math.Max(1, (scheduleDate.Date - fromDate.Date).Days + 1);
            var days = Math.Clamp((disposalDate.Date - fromDate.Date).Days + 1, 0, totalDays);
            rawDepreciation = remainingDepreciation * days / totalDays;
        }
        else
        {
            rawDepreciation = proRataFallbackAmount;
        }

        return Math.Round(
            Math.Min(Math.Max(0m, rawDepreciation), remainingDepreciation),
            precision,
            MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Determines whether the Asset form should auto-compute <c>rate_of_depreciation</c> for a finance book row
    /// per ERPNext PR #67961 (<c>asset.js: set_depreciation_rate</c>):
    /// skips auto-recomputation for <c>Written Down Value</c> when the user explicitly entered a depreciation rate
    /// (<paramref name="isRateOfDepreciationEntered"/> = true), allowing typed WDV rate and salvage value to coexist.
    /// </summary>
    public static bool ShouldAutoComputeWdvDepreciationRate(
        string? depreciationMethod,
        bool isRateOfDepreciationEntered)
    {
        var isWdv = string.Equals(depreciationMethod?.Trim(), "Written Down Value", StringComparison.OrdinalIgnoreCase)
            || string.Equals(depreciationMethod?.Trim(), "WrittenDownValue", StringComparison.OrdinalIgnoreCase);

        return !(isWdv && isRateOfDepreciationEntered);
    }

    /// <summary>
    /// Resolves salvage value and the <c>is_rate_of_depreciation_entered</c> flag when a user edits
    /// <c>rate_of_depreciation</c> on an Asset Finance Book row per ERPNext PR #67961 (<c>asset.js</c>):
    /// preserves <paramref name="existingExpectedValueAfterUsefulLife"/> instead of zeroing it and sets
    /// <c>IsRateOfDepreciationEntered</c> to <c>true</c> whenever the entered rate is non-zero.
    /// </summary>
    public static (decimal ExpectedValueAfterUsefulLife, bool IsRateOfDepreciationEntered) ResolveSalvageAndEnteredRateFlagOnRateEdit(
        decimal? rateOfDepreciation,
        decimal existingExpectedValueAfterUsefulLife)
    {
        var isEntered = rateOfDepreciation.HasValue && rateOfDepreciation.Value != 0m;
        return (existingExpectedValueAfterUsefulLife, isEntered);
    }

    /// <summary>
    /// Enforces Company read permission on the whitelisted disposal account and cost center defaults
    /// lookup per ERPNext PR #66326 (<c>asset/depreciation.py: get_disposal_account_and_cost_center</c>).
    /// </summary>
    public static void ValidateCompanyAccessForDisposalDefaults(
        Guid companyId,
        bool hasCompanyReadPermission)
    {
        if (!hasCompanyReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("companyId", companyId)
                .WithData("detail", $"Not permitted to read Company {companyId} disposal defaults.");
        }
    }

    /// <summary>
    /// Enforces read permission on <c>Asset Category</c> before returning asset category finance book
    /// details per ERPNext PR #66621 (<c>asset.py: get_item_details</c>).
    /// </summary>
    public static void ValidateAssetCategoryReadAccess(
        Guid assetCategoryId,
        bool hasAssetCategoryReadPermission)
    {
        if (!hasAssetCategoryReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("assetCategoryId", assetCategoryId)
                .WithData("detail", $"Not permitted to read Asset Category {assetCategoryId}.");
        }
    }

    /// <summary>
    /// Refuses cancellation of a fixed-asset sales return if depreciation has already been booked
    /// after the original sale date, because cancelling the return sells the asset again on the sale date
    /// per ERPNext PR #69590 (<c>FixedAssetService.validate_return_cancellation</c>).
    /// </summary>
    public static void ValidateAssetReturnCancellation(
        bool isReturn,
        bool isInternalTransfer,
        DateTime saleDate,
        IEnumerable<(int RowIdx, string AssetCode, bool IsFixedAsset, DateTime? LastDepreciationDate)> items)
    {
        if (!isReturn || isInternalTransfer || items == null)
            return;

        var disposalDate = saleDate.Date;
        foreach (var item in items)
        {
            if (!item.IsFixedAsset || string.IsNullOrWhiteSpace(item.AssetCode))
                continue;

            if (item.LastDepreciationDate.HasValue && item.LastDepreciationDate.Value.Date > disposalDate)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("asset", item.AssetCode)
                    .WithData("detail",
                        $"Row #{item.RowIdx}: Asset {item.AssetCode} has a depreciation entry dated {item.LastDepreciationDate.Value:yyyy-MM-dd}, after its sale date {disposalDate:yyyy-MM-dd}. Cancel the depreciation entries made after the sale before cancelling this return.");
            }
        }
    }

    /// <summary>
    /// Returns true when the asset's disposal date matches the schedule row's exact schedule date
    /// per ERPNext PR #69588 (<c>deppreciation_schedule_controller.py: is_disposed_on_schedule_date</c>).
    /// </summary>
    public static bool IsDisposedOnScheduleDate(DateTime scheduleDate, DateTime? disposalDate)
    {
        return disposalDate.HasValue && scheduleDate.Date == disposalDate.Value.Date;
    }

    /// <summary>
    /// Determines whether disposal falls inside a depreciation schedule row's period so the row must
    /// be pro-rated to the disposal date per ERPNext PR #69588 (<c>is_disposed_within_period</c>):
    /// when disposed ON the exact schedule date, books the full schedule row (returns false) EXCEPT
    /// for a pro-rata final row (<paramref name="hasProRata"/> &amp;&amp; <paramref name="rowIndex"/> == <paramref name="finalNumberOfDepreciations"/> - 1).
    /// </summary>
    public static bool IsDisposedWithinPeriod(
        DateTime scheduleDate,
        DateTime? disposalDate,
        bool hasProRata,
        int rowIndex,
        int finalNumberOfDepreciations)
    {
        if (!disposalDate.HasValue)
            return false;

        if (IsDisposedOnScheduleDate(scheduleDate, disposalDate))
            return hasProRata && rowIndex == finalNumberOfDepreciations - 1;

        return scheduleDate.Date > disposalDate.Value.Date;
    }

    /// <summary>
    /// Computes asset net book value on a disposal date starting from gross asset value (which includes
    /// revaluations/value adjustments and capitalized repair/asset costs, not raw net purchase amount)
    /// per ERPNext PR #69589 (<c>asset/depreciation.py: calculate_value_after_depreciation_on_disposal_date</c>).
    /// </summary>
    public static decimal CalculateValueAfterDepreciationOnDisposalDate(
        decimal grossAssetValue,
        DateTime availableForUseDate,
        DateTime disposalDate,
        bool calculateDepreciation,
        decimal currentValueAfterDepreciation,
        decimal openingAccumulatedDepreciation,
        decimal accumulatedDepreciationOnDisposal,
        int precision = 2)
    {
        if (disposalDate.Date < availableForUseDate.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Disposal date cannot be before Available-for-use Date.");
        }

        if (availableForUseDate.Date == disposalDate.Date)
        {
            return Math.Round(grossAssetValue - openingAccumulatedDepreciation, precision, MidpointRounding.AwayFromZero);
        }

        if (!calculateDepreciation)
        {
            return Math.Round(currentValueAfterDepreciation, precision, MidpointRounding.AwayFromZero);
        }

        return Math.Round(grossAssetValue - accumulatedDepreciationOnDisposal, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Validates that an Asset Maintenance task assignee belongs to the configured Maintenance Team,
    /// displaying the assignee's email or display name instead of opaque user ID in the error message
    /// per ERPNext PR #69638 (<c>asset_maintenance.py: check_if_user_is_member_of_maintenance_team</c>).
    /// </summary>
    public static void ValidateMaintenanceTaskAssigneeInTeam(
        int rowIndex,
        string? assigneeUserId,
        string? assigneeEmail,
        string? assigneeDisplayName,
        string maintenanceTeamName,
        IReadOnlySet<string> teamMemberUserIds)
    {
        if (string.IsNullOrWhiteSpace(assigneeUserId))
        {
            return;
        }

        var trimmedUserId = assigneeUserId.Trim();
        if (teamMemberUserIds != null && teamMemberUserIds.Contains(trimmedUserId))
        {
            return;
        }

        var displayId = !string.IsNullOrWhiteSpace(assigneeEmail)
            ? assigneeEmail.Trim()
            : (!string.IsNullOrWhiteSpace(assigneeDisplayName) ? assigneeDisplayName.Trim() : trimmedUserId);

        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("row", rowIndex)
            .WithData("detail", $"Row #{rowIndex}: {displayId} is not a member of the maintenance team {maintenanceTeamName}.");
    }

    /// <summary>
    /// Resolves <c>TaskAssigneeEmail</c> for an Asset Maintenance Log from the linked User's email
    /// (rather than storing the opaque user ID) per ERPNext PR #69638 (<c>asset_maintenance.py: update_maintenance_log</c>).
    /// </summary>
    public static string? ResolveMaintenanceLogAssigneeEmail(string? assigneeUserId, string? assigneeEmail)
    {
        if (string.IsNullOrWhiteSpace(assigneeUserId) || string.IsNullOrWhiteSpace(assigneeEmail))
        {
            return null;
        }

        return assigneeEmail.Trim();
    }

    /// <summary>
    /// Computes proportionally scaled purchase and total asset amounts for an asset split without
    /// double-scaling <c>PurchaseAmount</c> when mutating the existing asset in place per ERPNext PR #61942
    /// (<c>asset/mapper.py: set_split_asset_values</c>): assigns <c>PurchaseAmount = NetPurchaseAmount</c>.
    /// </summary>
    public static (decimal NetPurchaseAmount, decimal PurchaseAmount, decimal AdditionalAssetCost, decimal TotalAssetCost)
        CalculateSplitAssetAmounts(
            decimal existingNetPurchaseAmount,
            decimal existingAdditionalAssetCost,
            decimal scalingFactor,
            int precision = 2)
    {
        var netPurchase = Math.Round(existingNetPurchaseAmount * scalingFactor, precision, MidpointRounding.AwayFromZero);
        var purchase = netPurchase;
        var additional = Math.Round(existingAdditionalAssetCost * scalingFactor, precision, MidpointRounding.AwayFromZero);
        var total = Math.Round(netPurchase + additional, precision, MidpointRounding.AwayFromZero);
        return (netPurchase, purchase, additional, total);
    }

    /// <summary>
    /// Enforces permissions required to manually create a depreciation Journal Entry per ERPNext PR #61481
    /// (<c>asset/depreciation.py: make_depreciation_entry</c>): requires write permission on both
    /// <c>Asset Depreciation Schedule</c> and <c>Asset</c>, plus read/create access on <c>Journal Entry</c>.
    /// </summary>
    public static void ValidateDepreciationEntryPermissions(
        bool hasScheduleWritePermission,
        bool hasAssetWritePermission,
        bool hasJournalEntryPermission)
    {
        if (!hasScheduleWritePermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not permitted to write Asset Depreciation Schedule.");
        }

        if (!hasAssetWritePermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not permitted to write Asset.");
        }

        if (!hasJournalEntryPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Not permitted to access Journal Entry.");
        }
    }

    /// <summary>
    /// Returns unbooked depreciation schedule rows due on or before <paramref name="adjustmentDate"/>
    /// for the specified finance book per ERPNext PR #71724
    /// (<c>AssetValueAdjustment.get_unposted_due_depreciation</c>).
    /// </summary>
    public static List<DepreciationScheduleEntry> GetUnpostedDueDepreciationEntries(
        Asset asset,
        DateTime adjustmentDate,
        Guid? financeBookId)
    {
        if (asset.DepreciationSchedule == null || asset.DepreciationSchedule.Count == 0)
            return new List<DepreciationScheduleEntry>();

        var cutoff = adjustmentDate.Date;
        return asset.DepreciationSchedule
            .Where(row => !row.IsBooked
                && row.ScheduleDate.Date <= cutoff
                && row.FinanceBookId == financeBookId)
            .OrderBy(row => row.ScheduleDate)
            .ToList();
    }

    /// <summary>
    /// Posts all unbooked depreciation schedule entries due on or before <paramref name="adjustmentDate"/>
    /// before an Asset Value Adjustment is booked, so due rows are not rebuilt from the new adjusted value
    /// per ERPNext PR #71724 (<c>AssetValueAdjustment.post_due_depreciation</c>).
    /// Returns the number of depreciation entries posted.
    /// </summary>
    public async Task<int> PostDueDepreciationBeforeAdjustmentAsync(
        Asset asset,
        DateTime adjustmentDate,
        Guid? financeBookId)
    {
        await RefreshDepreciationScheduleAsync(asset);
        var dueRows = GetUnpostedDueDepreciationEntries(asset, adjustmentDate, financeBookId);
        return await PostDepreciationRowsAsync(asset, dueRows, "prior to value adjustment");
    }

    /// <summary>
    /// Charges depreciation up to the disposal date before the asset leaves the books, per ERPNext
    /// <c>depreciate_asset</c>: rows due by then are posted on their own schedule date, and the days
    /// elapsed since are posted as one pro-rata row on the disposal date. Without it the disposal entry
    /// clears more accumulated depreciation than was ever booked. Covers every finance book.
    /// Returns the number of depreciation entries posted.
    /// </summary>
    public async Task<int> PostDepreciationOnDisposalAsync(Asset asset, DateTime disposalDate)
    {
        if (!asset.CalculateDepreciation)
            return 0;

        await RefreshDepreciationScheduleAsync(asset);

        var posted = 0;
        foreach (var financeBookId in asset.DepreciationSchedule.Select(r => r.FinanceBookId).Distinct().ToList())
        {
            var (dueRows, partialAmount) = asset.GetPendingDepreciationUpTo(disposalDate, financeBookId);
            posted += await PostDepreciationRowsAsync(asset, dueRows, "on disposal");

            if (partialAmount > 0m)
            {
                var partialRow = asset.AddDisposalDepreciation(
                    GuidGenerator.Create(), disposalDate, partialAmount, financeBookId);
                posted += await PostDepreciationRowsAsync(asset, new[] { partialRow }, "on disposal");
            }
        }

        return posted;
    }

    /// <summary>
    /// Posts the depreciation due up to <paramref name="asOfDate"/> in every finance book, per ERPNext
    /// <c>make_depreciation_entry</c>. A row dated in a frozen or closed period cannot be
    /// posted: with <paramref name="skipBlockedRows"/> it stays pending, otherwise the call fails.
    /// Returns the number of entries posted.
    /// </summary>
    public async Task<int> PostDueDepreciationAsync(Asset asset, DateTime asOfDate, bool skipBlockedRows)
    {
        if (!asset.CalculateDepreciation || !Asset.IsDepreciableStatus(asset.Status))
        {
            return 0;
        }

        await RefreshDepreciationScheduleAsync(asset);

        var postingOrchestrator = LazyServiceProvider.LazyGetRequiredService<DocumentPostingOrchestrator>();
        var posted = 0;

        foreach (var financeBookId in asset.DepreciationSchedule.Select(r => r.FinanceBookId).Distinct().ToList())
        {
            if (asset.IsFinanceBookWrittenOff(financeBookId))
                continue;

            var rows = new List<DepreciationScheduleEntry>();
            foreach (var row in GetUnpostedDueDepreciationEntries(asset, asOfDate, financeBookId))
            {
                try
                {
                    await postingOrchestrator.ValidatePostingPeriodAsync(asset.CompanyId, row.ScheduleDate, "JournalEntry");
                    rows.Add(row);
                }
                catch (BusinessException ex) when (skipBlockedRows)
                {
                    Logger.LogWarning(
                        "Depreciation of asset {AssetId} dated {ScheduleDate:yyyy-MM-dd} stays pending: {Code}",
                        asset.Id, row.ScheduleDate, ex.Code);
                }
            }

            posted += await PostDepreciationRowsAsync(asset, rows, "as scheduled");
        }

        // Per ERPNext PR #71740: assets in maintenance or pending repair (OutOfOrder) keep that status while depreciating.
        if (posted > 0 && asset.Status is not (AssetStatus.InMaintenance or AssetStatus.OutOfOrder))
            asset.RecalculateStatus();

        return posted;
    }

    /// <summary>
    /// Records on the asset the month its company's fiscal year starts, and rebuilds the pending rows of a
    /// schedule made before that was recorded. Does nothing on assets that already have it.
    /// </summary>
    public async Task RefreshDepreciationScheduleAsync(Asset asset)
    {
        if (asset.CalculateDepreciation && !asset.FiscalYearStartMonth.HasValue)
            asset.RefreshDepreciationSchedule(await GetFiscalYearStartMonthAsync(asset));
    }

    /// <summary>
    /// First month of the fiscal year the asset is taken into use in, else of the company's setting. Short
    /// and multi-year periods say nothing about the regular year, so they are ignored.
    /// </summary>
    public async Task<int> GetFiscalYearStartMonthAsync(Asset asset)
    {
        var useDate = (asset.AvailableForUseDate ?? asset.PurchaseDate).Date;
        var nextDay = useDate == DateTime.MaxValue.Date ? DateTime.MaxValue : useDate.AddDays(1);
        var fiscalYear = (await _fiscalYearRepository.GetQueryableAsync())
            .FirstOrDefault(fy => fy.CompanyId == asset.CompanyId && !fy.IsShortYear
                && fy.StartDate < nextDay && fy.EndDate >= useDate);
        if (fiscalYear != null && fiscalYear.StartDate.Date.AddYears(1).AddDays(-1) == fiscalYear.EndDate.Date)
            return fiscalYear.StartDate.Month;

        var company = await _companyRepository.FindAsync(asset.CompanyId);
        return company?.FiscalYearStartMonth is >= 1 and <= 12 ? company.FiscalYearStartMonth : 1;
    }

    private async Task<List<FiscalYear>> GetOpenFiscalYearsAsync(Guid companyId) =>
        (await _fiscalYearRepository.GetQueryableAsync())
            .Where(fy => fy.CompanyId == companyId && !fy.IsClosed)
            .ToList();

    private static FiscalYear? FindFiscalYear(List<FiscalYear> fiscalYears, DateTime date) =>
        fiscalYears.FirstOrDefault(fy => fy.StartDate.Date <= date.Date && fy.EndDate.Date >= date.Date);

    /// <summary>
    /// Guards selling or scrapping an asset, per ERPNext <c>validate_asset_for_scrap</c> and
    /// <c>validate_scrap_date</c>.
    /// </summary>
    public static void ValidateForDisposal(Asset asset, DateTime disposalDate)
    {
        if (asset.Status is AssetStatus.Draft or AssetStatus.WorkInProgress or AssetStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (asset.Status is AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Capitalized)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Asset {asset.AssetName} is already {asset.Status}.");
        }

        if (disposalDate.Date < asset.PurchaseDate.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Disposal date cannot be before the purchase date {asset.PurchaseDate:yyyy-MM-dd}.");
        }

        var lastBooked = asset.GetLastBookedDepreciationDate();
        if (asset.CalculateDepreciation && lastBooked.HasValue && disposalDate.Date < lastBooked.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Asset cannot be disposed before the last depreciation entry dated {lastBooked.Value:yyyy-MM-dd}.");
        }
    }

    /// <summary>
    /// Posts one Journal Entry per schedule row on the row's own date, books the row and lowers the
    /// value of its finance book.
    /// </summary>
    private async Task<int> PostDepreciationRowsAsync(
        Asset asset,
        IReadOnlyCollection<DepreciationScheduleEntry> rows,
        string reason)
    {
        if (rows.Count == 0)
            return 0;

        var category = asset.AssetCategoryId.HasValue
            ? (await _categoryRepository.WithDetailsAsync(c => c.Accounts))
                ?.FirstOrDefault(c => c.Id == asset.AssetCategoryId.Value)
                ?? await _categoryRepository.FindAsync(asset.AssetCategoryId.Value)
            : null;
        var company = await _companyRepository.FindAsync(asset.CompanyId);
        var categoryAccounts = category?.GetAccountForCompany(asset.CompanyId);

        var depExpenseAccountId = categoryAccounts?.DepreciationExpenseAccountId
            ?? category?.DepreciationAccountId
            ?? company?.DepreciationExpenseAccountId;
        var accumDepAccountId = categoryAccounts?.AccumulatedDepreciationAccountId
            ?? category?.AccumulatedDepreciationAccountId
            ?? company?.AccumulatedDepreciationAccountId;

        if (!depExpenseAccountId.HasValue || !accumDepAccountId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AssetValueAdjustmentAccountMissing)
                .WithData("assetName", asset.AssetName)
                .WithData("accountField", "DepreciationAccounts");
        }

        var openFiscalYears = await GetOpenFiscalYearsAsync(asset.CompanyId);

        var effectiveCostCenterId = asset.CostCenterId ?? company?.DefaultCostCenterId;
        var postedCount = 0;

        foreach (var entry in rows)
        {
            var fiscalYear = FindFiscalYear(openFiscalYears, entry.ScheduleDate);
            if (fiscalYear == null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.FiscalYearClosed)
                    .WithData("postingDate", entry.ScheduleDate.ToString("yyyy-MM-dd"));
            }

            var deprAmount = Math.Round(entry.DepreciationAmount, 2, MidpointRounding.AwayFromZero);
            if (deprAmount <= 0m)
                continue;

            var detail = asset.DepreciationDetails?.FirstOrDefault(d => d.FinanceBookId == entry.FinanceBookId);
            var jeNumber = await _numberGenerator.GenerateAsync("JE", asset.CompanyId);
            var je = new JournalEntry(
                GuidGenerator.Create(),
                asset.CompanyId,
                fiscalYear.Id,
                entry.ScheduleDate,
                asset.TenantId)
            {
                EntryNumber = jeNumber,
                ReferenceType = "Asset",
                ReferenceId = asset.Id,
                Narration = $"Depreciation of {asset.AssetName} {reason}",
            };

            // Reports leave out the entries of other finance books by this name.
            var financeBook = await GetFinanceBookNameAsync(entry.FinanceBookId);
            je.AddLineWithDimensions(depExpenseAccountId.Value, deprAmount, isDebit: true,
                costCenterId: effectiveCostCenterId, financeBook: financeBook,
                description: $"Depreciation of {asset.AssetName}");
            je.AddLineWithDimensions(accumDepAccountId.Value, deprAmount, isDebit: false,
                costCenterId: effectiveCostCenterId, financeBook: financeBook,
                description: $"Accumulated depreciation - {asset.AssetName}");

            je.Validate();
            je.Post();
            await _journalEntryRepository.InsertAsync(je);

            entry.Book(je.Id);

            if (detail != null)
            {
                detail.ValueAfterDepreciation = Math.Max(0m, detail.ValueAfterDepreciation - deprAmount);
            }
            else
            {
                asset.ValueAfterDepreciation = Math.Max(0m, asset.ValueAfterDepreciation - deprAmount);
            }

            postedCount++;
        }

        if (asset.DepreciationDetails is { Count: > 0 })
        {
            asset.SyncValueAfterDepreciation();
        }

        return postedCount;
    }

    private async Task<string?> GetFinanceBookNameAsync(Guid? financeBookId)
    {
        if (!financeBookId.HasValue)
            return null;

        var repository = LazyServiceProvider.LazyGetRequiredService<IRepository<FinanceBook, Guid>>();
        return (await repository.FindAsync(financeBookId.Value))?.Name;
    }

    /// <summary>
    /// Returns true when rescheduled depreciation counts booked duration in calendar days rather than
    /// whole months per ERPNext PR #71725 (<c>DepreciationScheduleController.counts_booked_days</c>):
    /// daily pro-rata schedules are charged per day, whereas shift-based schedules are charged by shift factor.
    /// </summary>
    public static bool CountsBookedDays(bool dailyProRataBased, bool shiftBased)
        => dailyProRataBased && !shiftBased;

    /// <summary>
    /// Computes elapsed years by day-counting each schedule sub-period against its schedule date's fiscal year
    /// length (365 or 366 days) per ERPNext PR #71725 (<c>DepreciationScheduleController.get_elapsed_years_by_days</c>).
    /// </summary>
    public static double GetElapsedYearsByDays(
        DateTime fromDate,
        DateTime toDate,
        DateTime depreciationStartDate,
        int frequencyMonths,
        Func<DateTime, (DateTime Start, DateTime End)> getFiscalYear)
    {
        if (frequencyMonths <= 0)
            throw new ArgumentOutOfRangeException(nameof(frequencyMonths));

        var current = fromDate.Date;
        var end = toDate.Date;
        double years = 0d;

        while (current <= end)
        {
            var periodEnd = GetSchedulePeriodEndDate(current, depreciationStartDate.Date, frequencyMonths);
            if (periodEnd > end)
                periodEnd = end;

            var (fyStart, fyEnd) = getFiscalYear(periodEnd);
            var elapsedDays = (periodEnd - current).Days + 1;
            var fyDays = (fyEnd.Date - fyStart.Date).Days + 1;
            if (fyDays > 0)
            {
                years += (double)elapsedDays / fyDays;
            }

            current = periodEnd.AddDays(1);
        }

        return years;
    }

    /// <summary>
    /// Resolves the schedule period end date covering <paramref name="date"/> for a regular schedule
    /// starting at <paramref name="depreciationStartDate"/> with <paramref name="frequencyMonths"/> spacing
    /// per ERPNext PR #71725 (<c>DepreciationScheduleController.get_period_end_date</c>).
    /// </summary>
    public static DateTime GetSchedulePeriodEndDate(DateTime date, DateTime depreciationStartDate, int frequencyMonths)
    {
        var isMonthEnd = depreciationStartDate.Day == DateTime.DaysInMonth(depreciationStartDate.Year, depreciationStartDate.Month);
        var rowIdx = ((date.Year - depreciationStartDate.Year) * 12 + (date.Month - depreciationStartDate.Month)) / frequencyMonths;

        DateTime NextDate(int idx)
        {
            var candidate = depreciationStartDate.AddMonths(idx * frequencyMonths);
            if (isMonthEnd)
            {
                candidate = new DateTime(candidate.Year, candidate.Month, DateTime.DaysInMonth(candidate.Year, candidate.Month));
            }
            return candidate;
        }

        var scheduleDate = NextDate(rowIdx);
        if (scheduleDate < date.Date)
        {
            scheduleDate = NextDate(rowIdx + 1);
        }

        return scheduleDate;
    }

    /// <summary>
    /// Computes months covered between <paramref name="previousDate"/> and <paramref name="scheduleDate"/>
    /// for daily pro-rata reschedule per ERPNext PR #71725 (<c>DepreciationScheduleController.get_months_covered</c>).
    /// </summary>
    public static double GetMonthsCoveredForReschedule(
        DateTime previousDate,
        DateTime scheduleDate,
        DateTime depreciationStartDate,
        int frequencyMonths,
        bool dailyProRataBased,
        bool shiftBased,
        Func<DateTime, (DateTime Start, DateTime End)> getFiscalYear)
    {
        var fromDate = previousDate.Date.AddDays(1);
        if (CountsBookedDays(dailyProRataBased, shiftBased))
        {
            return GetElapsedYearsByDays(fromDate, scheduleDate.Date, depreciationStartDate, frequencyMonths, getFiscalYear) * 12d;
        }

        var expectedEnd = GetSchedulePeriodEndDate(fromDate, depreciationStartDate, frequencyMonths);
        if (expectedEnd == scheduleDate.Date && previousDate.Date == GetSchedulePeriodEndDate(previousDate.Date, depreciationStartDate, frequencyMonths))
        {
            return frequencyMonths;
        }

        var totalPeriodDays = (expectedEnd - previousDate.Date).Days;
        var coveredDays = (scheduleDate.Date - previousDate.Date).Days;
        return totalPeriodDays > 0 ? frequencyMonths * ((double)coveredDays / totalPeriodDays) : frequencyMonths;
    }

    /// <summary>
    /// Computes the reference <c>prev_depreciation_start_date</c> used to test whether a Straight Line / Manual
    /// asset has a pro-rata first period per ERPNext PR #71691 &amp; PR #72595
    /// (<c>DepreciationScheduleController</c>):
    /// - For brand-new assets (<paramref name="openingNumberOfBookedDepreciations"/> == 0), keeps the exact
    ///   mid-month <paramref name="depreciationStartDate"/> so the first row is pro-rated accurately.
    /// - For existing assets with opening booked depreciations (&gt; 0), snaps to month-end because booked
    ///   opening periods are counted as whole months of use.
    /// </summary>
    public static DateTime GetProRataPreviousDepreciationStartDate(
        DateTime depreciationStartDate,
        int frequencyMonths,
        int openingNumberOfBookedDepreciations)
    {
        var prev = depreciationStartDate.Date.AddMonths(-frequencyMonths * openingNumberOfBookedDepreciations);
        if (openingNumberOfBookedDepreciations > 0)
        {
            prev = new DateTime(prev.Year, prev.Month, DateTime.DaysInMonth(prev.Year, prev.Month));
        }

        return prev;
    }

    /// <summary>
    /// Computes a schedule row's period share for shift-based pro-rata depreciation per ERPNext PR #71721
    /// (<c>StraightLineMethod.get_period_share</c>):
    /// first pro-rata row (when no opening accumulated depreciation) gets <paramref name="firstPeriodShare"/>,
    /// final pro-rata row gets <c>1 - firstPeriodShare</c>, and all full rows get <c>1</c>.
    /// </summary>
    public static decimal CalculateShiftBasedPeriodShare(
        int rowIndex,
        int finalNumberOfDepreciations,
        bool hasProRata,
        decimal firstPeriodShare,
        decimal openingAccumulatedDepreciation = 0m)
    {
        if (!hasProRata)
            return 1m;

        if (rowIndex == 0 && openingAccumulatedDepreciation == 0m)
            return firstPeriodShare;

        if (rowIndex == finalNumberOfDepreciations - 1)
            return 1m - firstPeriodShare;

        return 1m;
    }

    /// <summary>
    /// Computes a shift-based Straight Line row's depreciation amount weighting unbooked shift factors
    /// by each row's pro-rata period share per ERPNext PR #71721 (<c>StraightLineMethod.get_depreciation_amount</c>).
    /// </summary>
    public static decimal CalculateShiftBasedDepreciationAmount(
        decimal depreciableValue,
        int rowIndex,
        IReadOnlyList<(decimal ShiftFactor, bool IsBooked)> rows,
        bool hasProRata,
        decimal firstPeriodShare,
        decimal openingAccumulatedDepreciation = 0m,
        int precision = 2)
    {
        if (rows == null || rowIndex < 0 || rowIndex >= rows.Count)
            return 0m;

        decimal weightedSum = 0m;
        for (int idx = 0; idx < rows.Count; idx++)
        {
            if (rows[idx].IsBooked)
                continue;
            var share = CalculateShiftBasedPeriodShare(idx, rows.Count, hasProRata, firstPeriodShare, openingAccumulatedDepreciation);
            weightedSum += rows[idx].ShiftFactor * share;
        }

        if (weightedSum <= 0m)
            return 0m;

        var rowShare = CalculateShiftBasedPeriodShare(rowIndex, rows.Count, hasProRata, firstPeriodShare, openingAccumulatedDepreciation);
        return Math.Round((depreciableValue / weightedSum) * rows[rowIndex].ShiftFactor * rowShare, precision, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes the fiscal-year opening Written Down Value when rescheduling mid-year by adding back
    /// depreciation rows already booked on or after <paramref name="fiscalYearStartDate"/> per ERPNext PR #71689
    /// (<c>DepreciationScheduleController.get_fiscal_year_opening_value</c>).
    /// </summary>
    public static decimal CalculateFiscalYearOpeningWdv(
        decimal pendingDepreciationAmount,
        IEnumerable<(DateTime ScheduleDate, decimal DepreciationAmount, bool IsBooked)>? existingScheduleRows,
        DateTime fiscalYearStartDate)
    {
        var bookedSinceFyStart = existingScheduleRows == null
            ? 0m
            : existingScheduleRows
                .Where(r => r.IsBooked && r.ScheduleDate.Date >= fiscalYearStartDate.Date)
                .Sum(r => r.DepreciationAmount);

        return pendingDepreciationAmount + bookedSinceFyStart;
    }

    /// <summary>
    /// Advances or rewinds a depreciation schedule date by <paramref name="periodOffset"/> periods of
    /// <paramref name="frequencyMonths"/> months, snapping to the month's last day when
    /// <paramref name="shouldGetLastDay"/> is true (e.g. month-end posting schedule) per ERPNext PR #71722.
    /// </summary>
    public static DateTime GetOffsetScheduleDate(
        DateTime depreciationStartDate,
        int periodOffset,
        int frequencyMonths,
        bool shouldGetLastDay = true)
    {
        var shifted = depreciationStartDate.Date.AddMonths(periodOffset * frequencyMonths);
        if (shouldGetLastDay)
        {
            return new DateTime(shifted.Year, shifted.Month, DateTime.DaysInMonth(shifted.Year, shifted.Month));
        }

        return shifted;
    }

    /// <summary>
    /// Computes the first pending period's start date (<c>from_date</c>) for an existing asset with
    /// opening booked depreciations per ERPNext PR #71722
    /// (<c>deppreciation_schedule_controller.py: _get_modified_available_for_use_date_for_existing_assets</c>):
    /// steps back 1 schedule period using <see cref="GetOffsetScheduleDate"/> (respecting month-end posting
    /// dates) and adds 1 day, without erroneously snapping <c>from_date</c> to month-end afterwards.
    /// </summary>
    public static DateTime CalculateExistingAssetFirstPendingPeriodStartDate(
        DateTime depreciationStartDate,
        int frequencyMonths,
        int openingNumberOfBookedDepreciations,
        DateTime availableForUseDate,
        bool shouldGetLastDay = true)
    {
        if (openingNumberOfBookedDepreciations > 0)
        {
            return GetOffsetScheduleDate(depreciationStartDate, -1, frequencyMonths, shouldGetLastDay).AddDays(1);
        }

        return availableForUseDate.Date;
    }

    /// <summary>
    /// Computes the last booked depreciation date for an existing asset per ERPNext PR #71722
    /// (<c>deppreciation_schedule_controller.py: get_last_depreciation_date</c>):
    /// returns the prior booked schedule row date when present, otherwise steps back 1 schedule period
    /// via <see cref="GetOffsetScheduleDate"/> when <paramref name="openingNumberOfBookedDepreciations"/> &gt; 0.
    /// </summary>
    public static DateTime? CalculateExistingAssetLastBookedDepreciationDate(
        DateTime depreciationStartDate,
        int frequencyMonths,
        int openingNumberOfBookedDepreciations,
        DateTime? priorBookedRowScheduleDate = null,
        bool shouldGetLastDay = true)
    {
        if (priorBookedRowScheduleDate.HasValue)
        {
            return priorBookedRowScheduleDate.Value.Date;
        }

        if (openingNumberOfBookedDepreciations > 0)
        {
            return GetOffsetScheduleDate(depreciationStartDate, -1, frequencyMonths, shouldGetLastDay);
        }

        return null;
    }
}

/// <summary>Accounts and cost center used by the entry that removes an asset from the books.</summary>
public sealed record AssetDisposalAccounts(
    Guid FixedAssetAccountId,
    Guid? AccumulatedDepreciationAccountId,
    Guid? DisposalAccountId,
    Guid? CostCenterId);
