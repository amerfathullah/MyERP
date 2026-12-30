using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.HumanResources.Entities;
using MyERP.Inventory.Entities;
using MyERP.Maintenance.Entities;
using MyERP.Sales.Entities;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Identity;

namespace MyERP.Maintenance.BackgroundJobs;

/// <summary>
/// Emails each sales person the maintenance visits assigned to them that are due within 7 days.
/// Per ERPNext maintenance_schedule.py on_submit(): the visit belongs to the sales person's employee
/// login, or to the owner of the schedule when that sales person has no email.
/// </summary>
public class MaintenanceScheduleReminderJob : AsyncBackgroundJob<MaintenanceScheduleReminderJobArgs>, ITransientDependency
{
    private readonly IRepository<MaintenanceSchedule, Guid> _scheduleRepository;
    private readonly IRepository<IdentityUser, Guid> _userRepository;
    private readonly IRepository<SalesPerson, Guid> _salesPersonRepository;
    private readonly IRepository<Employee, Guid> _employeeRepository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IEmailSender _emailSender;
    private readonly ILogger<MaintenanceScheduleReminderJob> _logger;

    public MaintenanceScheduleReminderJob(
        IRepository<MaintenanceSchedule, Guid> scheduleRepository,
        IRepository<IdentityUser, Guid> userRepository,
        IRepository<SalesPerson, Guid> salesPersonRepository,
        IRepository<Employee, Guid> employeeRepository,
        IRepository<Customer, Guid> customerRepository,
        IRepository<Item, Guid> itemRepository,
        IEmailSender emailSender,
        ILogger<MaintenanceScheduleReminderJob> logger)
    {
        _scheduleRepository = scheduleRepository;
        _userRepository = userRepository;
        _salesPersonRepository = salesPersonRepository;
        _employeeRepository = employeeRepository;
        _customerRepository = customerRepository;
        _itemRepository = itemRepository;
        _emailSender = emailSender;
        _logger = logger;
    }

    public override async Task ExecuteAsync(MaintenanceScheduleReminderJobArgs args)
    {
        var asOfDate = (args.AsOfDate ?? MalaysiaTime.Now).Date;
        var windowEnd = asOfDate.AddDays(8); // exclusive: a visit at any time on the seventh day counts

        var query = await _scheduleRepository.WithDetailsAsync(s => s.Details);
        var dueVisits = query
            .Where(s => s.CompanyId == args.CompanyId
                && s.Status == MaintenanceScheduleStatus.Submitted
                && s.Details.Any(d => !d.IsCompleted && d.ScheduledDate < windowEnd))
            .ToList()
            .SelectMany(s => s.Details
                .Where(d => !d.IsCompleted && d.ScheduledDate < windowEnd)
                .Select(d => new DueVisit(s, d)))
            .OrderBy(v => v.Detail.ScheduledDate)
            .ToList();

        if (dueVisits.Count == 0)
            return;

        var customerNames = await MaintenanceParityHelper.LoadLookupAsync(_customerRepository,
            dueVisits.Select(v => v.Schedule.CustomerId),
            c => new MaintenanceParityHelper.LookupRow<string> { Id = c.Id, Value = c.Name });
        var itemNames = await MaintenanceParityHelper.LoadLookupAsync(_itemRepository,
            dueVisits.Select(v => v.Detail.ItemId),
            i => new MaintenanceParityHelper.LookupRow<string> { Id = i.Id, Value = i.ItemName });

        var emailsBySalesPerson = await GetSalesPersonEmailsAsync(dueVisits.Select(v => v.Detail.SalesPersonId));
        var emailsByOwner = await GetUserEmailsAsync(dueVisits.Select(v => v.Schedule.CreatorId));

        var sent = 0;
        foreach (var group in dueVisits.GroupBy(
            v => emailsBySalesPerson.GetValueOrDefault(v.Detail.SalesPersonId ?? Guid.Empty)
                ?? emailsByOwner.GetValueOrDefault(v.Schedule.CreatorId ?? Guid.Empty),
            StringComparer.OrdinalIgnoreCase))
        {
            if (group.Key == null)
            {
                _logger.LogWarning("MaintenanceScheduleReminderJob: {Count} due visit(s) in company {CompanyId} have no sales person or owner with an email",
                    group.Count(), args.CompanyId);
                continue;
            }

            var rows = string.Join("", group.Select(v =>
                $"<tr><td>{v.Detail.ScheduledDate:yyyy-MM-dd}{(v.Detail.ScheduledDate.Date < asOfDate ? " (overdue)" : "")}</td>"
                + $"<td>{WebUtility.HtmlEncode(customerNames.GetValueOrDefault(v.Schedule.CustomerId ?? Guid.Empty) ?? "-")}</td>"
                + $"<td>{WebUtility.HtmlEncode(itemNames.GetValueOrDefault(v.Detail.ItemId ?? Guid.Empty) ?? "-")}</td>"
                + $"<td>{MaintenanceScheduleAppService.GetScheduleNumber(v.Schedule.Id)}</td></tr>"));
            var body = $@"<h3>Upcoming Maintenance Visits</h3>
<p>Due visits: {group.Count()}</p>
<table border=""1"" cellpadding=""4"" cellspacing=""0"">
<tr><th>Scheduled Date</th><th>Customer</th><th>Item</th><th>Schedule</th></tr>
{rows}
</table>";

            try
            {
                await _emailSender.SendAsync(group.Key, $"[MAINTENANCE REMINDER] {group.Count()} maintenance visit(s) due", body, isBodyHtml: true);
                sent++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MaintenanceScheduleReminderJob: Failed to send a maintenance reminder for company {CompanyId}", args.CompanyId);
            }
        }

        _logger.LogInformation("MaintenanceScheduleReminderJob: Sent {Sent} reminder(s) for {Count} due visit(s) in company {CompanyId}",
            sent, dueVisits.Count, args.CompanyId);
    }

