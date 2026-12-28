using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using MyERP.Inventory.Entities;
using MyERP.Maintenance.Entities;
using MyERP.Permissions;

namespace MyERP.Maintenance;

[Authorize(MyERPPermissions.MaintenanceVisits.Default)]
public class MaintenanceVisitAppService : ApplicationService, IMaintenanceVisitAppService
{
    private readonly IRepository<MaintenanceVisit, Guid> _visitRepository;
    private readonly IRepository<WarrantyClaim, Guid> _warrantyClaimRepository;

    public MaintenanceVisitAppService(
        IRepository<MaintenanceVisit, Guid> visitRepository,
        IRepository<WarrantyClaim, Guid> warrantyClaimRepository)
    {
        _visitRepository = visitRepository;
        _warrantyClaimRepository = warrantyClaimRepository;
    }

    public async Task<MaintenanceVisitDto> GetAsync(Guid id)
    {
        var entity = await _visitRepository.GetAsync(id);
        return MapToDto(entity);
    }

    public async Task<PagedResultDto<MaintenanceVisitDto>> GetListAsync(GetMaintenanceVisitListDto input)
    {
        var queryable = await _visitRepository.GetQueryableAsync();
        queryable = queryable.WhereIf(input.CustomerId.HasValue,
            v => v.CustomerId == input.CustomerId!.Value);
        queryable = queryable.WhereIf(input.MaintenanceScheduleId.HasValue,
            v => v.MaintenanceScheduleId == input.MaintenanceScheduleId!.Value);
        queryable = queryable.WhereIf(input.MaintenanceType.HasValue,
            v => v.MaintenanceType == (input.MaintenanceType == 0 ? "Scheduled" :
                input.MaintenanceType == 1 ? "Unscheduled" : "Breakdown"));

        var totalCount = queryable.Count();
        var items = queryable
            .OrderByDescending(v => v.VisitDate)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        return new PagedResultDto<MaintenanceVisitDto>(
            totalCount, items.Select(MapToDto).ToList());
    }

