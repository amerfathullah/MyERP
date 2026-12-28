using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Support.Entities;

/// <summary>
/// Service Level Agreement — defines response/resolution targets by priority, scoped to a
/// customer/customer group/territory (EntityType+EntityId) or applied as the company default.
/// Maps to ERPNext support/doctype/service_level_agreement.
/// </summary>
public class ServiceLevelAgreement : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string Name { get; set; } = null!;

    /// <summary>Targeting scope: "Customer", "Customer Group", "Territory". Null when IsDefault.</summary>
    public string? EntityType { get; set; }

    /// <summary>Id of the targeted Customer/Customer Group/Territory.</summary>
    public Guid? EntityId { get; set; }

    public Guid? CustomerGroupId { get; set; }
    public Guid? HolidayListId { get; set; }

    /// <summary>Optional validity window start date (ERPNext start_date).</summary>
    public DateTime? StartDate { get; set; }

    /// <summary>Optional validity window end date (ERPNext end_date).</summary>
    public DateTime? EndDate { get; set; }

    /// <summary>Default priority name resolved from Priorities rows (ERPNext default_priority).</summary>
    public string? DefaultPriority { get; set; }

    /// <summary>Fallback resolution target (hours) when no per-priority row matches.</summary>
    public int ResolutionTimeHours { get; set; }

    /// <summary>Fallback response target (hours) when no per-priority row matches.</summary>
    public int ResponseTimeHours { get; set; }

    /// <summary>Applied when a matching Customer/Group/Territory-specific SLA is not found.</summary>
    public bool IsDefault { get; set; }

    /// <summary>Pause the resolution clock while the Issue is on hold.</summary>
    public bool ApplyOnResolution { get; set; } = true;

    public bool IsActive { get; set; } = true;

    private readonly List<ServiceLevelPriority> _priorities = new();
    public IReadOnlyList<ServiceLevelPriority> Priorities => _priorities.AsReadOnly();

    private readonly List<ServiceDay> _serviceDays = new();
    public IReadOnlyList<ServiceDay> ServiceDays => _serviceDays.AsReadOnly();

    protected ServiceLevelAgreement() { }

    public ServiceLevelAgreement(Guid id, Guid companyId, string name, int resolutionTimeHours, int responseTimeHours, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        Name = Check.NotNullOrWhiteSpace(name, nameof(name), ServiceLevelAgreementConsts.MaxNameLength);
        ResolutionTimeHours = resolutionTimeHours;
        ResponseTimeHours = responseTimeHours;
        TenantId = tenantId;
    }

    public void AddPriority(ServiceLevelPriority priority)
    {
        priority.Validate(ApplyOnResolution);
        _priorities.Add(priority);
        if (priority.IsDefault)
        {
            DefaultPriority = priority.PriorityName;
        }
    }

    public void ClearPriorities()
    {
        _priorities.Clear();
        DefaultPriority = null;
    }

    public void ClearServiceDays()
    {
        _serviceDays.Clear();
    }

    /// <summary>Returns true when this SLA is active and within its optional StartDate..EndDate window.</summary>
    public bool IsValidOn(DateTime asOfUtc)
    {
        if (!IsActive) return false;
        var date = asOfUtc.Date;
        if (StartDate.HasValue && StartDate.Value.Date > date) return false;
        if (EndDate.HasValue && EndDate.Value.Date < date) return false;
        return true;
    }

    /// <summary>
    /// Validates all priorities in this SLA (gotcha #827 &amp; ERPNext check_priorities).
    /// Enforces: response_time &gt; 0, resolution_time &gt;= response_time when ApplyOnResolution,
    /// and no duplicate priority names.
    /// </summary>
    public void ValidatePriorities()
    {
        if (ApplyOnResolution && ResolutionTimeHours > 0 && ResolutionTimeHours < ResponseTimeHours)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Default Resolution Time must be greater than or equal to Response Time.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? defaultPriority = null;

        foreach (var p in _priorities)
        {
            p.Validate(ApplyOnResolution);
            if (!seen.Add(p.PriorityName.Trim()))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Priority '{p.PriorityName}' has been repeated.");
            }
            if (p.IsDefault)
            {
                defaultPriority = p.PriorityName;
            }
        }

        DefaultPriority = defaultPriority ?? _priorities.FirstOrDefault()?.PriorityName;
    }

    /// <summary>
    /// Validates StartDate/EndDate range and ServiceDays windows per ERPNext validate_doc &amp; check_support_and_resolution.
    /// </summary>
    public void ValidateScheduleAndDates()
    {
        if (StartDate.HasValue && EndDate.HasValue && EndDate.Value.Date < StartDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange)
                .WithData("detail", "Service Level Agreement End Date cannot be before Start Date.");
        }

        var seenDays = new HashSet<DayOfWeek>();
        foreach (var d in _serviceDays)
        {
            if (d.EndTime <= d.StartTime)
            {
                throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange)
                    .WithData("detail", $"Start Time cannot be greater than or equal to End Time for {d.DayOfWeek}.");
            }
            if (!seenDays.Add(d.DayOfWeek))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Workday {d.DayOfWeek} has been repeated.");
            }
        }
    }

    public void AddServiceDay(ServiceDay day)
    {
        _serviceDays.Add(day);
    }

    /// <summary>Per-priority targets, falling back to the SLA-level defaults when unmatched.</summary>
    public (decimal ResponseHours, decimal ResolutionHours) GetTargets(string? priorityName)
    {
        var match = string.IsNullOrWhiteSpace(priorityName)
            ? null
            : _priorities.FirstOrDefault(p => string.Equals(p.PriorityName, priorityName, StringComparison.OrdinalIgnoreCase));

        if (match != null)
            return (match.ResponseTimeHours, match.ResolutionTimeHours);

        return (ResponseTimeHours, ResolutionTimeHours);
    }

    /// <summary>
    /// Computes a working-hours-aware deadline. Walks forward from <paramref name="from"/>,
    /// counting only time inside configured ServiceDays windows and skipping configured holidays;
    /// falls back to 24/7 if no service days are configured.
    /// Mirrors ERPNext's get_expected_time_for with Holiday List calendar exclusion.
    /// </summary>
    public DateTime ComputeDeadline(DateTime from, decimal durationHours)
        => ComputeDeadline(from, durationHours, null);

    public DateTime ComputeDeadline(DateTime from, decimal durationHours, IEnumerable<DateTime>? holidays)
    {
        if (durationHours <= 0)
            return from.AddHours((double)durationHours);

        var holidayDates = holidays != null
            ? holidays.Select(d => d.Date).ToHashSet()
            : null;

        if (_serviceDays.Count == 0 && (holidayDates == null || holidayDates.Count == 0))
            return from.AddHours((double)durationHours);

        var remaining = TimeSpan.FromHours((double)durationHours);
        var cursor = from;

        for (var guard = 0; guard < 366 && remaining > TimeSpan.Zero; guard++)
        {
            if (holidayDates != null && holidayDates.Contains(cursor.Date))
            {
                cursor = cursor.Date.AddDays(1);
                continue;
            }

            TimeSpan startOfDay;
            TimeSpan endOfDay;
            if (_serviceDays.Count > 0)
            {
                var window = _serviceDays.FirstOrDefault(d => d.DayOfWeek == cursor.DayOfWeek);
                if (window == null)
                {
                    cursor = cursor.Date.AddDays(1);
                    continue;
                }
                startOfDay = window.StartTime;
                endOfDay = window.EndTime;
            }
            else
            {
                startOfDay = TimeSpan.Zero;
                endOfDay = TimeSpan.FromHours(24);
            }

            var dayStart = cursor.Date.Add(startOfDay);
            var dayEnd = cursor.Date.Add(endOfDay);
            var windowStart = cursor > dayStart ? cursor : dayStart;

            if (windowStart >= dayEnd)
            {
                cursor = cursor.Date.AddDays(1);
                continue;
            }

            var available = dayEnd - windowStart;
            if (available >= remaining)
            {
                cursor = windowStart + remaining;
                remaining = TimeSpan.Zero;
            }
            else
            {
                remaining -= available;
                cursor = cursor.Date.AddDays(1);
            }
        }

        return cursor;
    }

    /// <summary>
    /// Computes total working hours between <paramref name="from"/> and <paramref name="to"/>
    /// according to the SLA's configured service day windows and Holiday List (or elapsed hours if 24x7 with no holidays).
    /// Per ERPNext PR #61495: SLA hold duration only counts working hours within service windows.
    /// </summary>
    public decimal GetWorkingHoursBetween(DateTime from, DateTime to)
        => GetWorkingHoursBetween(from, to, null);

    public decimal GetWorkingHoursBetween(DateTime from, DateTime to, IEnumerable<DateTime>? holidays)
    {
        if (to <= from)
            return 0m;

        var holidayDates = holidays != null
            ? holidays.Select(d => d.Date).ToHashSet()
            : null;

        if (_serviceDays.Count == 0 && (holidayDates == null || holidayDates.Count == 0))
            return (decimal)(to - from).TotalHours;

        var totalHours = 0m;
        var cursor = from.Date;
        var endDate = to.Date;

        while (cursor <= endDate)
        {
            if (holidayDates != null && holidayDates.Contains(cursor))
            {
                cursor = cursor.AddDays(1);
                continue;
            }

            if (_serviceDays.Count == 0)
            {
                var windowStart = cursor;
                var windowEnd = cursor.AddDays(1);
                var overlapStart = from > windowStart ? from : windowStart;
                var overlapEnd = to < windowEnd ? to : windowEnd;
                if (overlapEnd > overlapStart)
                {
                    totalHours += (decimal)(overlapEnd - overlapStart).TotalHours;
                }
            }
            else
            {
                var window = _serviceDays.FirstOrDefault(d => d.DayOfWeek == cursor.DayOfWeek);
                if (window != null)
                {
                    var windowStart = cursor.Add(window.StartTime);
                    var windowEnd = cursor.Add(window.EndTime);
                    var overlapStart = from > windowStart ? from : windowStart;
                    var overlapEnd = to < windowEnd ? to : windowEnd;

                    if (overlapEnd > overlapStart)
                    {
                        totalHours += (decimal)(overlapEnd - overlapStart).TotalHours;
                    }
                }
            }
            cursor = cursor.AddDays(1);
        }

        return totalHours;
    }
}

