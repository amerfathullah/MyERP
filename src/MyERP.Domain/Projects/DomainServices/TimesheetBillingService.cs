using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Projects.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Projects.DomainServices;

/// <summary>A submitted, billable time log that is not on a submitted Sales Invoice yet.</summary>
public record UnbilledTimeLog(Timesheet Timesheet, TimesheetDetail Detail);

/// <summary>
/// Billing of employee time logs through Sales Invoices, and the project and task figures fed by them.
/// Source: erpnext/accounts/doctype/sales_invoice/services/timesheet_billing.py,
/// erpnext/projects/doctype/timesheet/timesheet.py, project.py update_costing, task.py update_time_and_costing.
/// </summary>
public class TimesheetBillingService : DomainService
{
    private static readonly TimesheetStatus[] SubmittedStatuses =
        { TimesheetStatus.Submitted, TimesheetStatus.PartiallyBilled, TimesheetStatus.Billed };

    private static readonly DocumentStatus[] UnsubmittedInvoiceStatuses =
        { DocumentStatus.Draft, DocumentStatus.Cancelled, DocumentStatus.Rejected };

    private readonly IRepository<Timesheet, Guid> _timesheetRepository;
    private readonly IRepository<SalesInvoiceTimesheet, Guid> _invoiceTimesheetRepository;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IRepository<Project, Guid> _projectRepository;
    private readonly IRepository<ProjectTask, Guid> _taskRepository;
    private readonly TaskDependencyValidationService _dependencyValidation;

    public TimesheetBillingService(
        IRepository<Timesheet, Guid> timesheetRepository,
        IRepository<SalesInvoiceTimesheet, Guid> invoiceTimesheetRepository,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IRepository<Project, Guid> projectRepository,
        IRepository<ProjectTask, Guid> taskRepository,
        TaskDependencyValidationService dependencyValidation)
    {
        _timesheetRepository = timesheetRepository;
        _invoiceTimesheetRepository = invoiceTimesheetRepository;
        _invoiceRepository = invoiceRepository;
        _projectRepository = projectRepository;
        _taskRepository = taskRepository;
        _dependencyValidation = dependencyValidation;
    }

    /// <summary>
    /// Unbilled billable time logs, oldest first. With a customer, leaves out timesheets of other customers
    /// (ERPNext PR #69655) and projects of other customers; time on a project without customer is only
    /// offered when that project or timesheet was asked for, or the timesheet names the customer (PR #58745).
    /// </summary>
    public async Task<List<UnbilledTimeLog>> GetUnbilledLogsAsync(
        Guid companyId,
        Guid? customerId = null,
        Guid? projectId = null,
        Guid? timesheetId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null)
    {
        var query = await _timesheetRepository.WithDetailsAsync(t => t.Details);
        var timesheets = query
            .Where(t => t.CompanyId == companyId
                && SubmittedStatuses.Contains(t.Status)
                && (!timesheetId.HasValue || t.Id == timesheetId.Value)
                && t.Details.Any(d => d.IsBillable && d.SalesInvoiceId == null))
            .ToList();

        var logs = timesheets
            .Where(t => !customerId.HasValue || Timesheet.IsBillableForCustomer(t.CustomerId, customerId.Value))
            .SelectMany(t => t.Details
                .Where(d => d.IsBillable && d.SalesInvoiceId == null && d.BillingAmount > 0m
                    && (!projectId.HasValue || d.ProjectId == projectId.Value)
                    && (!fromDate.HasValue || d.FromTime >= fromDate.Value.Date)
                    && (!toDate.HasValue || d.FromTime < toDate.Value.Date.AddDays(1)))
                .Select(d => new UnbilledTimeLog(t, d)))
            .ToList();

        if (customerId.HasValue && logs.Any(l => l.Detail.ProjectId.HasValue))
        {
            var projectIds = logs.Where(l => l.Detail.ProjectId.HasValue)
                .Select(l => l.Detail.ProjectId!.Value).Distinct().ToList();
            var projectCustomers = (await _projectRepository.GetQueryableAsync())
                .Where(p => projectIds.Contains(p.Id))
                .Select(p => new { p.Id, p.CustomerId })
                .ToDictionary(p => p.Id, p => p.CustomerId);

            logs = logs.Where(l =>
            {
                if (!l.Detail.ProjectId.HasValue) return true;
                var projectCustomer = projectCustomers.GetValueOrDefault(l.Detail.ProjectId.Value);
                if (projectCustomer.HasValue) return projectCustomer.Value == customerId.Value;
                return projectId.HasValue || timesheetId.HasValue || l.Timesheet.CustomerId == customerId.Value;
            }).ToList();
        }

        return logs.OrderBy(l => l.Detail.FromTime).ToList();
    }

