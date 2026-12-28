using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Maintenance;
using MyERP.Maintenance.DomainServices;
using MyERP.Maintenance.Entities;
using MyERP.Permissions;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Assets;

[Authorize(MyERPPermissions.Assets.Default)]
public class MaintenanceAppService : ApplicationService, IMaintenanceAppService
{
    private readonly IRepository<MaintenanceSchedule, Guid> _scheduleRepo;
    private readonly IRepository<MaintenanceVisit, Guid> _visitRepo;

    public MaintenanceAppService(
        IRepository<MaintenanceSchedule, Guid> scheduleRepo,
        IRepository<MaintenanceVisit, Guid> visitRepo)
    {
        _scheduleRepo = scheduleRepo;
        _visitRepo = visitRepo;
    }

    public async Task<PagedResultDto<MaintenanceScheduleDto>> GetScheduleListAsync(GetMaintenanceScheduleListDto input)
    {
        var query = (await _scheduleRepo.WithDetailsAsync()).AsQueryable();

        if (input.CompanyId.HasValue)
            query = query.Where(s => s.CompanyId == input.CompanyId.Value);
        if (input.CustomerId.HasValue)
            query = query.Where(s => s.CustomerId == input.CustomerId.Value);
        if (input.ItemId.HasValue)
            query = query.Where(s => s.ItemId == input.ItemId.Value);
        if (input.Status.HasValue)
            query = query.Where(s => (int)s.Status == input.Status.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter.Trim();
            query = query.Where(s => s.Periodicity.Contains(f));
        }

        var totalCount = query.Count();
        var items = query.OrderByDescending(s => s.StartDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<MaintenanceScheduleDto>(totalCount, items.Select(x => ObjectMapper.Map<MaintenanceSchedule, MaintenanceScheduleDto>(x)).ToList());
    }

    public async Task<MaintenanceScheduleDto> GetScheduleAsync(Guid id)
    {
        var ms = (await _scheduleRepo.WithDetailsAsync()).First(s => s.Id == id);
        return ObjectMapper.Map<MaintenanceSchedule, MaintenanceScheduleDto>(ms);
    }

    [Authorize(MyERPPermissions.Assets.Create)]
    public async Task<MaintenanceScheduleDto> CreateScheduleAsync(CreateMaintenanceScheduleDto input)
    {
        MaintenanceSchedule.ValidateEndDateVisits(input.StartDate, input.EndDate, input.Periodicity, input.NoOfVisits);

        if (input.CustomerId.HasValue)
        {
            var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.Customer, Guid>>();
            var customer = await customerRepo.FindAsync(input.CustomerId.Value);
            if (customer != null && customer.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("customerCompany", customer.CompanyId)
                    .WithData("scheduleCompany", input.CompanyId);
            }
        }

        if (input.AssetId.HasValue)
        {
            var assetRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Entities.Asset, Guid>>();
            var asset = await assetRepo.FindAsync(input.AssetId.Value);
            if (asset != null && asset.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("assetCompany", asset.CompanyId)
                    .WithData("scheduleCompany", input.CompanyId);
            }
        }

        if (input.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            if (soRepo != null)
            {
                var so = await soRepo.FindAsync(input.SalesOrderId.Value);
                if (so != null && so.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("salesOrderCompany", so.CompanyId)
                        .WithData("scheduleCompany", input.CompanyId);
                }
            }

            await MaintenanceParityHelper.ValidateNoDuplicateSubmittedScheduleForSalesOrderAsync(_scheduleRepo, input.SalesOrderId);
        }

        var companyRestriction = LazyServiceProvider?.LazyGetService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        if (companyRestriction != null)
        {
            await companyRestriction.ValidateTransactionCompanyAsync(
                "MaintenanceSchedule", input.CompanyId,
                itemIds: input.ItemId.HasValue ? new[] { input.ItemId.Value } : null,
                customerIds: input.CustomerId.HasValue ? new[] { input.CustomerId.Value } : null);
        }

        var ms = new MaintenanceSchedule(GuidGenerator.Create(), input.CompanyId,
            input.StartDate, input.EndDate, input.Periodicity, CurrentTenant.Id)
        {
            AssetId = input.AssetId,
            ItemId = input.ItemId,
            SerialNoId = input.SerialNoId,
            CustomerId = input.CustomerId,
            SalesOrderId = input.SalesOrderId,
            SalesPersonId = input.SalesPersonId,
            NoOfVisits = input.NoOfVisits,
        };
        var generator = LazyServiceProvider?.LazyGetService<MaintenanceScheduleGenerator>();
        if (generator != null)
        {
            await generator.GenerateAsync(ms);
        }
        await _scheduleRepo.InsertAsync(ms, autoSave: true);
        return ObjectMapper.Map<MaintenanceSchedule, MaintenanceScheduleDto>(ms);
    }

    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<MaintenanceScheduleDto> UpdateScheduleAsync(Guid id, CreateMaintenanceScheduleDto input)
    {
        var ms = (await _scheduleRepo.WithDetailsAsync()).First(s => s.Id == id);
        if (ms.Status != MaintenanceScheduleStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft Maintenance Schedules can be updated.");
        }

        if (input.CustomerId.HasValue)
        {
            var customerRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.Customer, Guid>>();
            if (customerRepo != null)
            {
                var customer = await customerRepo.FindAsync(input.CustomerId.Value);
                if (customer != null && customer.CompanyId != ms.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("customerCompany", customer.CompanyId)
                        .WithData("scheduleCompany", ms.CompanyId);
                }
            }
        }

        if (input.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider?.LazyGetService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            if (soRepo != null)
            {
                var so = await soRepo.FindAsync(input.SalesOrderId.Value);
                if (so != null && so.CompanyId != ms.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("salesOrderCompany", so.CompanyId)
                        .WithData("scheduleCompany", ms.CompanyId);
                }
            }

            await MaintenanceParityHelper.ValidateNoDuplicateSubmittedScheduleForSalesOrderAsync(_scheduleRepo, input.SalesOrderId, ms.Id);
        }

        var companyRestriction = LazyServiceProvider?.LazyGetService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        if (companyRestriction != null)
        {
            await companyRestriction.ValidateTransactionCompanyAsync(
                "MaintenanceSchedule", ms.CompanyId,
                itemIds: input.ItemId.HasValue ? new[] { input.ItemId.Value } : null,
                customerIds: input.CustomerId.HasValue ? new[] { input.CustomerId.Value } : null);
        }

        var changed = ms.UpdateDetails(
            input.CustomerId,
            input.ItemId,
            input.SerialNoId,
            input.SalesOrderId,
            input.AssetId,
            input.SalesPersonId,
            input.StartDate,
            input.EndDate,
            input.Periodicity,
            input.NoOfVisits);

        if (changed || ms.Details.Count == 0)
        {
            var generator = LazyServiceProvider?.LazyGetService<MaintenanceScheduleGenerator>();
            if (generator != null)
            {
                await generator.GenerateAsync(ms);
            }
        }

        await _scheduleRepo.UpdateAsync(ms, autoSave: true);
        return ObjectMapper.Map<MaintenanceSchedule, MaintenanceScheduleDto>(ms);
    }

    [Authorize(MyERPPermissions.Assets.Submit)]
    public async Task<MaintenanceScheduleDto> SubmitScheduleAsync(Guid id)
    {
        var ms = (await _scheduleRepo.WithDetailsAsync()).First(s => s.Id == id);
        if (ms.Details.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Please click on 'Generate Schedule' to generate scheduled visits before submitting.");
        }

        await MaintenanceParityHelper.ValidateNoDuplicateSubmittedScheduleForSalesOrderAsync(_scheduleRepo, ms.SalesOrderId, ms.Id);

        var serialNoRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
        var ownershipWarning = await MaintenanceParityHelper.ValidateAndApplySerialNoOnScheduleSubmitAsync(serialNoRepo, ms);

        ms.Submit();
        await _scheduleRepo.UpdateAsync(ms, autoSave: true);
        var dto = ObjectMapper.Map<MaintenanceSchedule, MaintenanceScheduleDto>(ms);
        dto.SerialNoOwnershipWarning = ownershipWarning;
        return dto;
    }

    [Authorize(MyERPPermissions.Assets.Submit)]
    public async Task<MaintenanceScheduleDto> CancelScheduleAsync(Guid id)
    {
        var ms = (await _scheduleRepo.WithDetailsAsync()).First(s => s.Id == id);
        ms.Cancel();
        await _scheduleRepo.UpdateAsync(ms, autoSave: true);

        var serialNoRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
        await MaintenanceParityHelper.RestoreSerialNoAmcOnScheduleCancelAsync(serialNoRepo, _scheduleRepo, ms);

        return ObjectMapper.Map<MaintenanceSchedule, MaintenanceScheduleDto>(ms);
    }

    [Authorize(MyERPPermissions.Assets.Delete)]
    public async Task DeleteScheduleAsync(Guid id)
    {
        var ms = await _scheduleRepo.GetAsync(id);
        if (ms.Status != MaintenanceScheduleStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft Maintenance Schedules can be deleted.");
        }

        await _scheduleRepo.DeleteAsync(ms);
    }

    // --- Maintenance Visit CRUD ---

    public async Task<PagedResultDto<MaintenanceVisitDto>> GetVisitListAsync(GetMaintenanceVisitListDto input)
    {
        var query = (await _visitRepo.WithDetailsAsync()).AsQueryable();

        if (input.CompletionStatus.HasValue)
            query = query.Where(v => v.CompletionStatus == input.CompletionStatus.Value);
        if (input.MaintenanceScheduleId.HasValue)
            query = query.Where(v => v.MaintenanceScheduleId == input.MaintenanceScheduleId.Value);
        if (!string.IsNullOrWhiteSpace(input.MaintenanceType))
            query = query.Where(v => v.MaintenanceType == input.MaintenanceType);
        if (input.CustomerId.HasValue)
            query = query.Where(v => v.CustomerId == input.CustomerId.Value);

        var totalCount = query.Count();
        var items = query.OrderByDescending(v => v.VisitDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<MaintenanceVisitDto>(totalCount,
            items.Select(ObjectMapper.Map<MaintenanceVisit, MaintenanceVisitDto>).ToList());
    }

    public async Task<MaintenanceVisitDto> GetVisitAsync(Guid id)
    {
        var visit = (await _visitRepo.WithDetailsAsync()).First(v => v.Id == id);
        return ObjectMapper.Map<MaintenanceVisit, MaintenanceVisitDto>(visit);
    }

    [Authorize(MyERPPermissions.Assets.Create)]
    public async Task<MaintenanceVisitDto> CreateVisitAsync(CreateMaintenanceVisitDto input)
    {
        var purposes = input.Purposes ?? [];
        var visitItemIds = purposes.Where(p => p.ItemId.HasValue).Select(p => p.ItemId!.Value).Distinct().ToArray();
        await ValidateVisitReferencesAsync(
            input.CompanyId,
            input.CustomerId,
            input.MaintenanceScheduleId,
            input.MaintenanceScheduleDetailId,
            input.VisitDate,
            input.WarrantyClaimId,
            visitItemIds,
            purposes);

        var visit = new MaintenanceVisit(GuidGenerator.Create(), input.CompanyId,
            input.VisitDate, input.MaintenanceType, CurrentTenant.Id)
        {
            VisitTime = input.VisitTime,
            MaintenanceScheduleId = input.MaintenanceScheduleId,
            MaintenanceScheduleDetailId = input.MaintenanceScheduleDetailId,
            WarrantyClaimId = input.WarrantyClaimId,
            CustomerId = input.CustomerId,
            ContactId = input.ContactId,
            CustomerFeedback = input.CustomerFeedback,
        };

        foreach (var p in purposes)
        {
            visit.AddPurpose(new MaintenanceVisitPurpose(GuidGenerator.Create(), visit.Id, p.WorkDone ?? string.Empty)
            {
                ItemId = p.ItemId,
                ItemName = p.ItemName,
                SerialNoId = p.SerialNoId,
                ServicePersonId = p.ServicePersonId,
                MaintenanceScheduleDetailId = p.MaintenanceScheduleDetailId ?? input.MaintenanceScheduleDetailId,
                WorkDetails = p.WorkDetails,
            });
        }

        await _visitRepo.InsertAsync(visit, autoSave: true);
        return ObjectMapper.Map<MaintenanceVisit, MaintenanceVisitDto>(visit);
    }

    [Authorize(MyERPPermissions.Assets.Edit)]
    public async Task<MaintenanceVisitDto> UpdateVisitAsync(Guid id, CreateMaintenanceVisitDto input)
    {
        var visit = (await _visitRepo.WithDetailsAsync()).First(v => v.Id == id);

        if (visit.CompletionStatus == MaintenanceVisitStatus.Completed ||
            visit.CompletionStatus == MaintenanceVisitStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("message", "Cannot edit a completed or cancelled visit.");
        }

        var purposes = input.Purposes ?? [];
        var visitItemIds = purposes.Where(p => p.ItemId.HasValue).Select(p => p.ItemId!.Value).Distinct().ToArray();
        await ValidateVisitReferencesAsync(
            visit.CompanyId,
            input.CustomerId,
            input.MaintenanceScheduleId,
            input.MaintenanceScheduleDetailId,
            input.VisitDate,
            input.WarrantyClaimId,
            visitItemIds,
            purposes);

        visit.VisitDate = input.VisitDate;
        visit.VisitTime = input.VisitTime;
        visit.MaintenanceType = input.MaintenanceType;
        visit.MaintenanceScheduleId = input.MaintenanceScheduleId;
        visit.MaintenanceScheduleDetailId = input.MaintenanceScheduleDetailId;
        visit.WarrantyClaimId = input.WarrantyClaimId;
        visit.CustomerId = input.CustomerId;
        visit.ContactId = input.ContactId;
        visit.CustomerFeedback = input.CustomerFeedback;

        if (input.Purposes != null)
        {
            visit.ClearPurposes();
            foreach (var p in input.Purposes)
            {
                visit.AddPurpose(new MaintenanceVisitPurpose(GuidGenerator.Create(), visit.Id, p.WorkDone ?? string.Empty)
                {
                    ItemId = p.ItemId,
                    ItemName = p.ItemName,
                    SerialNoId = p.SerialNoId,
                    ServicePersonId = p.ServicePersonId,
                    MaintenanceScheduleDetailId = p.MaintenanceScheduleDetailId ?? input.MaintenanceScheduleDetailId,
                    WorkDetails = p.WorkDetails,
                });
            }
        }

        await _visitRepo.UpdateAsync(visit, autoSave: true);
        return ObjectMapper.Map<MaintenanceVisit, MaintenanceVisitDto>(visit);
    }

    private async Task ValidateVisitReferencesAsync(
        Guid companyId,
        Guid? customerId,
        Guid? maintenanceScheduleId,
        Guid? maintenanceScheduleDetailId,
        DateTime visitDate,
        Guid? warrantyClaimId,
        Guid[] itemIds,
        CreateMaintenanceVisitPurposeDto[] purposes)
    {
        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "MaintenanceVisit", companyId,
            itemIds: itemIds.Length > 0 ? itemIds : null,
            customerIds: customerId.HasValue ? new[] { customerId.Value } : null);

        await MaintenanceParityHelper.ValidateVisitScheduleLinkAsync(
            _scheduleRepo,
            companyId,
            customerId,
            maintenanceScheduleId,
            maintenanceScheduleDetailId,
            visitDate,
            purposes.Select(p => p.MaintenanceScheduleDetailId));

        var serialNoRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
        await MaintenanceParityHelper.ValidateVisitSerialNosAsync(
            serialNoRepo,
            customerId,
            purposes.Select(p => (p.ItemId, p.SerialNoId)));

        if (warrantyClaimId.HasValue)
        {
            var claimRepo = LazyServiceProvider?.LazyGetService<IRepository<WarrantyClaim, Guid>>();
            if (claimRepo != null)
            {
                var claim = await claimRepo.FindAsync(warrantyClaimId.Value);
                if (claim != null)
                {
                    if (claim.CompanyId != companyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("warrantyClaimCompany", claim.CompanyId)
                            .WithData("visitCompany", companyId);
                    }

                    if (customerId.HasValue && claim.CustomerId != customerId.Value)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", "Warranty Claim does not belong to the selected Customer.");
                    }
                }
            }
        }
    }