    [Authorize(MyERPPermissions.MaintenanceVisits.Create)]
    public async Task<MaintenanceVisitDto> CreateAsync(CreateMaintenanceVisitDto input)
    {
        var purposes = input.Purposes ?? new List<CreateMaintenanceVisitPurposeDto>();
        var itemIds = purposes.Where(p => p.ItemId != Guid.Empty).Select(p => p.ItemId).Distinct().ToArray();
        if (itemIds.Length > 0)
        {
            var itemValidation = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
            if (itemValidation != null)
            {
                await itemValidation.ValidateItemsForTransactionAsync(itemIds);
            }
        }

        var companyRestriction = LazyServiceProvider?.LazyGetService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        if (companyRestriction != null)
        {
            await companyRestriction.ValidateTransactionCompanyAsync(
                "MaintenanceVisit", input.CompanyId,
                itemIds: itemIds.Length > 0 ? itemIds : null,
                customerIds: input.CustomerId != Guid.Empty ? new[] { input.CustomerId } : null);
        }

        await ValidateVisitReferencesAsync(
            input.CompanyId,
            input.CustomerId,
            input.MaintenanceScheduleId,
            input.MaintenanceScheduleDetailId,
            input.VisitDate,
            input.WarrantyClaimId,
            purposes);

        var typeStr = input.MaintenanceType switch
        {
            0 => "Scheduled",
            1 => "Unscheduled",
            2 => "Breakdown",
            _ => "Scheduled"
        };

        var entity = new MaintenanceVisit(
            GuidGenerator.Create(), input.CompanyId,
            input.VisitDate, typeStr, CurrentTenant.Id)
        {
            VisitTime = input.VisitTime,
            CustomerId = input.CustomerId,
            ContactId = input.ContactId,
            MaintenanceScheduleId = input.MaintenanceScheduleId,
            MaintenanceScheduleDetailId = input.MaintenanceScheduleDetailId,
            WarrantyClaimId = input.WarrantyClaimId,
            CustomerFeedback = input.CustomerFeedback,
        };

        foreach (var purposeDto in purposes)
        {
            entity.AddPurpose(new MaintenanceVisitPurpose(
                GuidGenerator.Create(), entity.Id, purposeDto.WorkDone ?? string.Empty)
            {
                ItemId = purposeDto.ItemId != Guid.Empty ? purposeDto.ItemId : null,
                ItemName = purposeDto.ItemName,
                SerialNoId = purposeDto.SerialNoId,
                ServicePersonId = purposeDto.ServicePersonId,
                MaintenanceScheduleDetailId = purposeDto.MaintenanceScheduleDetailId ?? input.MaintenanceScheduleDetailId,
                WorkDetails = purposeDto.WorkDetails,
            });
        }

        await _visitRepository.InsertAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "MaintenanceVisit", entity.Id,
                "Created", entity.CompanyId,
                entity.Id.ToString()[..8], "Draft", "Draft", CurrentUser?.Id,
                $"Maintenance Visit {entity.Id.ToString()[..8]} created ({entity.MaintenanceType})", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.MaintenanceVisits.Edit)]
    public async Task<MaintenanceVisitDto> UpdateAsync(Guid id, CreateMaintenanceVisitDto input)
    {
        var entity = await _visitRepository.GetAsync(id);
        if (entity.CompletionStatus is MaintenanceVisitStatus.Completed or MaintenanceVisitStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Completed or cancelled Maintenance Visits cannot be updated.");
        }

        var purposes = input.Purposes ?? new List<CreateMaintenanceVisitPurposeDto>();
        await ValidateVisitReferencesAsync(
            entity.CompanyId,
            input.CustomerId,
            input.MaintenanceScheduleId,
            input.MaintenanceScheduleDetailId,
            input.VisitDate,
            input.WarrantyClaimId,
            purposes);

        entity.VisitDate = input.VisitDate;
        entity.VisitTime = input.VisitTime;
        entity.MaintenanceType = input.MaintenanceType switch
        {
            0 => "Scheduled",
            1 => "Unscheduled",
            2 => "Breakdown",
            _ => entity.MaintenanceType,
        };
        entity.ContactId = input.ContactId;
        entity.CustomerId = input.CustomerId;
        entity.MaintenanceScheduleId = input.MaintenanceScheduleId;
        entity.MaintenanceScheduleDetailId = input.MaintenanceScheduleDetailId;
        entity.WarrantyClaimId = input.WarrantyClaimId;
        entity.CustomerFeedback = input.CustomerFeedback;

        if (input.Purposes != null)
        {
            entity.ClearPurposes();
            foreach (var purposeDto in input.Purposes)
            {
                entity.AddPurpose(new MaintenanceVisitPurpose(
                    GuidGenerator.Create(), entity.Id, purposeDto.WorkDone ?? string.Empty)
                {
                    ItemId = purposeDto.ItemId != Guid.Empty ? purposeDto.ItemId : null,
                    ItemName = purposeDto.ItemName,
                    SerialNoId = purposeDto.SerialNoId,
                    ServicePersonId = purposeDto.ServicePersonId,
                    MaintenanceScheduleDetailId = purposeDto.MaintenanceScheduleDetailId ?? input.MaintenanceScheduleDetailId,
                    WorkDetails = purposeDto.WorkDetails,
                });
            }
        }

        await _visitRepository.UpdateAsync(entity, autoSave: true);
        return MapToDto(entity);
    }

    /// <summary>
    /// Ensures linked Maintenance Schedule, Schedule Detail rows, Warranty Claim, and Serial Nos are valid.
    /// Per ERPNext maintenance_visit.py &amp; PR #65964.
    /// </summary>
    private async Task ValidateVisitReferencesAsync(
        Guid companyId,
        Guid customerId,
        Guid? maintenanceScheduleId,
        Guid? maintenanceScheduleDetailId,
        DateTime visitDate,
        Guid? warrantyClaimId,
        IEnumerable<CreateMaintenanceVisitPurposeDto> purposes)
    {
        var purposeList = purposes.ToList();
        var scheduleRepo = LazyServiceProvider?.LazyGetService<IRepository<MaintenanceSchedule, Guid>>();
        await MaintenanceParityHelper.ValidateVisitScheduleLinkAsync(
            scheduleRepo,
            companyId,
            customerId != Guid.Empty ? customerId : null,
            maintenanceScheduleId,
            maintenanceScheduleDetailId,
            visitDate,
            purposeList.Select(p => p.MaintenanceScheduleDetailId));

        var serialNoRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
        await MaintenanceParityHelper.ValidateVisitSerialNosAsync(
            serialNoRepo,
            customerId != Guid.Empty ? customerId : null,
            purposeList.Select(p => ((Guid?)(p.ItemId != Guid.Empty ? p.ItemId : null), p.SerialNoId)));

        if (warrantyClaimId.HasValue)
        {
            var claim = await _warrantyClaimRepository.FindAsync(warrantyClaimId.Value);
            if (claim != null)
            {
                if (claim.CompanyId != companyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("warrantyClaimCompany", claim.CompanyId)
                        .WithData("visitCompany", companyId);
                }

                if (claim.CustomerId != customerId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", "Warranty Claim does not belong to the selected Customer.");
                }
            }
        }
    }

    [Authorize(MyERPPermissions.MaintenanceVisits.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entity = await _visitRepository.GetAsync(id);
        if (entity.CompletionStatus == MaintenanceVisitStatus.Completed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Completed Maintenance Visits cannot be deleted; cancel instead.");
        }

        await _visitRepository.DeleteAsync(entity);
    }

    [Authorize(MyERPPermissions.MaintenanceVisits.Submit)]
    public async Task<MaintenanceVisitDto> SubmitAsync(Guid id)
    {
        var entity = await _visitRepository.GetAsync(id);
        entity.Complete();
        await _visitRepository.UpdateAsync(entity, autoSave: true);

        // Sync linked Maintenance Schedule Detail status & actual date (ERPNext update_status_and_actual_date)
        var scheduleRepo = LazyServiceProvider?.LazyGetService<IRepository<MaintenanceSchedule, Guid>>();
        await MaintenanceParityHelper.SyncScheduleDetailsForVisitAsync(scheduleRepo, _visitRepository, entity);

        // Cascade resolution to linked Warranty Claim (Gotcha #4171 / #5974)
        await MaintenanceParityHelper.SyncWarrantyClaimForVisitAsync(_warrantyClaimRepository, _visitRepository, entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "MaintenanceVisit", entity.Id,
                "Completed", entity.CompanyId,
                entity.Id.ToString()[..8], "Draft", "Completed", CurrentUser?.Id,
                $"Maintenance Visit {entity.Id.ToString()[..8]} completed on {entity.VisitDate:yyyy-MM-dd}", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.MaintenanceVisits.Submit)]
    public async Task<MaintenanceVisitDto> CancelAsync(Guid id)
    {
        var entity = await _visitRepository.GetAsync(id);
        var previousStatus = entity.CompletionStatus.ToString();

        // Guards: must cancel newer active visits first for the same Schedule or Warranty Claim (ERPNext check_if_last_visit)
        await MaintenanceParityHelper.EnsureNoLaterActiveVisitsBeforeCancelAsync(_visitRepository, entity);

        entity.Cancel();
        await _visitRepository.UpdateAsync(entity, autoSave: true);

        // Recalculate linked Maintenance Schedule Detail status & actual date
        var scheduleRepo = LazyServiceProvider?.LazyGetService<IRepository<MaintenanceSchedule, Guid>>();
        await MaintenanceParityHelper.SyncScheduleDetailsForVisitAsync(scheduleRepo, _visitRepository, entity);

        // Cascade restoration to linked Warranty Claim (respecting is_superseded_by_completed_visit)
        await MaintenanceParityHelper.SyncWarrantyClaimForVisitAsync(_warrantyClaimRepository, _visitRepository, entity);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "MaintenanceVisit", entity.Id,
                "Cancelled", entity.CompanyId,
                entity.Id.ToString()[..8], previousStatus, "Cancelled", CurrentUser?.Id,
                $"Maintenance Visit {entity.Id.ToString()[..8]} cancelled", CurrentTenant?.Id));
        }

        return MapToDto(entity);
    }

    /// <summary>
    /// Creates draft Maintenance Visit pre-filled from Warranty Claim (Gotchas #6010 / #4171).
    /// </summary>
    [Authorize(MyERPPermissions.MaintenanceVisits.Create)]
    public async Task<CreateMaintenanceVisitDto> MakeFromWarrantyClaimAsync(Guid warrantyClaimId)
    {
        var claim = await _warrantyClaimRepository.GetAsync(warrantyClaimId);
        if (claim.Status is WarrantyClaimStatus.Cancelled or WarrantyClaimStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", $"Cannot create Maintenance Visit for a {claim.Status} Warranty Claim.");
        }

        var query = await _visitRepository.GetQueryableAsync();
        if (query != null && query.Any(v => v.WarrantyClaimId == warrantyClaimId && v.CompletionStatus == MaintenanceVisitStatus.Completed))
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("reason", "A completed Maintenance Visit already exists for this Warranty Claim.");
        }

        return new CreateMaintenanceVisitDto
        {
            CompanyId = claim.CompanyId,
            CustomerId = claim.CustomerId,
            AddressId = claim.ServiceAddressId,
            VisitDate = DateTime.UtcNow.Date,
            MaintenanceType = 2, // Breakdown
            WarrantyClaimId = claim.Id,
            Purposes = new List<CreateMaintenanceVisitPurposeDto>
            {
                new CreateMaintenanceVisitPurposeDto
                {
                    ItemId = claim.ItemId,
                    SerialNoId = claim.SerialNoId,
                    WorkDone = claim.Complaint,
                    Status = 0
                }
            }
        };
    }

    /// <summary>
    /// Computes summary metrics for a Maintenance Visit (Gotcha #6010).
    /// </summary>
    public async Task<MaintenanceVisitSummaryDto> GetSummaryAsync(Guid id)
    {
        var entity = await _visitRepository.GetAsync(id);
        return new MaintenanceVisitSummaryDto
        {
            Id = entity.Id,
            VisitNumber = entity.Id.ToString("N")[..8].ToUpper(),
            MaintenanceType = entity.MaintenanceType,
            VisitDate = entity.VisitDate,
            CompletionStatus = (int)entity.CompletionStatus,
            CustomerId = entity.CustomerId,
            MaintenanceScheduleId = entity.MaintenanceScheduleId,
            WarrantyClaimId = entity.WarrantyClaimId,
            TotalPurposesCount = entity.Purposes.Count,
            CanSubmit = entity.CompletionStatus is MaintenanceVisitStatus.Open or MaintenanceVisitStatus.PartiallyCompleted,
            CanCancel = entity.CompletionStatus is MaintenanceVisitStatus.Completed or MaintenanceVisitStatus.PartiallyCompleted,
        };
    }

    private static MaintenanceVisitDto MapToDto(MaintenanceVisit entity) => new()
    {
        Id = entity.Id,
        CompanyId = entity.CompanyId,
        VisitNumber = entity.Id.ToString("N")[..8].ToUpper(),
        CustomerId = entity.CustomerId ?? Guid.Empty,
        ContactId = entity.ContactId,
        MaintenanceType = entity.MaintenanceType switch
        {
            "Scheduled" => 0,
            "Unscheduled" => 1,
            "Breakdown" => 2,
            _ => 0
        },
        VisitDate = entity.VisitDate,
        VisitTime = entity.VisitTime,
        CompletionStatus = (int)entity.CompletionStatus,
        MaintenanceScheduleId = entity.MaintenanceScheduleId,
        MaintenanceScheduleDetailId = entity.MaintenanceScheduleDetailId,
        WarrantyClaimId = entity.WarrantyClaimId,
        CustomerFeedback = entity.CustomerFeedback,
        IsSubmitted = entity.CompletionStatus == MaintenanceVisitStatus.Completed,
        IsCancelled = entity.CompletionStatus == MaintenanceVisitStatus.Cancelled,
        Purposes = entity.Purposes.Select(p => new MaintenanceVisitPurposeDto
        {
            Id = p.Id,
            ItemId = p.ItemId ?? Guid.Empty,
            ItemName = p.ItemName,
            SerialNoId = p.SerialNoId,
            ServicePersonId = p.ServicePersonId,
            MaintenanceScheduleDetailId = p.MaintenanceScheduleDetailId,
            WorkDone = p.WorkDone,
            WorkDetails = p.WorkDetails,
            Status = entity.CompletionStatus == MaintenanceVisitStatus.Completed ? 2
                : entity.CompletionStatus == MaintenanceVisitStatus.PartiallyCompleted ? 1 : 0,
        }).ToList()
    };
}