    /// <summary>
    /// Checks, before a Sales Invoice is submitted, that its time logs can still be billed to its customer.
    /// Per ERPNext validate_time_sheets_are_submitted.
    /// </summary>
    public async Task ValidateInvoiceAsync(SalesInvoice invoice)
    {
        if (invoice.IsReturn) return;

        var (rows, timesheets) = await LoadRowsAsync(invoice.Id);
        foreach (var row in rows)
        {
            var timesheet = timesheets.GetValueOrDefault(row.TimesheetId);
            var detail = timesheet?.Details.FirstOrDefault(d => d.Id == row.TimesheetDetailId);
            if (timesheet == null || detail == null || !timesheet.IsSubmitted || !detail.IsBillable)
            {
                throw new BusinessException(MyERPDomainErrorCodes.TimeLogNotBillable)
                    .WithData("activityType", row.ActivityType)
                    .WithData("employee", timesheet?.EmployeeName ?? string.Empty);
            }

            if (detail.SalesInvoiceId.HasValue && detail.SalesInvoiceId.Value != invoice.Id)
            {
                throw new BusinessException(MyERPDomainErrorCodes.TimeLogAlreadyBilled)
                    .WithData("activityType", detail.ActivityType)
                    .WithData("date", detail.FromTime.ToString("yyyy-MM-dd"));
            }

            if (!Timesheet.IsBillableForCustomer(timesheet.CustomerId, invoice.CustomerId))
            {
                throw new BusinessException(MyERPDomainErrorCodes.TimesheetCustomerMismatch)
                    .WithData("employee", timesheet.EmployeeName ?? string.Empty)
                    .WithData("date", detail.FromTime.ToString("yyyy-MM-dd"));
            }
        }
    }

    /// <summary>
    /// Applies a submitted or cancelled Sales Invoice to its time logs and to project billing totals.
    /// Call after the invoice's new status is saved.
    /// </summary>
    public async Task ApplyInvoiceAsync(SalesInvoice invoice)
    {
        var billedInvoice = invoice.IsReturn
            ? invoice.ReturnAgainstId.HasValue ? await _invoiceRepository.FindAsync(invoice.ReturnAgainstId.Value) : null
            : invoice;

        var projectIds = new HashSet<Guid>();
        if (invoice.ProjectId.HasValue) projectIds.Add(invoice.ProjectId.Value);

        if (billedInvoice != null)
        {
            var (rows, timesheets) = await LoadRowsAsync(billedInvoice.Id);
            var isBilled = rows.Count > 0 && await IsBillingAsync(billedInvoice);
            foreach (var group in rows.GroupBy(r => r.TimesheetId))
            {
                if (!timesheets.TryGetValue(group.Key, out var timesheet)) continue;
                if (isBilled)
                {
                    foreach (var row in group) timesheet.MarkBilled(row.TimesheetDetailId, billedInvoice.Id);
                }
                else
                {
                    timesheet.ReleaseBilling(billedInvoice.Id);
                }
                await _timesheetRepository.UpdateAsync(timesheet, autoSave: true);

                var rowDetailIds = group.Select(r => r.TimesheetDetailId).ToHashSet();
                projectIds.UnionWith(timesheet.Details
                    .Where(d => rowDetailIds.Contains(d.Id) && d.ProjectId.HasValue)
                    .Select(d => d.ProjectId!.Value));
            }
        }

        foreach (var projectId in projectIds)
        {
            var project = await _projectRepository.FindAsync(projectId);
            if (project == null) continue;
            project.TotalBilledAmount = await GetProjectBilledAmountAsync(project);
            await _projectRepository.UpdateAsync(project, autoSave: true);
        }
    }

