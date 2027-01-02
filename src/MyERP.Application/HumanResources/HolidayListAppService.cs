using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.HumanResources;

[Authorize(MyERPPermissions.Employees.Default)]
public class HolidayListAppService : ApplicationService, IHolidayListAppService
{
    private readonly IRepository<HolidayList, Guid> _repository;

    public HolidayListAppService(IRepository<HolidayList, Guid> repository) => _repository = repository;

    public async Task<PagedResultDto<HolidayListDto>> GetListAsync(PagedAndSortedResultRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        var totalCount = query.Count();
        var items = query.OrderByDescending(h => h.Year).ThenBy(h => h.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<HolidayListDto>(totalCount, items.Select(x => ObjectMapper.Map<HolidayList, HolidayListDto>(x)).ToList());
    }

    public async Task<HolidayListDto> GetAsync(Guid id)
    {
        var hl = (await _repository.WithDetailsAsync()).First(h => h.Id == id);
        return ObjectMapper.Map<HolidayList, HolidayListDto>(hl);
    }

    [Authorize(MyERPPermissions.Employees.Create)]
    public async Task<HolidayListDto> CreateAsync(CreateHolidayListDto input)
    {
        if (input.Year < 1900 || input.Year > 2100)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Holiday list year {input.Year} is out of valid range (1900-2100).");
        }

        // Per ERPNext holiday_list.py: validate_days() — every holiday date must fall within the list's year
        foreach (var h in input.Holidays)
        {
            if (h.HolidayDate.Year != input.Year)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Holiday date {h.HolidayDate:yyyy-MM-dd} does not fall within Holiday List year {input.Year}.");
            }
        }

        // Keep at most one default HolidayList per Company + Year
        if (input.IsDefault)
        {
            var existingDefaults = (await _repository.GetQueryableAsync())
                .Where(x => x.CompanyId == input.CompanyId && x.Year == input.Year && x.IsDefault)
                .ToList();
            foreach (var prev in existingDefaults)
            {
                prev.IsDefault = false;
                await _repository.UpdateAsync(prev);
            }
        }

        var id = LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();
        var tenantId = LazyServiceProvider != null ? CurrentTenant.Id : null;
        var hl = new HolidayList(id, input.CompanyId, input.Name, input.Year, tenantId)
        {
            WeeklyOff = input.WeeklyOff,
            IsDefault = input.IsDefault,
        };
        foreach (var h in input.Holidays)
            hl.AddHoliday(new Holiday(Guid.NewGuid(), hl.Id, h.HolidayDate, h.Description, h.IsWeeklyOff, h.IsHalfDay));
        await _repository.InsertAsync(hl);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "HolidayList", hl.Id,
                "Created", hl.CompanyId,
                hl.Name, "Draft", "Active", CurrentUser.Id,
                $"Holiday list '{hl.Name}' ({hl.Year}) created with {hl.Holidays.Count} holidays", CurrentTenant.Id));
        }

        return LazyServiceProvider != null
            ? ObjectMapper.Map<HolidayList, HolidayListDto>(hl)
            : new HolidayListDto
            {
                Id = hl.Id,
                CompanyId = hl.CompanyId,
                Name = hl.Name,
                Year = hl.Year,
                WeeklyOff = hl.WeeklyOff,
                IsDefault = hl.IsDefault,
            };
    }

    [Authorize(MyERPPermissions.Employees.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        // Per ERPNext link-integrity: block deletion if referenced by ShiftType, Workstation, SLA, or AppointmentBookingSettings
        var shiftRepo = LazyServiceProvider?.LazyGetService<IRepository<ShiftType, Guid>>();
        if (shiftRepo != null && (await shiftRepo.GetQueryableAsync()).Any(s => s.HolidayListId == id))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot delete Holiday List because it is linked to one or more Shift Types.");
        }

        var wsRepo = LazyServiceProvider?.LazyGetService<IRepository<Manufacturing.Entities.Workstation, Guid>>();
        if (wsRepo != null && (await wsRepo.GetQueryableAsync()).Any(w => w.HolidayListId == id))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot delete Holiday List because it is linked to one or more Workstations.");
        }

        var slaRepo = LazyServiceProvider?.LazyGetService<IRepository<Support.Entities.ServiceLevelAgreement, Guid>>();
        if (slaRepo != null && (await slaRepo.GetQueryableAsync()).Any(s => s.HolidayListId == id))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot delete Holiday List because it is linked to one or more Service Level Agreements.");
        }

        var aptSettingsRepo = LazyServiceProvider?.LazyGetService<IRepository<CRM.Entities.AppointmentBookingSettings, Guid>>();
        if (aptSettingsRepo != null && (await aptSettingsRepo.GetQueryableAsync()).Any(s => s.HolidayListId == id))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot delete Holiday List because it is linked to Appointment Booking Settings.");
        }

        await _repository.DeleteAsync(id);
    }
}