/// <summary>Per-priority response/resolution targets within a Service Level Agreement.</summary>
public class ServiceLevelPriority : Entity<Guid>
{
    public Guid ServiceLevelAgreementId { get; set; }
    public string PriorityName { get; set; } = null!;
    public decimal ResponseTimeHours { get; set; }
    public decimal ResolutionTimeHours { get; set; }
    public bool IsDefault { get; set; }

    protected ServiceLevelPriority() { }

    public ServiceLevelPriority(Guid id, Guid serviceLevelAgreementId, string priorityName,
        decimal responseTimeHours, decimal resolutionTimeHours)
        : base(id)
    {
        ServiceLevelAgreementId = serviceLevelAgreementId;
        PriorityName = Check.NotNullOrWhiteSpace(priorityName, nameof(priorityName), ServiceLevelPriorityConsts.MaxPriorityNameLength);
        ResponseTimeHours = responseTimeHours;
        ResolutionTimeHours = resolutionTimeHours;
    }

    /// <summary>
    /// Validates priority targets (gotcha #827).
    /// </summary>
    public void Validate(bool applyOnResolution = true)
    {
        if (ResponseTimeHours <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Response Time for priority '{PriorityName}' must be greater than zero.");
        }

        if (applyOnResolution && ResolutionTimeHours > 0 && ResolutionTimeHours < ResponseTimeHours)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Resolution Time for priority '{PriorityName}' must be greater than or equal to Response Time.");
        }
    }
}

/// <summary>Working-hours window for one day of the week within a Service Level Agreement.</summary>
public class ServiceDay : Entity<Guid>
{
    public Guid ServiceLevelAgreementId { get; set; }
    public DayOfWeek DayOfWeek { get; set; }
    public TimeSpan StartTime { get; set; }
    public TimeSpan EndTime { get; set; }

    protected ServiceDay() { }

    public ServiceDay(Guid id, Guid serviceLevelAgreementId, DayOfWeek dayOfWeek, TimeSpan startTime, TimeSpan endTime)
        : base(id)
    {
        ServiceLevelAgreementId = serviceLevelAgreementId;
        DayOfWeek = dayOfWeek;
        StartTime = startTime;
        EndTime = endTime;
    }
}
