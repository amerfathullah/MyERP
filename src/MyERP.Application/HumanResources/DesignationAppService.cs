using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.HumanResources;

[Authorize(MyERPPermissions.Employees.Default)]
public class DesignationAppService : ApplicationService, IDesignationAppService
{
    private readonly IRepository<Designation, Guid> _repository;

    public DesignationAppService(IRepository<Designation, Guid> repository) => _repository = repository;

    public async Task<PagedResultDto<DesignationDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var totalCount = query.Count();
        var items = query.OrderBy(d => d.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<DesignationDto>(totalCount, items.Select(ObjectMapper.Map<Designation, DesignationDto>).ToList());
    }

    public async Task<DesignationDto> GetAsync(Guid id)
        => ObjectMapper.Map<Designation, DesignationDto>(await _repository.GetAsync(id));

    [Authorize(MyERPPermissions.Employees.Create)]
    public async Task<DesignationDto> CreateAsync(CreateUpdateDesignationDto input)
    {
        var normalizedName = ValidateName(input.Name);
        await EnsureUniqueNameAsync(normalizedName, excludeId: null);

        var id = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var tenantId = LazyServiceProvider != null ? CurrentTenant.Id : null;
        var designation = new Designation(id, normalizedName, tenantId)
        {
            Description = input.Description?.Trim(),
        };
        await _repository.InsertAsync(designation);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Designation", designation.Id,
                "Created", Guid.Empty,
                designation.Name, "Draft", "Active", CurrentUser.Id,
                $"Designation '{designation.Name}' created", CurrentTenant.Id));
        }

        return MapDto(designation);
    }

    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<DesignationDto> UpdateAsync(Guid id, CreateUpdateDesignationDto input)
    {
        var normalizedName = ValidateName(input.Name);
        await EnsureUniqueNameAsync(normalizedName, excludeId: id);

        var designation = await _repository.GetAsync(id);
        designation.Rename(normalizedName);
        designation.Description = input.Description?.Trim();
        await _repository.UpdateAsync(designation);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Designation", designation.Id,
                "Updated", Guid.Empty,
                designation.Name, "Active", "Active", CurrentUser.Id,
                $"Designation '{designation.Name}' updated", CurrentTenant.Id));
        }

        return MapDto(designation);
    }

    private DesignationDto MapDto(Designation designation)
        => LazyServiceProvider != null
            ? ObjectMapper.Map<Designation, DesignationDto>(designation)
            : new DesignationDto
            {
                Id = designation.Id,
                Name = designation.Name,
                Description = designation.Description,
            };

    private static string ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "Name")
                .WithData("detail", "Designation name is required.");
        }

        return name.Trim();
    }

    private async Task EnsureUniqueNameAsync(string normalizedName, Guid? excludeId)
    {
        var query = await _repository.GetQueryableAsync();
        var lower = normalizedName.ToLowerInvariant();
        var exists = query.Any(d =>
            d.Name.ToLower() == lower &&
            (!excludeId.HasValue || d.Id != excludeId.Value));
        if (exists)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("entity", "Designation")
                .WithData("name", normalizedName);
        }
    }

    [Authorize(MyERPPermissions.Employees.Delete)]
    public async Task DeleteAsync(Guid id) => await _repository.DeleteAsync(id);
}
