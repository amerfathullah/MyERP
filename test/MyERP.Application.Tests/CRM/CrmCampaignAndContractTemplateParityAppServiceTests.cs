using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.CRM.BackgroundJobs;
using MyERP.CRM.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.CRM;

public abstract class CrmCampaignAndContractTemplateParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private async Task<Lead> CreateLeadWithEmailAsync(string firstName, string email)
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var company = (await companyRepo.GetListAsync()).FirstOrDefault();
        var companyId = company?.Id ?? Guid.NewGuid();
        if (company == null)
        {
            await companyRepo.InsertAsync(new Company(companyId, "CRM Test Co"), autoSave: true);
        }

        var leadRepo = GetRequiredService<IRepository<Lead, Guid>>();
        var lead = new Lead(Guid.NewGuid(), companyId, $"LEAD-{Guid.NewGuid():N}"[..16], firstName)
        {
            LastName = "Tester",
            Email = email,
        };
        await leadRepo.InsertAsync(lead, autoSave: true);
        return lead;
    }

    [Fact]
    public async Task CampaignAppService_UpdateAsync_PersistsSchedules_PropagatesEndDate_AndBlocksDuplicateOrActiveDelete()
    {
        var campaignService = GetRequiredService<ICampaignAppService>();
        var emailCampaignService = GetRequiredService<IEmailCampaignAppService>();

        var tpl1 = Guid.NewGuid();
        var tpl2 = Guid.NewGuid();
        var tpl3 = Guid.NewGuid();
        var startDate = DateTime.UtcNow.Date.AddDays(2);

        CampaignDto created = null!;
        EmailCampaignDto ec = null!;

        await WithUnitOfWorkAsync(async () =>
        {
            var lead = await CreateLeadWithEmailAsync("Alice", "alice@crm-parity.test");

            created = await campaignService.CreateAsync(new CreateUpdateCampaignDto
            {
                CampaignName = "Drip_Parity_Alpha",
                Description = "Initial",
                EmailSchedules = new List<CreateCampaignEmailScheduleDto>
                {
                    new() { EmailTemplateId = tpl2, SendAfterDays = 7 },
                    new() { EmailTemplateId = tpl1, SendAfterDays = 2 },
                },
            });

            created.EmailSchedules.Select(s => s.SendAfterDays).ShouldBe(new[] { 2, 7 });

            var dupEx = await Should.ThrowAsync<BusinessException>(() => campaignService.CreateAsync(new CreateUpdateCampaignDto
            {
                CampaignName = "drip_parity_alpha",
            }));
            dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

            ec = await emailCampaignService.CreateAsync(new CreateEmailCampaignDto
            {
                CampaignId = created.Id,
                EmailCampaignFor = EmailCampaignFor.Lead,
                RecipientId = lead.Id,
                StartDate = startDate,
            });
            ec.EndDate.Date.ShouldBe(startDate.AddDays(7));
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var updated = await campaignService.UpdateAsync(created.Id, new CreateUpdateCampaignDto
            {
                CampaignName = "Drip_Parity_Alpha",
                Description = "Extended",
                EmailSchedules = new List<CreateCampaignEmailScheduleDto>
                {
                    new() { EmailTemplateId = tpl3, SendAfterDays = 20 },
                    new() { EmailTemplateId = tpl1, SendAfterDays = 5 },
                },
            });

            updated.EmailSchedules.Count.ShouldBe(2);
            updated.EmailSchedules.Select(s => s.SendAfterDays).ShouldBe(new[] { 5, 20 });
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var reloadedCampaign = await campaignService.GetAsync(created.Id);
            reloadedCampaign.EmailSchedules.Count.ShouldBe(2);
            reloadedCampaign.EmailSchedules.Select(s => s.SendAfterDays).ShouldBe(new[] { 5, 20 });

            var reloadedEc = await emailCampaignService.GetAsync(ec.Id);
            reloadedEc.EndDate.Date.ShouldBe(startDate.AddDays(20));

            // Active EmailCampaign blocks Campaign deletion
            var delEx = await Should.ThrowAsync<BusinessException>(() => campaignService.DeleteAsync(created.Id));
            delEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            await emailCampaignService.UnsubscribeAsync(ec.Id);
            await emailCampaignService.DeleteAsync(ec.Id);
            await campaignService.DeleteAsync(created.Id);
        });
    }

    [Fact]
    public async Task EmailCampaignAppService_RequiresSchedules_ScopesDuplicatePerCampaign_ResolvesNames_AndUpdatesSchedule()
    {
        var campaignService = GetRequiredService<ICampaignAppService>();
        var emailCampaignService = GetRequiredService<IEmailCampaignAppService>();

        await WithUnitOfWorkAsync(async () =>
        {
            var lead = await CreateLeadWithEmailAsync("Bob", "bob@crm-parity.test");

            var emptyCampaign = await campaignService.CreateAsync(new CreateUpdateCampaignDto
            {
                CampaignName = "Empty_Schedule_Campaign",
            });

            var emptyEx = await Should.ThrowAsync<BusinessException>(() => emailCampaignService.CreateAsync(new CreateEmailCampaignDto
            {
                CampaignId = emptyCampaign.Id,
                EmailCampaignFor = EmailCampaignFor.Lead,
                RecipientId = lead.Id,
                StartDate = DateTime.UtcNow.Date,
            }));
            emptyEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

            var campA = await campaignService.CreateAsync(new CreateUpdateCampaignDto
            {
                CampaignName = "Campaign_Scope_A",
                EmailSchedules = new List<CreateCampaignEmailScheduleDto>
                {
                    new() { EmailTemplateId = Guid.NewGuid(), SendAfterDays = 5 },
                },
            });

            var campB = await campaignService.CreateAsync(new CreateUpdateCampaignDto
            {
                CampaignName = "Campaign_Scope_B",
                EmailSchedules = new List<CreateCampaignEmailScheduleDto>
                {
                    new() { EmailTemplateId = Guid.NewGuid(), SendAfterDays = 10 },
                },
            });

            var today = DateTime.UtcNow.Date;
            var ecA = await emailCampaignService.CreateAsync(new CreateEmailCampaignDto
            {
                CampaignId = campA.Id,
                EmailCampaignFor = EmailCampaignFor.Lead,
                RecipientId = lead.Id,
                StartDate = today,
            });
            ecA.Status.ShouldBe(EmailCampaignStatus.InProgress);
            ecA.CampaignName.ShouldBe("Campaign_Scope_A");
            ecA.RecipientName.ShouldNotBeNull();
            ecA.RecipientName!.ShouldContain("Bob Tester");
            ecA.RecipientName!.ShouldContain("bob@crm-parity.test");

            // Same lead in SAME campaign is blocked
            var dupSameEx = await Should.ThrowAsync<BusinessException>(() => emailCampaignService.CreateAsync(new CreateEmailCampaignDto
            {
                CampaignId = campA.Id,
                EmailCampaignFor = EmailCampaignFor.Lead,
                RecipientId = lead.Id,
                StartDate = today.AddDays(1),
            }));
            dupSameEx.Code.ShouldBe(MyERPDomainErrorCodes.EmailCampaignDuplicateActive);

            // Same lead in DIFFERENT campaign is allowed (ERPNext validate_email_campaign_already_exists)
            var ecB = await emailCampaignService.CreateAsync(new CreateEmailCampaignDto
            {
                CampaignId = campB.Id,
                EmailCampaignFor = EmailCampaignFor.Lead,
                RecipientId = lead.Id,
                StartDate = today.AddDays(2),
            });
            ecB.Status.ShouldBe(EmailCampaignStatus.Scheduled);
            ecB.CampaignName.ShouldBe("Campaign_Scope_B");

            // UpdateAsync reschedules StartDate & EndDate
            var updatedB = await emailCampaignService.UpdateAsync(ecB.Id, new CreateEmailCampaignDto
            {
                CampaignId = campB.Id,
                EmailCampaignFor = EmailCampaignFor.Lead,
                RecipientId = lead.Id,
                StartDate = today.AddDays(4),
            });
            updatedB.StartDate.Date.ShouldBe(today.AddDays(4));
            updatedB.EndDate.Date.ShouldBe(today.AddDays(14));

            var refreshed = await emailCampaignService.RefreshStatusAsync(ecB.Id);
            refreshed.Status.ShouldBe(EmailCampaignStatus.Scheduled);
        });
    }

    [Fact]
    public async Task EmailCampaignStatusUpdaterJob_RefreshesEndDateFromCampaign_AndTransitionsStatus()
    {
        var campaignService = GetRequiredService<ICampaignAppService>();
        var emailCampaignService = GetRequiredService<IEmailCampaignAppService>();
        var job = GetRequiredService<EmailCampaignStatusUpdaterJob>();

        var startDate = DateTime.UtcNow.Date.AddDays(1);
        Guid ecId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var lead = await CreateLeadWithEmailAsync("Cara", "cara@crm-parity.test");
            var camp = await campaignService.CreateAsync(new CreateUpdateCampaignDto
            {
                CampaignName = "Job_Refresh_Campaign",
                EmailSchedules = new List<CreateCampaignEmailScheduleDto>
                {
                    new() { EmailTemplateId = Guid.NewGuid(), SendAfterDays = 4 },
                },
            });

            var ec = await emailCampaignService.CreateAsync(new CreateEmailCampaignDto
            {
                CampaignId = camp.Id,
                EmailCampaignFor = EmailCampaignFor.Lead,
                RecipientId = lead.Id,
                StartDate = startDate,
            });
            ecId = ec.Id;
            ec.Status.ShouldBe(EmailCampaignStatus.Scheduled);
        });

        await WithUnitOfWorkAsync(async () =>
        {
            await job.ExecuteAsync(new EmailCampaignStatusUpdaterArgs { AsOfDate = startDate.AddDays(2) });
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var mid = await emailCampaignService.GetAsync(ecId);
            mid.Status.ShouldBe(EmailCampaignStatus.InProgress);

            await job.ExecuteAsync(new EmailCampaignStatusUpdaterArgs { AsOfDate = startDate.AddDays(6) });
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var done = await emailCampaignService.GetAsync(ecId);
            done.Status.ShouldBe(EmailCampaignStatus.Completed);
        });
    }

    [Fact]
    public async Task ContractTemplateAppService_UpdateAsync_PersistsFulfilmentTerms_AndBlocksDuplicateTitle()
    {
        var service = GetRequiredService<IContractTemplateAppService>();
        Guid templateId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var created = await service.CreateAsync(new CreateUpdateContractTemplateDto
            {
                Title = "Standard_SLA_Contract_Template",
                ContractTerms = "Terms for {{ party_name }} ({{ missing_key }})",
                RequiresFulfilment = true,
                FulfilmentTerms = new List<CreateFulfilmentTermDto>
                {
                    new() { TermText = "Initial handover" },
                },
            });
            templateId = created.Id;
            created.FulfilmentTerms.Count.ShouldBe(1);

            var dupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateContractTemplateDto
            {
                Title = "standard_sla_contract_template",
            }));
            dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var updated = await service.UpdateAsync(templateId, new CreateUpdateContractTemplateDto
            {
                Title = "Standard_SLA_Contract_Template",
                ContractTerms = "Updated for {{ party_name }}",
                RequiresFulfilment = true,
                FulfilmentTerms = new List<CreateFulfilmentTermDto>
                {
                    new() { TermText = "Signed kickoff" },
                    new() { TermText = "Quarterly review" },
                },
            });
            updated.FulfilmentTerms.Count.ShouldBe(2);
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var reloaded = await service.GetAsync(templateId);
            reloaded.FulfilmentTerms.Select(t => t.TermText).ShouldBe(new[] { "Signed kickoff", "Quarterly review" }, ignoreOrder: true);

            var rendered = await service.RenderContractTermsAsync(new RenderContractTermsDto
            {
                TemplateId = templateId,
                Context = new Dictionary<string, string?> { ["party_name"] = "Acme Corp" },
            });
            rendered.ContractTerms.ShouldBe("Updated for Acme Corp");
        });
    }
}
