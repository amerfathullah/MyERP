using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core.Entities;
using MyERP.Permissions;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Core;

[Authorize(MyERPPermissions.SupplierGroups.Default)]
public class SupplierGroupAppService : MyERPAppService, ISupplierGroupAppService
{
    private readonly IRepository<SupplierGroup, Guid> _repository;

    public SupplierGroupAppService(IRepository<SupplierGroup, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<SupplierGroupDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var dto = new SupplierGroupMapper().Map(entity);
        if (entity.ParentId.HasValue)
        {
            var parent = await _repository.FindAsync(entity.ParentId.Value);
            dto.ParentName = parent?.Name;
        }
        return dto;
    }

    public async Task<PagedResultDto<SupplierGroupDto>> GetListAsync(GetSupplierGroupListDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.ParentId.HasValue)
            query = query.Where(x => x.ParentId == input.ParentId.Value);
        if (input.IsGroup.HasValue)
            query = query.Where(x => x.IsGroup == input.IsGroup.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
            query = query.Where(x => x.Name.Contains(input.Filter));

        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderBy(x => x.Name)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount));

        var dtos = entities.Select(e => new SupplierGroupMapper().Map(e)).ToList();
        return new PagedResultDto<SupplierGroupDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.SupplierGroups.Create)]
    public async Task<SupplierGroupDto> CreateAsync(CreateUpdateSupplierGroupDto input)
    {
        var newId = GuidGenerator.Create();
        var parentId = await ResolveDefaultRootParentAsync(input.ParentId, newId, input.Name);
        await ValidateParentAsync(newId, parentId);
        var entity = new SupplierGroup(newId, input.Name, parentId, input.IsGroup, CurrentTenant.Id)
        {
            DefaultPaymentTermsTemplateId = input.DefaultPaymentTermsTemplateId,
        };

        await _repository.InsertAsync(entity);
        return new SupplierGroupMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.SupplierGroups.Edit)]
    public async Task<SupplierGroupDto> UpdateAsync(Guid id, CreateUpdateSupplierGroupDto input)
    {
        if (input.ParentId == id)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "A supplier group cannot be its own parent.");
        }

        var entity = await _repository.GetAsync(id);
        var resolvedParentId = await ResolveDefaultRootParentAsync(input.ParentId, id, input.Name);
        await ValidateParentAsync(id, resolvedParentId);

        if (entity.IsGroup && !input.IsGroup)
        {
            var query = await _repository.GetQueryableAsync();
            if (query.Any(x => x.ParentId == id))
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("reason", "Cannot convert a supplier group with child groups to a leaf.");
            }
        }

        entity.Name = input.Name;
        entity.ParentId = resolvedParentId;
        entity.IsGroup = input.IsGroup;
        entity.DefaultPaymentTermsTemplateId = input.DefaultPaymentTermsTemplateId;

        await _repository.UpdateAsync(entity);
        return new SupplierGroupMapper().Map(entity);
    }

    private async Task ValidateParentAsync(Guid currentId, Guid? parentId)
    {
        if (!parentId.HasValue || parentId.Value == Guid.Empty)
            return;

        if (parentId.Value == currentId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "A supplier group cannot be its own parent.");
        }

        var query = await _repository.GetQueryableAsync();
        var parent = query.FirstOrDefault(x => x.Id == parentId.Value) ?? await _repository.FindAsync(parentId.Value);
        if (parent == null)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "Parent supplier group not found.");
        }

        if (!parent.IsGroup)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", $"Parent supplier group '{parent.Name}' must be a group.");
        }

        var visited = new HashSet<Guid> { currentId, parent.Id };
        var cursor = parent.ParentId;
        while (cursor.HasValue && cursor.Value != Guid.Empty)
        {
            if (!visited.Add(cursor.Value))
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("reason", "Circular parent supplier group hierarchy is not allowed.");
            }

            var ancestor = query.FirstOrDefault(x => x.Id == cursor.Value) ?? await _repository.FindAsync(cursor.Value);
            cursor = ancestor?.ParentId;
        }
    }

    private async Task<Guid?> ResolveDefaultRootParentAsync(Guid? parentId, Guid currentId, string currentName)
    {
        if (parentId.HasValue && parentId.Value != Guid.Empty)
        {
            return parentId.Value == currentId ? null : parentId;
        }

        var query = await _repository.GetQueryableAsync();
        var root = query
            .Where(x => x.ParentId == null && x.IsGroup)
            .OrderBy(x => x.CreationTime)
            .FirstOrDefault();

        if (root != null && root.Id != currentId && !string.Equals(root.Name, currentName, StringComparison.OrdinalIgnoreCase))
        {
            return root.Id;
        }

        return null;
    }

    [Authorize(MyERPPermissions.SupplierGroups.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var query = await _repository.GetQueryableAsync();
        if (query.Any(x => x.ParentId == id))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "Cannot delete a supplier group that has child groups.");
        }

        await _repository.DeleteAsync(id);
    }
}
