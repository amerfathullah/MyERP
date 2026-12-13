using System;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Projects.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch153ParityTests
{
    [Theory]
    [InlineData("OLD-CODE", "NEW-CODE", true)]
    [InlineData("NEW-CODE", "NEW-CODE", false)]
    [InlineData(null, "NEW-CODE", false)]
    [InlineData("", "NEW-CODE", false)]
    public void Item_ShouldRenameItemLeadTime_TracksItemRename_PR68027(
        string? existingLeadTimeName,
        string newItemCode,
        bool expected)
    {
        Item.ShouldRenameItemLeadTime(existingLeadTimeName, newItemCode).ShouldBe(expected);
    }

    [Fact]
    public void MasterProductionSchedule_MrpBucketCapacityAndReleaseDate_PR68091_PR67991()
    {
        MasterProductionSchedule.ShouldAutoEnqueueMrpOnSubmit().ShouldBeFalse();

        MasterProductionSchedule.ComputeMrpBucketCapacity(12m, "Daily").ShouldBe(12m);
        MasterProductionSchedule.ComputeMrpBucketCapacity(12m, "Weekly").ShouldBe(84m);
        MasterProductionSchedule.ComputeMrpBucketCapacity(12m, "Monthly").ShouldBe(360m);
        MasterProductionSchedule.ComputeMrpBucketCapacity(0m, "Weekly").ShouldBe(0m);
        MasterProductionSchedule.ComputeMrpBucketCapacity(null, "Daily").ShouldBe(0m);

        var delivery = new DateTime(2026, 12, 20);
        MasterProductionSchedule.ComputeMrpReleaseDate(delivery, 2.2m)
            .ShouldBe(new DateTime(2026, 12, 17));
        MasterProductionSchedule.ComputeMrpReleaseDate(delivery, 0m)
            .ShouldBe(delivery);
    }

    [Fact]
    public void Project_HolidayListFieldVisibleForCollectProgressOrTemplate_PR69395()
    {
        Project.ShouldDisplayHolidayListField(collectProgress: true, projectTemplateId: null).ShouldBeTrue();
        Project.ShouldDisplayHolidayListField(collectProgress: false, projectTemplateId: Guid.NewGuid()).ShouldBeTrue();
        Project.ShouldDisplayHolidayListField(collectProgress: false, projectTemplateId: Guid.Empty).ShouldBeFalse();
        Project.ShouldDisplayHolidayListField(collectProgress: false, projectTemplateId: null).ShouldBeFalse();
    }
}
