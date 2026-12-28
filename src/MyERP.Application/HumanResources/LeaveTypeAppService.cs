using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.HumanResources;

[Authorize(MyERPPermissions.Employees.Default)]
public class LeaveTypeAppService : ApplicationService, ILeaveTypeAppService
{
    private readonly IRepository<LeaveType, Guid> _repository;

    public LeaveTypeAppService(IRepository<LeaveType, Guid> repository)
        => _repository = repository;

    public async Task<PagedResultDto<LeaveTypeDetailDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = await _repository.GetQueryableAsync();
        var totalCount = query.Count();
        var items = query.OrderBy(t => t.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<LeaveTypeDetailDto>(totalCount,
            items.Select(ObjectMapper.Map<LeaveType, LeaveTypeDetailDto>).ToList());
    }

    public async Task<LeaveTypeDetailDto> GetAsync(Guid id)
        => ObjectMapper.Map<LeaveType, LeaveTypeDetailDto>(await _repository.GetAsync(id));

    [Authorize(MyERPPermissions.Employees.Create)]
    public async Task<LeaveTypeDetailDto> CreateAsync(CreateUpdateLeaveTypeDto input)
    {
        var normalizedName = ValidateInput(input);
        await EnsureUniqueNameAsync(normalizedName, excludeId: null);

        var maxCarryForward = input.AllowCarryForward ? (decimal)input.MaxCarryForwardDays : 0m;
        var expiryMonths = input.AllowCarryForward ? input.CarryForwardExpiryMonths : 0;

        var id = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var tenantId = LazyServiceProvider != null ? CurrentTenant.Id : null;
        var leaveType = new LeaveType(id, normalizedName, (decimal)input.MaxDaysAllowed, tenantId)
        {
            RequiresApproval = input.RequiresApproval,
            AllowCarryForward = input.AllowCarryForward,
            MaxCarryForwardDays = maxCarryForward,
            CarryForwardExpiryMonths = expiryMonths,
            IsPaidLeave = input.IsPaidLeave,
            IncludeHolidays = input.IncludeHolidays,
            AllowNegativeBalance = input.AllowNegativeBalance,
        };
        await _repository.InsertAsync(leaveType);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "LeaveType", leaveType.Id,
                "Created", Guid.Empty,
                leaveType.Name, "Draft", "Active", CurrentUser.Id,
                $"Leave type '{leaveType.Name}' created with {leaveType.MaxDaysAllowed} max days allowed", CurrentTenant.Id));
        }

        return MapDto(leaveType);
    }

    [Authorize(MyERPPermissions.Employees.Edit)]
    public async Task<LeaveTypeDetailDto> UpdateAsync(Guid id, CreateUpdateLeaveTypeDto input)
    {
        var normalizedName = ValidateInput(input);
        await EnsureUniqueNameAsync(normalizedName, excludeId: id);

        var leaveType = await _repository.GetAsync(id);
        leaveType.Name = normalizedName;
        leaveType.MaxDaysAllowed = (decimal)input.MaxDaysAllowed;
        leaveType.RequiresApproval = input.RequiresApproval;
        leaveType.AllowCarryForward = input.AllowCarryForward;
        leaveType.MaxCarryForwardDays = input.AllowCarryForward ? (decimal)input.MaxCarryForwardDays : 0m;
        leaveType.CarryForwardExpiryMonths = input.AllowCarryForward ? input.CarryForwardExpiryMonths : 0;
        leaveType.IsPaidLeave = input.IsPaidLeave;
        leaveType.IncludeHolidays = input.IncludeHolidays;
        leaveType.AllowNegativeBalance = input.AllowNegativeBalance;
        await _repository.UpdateAsync(leaveType);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "LeaveType", leaveType.Id,
                "Updated", Guid.Empty,
                leaveType.Name, "Active", "Active", CurrentUser.Id,
                $"Leave type '{leaveType.Name}' updated", CurrentTenant.Id));
        }

        return MapDto(leaveType);
    }

    private LeaveTypeDetailDto MapDto(LeaveType leaveType)
        => LazyServiceProvider != null
            ? ObjectMapper.Map<LeaveType, LeaveTypeDetailDto>(leaveType)
            : new LeaveTypeDetailDto
            {
                Id = leaveType.Id,
                Name = leaveType.Name,
                MaxDaysAllowed = (int)leaveType.MaxDaysAllowed,
                IsActive = leaveType.IsActive,
                RequiresApproval = leaveType.RequiresApproval,
                AllowCarryForward = leaveType.AllowCarryForward,
                MaxCarryForwardDays = (int)leaveType.MaxCarryForwardDays,
                CarryForwardExpiryMonths = leaveType.CarryForwardExpiryMonths,
                IsPaidLeave = leaveType.IsPaidLeave,
                IncludeHolidays = leaveType.IncludeHolidays,
                AllowNegativeBalance = leaveType.AllowNegativeBalance,
            };

    private static string ValidateInput(CreateUpdateLeaveTypeDto input)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", "Name")
                .WithData("detail", "Leave type name is required.");
        }

        if (input.MaxDaysAllowed < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "MaxDaysAllowed");
        }

        if (input.MaxCarryForwardDays < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "MaxCarryForwardDays");
        }

        if (input.CarryForwardExpiryMonths < 0)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "CarryForwardExpiryMonths");
        }

        return input.Name.Trim();
    }

    private async Task EnsureUniqueNameAsync(string normalizedName, Guid? excludeId)
    {
        var query = await _repository.GetQueryableAsync();
        var lower = normalizedName.ToLowerInvariant();
        var exists = query.Any(t =>
            t.Name.ToLower() == lower &&
            (!excludeId.HasValue || t.Id != excludeId.Value));
        if (exists)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("entity", "LeaveType")
                .WithData("name", normalizedName);
        }
    }

    [Authorize(MyERPPermissions.Employees.Delete)]
    public async Task DeleteAsync(Guid id) => await _repository.DeleteAsync(id);
}
