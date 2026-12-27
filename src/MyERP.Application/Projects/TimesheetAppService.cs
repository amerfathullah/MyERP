using System;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.DomainServices;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using MyERP.Projects.Entities;
using MyERP.Sales.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Projects;

[Authorize(MyERPPermissions.Projects.Default)]
public class TimesheetAppService : ApplicationService, ITimesheetAppService
{
    private readonly IRepository<Timesheet, Guid> _repository;
    private readonly IRepository<SalesInvoice, Guid> _invoiceRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public TimesheetAppService(
        IRepository<Timesheet, Guid> repository,
        IRepository<SalesInvoice, Guid> invoiceRepository,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _invoiceRepository = invoiceRepository;
        _numberGenerator = numberGenerator;
    }

    /// <summary>
    /// Per ERPNext timesheet.py validate_overlap_for/get_overlap_for: a time log cannot overlap
    /// with another time log for the same employee on a *different*, non-cancelled Timesheet. The
    /// entity's own doc-comment claims "supports overlap validation," but only the within-document
    /// check (gotcha #2801) was ever implemented — an employee could log the same hours on two
    /// separate timesheets, double-counting both billable revenue and the Project cost/billing
    /// rollup this session already wired up (round-96).
    /// </summary>
    private static void NormalizeMissingFromTimes(IEnumerable<CreateTimesheetDetailDto> details)
    {
        foreach (var d in details)
        {
            if (d.FromTime == default && d.ToTime != default && d.Hours > 0m)
            {
                d.FromTime = d.ToTime.AddHours(-(double)d.Hours);
            }
        }
    }

