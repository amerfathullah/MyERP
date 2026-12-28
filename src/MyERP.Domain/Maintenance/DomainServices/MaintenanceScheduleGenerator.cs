using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.HumanResources.Entities;
using MyERP.Maintenance.Entities;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Domain.Services;

namespace MyERP.Maintenance.DomainServices;

/// <summary>
/// Generates evenly-spaced Maintenance Schedule visit dates with holiday awareness, per ERPNext
/// maintenance_schedule.py's create_schedule_list/validate_schedule_date_for_holiday_list (gotcha
/// #850): each visit advances one interval before being recorded (never the bare start date), and a
/// visit landing on a holiday shifts backward day-by-day, capped at the holiday list's own count.
///
/// Shared by both places that create/regenerate a Maintenance Schedule's details — the Assets
/// module's create-time auto-generation and the standalone Maintenance module's manual "Generate
/// Schedule" action — so both paths always use the same, holiday-aware algorithm rather than two
/// independently-maintained copies.
/// </summary>
public class MaintenanceScheduleGenerator : DomainService
{
    private readonly IRepository<HolidayList, Guid> _holidayListRepository;

    public MaintenanceScheduleGenerator(IRepository<HolidayList, Guid> holidayListRepository)
    {
        _holidayListRepository = holidayListRepository;
    }

    /// <summary>
    /// Clears and regenerates <paramref name="schedule"/>'s visit details. Returns the number of
    /// visits generated.
    /// </summary>
    public async Task<int> GenerateAsync(MaintenanceSchedule schedule)
    {
        if (schedule.EndDate.Date < schedule.StartDate.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidDateRange)
                .WithData("detail", "Maintenance Schedule End Date cannot be before Start Date.");
        }

        schedule.ClearDetails();

        var dateDiff = (schedule.EndDate.Date - schedule.StartDate.Date).Days;
        var daysInPeriod = GetDaysInPeriod(schedule.Periodicity);
        var noOfVisits = schedule.NoOfVisits is > 0
            ? schedule.NoOfVisits.Value
            : (daysInPeriod > 0 ? Math.Max(1, dateDiff / daysInPeriod) : 1);

        if (dateDiff > 0 && noOfVisits > dateDiff)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Number of visits ({noOfVisits}) cannot exceed the {dateDiff} days between Start Date and End Date.");
        }

        var addBy = dateDiff > 0 ? (double)dateDiff / noOfVisits : 0d;

        var holidayLists = await _holidayListRepository.GetListAsync(h => h.CompanyId == schedule.CompanyId, includeDetails: true);

        for (int i = 0; i < noOfVisits; i++)
        {
            // Advance BEFORE recording — visit 1 is start_date + interval, never the bare start date.
            var rawDate = schedule.StartDate.Date.AddDays((int)Math.Round((i + 1) * addBy, MidpointRounding.AwayFromZero));
            var scheduledDate = rawDate > schedule.EndDate.Date ? schedule.EndDate.Date : rawDate;

            var holidayList = holidayLists.FirstOrDefault(h => h.Year == scheduledDate.Year)
                ?? holidayLists.FirstOrDefault(h => h.IsDefault);

            if (holidayList != null)
            {
                // Shift BACKWARD off a holiday. If shifting backward pushes before schedule.StartDate,
                // reset to original scheduled date and shift FORWARD instead (ERPNext PR #60486 / commit 3f5c260d0f).
                var workingDate = scheduledDate;
                var maxIterations = Math.Max(365, holidayList.Holidays.Count);
                for (int iter = 0; iter < maxIterations && holidayList.IsHoliday(workingDate); iter++)
                {
                    workingDate = workingDate.AddDays(-1);
                }

                if (workingDate < schedule.StartDate.Date)
                {
                    workingDate = scheduledDate;
                    for (int iter = 0; iter < maxIterations && holidayList.IsHoliday(workingDate); iter++)
                    {
                        workingDate = workingDate.AddDays(1);
                    }
                }

                if (workingDate > schedule.EndDate.Date && workingDate != scheduledDate)
                {
                    throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Every day from {schedule.StartDate:yyyy-MM-dd} to {schedule.EndDate:yyyy-MM-dd} is a holiday.");
                }

                scheduledDate = workingDate > schedule.EndDate.Date ? schedule.EndDate.Date : workingDate;
            }

            schedule.AddDetail(new MaintenanceScheduleDetail(GuidGenerator.Create(), schedule.Id, scheduledDate));
        }

        return noOfVisits;
    }

    public static int GetDaysInPeriod(string periodicity) => periodicity switch
    {
        "Weekly" => 7,
        "Monthly" => 30,
        "Quarterly" => 91,
        "HalfYearly" or "Half Yearly" => 182,
        "Yearly" => 365,
        "TwoYearly" => 730,
        "ThreeYearly" => 1095,
        _ => 30
    };
}
