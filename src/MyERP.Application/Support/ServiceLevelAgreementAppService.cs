using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Permissions;
using MyERP.Support.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Support;

[Authorize(MyERPPermissions.ServiceLevelAgreements.Default)]
public class ServiceLevelAgreementAppService : ApplicationService, IServiceLevelAgreementAppService
{
    private readonly IRepository<ServiceLevelAgreement, Guid> _repository;

    public ServiceLevelAgreementAppService(IRepository<ServiceLevelAgreement, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<ServiceLevelAgreementDto> GetAsync(Guid id)
    {
        var entity = (await _repository.WithDetailsAsync()).First(s => s.Id == id);
        return MapToDto(entity);
    }

    public async Task<PagedResultDto<ServiceLevelAgreementDto>> GetListAsync(GetServiceLevelAgreementListDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(s => s.CompanyId == input.CompanyId.Value);
        if (input.IsActive.HasValue)
            query = query.Where(s => s.IsActive == input.IsActive.Value);
        if (!string.IsNullOrWhiteSpace(input.EntityType))
            query = query.Where(s => s.EntityType == input.EntityType);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(s => s.Name.Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderBy(s => s.Name)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<ServiceLevelAgreementDto>(totalCount, items.Select(MapToDto).ToList());
    }

    [Authorize(MyERPPermissions.ServiceLevelAgreements.Create)]
    public async Task<ServiceLevelAgreementDto> CreateAsync(CreateServiceLevelAgreementDto input)
    {
        await GuardSingleDefaultAsync(input.CompanyId, input.IsDefault, null);
        await GuardUniqueEntityScopeAsync(input.CompanyId, input.EntityType, input.EntityId, null);

        var entity = new ServiceLevelAgreement(GuidGenerator.Create(), input.CompanyId, input.Name,
            input.ResolutionTimeHours, input.ResponseTimeHours, CurrentTenant.Id)
        {
            EntityType = string.IsNullOrWhiteSpace(input.EntityType) ? null : input.EntityType.Trim(),
            EntityId = input.EntityId,
            HolidayListId = input.HolidayListId,
            StartDate = input.StartDate?.Date,
            EndDate = input.EndDate?.Date,
            IsDefault = input.IsDefault,
            ApplyOnResolution = input.ApplyOnResolution,
            IsActive = input.IsActive,
        };

        PopulateChildrenAndValidate(entity, input);

        await _repository.InsertAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ServiceLevelAgreement", entity.Id,
                "Created", entity.CompanyId,
                entity.Name, "Draft", entity.IsActive ? "Active" : "Inactive", CurrentUser?.Id,
                $"Service Level Agreement '{entity.Name}' created", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.ServiceLevelAgreements.Edit)]
    public async Task<ServiceLevelAgreementDto> UpdateAsync(Guid id, CreateServiceLevelAgreementDto input)
    {
        var entity = (await _repository.WithDetailsAsync()).First(s => s.Id == id);
        await GuardSingleDefaultAsync(entity.CompanyId, input.IsDefault, id);
        await GuardUniqueEntityScopeAsync(entity.CompanyId, input.EntityType, input.EntityId, id);

        entity.Name = Check.NotNullOrWhiteSpace(input.Name, nameof(input.Name), ServiceLevelAgreementConsts.MaxNameLength);
        entity.EntityType = string.IsNullOrWhiteSpace(input.EntityType) ? null : input.EntityType.Trim();
        entity.EntityId = input.EntityId;
        entity.HolidayListId = input.HolidayListId;
        entity.StartDate = input.StartDate?.Date;
        entity.EndDate = input.EndDate?.Date;
        entity.ResolutionTimeHours = input.ResolutionTimeHours;
        entity.ResponseTimeHours = input.ResponseTimeHours;
        entity.IsDefault = input.IsDefault;
        entity.ApplyOnResolution = input.ApplyOnResolution;
        entity.IsActive = input.IsActive;

        entity.ClearPriorities();
        entity.ClearServiceDays();
        PopulateChildrenAndValidate(entity, input);

        await _repository.UpdateAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ServiceLevelAgreement", entity.Id,
                "Updated", entity.CompanyId,
                entity.Name, entity.IsActive ? "Active" : "Inactive", entity.IsActive ? "Active" : "Inactive", CurrentUser?.Id,
                $"Service Level Agreement '{entity.Name}' updated", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.ServiceLevelAgreements.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var issueRepo = LazyServiceProvider?.LazyGetService<IRepository<Issue, Guid>>();
        if (issueRepo != null)
        {
            var issueQuery = await issueRepo.GetQueryableAsync();
            if (issueQuery != null && issueQuery.Any(i =>
                i.ServiceLevelAgreementId == id
                && (i.Status == IssueStatus.Open || i.Status == IssueStatus.Replied || i.Status == IssueStatus.OnHold)))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Cannot delete a Service Level Agreement linked to active Issues. Disable it instead.");
            }
        }

        await _repository.DeleteAsync(id);
    }

