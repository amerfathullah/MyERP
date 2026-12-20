using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Inventory;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.Entities;
using MyERP.Maintenance;
using MyERP.Maintenance.BackgroundJobs;
using MyERP.Maintenance.Entities;
using MyERP.Projects;
using MyERP.Projects.BackgroundJobs;
using MyERP.Projects.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Emailing;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 221:
/// - AssetMaintenanceAutoLogJob skips scrapped/sold/cancelled/draft assets when generating logs.
/// - SerialNo.UpdateMaintenanceStatus and SerialMaintenanceStatusJob compare expiry dates date-only.
/// - TaskOverdueJob normalizes AsOfDate to date-only and ignores tasks under Completed/Cancelled projects.
/// - DeliveryTripNotificationJob defers dispatch email until trip is in transit or departing on/before AsOfDate.
/// </summary>
public class UpstreamBatch221ParityTests
{
    [Fact]
    public async Task AssetMaintenanceAutoLogJob_SkipsScrappedAndDraftAssets()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var scrappedAsset = new Asset(Guid.NewGuid(), companyId, "AST-SCRAP", "Old Lathe", asOf.AddYears(-3), 10000m);
        scrappedAsset.Submit();
        scrappedAsset.Scrap(asOf.AddDays(-10));

        var activeAsset = new Asset(Guid.NewGuid(), companyId, "AST-ACT", "CNC Mill", asOf.AddYears(-1), 20000m);
        activeAsset.Submit();

        var maintScrapped = new AssetMaintenance(Guid.NewGuid(), companyId, scrappedAsset.Id);
        maintScrapped.AddTask("Lubricate", MaintenancePeriodicity.Monthly, asOf.AddMonths(-1), nextDueDate: asOf);

        var maintActive = new AssetMaintenance(Guid.NewGuid(), companyId, activeAsset.Id);
        maintActive.AddTask("Calibrate", MaintenancePeriodicity.Monthly, asOf.AddMonths(-1), nextDueDate: asOf);

        var maintRepo = Substitute.For<IRepository<AssetMaintenance, Guid>>();
        maintRepo.WithDetailsAsync(Arg.Any<Expression<Func<AssetMaintenance, object>>[]>())
            .Returns(Task.FromResult(new[] { maintScrapped, maintActive }.AsQueryable()));

