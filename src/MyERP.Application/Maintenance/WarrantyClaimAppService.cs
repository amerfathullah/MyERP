using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Inventory.Entities;
using MyERP.Maintenance.Entities;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Maintenance;

[Authorize(MyERPPermissions.WarrantyClaims.Default)]
public class WarrantyClaimAppService : ApplicationService, IWarrantyClaimAppService
{
    private readonly IRepository<WarrantyClaim, Guid> _repository;
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<MaintenanceVisit, Guid> _visitRepository;

    public WarrantyClaimAppService(
        IRepository<WarrantyClaim, Guid> repository,
        IRepository<Customer, Guid> customerRepository,
        IRepository<Item, Guid> itemRepository,
        IRepository<MaintenanceVisit, Guid> visitRepository)
    {
        _repository = repository;
        _customerRepository = customerRepository;
        _itemRepository = itemRepository;
        _visitRepository = visitRepository;
    }

    public async Task<PagedResultDto<WarrantyClaimDto>> GetListAsync(GetWarrantyClaimListDto input)
    {
        var queryable = await _repository.GetQueryableAsync();

        if (input.CompanyId.HasValue)
            queryable = queryable.Where(x => x.CompanyId == input.CompanyId.Value);

        if (input.Status.HasValue)
            queryable = queryable.Where(x => (int)x.Status == input.Status.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var term = input.Filter.Trim().ToLower();

            var customerQ = await _customerRepository.GetQueryableAsync();
            var matchingCustomerIds = customerQ
                .Where(c => c.Name.ToLower().Contains(term))
                .Select(c => c.Id)
                .ToList();

            var itemQ = await _itemRepository.GetQueryableAsync();
            var matchingItemIds = itemQ
                .Where(i => i.ItemName.ToLower().Contains(term) || i.ItemCode.ToLower().Contains(term))
                .Select(i => i.Id)
                .ToList();

            var matchingSerialIds = new List<Guid>();
            var serialRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
            if (serialRepo != null)
            {
                var serialQ = await serialRepo.GetQueryableAsync();
                matchingSerialIds = serialQ
                    .Where(s => s.SerialNumber.ToLower().Contains(term))
                    .Select(s => s.Id)
                    .ToList();
            }

            queryable = queryable.Where(x =>
                x.ClaimNumber.ToLower().Contains(term) ||
                (x.Complaint != null && x.Complaint.ToLower().Contains(term)) ||
                matchingCustomerIds.Contains(x.CustomerId) ||
                matchingItemIds.Contains(x.ItemId) ||
                (x.SerialNoId.HasValue && matchingSerialIds.Contains(x.SerialNoId.Value)));
        }

        var totalCount = queryable.Count();
        var items = queryable
            .OrderByDescending(x => x.ComplaintDate)
            .ThenByDescending(x => x.CreationTime)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();

        var lookups = await BuildLookupsAsync(items);

        return new PagedResultDto<WarrantyClaimDto>(
            totalCount,
            items.Select(e => MapToDto(e, lookups)).ToList());
    }