    [Authorize(MyERPPermissions.Assets.Submit)]
    public async Task<MaintenanceVisitDto> CompleteVisitAsync(Guid id)
    {
        var visit = await _visitRepo.GetAsync(id);
        visit.Complete();
        await _visitRepo.UpdateAsync(visit, autoSave: true);

        await MaintenanceParityHelper.SyncScheduleDetailsForVisitAsync(_scheduleRepo, _visitRepo, visit);

        var claimRepo = LazyServiceProvider.LazyGetService<IRepository<WarrantyClaim, Guid>>();
        await MaintenanceParityHelper.SyncWarrantyClaimForVisitAsync(claimRepo, _visitRepo, visit);

        return ObjectMapper.Map<MaintenanceVisit, MaintenanceVisitDto>(visit);
    }

    [Authorize(MyERPPermissions.Assets.Submit)]
    public async Task<MaintenanceVisitDto> PartiallyCompleteVisitAsync(Guid id)
    {
        var visit = await _visitRepo.GetAsync(id);
        visit.PartiallyComplete();
        await _visitRepo.UpdateAsync(visit, autoSave: true);

        await MaintenanceParityHelper.SyncScheduleDetailsForVisitAsync(_scheduleRepo, _visitRepo, visit);

        var claimRepo = LazyServiceProvider.LazyGetService<IRepository<WarrantyClaim, Guid>>();
        await MaintenanceParityHelper.SyncWarrantyClaimForVisitAsync(claimRepo, _visitRepo, visit);

        return ObjectMapper.Map<MaintenanceVisit, MaintenanceVisitDto>(visit);
    }

