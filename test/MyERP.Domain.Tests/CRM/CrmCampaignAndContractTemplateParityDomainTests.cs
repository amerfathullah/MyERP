using System;
using System.Collections.Generic;
using MyERP.CRM;
using MyERP.CRM.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests.CrmTests;

public class CrmCampaignAndContractTemplateParityDomainTests
{
    [Fact]
    public void Campaign_AddEmailSchedule_RejectsNegativeSendAfterDays()
    {
        var campaign = new Campaign(Guid.NewGuid(), "Spring Launch");

        var ex = Should.Throw<BusinessException>(() =>
            campaign.AddEmailSchedule(new CampaignEmailSchedule(Guid.NewGuid(), campaign.Id, Guid.NewGuid(), -1)));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public void Campaign_ClearEmailSchedules_RemovesExistingSchedules()
    {
        var campaign = new Campaign(Guid.NewGuid(), "Spring Launch");
        campaign.AddEmailSchedule(new CampaignEmailSchedule(Guid.NewGuid(), campaign.Id, Guid.NewGuid(), 5));
        campaign.AddEmailSchedule(new CampaignEmailSchedule(Guid.NewGuid(), campaign.Id, Guid.NewGuid(), 10));

        campaign.ClearEmailSchedules();

        campaign.EmailSchedules.ShouldBeEmpty();
        campaign.MaxSendAfterDays().ShouldBe(0);
    }

    [Fact]
    public void EmailCampaign_StartingToday_InitializesInProgress_FutureStartsScheduled()
    {
        var today = DateTime.UtcNow.Date;
        var startingToday = new EmailCampaign(Guid.NewGuid(), Guid.NewGuid(), EmailCampaignFor.Lead, Guid.NewGuid(), today, 7);
        var startingLater = new EmailCampaign(Guid.NewGuid(), Guid.NewGuid(), EmailCampaignFor.Lead, Guid.NewGuid(), today.AddDays(3), 7);

        startingToday.Status.ShouldBe(EmailCampaignStatus.InProgress);
        startingToday.EndDate.ShouldBe(today.AddDays(7));

        startingLater.Status.ShouldBe(EmailCampaignStatus.Scheduled);
        startingLater.EndDate.ShouldBe(today.AddDays(10));
    }

    [Fact]
    public void EmailCampaign_RefreshEndDate_RecomputesEndDateAndStatus()
    {
        var start = DateTime.UtcNow.Date;
        var ec = new EmailCampaign(Guid.NewGuid(), Guid.NewGuid(), EmailCampaignFor.Lead, Guid.NewGuid(), start, 3);

        ec.RefreshEndDate(14, start.AddDays(5));
        ec.EndDate.ShouldBe(start.AddDays(14));
        ec.Status.ShouldBe(EmailCampaignStatus.InProgress);

        ec.RefreshEndDate(2, start.AddDays(5));
        ec.EndDate.ShouldBe(start.AddDays(2));
        ec.Status.ShouldBe(EmailCampaignStatus.Completed);

        ec.Unsubscribe();
        ec.RefreshEndDate(30, start.AddDays(5));
        ec.Status.ShouldBe(EmailCampaignStatus.Unsubscribed);
        ec.EndDate.ShouldBe(start.AddDays(2));
    }

    [Fact]
    public void EmailCampaign_UpdateSchedule_UpdatesStartDateAndBlocksTerminalStates()
    {
        var today = DateTime.UtcNow.Date;
        var ec = new EmailCampaign(Guid.NewGuid(), Guid.NewGuid(), EmailCampaignFor.Lead, Guid.NewGuid(), today.AddDays(2), 5);
        var senderId = Guid.NewGuid();

        ec.UpdateSchedule(today.AddDays(4), senderId, 10, today);
        ec.StartDate.ShouldBe(today.AddDays(4));
        ec.EndDate.ShouldBe(today.AddDays(14));
        ec.SenderId.ShouldBe(senderId);
        ec.Status.ShouldBe(EmailCampaignStatus.Scheduled);

        var pastEx = Should.Throw<BusinessException>(() => ec.UpdateSchedule(today.AddDays(-1), senderId, 10, today));
        pastEx.Code.ShouldBe(MyERPDomainErrorCodes.EmailCampaignStartDateInPast);

        ec.Unsubscribe();
        var unsubEx = Should.Throw<BusinessException>(() => ec.UpdateSchedule(today.AddDays(5), senderId, 10, today));
        unsubEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }

    [Fact]
    public void ContractTemplate_Render_HandlesWhitespaceAndBlanksMissingKeys()
    {
        var template = new ContractTemplate(Guid.NewGuid(), "MSA Standard")
        {
            ContractTerms = "Agreement for {{ party_name }} effective {{start_date}} ({{ missing_field }}).",
        };

        var rendered = template.Render(new Dictionary<string, string>
        {
            ["party_name"] = "Acme Sdn Bhd",
            ["start_date"] = "2026-01-01",
        });

        rendered.ShouldBe("Agreement for Acme Sdn Bhd effective 2026-01-01 ().");
    }

    [Fact]
    public void ContractTemplate_ClearFulfilmentTerms_RemovesExistingTerms()
    {
        var template = new ContractTemplate(Guid.NewGuid(), "MSA Standard");
        template.AddFulfilmentTerm(new ContractTemplateFulfilmentTerm(Guid.NewGuid(), template.Id, "Deliver onboarding"));

        template.ClearFulfilmentTerms();

        template.FulfilmentTerms.ShouldBeEmpty();
    }
}
