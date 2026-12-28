using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using MyERP.Inventory.Entities;
using MyERP.Maintenance.DomainServices;
using MyERP.Maintenance.Entities;
using MyERP.Permissions;
using MyERP.Sales.Entities;

namespace MyERP.Maintenance;

[Authorize(MyERPPermissions.MaintenanceSchedules.Default)]
public class MaintenanceScheduleAppService : ApplicationService, IMaintenanceScheduleAppService
{
    private readonly IRepository<MaintenanceSchedule, Guid> _repository;

    public MaintenanceScheduleAppService(IRepository<MaintenanceSchedule, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<MaintenanceScheduleDto> GetAsync(Guid id)
    {
        return await MapToDtoAsync(await _repository.GetAsync(id));
    }

    public async Task<PagedResultDto<MaintenanceScheduleDto>> GetListAsync(GetMaintenanceScheduleListDto input)
    {
        var queryable = await _repository.GetQueryableAsync();
        queryable = queryable
            .WhereIf(input.CompanyId.HasValue, s => s.CompanyId == input.CompanyId!.Value)
            .WhereIf(input.CustomerId.HasValue, s => s.CustomerId == input.CustomerId!.Value)
            .WhereIf(input.ItemId.HasValue, s => s.Items.Any(i => i.ItemId == input.ItemId!.Value))
            .WhereIf(input.Status.HasValue, s => (int)s.Status == input.Status!.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var term = input.Filter.Trim().ToLower();
            var customers = await LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>().GetQueryableAsync();
            var items = await LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>().GetQueryableAsync();
            var orders = await LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>().GetQueryableAsync();

            var customerIds = customers.Where(c => c.Name.ToLower().Contains(term)).Select(c => c.Id);
            var itemIds = items.Where(i => i.ItemCode.ToLower().Contains(term) || i.ItemName.ToLower().Contains(term)).Select(i => i.Id);
            var orderIds = orders.Where(o => o.OrderNumber.ToLower().Contains(term)).Select(o => o.Id);

            queryable = queryable.Where(s =>
                (s.CustomerId != null && customerIds.Contains(s.CustomerId.Value))
                || (s.SalesOrderId != null && orderIds.Contains(s.SalesOrderId.Value))
                || s.Items.Any(i => itemIds.Contains(i.ItemId) || i.Periodicity.ToLower().Contains(term)));
        }

        var totalCount = queryable.Count();
        var schedules = queryable
            .OrderByDescending(s => s.CreationTime)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        return new PagedResultDto<MaintenanceScheduleDto>(totalCount, await MapToDtosAsync(schedules));
    }

    [Authorize(MyERPPermissions.MaintenanceSchedules.Create)]
    public async Task<MaintenanceScheduleDto> CreateAsync(CreateMaintenanceScheduleDto input)
    {
        ValidateItemTerms(input.Items);
        await ValidateReferencesAsync(input.CompanyId, input);

        var first = input.Items[0];
        var entity = new MaintenanceSchedule(
            GuidGenerator.Create(), input.CompanyId,
            first.StartDate, first.EndDate,
            first.Periodicity.ToString(), CurrentTenant.Id)
        {
            CustomerId = NullIfEmpty(input.CustomerId),
            SalesOrderId = NullIfEmpty(input.SalesOrderId),
        };
        entity.SetItems(BuildItems(entity.Id, input.Items));

        var generator = LazyServiceProvider.LazyGetRequiredService<MaintenanceScheduleGenerator>();
        await generator.GenerateAsync(entity);

        await _repository.InsertAsync(entity, autoSave: true);
        await LogActivityAsync(entity, "Created", "Draft", "Draft", "created");

        return await MapToDtoAsync(entity);
    }

    [Authorize(MyERPPermissions.MaintenanceSchedules.Edit)]
    public async Task<MaintenanceScheduleDto> UpdateAsync(Guid id, CreateMaintenanceScheduleDto input)
    {
        var entity = await _repository.GetAsync(id);
        entity.EnsureDraft();

        ValidateItemTerms(input.Items);
        await ValidateReferencesAsync(entity.CompanyId, input, entity.Id);

        entity.CustomerId = NullIfEmpty(input.CustomerId);
        entity.SalesOrderId = NullIfEmpty(input.SalesOrderId);

        if (entity.SetItems(BuildItems(entity.Id, input.Items)) || entity.Details.Count == 0)
        {
            var generator = LazyServiceProvider.LazyGetRequiredService<MaintenanceScheduleGenerator>();
            await generator.GenerateAsync(entity);
        }

        await _repository.UpdateAsync(entity, autoSave: true);
        await LogActivityAsync(entity, "Updated", "Draft", "Draft", "updated");

        return await MapToDtoAsync(entity);
    }

    private static Guid? NullIfEmpty(Guid? id) => id == Guid.Empty ? null : id;

    private static void ValidateItemTerms(List<CreateMaintenanceScheduleItemDto>? items)
    {
        if (items == null || items.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        foreach (var item in items)
        {
            MaintenanceSchedule.ValidateEndDateVisits(
                item.StartDate, item.EndDate, item.Periodicity.ToString(), ResolveNoOfVisits(item));
        }
    }

    private static int ResolveNoOfVisits(CreateMaintenanceScheduleItemDto item) =>
        item.NoOfVisits is > 0
            ? item.NoOfVisits.Value
            : MaintenanceSchedule.ComputeNoOfVisits(item.StartDate, item.EndDate, item.Periodicity.ToString());

    private List<MaintenanceScheduleItem> BuildItems(Guid scheduleId, List<CreateMaintenanceScheduleItemDto> items) =>
        items.Select(i => new MaintenanceScheduleItem(
            GuidGenerator.Create(), scheduleId, i.ItemId,
            i.StartDate, i.EndDate, i.Periodicity.ToString(), ResolveNoOfVisits(i),
            NullIfEmpty(i.SerialNoId), NullIfEmpty(i.SalesPersonId))).ToList();

    private async Task ValidateReferencesAsync(Guid companyId, CreateMaintenanceScheduleDto input, Guid? scheduleId = null)
    {
        var customerId = NullIfEmpty(input.CustomerId);
        if (customerId.HasValue)
        {
            var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var customer = await customerRepo.FindAsync(customerId.Value);
            if (customer != null && customer.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("customerCompany", customer.CompanyId)
                    .WithData("scheduleCompany", companyId);
            }
        }

        var salesOrderId = NullIfEmpty(input.SalesOrderId);
        if (salesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(salesOrderId.Value);
            if (so != null && so.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("salesOrderCompany", so.CompanyId)
                    .WithData("scheduleCompany", companyId);
            }

            await MaintenanceParityHelper.ValidateNoDuplicateSubmittedScheduleForSalesOrderAsync(_repository, salesOrderId, scheduleId);
        }

        var itemIds = input.Items.Select(i => i.ItemId).Distinct().ToArray();
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        await itemValidation.ValidateItemsForTransactionAsync(itemIds);

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "MaintenanceSchedule", companyId,
            itemIds: itemIds,
            customerIds: customerId.HasValue ? new[] { customerId.Value } : null);
    }

    [Authorize(MyERPPermissions.MaintenanceSchedules.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.Status != MaintenanceScheduleStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft Maintenance Schedules can be deleted.");
        }

        await _repository.DeleteAsync(entity);
    }

    [Authorize(MyERPPermissions.MaintenanceSchedules.Edit)]
    public async Task<MaintenanceScheduleDto> GenerateScheduleAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.Status != MaintenanceScheduleStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Schedule can only be generated for Draft Maintenance Schedules.");
        }