        var insertedLogs = new List<AssetMaintenanceLog>();
        var logRepo = Substitute.For<IRepository<AssetMaintenanceLog, Guid>>();
        logRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<AssetMaintenanceLog>().AsQueryable()));
        logRepo.InsertAsync(Arg.Do<AssetMaintenanceLog>(l => insertedLogs.Add(l)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<AssetMaintenanceLog>()));

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.FindAsync(scrappedAsset.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Asset?>(scrappedAsset));
        assetRepo.FindAsync(activeAsset.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Asset?>(activeAsset));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var job = new AssetMaintenanceAutoLogJob(
            maintRepo, logRepo, assetRepo, guidGen, NullLogger<AssetMaintenanceAutoLogJob>.Instance);
        await job.ExecuteAsync(new AssetMaintenanceAutoLogJobArgs { CompanyId = companyId, AsOfDate = asOf });

        insertedLogs.ShouldHaveSingleItem();
        insertedLogs[0].AssetId.ShouldBe(activeAsset.Id);
        scrappedAsset.Status.ShouldBe(AssetStatus.Scrapped);
        activeAsset.Status.ShouldBe(AssetStatus.InMaintenance);
    }

    [Fact]
    public async Task SerialMaintenanceStatusJob_KeepsSerialUnderWarrantyOnExpiryDayDuringMidDayRun()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var midDayRun = new DateTime(2026, 6, 30, 15, 45, 0, DateTimeKind.Utc);

        var expiresToday = new SerialNo(Guid.NewGuid(), itemId, "SN-TODAY", companyId)
        {
            WarrantyExpiryDate = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc),
            MaintenanceStatus = "Out of Warranty",
        };
        var expiredYesterday = new SerialNo(Guid.NewGuid(), itemId, "SN-YEST", companyId)
        {
            WarrantyExpiryDate = new DateTime(2026, 6, 29, 0, 0, 0, DateTimeKind.Utc),
            MaintenanceStatus = "Under Warranty",
        };

        var serialRepo = Substitute.For<IRepository<SerialNo, Guid>>();
        serialRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { expiresToday, expiredYesterday }.AsQueryable()));
        serialRepo.UpdateAsync(Arg.Any<SerialNo>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<SerialNo>()));

        var job = new SerialMaintenanceStatusJob(serialRepo, NullLogger<SerialMaintenanceStatusJob>.Instance);
        await job.ExecuteAsync(new SerialMaintenanceStatusJobArgs { CompanyId = companyId, AsOfDate = midDayRun });

        expiresToday.MaintenanceStatus.ShouldBe("Under Warranty");
        expiredYesterday.MaintenanceStatus.ShouldBe("Out of Warranty");
    }

    [Fact]
    public async Task TaskOverdueJob_SkipsCompletedProjectsAndTasksDueTodayOnMidDayRun()
    {
        var companyId = Guid.NewGuid();
        var midDayRun = new DateTime(2026, 6, 30, 16, 0, 0, DateTimeKind.Utc);

        var openProject = new Project(Guid.NewGuid(), companyId, "PRJ-OPEN", "Active Rollout");
        var completedProject = new Project(Guid.NewGuid(), companyId, "PRJ-DONE", "Finished Rollout");
        completedProject.Complete();

        var dueTodayTask = new ProjectTask(Guid.NewGuid(), openProject.Id, "TSK-TODAY", "Due Today")
        {
            ExpectedEndDate = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc),
        };
        var overdueOpenTask = new ProjectTask(Guid.NewGuid(), openProject.Id, "TSK-LATE", "Late Task")
        {
            ExpectedEndDate = new DateTime(2026, 6, 29, 0, 0, 0, DateTimeKind.Utc),
        };
        var completedProjTask = new ProjectTask(Guid.NewGuid(), completedProject.Id, "TSK-OLD", "Old Task")
        {
            ExpectedEndDate = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { openProject, completedProject }.AsQueryable()));
        var taskRepo = Substitute.For<IRepository<ProjectTask, Guid>>();
        taskRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { dueTodayTask, overdueOpenTask, completedProjTask }.AsQueryable()));
        taskRepo.UpdateAsync(Arg.Any<ProjectTask>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<ProjectTask>()));

        var job = new TaskOverdueJob(taskRepo, projRepo, NullLogger<TaskOverdueJob>.Instance);
        await job.ExecuteAsync(new TaskOverdueJobArgs { CompanyId = companyId, AsOfDate = midDayRun });

        dueTodayTask.Status.ShouldBe(ProjectTaskStatus.Open);
        overdueOpenTask.Status.ShouldBe(ProjectTaskStatus.Overdue);
        completedProjTask.Status.ShouldBe(ProjectTaskStatus.Open);
    }

    [Fact]
    public async Task DeliveryTripNotificationJob_DoesNotEmailFutureScheduledTripsAheadOfDepartureDay()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 6, 15, 9, 0, 0, DateTimeKind.Utc);

        var todayTrip = new DeliveryTrip(Guid.NewGuid(), companyId, "DT-TODAY", "Ali", "WAA 1234", asOf.AddHours(2))
        {
            DriverEmail = "ali@example.com",
        };
        todayTrip.AddStop("123 Jalan Ampang");
        todayTrip.Schedule();

        var nextWeekTrip = new DeliveryTrip(Guid.NewGuid(), companyId, "DT-FUTURE", "Bala", "WBB 5678", asOf.AddDays(7))
        {
            DriverEmail = "bala@example.com",
        };
        nextWeekTrip.AddStop("456 Jalan Tun Razak");
        nextWeekTrip.Schedule();

        var tripRepo = Substitute.For<IRepository<DeliveryTrip, Guid>>();
        tripRepo.WithDetailsAsync(Arg.Any<Expression<Func<DeliveryTrip, object>>[]>())
            .Returns(Task.FromResult(new[] { todayTrip, nextWeekTrip }.AsQueryable()));
        tripRepo.UpdateAsync(Arg.Any<DeliveryTrip>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<DeliveryTrip>()));

        var emailSender = Substitute.For<IEmailSender>();

        var job = new DeliveryTripNotificationJob(tripRepo, emailSender, NullLogger<DeliveryTripNotificationJob>.Instance);
        await job.ExecuteAsync(new DeliveryTripNotificationJobArgs { CompanyId = companyId, AsOfDate = asOf });

        todayTrip.EmailNotificationSent.ShouldBeTrue();
        nextWeekTrip.EmailNotificationSent.ShouldBeFalse();
        await emailSender.Received(1).SendAsync("ali@example.com", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs?>());
        await emailSender.DidNotReceive().SendAsync("bala@example.com", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<AdditionalEmailSendingArgs?>());
    }
}