    /// <summary>Copies the time logs of a cancelled invoice to its amendment. Submit rejects any billed elsewhere since.</summary>
    public async Task CopyRowsAsync(Guid fromInvoiceId, Guid toInvoiceId)
    {
        var rows = await _invoiceTimesheetRepository.GetListAsync(r => r.SalesInvoiceId == fromInvoiceId);
        if (rows.Count == 0) return;

        await _invoiceTimesheetRepository.InsertManyAsync(rows.Select(r => new SalesInvoiceTimesheet(
            GuidGenerator.Create(), toInvoiceId, r.TimesheetId, r.TimesheetDetailId,
            r.ActivityType, r.Description, r.BillingHours, r.BillingAmount)), autoSave: true);
    }

    /// <summary>
    /// Recalculates logged time, cost and billable value of tasks and projects from their submitted time logs,
    /// in company currency. Recalculating instead of adding keeps the figures right after edits and cancels.
    /// </summary>
    public async Task UpdateTasksAndProjectsAsync(IEnumerable<Guid> taskIds, IEnumerable<Guid> projectIds)
    {
        var taskIdSet = taskIds.ToHashSet();
        var projectIdSet = projectIds.ToHashSet();
        if (taskIdSet.Count == 0 && projectIdSet.Count == 0) return;

        var query = await _timesheetRepository.WithDetailsAsync(t => t.Details);
        var logs = query
            .Where(t => SubmittedStatuses.Contains(t.Status)
                && t.Details.Any(d => (d.TaskId.HasValue && taskIdSet.Contains(d.TaskId.Value))
                    || (d.ProjectId.HasValue && projectIdSet.Contains(d.ProjectId.Value))))
            .ToList()
            .SelectMany(t => t.Details.Select(d => (Timesheet: t, Detail: d)))
            .ToList();

        foreach (var taskId in taskIdSet)
        {
            var task = await _taskRepository.FindAsync(taskId);
            if (task == null) continue;
            var taskLogs = logs.Where(l => l.Detail.TaskId == taskId).Select(l => l.Detail).ToList();
            if (taskLogs.Any(l => l.IsCompleted)
                && task.Status is not (ProjectTaskStatus.Completed or ProjectTaskStatus.Cancelled))
            {
                await _dependencyValidation.ValidateDependenciesCompletedAsync(taskId);
            }
            task.ApplyTimeLogs(taskLogs);
            await _taskRepository.UpdateAsync(task, autoSave: true);
        }

        foreach (var projectId in projectIdSet)
        {
            var project = await _projectRepository.FindAsync(projectId);
            if (project == null) continue;

            var projectLogs = logs.Where(l => l.Detail.ProjectId == projectId).ToList();
            project.TotalCostingAmount = projectLogs.Sum(l => l.Timesheet.ToCompanyCurrency(l.Detail.CostingAmount));
            project.TotalBillingAmount = projectLogs.Sum(l => l.Timesheet.ToCompanyCurrency(l.Detail.BillingAmount));
            project.ActualStartDate = projectLogs.Count > 0 ? projectLogs.Min(l => l.Detail.FromTime) : null;
            if (project.Status != ProjectStatus.Completed)
            {
                project.ActualEndDate = projectLogs.Count > 0 ? projectLogs.Max(l => l.Detail.ToTime) : null;
            }

            // A task finished through a time log moves project progress, same as completing it by hand
            var tasks = await _taskRepository.GetListAsync(t => t.ProjectId == projectId);
            if (tasks.Count > 0) project.UpdateProgress(tasks);
            await _projectRepository.UpdateAsync(project, autoSave: true);
        }
    }

