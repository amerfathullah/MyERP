using System;
using System.Collections.Generic;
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
/// Every item row is generated separately from its own dates, periodicity and number of visits.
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

        var holidayLists = await _holidayListRepository.GetListAsync(h => h.CompanyId == schedule.CompanyId, includeDetails: true);

        if (schedule.Items.Count == 0)
        {
            // Asset-only schedules carry their dates on the header and have no item rows.
            foreach (var date in GetVisitDates(schedule.StartDate, schedule.EndDate, schedule.Periodicity, schedule.NoOfVisits, holidayLists))
            {
                schedule.AddDetail(new MaintenanceScheduleDetail(GuidGenerator.Create(), schedule.Id, date)
                {
                    ItemId = schedule.ItemId,
                    SerialNoId = schedule.SerialNoId,
                    SalesPersonId = schedule.SalesPersonId,
                });
            }

            return schedule.Details.Count;
        }

        foreach (var item in schedule.Items.OrderBy(i => i.RowNo))
        {
            foreach (var date in GetVisitDates(item.StartDate, item.EndDate, item.Periodicity, item.NoOfVisits, holidayLists))
            {
                schedule.AddDetail(new MaintenanceScheduleDetail(GuidGenerator.Create(), schedule.Id, date)
                {
                    MaintenanceScheduleItemId = item.Id,
                    ItemId = item.ItemId,
                    SerialNoId = item.SerialNoId,
                    SalesPersonId = item.SalesPersonId,
                });
            }
        }

        return schedule.Details.Count;
    }

    private static List<DateTime> GetVisitDates(
        DateTime startDate, DateTime endDate, string periodicity, int? requestedVisits, List<HolidayList> holidayLists)
    {
        var start = startDate.Date;
        var end = endDate.Date;
        var dateDiff = (end - start).Days;
        var noOfVisits = requestedVisits is > 0
            ? requestedVisits.Value
            : MaintenanceSchedule.ComputeNoOfVisits(start, end, periodicity);

        if (dateDiff > 0 && noOfVisits > dateDiff)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Number of visits ({noOfVisits}) cannot exceed the {dateDiff} days between Start Date and End Date.");
        }

        var addBy = dateDiff > 0 ? (double)dateDiff / noOfVisits : 0d;
        var dates = new List<DateTime>(noOfVisits);

        for (int i = 0; i < noOfVisits; i++)
        {
            // Advance BEFORE recording — visit 1 is start_date + interval, never the bare start date.
            var rawDate = start.AddDays((int)Math.Round((i + 1) * addBy, MidpointRounding.AwayFromZero));
            var scheduledDate = rawDate > end ? end : rawDate;

            var holidayList = holidayLists.FirstOrDefault(h => h.Year == scheduledDate.Year)
                ?? holidayLists.FirstOrDefault(h => h.IsDefault);

            dates.Add(holidayList == null ? scheduledDate : ShiftOffHoliday(scheduledDate, start, end, holidayList));
        }

        return dates;
    }

    /// <summary>
    /// Shifts BACKWARD off a holiday. If that goes before the start date, resets to the original
    /// date and shifts FORWARD instead (ERPNext PR #60486 / commit 3f5c260d0f).
    /// </summary>
    private static DateTime ShiftOffHoliday(DateTime scheduledDate, DateTime start, DateTime end, HolidayList holidayList)
    {
        var maxIterations = Math.Max(365, holidayList.Holidays.Count);
        var workingDate = scheduledDate;
        for (int iter = 0; iter < maxIterations && holidayList.IsHoliday(workingDate); iter++)
        {
            workingDate = workingDate.AddDays(-1);
        }

        if (workingDate < start)
        {
            workingDate = scheduledDate;
            for (int iter = 0; iter < maxIterations && holidayList.IsHoliday(workingDate); iter++)
            {
                workingDate = workingDate.AddDays(1);
            }
        }

        if (workingDate > end && workingDate != scheduledDate)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Every day from {start:yyyy-MM-dd} to {end:yyyy-MM-dd} is a holiday.");
        }

        return workingDate > end ? end : workingDate;
    }
}
