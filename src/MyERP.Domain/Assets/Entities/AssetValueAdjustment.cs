using System;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Assets.Entities;

/// <summary>
/// Asset Value Adjustment — adjusts book value of an asset (revaluation or impairment).
/// Posts GL journal entry between Fixed Asset Account and Difference Account.
/// Recalculates remaining depreciation schedule.
/// Maps to ERPNext assets/doctype/asset_value_adjustment.
/// </summary>
public class AssetValueAdjustment : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public string AdjustmentNumber { get; set; } = null!;
    public Guid CompanyId { get; set; }
    public Guid AssetId { get; set; }
    public Guid? FinanceBookId { get; set; }

    public DateTime Date { get; set; }
    public decimal CurrentAssetValue { get; set; }
    public decimal NewAssetValue { get; set; }
    public decimal DifferenceAmount { get; private set; }

    public Guid DifferenceAccountId { get; set; }
    public Guid? CostCenterId { get; set; }
    public Guid? JournalEntryId { get; set; }
    public string? Notes { get; set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    protected AssetValueAdjustment() { }

    public AssetValueAdjustment(
        Guid id,
        string adjustmentNumber,
        Guid companyId,
        Guid assetId,
        DateTime date,
        decimal currentAssetValue,
        decimal newAssetValue,
        Guid differenceAccountId,
        Guid? financeBookId = null,
        Guid? costCenterId = null,
        Guid? tenantId = null)
        : base(id)
    {
        if (newAssetValue < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("detail", "New Asset Value cannot be negative.");

        AdjustmentNumber = adjustmentNumber;
        CompanyId = companyId;
        AssetId = assetId;
        Date = date;
        CurrentAssetValue = currentAssetValue;
        NewAssetValue = newAssetValue;
        DifferenceAmount = newAssetValue - currentAssetValue;
        DifferenceAccountId = differenceAccountId;
        FinanceBookId = financeBookId;
        CostCenterId = costCenterId;
        TenantId = tenantId;
    }

    public void UpdateValues(decimal currentAssetValue, decimal newAssetValue)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (newAssetValue < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("detail", "New Asset Value cannot be negative.");

        CurrentAssetValue = currentAssetValue;
        NewAssetValue = newAssetValue;
        DifferenceAmount = newAssetValue - currentAssetValue;
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (NewAssetValue < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("detail", "New Asset Value cannot be negative.");

        DifferenceAmount = NewAssetValue - CurrentAssetValue;
        EnsureHasDifference();

        Status = DocumentStatus.Submitted;
    }

    /// <summary>Per ERPNext <c>validate_difference_amount</c>, checked on save and on submit.</summary>
    public void EnsureHasDifference()
    {
        if (DifferenceAmount == 0)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "New Asset Value is the same as the current asset value.");
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        Status = DocumentStatus.Cancelled;
    }

    /// <summary>
    /// Validates that the target Asset is submitted (not Draft or Cancelled) before creating or
    /// submitting a value adjustment (ERPNext PR #70525 / <c>asset_value_adjustment.py: validate_asset_submitted</c>).
    /// </summary>
    public static void ValidateAssetSubmitted(AssetStatus assetStatus, string assetNumber)
    {
        if (assetStatus is AssetStatus.Draft or AssetStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("assetNumber", assetNumber)
                .WithData("detail", $"Asset {assetNumber} must be submitted.");
        }
    }
}