    /// <summary>Sales Person → Employee → login email, falling back to the employee's own email.</summary>
    private async Task<Dictionary<Guid, string>> GetSalesPersonEmailsAsync(IEnumerable<Guid?> salesPersonIds)
    {
        var employeeIds = await MaintenanceParityHelper.LoadLookupAsync(_salesPersonRepository, salesPersonIds,
            p => new MaintenanceParityHelper.LookupRow<Guid?> { Id = p.Id, Value = p.EmployeeId });
        var employees = await MaintenanceParityHelper.LoadLookupAsync(_employeeRepository, employeeIds.Values,
            e => new MaintenanceParityHelper.LookupRow<EmployeeContact> { Id = e.Id, Value = new EmployeeContact { UserId = e.UserId, Email = e.Email } });
        var userEmails = await GetUserEmailsAsync(employees.Values.Select(e => e.UserId));

        var result = new Dictionary<Guid, string>();
        foreach (var (salesPersonId, employeeId) in employeeIds)
        {
            if (!employeeId.HasValue || !employees.TryGetValue(employeeId.Value, out var employee))
                continue;

            var email = userEmails.GetValueOrDefault(employee.UserId ?? Guid.Empty) ?? employee.Email;
            if (!string.IsNullOrWhiteSpace(email))
                result[salesPersonId] = email;
        }

        return result;
    }

    private async Task<Dictionary<Guid, string>> GetUserEmailsAsync(IEnumerable<Guid?> userIds)
    {
        var ids = userIds.Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, string>();

        var query = await _userRepository.GetQueryableAsync();
        return query.Where(u => ids.Contains(u.Id) && u.IsActive && u.Email != null && u.Email != "")
            .Select(u => new { u.Id, u.Email }).ToList()
            .ToDictionary(u => u.Id, u => u.Email);
    }

    private sealed record DueVisit(MaintenanceSchedule Schedule, MaintenanceScheduleDetail Detail);

    private sealed class EmployeeContact
    {
        public Guid? UserId { get; init; }
        public string? Email { get; init; }
    }
}

public class MaintenanceScheduleReminderJobArgs
{
    public Guid CompanyId { get; set; }
    public Guid? TenantId { get; set; }
    public DateTime? AsOfDate { get; set; }
}
