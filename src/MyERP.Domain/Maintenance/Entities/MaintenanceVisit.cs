using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Maintenance.Entities;

/// <summary>
/// Maintenance Visit — record of an actual maintenance visit performed.
/// Can be linked to a Maintenance Schedule or standalone.
/// Tracks completion status, work done, and breakdown resolution.
/// </summary>
public class MaintenanceVisit : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public DateTime VisitDate { get; set; }

    /// <summary>Optional time of maintenance visit (HH:mm or HH:mm:ss), per ERPNext mntc_time.</summary>
    public string? VisitTime { get; set; }

    /// <summary>Type: Scheduled, Unscheduled, Breakdown.</summary>
    public string MaintenanceType { get; set; } = "Scheduled";

    /// <summary>Linked maintenance schedule (if this is a scheduled visit).</summary>
    public Guid? MaintenanceScheduleId { get; set; }

    /// <summary>Linked maintenance schedule detail row (if servicing a specific scheduled date).</summary>
    public Guid? MaintenanceScheduleDetailId { get; set; }

    /// <summary>Linked Warranty Claim if this visit was generated to service a warranty claim.</summary>
    public Guid? WarrantyClaimId { get; set; }

    public Guid? CustomerId { get; set; }
    public Guid? ContactId { get; set; }

    private string? _customerFeedback;
    /// <summary>Customer feedback recorded on the visit, sanitized per ERPNext rich-text rules.</summary>
    public string? CustomerFeedback
    {
        get => _customerFeedback;
        set => _customerFeedback = value == null
            ? null
            : MyERP.Core.DomainServices.TransactionValidationService.SanitizeRichTextInput(value);
    }

    /// <summary>Overall completion status.</summary>
    public MaintenanceVisitStatus CompletionStatus { get; private set; } = MaintenanceVisitStatus.Open;

    private readonly List<MaintenanceVisitPurpose> _purposes = new();
    public IReadOnlyList<MaintenanceVisitPurpose> Purposes => _purposes.AsReadOnly();

    protected MaintenanceVisit() { }

    public MaintenanceVisit(Guid id, Guid companyId, DateTime visitDate, string maintenanceType, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        VisitDate = visitDate;
        MaintenanceType = maintenanceType;
        TenantId = tenantId;
    }

    public void AddPurpose(MaintenanceVisitPurpose purpose)
    {
        _purposes.Add(purpose);
    }

    public void ClearPurposes()
    {
        _purposes.Clear();
    }

    public void Complete()
    {
        if (CompletionStatus is MaintenanceVisitStatus.Completed or MaintenanceVisitStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        CompletionStatus = MaintenanceVisitStatus.Completed;
    }

    public void PartiallyComplete()
    {
        if (CompletionStatus is MaintenanceVisitStatus.Completed or MaintenanceVisitStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        CompletionStatus = MaintenanceVisitStatus.PartiallyCompleted;
    }

    public void Cancel()
    {
        if (CompletionStatus == MaintenanceVisitStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        CompletionStatus = MaintenanceVisitStatus.Cancelled;
    }

    /// <summary>
    /// Collects all distinct MaintenanceScheduleDetail IDs referenced by the visit header or its purpose rows
    /// (per ERPNext maintenance_visit.py get_schedule_details()).
    /// </summary>
    public List<Guid> GetReferencedScheduleDetailIds()
    {
        if (MaintenanceScheduleDetailId.HasValue)
        {
            return new List<Guid> { MaintenanceScheduleDetailId.Value };
        }

        return _purposes
            .Where(p => p.MaintenanceScheduleDetailId.HasValue)
            .Select(p => p.MaintenanceScheduleDetailId!.Value)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Returns true if <paramref name="other"/> occurred strictly after this visit
    /// (by VisitDate, then VisitTime, then CreationTime), matching ERPNext check_if_last_visit().
    /// </summary>
    public bool IsEarlierThan(MaintenanceVisit other)
    {
        if (other.VisitDate.Date > VisitDate.Date)
        {
            return true;
        }

        if (other.VisitDate.Date < VisitDate.Date)
        {
            return false;
        }

        var thisTime = VisitTime ?? string.Empty;
        var otherTime = other.VisitTime ?? string.Empty;
        var timeCmp = string.CompareOrdinal(otherTime, thisTime);
        if (timeCmp != 0)
        {
            return timeCmp > 0;
        }

        return other.CreationTime > CreationTime;
    }

    /// <summary>
    /// Computes the ERPNext MaintenanceScheduleDetail (completion_status, actual_date) from all active
    /// (Completed or PartiallyCompleted) visits referencing that detail row.
    /// Completed visits take precedence over PartiallyCompleted; latest by VisitDate/VisitTime/CreationTime wins.
    /// </summary>
    public static (string CompletionStatus, DateTime? ActualDate) ComputeScheduleDetailStatus(
        IEnumerable<MaintenanceVisit> referencingVisits)
    {
        var submitted = referencingVisits
            .Where(v => v.CompletionStatus is MaintenanceVisitStatus.Completed or MaintenanceVisitStatus.PartiallyCompleted)
            .OrderByDescending(v => v.VisitDate.Date)
            .ThenByDescending(v => v.VisitTime ?? string.Empty, StringComparer.Ordinal)
            .ThenByDescending(v => v.CreationTime)
            .ToList();

        if (submitted.Count == 0)
        {
            return ("Pending", null);
        }

        var latestCompleted = submitted.FirstOrDefault(v => v.CompletionStatus == MaintenanceVisitStatus.Completed);
        if (latestCompleted != null)
        {
            return ("Fully Completed", latestCompleted.VisitDate);
        }

        var latestPartial = submitted[0];
        return ("Partially Completed", latestPartial.VisitDate);
    }
}

/// <summary>Purpose/work item within a maintenance visit.</summary>
public class MaintenanceVisitPurpose : Entity<Guid>
{
    public Guid MaintenanceVisitId { get; set; }
    public Guid? ItemId { get; set; }
    public string? ItemName { get; set; }
    public Guid? SerialNoId { get; set; }
    public Guid? ServicePersonId { get; set; }
    public Guid? MaintenanceScheduleDetailId { get; set; }
    public string WorkDone { get; set; } = null!;
    public string? WorkDetails { get; set; }

    protected MaintenanceVisitPurpose() { }
    public MaintenanceVisitPurpose(Guid id, Guid visitId, string workDone)
        : base(id)
    {
        MaintenanceVisitId = visitId;
        WorkDone = workDone;
    }
}

