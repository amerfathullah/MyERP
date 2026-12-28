using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using MyERP.Support.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Support;

public abstract class ServiceLevelAgreementAndIssueParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task Sla_UpdateAsync_ReplacesPrioritiesAndServiceDaysAndEnforcesUniqueness()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var slaSvc = GetRequiredService<IServiceLevelAgreementAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SLA Update Co"), autoSave: true);
            var customer = await customerRepo.InsertAsync(new Customer(Guid.NewGuid(), company.Id, "SLA VIP Cust"), autoSave: true);

            var created = await slaSvc.CreateAsync(new CreateServiceLevelAgreementDto
            {
                CompanyId = company.Id,
                Name = "VIP SLA",
                EntityType = "Customer",
                EntityId = customer.Id,
                StartDate = new DateTime(2026, 1, 1),
                EndDate = new DateTime(2026, 12, 31),
                ResponseTimeHours = 4,
                ResolutionTimeHours = 24,
                ApplyOnResolution = true,
                IsActive = true,
                Priorities = new List<CreateServiceLevelPriorityDto>
                {
                    new() { PriorityName = "High", ResponseTimeHours = 2, ResolutionTimeHours = 8, IsDefault = true },
                },
                ServiceDays = new List<CreateServiceDayDto>
                {
                    new() { DayOfWeek = DayOfWeek.Monday, StartTime = TimeSpan.FromHours(9), EndTime = TimeSpan.FromHours(17) },
                },
            });

            created.Priorities.Count.ShouldBe(1);
            created.ServiceDays.Count.ShouldBe(1);
            created.DefaultPriority.ShouldBe("High");

            // Duplicate SLA for same Customer must be blocked
            await Should.ThrowAsync<BusinessException>(() =>
                slaSvc.CreateAsync(new CreateServiceLevelAgreementDto
                {
                    CompanyId = company.Id,
                    Name = "VIP SLA Duplicate",
                    EntityType = "Customer",
                    EntityId = customer.Id,
                    ResponseTimeHours = 4,
                    ResolutionTimeHours = 24,
                }));

            // Update replaces priorities & service days and updates IsActive/dates
            var updated = await slaSvc.UpdateAsync(created.Id, new CreateServiceLevelAgreementDto
            {
                CompanyId = company.Id,
                Name = "VIP SLA v2",
                EntityType = "Customer",
                EntityId = customer.Id,
                StartDate = new DateTime(2026, 2, 1),
                EndDate = new DateTime(2027, 1, 31),
                ResponseTimeHours = 2,
                ResolutionTimeHours = 12,
                ApplyOnResolution = true,
                IsActive = true,
                Priorities = new List<CreateServiceLevelPriorityDto>
                {
                    new() { PriorityName = "Urgent", ResponseTimeHours = 1, ResolutionTimeHours = 4, IsDefault = true },
                    new() { PriorityName = "Medium", ResponseTimeHours = 4, ResolutionTimeHours = 16, IsDefault = false },
                },
                ServiceDays = new List<CreateServiceDayDto>
                {
                    new() { DayOfWeek = DayOfWeek.Tuesday, StartTime = TimeSpan.FromHours(8), EndTime = TimeSpan.FromHours(18) },
                    new() { DayOfWeek = DayOfWeek.Wednesday, StartTime = TimeSpan.FromHours(8), EndTime = TimeSpan.FromHours(18) },
                },
            });

            updated.Name.ShouldBe("VIP SLA v2");
            updated.DefaultPriority.ShouldBe("Urgent");
            updated.Priorities.Count.ShouldBe(2);
            updated.Priorities.Select(p => p.PriorityName).ShouldContain("Urgent");
            updated.Priorities.Select(p => p.PriorityName).ShouldContain("Medium");
            updated.ServiceDays.Count.ShouldBe(2);
            updated.ServiceDays.Select(d => d.DayOfWeek).ShouldContain(DayOfWeek.Tuesday);
            updated.ServiceDays.Select(d => d.DayOfWeek).ShouldContain(DayOfWeek.Wednesday);
        });
    }

    [Fact]
    public async Task Issue_AppliesEntityHierarchySla_RespectsSupportSettings_AndSupportsUpdateCancelDelete()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
            var groupRepo = GetRequiredService<IRepository<CustomerGroup, Guid>>();
            var territoryRepo = GetRequiredService<IRepository<Territory, Guid>>();
            var customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
            var slaSvc = GetRequiredService<IServiceLevelAgreementAppService>();
            var settingsSvc = GetRequiredService<ISupportSettingsAppService>();
            var issueSvc = GetRequiredService<IIssueAppService>();

            var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), "SLA Hierarchy Co"), autoSave: true);
            var group = await groupRepo.InsertAsync(new CustomerGroup(Guid.NewGuid(), "Enterprise Group"), autoSave: true);
            var territory = await territoryRepo.InsertAsync(new Territory(Guid.NewGuid(), "APAC Territory"), autoSave: true);
            var customer = await customerRepo.InsertAsync(
                new Customer(Guid.NewGuid(), company.Id, "Enterprise Co")
                {
                    CustomerGroupId = group.Id,
                    TerritoryId = territory.Id,
                },
                autoSave: true);

            // Company default SLA (24h/72h)
            var defaultSla = await slaSvc.CreateAsync(new CreateServiceLevelAgreementDto
            {
                CompanyId = company.Id,
                Name = "Company Default SLA",
                IsDefault = true,
                ResponseTimeHours = 24,
                ResolutionTimeHours = 72,
            });

            // Territory SLA (12h/48h)
            await slaSvc.CreateAsync(new CreateServiceLevelAgreementDto
            {
                CompanyId = company.Id,
                Name = "APAC SLA",
                EntityType = "Territory",
                EntityId = territory.Id,
                ResponseTimeHours = 12,
                ResolutionTimeHours = 48,
            });

            // Customer Group SLA (6h/24h) — beats Territory and Default
            var groupSla = await slaSvc.CreateAsync(new CreateServiceLevelAgreementDto
            {
                CompanyId = company.Id,
                Name = "Enterprise Group SLA",
                EntityType = "Customer Group",
                EntityId = group.Id,
                ResponseTimeHours = 6,
                ResolutionTimeHours = 24,
                Priorities = new List<CreateServiceLevelPriorityDto>
                {
                    new() { PriorityName = "Urgent", ResponseTimeHours = 1, ResolutionTimeHours = 4, IsDefault = false },
                    new() { PriorityName = "High", ResponseTimeHours = 3, ResolutionTimeHours = 12, IsDefault = true },
                },
            });

            // Expired Customer-level SLA must be skipped (EndDate in the past)
            await slaSvc.CreateAsync(new CreateServiceLevelAgreementDto
            {
                CompanyId = company.Id,
                Name = "Expired Customer SLA",
                EntityType = "Customer",
                EntityId = customer.Id,
                StartDate = DateTime.UtcNow.Date.AddMonths(-6),
                EndDate = DateTime.UtcNow.Date.AddDays(-1),
                ResponseTimeHours = 1,
                ResolutionTimeHours = 2,
            });

            var created = await issueSvc.CreateAsync(new CreateIssueDto
            {
                CompanyId = company.Id,
                Subject = "API timeout",
                CustomerId = customer.Id,
                // Omit Priority -> picks groupSla.DefaultPriority ("High")
            });

            created.ServiceLevelAgreementId.ShouldBe(groupSla.Id);
            created.Priority.ShouldBe("High");
            created.FirstResponseTime.ShouldBe(3m);
            created.ResolutionTime.ShouldBe(12m);

            // Cannot delete SLA referenced by an active issue
            await Should.ThrowAsync<BusinessException>(() => slaSvc.DeleteAsync(groupSla.Id));

            // Update priority to Urgent -> recalculates SLA targets (1h/4h)
            var updated = await issueSvc.UpdateAsync(created.Id, new UpdateIssueDto
            {
                Subject = "API outage",
                Priority = "Urgent",
                CustomerId = customer.Id,
            });
            updated.Priority.ShouldBe("Urgent");
            updated.FirstResponseTime.ShouldBe(1m);
            updated.ResolutionTime.ShouldBe(4m);

            // List filter by Priority works
            var urgentList = await issueSvc.GetListAsync(new GetIssueListDto
            {
                CompanyId = company.Id,
                Priority = "Urgent",
            });
            urgentList.TotalCount.ShouldBe(1);
            urgentList.Items[0].Id.ShouldBe(created.Id);

            // Disabling AllowResettingServiceLevelAgreement blocks ResetSlaAsync
            await settingsSvc.SaveAsync(new SaveSupportSettingsDto
            {
                CompanyId = company.Id,
                TrackServiceLevelAgreement = true,
                AllowResettingServiceLevelAgreement = false,
            });
            await Should.ThrowAsync<BusinessException>(() =>
                issueSvc.ResetSlaAsync(created.Id, new ResetIssueSlaDto { ResetReason = "Need reset" }));

            // Disabling TrackServiceLevelAgreement prevents SLA assignment on new issues
            await settingsSvc.SaveAsync(new SaveSupportSettingsDto
            {
                CompanyId = company.Id,
                TrackServiceLevelAgreement = false,
                AllowResettingServiceLevelAgreement = false,
            });
            var untracked = await issueSvc.CreateAsync(new CreateIssueDto
            {
                CompanyId = company.Id,
                Subject = "Untracked ticket",
                CustomerId = customer.Id,
            });
            untracked.ServiceLevelAgreementId.ShouldBeNull();

            // Cancel and Delete active issue
            var cancelled = await issueSvc.CancelAsync(created.Id);
            cancelled.Status.ShouldBe(IssueStatus.Cancelled);
            await issueSvc.DeleteAsync(created.Id);

            // Now defaultSla (unreferenced) can be deleted
            await slaSvc.DeleteAsync(defaultSla.Id);
        });
    }
}
