using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Assets.Entities;

public class Asset : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }

    public string AssetNumber { get; set; } = null!;
    public string AssetName { get; set; } = null!;
    public AssetStatus Status { get; private set; }

    public Guid CompanyId { get; set; }
    public Guid? AssetCategoryId { get; set; }
    public Guid? ItemId { get; set; }

    /// <summary>Denormalized display name, kept in sync with <see cref="LocationId"/> when set.</summary>
    public string? Location { get; set; }

    /// <summary>Link to the Location master (hierarchical, tree-based). Null = free-text Location only.</summary>
    public Guid? LocationId { get; set; }

    public Guid? CustodianEmployeeId { get; set; }

    /// <summary>Cost Center responsible for this asset and receiving depreciation expense postings.</summary>
    public Guid? CostCenterId { get; set; }

    // Purchase
    public DateTime PurchaseDate { get; set; }
    public decimal PurchaseAmount { get; set; }
    public decimal AdditionalCost { get; set; }
    public decimal TotalAssetCost => PurchaseAmount + AdditionalCost;

    /// <summary>Cumulative revaluation/impairment adjustment amount (PR #61459 / #61462).</summary>
    public decimal ValueAdjustmentAmount { get; set; }

    /// <summary>Gross asset value including revaluation/impairment adjustments (PR #61462).</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public decimal GrossAssetValue => TotalAssetCost + ValueAdjustmentAmount;

    /// <summary>Whether the WDV rate of depreciation was entered manually rather than derived from salvage value (PR #61473).</summary>
    public bool IsRateOfDepreciationEntered { get; set; }

    /// <summary>Asset quantity (default: 1). Multiple quantity assets can be split.</summary>
    public int AssetQuantity { get; set; } = 1;

    /// <summary>Original asset ID if this asset was created by splitting another asset.</summary>
    public Guid? SplitFromAssetId { get; set; }

    /// <summary>
    /// Indicates this asset is a composite / CWIP (Capital Work in Progress) asset.
    /// Per ERPNext commit 3855536ef1: unsubmitted composite assets have status 'WorkInProgress'.
    /// </summary>
    public bool IsCompositeAsset
    {
        get => _isCompositeAsset;
        set
        {
            _isCompositeAsset = value;
            if (_isCompositeAsset)
            {
                _isCompositeComponent = false;
                if (Status == AssetStatus.Draft)
                {
                    Status = AssetStatus.WorkInProgress;
                }
            }
            else if (Status == AssetStatus.WorkInProgress && !_isCompositeAsset)
            {
                Status = AssetStatus.Draft;
            }
        }
    }
    private bool _isCompositeAsset;

    /// <summary>
    /// Indicates this asset is a composite component asset (waiting to be capitalized into a composite asset).
    /// Per ERPNext commit 0f5be4b245: component assets do not calculate depreciation, do not require
    /// AvailableForUseDate, and do not post standalone fixed asset GL entries upon creation.
    /// </summary>
    public bool IsCompositeComponent
    {
        get => _isCompositeComponent;
        set
        {
            _isCompositeComponent = value;
            if (_isCompositeComponent)
            {
                _isCompositeAsset = false;
                CalculateDepreciation = false;
            }
        }
    }
    private bool _isCompositeComponent;

    /// <summary>Source Purchase Receipt that created this asset (for return validation).</summary>
    public Guid? PurchaseReceiptId { get; set; }

    /// <summary>Source Purchase Receipt Item row that created this asset (ERPNext PR #62091).</summary>
    public Guid? PurchaseReceiptItemId { get; set; }

    /// <summary>Source Purchase Invoice that created this asset (for return validation).</summary>
    public Guid? PurchaseInvoiceId { get; set; }

    /// <summary>Source Purchase Invoice Item row that created this asset (ERPNext PR #62091).</summary>
    public Guid? PurchaseInvoiceItemId { get; set; }

    // Depreciation
    public bool CalculateDepreciation
    {
        get => !_isCompositeComponent && _calculateDepreciation;
        set => _calculateDepreciation = !_isCompositeComponent && value;
    }
    private bool _calculateDepreciation;
    public DepreciationMethod DepreciationMethod { get; set; }
    public int UsefulLifeMonths { get; set; }
    public decimal DepreciationRate { get; set; }
    public int FrequencyMonths { get; set; } = 12;
    public DateTime? AvailableForUseDate { get; set; }
    public decimal OpeningAccumulatedDepreciation { get; set; }
    /// <summary>
    /// Number of depreciations already booked in legacy system (for imported/existing assets).
    /// Per ERPNext PR #59304 / commit 56f24a6adf.
    /// </summary>
    public int OpeningNumberOfBookedDepreciations { get; set; }
    /// <summary>
    /// Date when depreciation starts for this asset (for imported/existing assets).
    /// Per ERPNext PR #59304 / commit 56f24a6adf.
    /// </summary>
    public DateTime? DepreciationStartDate { get; set; }
    /// <summary>Expected residual/salvage value at end of useful life (ERPNext commit 2a89bac11d).</summary>
    public decimal ExpectedValueAfterUsefulLife { get; set; }
    public decimal ValueAfterDepreciation { get; set; }
    public bool IsFullyDepreciated { get; set; }
    /// <summary>
    /// Snapshot of AccountsSettings.CalculateDeprUsingTotalDays at asset creation — captured
    /// once rather than re-read live, so a later change to the company-wide setting doesn't
    /// retroactively alter an existing asset's already-communicated schedule. When true,
    /// Straight Line periods are weighted by actual elapsed calendar days instead of divided
    /// equally, so a period spanning a shorter month depreciates proportionally less.
    /// </summary>
    public bool UseTotalDaysForDepreciation { get; set; }

    /// <summary>
    /// First month of the company's fiscal year, which declining-balance depreciation is charged by.
    /// Null on assets whose schedule predates it; see <see cref="RefreshDepreciationSchedule"/>.
    /// </summary>
    public int? FiscalYearStartMonth { get; set; }

    // Disposal
    public DateTime? DisposalDate { get; set; }
    public decimal? DisposalAmount { get; set; }

    /// <summary>Journal Entry that removed the asset from the books (ERPNext <c>journal_entry_for_scrap</c>).</summary>
    public Guid? DisposalJournalEntryId { get; set; }

    public string? Notes { get; set; }

    public List<DepreciationScheduleEntry> DepreciationSchedule { get; private set; } = new();

    /// <summary>
    /// Per-finance-book depreciation settings. Each entry defines method, rate, frequency
    /// for a specific finance book. Enables multi-book depreciation (tax vs management).
    /// Per gotcha #64: asset status driven by DEFAULT finance book, not first.
    /// </summary>
    public List<AssetDepreciationDetail> DepreciationDetails { get; private set; } = new();

    /// <summary>
    /// Finance book that drives the book value and status on the asset itself, as ERPNext's
    /// <c>default_finance_book</c>. Fixed while a draft, so a later change of the company's default book
    /// does not move an asset to other figures.
    /// </summary>
    public Guid? DefaultFinanceBookId { get; set; }

    protected Asset() { }

    public Asset(Guid id, Guid companyId, string assetNumber, string assetName,
        DateTime purchaseDate, decimal purchaseAmount, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        AssetNumber = assetNumber;
        AssetName = assetName;
        PurchaseDate = purchaseDate;
        PurchaseAmount = purchaseAmount;
        ValueAfterDepreciation = purchaseAmount;
        Status = AssetStatus.Draft;
        TenantId = tenantId;
    }

    /// <summary>
    /// Calculates purchase amount for auto-created assets from purchase documents.
    /// Per ERPNext PR #57618: uses valuation_rate × qty (not base_net_amount)
    /// because valuation rate includes landed costs and other adjustments.
    /// </summary>
    public static decimal CalculatePurchaseAmountFromValuation(decimal valuationRate, decimal qty)
        => valuationRate * qty;

    public void Submit()
    {
        if (Status != AssetStatus.Draft && Status != AssetStatus.WorkInProgress)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        ValidateManualSchedule();
        Status = AssetStatus.Submitted;
    }

    /// <summary>
    /// Validates a manual depreciation schedule.
    /// Per ERPNext PR #59883 / commit 5e523af409 & a093e4ac36:
    /// - Requires positive amounts per row
    /// - Schedule date on or after AvailableForUseDate
    /// - Total unbooked depreciation must match depreciable value (ValueAfterDepreciation - ExpectedValueAfterUsefulLife)
    /// - Recomputes accumulated depreciation
    /// </summary>
    public void ValidateManualSchedule()
    {
        if (DepreciationDetails.Count == 0)
        {
            if (DepreciationMethod == DepreciationMethod.Manual)
            {
                ValidateManualRows(DepreciationSchedule, ValueAfterDepreciation - ExpectedValueAfterUsefulLife,
                    OpeningAccumulatedDepreciation);
            }

            return;
        }

        foreach (var detail in DepreciationDetails.Where(d => d.DepreciationMethod == DepreciationMethod.Manual))
        {
            ValidateManualRows(GetScheduleRows(detail.FinanceBookId),
                detail.ValueAfterDepreciation - detail.ExpectedValueAfterUsefulLife, detail.OpeningAccumulatedDepreciation);
        }
    }

    private void ValidateManualRows(
        IReadOnlyList<DepreciationScheduleEntry> rows, decimal depreciableAmount, decimal openingAccumulated)
    {
        if (rows.Count == 0)
            return;

        var availableDate = AvailableForUseDate ?? PurchaseDate;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.DepreciationAmount <= 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{i + 1}: Depreciation Amount must be greater than zero");
            }

            if (row.ScheduleDate < availableDate)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Row #{i + 1}: Schedule Date cannot be before the Available-for-use Date {availableDate:d}");
            }
        }

        var unbookedAmount = rows.Where(d => !d.IsBooked).Sum(d => d.DepreciationAmount);
        if (Math.Round(unbookedAmount, 2) != Math.Round(depreciableAmount, 2))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Total Depreciation Amount {unbookedAmount:N2} must be equal to the depreciable value {depreciableAmount:N2}");
        }

        var accumulated = openingAccumulated;
        foreach (var row in rows.OrderBy(d => d.ScheduleDate))
        {
            accumulated += row.DepreciationAmount;
            row.AccumulatedDepreciation = accumulated;
        }
    }

    /// <summary>
    /// Synchronizes header ValueAfterDepreciation with the default finance book's value.
    /// Per ERPNext PR #59883 / commit a1ff01724d: prevents summing multi-book depreciation into header.
    /// </summary>
    public void SyncValueAfterDepreciation()
    {
        if (!CalculateDepreciation || DepreciationDetails.Count == 0)
            return;

        ValueAfterDepreciation = GetDefaultDepreciationDetail()!.ValueAfterDepreciation;
        RecalculateStatus();
    }

    public void MarkPartiallyDepreciated()
    {
        if (Status is not (AssetStatus.Submitted or AssetStatus.PartiallyDepreciated))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = AssetStatus.PartiallyDepreciated;
    }

    public void MarkFullyDepreciated()
    {
        Status = AssetStatus.FullyDepreciated;
        IsFullyDepreciated = true;
        ValueAfterDepreciation = 0;
    }

    public void Sell(DateTime disposalDate, decimal disposalAmount)
    {
        if (Status is AssetStatus.Draft or AssetStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = AssetStatus.Sold;
        DisposalDate = disposalDate;
        DisposalAmount = disposalAmount;
    }

    public void Scrap(DateTime disposalDate)
    {
        if (Status is AssetStatus.Draft or AssetStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = AssetStatus.Scrapped;
        DisposalDate = disposalDate;
        DisposalAmount = 0;
    }

    /// <summary>
    /// Checks if the asset was disposed on or before the given reporting end date.
    /// Per ERPNext PR #59928 / commit 7e4cabcd5c: an asset sold/scrapped/capitalized AFTER the report's end date
    /// is still held during the period and retains its book value.
    /// </summary>
    public bool IsDisposedBy(DateTime? asOfDate)
    {
        if (Status is not (AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Capitalized))
            return false;

        if (!asOfDate.HasValue || !DisposalDate.HasValue)
            return true;

        return DisposalDate.Value.Date <= asOfDate.Value.Date;
    }

    /// <summary>
    /// Computes the asset's book value as of an optional reporting date, taking into account
    /// depreciation, revaluations, and disposal date.
    /// Per ERPNext PR #59928 / commit 7e4cabcd5c: returns 0 only when disposed on or before asOfDate.
    /// </summary>
    public decimal GetAssetValueAsOf(DateTime? asOfDate, decimal bookedDepreciationAmount = 0m, decimal revaluationAdjustmentAmount = 0m)
    {
        if (IsDisposedBy(asOfDate))
            return 0m;

        return TotalAssetCost - OpeningAccumulatedDepreciation - bookedDepreciationAmount + revaluationAdjustmentAmount;
    }

    /// <summary>
    /// Cancels the asset. Allowed for Draft, and for Submitted/PartiallyDepreciated/
    /// FullyDepreciated assets that have no GL-posted depreciation outstanding — cancelling
    /// those is then a pure status change, no reversal needed here. If depreciation has been
    /// booked, the caller must reverse it first via ReverseAllBookedDepreciation() (which
    /// itself requires every booked entry's Journal Entry to already be reversed via
    /// DocumentPostingOrchestrator — same "caller reverses GL, this only updates state"
    /// contract Restore() uses). Still blocked for InMaintenance/Sold/Scrapped (per ERPNext:
    /// complete maintenance, or restore/un-sell first). Once Cancelled,
    /// DepreciationSchedulerJob's own status filter (Status != Cancelled) stops it from ever
    /// posting the remaining schedule.
    /// </summary>
    public void Cancel()
    {
        var hasBookedDepreciation = DepreciationSchedule.Any(e => e.IsBooked);
        var cancellable = Status == AssetStatus.Draft
            || (Status is AssetStatus.Submitted or AssetStatus.PartiallyDepreciated or AssetStatus.FullyDepreciated
                && !hasBookedDepreciation);

        if (!cancellable)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        Status = AssetStatus.Cancelled;
    }

    /// <summary>
    /// Validates whether the depreciation schedule can be cancelled directly.
    /// Per ERPNext PR #59883 / commit a1c275a6ee: block cancelling the depreciation schedule
    /// of a submitted asset on its own. Cancel the Asset instead.
    /// </summary>
    public void ValidateCanCancelDepreciationSchedule(bool isReschedulingOrAssetCancellation = false)
    {
        if (isReschedulingOrAssetCancellation)
            return;

        if (Status is AssetStatus.Submitted or AssetStatus.PartiallyDepreciated or AssetStatus.FullyDepreciated)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotCancelScheduleOfSubmittedAsset)
                .WithData("assetNumber", AssetNumber);
        }
    }

    /// <summary>
    /// Resets depreciation state ahead of a full cancel from PartiallyDepreciated/
    /// FullyDepreciated — clears the schedule and regenerates it fresh (as if no periods had
    /// ever been booked), and resets each finance book's tracked value. Caller MUST reverse
    /// every currently-booked entry's Journal Entry via
    /// DocumentPostingOrchestrator.ReverseGlForJournalEntryAsync BEFORE calling this — it only
    /// updates the asset's own schedule/value state, matching Restore()'s GL-then-state
    /// ordering contract.
    /// </summary>
    public void ReverseAllBookedDepreciation()
    {
        DepreciationSchedule.Clear();
        ValueAfterDepreciation = TotalAssetCost - OpeningAccumulatedDepreciation;
        IsFullyDepreciated = false;

        foreach (var detail in DepreciationDetails)
        {
            detail.ValueAfterDepreciation = detail.NetPurchaseAmount - detail.OpeningAccumulatedDepreciation;
        }

        GenerateDepreciationSchedule();
    }

    /// <summary>
    /// Reverses a scrap — restores the asset's pre-disposal status and clears the disposal
    /// fields. Scrap-only, matching ERPNext's restore_asset (a sold asset has real external
    /// proceeds/counterparty and isn't reversible this way). Caller is responsible for
    /// reversing the disposal GL entry first (DocumentPostingOrchestrator.ReverseGlForDocumentAsync)
    /// — this method only updates the asset's own state.
    /// </summary>
    public void Restore()
    {
        if (Status != AssetStatus.Scrapped)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        DisposalDate = null;
        DisposalAmount = null;
        DisposalJournalEntryId = null;
        Status = AssetStatus.Submitted;
        RecalculateStatus();
    }

    /// <summary>
    /// Reverses an asset sale when the linked Sales Invoice is cancelled.
    /// Restores pre-sale status and clears disposal fields.
    /// </summary>
    public void Unsell()
    {
        if (Status != AssetStatus.Sold)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        DisposalDate = null;
        DisposalAmount = null;
        DisposalJournalEntryId = null;
        Status = AssetStatus.Submitted;
        RecalculateStatus();
    }

    /// <summary>
    /// Marks this asset as consumed/capitalized into another asset.
    /// Per ERPNext commit 2391c859b2 / a121c30b56.
    /// </summary>
    public void MarkAsCapitalized(DateTime disposalDate)
    {
        Status = AssetStatus.Capitalized;
        DisposalDate = disposalDate;
    }

    /// <summary>
    /// Restores a previously capitalized asset when the capitalization is cancelled.
    /// Per ERPNext commit 2391c859b2 / a121c30b56.
    /// </summary>
    public void RestoreFromCapitalization()
    {
        if (Status != AssetStatus.Capitalized) return;
        DisposalDate = null;
        Status = AssetStatus.Submitted;
        RecalculateStatus();
        if (CalculateDepreciation)
        {
            GenerateDepreciationSchedule();
        }
    }

    /// <summary>
    /// Sets asset status to InMaintenance when open maintenance logs are due on or before today.
    /// Per ERPNext PR #59998 (commit 730bb168b7) and PR #63884 (<c>asset.py: get_maintenance_status</c>):
    /// a FullyDepreciated asset has nothing left to depreciate and keeps FullyDepreciated, and an
    /// OutOfOrder asset under pending repair keeps OutOfOrder.
    /// </summary>
    public void SetInMaintenance()
    {
        if (Status is AssetStatus.Sold
            or AssetStatus.Scrapped
            or AssetStatus.Cancelled
            or AssetStatus.Draft
            or AssetStatus.Capitalized
            or AssetStatus.WorkInProgress
            or AssetStatus.FullyDepreciated
            or AssetStatus.OutOfOrder)
            return;
        Status = AssetStatus.InMaintenance;
    }

    /// <summary>
    /// Resolves effective maintenance/repair lifecycle status per ERPNext PR #63884
    /// (<c>asset.py: get_maintenance_status</c>): pending repair takes precedence (<c>OutOfOrder</c>),
    /// then due maintenance (<c>InMaintenance</c>) unless already <c>FullyDepreciated</c>.
    /// </summary>
    public static AssetStatus ResolveMaintenanceLifecycleStatus(
        AssetStatus baseStatus,
        bool hasPendingRepair,
        bool hasDueMaintenance)
    {
        if (hasPendingRepair)
            return AssetStatus.OutOfOrder;

        if (baseStatus != AssetStatus.FullyDepreciated && hasDueMaintenance)
            return AssetStatus.InMaintenance;

        return baseStatus;
    }

    /// <summary>
    /// Resets asset status from InMaintenance back to its standard lifecycle status.
    /// Per ERPNext PR #59998 / commit 730bb168b7.
    /// </summary>
    public void ResetMaintenanceStatus()
    {
        if (Status != AssetStatus.InMaintenance) return;
        RecalculateStatus();
    }

    /// <summary>
    /// Computes depreciation rate and initial value after depreciation.
    /// Per ERPNext commit 48311ee5c5: called on asset creation/update before checking CalculateDepreciation.
    /// </summary>
    public void SetDepreciationRateAndValueAfterDepreciation()
    {
        if (SplitFromAssetId.HasValue) return;

        IsRateOfDepreciationEntered = IsEnteredDepreciationRate();
        ValueAfterDepreciation = TotalAssetCost + ValueAdjustmentAmount - OpeningAccumulatedDepreciation;
        if (UsefulLifeMonths > 0 && FrequencyMonths > 0)
        {
            if (DepreciationMethod == DepreciationMethod.DoubleDecliningBalance)
            {
                DepreciationRate = Math.Round(200m * 12m / UsefulLifeMonths, 4);
            }
            else if (DepreciationRate == 0 && DepreciationMethod == DepreciationMethod.WrittenDownValue)
            {
                // Stays 0 without a salvage value, which ValidateForSubmission then refuses.
                DepreciationRate = CalculateWrittenDownValueRate(
                    ValueAfterDepreciation, ExpectedValueAfterUsefulLife, GetPendingLifeMonths(OpeningNumberOfBookedDepreciations));
            }
            else if (DepreciationRate == 0 && UsefulLifeMonths >= FrequencyMonths)
            {
                DepreciationRate = Math.Round(100m / (UsefulLifeMonths / FrequencyMonths), 4);
            }
        }

        // Per ERPNext PR #71723: also compute and persist the derived rate of depreciation on each
        // Asset Finance Book row whose Rate was not explicitly entered.
        foreach (var detail in DepreciationDetails)
        {
            if (detail.Rate == 0m && detail.TotalNumberOfDepreciations > 0 && detail.FrequencyOfDepreciation > 0)
            {
                detail.Rate = detail.DepreciationMethod switch
                {
                    // Stays 0 without a salvage value, which AssetDepreciationDetail.Validate then refuses.
                    DepreciationMethod.WrittenDownValue => CalculateWrittenDownValueRate(
                        detail.ValueAfterDepreciation, detail.ExpectedValueAfterUsefulLife,
                        GetPendingLifeMonths(detail, detail.OpeningNumberOfBookedDepreciations)),
                    DepreciationMethod.DoubleDecliningBalance => Math.Round(
                        200m * 12m / (detail.TotalNumberOfDepreciations * detail.FrequencyOfDepreciation), 4),
                    _ => Math.Round(100m / detail.TotalNumberOfDepreciations, 4),
                };
            }
        }
    }

    /// <summary>
    /// Replaces the finance books of a draft, per ERPNext <c>Asset.validate_finance_books</c>: one row may
    /// leave its book empty, several rows need a different book each. Cost and opening depreciation are the
    /// same in every book. The row of <paramref name="defaultFinanceBookId"/>, else the first one, also
    /// fills the asset's own depreciation fields.
    /// </summary>
    public void SetFinanceBooks(IReadOnlyList<AssetFinanceBookTerms> rows, Guid? defaultFinanceBookId)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (rows.Count > 1 && !row.FinanceBookId.HasValue)
                throw InvalidFinanceBookRow(i, "Finance Book should not be empty since you're using multiple.");

            if (rows.Take(i).Any(r => r.FinanceBookId == row.FinanceBookId))
                throw InvalidFinanceBookRow(i, "Please use a different Finance Book.");

            if (row.FrequencyMonths <= 0 || row.UsefulLifeMonths <= 0 || row.UsefulLifeMonths % row.FrequencyMonths != 0)
                throw InvalidFinanceBookRow(i, "Useful life must be a multiple of the depreciation frequency.");
        }

        DepreciationDetails.RemoveAll(d => rows.All(r => r.FinanceBookId != d.FinanceBookId));
        DepreciationSchedule.RemoveAll(e => !e.IsBooked && rows.All(r => r.FinanceBookId != e.FinanceBookId));
        foreach (var row in rows)
        {
            var periods = row.UsefulLifeMonths / row.FrequencyMonths;
            var detail = DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == row.FinanceBookId);
            // A rate worked out from the old terms follows the new ones; only an entered rate is kept.
            var enteredRate = row.Method == DepreciationMethod.WrittenDownValue
                && (detail == null || IsEnteredRate(detail) || Math.Round(row.Rate, 4) != Math.Round(detail.Rate, 4))
                    ? row.Rate
                    : 0m;
            if (detail == null)
            {
                detail = new AssetDepreciationDetail(
                    Guid.NewGuid(), Id, row.Method, periods, row.FrequencyMonths, TotalAssetCost,
                    enteredRate, row.ExpectedValueAfterUsefulLife)
                {
                    FinanceBookId = row.FinanceBookId,
                };
                DepreciationDetails.Add(detail);
            }

            detail.DepreciationMethod = row.Method;
            detail.TotalNumberOfDepreciations = periods;
            detail.FrequencyOfDepreciation = row.FrequencyMonths;
            detail.Rate = enteredRate;
            detail.IsRateOfDepreciationEntered = enteredRate > 0m;
            detail.DepreciationStartDate = row.DepreciationStartDate;
            detail.ExpectedValueAfterUsefulLife = row.ExpectedValueAfterUsefulLife;
            detail.NetPurchaseAmount = TotalAssetCost;
            detail.OpeningAccumulatedDepreciation = OpeningAccumulatedDepreciation;
            detail.OpeningNumberOfBookedDepreciations = OpeningNumberOfBookedDepreciations;
            detail.ValueAfterDepreciation = TotalAssetCost - OpeningAccumulatedDepreciation;
            detail.Validate();
        }

        var defaultRow = rows.FirstOrDefault(r => r.FinanceBookId == defaultFinanceBookId) ?? rows.FirstOrDefault();
        DefaultFinanceBookId = defaultRow?.FinanceBookId;
        if (defaultRow == null)
            return;

        var defaultDetail = GetDefaultDepreciationDetail()!;
        DepreciationMethod = defaultRow.Method;
        UsefulLifeMonths = defaultRow.UsefulLifeMonths;
        FrequencyMonths = defaultRow.FrequencyMonths;
        DepreciationRate = defaultDetail.Rate;
        DepreciationStartDate = defaultRow.DepreciationStartDate;
        ExpectedValueAfterUsefulLife = defaultRow.ExpectedValueAfterUsefulLife;
    }

    private static BusinessException InvalidFinanceBookRow(int index, string message) =>
        new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
            .WithData("detail", $"Row #{index + 1}: {message}");

    /// <summary>
    /// Validates that <c>DepreciationStartDate</c> is not more than one depreciation period after
    /// <c>AvailableForUseDate</c> for new assets (with zero opening booked depreciations) per ERPNext PR #71720
    /// (<c>Asset.validate_first_depreciation_period</c>).
    /// </summary>
    public void ValidateFirstDepreciationPeriod()
    {
        if (!CalculateDepreciation || !AvailableForUseDate.HasValue || OpeningNumberOfBookedDepreciations > 0)
            return;

        if (DepreciationDetails.Count > 0)
        {
            for (int i = 0; i < DepreciationDetails.Count; i++)
            {
                var detail = DepreciationDetails[i];
                if (detail.DepreciationStartDate.HasValue && detail.FrequencyOfDepreciation > 0)
                {
                    ValidateSingleFirstDepreciationPeriod(
                        AvailableForUseDate.Value,
                        detail.DepreciationStartDate.Value,
                        detail.FrequencyOfDepreciation,
                        rowIndex: i + 1);
                }
            }
            return;
        }

        if (DepreciationStartDate.HasValue && FrequencyMonths > 0)
        {
            ValidateSingleFirstDepreciationPeriod(
                AvailableForUseDate.Value,
                DepreciationStartDate.Value,
                FrequencyMonths,
                rowIndex: null);
        }
    }

    public static void ValidateSingleFirstDepreciationPeriod(
        DateTime availableForUseDate,
        DateTime depreciationStartDate,
        int frequencyMonths,
        int? rowIndex = null)
    {
        if (frequencyMonths <= 0)
            return;

        var startDate = depreciationStartDate.Date;
        var previousPeriodEnd = startDate.AddMonths(-frequencyMonths);
        if (startDate.Day == DateTime.DaysInMonth(startDate.Year, startDate.Month))
        {
            previousPeriodEnd = new DateTime(
                previousPeriodEnd.Year,
                previousPeriodEnd.Month,
                DateTime.DaysInMonth(previousPeriodEnd.Year, previousPeriodEnd.Month));
        }

        if (availableForUseDate.Date < previousPeriodEnd)
        {
            var prefix = rowIndex.HasValue ? $"Row #{rowIndex.Value}: " : string.Empty;
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("title", "Invalid Schedule")
                .WithData("detail", $"{prefix}Depreciation Posting Date is more than one depreciation period after the Available-for-use Date.");
        }
    }

    /// <summary>
    /// Calculates the annual Written Down Value depreciation rate from book value, salvage value, and useful life in months.
    /// Per ERPNext PR #61473: rate = (1 - (salvage / book_value) ^ (1 / (useful_life_months / 12))) * 100.
    /// </summary>
    public static decimal CalculateWrittenDownValueRate(decimal bookValue, decimal salvageValue, int usefulLifeMonths)
    {
        if (bookValue <= 0 || salvageValue <= 0 || salvageValue >= bookValue || usefulLifeMonths <= 0)
            return 0m;

        var years = usefulLifeMonths / 12.0;
        if (years <= 0) return 0m;

        var ratio = (double)(salvageValue / bookValue);
        var rate = (1.0 - Math.Pow(ratio, 1.0 / years)) * 100.0;
        return Math.Round((decimal)rate, 4);
    }

    /// <summary>Months of useful life left after a number of booked periods, at least one period.</summary>
    private int GetPendingLifeMonths(int bookedPeriods) =>
        Math.Max(FrequencyMonths, UsefulLifeMonths - bookedPeriods * FrequencyMonths);

    private static int GetPendingLifeMonths(AssetDepreciationDetail detail, int bookedPeriods) =>
        Math.Max(1, detail.TotalNumberOfDepreciations - bookedPeriods) * detail.FrequencyOfDepreciation;

    /// <summary>True when a finance book's Written Down Value rate was entered, so it must not be worked out again.</summary>
    private static bool IsEnteredRate(AssetDepreciationDetail detail) =>
        detail.DepreciationMethod == DepreciationMethod.WrittenDownValue && detail.Rate > 0m
        && (detail.IsRateOfDepreciationEntered || detail.ExpectedValueAfterUsefulLife <= 0m);

    /// <summary>
    /// Determines whether the Written Down Value depreciation rate was entered manually rather than derived from salvage value.
    /// Per ERPNext PR #61473: preserved across asset splits and value adjustments so rescheduling does not overwrite an entered rate.
    /// </summary>
    public bool IsEnteredDepreciationRate()
    {
        if (DepreciationMethod != DepreciationMethod.WrittenDownValue || DepreciationRate <= 0)
            return false;

        if (IsRateOfDepreciationEntered || ExpectedValueAfterUsefulLife <= 0)
            return true;

        var initialBookValue = TotalAssetCost - OpeningAccumulatedDepreciation;
        var derivedInitialRate = CalculateWrittenDownValueRate(
            initialBookValue, ExpectedValueAfterUsefulLife, GetPendingLifeMonths(OpeningNumberOfBookedDepreciations));
        // Rates saved before the column was widened hold 2 decimals, so compare at that precision.
        return Math.Round(DepreciationRate, 2) != Math.Round(derivedInitialRate, 2);
    }

    /// <summary>
    /// Returns true when a Written Down Value asset's stored depreciation rate was derived from previous
    /// asset values (not manually entered) and unchanged by the current edit per ERPNext PR #70558
    /// (<c>Asset.is_derived_rate_unchanged</c>).
    /// </summary>
    public bool IsDerivedWdvRateUnchanged(
        decimal previousRate,
        decimal previousInitialBookValue,
        decimal previousSalvageValue,
        int previousUsefulLifeMonths,
        bool previousRateWasEntered)
    {
        if (DepreciationMethod != DepreciationMethod.WrittenDownValue
            || ExpectedValueAfterUsefulLife <= 0m
            || IsRateOfDepreciationEntered
            || previousRateWasEntered)
        {
            return false;
        }

        if (Math.Round(previousRate, 4) != Math.Round(DepreciationRate, 4))
        {
            return false;
        }

        // Legacy rows saved before IsRateOfDepreciationEntered existed have it false, so check against old derived rate
        var oldDerived = CalculateWrittenDownValueRate(previousInitialBookValue, previousSalvageValue, previousUsefulLifeMonths);
        return Math.Round(previousRate, 4) == oldDerived;
    }

    /// <summary>
    /// Re-derives the Written Down Value depreciation rate from current asset cost, salvage value, and useful life
    /// when the stored rate was derived from previous values and left unchanged by the user per ERPNext PR #70558
    /// (<c>Asset.set_depreciation_rate</c>). Returns true if the rate was updated.
    /// </summary>
    public bool ReDeriveWrittenDownValueRateIfUnchanged(
        decimal previousRate,
        decimal previousInitialBookValue,
        decimal previousSalvageValue,
        int previousUsefulLifeMonths,
        bool previousRateWasEntered)
    {
        if (!IsDerivedWdvRateUnchanged(
                previousRate,
                previousInitialBookValue,
                previousSalvageValue,
                previousUsefulLifeMonths,
                previousRateWasEntered))
        {
            return false;
        }

        var currentBookValue = TotalAssetCost + ValueAdjustmentAmount - OpeningAccumulatedDepreciation;
        DepreciationRate = CalculateWrittenDownValueRate(currentBookValue, ExpectedValueAfterUsefulLife, UsefulLifeMonths);
        IsRateOfDepreciationEntered = false;
        return true;
    }

    /// <summary>
    /// (Re)generates the depreciation schedule. Preserves already-booked (GL-posted) rows —
    /// only unbooked rows are cleared and rebuilt. Regenerating the whole schedule from
    /// scratch would silently recreate fresh, unbooked duplicates of periods whose Journal
    /// Entry already exists, causing the depreciation scheduler to double-post them.
    /// Called both on first schedule creation (no booked rows yet) and incrementally by
    /// <see cref="ApplyRepairCapitalization"/>/<see cref="ApplyValueAdjustment"/> on assets
    /// that may already be Submitted/PartiallyDepreciated with real posted history.
    /// </summary>
    public void GenerateDepreciationSchedule()
    {
        if (!CalculateDepreciation) return;

        if (DepreciationDetails.Count > 0)
        {
            foreach (var detail in DepreciationDetails)
                RescheduleDepreciationForFinanceBook(detail);
            return;
        }

        if (UsefulLifeMonths <= 0) return;

        var bookedAmount = DepreciationSchedule.Where(r => r.IsBooked).Sum(r => r.DepreciationAmount);
        RebuildPendingRows(null, OpeningAccumulatedDepreciation, new DepreciationTerms
        {
            Method = DepreciationMethod,
            LifeMonths = UsefulLifeMonths,
            FrequencyMonths = FrequencyMonths,
            YearlyRate = DepreciationRate > 0
                ? DepreciationRate
                : CalculateWrittenDownValueRate(
                    GrossAssetValue - OpeningAccumulatedDepreciation, ExpectedValueAfterUsefulLife,
                    GetPendingLifeMonths(OpeningNumberOfBookedDepreciations)),
            AvailableForUseDate = AvailableForUseDate ?? PurchaseDate,
            FirstPostingDate = DepreciationStartDate,
            OpeningPeriods = OpeningNumberOfBookedDepreciations,
            BookValue = GrossAssetValue - OpeningAccumulatedDepreciation - bookedAmount,
            SalvageValue = ExpectedValueAfterUsefulLife,
            FiscalYearStartMonth = FiscalYearStartMonth ?? 1,
            UseTotalDays = UseTotalDaysForDepreciation,
            IncreaseInAssetLifeMonths = _increaseInAssetLifeMonths,
        });
    }

    /// <summary>
    /// Records the fiscal year start and, on an asset scheduled before it was recorded, rebuilds the pending
    /// rows: those charged the yearly declining-balance rate in every period and gave no share to a part
    /// first period. Rows a shift allocation or a manual schedule set are kept. Returns true when rebuilt.
    /// </summary>
    public bool RefreshDepreciationSchedule(int fiscalYearStartMonth)
    {
        if (FiscalYearStartMonth.HasValue || !CalculateDepreciation)
            return false;

        FiscalYearStartMonth = fiscalYearStartMonth;
        if (DepreciationMethod == DepreciationMethod.Manual
            || DepreciationSchedule.Any(r => r.ShiftFactorId.HasValue)
            || DepreciationSchedule.All(r => r.IsBooked))
        {
            return false;
        }

        GenerateDepreciationSchedule();
        return true;
    }

    /// <summary>Replaces the pending rows of one finance book. Booked rows keep their Journal Entry.</summary>
    private void RebuildPendingRows(Guid? financeBookId, decimal openingAccumulated, DepreciationTerms terms)
    {
        DepreciationSchedule.RemoveAll(r => !r.IsBooked && r.FinanceBookId == financeBookId);

        var booked = GetScheduleRows(financeBookId);
        foreach (var row in DepreciationCalculator.GetPendingRows(
            terms, booked.Select(r => new DepreciationRow(r.ScheduleDate, r.DepreciationAmount)).ToList()))
        {
            var accumulated = openingAccumulated
                + GetScheduleRows(financeBookId)
                    .Where(r => r.ScheduleDate <= row.ScheduleDate)
                    .Sum(r => r.DepreciationAmount)
                + row.Amount;
            DepreciationSchedule.Add(new DepreciationScheduleEntry(
                Guid.NewGuid(), Id, row.ScheduleDate, row.Amount, accumulated)
            {
                FinanceBookId = financeBookId,
            });
        }
    }

    /// <summary>
    /// Book value on <paramref name="asOfDate"/> without changing the schedule: the value after the
    /// last booked row, less every pending row due by that date and the elapsed days of the next one.
    /// Per ERPNext get_value_after_depreciation_on_disposal_date, the stored ValueAfterDepreciation can
    /// be stale by up to a full period, depending on when the depreciation scheduler last ran.
    /// </summary>
    public decimal SimulateBookValueAtDate(DateTime asOfDate)
    {
        // An asset that doesn't calculate depreciation has no schedule to simulate.
        if (!CalculateDepreciation || UsefulLifeMonths <= 0)
            return ValueAfterDepreciation;

        var bookId = GetDefaultDepreciationDetail()?.FinanceBookId;
        var bookValue = GrossAssetValue - OpeningAccumulatedDepreciation
            - GetScheduleRows(bookId).Where(r => r.IsBooked).Sum(r => r.DepreciationAmount);
        var (dueRows, partialAmount) = GetPendingDepreciationUpTo(asOfDate, bookId);

        return bookValue - dueRows.Sum(r => r.DepreciationAmount) - partialAmount;
    }

    /// <summary>
    /// Pending depreciation of one finance book up to <paramref name="date"/>: the rows due by then, and
    /// the share of the following row for the days already elapsed in its period.
    /// </summary>
    public (List<DepreciationScheduleEntry> DueRows, decimal PartialAmount) GetPendingDepreciationUpTo(
        DateTime date,
        Guid? financeBookId)
    {
        var day = date.Date;
        var rows = GetScheduleRows(financeBookId);
        var dueRows = rows.Where(r => !r.IsBooked && r.ScheduleDate.Date <= day).ToList();

        var nextIndex = rows.FindIndex(r => !r.IsBooked && r.ScheduleDate.Date > day);
        if (nextIndex < 0)
            return (dueRows, 0m);

        var next = rows[nextIndex];
        var periodStart = nextIndex > 0
            ? rows[nextIndex - 1].ScheduleDate.Date
            : GetFirstPeriodStart(next.ScheduleDate.Date, financeBookId);

        var periodDays = (next.ScheduleDate.Date - periodStart).Days;
        var elapsedDays = (day - periodStart).Days;
        if (periodDays <= 0 || elapsedDays <= 0)
            return (dueRows, 0m);

        var partial = Math.Round(
            next.DepreciationAmount * elapsedDays / periodDays, 2, MidpointRounding.AwayFromZero);
        return (dueRows, Math.Min(partial, next.DepreciationAmount));
    }

    /// <summary>Last day before the first scheduled period, i.e. the day depreciation has not started yet.</summary>
    private DateTime GetFirstPeriodStart(DateTime firstScheduleDate, Guid? financeBookId)
    {
        var detail = DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == financeBookId);
        var frequency = detail is { FrequencyOfDepreciation: > 0 } ? detail.FrequencyOfDepreciation : FrequencyMonths;

        var regularStart = firstScheduleDate.AddMonths(-frequency);
        if (firstScheduleDate.Day == DateTime.DaysInMonth(firstScheduleDate.Year, firstScheduleDate.Month))
        {
            regularStart = new DateTime(
                regularStart.Year, regularStart.Month, DateTime.DaysInMonth(regularStart.Year, regularStart.Month));
        }

        // Periods booked before the asset was imported are already covered by the opening depreciation.
        var openingPeriods = detail?.OpeningNumberOfBookedDepreciations ?? OpeningNumberOfBookedDepreciations;
        if (openingPeriods > 0)
            return regularStart;

        var dayBeforeUse = (AvailableForUseDate ?? PurchaseDate).Date.AddDays(-1);
        return dayBeforeUse > regularStart ? dayBeforeUse : regularStart;
    }

    private List<DepreciationScheduleEntry> GetScheduleRows(Guid? financeBookId) =>
        DepreciationSchedule
            .Where(r => r.FinanceBookId == financeBookId)
            .OrderBy(r => r.ScheduleDate)
            .ToList();

    /// <summary>The finance book row whose figures the asset itself shows; null without finance books.</summary>
    public AssetDepreciationDetail? GetDefaultDepreciationDetail() =>
        DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == DefaultFinanceBookId)
        ?? DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == null)
        ?? DepreciationDetails.FirstOrDefault();

    /// <summary>Date of the last booked depreciation row, optionally limited to one finance book.</summary>
    public DateTime? GetLastBookedDepreciationDate(Guid? financeBookId = null)
    {
        var booked = DepreciationSchedule
            .Where(r => r.IsBooked && (financeBookId == null || r.FinanceBookId == financeBookId))
            .ToList();
        return booked.Count > 0 ? booked.Max(r => r.ScheduleDate).Date : null;
    }

    /// <summary>
    /// Adds the row that charges depreciation from the last schedule date up to the disposal date.
    /// Pending rows stay in place, so <see cref="RemoveDisposalDepreciation"/> brings back the exact schedule.
    /// </summary>
    public DepreciationScheduleEntry AddDisposalDepreciation(
        Guid entryId, DateTime disposalDate, decimal amount, Guid? financeBookId)
    {
        var lastBooked = GetScheduleRows(financeBookId).LastOrDefault(r => r.IsBooked);
        var opening = DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == financeBookId)
            ?.OpeningAccumulatedDepreciation ?? OpeningAccumulatedDepreciation;

        var entry = new DepreciationScheduleEntry(
            entryId, Id, disposalDate.Date, amount, (lastBooked?.AccumulatedDepreciation ?? opening) + amount)
        {
            FinanceBookId = financeBookId,
            IsDisposalEntry = true,
        };
        DepreciationSchedule.Add(entry);
        return entry;
    }

    /// <summary>
    /// Drops the rows added on disposal and gives their amount back to the book value. The caller must
    /// reverse their Journal Entries first. Rows booked on their regular schedule date stay booked, per
    /// ERPNext reverse_depreciation_entry_made_on_disposal.
    /// </summary>
    public void RemoveDisposalDepreciation()
    {
        foreach (var entry in DepreciationSchedule.Where(e => e.IsDisposalEntry).ToList())
        {
            var detail = DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == entry.FinanceBookId);
            if (detail != null)
                detail.ValueAfterDepreciation += entry.DepreciationAmount;
            else
                ValueAfterDepreciation += entry.DepreciationAmount;

            DepreciationSchedule.Remove(entry);
        }

        SyncValueAfterDepreciation();
    }

    private int _increaseInAssetLifeMonths;

    public void ApplyRepairCapitalization(decimal additionalCost, int increaseInUsefulLifeMonths)
    {
        var wasEnteredRate = IsEnteredDepreciationRate();
        IsRateOfDepreciationEntered = wasEnteredRate;

        AdditionalCost += additionalCost;
        ValueAfterDepreciation += additionalCost;
        if (increaseInUsefulLifeMonths != 0)
        {
            UsefulLifeMonths += increaseInUsefulLifeMonths;
            _increaseInAssetLifeMonths += increaseInUsefulLifeMonths;
        }

        foreach (var detail in DepreciationDetails)
        {
            var wasRateEntered = IsEnteredRate(detail);
            detail.ValueAfterDepreciation += additionalCost;
            if (increaseInUsefulLifeMonths != 0)
            {
                var previousIncrease = detail.IncreaseInAssetLife;
                detail.IncreaseInAssetLife += increaseInUsefulLifeMonths;
                if (detail.FrequencyOfDepreciation > 0)
                {
                    var deltaPeriods = (detail.IncreaseInAssetLife / detail.FrequencyOfDepreciation)
                        - (previousIncrease / detail.FrequencyOfDepreciation);
                    detail.TotalNumberOfDepreciations += deltaPeriods;
                }
            }

            RecalculateWdvRateOnReschedule(detail, wasRateEntered);
        }

        // Per ERPNext PR #70631: sync header ValueAfterDepreciation from default finance book
        SyncValueAfterDepreciation();
        RecalculateWdvRateOnReschedule(wasEnteredRate);
        GenerateDepreciationSchedule();
        RecalculateStatus();
    }

    /// <summary>
    /// Syncs header ValueAfterDepreciation to the default finance book's ValueAfterDepreciation.
    /// Per ERPNext PR #70631 (Asset.sync_value_after_depreciation).
    /// </summary>
    public void SyncValueAfterDepreciation(Guid? defaultFinanceBookId = null)
    {
        if (!CalculateDepreciation || DepreciationDetails.Count == 0)
            return;

        var defaultDetail = (defaultFinanceBookId.HasValue
                ? DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == defaultFinanceBookId.Value)
                : null)
            ?? GetDefaultDepreciationDetail()!;

        ValueAfterDepreciation = defaultDetail.ValueAfterDepreciation;
    }

    /// <summary>
    /// Applies a revaluation or impairment and rebuilds the pending schedule. When
    /// <paramref name="differenceAmount"/> is given it is added to the current value, as in ERPNext
    /// update_asset_value_after_depreciation: on cancellation, depreciation booked since the adjustment
    /// must stay deducted. <paramref name="newValue"/> is only used without a difference.
    /// </summary>
    public void ApplyValueAdjustment(decimal newValue, Guid? financeBookId = null, decimal? differenceAmount = null)
    {
        var wasEnteredRate = IsEnteredDepreciationRate();
        IsRateOfDepreciationEntered = wasEnteredRate;

        if (CalculateDepreciation && DepreciationDetails.Count > 0)
        {
            // Per ERPNext PR #71728: adjust only finance book rows matching the adjustment's finance book
            var adjustedRows = DepreciationDetails
                .Where(d => d.FinanceBookId == financeBookId)
                .ToList();

            var defaultDetail = GetDefaultDepreciationDetail();
            foreach (var detail in adjustedRows)
            {
                var wasRateEntered = IsEnteredRate(detail);
                var diff = differenceAmount ?? (newValue - detail.ValueAfterDepreciation);
                detail.ValueAdjustmentAmount += diff;
                detail.ValueAfterDepreciation += diff;

                RecalculateWdvRateOnReschedule(detail, wasRateEntered);

                if (ReferenceEquals(detail, defaultDetail))
                {
                    ValueAdjustmentAmount += diff;
                    if (DepreciationMethod == DepreciationMethod.WrittenDownValue)
                        DepreciationRate = detail.Rate;
                }
            }

            // Per ERPNext PR #71726: keep header ValueAfterDepreciation synced to the default finance book
            SyncValueAfterDepreciation();

            // Per ERPNext PR #71728: reschedule only the adjusted finance book's depreciation schedule
            if (adjustedRows.Count > 0)
            {
                foreach (var detail in adjustedRows)
                {
                    RescheduleDepreciationForFinanceBook(detail);
                }
            }
            else if (!financeBookId.HasValue)
            {
                RecalculateWdvRateOnReschedule(wasEnteredRate);
                GenerateDepreciationSchedule();
            }

            RecalculateStatus();
            return;
        }

        var headerDiff = differenceAmount ?? (newValue - ValueAfterDepreciation);
        ValueAdjustmentAmount += headerDiff;
        ValueAfterDepreciation += headerDiff;

        RecalculateWdvRateOnReschedule(wasEnteredRate);
        GenerateDepreciationSchedule();
        RecalculateStatus();
    }

    /// <summary>
    /// Rebuilds unbooked depreciation schedule rows for a single finance book detail while leaving
    /// all other finance books' schedule rows untouched (per ERPNext PR #71728).
    /// </summary>
    private void RescheduleDepreciationForFinanceBook(AssetDepreciationDetail detail)
    {
        if (!CalculateDepreciation)
            return;

        var frequency = detail.FrequencyOfDepreciation > 0 ? detail.FrequencyOfDepreciation : FrequencyMonths;
        var fractionalExtensionMonths = frequency > 0 ? detail.IncreaseInAssetLife % frequency : 0;
        RebuildPendingRows(detail.FinanceBookId, detail.OpeningAccumulatedDepreciation, new DepreciationTerms
        {
            Method = detail.DepreciationMethod,
            LifeMonths = detail.TotalNumberOfDepreciations * frequency + fractionalExtensionMonths,
            FrequencyMonths = frequency,
            YearlyRate = detail.Rate > 0
                ? detail.Rate
                : CalculateWrittenDownValueRate(
                    detail.NetPurchaseAmount - detail.OpeningAccumulatedDepreciation,
                    detail.ExpectedValueAfterUsefulLife,
                    (detail.TotalNumberOfDepreciations - detail.OpeningNumberOfBookedDepreciations) * frequency),
            AvailableForUseDate = AvailableForUseDate ?? PurchaseDate,
            FirstPostingDate = detail.DepreciationStartDate ?? DepreciationStartDate,
            OpeningPeriods = detail.OpeningNumberOfBookedDepreciations,
            BookValue = detail.ValueAfterDepreciation,
            SalvageValue = detail.ExpectedValueAfterUsefulLife,
            FiscalYearStartMonth = FiscalYearStartMonth ?? 1,
            UseTotalDays = UseTotalDaysForDepreciation,
            IncreaseInAssetLifeMonths = detail.IncreaseInAssetLife,
        });
    }

    /// <summary>True when a finance book has reached its salvage value, for example by a manual Depreciation
    /// Entry that did not link its schedule rows (ERPNext PR #71823).</summary>
    public bool IsFinanceBookWrittenOff(Guid? financeBookId)
    {
        if (Status != AssetStatus.FullyDepreciated)
            return false;

        var detail = DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == financeBookId);
        return detail != null
            ? detail.ValueAfterDepreciation <= detail.ExpectedValueAfterUsefulLife
            : ValueAfterDepreciation <= ExpectedValueAfterUsefulLife;
    }

    private void RecalculateWdvRateOnReschedule(bool wasEnteredRate)
    {
        if (DepreciationMethod == DepreciationMethod.WrittenDownValue
            && !wasEnteredRate
            && ExpectedValueAfterUsefulLife > 0
            && ValueAfterDepreciation > ExpectedValueAfterUsefulLife
            && FrequencyMonths > 0)
        {
            var bookedCount = DepreciationSchedule.Count(e => e.IsBooked) + OpeningNumberOfBookedDepreciations;
            var recomputed = CalculateWrittenDownValueRate(
                ValueAfterDepreciation, ExpectedValueAfterUsefulLife, GetPendingLifeMonths(bookedCount));
            if (recomputed > 0)
            {
                DepreciationRate = recomputed;
            }
        }
    }

    private void RecalculateWdvRateOnReschedule(AssetDepreciationDetail detail, bool wasEnteredRate)
    {
        detail.IsRateOfDepreciationEntered = wasEnteredRate;
        if (wasEnteredRate || detail.DepreciationMethod != DepreciationMethod.WrittenDownValue)
            return;

        var bookedCount = detail.OpeningNumberOfBookedDepreciations
            + GetScheduleRows(detail.FinanceBookId).Count(r => r.IsBooked);
        var recomputed = CalculateWrittenDownValueRate(
            detail.ValueAfterDepreciation, detail.ExpectedValueAfterUsefulLife, GetPendingLifeMonths(detail, bookedCount));
        if (recomputed > 0)
            detail.Rate = recomputed;
    }

    /// <summary>
    /// Recalculates asset status based on ValueAfterDepreciation and depreciation history.
    /// Per ERPNext PR #48086 / commit da2663b8dc.
    /// </summary>
    public void RecalculateStatus()
    {
        if (Status is AssetStatus.Sold or AssetStatus.Scrapped or AssetStatus.Cancelled or AssetStatus.Draft or AssetStatus.Capitalized or AssetStatus.WorkInProgress)
            return;

        // Per ERPNext PR #71735 & PR #73121 (Asset.get_status):
        // - Nothing is left to depreciate once salvage value is reached.
        // - Compare against max(TotalAssetCost, GrossAssetValue) so capitalized repairs and upward
        //   revaluations keep PartiallyDepreciated status while downward impairments also mark PartiallyDepreciated.
        // - Allow 2 units of currency precision drift (0.02) from asset splits.
        var floor = CalculateDepreciation ? Math.Max(ExpectedValueAfterUsefulLife, 0m) : 0m;
        var referenceValue = Math.Max(TotalAssetCost, GrossAssetValue);
        var depreciatedAmount = Math.Round(referenceValue - ValueAfterDepreciation, 2, MidpointRounding.AwayFromZero);
        if (ValueAfterDepreciation <= floor)
            Status = AssetStatus.FullyDepreciated;
        else if (depreciatedAmount > 0.02m)
            Status = AssetStatus.PartiallyDepreciated;
        else
            Status = AssetStatus.Submitted;

        IsFullyDepreciated = Status == AssetStatus.FullyDepreciated;
    }

    public void UpdateLocationAndCustodian(string? location, Guid? custodianEmployeeId, Guid? locationId = null)
    {
        if (!string.IsNullOrWhiteSpace(location) || locationId.HasValue)
        {
            Location = location;
            LocationId = locationId;
        }
        CustodianEmployeeId = custodianEmployeeId;
    }

    /// <summary>
    /// Scales proportional asset values and quantities when an asset is split.
    /// Per ERPNext PR #71737 (<c>assets/doctype/asset/mapper.py</c>): scales depreciated amounts
    /// (not remaining book values) and scales booked accumulated depreciation totals so per-row
    /// rounding does not drift from the depreciable value.
    /// </summary>
    public void ApplySplitScale(decimal scalingFactor, int newQuantity)
    {
        var origDepreciated = GrossAssetValue - ValueAfterDepreciation;
        var origDetailDepreciated = DepreciationDetails
            .Select(d => (d.NetPurchaseAmount + d.ValueAdjustmentAmount) - d.ValueAfterDepreciation)
            .ToList();

        AssetQuantity = newQuantity;
        PurchaseAmount = Math.Round(PurchaseAmount * scalingFactor, 2, MidpointRounding.AwayFromZero);
        AdditionalCost = Math.Round(AdditionalCost * scalingFactor, 2, MidpointRounding.AwayFromZero);
        ValueAdjustmentAmount = Math.Round(ValueAdjustmentAmount * scalingFactor, 2, MidpointRounding.AwayFromZero);
        OpeningAccumulatedDepreciation = Math.Round(OpeningAccumulatedDepreciation * scalingFactor, 2, MidpointRounding.AwayFromZero);
        ExpectedValueAfterUsefulLife = Math.Round(ExpectedValueAfterUsefulLife * scalingFactor, 2, MidpointRounding.AwayFromZero);
        ValueAfterDepreciation = Math.Round(
            GrossAssetValue - Math.Round(origDepreciated * scalingFactor, 2, MidpointRounding.AwayFromZero),
            2,
            MidpointRounding.AwayFromZero);

        for (var i = 0; i < DepreciationDetails.Count; i++)
        {
            var detail = DepreciationDetails[i];
            detail.NetPurchaseAmount = Math.Round(detail.NetPurchaseAmount * scalingFactor, 2, MidpointRounding.AwayFromZero);
            detail.ValueAdjustmentAmount = Math.Round(detail.ValueAdjustmentAmount * scalingFactor, 2, MidpointRounding.AwayFromZero);
            detail.OpeningAccumulatedDepreciation = Math.Round(detail.OpeningAccumulatedDepreciation * scalingFactor, 2, MidpointRounding.AwayFromZero);
            detail.ExpectedValueAfterUsefulLife = Math.Round(detail.ExpectedValueAfterUsefulLife * scalingFactor, 2, MidpointRounding.AwayFromZero);
            var detailGross = detail.NetPurchaseAmount + detail.ValueAdjustmentAmount;
            detail.ValueAfterDepreciation = Math.Round(
                detailGross - Math.Round(origDetailDepreciated[i] * scalingFactor, 2, MidpointRounding.AwayFromZero),
                2,
                MidpointRounding.AwayFromZero);
        }

        // Booked rows are already in the ledger: scale accumulated amounts so per-row rounding
        // does not pile up, then derive each row's depreciation as delta from previous accumulated.
        foreach (var bookRows in DepreciationSchedule.Where(r => r.IsBooked).GroupBy(r => r.FinanceBookId))
        {
            var previousAccumulated = DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == bookRows.Key)
                ?.OpeningAccumulatedDepreciation ?? OpeningAccumulatedDepreciation;
            foreach (var row in bookRows.OrderBy(r => r.ScheduleDate))
            {
                var scaledAccumulated = Math.Round(row.AccumulatedDepreciation * scalingFactor, 2, MidpointRounding.AwayFromZero);
                row.AccumulatedDepreciation = scaledAccumulated;
                row.DepreciationAmount = Math.Round(scaledAccumulated - previousAccumulated, 2, MidpointRounding.AwayFromZero);
                row.BaseDepreciationAmount = row.DepreciationAmount;
                previousAccumulated = scaledAccumulated;
            }
        }

        DepreciationSchedule.RemoveAll(r => !r.IsBooked);
        GenerateDepreciationSchedule();

        RecalculateStatus();
    }

    /// <summary>
    /// Updates the remaining (source) asset after a split by subtracting the exact rounded amounts
    /// and booked accumulated depreciation taken by <paramref name="splitAsset"/> so both assets sum
    /// strictly to the original values (ERPNext PR #71737: <c>split_amounts</c>, <c>get_remaining_accumulated_amounts</c>).
    /// </summary>
    public void ApplySplitRemainder(Asset splitAsset, int remainingQuantity)
    {
        AssetQuantity = remainingQuantity;
        PurchaseAmount = Math.Round(PurchaseAmount - splitAsset.PurchaseAmount, 2, MidpointRounding.AwayFromZero);
        AdditionalCost = Math.Round(AdditionalCost - splitAsset.AdditionalCost, 2, MidpointRounding.AwayFromZero);
        ValueAdjustmentAmount = Math.Round(ValueAdjustmentAmount - splitAsset.ValueAdjustmentAmount, 2, MidpointRounding.AwayFromZero);
        OpeningAccumulatedDepreciation = Math.Round(OpeningAccumulatedDepreciation - splitAsset.OpeningAccumulatedDepreciation, 2, MidpointRounding.AwayFromZero);
        ExpectedValueAfterUsefulLife = Math.Round(ExpectedValueAfterUsefulLife - splitAsset.ExpectedValueAfterUsefulLife, 2, MidpointRounding.AwayFromZero);
        ValueAfterDepreciation = Math.Round(ValueAfterDepreciation - splitAsset.ValueAfterDepreciation, 2, MidpointRounding.AwayFromZero);

        var detailCount = Math.Min(DepreciationDetails.Count, splitAsset.DepreciationDetails.Count);
        for (var i = 0; i < detailCount; i++)
        {
            var detail = DepreciationDetails[i];
            var splitDetail = splitAsset.DepreciationDetails[i];
            detail.NetPurchaseAmount = Math.Round(detail.NetPurchaseAmount - splitDetail.NetPurchaseAmount, 2, MidpointRounding.AwayFromZero);
            detail.ValueAdjustmentAmount = Math.Round(detail.ValueAdjustmentAmount - splitDetail.ValueAdjustmentAmount, 2, MidpointRounding.AwayFromZero);
            detail.OpeningAccumulatedDepreciation = Math.Round(detail.OpeningAccumulatedDepreciation - splitDetail.OpeningAccumulatedDepreciation, 2, MidpointRounding.AwayFromZero);
            detail.ExpectedValueAfterUsefulLife = Math.Round(detail.ExpectedValueAfterUsefulLife - splitDetail.ExpectedValueAfterUsefulLife, 2, MidpointRounding.AwayFromZero);
            detail.ValueAfterDepreciation = Math.Round(detail.ValueAfterDepreciation - splitDetail.ValueAfterDepreciation, 2, MidpointRounding.AwayFromZero);
        }

        foreach (var bookRows in DepreciationSchedule.Where(r => r.IsBooked).GroupBy(r => r.FinanceBookId))
        {
            var orderedExisting = bookRows.OrderBy(r => r.ScheduleDate).ToList();
            var orderedSplit = splitAsset.DepreciationSchedule
                .Where(r => r.IsBooked && r.FinanceBookId == bookRows.Key)
                .OrderBy(r => r.ScheduleDate)
                .ToList();

            var previousAccumulated = DepreciationDetails.FirstOrDefault(d => d.FinanceBookId == bookRows.Key)
                ?.OpeningAccumulatedDepreciation ?? OpeningAccumulatedDepreciation;

            for (var i = 0; i < orderedExisting.Count; i++)
            {
                var row = orderedExisting[i];
                var splitAcc = i < orderedSplit.Count ? orderedSplit[i].AccumulatedDepreciation : 0m;
                var remainingAccumulated = Math.Round(row.AccumulatedDepreciation - splitAcc, 2, MidpointRounding.AwayFromZero);
                row.AccumulatedDepreciation = remainingAccumulated;
                row.DepreciationAmount = Math.Round(remainingAccumulated - previousAccumulated, 2, MidpointRounding.AwayFromZero);
                row.BaseDepreciationAmount = row.DepreciationAmount;
                previousAccumulated = remainingAccumulated;
            }
        }

        DepreciationSchedule.RemoveAll(r => !r.IsBooked);
        GenerateDepreciationSchedule();

        RecalculateStatus();
    }

    /// <summary>
    /// Synchronizes a finance book row's salvage value percentage and expected value after useful life
    /// on save when only one changed (ERPNext PR #70525 / <c>asset.py: sync_salvage_values</c>).
    /// Skips split assets, non-depreciable assets, zero net purchase amount, or when both fields changed.
    /// </summary>
    public static SalvageValueSyncResult SyncSalvageValueOnSave(
        bool isSplitAsset,
        bool calculateDepreciation,
        decimal netPurchaseAmount,
        bool purchaseAmountChanged,
        decimal currentExpectedValue,
        decimal currentSalvagePercentage,
        decimal? previousExpectedValue = null,
        decimal? previousSalvagePercentage = null,
        int amountPrecision = 2,
        int percentagePrecision = 2)
    {
        if (isSplitAsset || !calculateDepreciation || netPurchaseAmount <= 0m)
        {
            return new SalvageValueSyncResult(currentExpectedValue, currentSalvagePercentage);
        }

        var valueChanged = (previousExpectedValue ?? 0m) != currentExpectedValue;
        var percentageChanged = (previousSalvagePercentage ?? 0m) != currentSalvagePercentage;
        if (valueChanged && percentageChanged)
        {
            return new SalvageValueSyncResult(currentExpectedValue, currentSalvagePercentage);
        }

        var valueFromPercentage = Math.Round(
            netPurchaseAmount * (currentSalvagePercentage / 100m),
            amountPrecision,
            MidpointRounding.AwayFromZero);

        if (valueChanged
            && Math.Round(currentExpectedValue, amountPrecision, MidpointRounding.AwayFromZero) != valueFromPercentage)
        {
            var derivedPercentage = Math.Round(
                currentExpectedValue * 100m / netPurchaseAmount,
                percentagePrecision,
                MidpointRounding.AwayFromZero);
            return new SalvageValueSyncResult(currentExpectedValue, derivedPercentage);
        }

        if (percentageChanged || (purchaseAmountChanged && currentSalvagePercentage != 0m))
        {
            return new SalvageValueSyncResult(valueFromPercentage, currentSalvagePercentage);
        }

        return new SalvageValueSyncResult(currentExpectedValue, currentSalvagePercentage);
    }

    /// <summary>
    /// Returns whether an asset in <paramref name="status"/> is eligible for scheduled depreciation posting
    /// (ERPNext PR #70286 &amp; PR #71740: <c>depreciation.py:get_depreciable_assets_data</c>).
    /// Asset status tracks only the default finance book, so a <see cref="AssetStatus.FullyDepreciated"/>
    /// asset can still have unbooked depreciation schedules on other finance books, and an
    /// <see cref="AssetStatus.OutOfOrder"/> asset under pending repair keeps depreciating.
    /// </summary>
    public static bool IsDepreciableStatus(AssetStatus status) =>
        status is AssetStatus.Submitted
            or AssetStatus.PartiallyDepreciated
            or AssetStatus.FullyDepreciated
            or AssetStatus.InMaintenance
            or AssetStatus.OutOfOrder;

    /// <summary>
    /// Links a manually submitted depreciation Journal Entry to the first matching unbooked schedule row
    /// (ERPNext PR #70282: <c>AssetService.update_depreciation_schedule_for_manual_je</c>).
    /// Compares schedule date by calendar date (ignoring time-of-day) and amount rounded to precision,
    /// and stops after linking the first matching row so duplicate rows on the same date stay unlinked.
    /// </summary>
    public DepreciationScheduleEntry? LinkManualDepreciationJournalEntry(
        DateTime postingDate,
        decimal debitAmount,
        Guid journalEntryId,
        Guid? financeBookId = null,
        int precision = 2)
    {
        if (journalEntryId == Guid.Empty || DepreciationSchedule == null || DepreciationSchedule.Count == 0)
            return null;

        var targetDate = postingDate.Date;
        var roundedDebit = Math.Round(debitAmount, precision, MidpointRounding.AwayFromZero);

        foreach (var row in DepreciationSchedule)
        {
            if (row.IsBooked || row.JournalEntryId.HasValue)
                continue;

            if (financeBookId.HasValue && row.FinanceBookId != financeBookId)
                continue;

            if (row.ScheduleDate.Date == targetDate
                && Math.Round(row.DepreciationAmount, precision, MidpointRounding.AwayFromZero) == roundedDebit)
            {
                row.JournalEntryId = journalEntryId;
                row.IsBooked = true;
                return row;
            }
        }

        return null;
    }

    /// <summary>
    /// Determines whether cancelling an Asset may bypass Asset Movement cancel permissions for a
    /// linked movement (ERPNext PR #70033: <c>Asset.delete_asset_movements</c>).
    /// Only auto-created single-asset <c>Receipt</c> movements referencing solely <paramref name="assetId"/>
    /// qualify; shared or non-Receipt movements still enforce explicit permissions.
    /// </summary>
    public static bool ShouldIgnorePermissionsOnCancelMovement(
        string? movementPurpose,
        IEnumerable<Guid>? movementAssetIds,
        Guid assetId)
    {
        if (assetId == Guid.Empty
            || !string.Equals(movementPurpose?.Trim(), "Receipt", StringComparison.OrdinalIgnoreCase)
            || movementAssetIds == null)
        {
            return false;
        }

        var distinctAssets = movementAssetIds.Where(id => id != Guid.Empty).ToHashSet();
        return distinctAssets.Count == 1 && distinctAssets.Contains(assetId);
    }

    /// <summary>
    /// Validates that <c>AvailableForUseDate</c> is provided on save whenever depreciation is enabled
    /// per ERPNext PR #70038 (<c>asset.py: validate_asset_values</c>).
    /// </summary>
    public static void ValidateAvailableForUseDateRequiredForDepreciation(
        bool calculateDepreciation,
        DateTime? availableForUseDate)
    {
        if (calculateDepreciation && !availableForUseDate.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Available for use date is required");
        }
    }

    /// <summary>
    /// Validates permissions required before creating a manual depreciation entry
    /// per ERPNext PR #71377 (<c>depreciation.py: make_depreciation_entry</c>):
    /// requires write permission on Asset Depreciation Schedule and Asset, plus <c>submit</c>
    /// permission on Journal Entry (not merely read/create).
    /// </summary>
    public static void ValidateManualDepreciationEntryPermissions(
        bool canWriteDepreciationSchedule,
        bool canWriteAsset,
        bool canSubmitJournalEntry)
    {
        if (!canWriteDepreciationSchedule)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Write permission on Asset Depreciation Schedule is required.");
        }

        if (!canWriteAsset)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Write permission on Asset is required.");
        }

        if (!canSubmitJournalEntry)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Submit permission on Journal Entry is required.");
        }
    }

    /// <summary>
    /// Returns true when <paramref name="docType"/> is exempted from generic linked-document
    /// auto-cancellation per ERPNext PR #70728 (<c>hooks.py: auto_cancel_exempted_doctypes</c>),
    /// which adds <c>Asset Depreciation Schedule</c> alongside ledger and payment entries so
    /// Asset lifecycle handles schedule cancellation explicitly.
    /// </summary>
    public static bool IsAutoCancelExemptedDocType(string? docType)
    {
        if (string.IsNullOrWhiteSpace(docType))
            return false;

        var normalized = docType.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
        return normalized.Equals("PaymentEntry", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("GLEntry", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("StockLedgerEntry", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("PaymentLedgerEntry", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("AdvancePaymentLedgerEntry", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("AccountClosingBalance", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("AssetDepreciationSchedule", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Enforces Asset <c>read</c> permission before mapping an Asset into a Sales Invoice
    /// per ERPNext PR #71093 (<c>assets/doctype/asset/mapper.py: make_sales_invoice</c>).
    /// </summary>
    public static void ValidateAssetReadPermissionForSalesInvoice(
        Guid assetId,
        bool hasAssetReadPermission)
    {
        if (!hasAssetReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("assetId", assetId)
                .WithData("permission", "Asset.Read")
                .WithData("detail", $"Read permission on Asset {assetId} is required to create a Sales Invoice.");
        }
    }

    /// <summary>
    /// Executes a reverse depreciation journal entry submission while scoping the reverse-depreciation
    /// flag inside <c>try / finally</c> per ERPNext PR #72093 (<c>depreciation.create_reverse_depreciation_entry</c>),
    /// guaranteeing the flag (which suppresses outstanding updates) is always reset to <c>false</c> even
    /// if submission throws, so subsequent invoice or payment postings in the same process still update outstanding.
    /// </summary>
    public static void ExecuteWithReverseDepreciationScope(
        Action<bool> setReverseDepreciationFlag,
        Action submitReverseJournalEntry)
    {
        setReverseDepreciationFlag(true);
        try
        {
            submitReverseJournalEntry();
        }
        finally
        {
            setReverseDepreciationFlag(false);
        }
    }

    /// <summary>
    /// Async variant of <see cref="ExecuteWithReverseDepreciationScope"/> per ERPNext PR #72093.
    /// </summary>
    public static async System.Threading.Tasks.Task ExecuteWithReverseDepreciationScopeAsync(
        Action<bool> setReverseDepreciationFlag,
        Func<System.Threading.Tasks.Task> submitReverseJournalEntryAsync)
    {
        setReverseDepreciationFlag(true);
        try
        {
            await submitReverseJournalEntryAsync();
        }
        finally
        {
            setReverseDepreciationFlag(false);
        }
    }

    /// <summary>
    /// Enforces Asset Category access using list-level visibility (so account rows belonging to other
    /// companies on a shared Asset Category do not block a company-restricted user) and checks categories
    /// auto-populated from an Item on user save while allowing system/Purchase Receipt auto-created assets
    /// (<paramref name="ignorePermissions"/> or <paramref name="isAutoCreatedFromPurchaseReceipt"/>)
    /// per ERPNext PR #71373 (<c>asset.py: check_asset_category_access</c>).
    /// </summary>
    public static void ValidateAssetCategoryAccessForCompanyRestrictedUser(
        Guid assetCategoryId,
        bool categoryVisibleInCompanyScopedList,
        bool isAutoCreatedFromPurchaseReceipt = false,
        bool ignorePermissions = false)
    {
        if (ignorePermissions || isAutoCreatedFromPurchaseReceipt)
        {
            return;
        }

        if (!categoryVisibleInCompanyScopedList)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("assetCategoryId", assetCategoryId)
                .WithData("detail", $"You do not have permission to access Asset Category {assetCategoryId}.");
        }
    }

    /// <summary>
    /// Filters Asset Maintenance Tasks strictly to the saved log's <paramref name="assetMaintenanceId"/>
    /// per ERPNext PR #71350 (<c>asset_maintenance_log.js: setup</c>), so saved maintenance logs never
    /// list tasks belonging to other Asset Maintenances.
    /// </summary>
    public static IReadOnlyList<(Guid TaskId, string TaskName)> FilterMaintenanceTasksForAssetMaintenance(
        Guid? assetMaintenanceId,
        IEnumerable<(Guid TaskId, Guid AssetMaintenanceId, string TaskName)>? allTasks)
    {
        if (!assetMaintenanceId.HasValue || assetMaintenanceId.Value == Guid.Empty || allTasks == null)
        {
            return Array.Empty<(Guid, string)>();
        }

        return allTasks
            .Where(t => t.AssetMaintenanceId == assetMaintenanceId.Value)
            .Select(t => (t.TaskId, t.TaskName))
            .ToList();
    }

    /// <summary>
    /// Builds structured route query parameters for opening Asset Maintenance Logs from an Asset
    /// Maintenance dashboard per ERPNext PR #71287 (<c>asset_maintenance.js</c>), safely preserving
    /// asset names containing single or double quotes without inline JS string interpolation.
    /// </summary>
    public static Dictionary<string, string> BuildAssetMaintenanceLogRouteFilter(
        string? assetName,
        string? maintenanceStatus)
    {
        var filters = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(assetName))
        {
            filters["asset_name"] = assetName;
        }

        if (!string.IsNullOrEmpty(maintenanceStatus))
        {
            filters["maintenance_status"] = maintenanceStatus;
        }

        return filters;
    }

    /// <summary>
    /// Derives an Asset's <c>PurchaseAmount</c> from its linked Purchase Receipt / Purchase Invoice row
    /// per ERPNext PR #62629 (<c>asset.py: get_purchase_row_amount</c>):
    /// preserves <paramref name="netPurchaseAmount"/> when it matches either <c>baseNetRate * assetQuantity</c>
    /// or <c>valuationRate * conversionFactor * assetQuantity</c> at <paramref name="precision"/>;
    /// otherwise returns <c>valuationAmount</c>.
    /// </summary>
    public static decimal DerivePurchaseAmountFromPurchaseRow(
        decimal netPurchaseAmount,
        decimal assetQuantity,
        decimal rowBaseNetRate,
        decimal rowValuationRate,
        decimal rowConversionFactor = 1m,
        int precision = 2)
    {
        var cf = rowConversionFactor > 0m ? rowConversionFactor : 1m;
        var baseNetAmount = rowBaseNetRate * assetQuantity;
        var valuationAmount = rowValuationRate * cf * assetQuantity;
        var roundedNetPurchase = Math.Round(netPurchaseAmount, precision, MidpointRounding.AwayFromZero);

        if (Math.Round(baseNetAmount, precision, MidpointRounding.AwayFromZero) == roundedNetPurchase
            || Math.Round(valuationAmount, precision, MidpointRounding.AwayFromZero) == roundedNetPurchase)
        {
            return netPurchaseAmount;
        }

        return valuationAmount;
    }

    /// <summary>
    /// Resolves the first non-depreciated row index on an Asset Depreciation Schedule before
    /// regeneration per ERPNext PR #62919 (<c>deppreciation_schedule_controller.py</c>):
    /// returns <c>rowHasJournalEntry.Count</c> when every row is already booked (never <c>0</c>),
    /// so a fully booked depreciation schedule is never wiped and regenerated.
    /// </summary>
    public static int ResolveFirstNonDepreciatedScheduleRowIndex(IReadOnlyList<bool>? rowHasJournalEntry)
    {
        if (rowHasJournalEntry == null || rowHasJournalEntry.Count == 0)
        {
            return 0;
        }

        for (int i = 0; i < rowHasJournalEntry.Count; i++)
        {
            if (!rowHasJournalEntry[i])
            {
                return i;
            }
        }

        return rowHasJournalEntry.Count;
    }
}

public readonly record struct SalvageValueSyncResult(
    decimal ExpectedValueAfterUsefulLife,
    decimal SalvageValuePercentage);
