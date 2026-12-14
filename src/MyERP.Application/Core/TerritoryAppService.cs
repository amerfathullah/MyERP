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

[Authorize(MyERPPermissions.Territories.Default)]
public class TerritoryAppService : MyERPAppService, ITerritoryAppService
{
    private readonly IRepository<Territory, Guid> _repository;

    public TerritoryAppService(IRepository<Territory, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<TerritoryDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var dto = new TerritoryMapper().Map(entity);
        if (entity.ParentId.HasValue)
        {
            var parent = await _repository.FindAsync(entity.ParentId.Value);
            dto.ParentName = parent?.Name;
        }
        return dto;
    }

    public async Task<PagedResultDto<TerritoryDto>> GetListAsync(GetTerritoryListDto input)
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

        var dtos = entities.Select(e => new TerritoryMapper().Map(e)).ToList();
        return new PagedResultDto<TerritoryDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.Territories.Create)]
    public async Task<TerritoryDto> CreateAsync(CreateUpdateTerritoryDto input)
    {
        var newId = GuidGenerator.Create();
        var parentId = await ResolveDefaultRootParentAsync(input.ParentId, newId, input.Name);
        await ValidateParentAsync(newId, parentId);
        var entity = new Territory(newId, input.Name, parentId, input.IsGroup, CurrentTenant.Id)
        {
            TerritoryManagerId = input.TerritoryManagerId,
        };

        await _repository.InsertAsync(entity);
        return new TerritoryMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.Territories.Edit)]
    public async Task<TerritoryDto> UpdateAsync(Guid id, CreateUpdateTerritoryDto input)
    {
        if (input.ParentId == id)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "A territory cannot be its own parent.");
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
                    .WithData("reason", "Cannot convert a group territory with child territories to a leaf.");
            }
        }

        entity.Name = input.Name;
        entity.ParentId = resolvedParentId;
        entity.IsGroup = input.IsGroup;
        entity.TerritoryManagerId = input.TerritoryManagerId;

        await _repository.UpdateAsync(entity);
        return new TerritoryMapper().Map(entity);
    }

    private async Task ValidateParentAsync(Guid currentId, Guid? parentId)
    {
        if (!parentId.HasValue || parentId.Value == Guid.Empty)
            return;

        if (parentId.Value == currentId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "A territory cannot be its own parent.");
        }

        var query = await _repository.GetQueryableAsync();
        var parent = query.FirstOrDefault(x => x.Id == parentId.Value) ?? await _repository.FindAsync(parentId.Value);
        if (parent == null)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "Parent territory not found.");
        }

        if (!parent.IsGroup)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", $"Parent territory '{parent.Name}' must be a group.");
        }

        var visited = new HashSet<Guid> { currentId, parent.Id };
        var cursor = parent.ParentId;
        while (cursor.HasValue && cursor.Value != Guid.Empty)
        {
            if (!visited.Add(cursor.Value))
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("reason", "Circular parent territory hierarchy is not allowed.");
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

    [Authorize(MyERPPermissions.Territories.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var query = await _repository.GetQueryableAsync();
        if (query.Any(x => x.ParentId == id))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "Cannot delete a territory that has child territories.");
        }

        await _repository.DeleteAsync(id);
    }

    [Authorize(MyERPPermissions.Territories.Edit)]
    public async Task AddTargetAsync(Guid id, CreateTerritoryTargetDto input)
    {
        var entity = await _repository.GetAsync(id);
        entity.AddTarget(input.FiscalYearId, input.TargetQty, input.TargetAmount, input.ItemGroupId, input.DistributionId);
        await _repository.UpdateAsync(entity);
    }

    [Authorize(MyERPPermissions.Territories.Edit)]
    public async Task RemoveTargetAsync(Guid id, Guid targetId)
    {
        var entity = await _repository.GetAsync(id);
        entity.RemoveTarget(targetId);
        await _repository.UpdateAsync(entity);
    }
}