        var generator = LazyServiceProvider.LazyGetRequiredService<MaintenanceScheduleGenerator>();
        var noOfVisits = await generator.GenerateAsync(entity);

        await _repository.UpdateAsync(entity, autoSave: true);

        await LogActivityAsync(entity, "ScheduleGenerated", "Draft", "Draft", $"generated {noOfVisits} visits");

        return await MapToDtoAsync(entity);
    }

    [Authorize(MyERPPermissions.MaintenanceSchedules.Submit)]
    public async Task<MaintenanceScheduleDto> SubmitAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        entity.EnsureDraft();
        if (entity.Details.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please click on 'Generate Schedule' to generate scheduled visits before submitting.");
        }

        await MaintenanceParityHelper.ValidateNoDuplicateSubmittedScheduleForSalesOrderAsync(_repository, entity.SalesOrderId, entity.Id);

        var serialNoRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
        var ownershipWarning = await MaintenanceParityHelper.ValidateAndApplySerialNosOnScheduleSubmitAsync(serialNoRepo, entity);

        entity.Submit();
        await _repository.UpdateAsync(entity, autoSave: true);

        await LogActivityAsync(entity, "Submitted", "Draft", "Submitted", "submitted");

        return await MapToDtoAsync(entity, ownershipWarning);
    }

    [Authorize(MyERPPermissions.MaintenanceSchedules.Submit)]
    public async Task<MaintenanceScheduleDto> CancelAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var previousStatus = entity.Status.ToString();

        var visitRepo = LazyServiceProvider?.LazyGetService<IRepository<MaintenanceVisit, Guid>>();
        await MaintenanceParityHelper.EnsureNoSubmittedVisitsBeforeScheduleCancelAsync(visitRepo, id);

        entity.Cancel();
        await _repository.UpdateAsync(entity, autoSave: true);

        var serialNoRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
        await MaintenanceParityHelper.RestoreSerialNoAmcOnScheduleCancelAsync(serialNoRepo, _repository, entity);

        await LogActivityAsync(entity, "Cancelled", previousStatus, "Cancelled", "cancelled");

        return await MapToDtoAsync(entity);
    }

    /// <summary>
    /// Creates a pre-populated draft Maintenance Visit DTO from a submitted Maintenance Schedule (Gotcha #6009).
    /// </summary>
    public async Task<CreateMaintenanceVisitDto> MakeMaintenanceVisitAsync(Guid id, MakeMaintenanceVisitInput? input = null)
    {
        var schedule = await _repository.GetAsync(id);
        if (schedule.Status != MaintenanceScheduleStatus.Submitted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Maintenance visits can only be generated from submitted Maintenance Schedules.");
        }

        MaintenanceScheduleDetail? targetDetail = null;
        if (input?.ScheduleDetailId.HasValue == true)
        {
            targetDetail = schedule.Details.FirstOrDefault(d => d.Id == input.ScheduleDetailId.Value);
            if (targetDetail == null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Selected schedule row does not belong to this Maintenance Schedule.");
            }
            if (targetDetail.IsCompleted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot create a Maintenance Visit for a schedule row that is already Fully Completed.");
            }
        }
        else
        {
            targetDetail = schedule.Details.Where(d => !d.IsCompleted).OrderBy(d => d.ScheduledDate).FirstOrDefault();
        }

        var visitDate = input?.VisitDate
            ?? targetDetail?.ScheduledDate
            ?? DateTime.UtcNow;

        var result = new CreateMaintenanceVisitDto
        {
            CompanyId = schedule.CompanyId,
            CustomerId = schedule.CustomerId ?? Guid.Empty,
            VisitDate = visitDate,
            MaintenanceType = input?.MaintenanceType ?? 0, // 0 = Scheduled
            MaintenanceScheduleId = schedule.Id,
            MaintenanceScheduleDetailId = targetDetail?.Id,
            Purposes = new List<CreateMaintenanceVisitPurposeDto>
            {
                new()
                {
                    ItemId = targetDetail?.ItemId ?? schedule.ItemId ?? Guid.Empty,
                    SerialNoId = targetDetail?.ItemId != null ? targetDetail.SerialNoId : schedule.SerialNoId,
                    ServicePersonId = targetDetail?.ItemId != null ? targetDetail.SalesPersonId : schedule.SalesPersonId,
                    MaintenanceScheduleDetailId = targetDetail?.Id,
                    WorkDone = targetDetail != null
                        ? $"Scheduled visit on {targetDetail.ScheduledDate:yyyy-MM-dd}"
                        : "Preventive maintenance visit",
                    Status = 0 // Pending
                }
            }
        };

        return result;
    }

    /// <summary>
    /// Creates a draft Maintenance Schedule DTO pre-populated from a submitted Sales Order (Gotcha #6009).
    /// </summary>
    [Authorize(MyERPPermissions.MaintenanceSchedules.Create)]
    public async Task<CreateMaintenanceScheduleDto> CreateFromSalesOrderAsync(Guid salesOrderId)
    {
        var salesOrderRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        var soQuery = await salesOrderRepo.WithDetailsAsync(so => so.Items);
        var so = soQuery.FirstOrDefault(s => s.Id == salesOrderId);
        if (so == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound);
        }

        if (so.Status == Core.DocumentStatus.Draft
            || so.Status == Core.DocumentStatus.Cancelled
            || so.Status == Core.DocumentStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Sales Order '{so.OrderNumber}' must be submitted to create Maintenance Schedule.");
        }

        await MaintenanceParityHelper.ValidateNoDuplicateSubmittedScheduleForSalesOrderAsync(_repository, salesOrderId);

        var startDate = DateTime.UtcNow.Date;
        var endDate = startDate.AddYears(1);

        var result = new CreateMaintenanceScheduleDto
        {
            CompanyId = so.CompanyId,
            CustomerId = so.CustomerId,
            SalesOrderId = so.Id,
            Items = so.Items.Select(item => new CreateMaintenanceScheduleItemDto
            {
                ItemId = item.ItemId,
                StartDate = startDate,
                EndDate = endDate,
                Periodicity = MaintenancePeriodicity.Quarterly,
                NoOfVisits = 4
            }).ToList()
        };

        return result;
    }

    /// <summary>
    /// Computes summary metrics for the given Maintenance Schedule (Gotcha #6009).
    /// </summary>
    public async Task<MaintenanceScheduleSummaryDto> GetSummaryAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var total = entity.Details.Count;
        var completed = entity.Details.Count(d => d.IsCompleted);
        var pending = total - completed;
        var percent = total > 0 ? Math.Round((decimal)completed / total * 100m, 2) : 0m;
        var nextDate = entity.Details
            .Where(d => !d.IsCompleted && d.ScheduledDate >= DateTime.UtcNow.Date)
            .OrderBy(d => d.ScheduledDate)
            .Select(d => (DateTime?)d.ScheduledDate)
            .FirstOrDefault();

        return new MaintenanceScheduleSummaryDto
        {
            ScheduleId = entity.Id,
            TotalVisits = total,
            CompletedVisits = completed,
            PendingVisits = pending,
            CompletionPercentage = percent,
            NextScheduledDate = nextDate
        };
    }

    private async Task LogActivityAsync(MaintenanceSchedule entity, string action, string fromStatus, string toStatus, string message)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null)
        {
            return;
        }

        var number = GetScheduleNumber(entity.Id);
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "MaintenanceSchedule", entity.Id,
            action, entity.CompanyId,
            number, fromStatus, toStatus, CurrentUser.Id,
            $"Maintenance Schedule {number} {message}", CurrentTenant.Id));
    }

    /// <summary>
    /// Uses the random middle of the id: ids are sequential, so schedules created within the same
    /// minute share their timestamp part, which sits at the start or the end depending on the database.
    /// </summary>
    internal static string GetScheduleNumber(Guid id) => $"MS-{id.ToString("N")[12..20].ToUpper()}";

    private async Task<MaintenanceScheduleDto> MapToDtoAsync(MaintenanceSchedule entity, string? ownershipWarning = null)
    {
        var dto = (await MapToDtosAsync(new List<MaintenanceSchedule> { entity }))[0];
        dto.SerialNoOwnershipWarning = ownershipWarning;
        return dto;
    }

    private async Task<List<MaintenanceScheduleDto>> MapToDtosAsync(List<MaintenanceSchedule> schedules)
    {
        var customers = await MaintenanceParityHelper.LoadLookupAsync(
            LazyServiceProvider?.LazyGetService<IRepository<Customer, Guid>>(),
            schedules.Select(s => s.CustomerId),
            c => new MaintenanceParityHelper.LookupRow<string> { Id = c.Id, Value = c.Name });
        var orders = await MaintenanceParityHelper.LoadLookupAsync(
            LazyServiceProvider?.LazyGetService<IRepository<SalesOrder, Guid>>(),
            schedules.Select(s => s.SalesOrderId),
            o => new MaintenanceParityHelper.LookupRow<string> { Id = o.Id, Value = o.OrderNumber });
        var items = await MaintenanceParityHelper.LoadLookupAsync(
            LazyServiceProvider?.LazyGetService<IRepository<Item, Guid>>(),
            schedules.SelectMany(s => s.Items.Select(i => (Guid?)i.ItemId).Concat(s.Details.Select(d => d.ItemId))),
            i => new MaintenanceParityHelper.LookupRow<ItemLabel> { Id = i.Id, Value = new ItemLabel { Code = i.ItemCode, Name = i.ItemName } });
        var serials = await MaintenanceParityHelper.LoadLookupAsync(
            LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>(),
            schedules.SelectMany(s => s.Items.Select(i => i.SerialNoId).Concat(s.Details.Select(d => d.SerialNoId))),
            n => new MaintenanceParityHelper.LookupRow<string> { Id = n.Id, Value = n.SerialNumber });
        var salesPersons = await MaintenanceParityHelper.LoadLookupAsync(
            LazyServiceProvider?.LazyGetService<IRepository<SalesPerson, Guid>>(),
            schedules.SelectMany(s => s.Items.Select(i => i.SalesPersonId).Concat(s.Details.Select(d => d.SalesPersonId))),
            p => new MaintenanceParityHelper.LookupRow<string> { Id = p.Id, Value = p.Name });

        return schedules.Select(entity => new MaintenanceScheduleDto
        {
            Id = entity.Id,
            CompanyId = entity.CompanyId,
            ScheduleNumber = GetScheduleNumber(entity.Id),
            CustomerId = entity.CustomerId,
            CustomerName = Find(customers, entity.CustomerId),
            SalesOrderId = entity.SalesOrderId,
            SalesOrderNumber = Find(orders, entity.SalesOrderId),
            Status = (int)entity.Status,
            StartDate = entity.StartDate,
            EndDate = entity.EndDate,
            TotalVisits = entity.Details.Count,
            CompletedVisits = entity.Details.Count(d => d.IsCompleted),
            Items = entity.Items.OrderBy(i => i.RowNo).Select(i => new MaintenanceScheduleItemDto
            {
                Id = i.Id,
                ItemId = i.ItemId,
                ItemCode = Find(items, i.ItemId)?.Code,
                ItemName = Find(items, i.ItemId)?.Name,
                SerialNoId = i.SerialNoId,
                SerialNumber = Find(serials, i.SerialNoId),
                SalesPersonId = i.SalesPersonId,
                SalesPersonName = Find(salesPersons, i.SalesPersonId),
                StartDate = i.StartDate,
                EndDate = i.EndDate,
                NoOfVisits = i.NoOfVisits,
                Periodicity = MaintenanceParityHelper.ParsePeriodicityEnumValue(i.Periodicity),
            }).ToList(),
            ScheduleDetails = entity.Details.OrderBy(d => d.ScheduledDate).Select(d => new MaintenanceScheduleDetailDto
            {
                Id = d.Id,
                MaintenanceScheduleItemId = d.MaintenanceScheduleItemId,
                ItemId = d.ItemId,
                ItemCode = Find(items, d.ItemId)?.Code,
                ItemName = Find(items, d.ItemId)?.Name,
                SerialNoId = d.SerialNoId,
                SerialNumber = Find(serials, d.SerialNoId),
                ScheduledDate = d.ScheduledDate,
                ActualDate = d.ActualDate,
                SalesPersonId = d.SalesPersonId,
                SalesPersonName = Find(salesPersons, d.SalesPersonId),
                Status = d.IsCompleted ? 1 : (string.Equals(d.CompletionStatus, "Partially Completed", StringComparison.OrdinalIgnoreCase) ? 2 : 0),
                CompletionStatus = d.CompletionStatus,
            }).ToList(),
        }).ToList();
    }

    private static TValue? Find<TValue>(Dictionary<Guid, TValue> lookup, Guid? id) where TValue : class =>
        id.HasValue && lookup.TryGetValue(id.Value, out var value) ? value : null;

    private sealed class ItemLabel
    {
        public string Code { get; init; } = null!;
        public string Name { get; init; } = null!;
    }
}
