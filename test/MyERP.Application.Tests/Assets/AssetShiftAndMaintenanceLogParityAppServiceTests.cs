using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Assets.Entities;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Maintenance;
using MyERP.Maintenance.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Assets;

public abstract class AssetShiftAndMaintenanceLogParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task AssetShiftFactorAppService_EnforcesSingleDefault_AndCaseInsensitiveUniqueName()
    {
        var service = GetRequiredService<IAssetShiftFactorAppService>();

        var single = await service.CreateAsync(new CreateUpdateAssetShiftFactorDto
        {
            ShiftName = "Single Shift Parity",
            Factor = 1.0m,
            IsDefault = true,
        });
        single.IsDefault.ShouldBeTrue();

        // Duplicate name rejected case-insensitively
        var dupName = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetShiftFactorDto
        {
            ShiftName = "single shift parity",
            Factor = 1.5m,
            IsDefault = false,
        }));
        dupName.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        // Second default rejected per ERPNext asset_shift_factor.py validate_default()
        var dupDefault = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetShiftFactorDto
        {
            ShiftName = "Double Shift Parity",
            Factor = 2.0m,
            IsDefault = true,
        }));
        dupDefault.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        var dbl = await service.CreateAsync(new CreateUpdateAssetShiftFactorDto
        {
            ShiftName = "Double Shift Parity",
            Factor = 2.0m,
            IsDefault = false,
        });

        // Unsetting old default allows setting new default
        await service.UpdateAsync(single.Id, new CreateUpdateAssetShiftFactorDto
        {
            ShiftName = single.ShiftName,
            Factor = 1.0m,
            IsDefault = false,
        });

        var promoted = await service.UpdateAsync(dbl.Id, new CreateUpdateAssetShiftFactorDto
        {
            ShiftName = dbl.ShiftName,
            Factor = 2.0m,
            IsDefault = true,
        });
        promoted.IsDefault.ShouldBeTrue();
    }

    [Fact]
    public async Task AssetMaintenanceTeamAppService_AllowsRemovingMemberWithOnlyCancelledTasks_AndEnforcesUniqueName()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var employeeRepo = GetRequiredService<IRepository<Employee, Guid>>();
            var assetRepo = GetRequiredService<IRepository<Asset, Guid>>();
            var maintenanceRepo = GetRequiredService<IRepository<AssetMaintenance, Guid>>();
            var teamService = GetRequiredService<IAssetMaintenanceTeamAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Team Parity Co"), autoSave: true);
            var manager = await employeeRepo.InsertAsync(new Employee(Guid.NewGuid(), company.Id, "EMP-P-1", "Manager P"), autoSave: true);
            var formerTech = await employeeRepo.InsertAsync(new Employee(Guid.NewGuid(), company.Id, "EMP-P-2", "Tech P"), autoSave: true);

            var team = await teamService.CreateAsync(new CreateUpdateAssetMaintenanceTeamDto
            {
                CompanyId = company.Id,
                TeamName = "Parity Maintenance Crew",
                MaintenanceManagerId = manager.Id,
                Members = new List<AssetMaintenanceTeamMemberDto>
                {
                    new() { EmployeeId = manager.Id, MaintenanceRole = "Manager" },
                    new() { EmployeeId = formerTech.Id, MaintenanceRole = "Technician" },
                },
            });

            // Case-insensitive duplicate team name in same company rejected
            var dupTeam = await Should.ThrowAsync<BusinessException>(() => teamService.CreateAsync(new CreateUpdateAssetMaintenanceTeamDto
            {
                CompanyId = company.Id,
                TeamName = "parity maintenance crew",
                Members = new List<AssetMaintenanceTeamMemberDto>(),
            }));
            dupTeam.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

            var asset = await assetRepo.InsertAsync(new Asset(Guid.NewGuid(), company.Id, "AST-TP-1", "Compressor", DateTime.UtcNow, 5000m), autoSave: true);
            var maintenance = new AssetMaintenance(Guid.NewGuid(), company.Id, asset.Id)
            {
                MaintenanceTeamId = team.Id,
                MaintenanceManagerId = manager.Id,
            };
            var cancelledTask = maintenance.AddTask("Retired Check", MaintenancePeriodicity.Monthly, DateTime.UtcNow, assignToEmployeeId: formerTech.Id);
            cancelledTask.MaintenanceStatus = AssetMaintenanceStatus.Cancelled;
            await maintenanceRepo.InsertAsync(maintenance, autoSave: true);

            // Removing formerTech succeeds because their only task is Cancelled
            var updated = await teamService.UpdateAsync(team.Id, new CreateUpdateAssetMaintenanceTeamDto
            {
                CompanyId = company.Id,
                TeamName = "Parity Maintenance Crew",
                MaintenanceManagerId = manager.Id,
                Members = new List<AssetMaintenanceTeamMemberDto>
                {
                    new() { EmployeeId = manager.Id, MaintenanceRole = "Manager" },
                },
            });
            updated.Members.Count.ShouldBe(1);

            // Non-existent ID returns clean BusinessException(EntityNotFound)
            var missingEx = await Should.ThrowAsync<BusinessException>(() => teamService.GetAsync(Guid.NewGuid()));
            missingEx.Code.ShouldBe(MyERPDomainErrorCodes.EntityNotFound);
        });
    }

    [Fact]
    public async Task AssetMaintenanceLogAppService_ValidatesTaskBelonging_AndRevertsTaskScheduleOnCancel()
    {
        Guid companyId = default;
        Guid assetId = default;
        Guid maintenanceId = default;
        Guid taskId = default;
        Guid initialLogId = default;
        var startDate = DateTime.UtcNow.Date.AddMonths(-2);
        var originalDueDate = startDate.AddMonths(1);

        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var assetRepo = GetRequiredService<IRepository<Asset, Guid>>();
            var maintenanceRepo = GetRequiredService<IRepository<AssetMaintenance, Guid>>();
            var logRepo = GetRequiredService<IRepository<AssetMaintenanceLog, Guid>>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Log Parity Co"), autoSave: true);
            companyId = company.Id;

            var asset = new Asset(Guid.NewGuid(), companyId, "AST-LP-1", "Chiller", startDate, 12000m);
            asset.Submit();
            asset.SetInMaintenance();
            await assetRepo.InsertAsync(asset, autoSave: true);
            assetId = asset.Id;

            var maintenance = new AssetMaintenance(Guid.NewGuid(), companyId, assetId)
            {
                AssetName = asset.AssetName,
            };
            var task = maintenance.AddTask("Coolant Check", MaintenancePeriodicity.Monthly, startDate, nextDueDate: originalDueDate);
            await maintenanceRepo.InsertAsync(maintenance, autoSave: true);
            maintenanceId = maintenance.Id;
            taskId = task.Id;

            var log = new AssetMaintenanceLog(
                Guid.NewGuid(),
                companyId,
                maintenanceId,
                taskId,
                assetId,
                task.MaintenanceTask,
                originalDueDate,
                MaintenancePeriodicity.Monthly);
            log.CheckOverdue(DateTime.UtcNow.Date);
            await logRepo.InsertAsync(log, autoSave: true);
            initialLogId = log.Id;
        });

        var logService = GetRequiredService<IAssetMaintenanceLogAppService>();

        // CreateAsync rejects mismatched TaskId
        var badTaskEx = await Should.ThrowAsync<BusinessException>(() => logService.CreateAsync(new CreateUpdateAssetMaintenanceLogDto
        {
            CompanyId = companyId,
            AssetMaintenanceId = maintenanceId,
            AssetMaintenanceTaskId = Guid.NewGuid(),
            AssetId = assetId,
            MaintenanceTask = "Invalid Task",
            DueDate = DateTime.UtcNow.Date,
            Periodicity = MaintenancePeriodicity.Monthly,
        }));
        badTaskEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // CompleteAsync rejects future date
        var futureEx = await Should.ThrowAsync<BusinessException>(() => logService.CompleteAsync(initialLogId, new CompleteAssetMaintenanceLogDto
        {
            CompletionDate = DateTime.UtcNow.Date.AddDays(3),
            ActionsPerformed = "Future test",
        }));
        futureEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Complete log with today's date -> advances task NextDueDate & auto-creates next log
        var completionDate = DateTime.UtcNow.Date;
        await logService.CompleteAsync(initialLogId, new CompleteAssetMaintenanceLogDto
        {
            CompletionDate = completionDate,
            ActionsPerformed = "Replaced coolant",
            Cost = 0m,
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var maintenanceRepo = GetRequiredService<IRepository<AssetMaintenance, Guid>>();
            var query = await maintenanceRepo.WithDetailsAsync(m => m.Tasks);
            var maintenance = query.Single(m => m.Id == maintenanceId);
            var task = maintenance.Tasks.Single(t => t.Id == taskId);
            task.LastCompletionDate!.Value.Date.ShouldBe(completionDate);
            task.NextDueDate!.Value.Date.ShouldBe(completionDate.AddMonths(1));
        });

        // Cancel the completed log -> reverts task schedule & cancels auto-created future open log
        await logService.CancelAsync(initialLogId);

        await WithUnitOfWorkAsync(async () =>
        {
            var maintenanceRepo = GetRequiredService<IRepository<AssetMaintenance, Guid>>();
            var logRepo = GetRequiredService<IRepository<AssetMaintenanceLog, Guid>>();

            var query = await maintenanceRepo.WithDetailsAsync(m => m.Tasks);
            var maintenance = query.Single(m => m.Id == maintenanceId);
            var task = maintenance.Tasks.Single(t => t.Id == taskId);
            task.LastCompletionDate.ShouldBeNull();
            task.NextDueDate!.Value.Date.ShouldBe(originalDueDate);

            var allLogs = await logRepo.GetListAsync(l => l.AssetMaintenanceTaskId == taskId);
            allLogs.All(l => l.Status == AssetMaintenanceStatus.Cancelled).ShouldBeTrue();
        });
    }

    [Fact]
    public async Task AssetMaintenanceLogAppService_CancelOpenLog_CancelsTaskAndResetsAssetMaintenanceStatus()
    {
        Guid companyId = default;
        Guid assetId = default;
        Guid maintenanceId = default;
        Guid taskId = default;
        Guid openLogId = default;

        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var assetRepo = GetRequiredService<IRepository<Asset, Guid>>();
            var maintenanceRepo = GetRequiredService<IRepository<AssetMaintenance, Guid>>();
            var logRepo = GetRequiredService<IRepository<AssetMaintenanceLog, Guid>>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Open Cancel Co"), autoSave: true);
            companyId = company.Id;

            var asset = new Asset(Guid.NewGuid(), companyId, "AST-OC-1", "Generator", DateTime.UtcNow.Date.AddDays(-10), 8000m);
            asset.Submit();
            asset.SetInMaintenance();
            await assetRepo.InsertAsync(asset, autoSave: true);
            assetId = asset.Id;

            var maintenance = new AssetMaintenance(Guid.NewGuid(), companyId, assetId);
            var task = maintenance.AddTask("Oil Filter", MaintenancePeriodicity.Monthly, DateTime.UtcNow.Date.AddDays(-5), nextDueDate: DateTime.UtcNow.Date);
            await maintenanceRepo.InsertAsync(maintenance, autoSave: true);
            maintenanceId = maintenance.Id;
            taskId = task.Id;

            var log = new AssetMaintenanceLog(
                Guid.NewGuid(), companyId, maintenanceId, taskId, assetId,
                task.MaintenanceTask, DateTime.UtcNow.Date, MaintenancePeriodicity.Monthly);
            await logRepo.InsertAsync(log, autoSave: true);
            openLogId = log.Id;
        });

        var logService = GetRequiredService<IAssetMaintenanceLogAppService>();
        await logService.CancelAsync(openLogId);

        await WithUnitOfWorkAsync(async () =>
        {
            var maintenanceRepo = GetRequiredService<IRepository<AssetMaintenance, Guid>>();
            var assetRepo = GetRequiredService<IRepository<Asset, Guid>>();

            var mQuery = await maintenanceRepo.WithDetailsAsync(m => m.Tasks);
            var task = mQuery.Single(m => m.Id == maintenanceId).Tasks.Single(t => t.Id == taskId);
            task.MaintenanceStatus.ShouldBe(AssetMaintenanceStatus.Cancelled);

            var asset = await assetRepo.GetAsync(assetId);
            asset.Status.ShouldBe(AssetStatus.Submitted);
        });
    }
}
