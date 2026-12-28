using System;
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
public class CampaignAppService : ApplicationService, ICampaignAppService
{
    private readonly IRepository<Campaign, Guid> _repository;

    public CampaignAppService(IRepository<Campaign, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<CampaignDto> GetAsync(Guid id)
    {
        var entity = (await _repository.WithDetailsAsync()).First(c => c.Id == id);
        return MapToDto(entity);
    }

    public async Task<PagedResultDto<CampaignDto>> GetListAsync(GetCampaignListDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(c => c.CampaignName.Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderBy(c => c.CampaignName)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<CampaignDto>(totalCount, items.Select(MapToDto).ToList());
    }

    [Authorize(MyERPPermissions.Leads.Create)]
    public async Task<CampaignDto> CreateAsync(CreateUpdateCampaignDto input)
    {
        await GuardUniqueNameAsync(input.CampaignName, null);

        var entity = new Campaign(GuidGenerator.Create(), input.CampaignName, CurrentTenant.Id)
        {
            Description = input.Description,
        };

        foreach (var s in input.EmailSchedules ?? Enumerable.Empty<CreateCampaignEmailScheduleDto>())
        {
            entity.AddEmailSchedule(new CampaignEmailSchedule(GuidGenerator.Create(), entity.Id, s.EmailTemplateId, s.SendAfterDays));
        }

        await _repository.InsertAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Campaign", entity.Id,
                "Created", Guid.Empty,
                entity.CampaignName, "Draft", "Active",
                CurrentUser?.Id,
                $"Campaign '{entity.CampaignName}' created with {entity.EmailSchedules.Count} email schedules", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<CampaignDto> UpdateAsync(Guid id, CreateUpdateCampaignDto input)
    {
        await GuardUniqueNameAsync(input.CampaignName, id);

        var entity = (await _repository.WithDetailsAsync()).First(c => c.Id == id);
        entity.CampaignName = Check.NotNullOrWhiteSpace(input.CampaignName, nameof(input.CampaignName), CampaignConsts.MaxCampaignNameLength);
        entity.Description = input.Description;

        if (input.EmailSchedules != null)
        {
            entity.ClearEmailSchedules();
            foreach (var s in input.EmailSchedules)
            {
                entity.AddEmailSchedule(new CampaignEmailSchedule(GuidGenerator.Create(), entity.Id, s.EmailTemplateId, s.SendAfterDays));
            }
        }

        await _repository.UpdateAsync(entity, autoSave: true);

        // Refresh EndDate & Status of active EmailCampaigns linked to this Campaign (ERPNext refresh_end_date)
        var emailCampaignRepo = LazyServiceProvider?.LazyGetService<IRepository<EmailCampaign, Guid>>();
        if (emailCampaignRepo != null && entity.EmailSchedules.Count > 0)
        {
            var maxDays = entity.MaxSendAfterDays();
            var today = DateTime.UtcNow.Date;
            var ecQuery = await emailCampaignRepo.GetQueryableAsync();
            var linked = ecQuery?
                .Where(ec => ec.CampaignId == entity.Id && ec.Status != EmailCampaignStatus.Unsubscribed)
                .ToList();
            if (linked != null)
            {
                foreach (var ec in linked)
                {
                    ec.RefreshEndDate(maxDays, today);
                    await emailCampaignRepo.UpdateAsync(ec);
                }
            }
        }

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Campaign", entity.Id,
                "Updated", Guid.Empty,
                entity.CampaignName, "Active", "Active",
                CurrentUser?.Id,
                $"Campaign '{entity.CampaignName}' updated ({entity.EmailSchedules.Count} email schedules)", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var emailCampaignRepo = LazyServiceProvider?.LazyGetService<IRepository<EmailCampaign, Guid>>();
        if (emailCampaignRepo != null)
        {
            var ecQuery = await emailCampaignRepo.GetQueryableAsync();
            if (ecQuery != null && ecQuery.Any(ec =>
                ec.CampaignId == id
                && (ec.Status == EmailCampaignStatus.Scheduled || ec.Status == EmailCampaignStatus.InProgress)))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot delete a Campaign with active Email Campaigns. Unsubscribe or complete them first.");
            }
        }

        await _repository.DeleteAsync(id);
    }

    /// <summary>
    /// Resolves the UTM Campaign identifier that leads link to for this campaign.
    /// Per ERPNext PR #59906 / commit 8afb4a6e39: whitelisted method for users with campaign read access.
    /// </summary>
    [Authorize(MyERPPermissions.Leads.Default)]
    public async Task<string> GetUtmCampaignAsync(Guid id)
    {
        var campaign = await _repository.GetAsync(id);
        return campaign.CampaignName;
    }

    private async Task GuardUniqueNameAsync(string campaignName, Guid? excludeId)
    {
        var trimmed = Check.NotNullOrWhiteSpace(campaignName, nameof(campaignName), CampaignConsts.MaxCampaignNameLength).Trim();
        var query = await _repository.GetQueryableAsync();
        if (query == null) return;

        var existingNames = query
            .Where(c => !excludeId.HasValue || c.Id != excludeId.Value)
            .Select(c => c.CampaignName)
            .ToList();

        if (existingNames.Any(n => string.Equals(n?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("detail", $"Campaign '{trimmed}' already exists.");
        }
    }

    private static CampaignDto MapToDto(Campaign e) => new()
    {
        Id = e.Id,
        CampaignName = e.CampaignName,
        Description = e.Description,
        CreationTime = e.CreationTime,
        LastModificationTime = e.LastModificationTime,
        EmailSchedules = e.EmailSchedules
            .OrderBy(s => s.SendAfterDays)
            .Select(s => new CampaignEmailScheduleDto
            {
                Id = s.Id,
                EmailTemplateId = s.EmailTemplateId,
                SendAfterDays = s.SendAfterDays,
            }).ToList(),
    };
}