    /// <summary>
    /// An invoice bills its time logs while it is submitted and not fully credited. ERPNext releases the time
    /// logs listed on a return; MyERP returns have no time log table, so only a full credit releases them.
    /// </summary>
    private async Task<bool> IsBillingAsync(SalesInvoice invoice)
    {
        if (UnsubmittedInvoiceStatuses.Contains(invoice.Status)) return false;

        var returns = await _invoiceRepository.GetListAsync(i => i.IsReturn && i.ReturnAgainstId == invoice.Id
            && !UnsubmittedInvoiceStatuses.Contains(i.Status));
        return returns.Count == 0 || returns.Sum(r => Math.Abs(r.NetTotal)) < Math.Abs(invoice.NetTotal) - 0.005m;
    }

    /// <summary>
    /// Net amount invoiced for a project in company currency, less credit notes. An invoice without its own
    /// project (time logs of several projects) is shared out by the billing amount of each project's logs.
    /// </summary>
    private async Task<decimal> GetProjectBilledAmountAsync(Project project)
    {
        var direct = await _invoiceRepository.GetListAsync(i => i.ProjectId == project.Id
            && !UnsubmittedInvoiceStatuses.Contains(i.Status));
        var total = direct.Sum(BaseNet);

        var timesheets = (await _timesheetRepository.WithDetailsAsync(t => t.Details))
            .Where(t => t.Details.Any(d => d.ProjectId == project.Id && d.SalesInvoiceId != null))
            .ToList();
        var projectDetailIds = timesheets.SelectMany(t => t.Details)
            .Where(d => d.ProjectId == project.Id).Select(d => d.Id).ToHashSet();
        var linkedInvoiceIds = timesheets.SelectMany(t => t.Details)
            .Where(d => d.ProjectId == project.Id && d.SalesInvoiceId.HasValue)
            .Select(d => d.SalesInvoiceId!.Value).Distinct().ToList();
        if (linkedInvoiceIds.Count == 0) return Math.Round(total, 2);

        var shared = await _invoiceRepository.GetListAsync(i => i.ProjectId == null
            && !UnsubmittedInvoiceStatuses.Contains(i.Status)
            && (linkedInvoiceIds.Contains(i.Id)
                || (i.IsReturn && i.ReturnAgainstId.HasValue && linkedInvoiceIds.Contains(i.ReturnAgainstId.Value))));
        foreach (var invoiceGroup in shared.GroupBy(i => i.IsReturn ? i.ReturnAgainstId!.Value : i.Id))
        {
            var rows = await _invoiceTimesheetRepository.GetListAsync(r => r.SalesInvoiceId == invoiceGroup.Key);
            var all = rows.Sum(r => r.BillingAmount);
            if (all == 0m) continue;
            var share = rows.Where(r => projectDetailIds.Contains(r.TimesheetDetailId)).Sum(r => r.BillingAmount) / all;
            total += invoiceGroup.Sum(BaseNet) * share;
        }

        return Math.Round(total, 2);
    }

    private static decimal BaseNet(SalesInvoice invoice) => invoice.BaseNetTotal != 0m
        ? invoice.BaseNetTotal
        : invoice.NetTotal * (invoice.ExchangeRate > 0m ? invoice.ExchangeRate : 1m);

    private async Task<(List<SalesInvoiceTimesheet> Rows, Dictionary<Guid, Timesheet> Timesheets)> LoadRowsAsync(Guid invoiceId)
    {
        var rows = await _invoiceTimesheetRepository.GetListAsync(r => r.SalesInvoiceId == invoiceId);
        if (rows.Count == 0) return (rows, new Dictionary<Guid, Timesheet>());

        var ids = rows.Select(r => r.TimesheetId).Distinct().ToList();
        var timesheets = await _timesheetRepository.GetListAsync(t => ids.Contains(t.Id), includeDetails: true);
        return (rows, timesheets.ToDictionary(t => t.Id));
    }
}
