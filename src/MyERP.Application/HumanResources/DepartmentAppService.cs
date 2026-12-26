using System;
using System.Collections.Generic;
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
public class DepartmentAppService : ApplicationService, IDepartmentAppService
{
    private readonly IRepository<Department, Guid> _repository;

    public DepartmentAppService(IRepository<Department, Guid> repository) => _repository = repository;

    public async Task<PagedResultDto<DepartmentDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var totalCount = query.Count();
        var items = query.OrderBy(d => d.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<DepartmentDto>(totalCount, items.Select(ObjectMapper.Map<Department, DepartmentDto>).ToList());
    }

    public async Task<DepartmentDto> GetAsync(Guid id)
        => ObjectMapper.Map<Department, DepartmentDto>(await _repository.GetAsync(id));

    [Authorize(MyERPPermissions.Employees.Create)]
    public async Task<DepartmentDto> CreateAsync(CreateUpdateDepartmentDto input)
    {
        var newId = GuidGenerator.Create();
        await ValidateParentAsync(newId, input.CompanyId, input.ParentId);

        var department = new Department(newId, input.Name, input.CompanyId, input.IsGroup, input.ParentId, CurrentTenant.Id)
        {
            IsActive = input.IsActive,
        };
        await _repository.InsertAsync(department);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Department", department.Id,
            "Created", department.CompanyId,
            department.Name, "Draft", "Active", CurrentUser.Id,
            $"Department '{department.Name}' created", CurrentTenant.Id));

        return ObjectMapper.Map<Department, DepartmentDto>(department);
    }

    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<DepartmentDto> UpdateAsync(Guid id, CreateUpdateDepartmentDto input)
    {
        if (input.ParentId == id)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "A department cannot be its own parent.");
        }

        var department = await _repository.GetAsync(id);
        await ValidateParentAsync(id, input.CompanyId, input.ParentId);

        var query = await _repository.GetQueryableAsync();
        if (department.IsGroup && !input.IsGroup && query.Any(x => x.ParentId == id))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "Cannot convert a group department with child departments to a leaf.");
        }

        // Per ERPNext PR #60333 (department.py: validate): Department company cannot be changed after creation
        if (department.CompanyId != input.CompanyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("reason", "Department company cannot be changed.");
        }

        department.Rename(input.Name);
        department.CompanyId = input.CompanyId;
        department.ParentId = input.ParentId;
        department.IsGroup = input.IsGroup;
        department.IsActive = input.IsActive;
        await _repository.UpdateAsync(department);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "Department", department.Id,
            "Updated", department.CompanyId,
            department.Name, "Active", "Active", CurrentUser.Id,
            $"Department '{department.Name}' updated", CurrentTenant.Id));

        return ObjectMapper.Map<Department, DepartmentDto>(department);
    }

    [Authorize(MyERPPermissions.Employees.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var query = await _repository.GetQueryableAsync();
        if (query.Any(x => x.ParentId == id))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "Cannot delete a department that has child departments.");
        }

        await _repository.DeleteAsync(id);
    }

    private async Task ValidateParentAsync(Guid currentId, Guid companyId, Guid? parentId)
    {
        if (!parentId.HasValue || parentId.Value == Guid.Empty)
            return;

        if (parentId.Value == currentId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "A department cannot be its own parent.");
        }

        var query = await _repository.GetQueryableAsync();
        var parent = query.FirstOrDefault(x => x.Id == parentId.Value) ?? await _repository.FindAsync(parentId.Value);
        if (parent == null)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "Parent department not found.");
        }

        if (parent.CompanyId != companyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("reason", "Parent department must belong to the same company.");
        }

        if (!parent.IsGroup)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", $"Parent department '{parent.Name}' must be a group.");
        }

        var visited = new HashSet<Guid> { currentId, parent.Id };
        var cursor = parent.ParentId;
        while (cursor.HasValue && cursor.Value != Guid.Empty)
        {
            if (!visited.Add(cursor.Value))
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("reason", "Circular parent department hierarchy is not allowed.");
            }

            var ancestor = query.FirstOrDefault(x => x.Id == cursor.Value) ?? await _repository.FindAsync(cursor.Value);
            cursor = ancestor?.ParentId;
        }
    }
}
