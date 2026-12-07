using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Projects;
using MyERP.Projects.Entities;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch109ParityTests
{
    [Fact]
    public async Task AssetRepair_Create_RejectsCapitalizedAsset_PR70525()
    {
        var companyId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asset = new Asset(assetId, companyId, "AST-1", "Lathe", new DateTime(2026, 1, 1), 10000m);
        asset.Submit();
        asset.MarkAsCapitalized(new DateTime(2026, 6, 1));

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.GetAsync(assetId).Returns(asset);

        var service = new AssetRepairAppService(
            Substitute.For<IRepository<AssetRepair, Guid>>(),
            assetRepo,
            Substitute.For<IRepository<AssetActivity, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            null!,
            null!);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetRepairDto
        {
            CompanyId = companyId,
            AssetId = assetId,
            FailureDate = new DateTime(2026, 12, 1),
            RepairCost = 500m,
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.AssetCannotBeMoved);
        ex.Data["status"].ShouldBe("Capitalized");
    }

    [Fact]
    public async Task AssetValueAdjustment_Create_RejectsDraftAndDisposedAssets_PR70525()
    {
        var companyId = Guid.NewGuid();

        AssetValueAdjustmentAppService BuildService(Asset asset)
        {
            var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
            assetRepo.GetAsync(asset.Id).Returns(asset);
            assetRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Asset, object>>[]>())
                .Returns(new[] { asset }.AsQueryable());

            return new AssetValueAdjustmentAppService(
                Substitute.For<IRepository<AssetValueAdjustment, Guid>>(),
                assetRepo,
                Substitute.For<IRepository<AssetActivity, Guid>>(),
                null!,
                null!,
                null!);
        }

        // Case 1: Draft asset rejected
        var draftAsset = new Asset(Guid.NewGuid(), companyId, "AST-DRAFT", "Draft Press", new DateTime(2026, 1, 1), 5000m);
        var draftEx = await Should.ThrowAsync<BusinessException>(() => BuildService(draftAsset).CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = companyId,
            AssetId = draftAsset.Id,
            Date = new DateTime(2026, 12, 1),
            NewAssetValue = 4000m,
            DifferenceAccountId = Guid.NewGuid(),
        }));
        draftEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (draftEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("must be submitted");

        // Case 2: Disposed/Capitalized asset rejected
        var capAsset = new Asset(Guid.NewGuid(), companyId, "AST-CAP", "Capitalized Press", new DateTime(2026, 1, 1), 5000m);
        capAsset.Submit();
        capAsset.MarkAsCapitalized(new DateTime(2026, 6, 1));
        var capEx = await Should.ThrowAsync<BusinessException>(() => BuildService(capAsset).CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = companyId,
            AssetId = capAsset.Id,
            Date = new DateTime(2026, 12, 1),
            NewAssetValue = 4000m,
            DifferenceAccountId = Guid.NewGuid(),
        }));
        capEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (capEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Capitalized");
    }

    [Fact]
    public void Project_UpdateProgress_CapsUnfinishedWorkBelow100AndStaysOpen_PR70249()
    {
        var companyId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        // 20000 tasks: 19999 completed, 1 still open -> 99.995% raw, must cap at 99.99 and stay Open
        var projectByCompletion = new Project(projectId, companyId, "PRJ-1", "Mega Project")
        {
            PercentCompleteMethod = PercentCompleteMethod.TaskCompletion,
        };
        var completionTasks = new List<ProjectTask>(capacity: 20001);
        for (int i = 0; i < 20000; i++)
        {
            var t = new ProjectTask(Guid.NewGuid(), projectId, $"T-{i}", $"Task {i}");
            t.Complete();
            completionTasks.Add(t);
        }
        completionTasks.Add(new ProjectTask(Guid.NewGuid(), projectId, "T-OPEN", "Last Task"));

        projectByCompletion.UpdateProgress(completionTasks);
        projectByCompletion.PercentComplete.ShouldBe(99.99m);
        projectByCompletion.Status.ShouldBe(ProjectStatus.Open);

        // TaskWeight: heavy completed task + tiny unfinished task -> caps at 99.99 and stays Open
        var projectByWeight = new Project(Guid.NewGuid(), companyId, "PRJ-2", "Weighted")
        {
            PercentCompleteMethod = PercentCompleteMethod.TaskWeight,
        };
        var doneTask = new ProjectTask(Guid.NewGuid(), projectByWeight.Id, "T-1", "Heavy") { TaskWeight = 10000m };
        doneTask.Complete();
        var openTask = new ProjectTask(Guid.NewGuid(), projectByWeight.Id, "T-2", "Tiny") { TaskWeight = 0.1m, Progress = 50m };
        projectByWeight.UpdateProgress(new[] { doneTask, openTask });
        projectByWeight.PercentComplete.ShouldBe(99.99m);
        projectByWeight.Status.ShouldBe(ProjectStatus.Open);

        // Once all tasks finish, hits 100 and auto-completes
        openTask.Complete();
        projectByWeight.UpdateProgress(new[] { doneTask, openTask });
        projectByWeight.PercentComplete.ShouldBe(100m);
        projectByWeight.Status.ShouldBe(ProjectStatus.Completed);
    }

    [Fact]
    public void DeferredAccounting_SimulateUpcomingPeriods_ClampsStopDateInProcessedPeriod_PR70167()
    {
        // Service Jan 1 - Jun 30, already booked through Mar 31 (alreadyBooked = 600 of 1200),
        // then ServiceStopDate set to Mar 15 (inside the already-processed March period).
        // Per PR #70167: remaining booking period clamps End = Max(StopDate, Start) so End >= Start
        // and final balance is recognized instead of returning empty due to inverted dates.
        var periods = DeferredAccountingService.SimulateUpcomingPeriods(
            serviceStartDate: new DateTime(2026, 1, 1),
            serviceEndDate: new DateTime(2026, 6, 30),
            serviceStopDate: new DateTime(2026, 3, 15),
            netAmount: 1200m,
            baseNetAmount: 1200m,
            basedOn: "Date",
            previousPostingDate: new DateTime(2026, 3, 31),
            alreadyBooked: 600m,
            alreadyBookedBase: 600m);

        periods.Count.ShouldBe(1);
        periods[0].Start.ShouldBe(new DateTime(2026, 4, 1));
        periods[0].End.ShouldBe(new DateTime(2026, 4, 1));
        periods[0].IsLast.ShouldBeTrue();
        periods[0].Amount.ShouldBe(600m);
    }
}
