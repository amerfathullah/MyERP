using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Permissions;
using MyERP.Projects.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Projects;

[Authorize(MyERPPermissions.ProjectUpdates.Default)]
public class ProjectUpdateAppService : MyERPAppService, IProjectUpdateAppService
{
    private readonly IRepository<ProjectUpdate, Guid> _repository;
    private readonly IRepository<Project, Guid> _projectRepository;

    public ProjectUpdateAppService(
        IRepository<ProjectUpdate, Guid> repository,
        IRepository<Project, Guid> projectRepository)
    {
        _repository = repository;
        _projectRepository = projectRepository;
    }

    public async Task<ProjectUpdateDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return await MapToDtoAsync(entity);
    }

    public async Task<PagedResultDto<ProjectUpdateDto>> GetListAsync(GetProjectUpdateListDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.ProjectId.HasValue)
        {
            query = query.Where(x => x.ProjectId == input.ProjectId.Value);
        }

        var ordered = query
            .OrderByDescending(x => x.Date)
            .ThenByDescending(x => x.CreationTime);

        List<ProjectUpdate> entities;
        int totalCount;
        Dictionary<Guid, (string? Number, string? Name)> projectMap;

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter.Trim().ToLowerInvariant();
            var allEntities = await AsyncExecuter.ToListAsync(ordered);
            projectMap = await LoadProjectMapAsync(allEntities.Select(e => e.ProjectId));

            var filtered = allEntities.Where(x =>
            {
                projectMap.TryGetValue(x.ProjectId, out var proj);
                return (proj.Number != null && proj.Number.ToLowerInvariant().Contains(filter))
                    || (proj.Name != null && proj.Name.ToLowerInvariant().Contains(filter))
                    || (x.Summary != null && x.Summary.ToLowerInvariant().Contains(filter));
            }).ToList();

            totalCount = filtered.Count;
            entities = filtered.Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        }
        else
        {
            totalCount = await AsyncExecuter.CountAsync(query);
            entities = await AsyncExecuter.ToListAsync(
                ordered.Skip(input.SkipCount).Take(input.MaxResultCount));
            projectMap = await LoadProjectMapAsync(entities.Select(e => e.ProjectId));
        }

        var mapper = new ProjectUpdateMapper();
        var dtos = entities.Select(entity =>
        {
            var dto = mapper.Map(entity);
            if (projectMap.TryGetValue(entity.ProjectId, out var proj))
            {
                dto.ProjectNumber = proj.Number;
                dto.ProjectName = proj.Name;
            }
            return dto;
        }).ToList();

        return new PagedResultDto<ProjectUpdateDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.ProjectUpdates.Create)]
    public async Task<ProjectUpdateDto> CreateAsync(CreateUpdateProjectUpdateDto input)
    {
        var project = await _projectRepository.FindAsync(input.ProjectId)
            ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                .WithData("detail", "Selected Project does not exist.");

        var entity = new ProjectUpdate(
            GuidGenerator.Create(),
            project.Id,
            input.Date,
            input.PercentComplete,
            input.Summary,
            input.Notes,
            input.Time,
            CurrentTenant.Id)
        {
            Sent = input.Sent
        };

        await _repository.InsertAsync(entity);
        return await MapToDtoAsync(entity);
    }

    [Authorize(MyERPPermissions.ProjectUpdates.Edit)]
    public async Task<ProjectUpdateDto> UpdateAsync(Guid id, CreateUpdateProjectUpdateDto input)
    {
        var entity = await _repository.GetAsync(id);
        var project = await _projectRepository.FindAsync(input.ProjectId)
            ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                .WithData("detail", "Selected Project does not exist.");

        entity.ProjectId = project.Id;
        entity.Date = input.Date;
        entity.Time = input.Time;
        entity.SetPercentComplete(input.PercentComplete);
        entity.Summary = input.Summary;
        entity.Notes = input.Notes;
        entity.Sent = input.Sent;

        await _repository.UpdateAsync(entity);
        return await MapToDtoAsync(entity);
    }

    [Authorize(MyERPPermissions.ProjectUpdates.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _repository.DeleteAsync(id);
    }

    private async Task<Dictionary<Guid, (string? Number, string? Name)>> LoadProjectMapAsync(IEnumerable<Guid> projectIds)
    {
        var ids = projectIds.Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, (string? Number, string? Name)>();

        var projQuery = await _projectRepository.GetQueryableAsync();
        if (projQuery == null)
            return new Dictionary<Guid, (string? Number, string? Name)>();

        return projQuery
            .Where(p => ids.Contains(p.Id))
            .Select(p => new { p.Id, p.ProjectNumber, p.ProjectName })
            .ToList()
            .ToDictionary(p => p.Id, p => ((string?)p.ProjectNumber, (string?)p.ProjectName));
    }

    private async Task<ProjectUpdateDto> MapToDtoAsync(ProjectUpdate entity)
    {
        var dto = new ProjectUpdateMapper().Map(entity);
        var project = await _projectRepository.FindAsync(entity.ProjectId);
        if (project != null)
        {
            dto.ProjectNumber = project.ProjectNumber;
            dto.ProjectName = project.ProjectName;
        }
        return dto;
    }
}
