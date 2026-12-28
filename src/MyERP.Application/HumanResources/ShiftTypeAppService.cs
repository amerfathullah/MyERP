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
public class ShiftTypeAppService : ApplicationService, IShiftTypeAppService
{
    private readonly IRepository<ShiftType, Guid> _repository;
    public ShiftTypeAppService(IRepository<ShiftType, Guid> repository) => _repository = repository;

    public async Task<ShiftTypeDto> GetAsync(Guid id) => ObjectMapper.Map<ShiftType, ShiftTypeDto>(await _repository.GetAsync(id));

    public async Task<PagedResultDto<ShiftTypeDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var totalCount = query.Count();
        var items = query.OrderBy(s => s.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<ShiftTypeDto>(totalCount, items.Select(ObjectMapper.Map<ShiftType, ShiftTypeDto>).ToList());
    }

    [Authorize(MyERPPermissions.Employees.Create)]
    public async Task<ShiftTypeDto> CreateAsync(CreateShiftTypeDto input)
    {
        var normalizedName = ValidateInput(input);
        await EnsureUniqueNameAsync(input.CompanyId, normalizedName, excludeId: null);

        var id = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var tenantId = LazyServiceProvider != null ? CurrentTenant.Id : null;
        var shiftType = new ShiftType(id, input.CompanyId, normalizedName, input.StartTime, input.EndTime, tenantId)
        {
            HolidayListId = input.HolidayListId,
        };
        await _repository.InsertAsync(shiftType);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ShiftType", shiftType.Id,
                "Created", shiftType.CompanyId,
                shiftType.Name, "Draft", "Active", CurrentUser.Id,
                $"Shift type '{shiftType.Name}' created ({shiftType.StartTime:hh\\:mm} - {shiftType.EndTime:hh\\:mm})", CurrentTenant.Id));
        }

        return MapDto(shiftType);
    }

    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<ShiftTypeDto> UpdateAsync(Guid id, CreateShiftTypeDto input)
    {
        var normalizedName = ValidateInput(input);
        var shiftType = await _repository.GetAsync(id);
        await EnsureUniqueNameAsync(shiftType.CompanyId, normalizedName, excludeId: id);

        shiftType.Name = normalizedName;
        shiftType.StartTime = input.StartTime;
        shiftType.EndTime = input.EndTime;
        shiftType.HolidayListId = input.HolidayListId;
        await _repository.UpdateAsync(shiftType);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ShiftType", shiftType.Id,
                "Updated", shiftType.CompanyId,
                shiftType.Name, "Active", "Active", CurrentUser.Id,
                $"Shift type '{shiftType.Name}' updated", CurrentTenant.Id));
        }

        return MapDto(shiftType);
    }

    private ShiftTypeDto MapDto(ShiftType shiftType)
        => LazyServiceProvider != null
            ? ObjectMapper.Map<ShiftType, ShiftTypeDto>(shiftType)
            : new ShiftTypeDto
            {
                Id = shiftType.Id,
                CompanyId = shiftType.CompanyId,
                Name = shiftType.Name,
                StartTime = shiftType.StartTime,
                EndTime = shiftType.EndTime,
                HolidayListId = shiftType.HolidayListId,
            };

    private static string ValidateInput(CreateShiftTypeDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "Name")
                .WithData("detail", "Shift type name is required.");
        }

        // ERPNext Shift Type supports overnight/night shifts crossing midnight (e.g., 22:00 - 06:00).
        // Reject zero-duration shifts (StartTime == EndTime) or times outside [00:00, 24:00).
        if (input.StartTime < TimeSpan.Zero || input.StartTime >= TimeSpan.FromHours(24)
            || input.EndTime < TimeSpan.Zero || input.EndTime >= TimeSpan.FromHours(24)
            || input.EndTime == input.StartTime)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange)
                .WithData("detail", "Shift start time and end time must be valid times of day and cannot be identical.");
        }

        return input.Name.Trim();
    }

    private async Task EnsureUniqueNameAsync(Guid companyId, string normalizedName, Guid? excludeId)
    {
        var query = await _repository.GetQueryableAsync();
        var lower = normalizedName.ToLowerInvariant();
        var exists = query.Any(s =>
            s.CompanyId == companyId &&
            s.Name.ToLower() == lower &&
            (!excludeId.HasValue || s.Id != excludeId.Value));
        if (exists)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("entity", "ShiftType")
                .WithData("name", normalizedName);
        }
    }

    [Authorize(MyERPPermissions.Employees.Delete)]
    public async Task DeleteAsync(Guid id) => await _repository.DeleteAsync(id);
}
