using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Projects.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Projects;

public abstract class ProjectsSupportParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private async Task<Guid> GetOrCreateCompanyIdAsync()
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var existing = (await companyRepo.GetListAsync()).FirstOrDefault();
        if (existing != null) return existing.Id;

        var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "Projects Parity Co"), autoSave: true);
        return company.Id;
    }

    [Fact]
    public async Task ActivityCostAppService_EnforcesUniqueEmployeeActivity_RejectsNegativeRates_AndReturnsEnrichedDto()
    {
        var service = GetRequiredService<IActivityCostAppService>();
        var empRepo = GetRequiredService<IRepository<Employee, Guid>>();
        var actRepo = GetRequiredService<IRepository<ActivityType, Guid>>();

        await WithUnitOfWorkAsync(async () =>
        {
            var companyId = await GetOrCreateCompanyIdAsync();
            var emp = new Employee(Guid.NewGuid(), companyId, $"EMP-{Guid.NewGuid():N}"[..12], "Farah")
            {
                LastName = "Zain",
                Department = "Engineering",
            };
            await empRepo.InsertAsync(emp, autoSave: true);

            var actType = await actRepo.InsertAsync(
                new ActivityType(Guid.NewGuid(), $"Consulting_{Guid.NewGuid():N}"[..24], 200m, 100m),
                autoSave: true);

            var created = await service.CreateAsync(new CreateUpdateActivityCostDto
            {
                EmployeeId = emp.Id,
                ActivityTypeId = actType.Id,
                BillingRate = 250m,
                CostingRate = 120m,
            });
            created.EmployeeName.ShouldBe("Farah Zain");
            created.Department.ShouldBe("Engineering");
            created.ActivityTypeName.ShouldBe(actType.Name);

            // ERPNext activity_cost.py check_unique()
            var dupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateActivityCostDto
            {
                EmployeeId = emp.Id,
                ActivityTypeId = actType.Id,
                BillingRate = 300m,
                CostingRate = 140m,
            }));
            dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

            // Negative rate rejected
            var negEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(created.Id, new CreateUpdateActivityCostDto
            {
                EmployeeId = emp.Id,
                ActivityTypeId = actType.Id,
                BillingRate = -5m,
                CostingRate = 100m,
            }));
            negEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            var updated = await service.UpdateAsync(created.Id, new CreateUpdateActivityCostDto
            {
                EmployeeId = emp.Id,
                ActivityTypeId = actType.Id,
                BillingRate = 275m,
                CostingRate = 130m,
            });
            updated.BillingRate.ShouldBe(275m);
            updated.EmployeeName.ShouldBe("Farah Zain");
        });
    }

    [Fact]
    public async Task ProjectTemplateAppService_EnforcesUniqueName_PersistsTaskTypeId_AndRejectsCycles()
    {
        var templateService = GetRequiredService<IProjectTemplateAppService>();
        var taskTypeService = GetRequiredService<ITaskTypeAppService>();
        var projectTypeService = GetRequiredService<IProjectTypeAppService>();

        await WithUnitOfWorkAsync(async () =>
        {
            var tt = await taskTypeService.CreateAsync(new CreateUpdateTaskTypeDto
            {
                Name = "Architecture_Parity",
                Weight = 2m,
            });
            var dupTtEx = await Should.ThrowAsync<BusinessException>(() => taskTypeService.CreateAsync(new CreateUpdateTaskTypeDto
            {
                Name = "architecture_parity",
                Weight = 1m,
            }));
            dupTtEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

            var pt = await projectTypeService.CreateAsync(new CreateUpdateProjectTypeDto
            {
                Name = "Internal_Parity_Type",
                IsActive = true,
            });
            pt.Name.ShouldBe("Internal_Parity_Type");
            var dupPtEx = await Should.ThrowAsync<BusinessException>(() => projectTypeService.CreateAsync(new CreateUpdateProjectTypeDto
            {
                Name = "internal_parity_type",
                IsActive = true,
            }));
            dupPtEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

            var k1 = Guid.NewGuid();
            var k2 = Guid.NewGuid();

            // Multi-hop cycle rejected
            var cycleEx = await Should.ThrowAsync<BusinessException>(() => templateService.CreateAsync(new CreateUpdateProjectTemplateDto
            {
                TemplateName = "Cyclic_Template",
                Tasks = new List<ProjectTemplateTaskDto>
                {
                    new() { Key = k1, Subject = "T1", TaskWeight = 1, ExpectedHours = 4, DependsOnKeys = new List<Guid> { k2 } },
                    new() { Key = k2, Subject = "T2", TaskWeight = 1, ExpectedHours = 4, DependsOnKeys = new List<Guid> { k1 } },
                },
            }));
            cycleEx.Code.ShouldBe(MyERPDomainErrorCodes.CircularDependencyDetected);

            var created = await templateService.CreateAsync(new CreateUpdateProjectTemplateDto
            {
                TemplateName = "Cloud_Migration_Template",
                Tasks = new List<ProjectTemplateTaskDto>
                {
                    new() { Key = k1, Subject = "Discovery", TaskTypeId = tt.Id, TaskWeight = 1, ExpectedHours = 8 },
                    new() { Key = k2, Subject = "Cutover", TaskTypeId = tt.Id, TaskWeight = 2, ExpectedHours = 16, IsMilestone = true, DependsOnKeys = new List<Guid> { k1 } },
                },
            });
            created.Tasks.Count.ShouldBe(2);
            created.Tasks.All(t => t.TaskTypeId == tt.Id).ShouldBeTrue();

            var dupTplEx = await Should.ThrowAsync<BusinessException>(() => templateService.CreateAsync(new CreateUpdateProjectTemplateDto
            {
                TemplateName = "cloud_migration_template",
            }));
            dupTplEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
        });
    }

    [Fact]
    public async Task ProjectUpdateAppService_ValidatesProjectAndPercent_AndFiltersBeforePagination()
    {
        var service = GetRequiredService<IProjectUpdateAppService>();
        var projectRepo = GetRequiredService<IRepository<Project, Guid>>();

        await WithUnitOfWorkAsync(async () =>
        {
            var companyId = await GetOrCreateCompanyIdAsync();
            var proj = await projectRepo.InsertAsync(
                new Project(Guid.NewGuid(), companyId, $"PRJ-{Guid.NewGuid():N}"[..12], "ERP Migration"),
                autoSave: true);

            // Missing project rejected
            var missingEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateProjectUpdateDto
            {
                ProjectId = Guid.NewGuid(),
                Date = DateTime.UtcNow.Date,
                PercentComplete = 10m,
            }));
            missingEx.Code.ShouldBe(MyERPDomainErrorCodes.EntityNotFound);

            // Out-of-range percent rejected by DTO/domain validation
            await Should.ThrowAsync<Volo.Abp.Validation.AbpValidationException>(() => service.CreateAsync(new CreateUpdateProjectUpdateDto
            {
                ProjectId = proj.Id,
                Date = DateTime.UtcNow.Date,
                PercentComplete = 120m,
            }));

            await service.CreateAsync(new CreateUpdateProjectUpdateDto
            {
                ProjectId = proj.Id,
                Date = DateTime.UtcNow.Date.AddDays(-2),
                PercentComplete = 25m,
                Summary = "Alpha kickoff",
            });
            await service.CreateAsync(new CreateUpdateProjectUpdateDto
            {
                ProjectId = proj.Id,
                Date = DateTime.UtcNow.Date.AddDays(-1),
                PercentComplete = 50m,
                Summary = "Beta milestone",
            });
            await service.CreateAsync(new CreateUpdateProjectUpdateDto
            {
                ProjectId = proj.Id,
                Date = DateTime.UtcNow.Date,
                PercentComplete = 75m,
                Summary = "Gamma release",
            });

            // Filter matches older record even when MaxResultCount = 1 (previously missed due to Skip/Take before Filter)
            var filtered = await service.GetListAsync(new GetProjectUpdateListDto
            {
                ProjectId = proj.Id,
                Filter = "Alpha kickoff",
                SkipCount = 0,
                MaxResultCount = 1,
            });
            filtered.TotalCount.ShouldBe(1);
            filtered.Items.Count.ShouldBe(1);
            filtered.Items[0].Summary.ShouldBe("Alpha kickoff");
            filtered.Items[0].ProjectName.ShouldBe("ERP Migration");
        });
    }
}
