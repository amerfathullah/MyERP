using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Manufacturing;

[Authorize(MyERPPermissions.Manufacturing.Default)]
public class DowntimeEntryAppService : ApplicationService, IDowntimeEntryAppService
{
    private readonly IRepository<DowntimeEntry, Guid> _repository;

    public DowntimeEntryAppService(IRepository<DowntimeEntry, Guid> repository) => _repository = repository;

    public async Task<PagedResultDto<DowntimeEntryDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DateRangeInvalid)
                .WithData("detail", "From Date cannot be greater than To Date.");
        }

        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(d => d.CompanyId == input.CompanyId.Value);
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            query = query.Where(d => d.ToTime > fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            query = query.Where(d => d.FromTime < toDateExclusive);
        }

        var totalCount = query.Count();
        var items = query.OrderByDescending(d => d.FromTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<DowntimeEntryDto>(totalCount, items.Select(ObjectMapper.Map<DowntimeEntry, DowntimeEntryDto>).ToList());
    }

    public async Task<DowntimeEntryDto> GetAsync(Guid id)
    {
        var entry = await _repository.GetAsync(id);
        return ObjectMapper.Map<DowntimeEntry, DowntimeEntryDto>(entry);
    }

    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<DowntimeEntryDto> CreateAsync(CreateUpdateDowntimeEntryDto input)
    {
        ValidateRequiredReferences(input);

        if (input.ToTime <= input.FromTime)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DowntimeEntryToTimeBeforeFromTime);
        }

        await ValidateNoWorkstationOverlapAsync(input.WorkstationId, input.FromTime, input.ToTime);

        var entry = new DowntimeEntry(GuidGenerator.Create(), input.CompanyId, input.WorkstationId,
            input.OperatorId, input.FromTime, input.ToTime, input.StopReason, CurrentTenant.Id)
        {
            Remarks = input.Remarks,
        };
        await _repository.InsertAsync(entry);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "DowntimeEntry", entry.Id,
                "Created", entry.CompanyId,
                entry.Id.ToString()[..8], "Draft", "Active", CurrentUser.Id,
                $"Downtime entry created ({entry.DowntimeMinutes} mins, Reason: {entry.StopReason})", CurrentTenant.Id));
        }

        return ObjectMapper.Map<DowntimeEntry, DowntimeEntryDto>(entry);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<DowntimeEntryDto> UpdateAsync(Guid id, CreateUpdateDowntimeEntryDto input)
    {
        ValidateRequiredReferences(input);

        if (input.ToTime <= input.FromTime)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DowntimeEntryToTimeBeforeFromTime);
        }

        await ValidateNoWorkstationOverlapAsync(input.WorkstationId, input.FromTime, input.ToTime, id);

        var entry = await _repository.GetAsync(id);
        entry.WorkstationId = input.WorkstationId;
        entry.OperatorId = input.OperatorId;
        entry.SetTimeRange(input.FromTime, input.ToTime);
        entry.SetStopReason(input.StopReason);
        entry.Remarks = input.Remarks;
        await _repository.UpdateAsync(entry);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "DowntimeEntry", entry.Id,
                "Updated", entry.CompanyId,
                entry.Id.ToString()[..8], "Active", "Active", CurrentUser.Id,
                $"Downtime entry updated ({entry.DowntimeMinutes} mins)", CurrentTenant.Id));
        }

        return ObjectMapper.Map<DowntimeEntry, DowntimeEntryDto>(entry);
    }

    private static void ValidateRequiredReferences(CreateUpdateDowntimeEntryDto input)
    {
        if (input.WorkstationId == Guid.Empty)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", nameof(input.WorkstationId))
                .WithData("detail", "Workstation is required.");
        }

        if (input.OperatorId == Guid.Empty)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", nameof(input.OperatorId))
                .WithData("detail", "Operator is required.");
        }
    }

    [Authorize(MyERPPermissions.Manufacturing.Delete)]
    public async Task DeleteAsync(Guid id) => await _repository.DeleteAsync(id);

    /// <summary>
    /// Validates that no existing Downtime Entry for the same workstation overlaps [fromTime, toTime].
    /// Per ERPNext PR #60521 (commit ac17534232).
    /// </summary>
    private async Task ValidateNoWorkstationOverlapAsync(Guid workstationId, DateTime fromTime, DateTime toTime, Guid? excludeId = null)
    {
        var query = await _repository.GetQueryableAsync();
        if (query == null) return;

        var overlapping = query.FirstOrDefault(d =>
            d.WorkstationId == workstationId
            && (!excludeId.HasValue || d.Id != excludeId.Value)
            && d.FromTime < toTime
            && d.ToTime > fromTime);

        if (overlapping != null)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("workstationId", workstationId)
                .WithData("overlappingEntryId", overlapping.Id)
                .WithData("detail", "Downtime Entry overlaps with an existing downtime entry for this workstation.");
        }
    }
}
