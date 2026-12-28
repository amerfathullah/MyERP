using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Projects.Entities;

/// <summary>
/// Timesheet — tracks time spent by an employee on activities/projects.
/// Billable time is invoiced through <see cref="DomainServices.TimesheetBillingService"/>.
/// Supports overlap validation (configurable per Projects Settings).
/// </summary>
public class Timesheet : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public Guid EmployeeId { get; set; }
    public string? EmployeeName { get; set; }
    public string? Title { get; set; }

    public TimesheetStatus Status { get; private set; } = TimesheetStatus.Draft;

    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }

    /// <summary>Total hours across all detail rows.</summary>
    public decimal TotalHours { get; set; }

    /// <summary>Total billable hours.</summary>
    public decimal TotalBillableHours { get; set; }

    /// <summary>Total billing amount.</summary>
    public decimal TotalBillingAmount { get; set; }

    /// <summary>Total costing amount (for internal cost tracking).</summary>
    public decimal TotalCostingAmount { get; set; }

    public string? Note { get; set; }

    /// <summary>
    /// Optional Customer owning this timesheet (ERPNext PR #69655 / commit 38fbd75b57).
    /// When set, only Sales Invoices for this Customer may fetch or bill this timesheet.
    /// </summary>
    public Guid? CustomerId { get; set; }

    /// <summary>
    /// Transaction currency for this timesheet (ERPNext PR #68311).
    /// </summary>
    public string? Currency { get; set; }

    /// <summary>
    /// Exchange rate from <see cref="Currency"/> to company currency (ERPNext PR #68311).
    /// </summary>
    public decimal ExchangeRate { get; set; }

    /// <summary>Billable hours already on a submitted Sales Invoice.</summary>
    public decimal TotalBilledHours { get; private set; }

    /// <summary>Billing amount already on a submitted Sales Invoice, in <see cref="Currency"/>.</summary>
    public decimal TotalBilledAmount { get; private set; }

    /// <summary>Share of the billable amount (or hours, when no amount) that is invoiced, 0 to 100.</summary>
    public decimal PerBilled { get; private set; }

    /// <summary>True from submit until cancel, whatever the billing progress.</summary>
    public bool IsSubmitted => Status is TimesheetStatus.Submitted
        or TimesheetStatus.PartiallyBilled
        or TimesheetStatus.Billed;

    /// <summary>True when at least one time log is on a submitted Sales Invoice.</summary>
    public bool HasBilledDetails => _details.Any(d => d.SalesInvoiceId.HasValue);

    /// <summary>Converts an amount in timesheet currency to company currency.</summary>
    public decimal ToCompanyCurrency(decimal amount) =>
        Math.Round(amount * (ExchangeRate > 0m ? ExchangeRate : 1m), 2, MidpointRounding.AwayFromZero);

    private readonly List<TimesheetDetail> _details = new();
    public IReadOnlyList<TimesheetDetail> Details => _details.AsReadOnly();

    protected Timesheet() { }

    public Timesheet(Guid id, Guid companyId, Guid employeeId, DateTime startDate, DateTime endDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        EmployeeId = employeeId;
        StartDate = startDate;
        EndDate = endDate;
        TenantId = tenantId;
    }

    public void AddDetail(TimesheetDetail detail)
    {
        if (Status != TimesheetStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        _details.Add(detail);
        RecalculateTotals();
    }

    public void ClearDetails()
    {
        if (Status != TimesheetStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        _details.Clear();
        RecalculateTotals();
    }

    /// <summary>
    /// Returns true if a timesheet with <paramref name="timesheetCustomerId"/> is eligible to be
    /// fetched or billed on a Sales Invoice for <paramref name="invoiceCustomerId"/> per
    /// ERPNext PR #69655 (commit 38fbd75b57): matches when unassigned or matching the invoice's customer.
    /// </summary>
    public static bool IsBillableForCustomer(Guid? timesheetCustomerId, Guid invoiceCustomerId)
    {
        return !timesheetCustomerId.HasValue
            || timesheetCustomerId.Value == Guid.Empty
            || timesheetCustomerId.Value == invoiceCustomerId;
    }

    /// <summary>
    /// Validates that a timesheet row linked to a Sales Invoice does not belong to another customer
    /// per ERPNext PR #69655 (<c>TimesheetBillingService.validate_time_sheets_are_submitted</c>).
    /// </summary>
    public static void ValidateCustomerForBilling(
        Guid? timesheetCustomerId,
        Guid invoiceCustomerId,
        string timesheetLabel,
        int rowIndex)
    {
        if (!IsBillableForCustomer(timesheetCustomerId, invoiceCustomerId))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Row {rowIndex}: Timesheet {timesheetLabel} belongs to Customer {timesheetCustomerId}");
        }
    }

    /// <summary>
    /// Replaces the time logs, keeping rows whose id matches so their invoice link survives.
    /// Allowed on submitted timesheets too (ERPNext allow-on-submit time logs, PR #51455 / commit
    /// f622996c48), but a time log on a submitted Sales Invoice can be neither changed nor removed.
    /// </summary>
    public void UpdateDetails(IEnumerable<TimesheetDetail> details)
    {
        if (Status == TimesheetStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var incoming = details.ToList();
        var incomingIds = incoming.Select(d => d.Id).ToHashSet();
        foreach (var removed in _details.Where(d => !incomingIds.Contains(d.Id)).ToList())
        {
            EnsureNotBilled(removed);
            _details.Remove(removed);
        }

        foreach (var row in incoming)
        {
            var existing = _details.FirstOrDefault(d => d.Id == row.Id);
            if (existing == null)
            {
                _details.Add(row);
            }
            else
            {
                if (!existing.HasSameBillingValuesAs(row)) EnsureNotBilled(existing);
                existing.CopyValuesFrom(row);
            }
        }

        RecalculateTotals();
        UpdateBillingStatus();
    }

    /// <summary>Links a time log to the Sales Invoice that bills it and refreshes the billing status.</summary>
    public void MarkBilled(Guid detailId, Guid salesInvoiceId)
    {
        if (!IsSubmitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var detail = _details.First(d => d.Id == detailId);
        if (detail.SalesInvoiceId.HasValue && detail.SalesInvoiceId != salesInvoiceId)
            EnsureNotBilled(detail);

        detail.SalesInvoiceId = salesInvoiceId;
        RecalculateTotals();
        UpdateBillingStatus();
    }

    /// <summary>Releases every time log billed by the given Sales Invoice so it can be billed again.</summary>
    public void ReleaseBilling(Guid salesInvoiceId)
    {
        foreach (var detail in _details.Where(d => d.SalesInvoiceId == salesInvoiceId))
        {
            detail.SalesInvoiceId = null;
        }
        RecalculateTotals();
        UpdateBillingStatus();
    }

    private static void EnsureNotBilled(TimesheetDetail detail)
    {
        if (detail.SalesInvoiceId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.TimeLogAlreadyBilled)
                .WithData("activityType", detail.ActivityType)
                .WithData("date", detail.FromTime.ToString("yyyy-MM-dd"));
        }
    }

    /// <summary>Per ERPNext timesheet.py set_status: 100% is Billed, anything above 0 is Partially Billed.</summary>
    private void UpdateBillingStatus()
    {
        if (!IsSubmitted) return;
        Status = PerBilled >= 100m ? TimesheetStatus.Billed
            : PerBilled > 0m ? TimesheetStatus.PartiallyBilled
            : TimesheetStatus.Submitted;
    }

    public void Submit()
    {
        if (Status != TimesheetStatus.Draft || !_details.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = TimesheetStatus.Submitted;
    }

    public void Cancel()
    {
        if (Status == TimesheetStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (_details.FirstOrDefault(d => d.SalesInvoiceId.HasValue) is { } billed)
            EnsureNotBilled(billed);
        Status = TimesheetStatus.Cancelled;
    }

    /// <summary>
    /// Sets <see cref="ExchangeRate"/> from <see cref="Currency"/> and <paramref name="companyCurrency"/>
    /// per ERPNext PR #68311 (<c>Timesheet.set_exchange_rate</c>):
    /// - A company-currency (or blank currency) timesheet always has rate <c>1</c>.
    /// - A foreign-currency timesheet without a rate (<c>&lt;= 0</c>) fetches the current rate (fallback <c>1</c>).
    /// - An explicitly set positive rate (<c>1</c> included) is preserved.
    /// </summary>
    public void SetExchangeRate(string? companyCurrency, Func<string, string, decimal>? getExchangeRate = null)
    {
        ExchangeRate = ResolveExchangeRate(Currency, companyCurrency, ExchangeRate, getExchangeRate);
    }

    /// <summary>
    /// Pure helper for ERPNext PR #68311 (<c>Timesheet.set_exchange_rate</c>).
    /// </summary>
    public static decimal ResolveExchangeRate(
        string? timesheetCurrency,
        string? companyCurrency,
        decimal currentExchangeRate,
        Func<string, string, decimal>? getExchangeRate = null)
    {
        if (string.IsNullOrWhiteSpace(timesheetCurrency)
            || string.Equals(timesheetCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        if (currentExchangeRate > 0m)
        {
            return currentExchangeRate;
        }

        var fetched = (!string.IsNullOrWhiteSpace(companyCurrency) && getExchangeRate != null)
            ? getExchangeRate(timesheetCurrency, companyCurrency)
            : 0m;
        return fetched > 0m ? fetched : 1m;
    }

    /// <summary>
    /// Resolves a Timesheet's exchange rate on its <paramref name="startDate"/> per ERPNext PRs #69398 and #69399
    /// (<c>Timesheet.set_exchange_rate</c>):
    /// - Company-currency timesheets always return 1.
    /// - When <paramref name="currentExchangeRate"/> is 0 or 1 (draft fallback), looks up the rate on
    ///   <paramref name="startDate"/>; returns 0 when no exchange rate exists so submission is blocked rather
    ///   than silently keeping 1.
    /// </summary>
    public static decimal ResolveExchangeRateForStartDate(
        string? timesheetCurrency,
        string? companyCurrency,
        decimal currentExchangeRate,
        DateTime startDate,
        Func<string, string, DateTime, decimal>? getExchangeRate = null)
    {
        if (string.IsNullOrWhiteSpace(timesheetCurrency)
            || string.Equals(timesheetCurrency, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        if (currentExchangeRate == 0m || currentExchangeRate == 1m)
        {
            var fetched = (!string.IsNullOrWhiteSpace(companyCurrency) && getExchangeRate != null)
                ? getExchangeRate(timesheetCurrency, companyCurrency, startDate.Date)
                : 0m;
            if (fetched == 0m || currentExchangeRate == 0m)
            {
                return fetched;
            }
        }

        return currentExchangeRate;
    }

    /// <summary>
    /// Prevents submitting a foreign-currency Timesheet with a missing (0) exchange rate
    /// per ERPNext PR #69399 (<c>Timesheet.validate_exchange_rate</c>).
    /// </summary>
    public static void ValidateExchangeRateForSubmit(
        string? timesheetCurrency,
        string? companyCurrency,
        decimal exchangeRate,
        DateTime startDate)
    {
        if (exchangeRate <= 0m)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("currency", timesheetCurrency ?? string.Empty)
                .WithData("companyCurrency", companyCurrency ?? string.Empty)
                .WithData("detail",
                    $"No exchange rate was found for {timesheetCurrency} to {companyCurrency} on {startDate:yyyy-MM-dd}. Please set the Exchange Rate, or create a Currency Exchange record for a rate of 1.");
        }
    }

    /// <summary>
    /// Resolves a Timesheet's exchange rate on save per ERPNext PR #70526 (commit 10dbda9e45):
    /// - Same or empty currency resolves to 1.
    /// - When currency changed since last save while exchange rate stayed equal to its saved value,
    ///   refetches the rate for the new currency.
    /// - When exchange rate is 0 or 1 for a foreign currency, attempts to fetch a rate.
    /// </summary>
    public static decimal ResolveExchangeRateOnSave(
        string? currentCurrency,
        decimal currentExchangeRate,
        string? savedCurrency,
        decimal? savedExchangeRate,
        string companyCurrency,
        Func<string, string, decimal> fetchExchangeRate)
    {
        if (string.IsNullOrWhiteSpace(currentCurrency)
            || string.Equals(currentCurrency.Trim(), companyCurrency.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        var currencyChangedWithoutRateEdit = !string.IsNullOrWhiteSpace(savedCurrency)
            && !string.Equals(savedCurrency.Trim(), currentCurrency.Trim(), StringComparison.OrdinalIgnoreCase)
            && savedExchangeRate.HasValue
            && savedExchangeRate.Value == currentExchangeRate;

        if (currencyChangedWithoutRateEdit)
        {
            return fetchExchangeRate(currentCurrency.Trim(), companyCurrency.Trim());
        }

        if (currentExchangeRate == 0m || currentExchangeRate == 1m)
        {
            var fetched = fetchExchangeRate(currentCurrency.Trim(), companyCurrency.Trim());
            if (fetched != 0m || currentExchangeRate == 0m)
            {
                return fetched;
            }
        }

        return currentExchangeRate;
    }

    /// <summary>
    /// Updates a Timesheet detail's billing hours when hours changed without an explicit billing-hours
    /// edit per ERPNext PR #70526 (<c>TimesheetDetail.update_billing_hours</c>).
    /// </summary>
    public static decimal ResolveBillingHoursOnSave(
        bool isBillable,
        decimal currentHours,
        decimal currentBillingHours,
        decimal? savedHours = null,
        decimal? savedBillingHours = null)
    {
        if (!isBillable)
        {
            return 0m;
        }

        var hoursChangedWithoutBillingEdit = savedHours.HasValue
            && savedBillingHours.HasValue
            && savedBillingHours.Value == currentBillingHours
            && savedHours.Value != currentHours;

        if (currentBillingHours == 0m || hoursChangedWithoutBillingEdit)
        {
            return currentHours;
        }

        return currentBillingHours;
    }

    /// <summary>
    /// Clears unchanged billing/costing rates on a Timesheet row when the Timesheet's employee
    /// changed since the last save so the new employee's rates are re-fetched per ERPNext PR #70526
    /// (<c>Timesheet.clear_unchanged_rates</c>).
    /// </summary>
    public static (decimal BillingRate, decimal CostingRate) ClearUnchangedRatesOnEmployeeChange(
        Guid? savedEmployeeId,
        Guid currentEmployeeId,
        decimal currentBillingRate,
        decimal currentCostingRate,
        decimal savedBillingRate,
        decimal savedCostingRate)
    {
        if (!savedEmployeeId.HasValue || savedEmployeeId.Value == currentEmployeeId)
        {
            return (currentBillingRate, currentCostingRate);
        }

        var billingRate = currentBillingRate == savedBillingRate ? 0m : currentBillingRate;
        var costingRate = currentCostingRate == savedCostingRate ? 0m : currentCostingRate;
        return (billingRate, costingRate);
    }

    /// <summary>
    /// Back-calculates a missing <c>FromTime</c> as <c>ToTime - Hours</c> on save when <c>ToTime</c>
    /// and positive <c>Hours</c> are provided (ERPNext PR #70031 / <c>timesheet.py: set_missing_from_time</c>).
    /// </summary>
    public static DateTime? ResolveMissingFromTime(DateTime? fromTime, DateTime? toTime, decimal hours)
    {
        if (fromTime.HasValue)
        {
            return fromTime;
        }

        if (toTime.HasValue && hours > 0m)
        {
            return toTime.Value.AddHours(-(double)hours);
        }

        return null;
    }

    /// <summary>
    /// Validates mandatory time-log timestamps (ERPNext PR #70031 / <c>timesheet.py: validate_mandatory_fields</c>):
    /// on submit (<paramref name="requireFromTime"/> == <c>true</c>), <c>FromTime</c> is mandatory;
    /// on later saves of legacy rows, either <c>FromTime</c> or <c>ToTime</c> suffices.
    /// </summary>
    public static void ValidateTimeLogMandatoryFields(
        int rowIndex,
        DateTime? fromTime,
        DateTime? toTime,
        bool requireFromTime = false)
    {
        if (!fromTime.HasValue && (requireFromTime || !toTime.HasValue))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("rowIndex", rowIndex)
                .WithData("detail", $"Row {rowIndex}: From Time and To Time is mandatory.");
        }
    }

    private void RecalculateTotals()
    {
        TotalHours = _details.Sum(d => d.Hours);
        TotalBillableHours = _details.Sum(d => d.BillingHours);
        TotalBillingAmount = _details.Sum(d => d.BillingAmount);
        TotalCostingAmount = _details.Sum(d => d.CostingAmount);

        var billed = _details.Where(d => d.SalesInvoiceId.HasValue).ToList();
        TotalBilledHours = billed.Sum(d => d.BillingHours);
        TotalBilledAmount = billed.Sum(d => d.BillingAmount);

        // Per ERPNext calculate_percentage_billed: by amount, else by hours
        PerBilled = 0m;
        if (TotalBilledAmount > 0m && TotalBillingAmount > 0m)
            PerBilled = Math.Round(TotalBilledAmount * 100m / TotalBillingAmount, 2);
        else if (TotalBilledHours > 0m && TotalBillableHours > 0m)
            PerBilled = Math.Round(TotalBilledHours * 100m / TotalBillableHours, 2);
    }
}

/// <summary>Individual time log row in a timesheet.</summary>
public class TimesheetDetail : Entity<Guid>
{
    public Guid TimesheetId { get; set; }

    /// <summary>Activity type (e.g., "Development", "Consulting", "Design").</summary>
    public string ActivityType { get; set; } = null!;

    public DateTime FromTime { get; set; }
    public DateTime ToTime { get; set; }
    public decimal Hours { get; set; }

    /// <summary>Project this time was spent on.</summary>
    public Guid? ProjectId { get; set; }

    /// <summary>Specific task within the project.</summary>
    public Guid? TaskId { get; set; }

    /// <summary>This log finished its task; submitting the timesheet completes the task.</summary>
    public bool IsCompleted { get; set; }

    public bool IsBillable { get; set; }

    private decimal _billingHours;

    /// <summary>
    /// Hours charged to the customer, which may differ from <see cref="Hours"/> worked
    /// (per ERPNext commit b04a07fda0). Falls back to <see cref="Hours"/> when not set, 0 when not billable.
    /// </summary>
    public decimal BillingHours
    {
        get => !IsBillable ? 0m : _billingHours > 0m ? _billingHours : Hours;
        set => _billingHours = value;
    }

    /// <summary>Billing rate per hour.</summary>
    public decimal BillingRate { get; set; }

    /// <summary>BillingRate × BillingHours (for billable entries).</summary>
    public decimal BillingAmount => Math.Round(BillingRate * BillingHours, 2, MidpointRounding.AwayFromZero);

    /// <summary>Costing rate per hour (internal cost).</summary>
    public decimal CostingRate { get; set; }

    /// <summary>CostingRate × Hours.</summary>
    public decimal CostingAmount => Math.Round(CostingRate * Hours, 2, MidpointRounding.AwayFromZero);

    /// <summary>Linked Sales Invoice (set when timesheet is billed).</summary>
    public Guid? SalesInvoiceId { get; set; }

    public string? Description { get; set; }

    protected TimesheetDetail() { }

    public TimesheetDetail(Guid id, Guid timesheetId, string activityType, DateTime fromTime, DateTime toTime, decimal hours)
        : base(id)
    {
        TimesheetId = timesheetId;
        ActivityType = activityType;
        FromTime = fromTime;
        ToTime = toTime;
        Hours = hours;
    }

    internal bool HasSameBillingValuesAs(TimesheetDetail other) =>
        ActivityType == other.ActivityType
        && FromTime == other.FromTime
        && ToTime == other.ToTime
        && Hours == other.Hours
        && ProjectId == other.ProjectId
        && TaskId == other.TaskId
        && IsBillable == other.IsBillable
        && BillingHours == other.BillingHours
        && BillingRate == other.BillingRate
        && CostingRate == other.CostingRate;

    internal void CopyValuesFrom(TimesheetDetail other)
    {
        ActivityType = other.ActivityType;
        FromTime = other.FromTime;
        ToTime = other.ToTime;
        Hours = other.Hours;
        ProjectId = other.ProjectId;
        TaskId = other.TaskId;
        IsBillable = other.IsBillable;
        BillingHours = other.BillingHours;
        BillingRate = other.BillingRate;
        CostingRate = other.CostingRate;
        Description = other.Description;
        IsCompleted = other.IsCompleted;
    }
}
