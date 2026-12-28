using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.CRM.Entities;
using MyERP.Permissions;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.CRM;

[Authorize(MyERPPermissions.Leads.Default)]
public class EmailCampaignAppService : ApplicationService, IEmailCampaignAppService
{
    private readonly IRepository<EmailCampaign, Guid> _repository;
    private readonly IRepository<Campaign, Guid> _campaignRepository;
    private readonly IRepository<Lead, Guid> _leadRepository;
    private readonly IRepository<MyERP.Core.Entities.Contact, Guid> _contactRepository;

    public EmailCampaignAppService(
        IRepository<EmailCampaign, Guid> repository,
        IRepository<Campaign, Guid> campaignRepository,
        IRepository<Lead, Guid> leadRepository,
        IRepository<MyERP.Core.Entities.Contact, Guid> contactRepository)
    {
        _repository = repository;
        _campaignRepository = campaignRepository;
        _leadRepository = leadRepository;
        _contactRepository = contactRepository;
    }

    public async Task<EmailCampaignDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return (await MapManyToDtosAsync(new[] { entity }))[0];
    }

    public async Task<PagedResultDto<EmailCampaignDto>> GetListAsync(GetEmailCampaignListDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CampaignId.HasValue)
            query = query.Where(e => e.CampaignId == input.CampaignId.Value);
        if (input.Status.HasValue)
            query = query.Where(e => e.Status == input.Status.Value);

        var totalCount = query.Count();
        var items = query.OrderByDescending(e => e.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        var dtos = await MapManyToDtosAsync(items);
        return new PagedResultDto<EmailCampaignDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.Leads.Create)]
    public async Task<EmailCampaignDto> CreateAsync(CreateEmailCampaignDto input)
    {
        var campaign = (await _campaignRepository.WithDetailsAsync()).FirstOrDefault(c => c.Id == input.CampaignId)
            ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                .WithData("detail", "Selected Campaign does not exist.");

        if (campaign.EmailSchedules.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Please set up at least one Email Schedule in Campaign '{campaign.CampaignName}' first.");
        }

        await ValidateRecipientEmailAsync(input.EmailCampaignFor, input.RecipientId);

        // Per ERPNext validate_email_campaign_already_exists: unique per (CampaignId, RecipientId) while Scheduled/InProgress
        var activeQuery = await _repository.GetQueryableAsync();
        var hasActive = activeQuery.Any(e =>
            e.CampaignId == input.CampaignId
            && e.RecipientId == input.RecipientId
            && e.Status != EmailCampaignStatus.Completed
            && e.Status != EmailCampaignStatus.Unsubscribed);
        if (hasActive)
            throw new BusinessException(MyERPDomainErrorCodes.EmailCampaignDuplicateActive);

        var entity = new EmailCampaign(GuidGenerator.Create(), input.CampaignId, input.EmailCampaignFor,
            input.RecipientId, input.StartDate, campaign.MaxSendAfterDays(), CurrentTenant.Id)
        {
            SenderId = input.SenderId,
        };

        await _repository.InsertAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "EmailCampaign", entity.Id,
                "Created", Guid.Empty,
                campaign.CampaignName, "Draft", entity.Status.ToString(),
                CurrentUser?.Id,
                $"Email campaign '{campaign.CampaignName}' created for {entity.EmailCampaignFor} ({entity.RecipientId})", CurrentTenant?.Id));
        }

        return (await MapManyToDtosAsync(new[] { entity }))[0];
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<EmailCampaignDto> UpdateAsync(Guid id, CreateEmailCampaignDto input)
    {
        var entity = await _repository.GetAsync(id);
        var campaign = (await _campaignRepository.WithDetailsAsync()).FirstOrDefault(c => c.Id == entity.CampaignId)
            ?? throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound);

        if (campaign.EmailSchedules.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Please set up at least one Email Schedule in Campaign '{campaign.CampaignName}' first.");
        }

        entity.UpdateSchedule(input.StartDate, input.SenderId, campaign.MaxSendAfterDays(), DateTime.UtcNow.Date);
        await _repository.UpdateAsync(entity, autoSave: true);

        return (await MapManyToDtosAsync(new[] { entity }))[0];
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<EmailCampaignDto> RefreshStatusAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var campaign = (await _campaignRepository.WithDetailsAsync()).FirstOrDefault(c => c.Id == entity.CampaignId);
        if (campaign != null && campaign.EmailSchedules.Count > 0)
        {
            entity.RefreshEndDate(campaign.MaxSendAfterDays(), DateTime.UtcNow.Date);
        }
        else
        {
            entity.UpdateStatus(DateTime.UtcNow.Date);
        }

        await _repository.UpdateAsync(entity, autoSave: true);
        return (await MapManyToDtosAsync(new[] { entity }))[0];
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<EmailCampaignDto> UnsubscribeAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var previousStatus = entity.Status.ToString();
        entity.Unsubscribe();
        await _repository.UpdateAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "EmailCampaign", entity.Id,
                "Unsubscribed", Guid.Empty,
                entity.EmailCampaignFor.ToString(), previousStatus, "Unsubscribed",
                CurrentUser?.Id,
                $"Recipient {entity.RecipientId} unsubscribed from email campaign", CurrentTenant?.Id));
        }

        return (await MapManyToDtosAsync(new[] { entity }))[0];
    }

    [Authorize(MyERPPermissions.Leads.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        await _repository.DeleteAsync(id);
    }

    private async Task ValidateRecipientEmailAsync(EmailCampaignFor campaignFor, Guid recipientId)
    {
        if (campaignFor == EmailCampaignFor.Lead)
        {
            var lead = await _leadRepository.FindAsync(recipientId);
            if (lead == null || string.IsNullOrWhiteSpace(lead.Email))
            {
                var name = lead?.GetFullName() ?? recipientId.ToString();
                throw new BusinessException(MyERPDomainErrorCodes.EmailCampaignRecipientMissingEmail)
                    .WithData("recipientType", "Lead")
                    .WithData("recipientName", name);
            }
        }
        else if (campaignFor == EmailCampaignFor.Contact)
        {
            var contact = await _contactRepository.FindAsync(recipientId);
            if (contact == null || string.IsNullOrWhiteSpace(contact.Email))
            {
                var name = contact?.FullName ?? recipientId.ToString();
                throw new BusinessException(MyERPDomainErrorCodes.EmailCampaignRecipientMissingEmail)
                    .WithData("recipientType", "Contact")
                    .WithData("recipientName", name);
            }
        }
    }

    private async Task<List<EmailCampaignDto>> MapManyToDtosAsync(IReadOnlyList<EmailCampaign> items)
    {
        if (items.Count == 0)
            return new List<EmailCampaignDto>();

        var campaignIds = items.Select(e => e.CampaignId).Distinct().ToList();
        var leadIds = items.Where(e => e.EmailCampaignFor == EmailCampaignFor.Lead).Select(e => e.RecipientId).Distinct().ToList();
        var contactIds = items.Where(e => e.EmailCampaignFor == EmailCampaignFor.Contact).Select(e => e.RecipientId).Distinct().ToList();

        var campaignNames = new Dictionary<Guid, string>();
        var campaignQuery = await _campaignRepository.GetQueryableAsync();
        if (campaignQuery != null)
        {
            foreach (var c in campaignQuery.Where(c => campaignIds.Contains(c.Id)).Select(c => new { c.Id, c.CampaignName }).ToList())
            {
                campaignNames[c.Id] = c.CampaignName;
            }
        }

        var leadNames = new Dictionary<Guid, string>();
        if (leadIds.Count > 0)
        {
            var leadQuery = await _leadRepository.GetQueryableAsync();
            if (leadQuery != null)
            {
                foreach (var l in leadQuery.Where(l => leadIds.Contains(l.Id)).ToList())
                {
                    var name = l.GetFullName();
                    leadNames[l.Id] = string.IsNullOrWhiteSpace(l.Email) ? name : $"{name} ({l.Email})";
                }
            }
        }

        var contactNames = new Dictionary<Guid, string>();
        if (contactIds.Count > 0)
        {
            var contactQuery = await _contactRepository.GetQueryableAsync();
            if (contactQuery != null)
            {
                foreach (var ct in contactQuery.Where(ct => contactIds.Contains(ct.Id)).ToList())
                {
                    var name = ct.FullName ?? ct.Id.ToString();
                    contactNames[ct.Id] = string.IsNullOrWhiteSpace(ct.Email) ? name : $"{name} ({ct.Email})";
                }
            }
        }

        return items.Select(e =>
        {
            string? recipientName = e.EmailCampaignFor switch
            {
                EmailCampaignFor.Lead => leadNames.TryGetValue(e.RecipientId, out var ln) ? ln : null,
                EmailCampaignFor.Contact => contactNames.TryGetValue(e.RecipientId, out var cn) ? cn : null,
                _ => null,
            };

            return new EmailCampaignDto
            {
                Id = e.Id,
                CampaignId = e.CampaignId,
                CampaignName = campaignNames.TryGetValue(e.CampaignId, out var campName) ? campName : null,
                EmailCampaignFor = e.EmailCampaignFor,
                RecipientId = e.RecipientId,
                RecipientName = recipientName,
                SenderId = e.SenderId,
                StartDate = e.StartDate,
                EndDate = e.EndDate,
                Status = e.Status,
                CreationTime = e.CreationTime,
                LastModificationTime = e.LastModificationTime,
            };
        }).ToList();
    }
}
