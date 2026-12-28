using System;
using MyERP.Support;
using MyERP.Support.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests.Support;

public class ServiceLevelAgreementAndIssueParityDomainTests
{
    private readonly Guid _companyId = Guid.NewGuid();

    [Fact]
    public void Sla_IsValidOn_ChecksActiveAndStartEndDates()
    {
        var sla = new ServiceLevelAgreement(Guid.NewGuid(), _companyId, "2026 SLA", 24, 4)
        {
            StartDate = new DateTime(2026, 1, 1),
            EndDate = new DateTime(2026, 12, 31),
            IsActive = true,
        };

        sla.IsValidOn(new DateTime(2026, 6, 15)).ShouldBeTrue();
        sla.IsValidOn(new DateTime(2025, 12, 31)).ShouldBeFalse();
        sla.IsValidOn(new DateTime(2027, 1, 1)).ShouldBeFalse();

        sla.IsActive = false;
        sla.IsValidOn(new DateTime(2026, 6, 15)).ShouldBeFalse();
    }

    [Fact]
    public void Sla_ValidatePrioritiesAndSchedule_RejectsDuplicatesAndInvalidRanges()
    {
        var sla = new ServiceLevelAgreement(Guid.NewGuid(), _companyId, "Dup Priority SLA", 24, 4);
        sla.AddPriority(new ServiceLevelPriority(Guid.NewGuid(), sla.Id, "High", 2m, 8m) { IsDefault = true });
        sla.AddPriority(new ServiceLevelPriority(Guid.NewGuid(), sla.Id, "high", 1m, 4m));

        var dupEx = Should.Throw<BusinessException>(() => sla.ValidatePriorities());
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (dupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("repeated");

        // StartDate > EndDate rejected
        var dateSla = new ServiceLevelAgreement(Guid.NewGuid(), _companyId, "Bad Dates", 24, 4)
        {
            StartDate = new DateTime(2026, 6, 10),
            EndDate = new DateTime(2026, 6, 1),
        };
        Should.Throw<BusinessException>(() => dateSla.ValidateScheduleAndDates())
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);

        // Equal StartTime == EndTime rejected
        var equalTimeSla = new ServiceLevelAgreement(Guid.NewGuid(), _companyId, "Equal Time", 24, 4);
        equalTimeSla.AddServiceDay(new ServiceDay(Guid.NewGuid(), equalTimeSla.Id, DayOfWeek.Monday, TimeSpan.FromHours(9), TimeSpan.FromHours(9)));
        Should.Throw<BusinessException>(() => equalTimeSla.ValidateScheduleAndDates())
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidDateRange);

        // Duplicate weekday rejected
        var dupDaySla = new ServiceLevelAgreement(Guid.NewGuid(), _companyId, "Dup Day", 24, 4);
        dupDaySla.AddServiceDay(new ServiceDay(Guid.NewGuid(), dupDaySla.Id, DayOfWeek.Monday, TimeSpan.FromHours(9), TimeSpan.FromHours(17)));
        dupDaySla.AddServiceDay(new ServiceDay(Guid.NewGuid(), dupDaySla.Id, DayOfWeek.Monday, TimeSpan.FromHours(10), TimeSpan.FromHours(18)));
        Should.Throw<BusinessException>(() => dupDaySla.ValidateScheduleAndDates())
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public void Issue_UpdateDetails_DetectsSlaScopeChangeAndBlocksClosedOrCancelled()
    {
        var issue = new Issue(Guid.NewGuid(), _companyId, "Initial Subject")
        {
            Priority = "Medium",
            CustomerId = Guid.NewGuid(),
        };

        // Subject-only edit -> slaScopeChanged == false
        var sameScope = issue.UpdateDetails("Renamed Subject", "Body", "Medium", "Bug", issue.CustomerId, null, "Email");
        sameScope.ShouldBeFalse();
        issue.Subject.ShouldBe("Renamed Subject");

        // Priority change -> slaScopeChanged == true
        var priorityChanged = issue.UpdateDetails("Renamed Subject", "Body", "Urgent", "Bug", issue.CustomerId, null, "Email");
        priorityChanged.ShouldBeTrue();
        issue.Priority.ShouldBe("Urgent");

        // Closed issue cannot be edited
        issue.Resolve("Fixed");
        Should.Throw<BusinessException>(() =>
            issue.UpdateDetails("After Close", null, "Low", null, null, null, null))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }
}
