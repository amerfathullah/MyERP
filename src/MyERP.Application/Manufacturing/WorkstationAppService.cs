using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Manufacturing;

[Authorize(MyERPPermissions.Manufacturing.Default)]
[RemoteService(false)]
public class WorkstationAppService : ApplicationService, IWorkstationAppService
{
    private readonly IRepository<Workstation, Guid> _repository;
    private readonly IRepository<WorkstationType, Guid> _typeRepository;

    public WorkstationAppService(IRepository<Workstation, Guid> repository, IRepository<WorkstationType, Guid> typeRepository)
    {
        _repository = repository;
        _typeRepository = typeRepository;
    }

    public async Task<WorkstationDto> GetAsync(Guid id)
    {
        var ws = await _repository.GetAsync(id);
        return ObjectMapper.Map<Workstation, WorkstationDto>(ws);
    }

    public async Task<PagedResultDto<WorkstationDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();

        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(x => x.Name.Contains(f) ||
                                     (x.WorkstationType != null && x.WorkstationType.Contains(f)));
        }

        var count = query.Count();
        var items = query.OrderBy(x => x.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<WorkstationDto>(count, items.Select(ObjectMapper.Map<Workstation, WorkstationDto>).ToList());
    }

    private async Task<Guid?> GetDefaultHolidayListIdAsync(Guid companyId)
    {
        var holidayListRepo = LazyServiceProvider?.LazyGetService<IRepository<HumanResources.Entities.HolidayList, Guid>>();
        if (holidayListRepo == null)
            return null;

        var query = await holidayListRepo.GetQueryableAsync();
        return query
            .Where(hl => hl.CompanyId == companyId && hl.IsDefault)
            .OrderByDescending(hl => hl.Year)
            .Select(hl => (Guid?)hl.Id)
            .FirstOrDefault();
    }

    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<WorkstationDto> CreateAsync(CreateWorkstationDto input)
    {
        if (input.ProductionCapacity < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "ProductionCapacity");
        }

        var ws = new Workstation(GuidGenerator.Create(), input.CompanyId, input.Name, CurrentTenant.Id)
        {
            WorkstationType = input.WorkstationType,
            WorkstationTypeId = input.WorkstationTypeId,
            ProductionCapacity = input.ProductionCapacity,
            Description = input.Description,
        };

        // Per ERPNext PR #70603 (workstation.py before_insert): default workstation holiday list to company default
        if (!ws.HolidayListId.HasValue)
        {
            ws.HolidayListId = await GetDefaultHolidayListIdAsync(input.CompanyId);
        }

        var costs = input.Costs.Select(c => (c.Component, c.OperatingCost));
        if (input.WorkstationTypeId.HasValue)
        {
            var type = await _typeRepository.GetAsync(input.WorkstationTypeId.Value);
            ws.WorkstationType = type.Name;
            costs = type.Costs.Select(c => (c.OperatingComponent, c.OperatingCost));
        }
        ws.ReplaceCosts(costs);
        if (input.WorkingHours != null && input.WorkingHours.Length > 0)
        {
            ws.ReplaceWorkingHours(input.WorkingHours.Select(w => (w.DayOfWeek, w.StartTime, w.EndTime, w.IsEnabled)));
        }
        await _repository.InsertAsync(ws);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Workstation", ws.Id,
            "Created", ws.CompanyId,
            ws.Name, "Draft", "Active", CurrentUser.Id,
            $"Workstation '{ws.Name}' created (Capacity: {ws.ProductionCapacity})", CurrentTenant.Id));

        return ObjectMapper.Map<Workstation, WorkstationDto>(ws);
    }

    /// <summary>
    /// Updates workstation settings. When hour rate changes, cascades the new rate
    /// to all BOM Operations referencing this workstation (per PR eb9afa40ea).
    /// ERPNext: workstation.update_bom_operation() sets both hour_rate AND operating_cost.
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<WorkstationDto> UpdateAsync(Guid id, CreateWorkstationDto input)
    {
        if (input.ProductionCapacity < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "ProductionCapacity");
        }

        var ws = await _repository.GetAsync(id);
        var previousHourRate = ws.HourRate;
        var typeChanged = ws.WorkstationTypeId != input.WorkstationTypeId;

        ws.Name = input.Name;
        ws.WorkstationType = input.WorkstationType;
        ws.WorkstationTypeId = input.WorkstationTypeId;
        ws.ProductionCapacity = input.ProductionCapacity;
        ws.Description = input.Description;

        // Per ERPNext workstation.py: costs are only re-copied from the WorkstationType
        // when the link itself changes — once assigned, the copy is a local, independently
        // editable snapshot, not a live binding.
        if (typeChanged && input.WorkstationTypeId.HasValue)
        {
            var type = await _typeRepository.GetAsync(input.WorkstationTypeId.Value);
            ws.WorkstationType = type.Name;
            ws.ReplaceCosts(type.Costs.Select(c => (c.OperatingComponent, c.OperatingCost)));
        }
        else
        {
            ws.ReplaceCosts(input.Costs.Select(c => (c.Component, c.OperatingCost)));
        }

        if (input.WorkingHours != null)
        {
            ws.ReplaceWorkingHours(input.WorkingHours.Select(w => (w.DayOfWeek, w.StartTime, w.EndTime, w.IsEnabled)));
        }

        await _repository.UpdateAsync(ws);

        // Per upstream PR eb9afa40ea: propagate hour_rate + operating_cost to BOM Operations
        if (ws.HourRate != previousHourRate)
        {
            await PropagateHourRateToBomOperationsAsync(ws.Id, ws.HourRate);
        }

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Workstation", ws.Id,
            "Updated", ws.CompanyId,
            ws.Name, "Active", "Active", CurrentUser.Id,
            $"Workstation '{ws.Name}' updated", CurrentTenant.Id));

        return ObjectMapper.Map<Workstation, WorkstationDto>(ws);
    }

    /// <summary>
    /// When workstation hour_rate changes, updates all BOM Operations that reference
    /// this workstation with: hour_rate = new rate, operating_cost = rate * time_in_mins / 60.
    /// Per ERPNext workstation.py update_bom_operation() + PR eb9afa40ea fix.
    /// </summary>
    private async Task PropagateHourRateToBomOperationsAsync(Guid workstationId, decimal newHourRate)
    {
        var bomOpRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BomOperation, Guid>>();
        var query = await bomOpRepo.GetQueryableAsync();
        var affectedOps = query.Where(op => op.WorkstationId == workstationId).ToList();

        foreach (var op in affectedOps)
        {
            op.CalculateCost(newHourRate);
        }

        if (affectedOps.Count > 0)
        {
            Logger.LogInformation(
                "Propagated hour rate {Rate} to {Count} BOM operations for workstation {WsId}",
                newHourRate, affectedOps.Count, workstationId);
        }
    }

    public async Task<List<WorkstationUtilizationDto>> GetCapacityUtilizationAsync(Guid? companyId)
    {
        var wsQuery = await _repository.GetQueryableAsync();
        if (companyId.HasValue)
            wsQuery = wsQuery.Where(w => w.CompanyId == companyId.Value);
        var workstations = wsQuery.Where(w => w.IsActive).OrderBy(w => w.Name).ToList();

        if (workstations.Count == 0)
            return new List<WorkstationUtilizationDto>();

        var jcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
        var jcQuery = await jcRepo.GetQueryableAsync();
        var activeJcs = jcQuery.Where(jc => jc.Status == JobCardStatus.Open || jc.Status == JobCardStatus.WorkInProgress).ToList();

        var wsIds = workstations.Select(w => w.Id).ToHashSet();
        var relevantJcs = activeJcs.Where(jc => jc.WorkstationId.HasValue && wsIds.Contains(jc.WorkstationId.Value)).ToList();

        var jcsByWorkstation = relevantJcs.GroupBy(jc => jc.WorkstationId!.Value).ToDictionary(g => g.Key, g => g.ToList());

        var result = new List<WorkstationUtilizationDto>();
        foreach (var ws in workstations)
        {
            var dto = new WorkstationUtilizationDto
            {
                WorkstationId = ws.Id,
                WorkstationName = ws.Name,
                WorkstationType = ws.WorkstationType,
                ProductionCapacity = ws.ProductionCapacity,
            };

            if (jcsByWorkstation.TryGetValue(ws.Id, out var wsJobs))
            {
                dto.ActiveJobCards = wsJobs.Count;
                dto.TotalPlannedMinutes = wsJobs.Sum(j => j.PlannedTimeInMins);
                dto.TotalActualMinutes = wsJobs.Sum(j => j.TotalTimeInMins);
                dto.UtilizationPercent = ws.ProductionCapacity > 0
                    ? Math.Min(100, Math.Round((decimal)wsJobs.Count / ws.ProductionCapacity * 100, 0))
                    : 0;
                dto.Status = dto.UtilizationPercent >= 100 ? "Full" : "Active";
                dto.ActiveJobs = wsJobs.Select(jc => new ActiveJobOnWorkstationDto
                {
                    JobCardId = jc.Id,
                    ForQuantity = jc.ForQuantity,
                    CompletedQty = jc.CompletedQty,
                    PlannedTimeInMins = jc.PlannedTimeInMins,
                    ActualTimeInMins = jc.TotalTimeInMins,
                    Status = (int)jc.Status,
                }).ToList();
            }
            else
            {
                dto.Status = "Idle";
            }

            result.Add(dto);
        }

        return result;
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<JobCardDto> StartJobAsync(Guid workstationId, StartWorkstationJobDto input)
    {
        var ws = await _repository.GetAsync(workstationId);
        var jcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
        var jc = await jcRepo.GetAsync(input.JobCardId, includeDetails: true);

        ValidateWorkstationJobCard(ws, jc);

        var fromTime = input.FromTime == default ? DateTime.UtcNow : input.FromTime;
        jc.StartTimeLog(fromTime);
        await jcRepo.UpdateAsync(jc);

        return ObjectMapper.Map<JobCard, JobCardDto>(jc);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<JobCardDto> CompleteJobAsync(Guid workstationId, CompleteWorkstationJobDto input)
    {
        var ws = await _repository.GetAsync(workstationId);
        var jcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
        var jc = await jcRepo.GetAsync(input.JobCardId, includeDetails: true);

        ValidateWorkstationJobCard(ws, jc);

        var toTime = input.ToTime == default ? DateTime.UtcNow : input.ToTime;
        var completedQty = input.CompletedQty > 0 ? input.CompletedQty : (jc.CompletedQty > 0 ? 0m : jc.ForQuantity);
        jc.CompleteTimeLogs(toTime, completedQty);
        await jcRepo.UpdateAsync(jc);

        var jcAppService = LazyServiceProvider.LazyGetRequiredService<IJobCardAppService>();
        return await jcAppService.CompleteAsync(jc.Id);
    }

    private static void ValidateWorkstationJobCard(Workstation ws, JobCard jc)
    {
        if (jc.Status is JobCardStatus.Completed or JobCardStatus.Cancelled)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.JobCardNotOpen)
                .WithData("jobCard", jc.Id);
        }

        if (jc.WorkstationId != ws.Id)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.JobCardWorkstationMismatch)
                .WithData("jobCard", jc.Id)
                .WithData("workstation", ws.Name);
        }
    }
}
