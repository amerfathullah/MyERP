using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;

namespace MyERP.HumanResources;

[Authorize(MyERPPermissions.EmployeeGroups.Default)]
public class EmployeeGroupAppService : MyERPAppService, IEmployeeGroupAppService
{
    private readonly IRepository<EmployeeGroup, Guid> _repository;

    public EmployeeGroupAppService(IRepository<EmployeeGroup, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<EmployeeGroupDto> GetAsync(Guid id)
    {
        var query = await _repository.WithDetailsAsync(x => x.Items);
        var entity = await AsyncExecuter.FirstOrDefaultAsync(query.Where(x => x.Id == id));
        if (entity == null)
            throw new Volo.Abp.Domain.Entities.EntityNotFoundException(typeof(EmployeeGroup), id);

        return new EmployeeGroupMapper().Map(entity);
    }

    public async Task<PagedResultDto<EmployeeGroupDto>> GetListAsync(GetEmployeeGroupListDto input)
    {
        var query = await _repository.WithDetailsAsync(x => x.Items);
        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);
        if (input.IsDisabled.HasValue)
            query = query.Where(x => x.IsDisabled == input.IsDisabled.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
            query = query.Where(x => x.GroupName.Contains(input.Filter));

        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderBy(x => x.GroupName)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount));

        return new PagedResultDto<EmployeeGroupDto>(
            totalCount,
            entities.Select(e => new EmployeeGroupMapper().Map(e)).ToList());
    }

    [Authorize(MyERPPermissions.EmployeeGroups.Create)]
    public async Task<EmployeeGroupDto> CreateAsync(CreateUpdateEmployeeGroupDto input)
    {
        var normalizedName = ValidateGroupName(input.GroupName);
        await EnsureUniqueGroupNameAsync(input.CompanyId, normalizedName, excludeId: null);
        await ValidateEmployeesCompanyAsync(input.CompanyId, input.Items);

        var id = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var tenantId = LazyServiceProvider != null ? CurrentTenant.Id : null;
        var entity = new EmployeeGroup(id, input.CompanyId, normalizedName, tenantId)
        {
            IsDisabled = input.IsDisabled,
        };

        if (input.Items != null)
        {
            foreach (var item in input.Items)
            {
                entity.AddEmployee(item.EmployeeId, item.EmployeeName, item.Designation);
            }
        }

        await _repository.InsertAsync(entity);
        return new EmployeeGroupMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.EmployeeGroups.Edit)]
    public async Task<EmployeeGroupDto> UpdateAsync(Guid id, CreateUpdateEmployeeGroupDto input)
    {
        var normalizedName = ValidateGroupName(input.GroupName);

        var query = await _repository.WithDetailsAsync(x => x.Items);
        var entity = LazyServiceProvider != null
            ? await AsyncExecuter.FirstOrDefaultAsync(query.Where(x => x.Id == id))
            : query.FirstOrDefault(x => x.Id == id);
        if (entity == null)
            throw new Volo.Abp.Domain.Entities.EntityNotFoundException(typeof(EmployeeGroup), id);

        await EnsureUniqueGroupNameAsync(entity.CompanyId, normalizedName, excludeId: id);
        await ValidateEmployeesCompanyAsync(entity.CompanyId, input.Items);

        entity.GroupName = normalizedName;
        entity.IsDisabled = input.IsDisabled;

        entity.ClearEmployees();
        if (input.Items != null)
        {
            foreach (var item in input.Items)
            {
                entity.AddEmployee(item.EmployeeId, item.EmployeeName, item.Designation);
            }
        }

        await _repository.UpdateAsync(entity);
        return new EmployeeGroupMapper().Map(entity);
    }

    private static string ValidateGroupName(string? groupName)
    {
        if (string.IsNullOrWhiteSpace(groupName))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "GroupName")
                .WithData("detail", "Employee group name is required.");
        }

        return groupName.Trim();
    }

    private async Task EnsureUniqueGroupNameAsync(Guid companyId, string normalizedName, Guid? excludeId)
    {
        var query = await _repository.GetQueryableAsync();
        var lower = normalizedName.ToLowerInvariant();
        var exists = query.Any(g =>
            g.CompanyId == companyId &&
            g.GroupName.ToLower() == lower &&
            (!excludeId.HasValue || g.Id != excludeId.Value));
        if (exists)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("entity", "EmployeeGroup")
                .WithData("name", normalizedName);
        }
    }

    private async Task ValidateEmployeesCompanyAsync(Guid companyId, System.Collections.Generic.List<CreateUpdateEmployeeGroupItemDto>? items)
    {
        if (companyId == Guid.Empty || items == null || items.Count == 0)
            return;

        var empRepo = LazyServiceProvider?.LazyGetService<IRepository<Employee, Guid>>();
        if (empRepo == null)
            return;

        var empIds = items.Select(i => i.EmployeeId).Where(id => id != Guid.Empty).Distinct().ToList();
        if (empIds.Count == 0)
            return;

        var foreign = (await empRepo.GetQueryableAsync())
            .Where(e => empIds.Contains(e.Id) && e.CompanyId != Guid.Empty && e.CompanyId != companyId)
            .FirstOrDefault();
        if (foreign != null)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("employeeCompany", foreign.CompanyId)
                .WithData("documentCompany", companyId);
        }
    }

    [Authorize(MyERPPermissions.EmployeeGroups.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _repository.DeleteAsync(id);
    }
}
