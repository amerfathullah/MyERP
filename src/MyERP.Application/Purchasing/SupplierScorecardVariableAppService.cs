using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Purchasing;

[Authorize(MyERPPermissions.SupplierScorecardVariables.Default)]
public class SupplierScorecardVariableAppService : MyERPAppService, ISupplierScorecardVariableAppService
{
    private readonly IRepository<SupplierScorecardVariable, Guid> _repository;

    public SupplierScorecardVariableAppService(IRepository<SupplierScorecardVariable, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<SupplierScorecardVariableDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return new SupplierScorecardVariableMapper().Map(entity);
    }

    public async Task<PagedResultDto<SupplierScorecardVariableDto>> GetListAsync(GetSupplierScorecardVariableListDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter.Trim().ToLower();
            query = query.Where(x => x.VariableLabel.ToLower().Contains(filter) || x.ParamName.ToLower().Contains(filter));
        }

        var totalCount = await AsyncExecuter.CountAsync(query);
        var entities = await AsyncExecuter.ToListAsync(
            query.OrderBy(x => x.VariableLabel)
                 .Skip(input.SkipCount)
                 .Take(input.MaxResultCount));

        var dtos = entities.Select(e => new SupplierScorecardVariableMapper().Map(e)).ToList();
        return new PagedResultDto<SupplierScorecardVariableDto>(totalCount, dtos);
    }

    public async Task<List<SupplierScorecardVariableDto>> GetAllListAsync()
    {
        var query = await _repository.GetQueryableAsync();
        var entities = await AsyncExecuter.ToListAsync(query.OrderBy(x => x.VariableLabel));
        return entities.Select(e => new SupplierScorecardVariableMapper().Map(e)).ToList();
    }

    [Authorize(MyERPPermissions.SupplierScorecardVariables.Create)]
    public async Task<SupplierScorecardVariableDto> CreateAsync(CreateUpdateSupplierScorecardVariableDto input)
    {
        await GuardUniqueVariableAsync(input.VariableLabel, input.ParamName, null);

        var entity = new SupplierScorecardVariable(
            GuidGenerator.Create(),
            input.VariableLabel,
            input.ParamName,
            input.Path,
            input.IsCustom,
            input.Description,
            CurrentTenant.Id);

        await _repository.InsertAsync(entity);
        return new SupplierScorecardVariableMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.SupplierScorecardVariables.Edit)]
    public async Task<SupplierScorecardVariableDto> UpdateAsync(Guid id, CreateUpdateSupplierScorecardVariableDto input)
    {
        await GuardUniqueVariableAsync(input.VariableLabel, input.ParamName, id);

        var entity = await _repository.GetAsync(id);
        entity.VariableLabel = Check.NotNullOrWhiteSpace(input.VariableLabel, nameof(input.VariableLabel), SupplierScorecardVariableConsts.MaxVariableLabelLength);
        entity.SetParamName(input.ParamName);
        entity.Path = Check.NotNullOrWhiteSpace(input.Path, nameof(input.Path), SupplierScorecardVariableConsts.MaxPathLength);
        entity.IsCustom = input.IsCustom;
        entity.Description = input.Description;

        await _repository.UpdateAsync(entity);
        return new SupplierScorecardVariableMapper().Map(entity);
    }

    [Authorize(MyERPPermissions.SupplierScorecardVariables.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _repository.DeleteAsync(id);
    }

    private async Task GuardUniqueVariableAsync(string variableLabel, string paramName, Guid? excludeId)
    {
        var trimmedLabel = Check.NotNullOrWhiteSpace(variableLabel, nameof(variableLabel), SupplierScorecardVariableConsts.MaxVariableLabelLength).Trim();
        var trimmedParam = Check.NotNullOrWhiteSpace(paramName, nameof(paramName), SupplierScorecardVariableConsts.MaxParamNameLength).Trim();
        var query = await _repository.GetQueryableAsync();
        if (query == null) return;

        var existing = query
            .Where(x => !excludeId.HasValue || x.Id != excludeId.Value)
            .Select(x => new { x.VariableLabel, x.ParamName })
            .ToList();

        if (existing.Any(e => string.Equals(e.ParamName?.Trim(), trimmedParam, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("detail", $"Scorecard variable parameter '{trimmedParam}' already exists.");
        }

        if (existing.Any(e => string.Equals(e.VariableLabel?.Trim(), trimmedLabel, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("detail", $"Scorecard variable '{trimmedLabel}' already exists.");
        }
    }
}
