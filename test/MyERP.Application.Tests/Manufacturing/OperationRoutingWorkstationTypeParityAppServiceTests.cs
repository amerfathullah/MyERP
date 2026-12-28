using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Manufacturing.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Manufacturing;

public abstract class OperationRoutingWorkstationTypeParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task OperationAppService_DefaultsDescription_EnforcesUniqueName_AndValidatesSubOperations()
    {
        var opService = GetRequiredService<IOperationAppService>();

        var sub = await opService.CreateAsync(new CreateOperationDto
        {
            Name = "Mfg-SubOp-Cut",
            Description = "   ",
            IsActive = true,
        });
        sub.Description.ShouldBe("Mfg-SubOp-Cut");

        var dupCreate = await Should.ThrowAsync<BusinessException>(() => opService.CreateAsync(new CreateOperationDto
        {
            Name = "mfg-subop-cut",
            IsActive = true,
        }));
        dupCreate.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        var parent = await opService.CreateAsync(new CreateOperationDto
        {
            Name = "Mfg-ParentOp-Frame",
            IsActive = true,
            SubOperations =
            [
                new CreateSubOperationDto { OperationId = sub.Id, TimeInMins = 25m, Description = "Cut frame" },
            ],
        });
        parent.TotalOperationTime.ShouldBe(25m);

        var renamed = await opService.UpdateAsync(parent.Id, new CreateOperationDto
        {
            Name = "Mfg-ParentOp-Frame-V2",
            Description = "",
            IsActive = true,
            SubOperations =
            [
                new CreateSubOperationDto { OperationId = sub.Id, TimeInMins = 30m },
            ],
        });
        renamed.Name.ShouldBe("Mfg-ParentOp-Frame-V2");
        renamed.Description.ShouldBe("Mfg-ParentOp-Frame-V2");
        renamed.TotalOperationTime.ShouldBe(30m);

        var selfRefEx = await Should.ThrowAsync<BusinessException>(() => opService.UpdateAsync(parent.Id, new CreateOperationDto
        {
            Name = "Mfg-ParentOp-Frame-V2",
            SubOperations =
            [
                new CreateSubOperationDto { OperationId = parent.Id, TimeInMins = 10m },
            ],
        }));
        selfRefEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var dupRename = await Should.ThrowAsync<BusinessException>(() => opService.UpdateAsync(parent.Id, new CreateOperationDto
        {
            Name = "MFG-SUBOP-CUT",
        }));
        dupRename.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
    }

    [Fact]
    public async Task RoutingAppService_CalculatesOperatingCostFromWorkstationHourRate_AndEnforcesUniqueName()
    {
        Guid companyId = default;
        Guid wsId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Routing Test Co"), autoSave: true);
            companyId = company.Id;

            var wsRepo = GetRequiredService<IRepository<Workstation, Guid>>();
            var ws = new Workstation(Guid.NewGuid(), companyId, "Routing CNC 1");
            ws.ReplaceCosts(new[] { ("Labor", 90m), ("Power", 30m) }); // 120 / hr
            await wsRepo.InsertAsync(ws, autoSave: true);
            wsId = ws.Id;
        });

        var opService = GetRequiredService<IOperationAppService>();
        var routingService = GetRequiredService<IRoutingAppService>();

        var op1 = await opService.CreateAsync(new CreateOperationDto { Name = "Routing-Op-1" });
        var op2 = await opService.CreateAsync(new CreateOperationDto { Name = "Routing-Op-2" });

        var routing = await routingService.CreateAsync(new CreateRoutingDto
        {
            Name = "Standard CNC Routing",
            Operations =
            [
                new CreateRoutingOperationDto { OperationId = op1.Id, SequenceId = 0, TimeInMins = 30m, WorkstationId = wsId },
                new CreateRoutingOperationDto { OperationId = op2.Id, SequenceId = 0, TimeInMins = 15m, WorkstationId = null },
            ],
        });

        routing.Operations.Length.ShouldBe(2);
        var row1 = routing.Operations.Single(o => o.OperationId == op1.Id);
        var row2 = routing.Operations.Single(o => o.OperationId == op2.Id);
        row1.SequenceId.ShouldBe(1);
        row1.OperatingCost.ShouldBe(60m); // 120 * 30 / 60
        row2.SequenceId.ShouldBe(2);
        row2.OperatingCost.ShouldBe(0m);

        var updated = await routingService.UpdateAsync(routing.Id, new CreateRoutingDto
        {
            Name = "Standard CNC Routing",
            Operations =
            [
                new CreateRoutingOperationDto { OperationId = op1.Id, SequenceId = 10, TimeInMins = 45m, WorkstationId = wsId, BatchSplit = true, WeightPerPiece = 1.25m },
            ],
        });
        updated.Operations.Single().OperatingCost.ShouldBe(90m); // 120 * 45 / 60
        updated.Operations.Single().BatchSplit.ShouldBeTrue();
        updated.Operations.Single().WeightPerPiece.ShouldBe(1.25m);

        var dupEx = await Should.ThrowAsync<BusinessException>(() => routingService.CreateAsync(new CreateRoutingDto
        {
            Name = "standard cnc routing",
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
    }

    [Fact]
    public async Task WorkstationTypeAppService_PropagatesUpdatedCostsOnlyToUnmodifiedWorkstations_AndSyncsName()
    {
        Guid companyId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "WT Prop Co"), autoSave: true);
            companyId = company.Id;
        });

        var wtService = GetRequiredService<IWorkstationTypeAppService>();
        var opService = GetRequiredService<IOperationAppService>();

        var wt = await wtService.CreateAsync(new CreateWorkstationTypeDto
        {
            Name = "Laser Cutter Type",
            Costs =
            [
                new CreateWorkstationTypeCostDto { Component = "Electricity", OperatingCost = 20m },
                new CreateWorkstationTypeCostDto { Component = "Labor", OperatingCost = 40m },
            ],
        });
        wt.HourRate.ShouldBe(60m);

        var dupWt = await Should.ThrowAsync<BusinessException>(() => wtService.CreateAsync(new CreateWorkstationTypeDto
        {
            Name = "laser cutter type",
        }));
        dupWt.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        Guid unmodifiedWsId = default;
        Guid customizedWsId = default;
        await WithUnitOfWorkAsync(async () =>
        {
            var wsRepo = GetRequiredService<IRepository<Workstation, Guid>>();

            var unmodified = new Workstation(Guid.NewGuid(), companyId, "Laser-A")
            {
                WorkstationTypeId = wt.Id,
                WorkstationType = wt.Name,
            };
            unmodified.ReplaceCosts(new[] { ("Electricity", 20m), ("Labor", 40m) });
            await wsRepo.InsertAsync(unmodified, autoSave: true);
            unmodifiedWsId = unmodified.Id;

            var customized = new Workstation(Guid.NewGuid(), companyId, "Laser-Custom")
            {
                WorkstationTypeId = wt.Id,
                WorkstationType = wt.Name,
            };
            customized.ReplaceCosts(new[] { ("Electricity", 35m), ("Labor", 40m) });
            await wsRepo.InsertAsync(customized, autoSave: true);
            customizedWsId = customized.Id;
        });

        var linkedOp = await opService.CreateAsync(new CreateOperationDto
        {
            Name = "Laser Cutting Op",
            WorkstationTypeId = wt.Id,
        });
        linkedOp.WorkstationType.ShouldBe("Laser Cutter Type");

        var updatedWt = await wtService.UpdateAsync(wt.Id, new CreateWorkstationTypeDto
        {
            Name = "Fiber Laser Type",
            Costs =
            [
                new CreateWorkstationTypeCostDto { Component = "Electricity", OperatingCost = 30m },
                new CreateWorkstationTypeCostDto { Component = "Labor", OperatingCost = 50m },
            ],
        });
        updatedWt.HourRate.ShouldBe(80m);

        await WithUnitOfWorkAsync(async () =>
        {
            var wsRepo = GetRequiredService<IRepository<Workstation, Guid>>();
            var reloadedUnmodified = await wsRepo.GetAsync(unmodifiedWsId);
            reloadedUnmodified.WorkstationType.ShouldBe("Fiber Laser Type");
            reloadedUnmodified.HourRate.ShouldBe(80m);
            reloadedUnmodified.Costs.Single(c => c.OperatingComponent == "Electricity").OperatingCost.ShouldBe(30m);

            var reloadedCustom = await wsRepo.GetAsync(customizedWsId);
            reloadedCustom.WorkstationType.ShouldBe("Fiber Laser Type");
            reloadedCustom.HourRate.ShouldBe(75m); // customized costs preserved!

            var opRepo = GetRequiredService<IRepository<Operation, Guid>>();
            var reloadedOp = await opRepo.GetAsync(linkedOp.Id);
            reloadedOp.WorkstationType.ShouldBe("Fiber Laser Type");
        });
    }

    [Fact]
    public async Task DowntimeEntryAppService_RejectsMissingReferencesAndOverlap_AndAllowsSelfUpdate()
    {
        var service = GetRequiredService<IDowntimeEntryAppService>();
        var companyId = Guid.NewGuid();
        var wsId = Guid.NewGuid();
        var opId = Guid.NewGuid();
        var t0 = new DateTime(2026, 7, 1, 9, 0, 0, DateTimeKind.Utc);

        await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateDowntimeEntryDto
        {
            CompanyId = companyId,
            WorkstationId = Guid.Empty,
            OperatorId = opId,
            FromTime = t0,
            ToTime = t0.AddMinutes(30),
            StopReason = "Other",
        }));

        var created = await service.CreateAsync(new CreateUpdateDowntimeEntryDto
        {
            CompanyId = companyId,
            WorkstationId = wsId,
            OperatorId = opId,
            FromTime = t0,
            ToTime = t0.AddMinutes(60),
            StopReason = "Machine malfunction",
        });
        created.DowntimeMinutes.ShouldBe(60m);

        // Overlapping entry on same workstation rejected
        var overlapEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateDowntimeEntryDto
        {
            CompanyId = companyId,
            WorkstationId = wsId,
            OperatorId = opId,
            FromTime = t0.AddMinutes(30),
            ToTime = t0.AddMinutes(90),
            StopReason = "Electricity down",
        }));
        overlapEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Self-update extending the same entry succeeds
        var updated = await service.UpdateAsync(created.Id, new CreateUpdateDowntimeEntryDto
        {
            CompanyId = companyId,
            WorkstationId = wsId,
            OperatorId = opId,
            FromTime = t0,
            ToTime = t0.AddMinutes(90),
            StopReason = "Electricity down",
        });
        updated.DowntimeMinutes.ShouldBe(90m);
        updated.StopReason.ShouldBe("Electricity down");
    }
}
