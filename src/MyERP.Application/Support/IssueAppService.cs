using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.HumanResources.Entities;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using MyERP.Support.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Support;

[Authorize(MyERPPermissions.Issues.Default)]
public class IssueAppService : ApplicationService, IIssueAppService
{
    private readonly IRepository<Issue, Guid> _issueRepository;
    private readonly IRepository<ServiceLevelAgreement, Guid> _slaRepository;

    public IssueAppService(IRepository<Issue, Guid> issueRepository, IRepository<ServiceLevelAgreement, Guid> slaRepository)
    {
        _issueRepository = issueRepository;
        _slaRepository = slaRepository;
    }

    public async Task<IssueDto> GetAsync(Guid id)
    {
        var issue = await _issueRepository.GetAsync(id);
        return MapToDto(issue);
    }

    public async Task<PagedResultDto<IssueDto>> GetListAsync(GetIssueListDto input)
    {
        var query = await _issueRepository.GetQueryableAsync();
        if (input.Status.HasValue)
            query = query.Where(i => i.Status == input.Status.Value);
        if (input.CompanyId.HasValue)
            query = query.Where(i => i.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Priority))
            query = query.Where(i => i.Priority == input.Priority);
        if (input.CustomerId.HasValue)
            query = query.Where(i => i.CustomerId == input.CustomerId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(i => i.Subject.Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderByDescending(i => i.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<IssueDto>(totalCount, items.Select(MapToDto).ToList());
    }

    [Authorize(MyERPPermissions.Issues.Create)]
    public async Task<IssueDto> CreateAsync(CreateIssueDto input)
    {
        if (input.CustomerId.HasValue)
        {
            var companyRestriction = LazyServiceProvider?.LazyGetService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
            if (companyRestriction != null)
            {
                await companyRestriction.ValidateTransactionCompanyAsync(
                    "Issue", input.CompanyId, customerIds: new[] { input.CustomerId.Value });
            }
        }

        var sla = await FindApplicableSlaAsync(input.CompanyId, input.CustomerId);
        var effectivePriority = !string.IsNullOrWhiteSpace(input.Priority)
            ? input.Priority.Trim()
            : (!string.IsNullOrWhiteSpace(sla?.DefaultPriority) ? sla!.DefaultPriority! : "Medium");

        var issue = new Issue(GuidGenerator.Create(), input.CompanyId, input.Subject, CurrentTenant.Id)
        {
            Description = input.Description,
            Priority = effectivePriority,
            IssueType = input.IssueType,
            CustomerId = input.CustomerId,
            AssignedToId = input.AssignedToId,
            RaisedVia = input.RaisedVia,
        };

        if (sla != null)
        {
            var holidays = await LoadSlaHolidayDatesAsync(sla);
            var (responseHours, resolutionHours) = sla.GetTargets(issue.Priority);
            issue.ApplySla(sla.Id, responseHours, resolutionHours,
                sla.ComputeDeadline(issue.OpeningDate, responseHours, holidays),
                sla.ComputeDeadline(issue.OpeningDate, resolutionHours, holidays));
        }

        await _issueRepository.InsertAsync(issue, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Issue", issue.Id,
                "Created", issue.CompanyId,
                issue.Subject, "Draft", issue.Status.ToString(), CurrentUser?.Id,
                $"Issue '{issue.Subject}' created with priority {issue.Priority}", CurrentTenant?.Id));
        }

        return MapToDto(issue);
    }

