using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Manufacturing.Entities;

/// <summary>
/// Workstation — physical production station with capacity, costs, and working hours.
/// Maps to ERPNext manufacturing/doctype/workstation.
/// </summary>
public class Workstation : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string Name { get; set; } = null!;

    /// <summary>Denormalized display name of the linked WorkstationType, if any.</summary>
    public string? WorkstationType { get; set; }

    /// <summary>Optional link to a WorkstationType cost template. Assigning/changing this
    /// copies the type's operating cost breakdown onto this Workstation (AppService-side,
    /// mirroring ERPNext workstation.py _set_data_based_on_workstation_type).</summary>
    public Guid? WorkstationTypeId { get; set; }

    private int _productionCapacity = 1;

    /// <summary>Concurrent jobs allowed (default 1). Non-negative (PR #48557 / commit 92a12d7fea).</summary>
    public int ProductionCapacity
    {
        get => _productionCapacity;
        set
        {
            if (value < 0)
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", nameof(ProductionCapacity));
            _productionCapacity = value;
        }
    }

    /// <summary>Auto-calculated: SUM of all cost component operating_cost.</summary>
    public decimal HourRate { get; private set; }

    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>Holiday list for blocking production scheduling.</summary>
    public Guid? HolidayListId { get; set; }

    private readonly List<WorkstationCost> _costs = new();
    public IReadOnlyList<WorkstationCost> Costs => _costs.AsReadOnly();

    private readonly List<WorkstationWorkingHour> _workingHours = new();
    public IReadOnlyList<WorkstationWorkingHour> WorkingHours => _workingHours.AsReadOnly();

    protected Workstation() { }

    public Workstation(Guid id, Guid companyId, string name, Guid? tenantId = null) : base(id)
    {
        CompanyId = companyId;
        Name = Check.NotNullOrWhiteSpace(name, nameof(name), 200);
        TenantId = tenantId;
    }

    public void AddCost(string component, decimal operatingCost)
    {
        var trimmed = Check.NotNullOrWhiteSpace(component, nameof(component), 100).Trim();
        if (_costs.Any(c => string.Equals(c.OperatingComponent, trimmed, StringComparison.OrdinalIgnoreCase)))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Duplicate cost component: {trimmed}");
        _costs.Add(new WorkstationCost(Guid.NewGuid(), Id, trimmed, operatingCost));
        RecalculateHourRate();
    }

    /// <summary>Replaces the full cost-component breakdown and recalculates HourRate.</summary>
    public void ReplaceCosts(IEnumerable<(string Component, decimal OperatingCost)> rows)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<(string Component, decimal OperatingCost)>();
        foreach (var row in rows)
        {
            var trimmed = Check.NotNullOrWhiteSpace(row.Component, nameof(row.Component), 100).Trim();
            if (!seen.Add(trimmed))
                throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                    .WithData("detail", $"Duplicate cost component: {trimmed}");
            if (row.OperatingCost < 0)
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", nameof(row.OperatingCost));
            normalized.Add((trimmed, row.OperatingCost));
        }

        _costs.Clear();
        foreach (var row in normalized)
            _costs.Add(new WorkstationCost(Guid.NewGuid(), Id, row.Component, row.OperatingCost));
        RecalculateHourRate();
    }

    /// <summary>Auto-calculated: SUM of hours for all enabled working hours (ERPNext PR #60595 / commit da8343617a).</summary>
    public decimal TotalWorkingHours => _workingHours.Where(wh => wh.IsEnabled).Sum(wh => wh.Hours);

    public void AddWorkingHour(string day, TimeSpan startTime, TimeSpan endTime, bool isEnabled = true)
    {
        if (startTime >= endTime)
            throw new ArgumentException("Start time must be before end time.");

        // ERPNext PR #60144, PR #60595: ignore disabled working hours when checking overlap
        if (isEnabled)
        {
            var overlap = _workingHours.Any(wh =>
                wh.IsEnabled &&
                string.Equals(wh.Day, day, StringComparison.OrdinalIgnoreCase) &&
                wh.StartTime < endTime &&
                wh.EndTime > startTime);

            if (overlap)
            {
                throw new BusinessException(MyERPDomainErrorCodes.WorkingHoursOverlap)
                    .WithData("day", day)
                    .WithData("startTime", startTime.ToString(@"hh\:mm"))
                    .WithData("endTime", endTime.ToString(@"hh\:mm"));
            }
        }

        _workingHours.Add(new WorkstationWorkingHour(Guid.NewGuid(), Id, day, startTime, endTime, isEnabled));
    }

    public void ReplaceWorkingHours(IEnumerable<(string Day, TimeSpan StartTime, TimeSpan EndTime, bool IsEnabled)> hours)
    {
        _workingHours.Clear();
        foreach (var (day, startTime, endTime, isEnabled) in hours)
        {
            AddWorkingHour(day, startTime, endTime, isEnabled);
        }
    }

    public void ReplaceWorkingHours(IEnumerable<(string Day, TimeSpan StartTime, TimeSpan EndTime)> hours)
    {
        ReplaceWorkingHours(hours.Select(h => (h.Day, h.StartTime, h.EndTime, true)));
    }

    private void RecalculateHourRate()
    {
        HourRate = _costs.Sum(c => c.OperatingCost);
    }

    /// <summary>
    /// Defaults a new Workstation's holiday list from the company default when not explicitly set
    /// per ERPNext PR #70603 (commit 001d572260, <c>Workstation.before_insert</c>).
    /// </summary>
    public static Guid? ResolveDefaultHolidayListOnInsert(
        Guid? currentHolidayListId,
        Func<Guid?> getDefaultHolidayListId)
    {
        if (currentHolidayListId.HasValue && currentHolidayListId.Value != Guid.Empty)
        {
            return currentHolidayListId;
        }

        return getDefaultHolidayListId();
    }
}

public class WorkstationCost : FullAuditedEntity<Guid>
{
    public Guid WorkstationId { get; set; }
    public string OperatingComponent { get; set; } = null!;
    public decimal OperatingCost { get; set; }

    protected WorkstationCost() { }
    public WorkstationCost(Guid id, Guid workstationId, string component, decimal cost) : base(id)
    {
        if (cost < 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", nameof(cost));

        WorkstationId = workstationId;
        OperatingComponent = component;
        OperatingCost = cost;
    }
}

public class WorkstationWorkingHour : FullAuditedEntity<Guid>
{
    public Guid WorkstationId { get; set; }
    public string Day { get; set; } = null!;
    public TimeSpan StartTime { get; set; }
    public TimeSpan EndTime { get; set; }
    public bool IsEnabled { get; set; } = true;

    /// <summary>Auto-calculated shift duration in hours (gotcha #1834).</summary>
    public decimal Hours => (decimal)(EndTime - StartTime).TotalHours;

    protected WorkstationWorkingHour() { }
    public WorkstationWorkingHour(Guid id, Guid workstationId, string day, TimeSpan startTime, TimeSpan endTime, bool isEnabled = true) : base(id)
    {
        WorkstationId = workstationId;
        Day = day;
        StartTime = startTime;
        EndTime = endTime;
        IsEnabled = isEnabled;
    }
}
