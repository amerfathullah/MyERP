using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Accounting;

[Authorize(MyERPPermissions.Budgets.Default)]
public class MonthlyDistributionAppService : ApplicationService, IMonthlyDistributionAppService
{
    private readonly IRepository<MonthlyDistribution, Guid> _repository;

    public MonthlyDistributionAppService(IRepository<MonthlyDistribution, Guid> repository) => _repository = repository;

    private async Task EnsureUniqueNameAsync(string name, Guid? excludeId = null)
    {
        var query = await _repository.GetQueryableAsync();
        if (query == null) return;

        var normalized = name.Trim().ToLowerInvariant();
        var duplicate = query.Any(d =>
            (!excludeId.HasValue || d.Id != excludeId.Value) &&
            d.DistributionName.ToLower() == normalized);

        if (duplicate)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("field", nameof(MonthlyDistribution.DistributionName))
                .WithData("value", name.Trim())
                .WithData("detail", $"Monthly Distribution '{name.Trim()}' already exists.");
        }
    }

    public async Task<ListResultDto<MonthlyDistributionDto>> GetListAsync()
    {
        var query = (await _repository.GetQueryableAsync()).OrderBy(d => d.DistributionName);
        var items = query.ToList();
        return new ListResultDto<MonthlyDistributionDto>(items.Select(ObjectMapper.Map<MonthlyDistribution, MonthlyDistributionDto>).ToList());
    }

    public async Task<MonthlyDistributionDto> GetAsync(Guid id)
    {
        var distribution = (await _repository.GetQueryableAsync()).FirstOrDefault(d => d.Id == id)
            ?? throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.EntityNotFound);
        return ObjectMapper.Map<MonthlyDistribution, MonthlyDistributionDto>(distribution);
    }

    [Authorize(MyERPPermissions.Budgets.Create)]
    public async Task<MonthlyDistributionDto> CreateAsync(CreateUpdateMonthlyDistributionDto input)
    {
        ValidatePercentages(input.Percentages);
        var trimmedName = Volo.Abp.Check.NotNullOrWhiteSpace(input.DistributionName, nameof(input.DistributionName), 140).Trim();
        await EnsureUniqueNameAsync(trimmedName);

        var distribution = new MonthlyDistribution(GuidGenerator.Create(), trimmedName, input.FiscalYearId, CurrentTenant.Id);
        distribution.SetPercentages(input.Percentages!.Select(p => (p.Month, p.PercentageAllocation)));
        await _repository.InsertAsync(distribution);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "MonthlyDistribution", distribution.Id,
                "Created", Guid.Empty,
                distribution.DistributionName, "Draft", "Active",
                CurrentUser.Id,
                $"Monthly distribution '{distribution.DistributionName}' created", CurrentTenant.Id));
        }

        return ObjectMapper.Map<MonthlyDistribution, MonthlyDistributionDto>(distribution);
    }

    [Authorize(MyERPPermissions.Budgets.Edit)]
    public async Task<MonthlyDistributionDto> UpdateAsync(Guid id, CreateUpdateMonthlyDistributionDto input)
    {
        ValidatePercentages(input.Percentages);
        var trimmedName = Volo.Abp.Check.NotNullOrWhiteSpace(input.DistributionName, nameof(input.DistributionName), 140).Trim();
        await EnsureUniqueNameAsync(trimmedName, id);

        var distribution = await _repository.GetAsync(id);
        distribution.SetDistributionName(trimmedName);
        distribution.FiscalYearId = input.FiscalYearId;
        distribution.SetPercentages(input.Percentages!.Select(p => (p.Month, p.PercentageAllocation)));
        await _repository.UpdateAsync(distribution);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "MonthlyDistribution", distribution.Id,
                "Updated", Guid.Empty,
                distribution.DistributionName, "Active", "Active",
                CurrentUser.Id,
                $"Monthly distribution '{distribution.DistributionName}' updated", CurrentTenant.Id));
        }

        return ObjectMapper.Map<MonthlyDistribution, MonthlyDistributionDto>(distribution);
    }

    [Authorize(MyERPPermissions.Budgets.Delete)]
    public async Task DeleteAsync(Guid id) => await _repository.DeleteAsync(id);

    private static void ValidatePercentages(System.Collections.Generic.List<MonthlyDistributionPercentageDto>? percentages)
    {
        if (percentages == null || percentages.Count == 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        if (percentages.Any(p => p.Month < 1 || p.Month > 12) || percentages.Select(p => p.Month).Distinct().Count() != percentages.Count)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Monthly distribution months must be valid (1-12) without duplicate months.");
        }
    }
}