    [Authorize(MyERPPermissions.Issues.Edit)]
    public async Task<IssueDto> UpdateAsync(Guid id, UpdateIssueDto input)
    {
        var issue = await _issueRepository.GetAsync(id);
        if (input.CustomerId.HasValue)
        {
            var companyRestriction = LazyServiceProvider?.LazyGetService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
            if (companyRestriction != null)
            {
                await companyRestriction.ValidateTransactionCompanyAsync(
                    "Issue", issue.CompanyId, customerIds: new[] { input.CustomerId.Value });
            }
        }

        var slaScopeChanged = issue.UpdateDetails(
            input.Subject,
            input.Description,
            input.Priority,
            input.IssueType,
            input.CustomerId,
            input.AssignedToId,
            input.RaisedVia);

        if (slaScopeChanged)
        {
            var sla = await FindApplicableSlaAsync(issue.CompanyId, issue.CustomerId);
            if (sla != null)
            {
                var holidays = await LoadSlaHolidayDatesAsync(sla);
                var (responseHours, resolutionHours) = sla.GetTargets(issue.Priority);
                issue.ApplySla(sla.Id, responseHours, resolutionHours,
                    sla.ComputeDeadline(issue.OpeningDate, responseHours, holidays),
                    sla.ComputeDeadline(issue.OpeningDate, resolutionHours, holidays));
                issue.UpdateAgreementStatus();
            }
        }

        await _issueRepository.UpdateAsync(issue, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Issue", issue.Id,
                "Updated", issue.CompanyId,
                issue.Subject, issue.Status.ToString(), issue.Status.ToString(), CurrentUser?.Id,
                $"Issue '{issue.Subject}' updated", CurrentTenant?.Id));
        }

        return MapToDto(issue);
    }

    /// <summary>
    /// Resolves the applicable SLA respecting SupportSettings.TrackServiceLevelAgreement,
    /// validity window (StartDate..EndDate), and ERPNext entity hierarchy precedence:
    /// Customer > Customer Group > Territory > Company Default.
    /// </summary>
    private async Task<ServiceLevelAgreement?> FindApplicableSlaAsync(Guid companyId, Guid? customerId)
    {
        var settings = await LoadSupportSettingsAsync(companyId);
        if (settings != null && !settings.TrackServiceLevelAgreement)
        {
            return null;
        }

        var nowUtc = DateTime.UtcNow;
        var candidates = (await _slaRepository.WithDetailsAsync())
            .Where(s => s.CompanyId == companyId && s.IsActive)
            .ToList()
            .Where(s => s.IsValidOn(nowUtc))
            .ToList();

        if (candidates.Count == 0)
            return null;

        if (customerId.HasValue)
        {
            var customerScoped = candidates.FirstOrDefault(s =>
                string.Equals(s.EntityType, "Customer", StringComparison.OrdinalIgnoreCase)
                && s.EntityId == customerId.Value);
            if (customerScoped != null) return customerScoped;

            var customerRepo = LazyServiceProvider?.LazyGetService<IRepository<Customer, Guid>>();
            var customer = customerRepo != null ? await customerRepo.FindAsync(customerId.Value) : null;
            if (customer != null)
            {
                if (customer.CustomerGroupId.HasValue)
                {
                    var groupScoped = candidates.FirstOrDefault(s =>
                        string.Equals(s.EntityType, "Customer Group", StringComparison.OrdinalIgnoreCase)
                        && s.EntityId == customer.CustomerGroupId.Value);
                    if (groupScoped != null) return groupScoped;
                }

                if (customer.TerritoryId.HasValue)
                {
                    var territoryScoped = candidates.FirstOrDefault(s =>
                        string.Equals(s.EntityType, "Territory", StringComparison.OrdinalIgnoreCase)
                        && s.EntityId == customer.TerritoryId.Value);
                    if (territoryScoped != null) return territoryScoped;
                }
            }
        }

        return candidates.FirstOrDefault(s => s.IsDefault);
    }

    private async Task<SupportSettings?> LoadSupportSettingsAsync(Guid companyId)
    {
        var settingsRepo = LazyServiceProvider?.LazyGetService<IRepository<SupportSettings, Guid>>();
        if (settingsRepo == null) return null;

        var query = await settingsRepo.GetQueryableAsync();
        return query?.FirstOrDefault(s => s.CompanyId == companyId);
    }

    private async Task<IReadOnlyList<DateTime>?> LoadSlaHolidayDatesAsync(ServiceLevelAgreement? sla)
    {
        if (sla?.HolidayListId is not { } holidayListId)
            return null;

        var holidayRepo = LazyServiceProvider?.LazyGetService<IRepository<HolidayList, Guid>>();
        if (holidayRepo == null)
            return null;

        var query = await holidayRepo.WithDetailsAsync(h => h.Holidays);
        var list = query?.FirstOrDefault(h => h.Id == holidayListId)
            ?? await holidayRepo.FindAsync(holidayListId);

        return list?.Holidays.Select(h => h.HolidayDate.Date).ToList();
    }

    [Authorize(MyERPPermissions.Issues.Edit)]
    public async Task<IssueDto> ReplyAsync(Guid id)
    {
        var issue = await _issueRepository.GetAsync(id);
        issue.Reply();
        await _issueRepository.UpdateAsync(issue, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Issue", issue.Id,
                "Replied", issue.CompanyId,
                issue.Subject, issue.Status.ToString(), issue.Status.ToString(), CurrentUser?.Id,
                $"Reply added to issue '{issue.Subject}'", CurrentTenant?.Id));
        }

        return MapToDto(issue);
    }

    [Authorize(MyERPPermissions.Issues.Edit)]
    public async Task<IssueDto> ResolveAsync(Guid id, ResolveIssueDto input)
    {
        var issue = await _issueRepository.GetAsync(id);
        var sla = issue.ServiceLevelAgreementId.HasValue
            ? await _slaRepository.FindAsync(issue.ServiceLevelAgreementId.Value)
            : null;
        var holidays = await LoadSlaHolidayDatesAsync(sla);
        issue.Resolve(input.Resolution, sla, holidays);
        await _issueRepository.UpdateAsync(issue, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Issue", issue.Id,
                "Resolved", issue.CompanyId,
                issue.Subject, issue.Status.ToString(), "Resolved", CurrentUser?.Id,
                $"Issue {issue.Subject} resolved. Resolution: {input.Resolution}", CurrentTenant?.Id));
        }

        return MapToDto(issue);
    }

    [Authorize(MyERPPermissions.Issues.Edit)]
    public async Task<IssueDto> ReopenAsync(Guid id)
    {
        var issue = await _issueRepository.GetAsync(id);
        var sla = issue.ServiceLevelAgreementId.HasValue
            ? await _slaRepository.FindAsync(issue.ServiceLevelAgreementId.Value)
            : null;
        var holidays = await LoadSlaHolidayDatesAsync(sla);
        issue.Reopen(sla, holidays);
        await _issueRepository.UpdateAsync(issue, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Issue", issue.Id,
                "Reopened", issue.CompanyId,
                issue.Subject, issue.Status.ToString(), "Open", CurrentUser?.Id,
                $"Issue {issue.Subject} reopened", CurrentTenant?.Id));
        }

        return MapToDto(issue);
    }

    [Authorize(MyERPPermissions.Issues.Edit)]
    public async Task<IssueDto> HoldAsync(Guid id)
    {
        var issue = await _issueRepository.GetAsync(id);
        issue.Hold();
        await _issueRepository.UpdateAsync(issue, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Issue", issue.Id,
                "OnHold", issue.CompanyId,
                issue.Subject, issue.Status.ToString(), "OnHold", CurrentUser?.Id,
                $"Issue {issue.Subject} put on hold", CurrentTenant?.Id));
        }

        return MapToDto(issue);
    }

    [Authorize(MyERPPermissions.Issues.Edit)]
    public async Task<IssueDto> CancelAsync(Guid id)
    {
        var issue = await _issueRepository.GetAsync(id);
        var previousStatus = issue.Status.ToString();
        issue.Cancel();
        await _issueRepository.UpdateAsync(issue, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "Issue", issue.Id,
                "Cancelled", issue.CompanyId,
                issue.Subject, previousStatus, "Cancelled", CurrentUser?.Id,
                $"Issue '{issue.Subject}' cancelled", CurrentTenant?.Id));
        }

        return MapToDto(issue);
    }

    [Authorize(MyERPPermissions.Issues.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var issue = await _issueRepository.GetAsync(id);
        if (issue.Status == IssueStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Closed Issues cannot be deleted. Reopen or cancel instead.");
        }

        await _issueRepository.DeleteAsync(issue);
    }

    [Authorize(MyERPPermissions.Issues.Create)]
    public async Task<IssueDto> SplitAsync(Guid id, SplitIssueDto input)
    {
        var originalIssue = await _issueRepository.GetAsync(id);

        var splitIssue = new Issue(Guid.NewGuid(), originalIssue.CompanyId, input.Subject, originalIssue.TenantId)
        {
            Description = originalIssue.Description,
            Priority = originalIssue.Priority,
            IssueType = originalIssue.IssueType,
            CustomerId = originalIssue.CustomerId,
            ContactId = originalIssue.ContactId,
            AssignedToId = originalIssue.AssignedToId,
            RaisedVia = originalIssue.RaisedVia,
            SplitFromIssueId = originalIssue.Id
        };

        var sla = await FindApplicableSlaAsync(splitIssue.CompanyId, splitIssue.CustomerId);
        if (sla != null)
        {
            var holidays = await LoadSlaHolidayDatesAsync(sla);
            var (responseHours, resolutionHours) = sla.GetTargets(splitIssue.Priority);
            splitIssue.ApplySla(sla.Id, responseHours, resolutionHours,
                sla.ComputeDeadline(splitIssue.OpeningDate, responseHours, holidays),
                sla.ComputeDeadline(splitIssue.OpeningDate, resolutionHours, holidays));
        }

        await _issueRepository.InsertAsync(splitIssue);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                Guid.NewGuid(), "Issue", splitIssue.Id,
                "Created", splitIssue.CompanyId,
                splitIssue.Subject, "Draft", splitIssue.Status.ToString(), CurrentUser?.Id,
                $"Issue '{splitIssue.Subject}' split from '{originalIssue.Subject}'", CurrentTenant?.Id));
        }

        return MapToDto(splitIssue);
    }

    [Authorize(MyERPPermissions.Issues.Edit)]
    public async Task<IssueDto> ResetSlaAsync(Guid id, ResetIssueSlaDto input)
    {
        if (string.IsNullOrWhiteSpace(input.ResetReason))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Reset reason is required to reset Service Level Agreement.");
        }

        var issue = await _issueRepository.GetAsync(id);

        var settings = await LoadSupportSettingsAsync(issue.CompanyId);
        if (settings != null && !settings.AllowResettingServiceLevelAgreement)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Resetting Service Level Agreement is disabled in Support Settings.");
        }

        var effectivePriority = input.NewPriority ?? issue.Priority;
        ServiceLevelAgreement? sla = null;
        if (input.NewServiceLevelAgreementId.HasValue)
        {
            sla = await _slaRepository.FindAsync(input.NewServiceLevelAgreementId.Value);
        }
        else if (issue.ServiceLevelAgreementId.HasValue)
        {
            sla = await _slaRepository.FindAsync(issue.ServiceLevelAgreementId.Value);
        }
        else
        {
            sla = await FindApplicableSlaAsync(issue.CompanyId, issue.CustomerId);
        }

        decimal? responseHours = null;
        decimal? resolutionHours = null;
        DateTime? responseByDate = null;
        DateTime? resolutionByDate = null;

        if (sla != null)
        {
            var holidays = await LoadSlaHolidayDatesAsync(sla);
            var (respHours, resolHours) = sla.GetTargets(effectivePriority);
            responseHours = respHours;
            resolutionHours = resolHours;
            responseByDate = sla.ComputeDeadline(DateTime.UtcNow, respHours, holidays);
            resolutionByDate = sla.ComputeDeadline(DateTime.UtcNow, resolHours, holidays);
        }

        issue.ResetSla(
            input.ResetReason,
            sla?.Id,
            responseHours,
            resolutionHours,
            responseByDate,
            resolutionByDate,
            input.NewPriority);

        await _issueRepository.UpdateAsync(issue);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                Guid.NewGuid(), "Issue", issue.Id,
                "SlaReset", issue.CompanyId,
                issue.Subject, issue.Status.ToString(), issue.Status.ToString(), CurrentUser?.Id,
                $"SLA reset for issue '{issue.Subject}'. Reason: {input.ResetReason}", CurrentTenant?.Id));
        }

        return MapToDto(issue);
    }

    private static IssueDto MapToDto(Issue issue) => new()
    {
        Id = issue.Id,
        CompanyId = issue.CompanyId,
        Subject = issue.Subject,
        Description = issue.Description,
        Priority = issue.Priority,
        IssueType = issue.IssueType,
        CustomerId = issue.CustomerId,
        AssignedToId = issue.AssignedToId,
        RaisedVia = issue.RaisedVia,
        OpeningDate = issue.OpeningDate,
        ResolutionDate = issue.ResolutionDate,
        Resolution = issue.Resolution,
        FirstRespondedOn = issue.FirstRespondedOn,
        TotalHoldTimeSeconds = (double)(issue.TotalHoldTime * 3600m),
        ActualResolutionTimeHours = issue.ActualResolutionTimeHours,
        ActualFirstResponseTimeHours = issue.ActualFirstResponseTimeHours,
        IsSlaBreach = issue.IsSlaBreach,
        Status = issue.Status,
        ServiceLevelAgreementId = issue.ServiceLevelAgreementId,
        FirstResponseTime = issue.FirstResponseTime,
        ResolutionTime = issue.ResolutionTime,
        ResponseByDate = issue.ResponseByDate,
        ResolutionByDate = issue.ResolutionByDate,
        AgreementStatus = issue.AgreementStatus,
        SplitFromIssueId = issue.SplitFromIssueId,
        CreationTime = issue.CreationTime,
        CreatorId = issue.CreatorId,
        LastModificationTime = issue.LastModificationTime,
        LastModifierId = issue.LastModifierId,
    };
}
