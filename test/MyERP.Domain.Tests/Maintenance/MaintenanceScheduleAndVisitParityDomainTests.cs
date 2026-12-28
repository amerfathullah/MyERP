using System;
using System.Collections.Generic;
using MyERP.Maintenance;
using MyERP.Maintenance.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests.Maintenance;

public class MaintenanceScheduleAndVisitParityDomainTests
{
    [Fact]
    public void ValidateEndDateVisits_EnforcesDateRangeAndPeriodicityMath()
    {
        var start = new DateTime(2026, 1, 1);

        // EndDate < StartDate -> InvalidDateRange
        var rangeEx = Should.Throw<BusinessException>(() =>
            MaintenanceSchedule.ValidateEndDateVisits(start, start.AddDays(-1), "Monthly", 1));
        rangeEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);

        // NoOfVisits > dateDiff -> ValidationFailed
        var excessEx = Should.Throw<BusinessException>(() =>
            MaintenanceSchedule.ValidateEndDateVisits(start, start.AddDays(5), "Random", 10));
        excessEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Mismatched NoOfVisits for Monthly over 1 year (expects ~12, not 4) -> ValidationFailed
        var mismatchEx = Should.Throw<BusinessException>(() =>
            MaintenanceSchedule.ValidateEndDateVisits(start, start.AddYears(1), "Monthly", 4));
        mismatchEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (mismatchEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("End Date");

        // Matching Quarterly (4 visits over 1 year) -> succeeds
        Should.NotThrow(() =>
            MaintenanceSchedule.ValidateEndDateVisits(start, start.AddYears(1), "Quarterly", 4));

        // Random periodicity accepts any visit count <= dateDiff
        Should.NotThrow(() =>
            MaintenanceSchedule.ValidateEndDateVisits(start, start.AddDays(60), "Random", 5));
    }

    [Fact]
    public void ValidateSerialNoForSchedule_EnforcesEligibilityAndReturnsCustomerWarning()
    {
        var itemId = Guid.NewGuid();
        var otherItemId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var otherCustomerId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var startDate = new DateTime(2026, 6, 1);

        // Wrong item
        Should.Throw<BusinessException>(() =>
            MaintenanceSchedule.ValidateSerialNoForSchedule(
                "SN-001", otherItemId, null, customerId, null, null, itemId, customerId, startDate));

        // Still in stock in warehouse
        Should.Throw<BusinessException>(() =>
            MaintenanceSchedule.ValidateSerialNoForSchedule(
                "SN-001", itemId, warehouseId, null, null, null, itemId, customerId, startDate));

        // Still under warranty on start date
        Should.Throw<BusinessException>(() =>
            MaintenanceSchedule.ValidateSerialNoForSchedule(
                "SN-001", itemId, null, customerId, new DateTime(2026, 6, 15), null, itemId, customerId, startDate));

        // Already under AMC on start date
        Should.Throw<BusinessException>(() =>
            MaintenanceSchedule.ValidateSerialNoForSchedule(
                "SN-001", itemId, null, customerId, null, new DateTime(2026, 7, 1), itemId, customerId, startDate));

        // Maintenance start before delivery date
        Should.Throw<BusinessException>(() =>
            MaintenanceSchedule.ValidateSerialNoForSchedule(
                "SN-001", itemId, null, customerId, null, null, itemId, customerId, startDate, new DateTime(2026, 6, 2)));

        // Different customer -> non-blocking warning
        var warning = MaintenanceSchedule.ValidateSerialNoForSchedule(
            "SN-001", itemId, null, otherCustomerId, new DateTime(2026, 5, 1), null, itemId, customerId, startDate);
        warning.ShouldNotBeNull();
        warning!.ShouldContain("different customer");

        // Valid delivered serial past warranty -> no warning
        var ok = MaintenanceSchedule.ValidateSerialNoForSchedule(
            "SN-001", itemId, null, customerId, new DateTime(2026, 5, 1), null, itemId, customerId, startDate);
        ok.ShouldBeNull();
    }

    [Fact]
    public void MaintenanceVisit_StateGuards_BlockTransitionsFromCompletedOrCancelled()
    {
        var companyId = Guid.NewGuid();

        var cancelled = new MaintenanceVisit(Guid.NewGuid(), companyId, new DateTime(2026, 6, 1), "Scheduled");
        cancelled.Cancel();
        Should.Throw<BusinessException>(() => cancelled.Complete());
        Should.Throw<BusinessException>(() => cancelled.PartiallyComplete());

        var completed = new MaintenanceVisit(Guid.NewGuid(), companyId, new DateTime(2026, 6, 1), "Scheduled");
        completed.Complete();
        Should.Throw<BusinessException>(() => completed.PartiallyComplete());
    }

    [Fact]
    public void MaintenanceVisit_IsEarlierThan_UsesDateThenVisitTime()
    {
        var companyId = Guid.NewGuid();
        var morning = new MaintenanceVisit(Guid.NewGuid(), companyId, new DateTime(2026, 6, 10), "Scheduled")
        {
            VisitTime = "09:00"
        };
        var afternoon = new MaintenanceVisit(Guid.NewGuid(), companyId, new DateTime(2026, 6, 10), "Scheduled")
        {
            VisitTime = "14:30"
        };

        morning.IsEarlierThan(afternoon).ShouldBeTrue();
        afternoon.IsEarlierThan(morning).ShouldBeFalse();
    }

    [Fact]
    public void MaintenanceVisit_ComputeScheduleDetailStatus_PrefersCompletedOverPartialAndRevertsWhenCancelled()
    {
        var companyId = Guid.NewGuid();
        var partial = new MaintenanceVisit(Guid.NewGuid(), companyId, new DateTime(2026, 6, 12), "Scheduled");
        partial.PartiallyComplete();

        var completed = new MaintenanceVisit(Guid.NewGuid(), companyId, new DateTime(2026, 6, 10), "Scheduled");
        completed.Complete();

        // Completed takes precedence even if partial has a later date
        var (status1, date1) = MaintenanceVisit.ComputeScheduleDetailStatus(new[] { partial, completed });
        status1.ShouldBe("Fully Completed");
        date1.ShouldBe(new DateTime(2026, 6, 10));

        // When completed is cancelled, falls back to Partially Completed
        completed.Cancel();
        var (status2, date2) = MaintenanceVisit.ComputeScheduleDetailStatus(new[] { partial, completed });
        status2.ShouldBe("Partially Completed");
        date2.ShouldBe(new DateTime(2026, 6, 12));

        // When all visits are cancelled, reverts to Pending with null ActualDate
        partial.Cancel();
        var (status3, date3) = MaintenanceVisit.ComputeScheduleDetailStatus(new[] { partial, completed });
        status3.ShouldBe("Pending");
        date3.ShouldBeNull();
    }
}
