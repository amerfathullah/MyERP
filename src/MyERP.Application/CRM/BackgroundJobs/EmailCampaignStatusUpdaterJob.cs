using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.CRM.Entities;
using Microsoft.Extensions.Logging;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;

namespace MyERP.CRM.BackgroundJobs;

/// <summary>
/// Refreshes EndDate from parent Campaign schedules and recomputes EmailCampaign.Status
/// for all non-unsubscribed campaigns against the target date.
/// ERPNext equivalent: crm/doctype/email_campaign/email_campaign.py set_email_campaign_status.
/// </summary>
public class EmailCampaignStatusUpdaterJob : AsyncBackgroundJob<EmailCampaignStatusUpdaterArgs>, ITransientDependency
{
    private readonly IRepository<EmailCampaign, Guid> _repository;
    private readonly IRepository<Campaign, Guid>? _campaignRepository;
    private readonly ILogger<EmailCampaignStatusUpdaterJob> _logger;

    public EmailCampaignStatusUpdaterJob(
        IRepository<EmailCampaign, Guid> repository,
        ILogger<EmailCampaignStatusUpdaterJob> logger)
        : this(repository, logger, null)
    {
    }

    public EmailCampaignStatusUpdaterJob(
        IRepository<EmailCampaign, Guid> repository,
        ILogger<EmailCampaignStatusUpdaterJob> logger,
        IRepository<Campaign, Guid>? campaignRepository)
    {
        _repository = repository;
        _logger = logger;
        _campaignRepository = campaignRepository;
    }

    public override async Task ExecuteAsync(EmailCampaignStatusUpdaterArgs args)
    {
        var asOfDate = (args.AsOfDate ?? MalaysiaTime.Now).Date;

        var query = await _repository.GetQueryableAsync();
        var campaigns = query
            .Where(e => e.Status != EmailCampaignStatus.Unsubscribed)
            .ToList();

        var maxDaysByCampaign = new Dictionary<Guid, int>();
        if (_campaignRepository != null && campaigns.Count > 0)
        {
            var campaignIds = campaigns.Select(c => c.CampaignId).Distinct().ToList();
            var campaignQuery = await _campaignRepository.WithDetailsAsync();
            if (campaignQuery != null)
            {
                foreach (var parent in campaignQuery.Where(c => campaignIds.Contains(c.Id)).ToList())
                {
                    if (parent.EmailSchedules.Count > 0)
                    {
                        maxDaysByCampaign[parent.Id] = parent.MaxSendAfterDays();
                    }
                }
            }
        }

        var updated = 0;
        foreach (var campaign in campaigns)
        {
            var beforeStatus = campaign.Status;
            var beforeEnd = campaign.EndDate;

            if (maxDaysByCampaign.TryGetValue(campaign.CampaignId, out var maxDays))
            {
                campaign.RefreshEndDate(maxDays, asOfDate);
            }
            else
            {
                campaign.UpdateStatus(asOfDate);
            }

            if (campaign.Status != beforeStatus || campaign.EndDate != beforeEnd)
            {
                await _repository.UpdateAsync(campaign);
                updated++;
            }
        }

        _logger.LogInformation("EmailCampaignStatusUpdaterJob updated {Count} of {Total} campaigns for {Date}", updated, campaigns.Count, asOfDate);
    }
}

public class EmailCampaignStatusUpdaterArgs
{
    public DateTime? AsOfDate { get; set; }
}
