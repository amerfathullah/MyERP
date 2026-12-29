using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.HumanResources;

[Authorize(MyERPPermissions.Payroll.Default)]
public class SalaryStructureAppService : ApplicationService, ISalaryStructureAppService
{
    private readonly IRepository<SalaryStructure, Guid> _repository;

    public SalaryStructureAppService(IRepository<SalaryStructure, Guid> repository) => _repository = repository;

    public async Task<PagedResultDto<SalaryStructureDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(s => s.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Status))
        {
            if (string.Equals(input.Status, "Active", StringComparison.OrdinalIgnoreCase))
                query = query.Where(s => s.IsActive);
            else if (string.Equals(input.Status, "Inactive", StringComparison.OrdinalIgnoreCase))
                query = query.Where(s => !s.IsActive);
        }

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter.Trim().ToLowerInvariant();
            query = query.Where(s =>
                s.Name.ToLower().Contains(f)
                || (s.Description != null && s.Description.ToLower().Contains(f))
                || s.PayrollFrequency.ToLower().Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderBy(s => s.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<SalaryStructureDto>(totalCount, items.Select(x => ObjectMapper.Map<SalaryStructure, SalaryStructureDto>(x)).ToList());
    }

    public async Task<SalaryStructureDto> GetAsync(Guid id)
    {
        var ss = (await _repository.WithDetailsAsync()).FirstOrDefault(s => s.Id == id)
            ?? await _repository.GetAsync(id);
        return ObjectMapper.Map<SalaryStructure, SalaryStructureDto>(ss);
    }

    [Authorize(MyERPPermissions.Payroll.Create)]
    public async Task<SalaryStructureDto> CreateAsync(CreateSalaryStructureDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "Name")
                .WithData("detail", "Salary Structure name is required.");
        }

        var ss = new SalaryStructure(GuidGenerator.Create(), input.CompanyId, input.Name.Trim(), CurrentTenant.Id)
        {
            IsHourlyBased = input.IsHourlyBased,
            PayrollFrequency = string.IsNullOrWhiteSpace(input.PayrollFrequency) ? "Monthly" : input.PayrollFrequency.Trim(),
            IsActive = input.IsActive ?? true,
            Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim(),
        };

        await PopulateDetailsAsync(ss, input.Details);

        await _repository.InsertAsync(ss);
        return ObjectMapper.Map<SalaryStructure, SalaryStructureDto>(ss);
    }

    [Authorize(MyERPPermissions.Payroll.Default)]
    public async Task<SalaryStructureDto> UpdateAsync(Guid id, CreateSalaryStructureDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "Name")
                .WithData("detail", "Salary Structure name is required.");
        }

        var ss = (await _repository.WithDetailsAsync()).FirstOrDefault(s => s.Id == id)
            ?? await _repository.GetAsync(id);
        ss.Name = input.Name.Trim();
        ss.IsHourlyBased = input.IsHourlyBased;
        ss.PayrollFrequency = string.IsNullOrWhiteSpace(input.PayrollFrequency) ? ss.PayrollFrequency : input.PayrollFrequency.Trim();
        ss.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        if (input.IsActive.HasValue)
            ss.IsActive = input.IsActive.Value;

        if (input.Details != null)
        {
            ss.ClearDetails();
            await PopulateDetailsAsync(ss, input.Details);
        }

        await _repository.UpdateAsync(ss);
        return ObjectMapper.Map<SalaryStructure, SalaryStructureDto>(ss);
    }

    private async Task PopulateDetailsAsync(SalaryStructure ss, CreateSalaryStructureDetailDto[]? details)
    {
        if (details == null || details.Length == 0)
            return;

        var componentIds = details
            .Where(d => d.SalaryComponentId != Guid.Empty)
            .Select(d => d.SalaryComponentId)
            .Distinct()
            .ToList();

        var componentsById = new Dictionary<Guid, SalaryComponent>();
        if (componentIds.Count > 0)
        {
            var componentRepo = LazyServiceProvider?.LazyGetService<IRepository<SalaryComponent, Guid>>();
            if (componentRepo != null)
            {
                var components = await componentRepo.GetListAsync(c => componentIds.Contains(c.Id));
                componentsById = components.ToDictionary(c => c.Id);
            }
        }

        foreach (var d in details)
        {
            var linkedComponent = d.SalaryComponentId != Guid.Empty && componentsById.TryGetValue(d.SalaryComponentId, out var comp)
                ? comp
                : null;
            var componentName = !string.IsNullOrWhiteSpace(d.ComponentName)
                ? d.ComponentName.Trim()
                : linkedComponent?.Name ?? string.Empty;
            var componentType = linkedComponent?.ComponentType ?? d.ComponentType ?? SalaryComponentType.Earning;
            var formula = string.IsNullOrWhiteSpace(d.Formula) ? null : d.Formula.Trim();
            var condition = string.IsNullOrWhiteSpace(d.Condition) ? null : d.Condition.Trim();

            ss.AddDetail(new SalaryStructureDetail(
                GuidGenerator.Create(),
                ss.Id,
                d.SalaryComponentId,
                componentName,
                d.Amount,
                componentType)
            {
                Formula = formula,
                IsFormulaBasedAmount = d.IsFormulaBasedAmount || !string.IsNullOrWhiteSpace(formula),
                IsStatisticalComponent = d.IsStatisticalComponent,
                Condition = condition,
            });
        }
    }
}