    private async Task ValidateCrossDocumentOverlapAsync(
        Guid employeeId, IEnumerable<(DateTime FromTime, DateTime ToTime, string ActivityType)> newDetails, Guid? excludeTimesheetId)
    {
        var query = await _repository.WithDetailsAsync();
        var otherTimesheets = query
            .Where(t => t.EmployeeId == employeeId && t.Status != TimesheetStatus.Cancelled && t.Id != excludeTimesheetId)
            .ToList();

        if (otherTimesheets.Count == 0) return;

        foreach (var newDetail in newDetails)
        {
            foreach (var other in otherTimesheets)
            {
                foreach (var existing in other.Details)
                {
                    if (newDetail.FromTime < existing.ToTime && newDetail.ToTime > existing.FromTime)
                    {
                        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.TimesheetOverlappingTimeLog)
                            .WithData("reason",
                                $"{newDetail.ActivityType} ({newDetail.FromTime:HH:mm}-{newDetail.ToTime:HH:mm}) overlaps with " +
                                $"{existing.ActivityType} ({existing.FromTime:HH:mm}-{existing.ToTime:HH:mm}) on another Timesheet for this employee.");
                    }
                }
            }
        }
    }

    public async Task<TimesheetDto> GetAsync(Guid id)
    {
        var ts = await _repository.GetAsync(id, includeDetails: true);
        return ObjectMapper.Map<Timesheet, TimesheetDto>(ts);
    }

    public async Task<PagedResultDto<TimesheetDto>> GetListAsync(GetTimesheetListDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(t => t.CompanyId == input.CompanyId.Value);
        if (input.EmployeeId.HasValue)
            query = query.Where(t => t.EmployeeId == input.EmployeeId.Value);
        if (input.Status.HasValue)
            query = query.Where(t => t.Status == input.Status.Value);
        if (input.FromDate.HasValue)
            query = query.Where(t => t.StartDate >= input.FromDate.Value.Date);
        if (input.ToDate.HasValue)
            query = query.Where(t => t.StartDate < input.ToDate.Value.Date.AddDays(1));
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(t => t.EmployeeName != null && t.EmployeeName.Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderByDescending(t => t.StartDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<TimesheetDto>(totalCount, items.Select(x => ObjectMapper.Map<Timesheet, TimesheetDto>(x)).ToList());
    }

    [Authorize(MyERPPermissions.Projects.Create)]
    public async Task<TimesheetDto> CreateAsync(CreateTimesheetDto input)
    {
        if (input.EndDate < input.StartDate)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        if (input.Details == null || input.Details.Count == 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        await ValidateTimesheetCompanyBoundariesAsync(input);

        // Per ERPNext PR #70031: derive missing FromTime from ToTime - Hours before date/overlap checks
        NormalizeMissingFromTimes(input.Details);

        if (input.Details.Any(d => d.ToTime < d.FromTime))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        if (input.Details.Any(d => d.Hours <= 0))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "Hours");
        }

        // Validate internal time log overlap (gotcha #2801)
        for (int i = 0; i < input.Details.Count; i++)
        {
            for (int j = i + 1; j < input.Details.Count; j++)
            {
                var d1 = input.Details[i];
                var d2 = input.Details[j];
                if (d1.FromTime < d2.ToTime && d1.ToTime > d2.FromTime)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.TimesheetOverlappingTimeLog)
                        .WithData("reason", $"Overlapping time logs between {d1.ActivityType} ({d1.FromTime:HH:mm}-{d1.ToTime:HH:mm}) and {d2.ActivityType} ({d2.FromTime:HH:mm}-{d2.ToTime:HH:mm})");
                }
            }
        }

        // Validate against time logs on the employee's OTHER timesheets (per ERPNext validate_overlap_for)
        await ValidateCrossDocumentOverlapAsync(
            input.EmployeeId,
            input.Details.Select(d => (d.FromTime, d.ToTime, d.ActivityType)),
            excludeTimesheetId: null);

        // Validate that logged tasks are not group tasks (PR #50319 / commit 5bac896329)
        var taskIds = input.Details.Where(d => d.TaskId.HasValue).Select(d => d.TaskId!.Value).Distinct().ToList();
        if (taskIds.Count > 0)
        {
            var taskRepo = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Domain.Repositories.IRepository<MyERP.Projects.Entities.ProjectTask, Guid>>();
            var tasks = await taskRepo.GetListAsync(t => taskIds.Contains(t.Id));
            var groupTask = tasks.FirstOrDefault(t => t.IsGroup);
            if (groupTask != null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot log timesheet against Group Task '{groupTask.Subject}'.");
            }
        }

        var employeeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Employee, Guid>>();
        var employee = await employeeRepo.FindAsync(input.EmployeeId);
        if (employee != null && employee.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("employeeCompany", employee.CompanyId)
                .WithData("timesheetCompany", input.CompanyId);
        }

        var projectIds = input.Details.Where(d => d.ProjectId.HasValue).Select(d => d.ProjectId!.Value).Distinct().ToList();
        if (projectIds.Count > 0)
        {
            var projectRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
            var projects = await projectRepo.GetListAsync(p => projectIds.Contains(p.Id));
            var mismatch = projects.FirstOrDefault(p => p.CompanyId != input.CompanyId);
            if (mismatch != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("projectCompany", mismatch.CompanyId)
                    .WithData("timesheetCompany", input.CompanyId);
            }
        }

        var ts = new Timesheet(GuidGenerator.Create(), input.CompanyId, input.EmployeeId,
            input.StartDate, input.EndDate, CurrentTenant.Id)
        { EmployeeName = input.EmployeeName, Title = input.Title, Note = input.Note };

        foreach (var d in input.Details)
        {
            // Auto-resolve billing/costing rates if not explicitly provided
            // Per ERPNext: Employee-specific rate → Activity Type global rate → zero
            var billingRate = d.BillingRate;
            var costingRate = d.CostingRate;

            if ((billingRate == 0 || costingRate == 0) && !string.IsNullOrWhiteSpace(d.ActivityType))
            {
                try
                {
                    var activityCostSvc = LazyServiceProvider.LazyGetRequiredService<MyERP.Projects.DomainServices.ActivityCostResolutionService>();
                    var activityTypeRepo = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Domain.Repositories.IRepository<MyERP.Projects.Entities.ActivityType, Guid>>();

                    // Resolve ActivityType Guid from name
                    var atQuery = await activityTypeRepo.GetQueryableAsync();
                    var activityType = atQuery.FirstOrDefault(at => at.Name == d.ActivityType && at.IsEnabled);

                    if (activityType != null)
                    {
                        var (resolvedBilling, resolvedCosting) = await activityCostSvc.ResolveRatesAsync(
                            input.EmployeeId, activityType.Id);
                        if (billingRate == 0 && resolvedBilling > 0) billingRate = resolvedBilling;
                        if (costingRate == 0 && resolvedCosting > 0) costingRate = resolvedCosting;
                    }
                }
                catch (Exception ex) { Logger.LogWarning(ex, "Activity rate resolution failed for {Activity}", d.ActivityType); }
            }

            var detail = new TimesheetDetail(GuidGenerator.Create(), ts.Id,
                d.ActivityType, d.FromTime, d.ToTime, d.Hours)
            {
                ProjectId = d.ProjectId,
                TaskId = d.TaskId,
                IsBillable = d.IsBillable,
                BillingRate = billingRate,
                CostingRate = costingRate,
                Description = d.Description,
            };
            ts.AddDetail(detail);
        }

        await _repository.InsertAsync(ts);
        return ObjectMapper.Map<Timesheet, TimesheetDto>(ts);
    }

    [Authorize(MyERPPermissions.Projects.Edit)]
    public async Task<TimesheetDto> UpdateAsync(Guid id, CreateTimesheetDto input)
    {
        var ts = await _repository.GetAsync(id, includeDetails: true);
        if (ts.Status == TimesheetStatus.Cancelled)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        }

        if (input.EndDate < input.StartDate)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        if (input.Details == null || input.Details.Count == 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        await ValidateTimesheetCompanyBoundariesAsync(input);

        // Per ERPNext PR #70031: derive missing FromTime from ToTime - Hours before date/overlap checks
        NormalizeMissingFromTimes(input.Details);

        if (input.Details.Any(d => d.ToTime < d.FromTime))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        if (input.Details.Any(d => d.Hours <= 0))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "Hours");
        }

        // Validate internal time log overlap (gotcha #2801, PR #51455 / commit f622996c48)
        for (int i = 0; i < input.Details.Count; i++)
        {
            for (int j = i + 1; j < input.Details.Count; j++)
            {
                var d1 = input.Details[i];
                var d2 = input.Details[j];
                if (d1.FromTime < d2.ToTime && d1.ToTime > d2.FromTime)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.TimesheetOverlappingTimeLog)
                        .WithData("reason", $"Overlapping time logs between {d1.ActivityType} ({d1.FromTime:HH:mm}-{d1.ToTime:HH:mm}) and {d2.ActivityType} ({d2.FromTime:HH:mm}-{d2.ToTime:HH:mm})");
                }
            }
        }

        // Validate against time logs on the employee's OTHER timesheets (per ERPNext validate_overlap_for)
        await ValidateCrossDocumentOverlapAsync(
            input.EmployeeId,
            input.Details.Select(d => (d.FromTime, d.ToTime, d.ActivityType)),
            excludeTimesheetId: id);

        // Validate that logged tasks are not group tasks (PR #50319 / commit 5bac896329)
        var taskIds = input.Details.Where(d => d.TaskId.HasValue).Select(d => d.TaskId!.Value).Distinct().ToList();
        if (taskIds.Count > 0)
        {
            var taskRepo = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Domain.Repositories.IRepository<MyERP.Projects.Entities.ProjectTask, Guid>>();
            var tasks = await taskRepo.GetListAsync(t => taskIds.Contains(t.Id));
            var groupTask = tasks.FirstOrDefault(t => t.IsGroup);
            if (groupTask != null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot log timesheet against Group Task '{groupTask.Subject}'.");
            }
        }

        if (input.CompanyId != Guid.Empty && input.CompanyId != ts.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("entityCompany", ts.CompanyId)
                .WithData("inputCompany", input.CompanyId);
        }

        var employeeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Employee, Guid>>();
        var employee = await employeeRepo.FindAsync(input.EmployeeId);
        if (employee != null && employee.CompanyId != ts.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("employeeCompany", employee.CompanyId)
                .WithData("timesheetCompany", ts.CompanyId);
        }

        var updateProjectIds = input.Details.Where(d => d.ProjectId.HasValue).Select(d => d.ProjectId!.Value).Distinct().ToList();
        if (updateProjectIds.Count > 0)
        {
            var projectRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
            var projects = await projectRepo.GetListAsync(p => updateProjectIds.Contains(p.Id));
            var mismatch = projects.FirstOrDefault(p => p.CompanyId != ts.CompanyId);
            if (mismatch != null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("projectCompany", mismatch.CompanyId)
                    .WithData("timesheetCompany", ts.CompanyId);
            }
        }

        var wasSubmitted = ts.Status == TimesheetStatus.Submitted;
        if (wasSubmitted)
        {
            // Reverse old rollups before replacing details
            await RollupToProjectsAsync(ts, reverse: true);
        }

        var previousEmployeeId = ts.EmployeeId;
        var previousDetails = ts.Details.ToList();
        var employeeChanged = input.EmployeeId != Guid.Empty && input.EmployeeId != previousEmployeeId;
        if (input.EmployeeId != Guid.Empty)
        {
            ts.EmployeeId = input.EmployeeId;
        }
        ts.StartDate = input.StartDate;
        ts.EndDate = input.EndDate;
        ts.EmployeeName = input.EmployeeName;
        ts.Title = input.Title;
        ts.Note = input.Note;

        var newDetails = new List<TimesheetDetail>();
        for (int idx = 0; idx < input.Details.Count; idx++)
        {
            var d = input.Details[idx];
            var billingRate = d.BillingRate;
            var costingRate = d.CostingRate;

            // Per ERPNext PR #70526: when employee changes on update, clear rates carried unchanged
            // from the previous employee's row so ActivityCostResolutionService refetches them.
            if (employeeChanged && !string.IsNullOrWhiteSpace(d.ActivityType))
            {
                var prev = previousDetails.FirstOrDefault(p =>
                    string.Equals(p.ActivityType, d.ActivityType, StringComparison.OrdinalIgnoreCase)
                    && p.FromTime == d.FromTime && p.ToTime == d.ToTime)
                    ?? (idx < previousDetails.Count ? previousDetails[idx] : null);
                if (prev != null)
                {
                    if (billingRate == prev.BillingRate) billingRate = 0m;
                    if (costingRate == prev.CostingRate) costingRate = 0m;
                }
            }

            if ((billingRate == 0 || costingRate == 0) && !string.IsNullOrWhiteSpace(d.ActivityType))
            {
                try
                {
                    var activityCostSvc = LazyServiceProvider.LazyGetRequiredService<MyERP.Projects.DomainServices.ActivityCostResolutionService>();
                    var activityTypeRepo = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Domain.Repositories.IRepository<MyERP.Projects.Entities.ActivityType, Guid>>();
                    var atQuery = await activityTypeRepo.GetQueryableAsync();
                    var activityType = atQuery.FirstOrDefault(at => at.Name == d.ActivityType && at.IsEnabled);
                    if (activityType != null)
                    {
                        var (resolvedBilling, resolvedCosting) = await activityCostSvc.ResolveRatesAsync(
                            input.EmployeeId, activityType.Id);
                        if (billingRate == 0 && resolvedBilling > 0) billingRate = resolvedBilling;
                        if (costingRate == 0 && resolvedCosting > 0) costingRate = resolvedCosting;
                    }
                }
                catch (Exception ex) { Logger.LogWarning(ex, "Activity rate resolution failed for {Activity}", d.ActivityType); }
            }

            var detail = new TimesheetDetail(GuidGenerator.Create(), ts.Id,
                d.ActivityType, d.FromTime, d.ToTime, d.Hours)
            {
                ProjectId = d.ProjectId,
                TaskId = d.TaskId,
                IsBillable = d.IsBillable,
                BillingRate = billingRate,
                CostingRate = costingRate,
                Description = d.Description,
            };
            newDetails.Add(detail);
        }

        if (wasSubmitted)
        {
            ts.UpdateSubmittedDetails(newDetails);
        }
        else
        {
            ts.ClearDetails();
            foreach (var detail in newDetails)
            {
                ts.AddDetail(detail);
            }
        }

        await _repository.UpdateAsync(ts);
        if (wasSubmitted)
        {
            // Reapply rollups with new details
            await RollupToProjectsAsync(ts, reverse: false);
        }

        return ObjectMapper.Map<Timesheet, TimesheetDto>(ts);
    }

    [Authorize(MyERPPermissions.Projects.Edit)]
    public async Task<TimesheetDto> SubmitAsync(Guid id)
    {
        var ts = await _repository.GetAsync(id, includeDetails: true);
        if (ts.Details.Any(d => d.FromTime == default || d.ToTime == default))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "From Time and To Time are mandatory on all timesheet rows before submission.");
        }
        ts.Submit();
        await _repository.UpdateAsync(ts);
        await RollupToProjectsAsync(ts, reverse: false);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Timesheet", ts.Id,
            "Submitted", ts.CompanyId,
            ts.EmployeeName ?? ts.Id.ToString(), "Draft", "Submitted", CurrentUser.Id,
            $"Timesheet for {ts.EmployeeName} ({ts.StartDate:yyyy-MM-dd} to {ts.EndDate:yyyy-MM-dd}) submitted", CurrentTenant.Id));

        return ObjectMapper.Map<Timesheet, TimesheetDto>(ts);
    }

    [Authorize(MyERPPermissions.Projects.Edit)]
    public async Task<TimesheetDto> CancelAsync(Guid id)
    {
        var ts = await _repository.GetAsync(id, includeDetails: true);
        var wasSubmitted = ts.Status == TimesheetStatus.Submitted;
        ts.Cancel();
        await _repository.UpdateAsync(ts);
        if (wasSubmitted)
        {
            await RollupToProjectsAsync(ts, reverse: true);
        }

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Timesheet", ts.Id,
            "Cancelled", ts.CompanyId,
            ts.EmployeeName ?? ts.Id.ToString(), "Submitted", "Cancelled", CurrentUser.Id,
            $"Timesheet for {ts.EmployeeName} ({ts.StartDate:yyyy-MM-dd} to {ts.EndDate:yyyy-MM-dd}) cancelled", CurrentTenant.Id));

        return ObjectMapper.Map<Timesheet, TimesheetDto>(ts);
    }

    /// <summary>
    /// Rolls each timesheet detail's costing/billable-billing amount up onto its linked Project.
    /// Per ERPNext project.py::update_costing() — MyERP had no equivalent anywhere, so
    /// Project.TotalCostingAmount/TotalBillingAmount stayed at 0 forever and the Project Detail
    /// page's billing/margin KPI cards never rendered real data. Grouped by ProjectId since a
    /// single timesheet's detail rows can span multiple projects.
    /// </summary>
    private async Task RollupToProjectsAsync(Timesheet ts, bool reverse)
    {
        var projectGroups = ts.Details.Where(d => d.ProjectId.HasValue).GroupBy(d => d.ProjectId!.Value);
        if (!projectGroups.Any()) return;

        var projectRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
        foreach (var group in projectGroups)
        {
            var project = await projectRepo.FindAsync(group.Key);
            if (project == null) continue;

            var costing = group.Sum(d => d.CostingAmount);
            var billing = group.Where(d => d.IsBillable).Sum(d => d.BillingAmount);
            var sign = reverse ? -1 : 1;

            project.TotalCostingAmount += sign * costing;
            project.TotalBillingAmount += sign * billing;
            await projectRepo.UpdateAsync(project);
        }
    }

    /// <summary>
    /// Creates a Sales Invoice from unbilled billable timesheet details.
    /// Per ERPNext: fetches all submitted timesheets with unbilled billable hours for the given customer/project.
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<TimesheetBillingResultDto> CreateInvoiceFromTimesheetsAsync(CreateTimesheetInvoiceDto input)
    {
        var invoiceQuery = await _invoiceRepository.GetQueryableAsync();
        var cancelledInvoiceIds = invoiceQuery
            .Where(i => i.CompanyId == input.CompanyId && i.Status == Core.DocumentStatus.Cancelled)
            .Select(i => i.Id)
            .ToHashSet();

        var query = await _repository.GetQueryableAsync();
        var timesheets = query
            .Where(t => t.CompanyId == input.CompanyId
                && t.Status == TimesheetStatus.Submitted)
            .ToList();

        var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var customer = await customerRepo.FindAsync(input.CustomerId);
        if (customer != null && customer.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("customerCompany", customer.CompanyId)
                .WithData("companyId", input.CompanyId);
        }

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "SalesInvoice", input.CompanyId,
            customerIds: new[] { input.CustomerId });

        var projectRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
        if (input.ProjectId.HasValue)
        {
            var project = await projectRepo.FindAsync(input.ProjectId.Value);
            if (project != null && project.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("projectCompany", project.CompanyId)
                    .WithData("companyId", input.CompanyId);
            }
            if (project != null && project.CustomerId.HasValue && project.CustomerId.Value != input.CustomerId)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Project '{project.ProjectName}' belongs to a different customer.");
            }
        }

        var projectQuery = await projectRepo.GetQueryableAsync();
        var customerProjectIds = projectQuery
            .Where(p => p.CompanyId == input.CompanyId && p.CustomerId == input.CustomerId)
            .Select(p => p.Id)
            .ToHashSet();

        // Gather unbilled billable details (ignoring cancelled invoices)
        // Per ERPNext PR #58745 (commit f368a5b64e):
        // Filter by specific project if requested, else restrict to projects allowed for customer (or unassigned project).
        // If customer has no allowed projects, only unassigned project timesheets are eligible.
        var unbilledDetails = timesheets
            .SelectMany(ts => ts.Details.Where(d =>
                d.IsBillable && (d.SalesInvoiceId == null || cancelledInvoiceIds.Contains(d.SalesInvoiceId.Value)) && d.BillingAmount > 0
                && (input.ProjectId.HasValue
                    ? d.ProjectId == input.ProjectId.Value
                    : (customerProjectIds.Count > 0
                        ? (d.ProjectId == null || customerProjectIds.Contains(d.ProjectId.Value))
                        : d.ProjectId == null))))
            .ToList();

        if (!unbilledDetails.Any())
            throw new Volo.Abp.BusinessException("MyERP:15001")
                .WithData("reason", "No unbilled timesheet entries found");

        var invoiceNumber = await _numberGenerator.GenerateAsync("SalesInvoice", input.CompanyId);
        var resolvedProjectId = input.ProjectId
            ?? unbilledDetails.Select(d => d.ProjectId).FirstOrDefault(p => p.HasValue);

        string? resolvedCurrency = null;
        if (!string.IsNullOrWhiteSpace(customer?.DefaultCurrency))
        {
            resolvedCurrency = customer.DefaultCurrency;
        }
        else if (LazyServiceProvider != null)
        {
            var companyRepo = LazyServiceProvider.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
            var company = companyRepo != null ? await companyRepo.FindAsync(input.CompanyId) : null;
            if (!string.IsNullOrWhiteSpace(company?.CurrencyCode))
            {
                resolvedCurrency = company.CurrencyCode;
            }
        }

        var invoice = new SalesInvoice(
            GuidGenerator.Create(),
            input.CompanyId,
            input.CustomerId,
            invoiceNumber,
            DateTime.UtcNow,
            CurrentTenant.Id)
        {
            ProjectId = resolvedProjectId,
        };
        if (!string.IsNullOrWhiteSpace(resolvedCurrency))
        {
            invoice.CurrencyCode = resolvedCurrency;
        }

        foreach (var detail in unbilledDetails)
        {
            invoice.AddItem(
                detail.Id, // use detail ID as item ID for traceability
                $"{detail.ActivityType} - {detail.Hours}h",
                detail.Hours,
                detail.BillingRate,
                0);
        }

        await _invoiceRepository.InsertAsync(invoice, autoSave: true);

        // Mark details as billed
        foreach (var detail in unbilledDetails)
        {
            detail.SalesInvoiceId = invoice.Id;
        }
        foreach (var ts in timesheets.Where(t => t.Details.Any(d => d.SalesInvoiceId == invoice.Id)))
        {
            await _repository.UpdateAsync(ts);
        }

        // Roll the newly-billed amount up onto each linked Project's TotalBilledAmount — same gap
        // as the costing/billing rollup on Submit (see RollupToProjectsAsync), just for the
        // "actually invoiced" figure instead of the "logged" one.
        var billedByProject = unbilledDetails.Where(d => d.ProjectId.HasValue).GroupBy(d => d.ProjectId!.Value);
        if (billedByProject.Any())
        {
            foreach (var group in billedByProject)
            {
                var project = await projectRepo.FindAsync(group.Key);
                if (project == null) continue;
                project.TotalBilledAmount += group.Sum(d => d.BillingAmount);
                await projectRepo.UpdateAsync(project);
            }
        }

        return new TimesheetBillingResultDto
        {
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            TotalHours = unbilledDetails.Sum(d => d.Hours),
            TotalAmount = invoice.GrandTotal,
            DetailCount = unbilledDetails.Count,
        };
    }

    /// <summary>
    /// Returns unbilled billable hours summary for a company/project with date range filtering.
    /// Per ERPNext PR #58355 (commit 7149df398a):
    /// Date range filters on FromTime >= fromDate and FromTime < toDate.AddDays(1) to include
    /// midnight-ending shift logs without truncating them.
    /// </summary>
    public async Task<List<UnbilledTimesheetSummaryDto>> GetUnbilledSummaryAsync(
        Guid companyId,
        Guid? projectId,
        DateTime? fromDate = null,
        DateTime? toDate = null)
    {
        var invoiceQuery = await _invoiceRepository.GetQueryableAsync();
        var cancelledInvoiceIds = invoiceQuery
            .Where(i => i.CompanyId == companyId && i.Status == Core.DocumentStatus.Cancelled)
            .Select(i => i.Id)
            .ToHashSet();

        var query = await _repository.GetQueryableAsync();
        var timesheets = query
            .Where(t => t.CompanyId == companyId && t.Status == TimesheetStatus.Submitted)
            .ToList();

        var unbilled = timesheets
            .SelectMany(ts => ts.Details.Where(d =>
                d.IsBillable
                && (d.SalesInvoiceId == null || cancelledInvoiceIds.Contains(d.SalesInvoiceId.Value))
                && d.BillingAmount > 0
                && (!projectId.HasValue || d.ProjectId == projectId)
                && (!fromDate.HasValue || d.FromTime >= fromDate.Value.Date)
                && (!toDate.HasValue || d.FromTime < toDate.Value.Date.AddDays(1))))
            .GroupBy(d => d.ActivityType)
            .Select(g => new UnbilledTimesheetSummaryDto
            {
                ActivityType = g.Key,
                TotalHours = g.Sum(d => d.Hours),
                TotalAmount = g.Sum(d => d.BillingAmount),
                EntryCount = g.Count(),
            })
            .ToList();

        return unbilled;
    }

    /// <summary>
    /// Daily Timesheet Summary report: flat view of submitted/billed timesheet time logs.
    /// Per ERPNext projects/report/daily_timesheet_summary.
    /// </summary>
    public async Task<DailyTimesheetSummaryReportDto> GetDailyTimesheetSummaryAsync(
        DailyTimesheetSummaryRequestDto input)
    {
        var logs = await LoadTimesheetDetailLogsAsync(
            input.CompanyId,
            input.FromDate,
            input.ToDate,
            input.EmployeeId,
            input.ProjectId,
            includeDrafts: false);

        var rows = logs.Select(l => new DailyTimesheetSummaryRowDto
        {
            TimesheetId = l.Timesheet.Id,
            TimesheetLabel = l.TimesheetLabel,
            EmployeeId = l.Timesheet.EmployeeId,
            EmployeeName = l.EmployeeName,
            FromTime = l.Detail.FromTime,
            ToTime = l.Detail.ToTime,
            Hours = Math.Round(l.Detail.Hours, 2),
            ActivityType = l.Detail.ActivityType,
            TaskId = l.Detail.TaskId,
            TaskNumber = l.TaskNumber,
            TaskSubject = l.TaskSubject,
            ProjectId = l.Detail.ProjectId,
            ProjectNumber = l.ProjectNumber,
            ProjectName = l.ProjectName,
            Status = l.Timesheet.Status,
        }).ToList();

        return new DailyTimesheetSummaryReportDto
        {
            TotalHours = Math.Round(rows.Sum(r => r.Hours), 2),
            EntryCount = rows.Count,
            Rows = rows,
        };
    }

    /// <summary>
    /// Timesheet Billing Summary report: aggregates working hours, billing hours, and billing amount
    /// by date, timesheet, employee, and project. Per ERPNext projects/report/timesheet_billing_summary.
    /// </summary>
    public async Task<TimesheetBillingSummaryReportDto> GetTimesheetBillingSummaryAsync(
        TimesheetBillingSummaryRequestDto input)
    {
        string currency = "MYR";
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        if (companyRepo != null)
        {
            var company = await companyRepo.FindAsync(input.CompanyId);
            currency = company?.CurrencyCode ?? "MYR";
        }

        var logs = await LoadTimesheetDetailLogsAsync(
            input.CompanyId,
            input.FromDate,
            input.ToDate,
            input.EmployeeId,
            input.ProjectId,
            includeDrafts: input.IncludeDraftTimesheets);

        var rows = logs
            .GroupBy(l => new
            {
                Date = l.Detail.FromTime.Date,
                TimesheetId = l.Timesheet.Id,
                l.TimesheetLabel,
                l.Timesheet.EmployeeId,
                l.EmployeeName,
                l.Detail.ProjectId,
                l.ProjectNumber,
                l.ProjectName,
            })
            .Select(g => new TimesheetBillingSummaryRowDto
            {
                Date = g.Key.Date,
                TimesheetId = g.Key.TimesheetId,
                TimesheetLabel = g.Key.TimesheetLabel,
                EmployeeId = g.Key.EmployeeId,
                EmployeeName = g.Key.EmployeeName,
                ProjectId = g.Key.ProjectId,
                ProjectNumber = g.Key.ProjectNumber,
                ProjectName = g.Key.ProjectName,
                WorkingHours = Math.Round(g.Sum(x => x.Detail.Hours), 2),
                BillingHours = Math.Round(g.Sum(x => x.Detail.BillingHours), 2),
                BillingAmount = Math.Round(g.Sum(x => x.Detail.BillingAmount), 2),
            })
            .OrderByDescending(r => r.Date)
            .ThenBy(r => r.EmployeeName)
            .ThenBy(r => r.TimesheetLabel)
            .ToList();

        return new TimesheetBillingSummaryReportDto
        {
            CurrencyCode = currency,
            TotalWorkingHours = Math.Round(rows.Sum(r => r.WorkingHours), 2),
            TotalBillingHours = Math.Round(rows.Sum(r => r.BillingHours), 2),
            TotalBillingAmount = Math.Round(rows.Sum(r => r.BillingAmount), 2),
            Rows = rows,
        };
    }

    private async Task<List<TimesheetDetailLogProjection>> LoadTimesheetDetailLogsAsync(
        Guid companyId,
        DateTime? fromDateInput,
        DateTime? toDateInput,
        Guid? employeeId,
        Guid? projectId,
        bool includeDrafts)
    {
        if (companyId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Company is required.");
        }

        if (fromDateInput.HasValue && toDateInput.HasValue && fromDateInput.Value.Date > toDateInput.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        var fromDate = fromDateInput?.Date;
        var toDateExclusive = toDateInput?.Date.AddDays(1);

        var query = await _repository.WithDetailsAsync(t => t.Details);
        var timesheets = query
            .Where(t => t.CompanyId == companyId
                && t.Status != TimesheetStatus.Cancelled
                && (includeDrafts || t.Status != TimesheetStatus.Draft)
                && (!employeeId.HasValue || t.EmployeeId == employeeId.Value))
            .ToList();

        var filtered = timesheets
            .SelectMany(t => t.Details
                .Where(d => (!projectId.HasValue || d.ProjectId == projectId.Value)
                    && (!fromDate.HasValue || d.FromTime >= fromDate.Value)
                    && (!toDateExclusive.HasValue || d.FromTime < toDateExclusive.Value))
                .Select(d => (Timesheet: t, Detail: d)))
            .ToList();

        if (filtered.Count == 0)
        {
            return new List<TimesheetDetailLogProjection>();
        }

        var projIds = filtered.Where(x => x.Detail.ProjectId.HasValue).Select(x => x.Detail.ProjectId!.Value).Distinct().ToList();
        var taskIds = filtered.Where(x => x.Detail.TaskId.HasValue).Select(x => x.Detail.TaskId!.Value).Distinct().ToList();
        var empIds = filtered.Where(x => string.IsNullOrWhiteSpace(x.Timesheet.EmployeeName)).Select(x => x.Timesheet.EmployeeId).Distinct().ToList();

        var projectMap = new Dictionary<Guid, Project>();
        var projRepo = LazyServiceProvider?.LazyGetService<IRepository<Project, Guid>>();
        if (projRepo != null && projIds.Count > 0)
        {
            projectMap = (await projRepo.GetListAsync(p => projIds.Contains(p.Id))).ToDictionary(p => p.Id);
        }

        var taskMap = new Dictionary<Guid, ProjectTask>();
        var taskRepo = LazyServiceProvider?.LazyGetService<IRepository<ProjectTask, Guid>>();
        if (taskRepo != null && taskIds.Count > 0)
        {
            taskMap = (await taskRepo.GetListAsync(t => taskIds.Contains(t.Id))).ToDictionary(t => t.Id);
        }

        var empNames = new Dictionary<Guid, string>();
        var empRepo = LazyServiceProvider?.LazyGetService<IRepository<Employee, Guid>>();
        if (empRepo != null && empIds.Count > 0)
        {
            empNames = (await empRepo.GetListAsync(e => empIds.Contains(e.Id)))
                .ToDictionary(e => e.Id, e => e.FullName);
        }

        return filtered
            .OrderBy(x => x.Detail.FromTime)
            .ThenBy(x => x.Timesheet.Title ?? x.Timesheet.Id.ToString()[..8])
            .Select(x =>
            {
                Project? proj = null;
                if (x.Detail.ProjectId.HasValue)
                    projectMap.TryGetValue(x.Detail.ProjectId.Value, out proj);

                ProjectTask? task = null;
                if (x.Detail.TaskId.HasValue)
                    taskMap.TryGetValue(x.Detail.TaskId.Value, out task);

                var empName = x.Timesheet.EmployeeName;
                if (string.IsNullOrWhiteSpace(empName))
                {
                    empNames.TryGetValue(x.Timesheet.EmployeeId, out empName);
                }

                var label = !string.IsNullOrWhiteSpace(x.Timesheet.Title)
                    ? x.Timesheet.Title!
                    : x.Timesheet.Id.ToString()[..8];

                return new TimesheetDetailLogProjection(
                    x.Timesheet,
                    x.Detail,
                    label,
                    empName ?? x.Timesheet.EmployeeId.ToString()[..8],
                    proj?.ProjectNumber,
                    proj?.ProjectName,
                    task?.TaskNumber,
                    task?.Subject);
            })
            .ToList();
    }

    private sealed record TimesheetDetailLogProjection(
        Timesheet Timesheet,
        TimesheetDetail Detail,
        string TimesheetLabel,
        string EmployeeName,
        string? ProjectNumber,
        string? ProjectName,
        string? TaskNumber,
        string? TaskSubject);

    private async Task ValidateTimesheetCompanyBoundariesAsync(CreateTimesheetDto input)
    {
        if (input.CompanyId == Guid.Empty || LazyServiceProvider == null)
            return;

        if (input.EmployeeId != Guid.Empty)
        {
            var empRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.HumanResources.Entities.Employee, Guid>>();
            if (empRepo != null)
            {
                var employee = await empRepo.FindAsync(input.EmployeeId)
                    ?? (await empRepo.GetQueryableAsync())?.FirstOrDefault(e => e.Id == input.EmployeeId);
                if (employee != null && employee.CompanyId != Guid.Empty && employee.CompanyId != input.CompanyId)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("employeeCompany", employee.CompanyId)
                        .WithData("timesheetCompany", input.CompanyId);
                }
            }
        }

        var projectIds = input.Details
            .Where(d => d.ProjectId.HasValue && d.ProjectId.Value != Guid.Empty)
            .Select(d => d.ProjectId!.Value)
            .Distinct()
            .ToList();

        if (projectIds.Count > 0)
        {
            var projRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
            if (projRepo != null)
            {
                IQueryable<MyERP.Projects.Entities.Project>? queryable = null;
                foreach (var projectId in projectIds)
                {
                    var project = await projRepo.FindAsync(projectId);
                    if (project == null)
                    {
                        queryable ??= await projRepo.GetQueryableAsync();
                        project = queryable?.FirstOrDefault(p => p.Id == projectId);
                    }
                    if (project != null && project.CompanyId != Guid.Empty && project.CompanyId != input.CompanyId)
                    {
                        throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("projectCompany", project.CompanyId)
                            .WithData("timesheetCompany", input.CompanyId);
                    }
                }
            }
        }
    }
}