    [Authorize(MyERPPermissions.Assets.Submit)]
    public async Task<MaintenanceVisitDto> CancelVisitAsync(Guid id)
    {
        var visit = await _visitRepo.GetAsync(id);

        await MaintenanceParityHelper.EnsureNoLaterActiveVisitsBeforeCancelAsync(_visitRepo, visit);

        visit.Cancel();
        await _visitRepo.UpdateAsync(visit, autoSave: true);

        await MaintenanceParityHelper.SyncScheduleDetailsForVisitAsync(_scheduleRepo, _visitRepo, visit);

        var claimRepo = LazyServiceProvider.LazyGetService<IRepository<WarrantyClaim, Guid>>();
        await MaintenanceParityHelper.SyncWarrantyClaimForVisitAsync(claimRepo, _visitRepo, visit);

        return ObjectMapper.Map<MaintenanceVisit, MaintenanceVisitDto>(visit);
    }

    [Authorize(MyERPPermissions.Assets.Delete)]
    public async Task DeleteVisitAsync(Guid id)
    {
        var visit = await _visitRepo.GetAsync(id);
        if (visit.CompletionStatus == MaintenanceVisitStatus.Completed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("message", "Cannot delete a completed visit.");
        }
        await _visitRepo.DeleteAsync(id);
    }
}
