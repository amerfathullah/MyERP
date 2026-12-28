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

    public TimesheetAppService(
        IRepository<Timesheet, Guid> repository,
        IRepository<SalesInvoice, Guid> invoiceRepository)
    {
        _repository = repository;
        _invoiceRepository = invoiceRepository;
    }

    /// <summary>
    /// Completes the times of each log the way ERPNext does on save: a missing From Time is To Time less Hours
    /// (PR #70031), a missing To Time is From Time plus Hours, and Hours always follow the times.
    /// </summary>
    private static void NormalizeTimes(IEnumerable<CreateTimesheetDetailDto> details)
    {
        foreach (var d in details)
        {
            if (d.FromTime == default && d.ToTime != default && d.Hours > 0m)
            {
                d.FromTime = d.ToTime.AddHours(-(double)d.Hours);
            }
            else if (d.FromTime != default && d.Hours > 0m && (d.ToTime == default || d.ToTime == d.FromTime))
            {
                d.ToTime = d.FromTime.AddHours((double)d.Hours);
            }

            if (d.FromTime != default && d.ToTime > d.FromTime)
            {
                d.Hours = Math.Round((decimal)(d.ToTime - d.FromTime).TotalHours, 6);
            }
        }
    }

    /// <summary>
    /// Per ERPNext timesheet.py validate_overlap_for/get_overlap_for: a time log cannot overlap
    /// with another time log for the same employee on a *different*, non-cancelled Timesheet, or
    /// the same hours would be charged and costed twice.
    /// </summary>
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
        var dto = ObjectMapper.Map<Timesheet, TimesheetDto>(ts);
        await FillNamesAsync(new[] { dto });

        var projectIds = dto.Details.Where(d => d.ProjectId.HasValue).Select(d => d.ProjectId!.Value).Distinct().ToList();
        var taskIds = dto.Details.Where(d => d.TaskId.HasValue).Select(d => d.TaskId!.Value).Distinct().ToList();
        var invoiceIds = dto.Details.Where(d => d.SalesInvoiceId.HasValue).Select(d => d.SalesInvoiceId!.Value).Distinct().ToList();

        var projects = (await LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>().GetQueryableAsync())
            .Where(p => projectIds.Contains(p.Id)).Select(p => new { p.Id, p.ProjectName }).ToDictionary(p => p.Id, p => p.ProjectName);
        var tasks = (await LazyServiceProvider.LazyGetRequiredService<IRepository<ProjectTask, Guid>>().GetQueryableAsync())
            .Where(t => taskIds.Contains(t.Id)).Select(t => new { t.Id, t.Subject }).ToDictionary(t => t.Id, t => t.Subject);
        var invoices = (await _invoiceRepository.GetQueryableAsync())
            .Where(i => invoiceIds.Contains(i.Id)).Select(i => new { i.Id, i.InvoiceNumber }).ToDictionary(i => i.Id, i => i.InvoiceNumber);

        foreach (var d in dto.Details)
        {
            if (d.ProjectId.HasValue) d.ProjectName = projects.GetValueOrDefault(d.ProjectId.Value);
            if (d.TaskId.HasValue) d.TaskSubject = tasks.GetValueOrDefault(d.TaskId.Value);
            if (d.SalesInvoiceId.HasValue) d.SalesInvoiceNumber = invoices.GetValueOrDefault(d.SalesInvoiceId.Value);
        }
        dto.Details = dto.Details.OrderBy(d => d.FromTime).ToList();
        return dto;
    }

    /// <summary>Fills customer names, and employee names of timesheets saved without one.</summary>
    private async Task FillNamesAsync(IReadOnlyCollection<TimesheetDto> timesheets)
    {
        var customerIds = timesheets.Where(t => t.CustomerId.HasValue).Select(t => t.CustomerId!.Value).Distinct().ToList();
        if (customerIds.Count > 0)
        {
            var customers = (await LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>().GetQueryableAsync())
                .Where(c => customerIds.Contains(c.Id)).Select(c => new { c.Id, c.Name }).ToDictionary(c => c.Id, c => c.Name);
            foreach (var t in timesheets.Where(t => t.CustomerId.HasValue))
                t.CustomerName = customers.GetValueOrDefault(t.CustomerId!.Value);
        }

        var employeeIds = timesheets.Where(t => string.IsNullOrWhiteSpace(t.EmployeeName)).Select(t => t.EmployeeId).Distinct().ToList();
        if (employeeIds.Count > 0)
        {
            var employees = (await LazyServiceProvider.LazyGetRequiredService<IRepository<Employee, Guid>>()
                .GetListAsync(e => employeeIds.Contains(e.Id))).ToDictionary(e => e.Id, e => e.FullName);
            foreach (var t in timesheets.Where(t => string.IsNullOrWhiteSpace(t.EmployeeName)))
                t.EmployeeName = employees.GetValueOrDefault(t.EmployeeId);
        }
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

        var dtos = items.Select(x => ObjectMapper.Map<Timesheet, TimesheetDto>(x)).ToList();
        await FillNamesAsync(dtos);
        return new PagedResultDto<TimesheetDto>(totalCount, dtos);
    }

    /// <summary>Completes and validates timesheet input. Shared by create and update.</summary>
    private async Task PrepareInputAsync(CreateTimesheetDto input, Guid? timesheetId)
    {
        if (input.EndDate < input.StartDate)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        if (input.Details == null || input.Details.Count == 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        await ApplyTaskProjectsAsync(input.Details);
        await ValidateTimesheetCompanyBoundariesAsync(input);
        NormalizeTimes(input.Details);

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

        await ValidateCrossDocumentOverlapAsync(
            input.EmployeeId,
            input.Details.Select(d => (d.FromTime, d.ToTime, d.ActivityType)),
            excludeTimesheetId: timesheetId);

        // Per ERPNext set_dates: the timesheet covers exactly the days of its time logs
        input.StartDate = input.Details.Min(d => d.FromTime).Date;
        input.EndDate = input.Details.Max(d => d.ToTime).Date;
    }

    /// <summary>
    /// Task rules of ERPNext time logs: the project follows from the task, a task of another project, a
    /// cancelled task and a group task (PR #50319 / commit 5bac896329) are refused.
    /// </summary>
    private async Task ApplyTaskProjectsAsync(List<CreateTimesheetDetailDto> details)
    {
        var taskIds = details.Where(d => d.TaskId.HasValue).Select(d => d.TaskId!.Value).Distinct().ToList();
        if (taskIds.Count == 0) return;

        var taskRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ProjectTask, Guid>>();
        var tasks = (await taskRepo.GetListAsync(t => taskIds.Contains(t.Id))).ToDictionary(t => t.Id);
        foreach (var d in details.Where(d => d.TaskId.HasValue))
        {
            if (!tasks.TryGetValue(d.TaskId!.Value, out var task)) continue;

            if (task.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot log timesheet against Group Task '{task.Subject}'.");
            }
            if (task.Status == ProjectTaskStatus.Cancelled)
            {
                throw new BusinessException(MyERPDomainErrorCodes.TimesheetTaskCancelled).WithData("task", task.Subject);
            }

            d.ProjectId ??= task.ProjectId;
            if (d.ProjectId != task.ProjectId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.TaskNotInProject).WithData("task", task.Subject);
            }
        }
    }

    private async Task<string?> GetCompanyCurrencyAsync(Guid companyId)
    {
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
        var company = companyRepo != null ? await companyRepo.FindAsync(companyId) : null;
        return company?.CurrencyCode;
    }

    /// <summary>
    /// Sets customer, currency and exchange rate. Per ERPNext set_exchange_rate (PRs #68311, #69398, #69399,
    /// #70526): company currency is always 1, a missing rate is looked up on the start date, and a rate that
    /// cannot be found stays 0 so that submit is refused instead of booking foreign amounts at 1.
    /// </summary>
    private async Task ApplyBillingHeaderAsync(Timesheet ts, CreateTimesheetDto input, bool isNew)
    {
        if (input.CustomerId.HasValue && input.CustomerId != ts.CustomerId)
        {
            var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var customer = await customerRepo.GetAsync(input.CustomerId.Value);
            if (customer.CompanyId != ts.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("customerCompany", customer.CompanyId)
                    .WithData("timesheetCompany", ts.CompanyId);
            }
        }

        var companyCurrency = await GetCompanyCurrencyAsync(ts.CompanyId);
        var currency = string.IsNullOrWhiteSpace(input.Currency) ? null : input.Currency.Trim().ToUpperInvariant();
        var exchangeRate = 1m;
        if (currency != null && companyCurrency != null
            && !string.Equals(currency, companyCurrency, StringComparison.OrdinalIgnoreCase))
        {
            var fetched = await FindExchangeRateAsync(currency, companyCurrency, ts.StartDate);
            exchangeRate = Timesheet.ResolveExchangeRateOnSave(
                currency, input.ExchangeRate,
                isNew ? null : ts.Currency ?? companyCurrency, isNew ? null : ts.ExchangeRate,
                companyCurrency, (_, _) => fetched);
        }

        if (ts.HasBilledDetails && (input.CustomerId != ts.CustomerId || exchangeRate != ts.ExchangeRate
            || (currency ?? companyCurrency) != (ts.Currency ?? companyCurrency)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.BilledTimesheetLocked);
        }

        ts.CustomerId = input.CustomerId;
        ts.Currency = currency;
        ts.ExchangeRate = exchangeRate;
    }

    /// <summary>Rate on the given date, or 0 when none is known.</summary>
    private async Task<decimal> FindExchangeRateAsync(string from, string to, DateTime date)
    {
        try
        {
            return await LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.CurrencyExchangeService>()
                .GetExchangeRateAsync(from, to, date, throwOnMissing: true);
        }
        catch (BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.ExchangeRateMissing)
        {
            return 0m;
        }
    }

    /// <summary>
    /// Builds time log rows from input. Missing rates come from the employee's activity cost, then the activity
    /// type, both kept in company currency and converted to timesheet currency.
    /// </summary>
    private async Task<List<TimesheetDetail>> BuildDetailsAsync(
        Timesheet ts, CreateTimesheetDto input, IReadOnlyList<TimesheetDetail> previous, bool employeeChanged)
    {
        var result = new List<TimesheetDetail>();
        for (int idx = 0; idx < input.Details.Count; idx++)
        {
            var d = input.Details[idx];
            var prev = d.Id.HasValue ? previous.FirstOrDefault(p => p.Id == d.Id.Value) : null;
            var billingRate = d.BillingRate;
            var costingRate = d.CostingRate;

            // Per ERPNext PR #70526: when employee changes on update, clear rates carried unchanged
            // from the previous employee's row so ActivityCostResolutionService refetches them.
            if (employeeChanged && !string.IsNullOrWhiteSpace(d.ActivityType))
            {
                var prevForRates = prev ?? previous.FirstOrDefault(p =>
                    string.Equals(p.ActivityType, d.ActivityType, StringComparison.OrdinalIgnoreCase)
                    && p.FromTime == d.FromTime && p.ToTime == d.ToTime)
                    ?? (idx < previous.Count ? previous[idx] : null);
                if (prevForRates != null)
                {
                    if (billingRate == prevForRates.BillingRate) billingRate = 0m;
                    if (costingRate == prevForRates.CostingRate) costingRate = 0m;
                }
            }

            var needsRate = costingRate == 0 || (d.IsBillable && billingRate == 0);
            if (needsRate && ts.ExchangeRate > 0m && prev?.SalesInvoiceId == null)
            {
                var (resolvedBilling, resolvedCosting) = await ResolveActivityRatesAsync(input.EmployeeId, d.ActivityType);
                if (billingRate == 0) billingRate = Math.Round(resolvedBilling / ts.ExchangeRate, 2);
                if (costingRate == 0) costingRate = Math.Round(resolvedCosting / ts.ExchangeRate, 2);
            }

            result.Add(new TimesheetDetail(prev?.Id ?? GuidGenerator.Create(), ts.Id,
                d.ActivityType, d.FromTime, d.ToTime, d.Hours)
            {
                ProjectId = d.ProjectId,
                TaskId = d.TaskId,
                IsCompleted = d.IsCompleted && d.TaskId.HasValue,
                IsBillable = d.IsBillable,
                BillingHours = Timesheet.ResolveBillingHoursOnSave(
                    d.IsBillable, d.Hours, d.BillingHours, prev?.Hours, prev?.BillingHours),
                BillingRate = billingRate,
                CostingRate = costingRate,
                Description = d.Description,
            });
        }
        return result;
    }

    private async Task<(decimal BillingRate, decimal CostingRate)> ResolveActivityRatesAsync(Guid employeeId, string activityTypeName)
    {
        if (string.IsNullOrWhiteSpace(activityTypeName)) return (0m, 0m);
        try
        {
            var activityTypeRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ActivityType, Guid>>();
            var activityType = (await activityTypeRepo.GetQueryableAsync())
                .FirstOrDefault(at => at.Name == activityTypeName && at.IsEnabled);
            if (activityType == null) return (0m, 0m);

            return await LazyServiceProvider.LazyGetRequiredService<DomainServices.ActivityCostResolutionService>()
                .ResolveRatesAsync(employeeId, activityType.Id);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Activity rate resolution failed for {Activity}", activityTypeName);
            return (0m, 0m);
        }
    }

    [Authorize(MyERPPermissions.Projects.Create)]
    public async Task<TimesheetDto> CreateAsync(CreateTimesheetDto input)
    {
        await PrepareInputAsync(input, timesheetId: null);

        var ts = new Timesheet(GuidGenerator.Create(), input.CompanyId, input.EmployeeId,
            input.StartDate, input.EndDate, CurrentTenant.Id)
        { EmployeeName = input.EmployeeName, Title = input.Title, Note = input.Note };

        await ApplyBillingHeaderAsync(ts, input, isNew: true);
        foreach (var detail in await BuildDetailsAsync(ts, input, Array.Empty<TimesheetDetail>(), employeeChanged: false))
        {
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

        if (input.CompanyId != Guid.Empty && input.CompanyId != ts.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("entityCompany", ts.CompanyId)
                .WithData("inputCompany", input.CompanyId);
        }
        input.CompanyId = ts.CompanyId;
        if (input.EmployeeId == Guid.Empty) input.EmployeeId = ts.EmployeeId;

        await PrepareInputAsync(input, timesheetId: id);

        var employeeChanged = input.EmployeeId != ts.EmployeeId;
        if (employeeChanged && ts.HasBilledDetails)
        {
            throw new BusinessException(MyERPDomainErrorCodes.BilledTimesheetLocked);
        }

        var previousDetails = ts.Details.ToList();
        var taskIds = LinkedTaskIds(ts);
        var projectIds = LinkedProjectIds(ts);

        ts.EmployeeId = input.EmployeeId;
        ts.StartDate = input.StartDate;
        ts.EndDate = input.EndDate;
        ts.EmployeeName = input.EmployeeName;
        ts.Title = input.Title;
        ts.Note = input.Note;
        await ApplyBillingHeaderAsync(ts, input, isNew: false);
        ts.UpdateDetails(await BuildDetailsAsync(ts, input, previousDetails, employeeChanged));

        if (ts.IsSubmitted)
        {
            await ValidateExchangeRateAsync(ts);
            await _repository.UpdateAsync(ts, autoSave: true);
            taskIds.UnionWith(LinkedTaskIds(ts));
            projectIds.UnionWith(LinkedProjectIds(ts));
            await BillingService.UpdateTasksAndProjectsAsync(taskIds, projectIds);
        }
        else
        {
            await _repository.UpdateAsync(ts);
        }

        return ObjectMapper.Map<Timesheet, TimesheetDto>(ts);
    }

    private DomainServices.TimesheetBillingService BillingService =>
        LazyServiceProvider.LazyGetRequiredService<DomainServices.TimesheetBillingService>();

    private static HashSet<Guid> LinkedTaskIds(Timesheet ts) =>
        ts.Details.Where(d => d.TaskId.HasValue).Select(d => d.TaskId!.Value).ToHashSet();

    private static HashSet<Guid> LinkedProjectIds(Timesheet ts) =>
        ts.Details.Where(d => d.ProjectId.HasValue).Select(d => d.ProjectId!.Value).ToHashSet();

    private async Task ValidateExchangeRateAsync(Timesheet ts)
    {
        var companyCurrency = await GetCompanyCurrencyAsync(ts.CompanyId);
        // Timesheets saved before currency existed have no rate; they are in company currency
        if (string.IsNullOrWhiteSpace(ts.Currency) || companyCurrency == null) ts.ExchangeRate = 1m;
        Timesheet.ValidateExchangeRateForSubmit(ts.Currency, companyCurrency, ts.ExchangeRate, ts.StartDate);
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
        await ValidateExchangeRateAsync(ts);
        ts.Submit();
        await _repository.UpdateAsync(ts, autoSave: true);
        await BillingService.UpdateTasksAndProjectsAsync(LinkedTaskIds(ts), LinkedProjectIds(ts));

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
        var previousStatus = ts.Status;
        var wasSubmitted = ts.IsSubmitted;
        ts.Cancel();
        await _repository.UpdateAsync(ts, autoSave: true);
        if (wasSubmitted)
        {
            await BillingService.UpdateTasksAndProjectsAsync(LinkedTaskIds(ts), LinkedProjectIds(ts));
        }

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Timesheet", ts.Id,
            "Cancelled", ts.CompanyId,
            ts.EmployeeName ?? ts.Id.ToString(), previousStatus.ToString(), "Cancelled", CurrentUser.Id,
            $"Timesheet for {ts.EmployeeName} ({ts.StartDate:yyyy-MM-dd} to {ts.EndDate:yyyy-MM-dd}) cancelled", CurrentTenant.Id));

        return ObjectMapper.Map<Timesheet, TimesheetDto>(ts);
    }

    /// <summary>
    /// Creates a draft Sales Invoice for unbilled time, one line per activity type and rate, and lists the time
    /// logs on it. The logs count as billed once that invoice is submitted (ERPNext make_sales_invoice and
    /// timesheet_billing.py).
    /// </summary>
    [Authorize(MyERPPermissions.SalesInvoices.Create)]
    public async Task<TimesheetBillingResultDto> CreateInvoiceFromTimesheetsAsync(CreateTimesheetInvoiceDto input)
    {
        var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
        var customer = await customerRepo.FindAsync(input.CustomerId);
        if (customer != null && customer.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("customerCompany", customer.CompanyId)
                .WithData("companyId", input.CompanyId);
        }

        if (input.ProjectId.HasValue)
        {
            var projectRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Project, Guid>>();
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

        var logs = await BillingService.GetUnbilledLogsAsync(
            input.CompanyId, input.CustomerId, input.ProjectId, input.TimesheetId, input.FromDate, input.ToDate);
        if (logs.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.NoUnbilledTimesheetEntries)
                .WithData("reason", "No unbilled timesheet entries found");
        }

        var item = await LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>()
            .GetAsync(input.ItemId);

        var companyCurrency = await GetCompanyCurrencyAsync(input.CompanyId) ?? "MYR";
        var logCurrencies = logs.Select(l => l.Timesheet.Currency).Distinct().ToList();
        var invoiceCurrency = FirstFilled(
            input.CurrencyCode, logCurrencies.Count == 1 ? logCurrencies[0] : null, customer?.DefaultCurrency, companyCurrency);
        var invoiceDate = DateTime.UtcNow.Date;

        // Rates in invoice currency; a missing exchange rate stops the invoice instead of billing at 1
        var exchangeService = LazyServiceProvider.LazyGetRequiredService<Accounting.DomainServices.CurrencyExchangeService>();
        var toInvoiceCurrency = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var currency in logs.Select(l => FirstFilled(l.Timesheet.Currency, companyCurrency)).Distinct())
        {
            toInvoiceCurrency[currency] = await exchangeService.GetExchangeRateAsync(
                currency, invoiceCurrency, invoiceDate, throwOnMissing: true);
        }

        var billed = logs.Select(l => new
        {
            l.Timesheet,
            l.Detail,
            Rate = Math.Round(l.Detail.BillingRate
                * toInvoiceCurrency[FirstFilled(l.Timesheet.Currency, companyCurrency)], 4),
        }).ToList();

        var projectIds = logs.Select(l => l.Detail.ProjectId).Distinct().ToList();
        var invoice = await LazyServiceProvider.LazyGetRequiredService<Sales.ISalesInvoiceAppService>()
            .CreateAsync(new Sales.CreateSalesInvoiceDto
            {
                CompanyId = input.CompanyId,
                CustomerId = input.CustomerId,
                IssueDate = invoiceDate,
                FromDate = logs.Min(l => l.Detail.FromTime).Date,
                ToDate = logs.Max(l => l.Detail.FromTime).Date,
                CurrencyCode = invoiceCurrency,
                ProjectId = input.ProjectId ?? (projectIds.Count == 1 ? projectIds[0] : null),
                Items = billed
                    .GroupBy(b => new { b.Detail.ActivityType, b.Rate })
                    .Select(g => new Sales.CreateSalesInvoiceItemDto
                    {
                        ItemId = input.ItemId,
                        Description = $"{item.ItemName} - {g.Key.ActivityType}",
                        Quantity = g.Sum(b => b.Detail.BillingHours),
                        UnitPrice = g.Key.Rate,
                        Uom = FirstFilled(item.Uom, "Unit"),
                    })
                    .ToList(),
            });

        var invoiceTimesheetRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesInvoiceTimesheet, Guid>>();
        await invoiceTimesheetRepo.InsertManyAsync(billed.Select(b => new SalesInvoiceTimesheet(
            GuidGenerator.Create(), invoice.Id, b.Timesheet.Id, b.Detail.Id, b.Detail.ActivityType,
            b.Detail.Description, b.Detail.BillingHours, Math.Round(b.Rate * b.Detail.BillingHours, 2))), autoSave: true);

        return new TimesheetBillingResultDto
        {
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            TotalHours = billed.Sum(b => b.Detail.BillingHours),
            TotalAmount = invoice.GrandTotal,
            DetailCount = billed.Count,
        };
    }

    private static string FirstFilled(params string?[] values) => values.First(v => !string.IsNullOrWhiteSpace(v))!;

    /// <summary>
    /// Unbilled billable hours per activity type. Uses the same selection as
    /// <see cref="CreateInvoiceFromTimesheetsAsync"/>, so the preview shows what will be invoiced. The date range
    /// compares From Time, which keeps shifts ending after midnight (ERPNext PR #58355 / commit 7149df398a).
    /// </summary>
    public async Task<List<UnbilledTimesheetSummaryDto>> GetUnbilledSummaryAsync(
        Guid companyId,
        Guid? projectId,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        Guid? customerId = null)
    {
        var logs = await BillingService.GetUnbilledLogsAsync(
            companyId, customerId, projectId, fromDate: fromDate, toDate: toDate);

        return logs
            .GroupBy(l => l.Detail.ActivityType)
            .Select(g => new UnbilledTimesheetSummaryDto
            {
                ActivityType = g.Key,
                TotalHours = g.Sum(l => l.Detail.BillingHours),
                TotalAmount = g.Sum(l => l.Timesheet.ToCompanyCurrency(l.Detail.BillingAmount)),
                EntryCount = g.Count(),
            })
            .OrderBy(s => s.ActivityType)
            .ToList();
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
                BillingAmount = Math.Round(g.Sum(x => x.Timesheet.ToCompanyCurrency(x.Detail.BillingAmount)), 2),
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

