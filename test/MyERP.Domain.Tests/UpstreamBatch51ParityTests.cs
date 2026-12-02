using System;
using System.Collections.Generic;
using MyERP.Support.Entities;
using Shouldly;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 51: SLA working-hours deadline and hold-duration calculations
/// excluding configured HolidayList calendar dates (mirroring ERPNext get_expected_time_for).
/// </summary>
public class UpstreamBatch51ParityTests
{
    private static ServiceLevelAgreement CreateMonFriSla()
    {
        var sla = new ServiceLevelAgreement(Guid.NewGuid(), Guid.NewGuid(), "Standard SLA", 8, 4);
        foreach (var day in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday })
        {
            sla.AddServiceDay(new ServiceDay(Guid.NewGuid(), sla.Id, day, TimeSpan.FromHours(9), TimeSpan.FromHours(17)));
        }
        return sla;
    }

    [Fact]
    public void Sla_ComputeDeadline_SkipsHolidayDatesInServiceWindows()
    {
        var sla = CreateMonFriSla();
        // 2026-11-30 is Monday; 2026-12-01 is Tuesday (holiday); 2026-12-02 is Wednesday
        var start = new DateTime(2026, 11, 30, 15, 0, 0);
        var holidays = new[] { new DateTime(2026, 12, 1) };

        // 2h on Monday (15:00-17:00), skip Tuesday holiday, 2h on Wednesday (09:00-11:00)
        var deadline = sla.ComputeDeadline(start, 4m, holidays);

        deadline.ShouldBe(new DateTime(2026, 12, 2, 11, 0, 0));
    }

    [Fact]
    public void Sla_ComputeDeadline_SkipsHolidayDatesWhenNoServiceDaysConfigured()
    {
        var sla = new ServiceLevelAgreement(Guid.NewGuid(), Guid.NewGuid(), "24x7 SLA", 24, 12);
        var start = new DateTime(2026, 11, 30, 20, 0, 0);
        var holidays = new[] { new DateTime(2026, 12, 1) };

        // 4h left on Nov 30 (20:00-24:00), skip Dec 1 holiday completely, 2h on Dec 2 (00:00-02:00)
        var deadline = sla.ComputeDeadline(start, 6m, holidays);

        deadline.ShouldBe(new DateTime(2026, 12, 2, 2, 0, 0));
    }

    [Fact]
    public void Sla_GetWorkingHoursBetween_ExcludesHolidayDates()
    {
        var sla = CreateMonFriSla();
        var from = new DateTime(2026, 11, 30, 9, 0, 0);
        var to = new DateTime(2026, 12, 2, 17, 0, 0);
        var holidays = new[] { new DateTime(2026, 12, 1) };

        // Without holiday: Mon 8h + Tue 8h + Wed 8h = 24h
        sla.GetWorkingHoursBetween(from, to).ShouldBe(24m);
        // With Tuesday holiday: Mon 8h + Wed 8h = 16h
        sla.GetWorkingHoursBetween(from, to, holidays).ShouldBe(16m);
    }
}