    private void PopulateChildrenAndValidate(ServiceLevelAgreement entity, CreateServiceLevelAgreementDto input)
    {
        foreach (var p in input.Priorities ?? Enumerable.Empty<CreateServiceLevelPriorityDto>())
        {
            if (p.ResponseTimeHours <= 0 || (input.ApplyOnResolution && p.ResolutionTimeHours <= 0))
            {
                throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                    .WithData("field", "ResponseTimeHours/ResolutionTimeHours");
            }

            entity.AddPriority(new ServiceLevelPriority(GuidGenerator.Create(), entity.Id,
                p.PriorityName, p.ResponseTimeHours, p.ResolutionTimeHours) { IsDefault = p.IsDefault });
        }

        foreach (var d in input.ServiceDays ?? Enumerable.Empty<CreateServiceDayDto>())
        {
            entity.AddServiceDay(new ServiceDay(GuidGenerator.Create(), entity.Id, d.DayOfWeek, d.StartTime, d.EndTime));
        }

        entity.ValidatePriorities();
        entity.ValidateScheduleAndDates();
    }

    /// <summary>Only one default SLA is allowed per company (matches ERPNext's default-scoping rule).</summary>
    private async Task GuardSingleDefaultAsync(Guid companyId, bool isDefault, Guid? excludingId)
    {
        if (!isDefault) return;

        var query = await _repository.GetQueryableAsync();
        var hasOtherDefault = query.Any(s => s.CompanyId == companyId && s.IsDefault && s.Id != excludingId);
        if (hasOtherDefault)
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateDefaultServiceLevelAgreement);
    }

    /// <summary>Only one SLA per (CompanyId, EntityType, EntityId) per ERPNext service_level_agreement.py validate_doc.</summary>
    private async Task GuardUniqueEntityScopeAsync(Guid companyId, string? entityType, Guid? entityId, Guid? excludingId)
    {
        if (string.IsNullOrWhiteSpace(entityType) || !entityId.HasValue || entityId.Value == Guid.Empty)
            return;

        var normalizedType = entityType.Trim();
        var query = await _repository.GetQueryableAsync();
        if (query == null) return;

        var duplicate = query.Any(s =>
            s.CompanyId == companyId
            && s.EntityType == normalizedType
            && s.EntityId == entityId.Value
            && s.Id != excludingId);

        if (duplicate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateRecord)
                .WithData("detail", $"A Service Level Agreement for {normalizedType} already exists.");
        }
    }

    private static ServiceLevelAgreementDto MapToDto(ServiceLevelAgreement entity) => new()
    {
        Id = entity.Id,
        CompanyId = entity.CompanyId,
        Name = entity.Name,
        EntityType = entity.EntityType,
        EntityId = entity.EntityId,
        HolidayListId = entity.HolidayListId,
        StartDate = entity.StartDate,
        EndDate = entity.EndDate,
        DefaultPriority = entity.DefaultPriority,
        ResolutionTimeHours = entity.ResolutionTimeHours,
        ResponseTimeHours = entity.ResponseTimeHours,
        IsDefault = entity.IsDefault,
        ApplyOnResolution = entity.ApplyOnResolution,
        IsActive = entity.IsActive,
        CreationTime = entity.CreationTime,
        LastModificationTime = entity.LastModificationTime,
        Priorities = entity.Priorities.Select(p => new ServiceLevelPriorityDto
        {
            Id = p.Id,
            PriorityName = p.PriorityName,
            ResponseTimeHours = p.ResponseTimeHours,
            ResolutionTimeHours = p.ResolutionTimeHours,
            IsDefault = p.IsDefault,
        }).ToList(),
        ServiceDays = entity.ServiceDays.Select(d => new ServiceDayDto
        {
            Id = d.Id,
            DayOfWeek = d.DayOfWeek,
            StartTime = d.StartTime,
            EndTime = d.EndTime,
        }).ToList(),
    };
}
