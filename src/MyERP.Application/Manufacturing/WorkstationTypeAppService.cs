using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Manufacturing;

[Authorize(MyERPPermissions.Manufacturing.Default)]
public class WorkstationTypeAppService : ApplicationService, IWorkstationTypeAppService
{
    private readonly IRepository<WorkstationType, Guid> _repository;
    private readonly IRepository<Workstation, Guid>? _workstationRepository;

    public WorkstationTypeAppService(IRepository<WorkstationType, Guid> repository)
        : this(repository, null)
    {
    }

    public WorkstationTypeAppService(
        IRepository<WorkstationType, Guid> repository,
        IRepository<Workstation, Guid>? workstationRepository)
    {
        _repository = repository;
        _workstationRepository = workstationRepository;
    }

    private async Task EnsureUniqueNameAsync(string name, Guid? excludeId = null)
    {
        var query = await _repository.GetQueryableAsync();
        if (query == null) return;

        var normalized = name.Trim().ToLowerInvariant();
        var duplicate = query.Any(t =>
            (!excludeId.HasValue || t.Id != excludeId.Value) &&
            t.Name.ToLower() == normalized);

        if (duplicate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("field", nameof(WorkstationType.Name))
                .WithData("value", name.Trim())
                .WithData("detail", $"Workstation Type '{name.Trim()}' already exists.");
        }
    }

    public async Task<WorkstationTypeDto> GetAsync(Guid id)
    {
        var type = await _repository.GetAsync(id);
        return ObjectMapper.Map<WorkstationType, WorkstationTypeDto>(type);
    }

    public async Task<PagedResultDto<WorkstationTypeDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var count = query.Count();
        var items = query.OrderBy(x => x.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<WorkstationTypeDto>(count, items.Select(ObjectMapper.Map<WorkstationType, WorkstationTypeDto>).ToList());
    }

    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<WorkstationTypeDto> CreateAsync(CreateWorkstationTypeDto input)
    {
        var trimmedName = Check.NotNullOrWhiteSpace(input.Name, nameof(input.Name), 200).Trim();
        await EnsureUniqueNameAsync(trimmedName);

        var type = new WorkstationType(GuidGenerator.Create(), trimmedName, CurrentTenant.Id)
        {
            Description = input.Description,
        };
        type.ReplaceCosts((input.Costs ?? []).Select(c => (c.Component, c.OperatingCost)));
        await _repository.InsertAsync(type);
        return ObjectMapper.Map<WorkstationType, WorkstationTypeDto>(type);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<WorkstationTypeDto> UpdateAsync(Guid id, CreateWorkstationTypeDto input)
    {
        var trimmedName = Check.NotNullOrWhiteSpace(input.Name, nameof(input.Name), 200).Trim();
        await EnsureUniqueNameAsync(trimmedName, id);

        var type = await _repository.GetAsync(id);
        var oldName = type.Name;
        var oldCosts = WorkstationType.BuildCostMap(type.Costs.Select(c => (c.OperatingComponent, c.OperatingCost)));

        type.SetName(trimmedName);
        type.Description = input.Description;
        type.ReplaceCosts((input.Costs ?? []).Select(c => (c.Component, c.OperatingCost)));
        await _repository.UpdateAsync(type);

        var newCosts = WorkstationType.BuildCostMap(type.Costs.Select(c => (c.OperatingComponent, c.OperatingCost)));
        var costsChanged = !WorkstationType.CostMapsEqual(oldCosts, newCosts);
        var nameChanged = !string.Equals(oldName, type.Name, StringComparison.Ordinal);

        if (costsChanged || nameChanged)
        {
            await PropagateUpdatesToLinkedWorkstationsAsync(type, oldCosts, costsChanged, nameChanged);
        }

        if (nameChanged)
        {
            await SyncLinkedOperationTypeNamesAsync(type);
        }

        return ObjectMapper.Map<WorkstationType, WorkstationTypeDto>(type);
    }

    /// <summary>
    /// Propagates updated operating costs to linked Workstations whose current cost snapshot
    /// still matches the previous WorkstationType cost map (leaving customized workstations untouched),
    /// per ERPNext workstation_type.py on_update() / update_workstation_costs().
    /// </summary>
    private async Task PropagateUpdatesToLinkedWorkstationsAsync(
        WorkstationType type,
        IReadOnlyDictionary<string, decimal> oldCosts,
        bool costsChanged,
        bool nameChanged)
    {
        var workstationRepo = _workstationRepository
            ?? LazyServiceProvider?.LazyGetService<IRepository<Workstation, Guid>>();
        if (workstationRepo == null) return;

        var wsQuery = await workstationRepo.GetQueryableAsync();
        if (wsQuery == null) return;

        var linked = wsQuery.Where(w => w.WorkstationTypeId == type.Id).ToList();
        if (linked.Count == 0) return;

        var updatedCosts = type.Costs.Select(c => (c.OperatingComponent, c.OperatingCost)).ToList();
        var rateChangedWorkstations = new List<(Guid WorkstationId, decimal NewHourRate)>();

        foreach (var ws in linked)
        {
            var modified = false;
            var previousHourRate = ws.HourRate;

            if (nameChanged)
            {
                ws.WorkstationType = type.Name;
                modified = true;
            }

            if (costsChanged)
            {
                var currentWsCosts = WorkstationType.BuildCostMap(
                    ws.Costs.Select(c => (c.OperatingComponent, c.OperatingCost)));
                if (WorkstationType.CostMapsEqual(currentWsCosts, oldCosts))
                {
                    ws.ReplaceCosts(updatedCosts);
                    modified = true;
                }
            }

            if (modified)
            {
                await workstationRepo.UpdateAsync(ws);
                if (ws.HourRate != previousHourRate)
                {
                    rateChangedWorkstations.Add((ws.Id, ws.HourRate));
                }
            }
        }

        if (rateChangedWorkstations.Count > 0)
        {
            await PropagateHourRatesToBomOperationsAsync(rateChangedWorkstations);
        }
    }

    private async Task PropagateHourRatesToBomOperationsAsync(List<(Guid WorkstationId, decimal NewHourRate)> changes)
    {
        var bomOpRepo = LazyServiceProvider?.LazyGetService<IRepository<BomOperation, Guid>>();
        if (bomOpRepo == null) return;

        var bomOpQuery = await bomOpRepo.GetQueryableAsync();
        if (bomOpQuery == null) return;

        var rateByWs = changes.ToDictionary(c => c.WorkstationId, c => c.NewHourRate);
        var wsIds = rateByWs.Keys.ToList();
        var affectedOps = bomOpQuery.Where(op => op.WorkstationId.HasValue && wsIds.Contains(op.WorkstationId.Value)).ToList();
        foreach (var op in affectedOps)
        {
            op.CalculateCost(rateByWs[op.WorkstationId!.Value]);
        }
    }

    private async Task SyncLinkedOperationTypeNamesAsync(WorkstationType type)
    {
        var opRepo = LazyServiceProvider?.LazyGetService<IRepository<Operation, Guid>>();
        if (opRepo == null) return;

        var opQuery = await opRepo.GetQueryableAsync();
        if (opQuery == null) return;

        var linkedOps = opQuery.Where(o => o.WorkstationTypeId == type.Id).ToList();
        foreach (var op in linkedOps)
        {
            op.WorkstationType = type.Name;
            await opRepo.UpdateAsync(op);
        }
    }

    [Authorize(MyERPPermissions.Manufacturing.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _repository.DeleteAsync(id);
    }
}
