using System;
using System.Collections.Generic;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Maintenance.Entities;

/// <summary>
/// Maintenance Schedule — planned preventive maintenance calendar for assets/serial numbers.
/// Auto-generates visit dates based on periodicity (Monthly, Quarterly, etc.).
/// </summary>
public class MaintenanceSchedule : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    /// <summary>Asset or item being maintained.</summary>
    public Guid? AssetId { get; set; }
    public Guid? ItemId { get; set; }
    public Guid? SerialNoId { get; set; }

    /// <summary>Customer whose asset is being maintained (for warranty/AMC).</summary>
    public Guid? CustomerId { get; set; }

    /// <summary>Linked Sales Order that triggered this maintenance contract.</summary>
    public Guid? SalesOrderId { get; set; }

    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }

    /// <summary>Frequency: Weekly, Monthly, Quarterly, HalfYearly, Yearly, Random.</summary>
    public string Periodicity { get; set; } = "Quarterly";

    /// <summary>Optional explicit number of scheduled visits (ERPNext MaintenanceScheduleItem.no_of_visits).</summary>
    public int? NoOfVisits { get; set; }

    /// <summary>Assigned maintenance person.</summary>
    public Guid? SalesPersonId { get; set; }

    public MaintenanceScheduleStatus Status { get; private set; } = MaintenanceScheduleStatus.Draft;

    private readonly List<MaintenanceScheduleDetail> _details = new();
    public IReadOnlyList<MaintenanceScheduleDetail> Details => _details.AsReadOnly();

    protected MaintenanceSchedule() { }

    public MaintenanceSchedule(Guid id, Guid companyId, DateTime startDate, DateTime endDate,
        string periodicity, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        StartDate = startDate;
        EndDate = endDate;
        Periodicity = periodicity;
        TenantId = tenantId;
    }

    public void AddDetail(MaintenanceScheduleDetail detail)
    {
        _details.Add(detail);
    }

    public void ClearDetails()
    {
        _details.Clear();
    }

    /// <summary>Update editable schedule parameters while Draft. Returns true when schedule-affecting fields changed.</summary>
    public bool UpdateDetails(
        Guid? customerId,
        Guid? itemId,
        Guid? serialNoId,
        Guid? salesOrderId,
        Guid? assetId,
        Guid? salesPersonId,
        DateTime startDate,
        DateTime endDate,
        string periodicity,
        int? noOfVisits)
    {
        if (Status != MaintenanceScheduleStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft Maintenance Schedules can be updated.");
        }

        ValidateEndDateVisits(startDate, endDate, periodicity, noOfVisits);

        var scheduleInputsChanged =
            ItemId != itemId
            || SerialNoId != serialNoId
            || SalesPersonId != salesPersonId
            || StartDate.Date != startDate.Date
            || EndDate.Date != endDate.Date
            || !string.Equals(Periodicity, periodicity, StringComparison.OrdinalIgnoreCase)
            || NoOfVisits != noOfVisits;

        CustomerId = customerId;
        ItemId = itemId;
        SerialNoId = serialNoId;
        SalesOrderId = salesOrderId;
        AssetId = assetId;
        SalesPersonId = salesPersonId;
        StartDate = startDate;
        EndDate = endDate;
        Periodicity = periodicity;
        NoOfVisits = noOfVisits;

        return scheduleInputsChanged;
    }

    /// <summary>
    /// Validates StartDate, EndDate, Periodicity, and NoOfVisits per ERPNext
    /// maintenance_schedule.py (validate_end_date_visits &amp; validate_maintenance_detail).
    /// </summary>
    public static void ValidateEndDateVisits(DateTime startDate, DateTime endDate, string periodicity, int? noOfVisits)
    {
        if (endDate.Date < startDate.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange)
                .WithData("detail", "Maintenance Schedule End Date cannot be before Start Date.");
        }

        if (!noOfVisits.HasValue)
        {
            return;
        }

        if (noOfVisits.Value <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Number of visits must be greater than zero.");
        }

        var dateDiff = (endDate.Date - startDate.Date).Days;
        if (dateDiff <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange)
                .WithData("detail", "Start Date must be earlier than End Date when specifying number of visits.");
        }

        if (noOfVisits.Value > dateDiff)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Number of visits ({noOfVisits.Value}) cannot exceed the {dateDiff} days between Start Date and End Date.");
        }

        if (string.Equals(periodicity, "Random", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var daysInPeriod = GetDaysInPeriodOrZero(periodicity);
        if (daysInPeriod <= 0)
        {
            return;
        }

        var expectedVisits = (int)Math.Round((dateDiff + 1m) / daysInPeriod, MidpointRounding.ToEven);
        if (expectedVisits > 0 && noOfVisits.Value != expectedVisits)
        {
            var suggestedEndDate = startDate.Date.AddDays(noOfVisits.Value * daysInPeriod);
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"{noOfVisits.Value} {periodicity} visits need an End Date around {suggestedEndDate:yyyy-MM-dd}. Change the End Date or Number of Visits.");
        }
    }

    public static int GetDaysInPeriodOrZero(string? periodicity) => periodicity switch
    {
        "Weekly" => 7,
        "Monthly" => 30,
        "Quarterly" => 91,
        "HalfYearly" or "Half Yearly" => 182,
        "Yearly" => 365,
        "TwoYearly" => 730,
        "ThreeYearly" => 1095,
        _ => 0,
    };

    /// <summary>
    /// Validates Serial No eligibility for a Maintenance Schedule per ERPNext
    /// maintenance_schedule.py validate_serial_no() and validate_serial_no_for_customer().
    /// Throws on hard violations (item mismatch, still in stock, under warranty/AMC, before delivery);
    /// returns a non-blocking warning message when the serial belongs to a different customer.
    /// </summary>
    public static string? ValidateSerialNoForSchedule(
        string serialNumber,
        Guid serialItemId,
        Guid? serialWarehouseId,
        Guid? serialCustomerId,
        DateTime? warrantyExpiryDate,
        DateTime? amcExpiryDate,
        Guid? scheduleItemId,
        Guid? scheduleCustomerId,
        DateTime startDate,
        DateTime? deliveryDate = null)
    {
        if (scheduleItemId.HasValue && scheduleItemId.Value != Guid.Empty && serialItemId != scheduleItemId.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Serial No {serialNumber} does not belong to the selected Item.");
        }

        if (serialWarehouseId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Serial No {serialNumber} is still in stock in a warehouse and cannot be placed on a Maintenance Schedule.");
        }

        if (warrantyExpiryDate.HasValue && warrantyExpiryDate.Value.Date >= startDate.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Serial No {serialNumber} is under warranty until {warrantyExpiryDate.Value:yyyy-MM-dd}.");
        }

        if (amcExpiryDate.HasValue && amcExpiryDate.Value.Date >= startDate.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Serial No {serialNumber} is already under maintenance contract until {amcExpiryDate.Value:yyyy-MM-dd}.");
        }

        if (deliveryDate.HasValue && deliveryDate.Value.Date >= startDate.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Maintenance start date cannot be on or before delivery date ({deliveryDate.Value:yyyy-MM-dd}) for Serial No {serialNumber}.");
        }

        if (serialCustomerId.HasValue && scheduleCustomerId.HasValue
            && scheduleCustomerId.Value != Guid.Empty
            && serialCustomerId.Value != scheduleCustomerId.Value)
        {
            return $"Serial No {serialNumber} was sold to a different customer than the Maintenance Schedule customer.";
        }

        return null;
    }

    public void Submit()
    {
        if (Status != MaintenanceScheduleStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = MaintenanceScheduleStatus.Submitted;
    }

    public void Cancel()
    {
        if (Status == MaintenanceScheduleStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = MaintenanceScheduleStatus.Cancelled;
    }
}

/// <summary>Individual scheduled maintenance visit date.</summary>
public class MaintenanceScheduleDetail : Entity<Guid>
{
    public Guid MaintenanceScheduleId { get; set; }
    public DateTime ScheduledDate { get; set; }
    public DateTime? ActualDate { get; set; }
    public bool IsCompleted { get; set; }

    /// <summary>Completion status per ERPNext: Pending, Partially Completed, Fully Completed.</summary>
    public string CompletionStatus { get; set; } = "Pending";

    public string? Notes { get; set; }

    protected MaintenanceScheduleDetail() { }
    public MaintenanceScheduleDetail(Guid id, Guid scheduleId, DateTime scheduledDate)
        : base(id)
    {
        MaintenanceScheduleId = scheduleId;
        ScheduledDate = scheduledDate;
        CompletionStatus = "Pending";
    }

    public void SetCompletionStatus(string completionStatus, DateTime? actualDate)
    {
        CompletionStatus = string.IsNullOrWhiteSpace(completionStatus) ? "Pending" : completionStatus;
        IsCompleted = string.Equals(CompletionStatus, "Fully Completed", StringComparison.OrdinalIgnoreCase);
        ActualDate = actualDate;
    }
}

public enum MaintenanceScheduleStatus
{
    Draft = 0,
    Submitted = 1,
    Cancelled = 2,
}