    public async Task<WarrantyClaimDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return await BuildSingleDtoAsync(entity, validateSerialItemMatch: false);
    }

    [Authorize(MyERPPermissions.WarrantyClaims.Create)]
    public async Task<WarrantyClaimDto> CreateAsync(CreateWarrantyClaimDto input)
    {
        var itemValidation = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        if (itemValidation != null)
            await itemValidation.ValidateItemAsync(input.ItemId);

        var companyRestriction = LazyServiceProvider?.LazyGetService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        if (companyRestriction != null)
        {
            await companyRestriction.ValidateTransactionCompanyAsync(
                "WarrantyClaim", input.CompanyId, itemIds: new[] { input.ItemId }, customerIds: new[] { input.CustomerId });
        }

        var customer = await _customerRepository.FindAsync(input.CustomerId);
        var (serial, serialWarning) = await ValidateAndInspectSerialNoAsync(
            input.SerialNoId, input.CompanyId, input.ItemId, input.CustomerId, customer?.Name, validateStrict: true);

        await ValidateSalesInvoiceCompanyAsync(input.SalesInvoiceId, input.CompanyId);

        var entity = new WarrantyClaim(
            NewId(),
            input.CompanyId,
            input.CustomerId,
            input.ItemId,
            input.ComplaintDate,
            CurrentTenant?.Id);

        entity.ClaimNumber = $"WC-{DateTime.UtcNow:yyyyMMdd}-{NewId().ToString()[..6].ToUpperInvariant()}";
        entity.SerialNoId = input.SerialNoId;
        entity.SalesInvoiceId = input.SalesInvoiceId;
        entity.WarrantyExpiryDate = input.WarrantyExpiryDate ?? serial?.WarrantyExpiryDate;
        entity.AmcExpiryDate = input.AmcExpiryDate ?? serial?.AmcExpiryDate;
        entity.Complaint = input.Complaint;

        await _repository.InsertAsync(entity);

        await LogActivityAsync(
            entity, "Created", "Draft", "Open",
            $"Warranty Claim {entity.ClaimNumber} created");

        var dto = await BuildSingleDtoAsync(entity, validateSerialItemMatch: false, precomputedWarning: serialWarning);
        return dto;
    }

    [Authorize(MyERPPermissions.WarrantyClaims.Edit)]
    public async Task<WarrantyClaimDto> UpdateAsync(Guid id, UpdateWarrantyClaimDto input)
    {
        var entity = await _repository.GetAsync(id);

        if (entity.Status is not (WarrantyClaimStatus.Open or WarrantyClaimStatus.WorkInProgress))
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", entity.Status.ToString())
                .WithData("detail", "Only Open or Work In Progress Warranty Claims can be edited.");
        }

        var itemValidation = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        if (itemValidation != null)
            await itemValidation.ValidateItemAsync(input.ItemId);

        var companyRestriction = LazyServiceProvider?.LazyGetService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        if (companyRestriction != null)
        {
            await companyRestriction.ValidateTransactionCompanyAsync(
                "WarrantyClaim", entity.CompanyId, itemIds: new[] { input.ItemId }, customerIds: new[] { input.CustomerId });
        }

        var customer = await _customerRepository.FindAsync(input.CustomerId);
        var (serial, serialWarning) = await ValidateAndInspectSerialNoAsync(
            input.SerialNoId, entity.CompanyId, input.ItemId, input.CustomerId, customer?.Name, validateStrict: true);

        await ValidateSalesInvoiceCompanyAsync(input.SalesInvoiceId, entity.CompanyId);

        var warrantyExpiry = input.WarrantyExpiryDate ?? serial?.WarrantyExpiryDate;
        var amcExpiry = input.AmcExpiryDate ?? serial?.AmcExpiryDate;

        entity.UpdateDetails(
            input.CustomerId,
            input.ItemId,
            input.ComplaintDate,
            input.SerialNoId,
            input.SalesInvoiceId,
            warrantyExpiry,
            amcExpiry,
            input.Complaint);

        await _repository.UpdateAsync(entity);

        await LogActivityAsync(
            entity, "Updated", entity.Status.ToString(), entity.Status.ToString(),
            $"Warranty Claim {entity.ClaimNumber} updated");

        return await BuildSingleDtoAsync(entity, validateSerialItemMatch: false, precomputedWarning: serialWarning);
    }

    [Authorize(MyERPPermissions.WarrantyClaims.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);

        if (entity.Status != WarrantyClaimStatus.Open)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", entity.Status.ToString())
                .WithData("detail", "Only Open Warranty Claims can be deleted.");
        }

        var visits = (await _visitRepository.GetListAsync(v => v.WarrantyClaimId == id)) ?? new List<MaintenanceVisit>();
        if (visits.Any(v => v.CompletionStatus != MaintenanceVisitStatus.Cancelled))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot delete Warranty Claim with active Maintenance Visits. Please cancel all linked Maintenance Visits first.");
        }

        await _repository.DeleteAsync(entity);
    }

    [Authorize(MyERPPermissions.WarrantyClaims.Edit)]
    public async Task StartWorkAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        entity.StartWork();
        await _repository.UpdateAsync(entity);

        await LogActivityAsync(
            entity, "WorkStarted", "Open", "WorkInProgress",
            $"Work started on Warranty Claim {entity.ClaimNumber}");
    }

    [Authorize(MyERPPermissions.WarrantyClaims.Edit)]
    public async Task CloseAsync(Guid id, string? resolution)
    {
        var entity = await _repository.GetAsync(id);
        var previousStatus = entity.Status.ToString();
        entity.Close(resolution);
        await _repository.UpdateAsync(entity);

        await LogActivityAsync(
            entity, "Closed", previousStatus, "Closed",
            $"Warranty Claim {entity.ClaimNumber} closed. Resolution: {resolution}");
    }

    [Authorize(MyERPPermissions.WarrantyClaims.Reopen)]
    public async Task ReopenAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.Status != WarrantyClaimStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", entity.Status.ToString())
                .WithData("to", "Open")
                .WithData("detail", "Only Closed Warranty Claims can be reopened.");
        }

        entity.Reopen();
        await _repository.UpdateAsync(entity);

        await LogActivityAsync(
            entity, "Reopened", "Closed", "Open",
            $"Warranty Claim {entity.ClaimNumber} reopened");
    }

    [Authorize(MyERPPermissions.WarrantyClaims.Edit)]
    public async Task CancelAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);

        // Guard: check if any active maintenance visits exist for this claim (Gotcha #851 / #829)
        var visits = (await _visitRepository.GetListAsync(v => v.WarrantyClaimId == id)) ?? new List<MaintenanceVisit>();
        if (visits.Any(v => v.CompletionStatus != MaintenanceVisitStatus.Cancelled))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot cancel Warranty Claim with active Maintenance Visits. Please cancel all linked Maintenance Visits first.");
        }

        var previousStatus = entity.Status.ToString();
        entity.Cancel();
        await _repository.UpdateAsync(entity);

        await LogActivityAsync(
            entity, "Cancelled", previousStatus, "Cancelled",
            $"Warranty Claim {entity.ClaimNumber} cancelled");
    }

    [Authorize(MyERPPermissions.WarrantyClaims.Edit)]
    public async Task<Guid> CreateMaintenanceVisitAsync(Guid id)
    {
        var claim = await _repository.GetAsync(id);

        if (claim.Status is WarrantyClaimStatus.Closed or WarrantyClaimStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("from", claim.Status.ToString())
                .WithData("detail", "Cannot create Maintenance Visit for a Closed or Cancelled Warranty Claim.");
        }

        // ERPNext make_maintenance_visit parity: block if a Completed visit already exists
        var existingVisits = (await _visitRepository.GetListAsync(v => v.WarrantyClaimId == id)) ?? new List<MaintenanceVisit>();
        if (existingVisits.Any(v => v.CompletionStatus == MaintenanceVisitStatus.Completed))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Maintenance Visit has already been completed for this Warranty Claim.");
        }

        var item = await _itemRepository.FindAsync(claim.ItemId);

        var visit = new MaintenanceVisit(
            NewId(),
            claim.CompanyId,
            DateTime.UtcNow,
            "Breakdown",
            claim.TenantId)
        {
            CustomerId = claim.CustomerId,
            WarrantyClaimId = claim.Id
        };

        visit.AddPurpose(new MaintenanceVisitPurpose(
            NewId(),
            visit.Id,
            claim.Complaint ?? $"Warranty service for {item?.ItemName ?? "item"}")
        {
            ItemId = claim.ItemId,
            ItemName = item?.ItemName,
            SerialNoId = claim.SerialNoId,
            WorkDetails = claim.Resolution
        });

        await _visitRepository.InsertAsync(visit);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                NewId(), "MaintenanceVisit", visit.Id,
                "Created", visit.CompanyId,
                $"MV for {claim.ClaimNumber}", "Draft", "Open", CurrentUser?.Id,
                $"Maintenance Visit created from Warranty Claim {claim.ClaimNumber}", CurrentTenant?.Id));
        }

        return visit.Id;
    }

    public async Task<WarrantyClaimSerialDefaultsDto?> GetSerialNoDefaultsAsync(
        Guid serialNoId,
        Guid? customerId = null,
        DateTime? complaintDate = null)
    {
        var serialRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
        if (serialRepo == null) return null;

        var serial = await serialRepo.FindAsync(serialNoId);
        if (serial == null) return null;

        var item = await _itemRepository.FindAsync(serial.ItemId);
        var serialCustomer = serial.CustomerId.HasValue
            ? await _customerRepository.FindAsync(serial.CustomerId.Value)
            : null;

        string? warning = null;
        var effectiveClaimCustomerId = customerId ?? serial.CustomerId;
        if (effectiveClaimCustomerId.HasValue)
        {
            var claimCustomerName = effectiveClaimCustomerId == serial.CustomerId
                ? serialCustomer?.Name
                : (await _customerRepository.FindAsync(effectiveClaimCustomerId.Value))?.Name;

            var serialWarehouseName = await ResolveWarehouseNameAsync(serial);

            warning = WarrantyClaim.GetSerialNoOwnershipWarning(
                serial.SerialNumber,
                effectiveClaimCustomerId.Value,
                claimCustomerName,
                serial.CustomerId,
                serialCustomer?.Name,
                serial.WarehouseId,
                serialWarehouseName);
        }

        var referenceDate = (complaintDate ?? DateTime.UtcNow).Date;

        return new WarrantyClaimSerialDefaultsDto
        {
            SerialNoId = serial.Id,
            SerialNumber = serial.SerialNumber,
            ItemId = serial.ItemId,
            ItemName = item?.ItemName,
            CustomerId = serial.CustomerId,
            CustomerName = serialCustomer?.Name,
            WarrantyExpiryDate = serial.WarrantyExpiryDate,
            AmcExpiryDate = serial.AmcExpiryDate,
            WarrantyAmcStatus = WarrantyClaim.ComputeWarrantyAmcStatus(
                serial.WarrantyExpiryDate, serial.AmcExpiryDate, referenceDate),
            SerialNoOwnershipWarning = warning
        };
    }

    private async Task ValidateSalesInvoiceCompanyAsync(Guid? salesInvoiceId, Guid companyId)
    {
        if (!salesInvoiceId.HasValue) return;
        var siRepo = LazyServiceProvider?.LazyGetService<IRepository<SalesInvoice, Guid>>();
        if (siRepo == null) return;

        var si = await siRepo.FindAsync(salesInvoiceId.Value);
        if (si != null && si.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("salesInvoiceCompany", si.CompanyId)
                .WithData("claimCompany", companyId);
        }
    }

    private async Task<(SerialNo? Serial, string? Warning)> ValidateAndInspectSerialNoAsync(
        Guid? serialNoId,
        Guid companyId,
        Guid itemId,
        Guid claimCustomerId,
        string? claimCustomerName,
        bool validateStrict)
    {
        if (!serialNoId.HasValue) return (null, null);

        var serialRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
        if (serialRepo == null) return (null, null);

        var serial = await serialRepo.FindAsync(serialNoId.Value);
        if (serial == null) return (null, null);

        if (validateStrict && serial.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("serialNoCompany", serial.CompanyId)
                .WithData("claimCompany", companyId);
        }

        if (validateStrict && serial.ItemId != itemId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Serial No {serial.SerialNumber} does not belong to the selected Item.");
        }

        string? serialCustomerName = null;
        if (serial.CustomerId.HasValue && serial.CustomerId.Value != claimCustomerId)
        {
            var sc = await _customerRepository.FindAsync(serial.CustomerId.Value);
            serialCustomerName = sc?.Name;
        }

        var serialWarehouseName = await ResolveWarehouseNameAsync(serial);

        var warning = WarrantyClaim.GetSerialNoOwnershipWarning(
            serial.SerialNumber,
            claimCustomerId,
            claimCustomerName,
            serial.CustomerId,
            serialCustomerName,
            serial.WarehouseId,
            serialWarehouseName);

        return (serial, warning);
    }

    private async Task<string?> ResolveWarehouseNameAsync(SerialNo serial)
    {
        if (serial.CustomerId.HasValue || !serial.WarehouseId.HasValue) return null;
        var whRepo = LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
        if (whRepo == null) return null;
        var wh = await whRepo.FindAsync(serial.WarehouseId.Value);
        return wh?.Name;
    }

    private async Task<WarrantyClaimDto> BuildSingleDtoAsync(
        WarrantyClaim entity,
        bool validateSerialItemMatch,
        string? precomputedWarning = null)
    {
        var customer = await _customerRepository.FindAsync(entity.CustomerId);
        var item = await _itemRepository.FindAsync(entity.ItemId);

        var lookups = new WarrantyClaimLookups();
        if (customer != null) lookups.CustomerNames[customer.Id] = customer.Name;
        if (item != null) lookups.ItemNames[item.Id] = item.ItemName;

        string? warning = precomputedWarning;
        if (entity.SerialNoId.HasValue)
        {
            var serialRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
            if (serialRepo != null)
            {
                var serial = await serialRepo.FindAsync(entity.SerialNoId.Value);
                if (serial != null)
                {
                    lookups.SerialNumbers[serial.Id] = serial.SerialNumber;
                    if (warning == null)
                    {
                        var (_, evaluatedWarning) = await ValidateAndInspectSerialNoAsync(
                            entity.SerialNoId, entity.CompanyId, entity.ItemId, entity.CustomerId, customer?.Name, validateSerialItemMatch);
                        warning = evaluatedWarning;
                    }
                }
            }
        }

        if (entity.SalesInvoiceId.HasValue)
        {
            var siRepo = LazyServiceProvider?.LazyGetService<IRepository<SalesInvoice, Guid>>();
            if (siRepo != null)
            {
                var si = await siRepo.FindAsync(entity.SalesInvoiceId.Value);
                if (si != null) lookups.SalesInvoiceNumbers[si.Id] = si.InvoiceNumber;
            }
        }

        var visits = (await _visitRepository.GetListAsync(v => v.WarrantyClaimId == entity.Id)) ?? new List<MaintenanceVisit>();
        lookups.LinkedVisitCounts[entity.Id] = visits.Count(v => v.CompletionStatus != MaintenanceVisitStatus.Cancelled);

        var dto = MapToDto(entity, lookups);
        dto.SerialNoOwnershipWarning = warning;
        return dto;
    }

    private async Task<WarrantyClaimLookups> BuildLookupsAsync(List<WarrantyClaim> items)
    {
        var lookups = new WarrantyClaimLookups();
        if (items.Count == 0) return lookups;

        var customerIds = items.Select(x => x.CustomerId).Distinct().ToList();
        var itemIds = items.Select(x => x.ItemId).Distinct().ToList();
        var serialIds = items.Where(x => x.SerialNoId.HasValue).Select(x => x.SerialNoId!.Value).Distinct().ToList();
        var invoiceIds = items.Where(x => x.SalesInvoiceId.HasValue).Select(x => x.SalesInvoiceId!.Value).Distinct().ToList();
        var claimIds = items.Select(x => x.Id).ToList();

        var customerQ = await _customerRepository.GetQueryableAsync();
        foreach (var c in customerQ.Where(c => customerIds.Contains(c.Id)).Select(c => new { c.Id, c.Name }).ToList())
            lookups.CustomerNames[c.Id] = c.Name;

        var itemQ = await _itemRepository.GetQueryableAsync();
        foreach (var i in itemQ.Where(i => itemIds.Contains(i.Id)).Select(i => new { i.Id, i.ItemName }).ToList())
            lookups.ItemNames[i.Id] = i.ItemName;

        if (serialIds.Count > 0)
        {
            var serialRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialNo, Guid>>();
            if (serialRepo != null)
            {
                var serialQ = await serialRepo.GetQueryableAsync();
                foreach (var s in serialQ.Where(s => serialIds.Contains(s.Id)).Select(s => new { s.Id, s.SerialNumber }).ToList())
                    lookups.SerialNumbers[s.Id] = s.SerialNumber;
            }
        }

        if (invoiceIds.Count > 0)
        {
            var siRepo = LazyServiceProvider?.LazyGetService<IRepository<SalesInvoice, Guid>>();
            if (siRepo != null)
            {
                var siQ = await siRepo.GetQueryableAsync();
                foreach (var si in siQ.Where(s => invoiceIds.Contains(s.Id)).Select(s => new { s.Id, s.InvoiceNumber }).ToList())
                    lookups.SalesInvoiceNumbers[si.Id] = si.InvoiceNumber;
            }
        }

        var visitQ = await _visitRepository.GetQueryableAsync();
        if (visitQ != null)
        {
            var visitCounts = visitQ
                .Where(v => v.WarrantyClaimId.HasValue
                    && claimIds.Contains(v.WarrantyClaimId.Value)
                    && v.CompletionStatus != MaintenanceVisitStatus.Cancelled)
                .GroupBy(v => v.WarrantyClaimId!.Value)
                .Select(g => new { ClaimId = g.Key, Count = g.Count() })
                .ToList();

            foreach (var vc in visitCounts)
                lookups.LinkedVisitCounts[vc.ClaimId] = vc.Count;
        }

        return lookups;
    }

    private async Task LogActivityAsync(
        WarrantyClaim entity,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            NewId(), "WarrantyClaim", entity.Id,
            action, entity.CompanyId,
            entity.ClaimNumber, fromStatus, toStatus, CurrentUser?.Id,
            description, CurrentTenant?.Id));
    }

    private Guid NewId() => LazyServiceProvider != null ? GuidGenerator.Create() : Guid.NewGuid();

    private static WarrantyClaimDto MapToDto(WarrantyClaim e, WarrantyClaimLookups lookups) => new()
    {
        Id = e.Id,
        CompanyId = e.CompanyId,
        ClaimNumber = e.ClaimNumber,
        CustomerId = e.CustomerId,
        CustomerName = lookups.CustomerNames.TryGetValue(e.CustomerId, out var cn) ? cn : null,
        ItemId = e.ItemId,
        ItemName = lookups.ItemNames.TryGetValue(e.ItemId, out var itn) ? itn : null,
        SerialNoId = e.SerialNoId,
        SerialNumber = e.SerialNoId.HasValue && lookups.SerialNumbers.TryGetValue(e.SerialNoId.Value, out var sn) ? sn : null,
        SalesInvoiceId = e.SalesInvoiceId,
        SalesInvoiceNumber = e.SalesInvoiceId.HasValue && lookups.SalesInvoiceNumbers.TryGetValue(e.SalesInvoiceId.Value, out var inv) ? inv : null,
        WarrantyExpiryDate = e.WarrantyExpiryDate,
        AmcExpiryDate = e.AmcExpiryDate,
        ComplaintDate = e.ComplaintDate,
        Complaint = e.Complaint,
        Resolution = e.Resolution,
        ResolutionDate = e.ResolutionDate,
        Status = (int)e.Status,
        IsUnderWarranty = e.IsUnderWarranty(e.ComplaintDate),
        WarrantyAmcStatus = e.GetWarrantyAmcStatus(e.ComplaintDate),
        LinkedMaintenanceVisitCount = lookups.LinkedVisitCounts.TryGetValue(e.Id, out var cnt) ? cnt : 0
    };

    private sealed class WarrantyClaimLookups
    {
        public Dictionary<Guid, string> CustomerNames { get; } = new();
        public Dictionary<Guid, string> ItemNames { get; } = new();
        public Dictionary<Guid, string> SerialNumbers { get; } = new();
        public Dictionary<Guid, string> SalesInvoiceNumbers { get; } = new();
        public Dictionary<Guid, int> LinkedVisitCounts { get; } = new();
    }
}
