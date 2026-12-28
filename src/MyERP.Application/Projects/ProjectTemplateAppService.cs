using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Permissions;
using MyERP.Projects.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Projects;

[Authorize(MyERPPermissions.Projects.Default)]
public class ProjectTemplateAppService : ApplicationService, IProjectTemplateAppService
{
    private readonly IRepository<ProjectTemplate, Guid> _repository;

    public ProjectTemplateAppService(IRepository<ProjectTemplate, Guid> repository) => _repository = repository;

    public async Task<ListResultDto<ProjectTemplateDto>> GetListAsync()
    {
        var query = (await _repository.WithDetailsAsync()).OrderBy(t => t.TemplateName);
        return new ListResultDto<ProjectTemplateDto>(query.ToList().Select(MapToDto).ToList());
    }

    public async Task<ProjectTemplateDto> GetAsync(Guid id)
    {
        var template = (await _repository.WithDetailsAsync()).First(t => t.Id == id);
        return MapToDto(template);
    }

    [Authorize(MyERPPermissions.Projects.Create)]
    public async Task<ProjectTemplateDto> CreateAsync(CreateUpdateProjectTemplateDto input)
    {
        await GuardUniqueNameAsync(input.TemplateName, null);

        var template = new ProjectTemplate(GuidGenerator.Create(), input.TemplateName, CurrentTenant.Id)
        {
            Disabled = input.Disabled,
        };
        template.SetTasks((input.Tasks ?? Enumerable.Empty<ProjectTemplateTaskDto>()).Select(ToTaskTuple));
        await _repository.InsertAsync(template);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ProjectTemplate", template.Id,
                "Created", Guid.Empty,
                template.TemplateName, "Draft", "Active", CurrentUser?.Id,
                $"Project template '{template.TemplateName}' created with {template.Tasks.Count} tasks", CurrentTenant?.Id));
        }

        return MapToDto(template);
    }

    [Authorize(MyERPPermissions.Projects.Edit)]
    public async Task<ProjectTemplateDto> UpdateAsync(Guid id, CreateUpdateProjectTemplateDto input)
    {
        await GuardUniqueNameAsync(input.TemplateName, id);

        var template = await _repository.GetAsync(id, includeDetails: true);
        template.TemplateName = Check.NotNullOrWhiteSpace(input.TemplateName, nameof(input.TemplateName), 140);
        template.Disabled = input.Disabled;
        template.SetTasks((input.Tasks ?? Enumerable.Empty<ProjectTemplateTaskDto>()).Select(ToTaskTuple));
        await _repository.UpdateAsync(template);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ProjectTemplate", template.Id,
                "Updated", Guid.Empty,
                template.TemplateName, "Active", "Active", CurrentUser?.Id,
                $"Project template '{template.TemplateName}' updated", CurrentTenant?.Id));
        }

        return MapToDto(template);
    }

    [Authorize(MyERPPermissions.Projects.Delete)]
    public async Task DeleteAsync(Guid id) => await _repository.DeleteAsync(id);

    private async Task GuardUniqueNameAsync(string templateName, Guid? excludeId)
    {
        var trimmed = Check.NotNullOrWhiteSpace(templateName, nameof(templateName), 140).Trim();
        var query = await _repository.GetQueryableAsync();
        if (query == null) return;

        var existingNames = query
            .Where(t => !excludeId.HasValue || t.Id != excludeId.Value)
            .Select(t => t.TemplateName)
            .ToList();

        if (existingNames.Any(n => string.Equals(n?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("detail", $"Project Template '{trimmed}' already exists.");
        }
    }

    private static (Guid Key, string Subject, decimal TaskWeight, decimal ExpectedHours, bool IsMilestone, System.Collections.Generic.List<Guid> DependsOnKeys, Guid? TaskTypeId) ToTaskTuple(ProjectTemplateTaskDto t)
        => (t.Key, t.Subject, t.TaskWeight, t.ExpectedHours, t.IsMilestone, t.DependsOnKeys, t.TaskTypeId);

    private static ProjectTemplateDto MapToDto(ProjectTemplate template) => new()
    {
        Id = template.Id,
        TemplateName = template.TemplateName,
        Disabled = template.Disabled,
        Tasks = template.Tasks.Select(t => new ProjectTemplateTaskDto
        {
            Key = t.Id,
            Subject = t.Subject,
            TaskTypeId = t.TaskTypeId,
            TaskWeight = t.TaskWeight,
            ExpectedHours = t.ExpectedHours,
            IsMilestone = t.IsMilestone,
            DependsOnKeys = t.Dependencies.Select(d => d.DependsOnTaskId).ToList(),
        }).ToList(),
    };
}
