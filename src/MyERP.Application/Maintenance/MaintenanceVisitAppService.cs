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
using MyERP.Sales.Entities;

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
        return await MapToDtoAsync(entity);
    }

    public async Task<PagedResultDto<MaintenanceVisitDto>> GetListAsync(GetMaintenanceVisitListDto input)
    {
        var maintenanceType = input.MaintenanceType.HasValue ? GetTypeName(input.MaintenanceType.Value) : null;
        var queryable = (await _visitRepository.GetQueryableAsync())
            .WhereIf(input.CompanyId.HasValue, v => v.CompanyId == input.CompanyId!.Value)
            .WhereIf(input.CustomerId.HasValue, v => v.CustomerId == input.CustomerId!.Value)
            .WhereIf(input.MaintenanceScheduleId.HasValue, v => v.MaintenanceScheduleId == input.MaintenanceScheduleId!.Value)
            .WhereIf(input.WarrantyClaimId.HasValue, v => v.WarrantyClaimId == input.WarrantyClaimId!.Value)
            .WhereIf(maintenanceType != null, v => v.MaintenanceType == maintenanceType)
            .WhereIf(input.CompletionStatus.HasValue, v => (int)v.CompletionStatus == input.CompletionStatus!.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var term = input.Filter.Trim().ToLower();
            var customers = await LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>().GetQueryableAsync();
            var customerIds = customers.Where(c => c.Name.ToLower().Contains(term)).Select(c => c.Id);
            queryable = queryable.Where(v =>
                (v.CustomerId != null && customerIds.Contains(v.CustomerId.Value))
                || v.Purposes.Any(p => (p.ItemName != null && p.ItemName.ToLower().Contains(term)) || p.WorkDone.ToLower().Contains(term)));
        }

        var totalCount = queryable.Count();
        var visits = queryable
            .OrderByDescending(v => v.VisitDate)
            .ThenByDescending(v => v.CreationTime)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        return new PagedResultDto<MaintenanceVisitDto>(totalCount, await MapToDtosAsync(visits));
    }

    [Authorize(MyERPPermissions.MaintenanceVisits.Create)]
    public async Task<MaintenanceVisitDto> CreateAsync(CreateMaintenanceVisitDto input)
    {
        await ValidateInputAsync(input.CompanyId, input);

        var entity = new MaintenanceVisit(
            GuidGenerator.Create(), input.CompanyId,
            input.VisitDate, GetTypeName(input.MaintenanceType), CurrentTenant.Id)
        {
            VisitTime = input.VisitTime,
            CustomerId = input.CustomerId,
            ContactId = input.ContactId,
            MaintenanceScheduleId = input.MaintenanceScheduleId,
            MaintenanceScheduleDetailId = input.MaintenanceScheduleDetailId,
            WarrantyClaimId = input.WarrantyClaimId,
            CustomerFeedback = input.CustomerFeedback,
        };

        await AddPurposesAsync(entity, input);

        await _visitRepository.InsertAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "MaintenanceVisit", entity.Id,
                "Created", entity.CompanyId,
                GetVisitNumber(entity.Id), "Draft", "Draft", CurrentUser?.Id,
                $"Maintenance Visit {GetVisitNumber(entity.Id)} created ({entity.MaintenanceType})", CurrentTenant?.Id));
        }

        return await MapToDtoAsync(entity);
    }

    [Authorize(MyERPPermissions.MaintenanceVisits.Edit)]
    public async Task<MaintenanceVisitDto> UpdateAsync(Guid id, CreateMaintenanceVisitDto input)
    {
        var entity = await _visitRepository.GetAsync(id);
        if (entity.CompletionStatus != MaintenanceVisitStatus.Open)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only open Maintenance Visits can be updated.");
        }

        await ValidateInputAsync(entity.CompanyId, input);

        entity.VisitDate = input.VisitDate;
        entity.VisitTime = input.VisitTime;
        entity.MaintenanceType = GetTypeName(input.MaintenanceType);
        entity.ContactId = input.ContactId;
        entity.CustomerId = input.CustomerId;
        entity.MaintenanceScheduleId = input.MaintenanceScheduleId;
        entity.MaintenanceScheduleDetailId = input.MaintenanceScheduleDetailId;
        entity.WarrantyClaimId = input.WarrantyClaimId;
        entity.CustomerFeedback = input.CustomerFeedback;

        entity.ClearPurposes();
        await AddPurposesAsync(entity, input);

        await _visitRepository.UpdateAsync(entity, autoSave: true);
        return await MapToDtoAsync(entity);
    }

    private static string GetTypeName(int maintenanceType) => maintenanceType switch
    {
        1 => "Unscheduled",
        2 => "Breakdown",
        _ => "Scheduled",
    };

    private async Task ValidateInputAsync(Guid companyId, CreateMaintenanceVisitDto input)
    {
        var purposes = input.Purposes ?? new List<CreateMaintenanceVisitPurposeDto>();
        var itemIds = purposes.Where(p => p.ItemId != Guid.Empty).Select(p => p.ItemId).Distinct().ToArray();
        if (itemIds.Length > 0)
        {
            var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
            await itemValidation.ValidateItemsForTransactionAsync(itemIds);
        }

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "MaintenanceVisit", companyId,
            itemIds: itemIds.Length > 0 ? itemIds : null,
            customerIds: input.CustomerId != Guid.Empty ? new[] { input.CustomerId } : null);

        await ValidateVisitReferencesAsync(
            companyId,
            input.CustomerId,
            input.MaintenanceScheduleId,
            input.MaintenanceScheduleDetailId,
            input.VisitDate,
            input.WarrantyClaimId,
            purposes);

        // Per ERPNext maintenance_visit.py validate_purpose_table() and the mandatory customer / work_done fields.
        if (input.CustomerId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Customer is required on a Maintenance Visit.");
        }

        if (purposes.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Add at least one item to the Maintenance Visit purposes.");
        }

        var missingWork = purposes.FindIndex(p => string.IsNullOrWhiteSpace(p.WorkDone));
        if (missingWork >= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Row {missingWork + 1}: Work Done is required.");
        }
    }

    private async Task AddPurposesAsync(MaintenanceVisit entity, CreateMaintenanceVisitDto input)
    {
        var itemNames = await MaintenanceParityHelper.LoadLookupAsync(
            LazyServiceProvider?.LazyGetService<IRepository<Item, Guid>>(),
            input.Purposes.Select(p => (Guid?)p.ItemId),
            i => new MaintenanceParityHelper.LookupRow<string> { Id = i.Id, Value = i.ItemName });

        foreach (var purposeDto in input.Purposes)
        {
            entity.AddPurpose(new MaintenanceVisitPurpose(
                GuidGenerator.Create(), entity.Id, purposeDto.WorkDone!)
            {
                ItemId = purposeDto.ItemId != Guid.Empty ? purposeDto.ItemId : null,
                ItemName = string.IsNullOrWhiteSpace(purposeDto.ItemName)
                    ? itemNames.GetValueOrDefault(purposeDto.ItemId)
                    : purposeDto.ItemName,
                SerialNoId = purposeDto.SerialNoId,
                ServicePersonId = purposeDto.ServicePersonId,
                MaintenanceScheduleDetailId = purposeDto.MaintenanceScheduleDetailId ?? input.MaintenanceScheduleDetailId,
                WorkDetails = purposeDto.WorkDetails,
            });
        }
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
            purposeList.Select(p => (p.MaintenanceScheduleDetailId ?? maintenanceScheduleDetailId, (Guid?)p.ItemId)));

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
        if (entity.CompletionStatus is MaintenanceVisitStatus.Completed or MaintenanceVisitStatus.PartiallyCompleted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Completed or partially completed Maintenance Visits cannot be deleted; cancel instead.");
        }

        await _visitRepository.DeleteAsync(entity);
    }

    [Authorize(MyERPPermissions.MaintenanceVisits.Submit)]
    public Task<MaintenanceVisitDto> SubmitAsync(Guid id) => FinishAsync(id, v => v.Complete());

    /// <summary>Records a visit whose work is not finished; a later visit can complete it.</summary>
    [Authorize(MyERPPermissions.MaintenanceVisits.Submit)]
    public Task<MaintenanceVisitDto> PartiallyCompleteAsync(Guid id) => FinishAsync(id, v => v.PartiallyComplete());

    private async Task<MaintenanceVisitDto> FinishAsync(Guid id, Action<MaintenanceVisit> transition)
    {
        var entity = await _visitRepository.GetAsync(id);
        var previousStatus = entity.CompletionStatus.ToString();
        transition(entity);
        await _visitRepository.UpdateAsync(entity, autoSave: true);

        // Sync linked Maintenance Schedule Detail status & actual date (ERPNext update_status_and_actual_date)
        var scheduleRepo = LazyServiceProvider?.LazyGetService<IRepository<MaintenanceSchedule, Guid>>();
        await MaintenanceParityHelper.SyncScheduleDetailsForVisitAsync(scheduleRepo, _visitRepository, entity);

        // Cascade resolution to linked Warranty Claim (Gotcha #4171 / #5974)
        await MaintenanceParityHelper.SyncWarrantyClaimForVisitAsync(_warrantyClaimRepository, _visitRepository, entity);

        var newStatus = entity.CompletionStatus.ToString();
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "MaintenanceVisit", entity.Id,
                newStatus, entity.CompanyId,
                GetVisitNumber(entity.Id), previousStatus, newStatus, CurrentUser?.Id,
                $"Maintenance Visit {GetVisitNumber(entity.Id)} {(entity.CompletionStatus == MaintenanceVisitStatus.Completed ? "completed" : "partially completed")} on {entity.VisitDate:yyyy-MM-dd}", CurrentTenant?.Id));
        }

        return await MapToDtoAsync(entity);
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
                GetVisitNumber(entity.Id), previousStatus, "Cancelled", CurrentUser?.Id,
                $"Maintenance Visit {GetVisitNumber(entity.Id)} cancelled", CurrentTenant?.Id));
        }

        return await MapToDtoAsync(entity);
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

    /// <summary>Uses the random middle of the sequential id, like <see cref="MaintenanceScheduleAppService.GetScheduleNumber"/>.</summary>
    internal static string GetVisitNumber(Guid id) => id.ToString("N")[12..20].ToUpper();

    /// <summary>
    /// Computes summary metrics for a Maintenance Visit (Gotcha #6010).
    /// </summary>
    public async Task<MaintenanceVisitSummaryDto> GetSummaryAsync(Guid id)
    {
        var entity = await _visitRepository.GetAsync(id);
        return new MaintenanceVisitSummaryDto
        {
            Id = entity.Id,
            VisitNumber = GetVisitNumber(entity.Id),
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

    private async Task<MaintenanceVisitDto> MapToDtoAsync(MaintenanceVisit entity) =>
        (await MapToDtosAsync(new List<MaintenanceVisit> { entity }))[0];

    private async Task<List<MaintenanceVisitDto>> MapToDtosAsync(List<MaintenanceVisit> visits)
    {
        var customers = await MaintenanceParityHelper.LoadLookupAsync(
            LazyServiceProvider?.LazyGetService<IRepository<Customer, Guid>>(),
            visits.Select(v => v.CustomerId),
            c => new MaintenanceParityHelper.LookupRow<string> { Id = c.Id, Value = c.Name });
        var claims = await MaintenanceParityHelper.LoadLookupAsync(
            _warrantyClaimRepository,
            visits.Select(v => v.WarrantyClaimId),
            c => new MaintenanceParityHelper.LookupRow<string> { Id = c.Id, Value = c.ClaimNumber });
        var serials = await MaintenanceParityHelper.LoadLookupAsync(
            LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>(),
            visits.SelectMany(v => v.Purposes).Select(p => p.SerialNoId),
            n => new MaintenanceParityHelper.LookupRow<string> { Id = n.Id, Value = n.SerialNumber });
        var servicePersons = await MaintenanceParityHelper.LoadLookupAsync(
            LazyServiceProvider?.LazyGetService<IRepository<SalesPerson, Guid>>(),
            visits.SelectMany(v => v.Purposes).Select(p => p.ServicePersonId),
            p => new MaintenanceParityHelper.LookupRow<string> { Id = p.Id, Value = p.Name });

        return visits.Select(v =>
        {
            var dto = MapToDto(v);
            dto.CustomerName = customers.GetValueOrDefault(dto.CustomerId);
            dto.WarrantyClaimNumber = claims.GetValueOrDefault(v.WarrantyClaimId ?? Guid.Empty);
            dto.MaintenanceScheduleNumber = v.MaintenanceScheduleId.HasValue
                ? MaintenanceScheduleAppService.GetScheduleNumber(v.MaintenanceScheduleId.Value)
                : null;
            foreach (var purpose in dto.Purposes)
            {
                purpose.SerialNumber = serials.GetValueOrDefault(purpose.SerialNoId ?? Guid.Empty);
                purpose.ServicePersonName = servicePersons.GetValueOrDefault(purpose.ServicePersonId ?? Guid.Empty);
            }

            return dto;
        }).ToList();
    }

    private static MaintenanceVisitDto MapToDto(MaintenanceVisit entity) => new()
    {
        Id = entity.Id,
        CompanyId = entity.CompanyId,
        VisitNumber = GetVisitNumber(entity.Id),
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
            ItemId = p.ItemId,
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
