using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Inventory.Entities;

/// <summary>
/// Quality Inspection — records quality checks on incoming/outgoing stock.
/// Supports value-based, min/max, and formula-based inspection criteria.
/// Maps to ERPNext stock/doctype/quality_inspection.
/// </summary>
public class QualityInspection : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }
    public string? InspectionNumber { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }

    public InspectionType InspectionType { get; set; }

    /// <summary>Source document type: PurchaseReceipt, DeliveryNote, StockEntry, etc.</summary>
    public string? ReferenceType { get; set; }
    public Guid? ReferenceId { get; set; }

    /// <summary>Specific child row in the source document.</summary>
    public Guid? ChildRowReference { get; set; }

    public string? BatchNo { get; set; }
    public decimal SampleSize { get; set; } = 1m;
    public DateTime InspectionDate { get; set; }

    public InspectionStatus Status { get; private set; } = InspectionStatus.Draft;
    public DocumentStatus DocStatus { get; private set; } = DocumentStatus.Draft;
    public string? Remarks { get; set; }

    /// <summary>If true, manual override — inspector decides Accept/Reject regardless of readings.</summary>
    public bool ManualInspection { get; set; }

    private readonly List<QualityInspectionReading> _readings = new();
    public IReadOnlyList<QualityInspectionReading> Readings => _readings.AsReadOnly();

    protected QualityInspection() { }

    public QualityInspection(Guid id, Guid companyId, Guid itemId,
        InspectionType inspectionType, DateTime inspectionDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        ItemId = itemId;
        InspectionType = inspectionType;
        InspectionDate = inspectionDate;
        TenantId = tenantId;
    }

    public QualityInspectionReading AddReading(string specification, string? expectedValue,
        decimal? minValue, decimal? maxValue, string? readingValue,
        bool isNumeric = false, bool formulaBased = false, string? formula = null,
        bool manualInspection = false, InspectionStatus status = InspectionStatus.Draft)
    {
        if (DocStatus != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var reading = new QualityInspectionReading(
            Guid.NewGuid(), Id, specification, expectedValue,
            minValue, maxValue, readingValue, isNumeric, formulaBased, formula, manualInspection)
        {
            Status = status
        };
        _readings.Add(reading);
        return reading;
    }

    /// <summary>
    /// Evaluates all readings and determines overall inspection status.
    /// If ANY reading is Rejected and ManualInspection is false → Rejected.
    /// If ManualInspection is true, inspector's manual decision is preserved when set;
    /// otherwise derived from readings.
    /// Per ERPNext PR #59808 / commit 67631bc059.
    /// </summary>
    public void Evaluate()
    {
        foreach (var reading in _readings)
        {
            reading.Evaluate();
        }

        if (ManualInspection)
        {
            if (Status == InspectionStatus.Draft)
            {
                Status = InspectionStatus.Accepted;
            }
        }
        else
        {
            Status = _readings.Any(r => r.Status == InspectionStatus.Rejected)
                ? InspectionStatus.Rejected
                : InspectionStatus.Accepted;
        }
    }

    public void SetStatus(InspectionStatus status)
    {
        if (DocStatus != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = status;
    }

    public void Submit()
    {
        if (DocStatus != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (SampleSize <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Sample Size must be greater than zero.");
        if (!_readings.Any())
            throw new BusinessException(MyERPDomainErrorCodes.QualityInspectionHasNoReadings);

        Evaluate();
        DocStatus = DocumentStatus.Submitted;
    }

    public void Cancel()
    {
        if (DocStatus != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        DocStatus = DocumentStatus.Cancelled;
    }

    /// <summary>
    /// Enforces <c>read</c> permission on the Quality Inspection's referenced document whenever
    /// <c>ReferenceType</c> or <c>ReferenceId</c> is set or changed per ERPNext PR #71815
    /// (<c>QualityInspection.validate_reference_permission</c>).
    /// </summary>
    public static void ValidateReferenceReadPermission(
        string? referenceType,
        Guid? referenceId,
        bool referenceChanged,
        bool hasReferenceReadPermission,
        bool ignorePermissions = false)
    {
        if (ignorePermissions
            || !referenceChanged
            || string.IsNullOrWhiteSpace(referenceType)
            || !referenceId.HasValue
            || referenceId.Value == Guid.Empty)
        {
            return;
        }

        if (!hasReferenceReadPermission)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("referenceType", referenceType)
                .WithData("referenceId", referenceId.Value)
                .WithData("detail", $"Read permission on {referenceType} {referenceId.Value} is required to inspect it.");
        }
    }

    /// <summary>
    /// Returns true only when the referenced document still exists before notifying it of a
    /// Quality Inspection update/deletion per ERPNext PR #71770
    /// (<c>QualityInspection.update_qc_reference</c>), allowing deletion of a cancelled QI
    /// whose Purchase Receipt / Delivery Note was already deleted.
    /// </summary>
    public static bool ShouldNotifyReferenceUpdate(
        string? referenceType,
        Guid? referenceId,
        bool referenceExists)
    {
        return !string.IsNullOrWhiteSpace(referenceType)
            && referenceId.HasValue
            && referenceId.Value != Guid.Empty
            && referenceExists;
    }
}
