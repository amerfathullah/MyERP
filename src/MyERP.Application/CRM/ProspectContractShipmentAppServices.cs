using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.CRM.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Permissions;
using MyERP.Sales.Entities;
using MyERP.Shared;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.CRM;

[Authorize(MyERPPermissions.Leads.Default)]
public class ProspectAppService : ApplicationService, IProspectAppService
{
    private readonly IRepository<Prospect, Guid> _repository;

    public ProspectAppService(IRepository<Prospect, Guid> repository)
    {
        _repository = repository;
    }

    public async Task<ProspectDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return MapToDto(entity);
    }

    public async Task<PagedResultDto<ProspectDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var queryable = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            queryable = queryable.Where(x => x.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
            queryable = queryable.Where(x => x.ProspectName.Contains(input.Filter)
                || (x.CompanyName != null && x.CompanyName.Contains(input.Filter)));

        var totalCount = queryable.Count();
        var items = queryable
            .OrderByDescending(x => x.CreationTime)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();
        return new PagedResultDto<ProspectDto>(totalCount, items.Select(MapToDto).ToList());
    }

    [Authorize(MyERPPermissions.Leads.Create)]
    public async Task<ProspectDto> CreateAsync(CreateProspectDto input)
    {
        var entity = new Prospect(GuidGenerator.Create(), input.CompanyId, input.ProspectName, CurrentTenant.Id);
        entity.CompanyName = input.CompanyName;
        entity.Industry = input.Industry;
        entity.Website = input.Website;
        entity.Territory = input.Territory;
        entity.CustomerGroup = input.CustomerGroup;
        entity.AnnualRevenue = input.AnnualRevenue;
        entity.NumberOfEmployees = input.NumberOfEmployees;
        entity.Notes = input.Notes;

        await _repository.InsertAsync(entity);
        await LogDocumentActivityAsync(entity, "Created", string.Empty, "Open", $"Created Prospect {entity.ProspectName}");
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Convert)]
    public async Task<ProspectDto> ConvertToCustomerAsync(Guid id, Guid customerId)
    {
        var entity = await _repository.GetAsync(id);
        entity.ConvertToCustomer(customerId);
        await _repository.UpdateAsync(entity);
        await LogDocumentActivityAsync(entity, "Converted", "Open", "Converted", $"Converted Prospect {entity.ProspectName} to Customer");
        return MapToDto(entity);
    }

    private async Task LogDocumentActivityAsync(Prospect entity, string action, string fromStatus, string toStatus, string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        var id = LazyServiceProvider?.LazyGetService<Volo.Abp.Guids.IGuidGenerator>()?.Create() ?? Guid.NewGuid();
        var userId = LazyServiceProvider?.LazyGetService<Volo.Abp.Users.ICurrentUser>()?.Id;
        var tenantId = LazyServiceProvider?.LazyGetService<Volo.Abp.MultiTenancy.ICurrentTenant>()?.Id;
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            id, "Prospect", entity.Id, action, entity.CompanyId,
            entity.ProspectName, fromStatus, toStatus, userId, description, tenantId));
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<ProspectDto> AddLeadAsync(Guid id, Guid leadId, string? leadName = null, string? email = null)
    {
        // Per ERPNext commit 02fcdc0337: check read permission on lead in add_lead_to_prospect
        await AuthorizationService.CheckAsync(MyERPPermissions.Leads.Default);

        var entity = (await _repository.WithDetailsAsync(x => x.Leads, x => x.Opportunities)).FirstOrDefault(x => x.Id == id)
            ?? await _repository.GetAsync(id);

        if (leadId != Guid.Empty)
        {
            // Per ERPNext PR #59907 / commit 688c26c951: refuse lead if already in this prospect
            if (entity.Leads.Any(l => l.LeadId == leadId))
            {
                throw new BusinessException(MyERPDomainErrorCodes.LeadAlreadyInProspect)
                    .WithData("leadId", leadId)
                    .WithData("leadName", leadName ?? leadId.ToString())
                    .WithData("prospectName", entity.ProspectName);
            }

            // Per ERPNext PR #59907 / commit b07b8053ad: refuse lead if already in another Prospect; hide other prospect name if cannot read
            var allProspects = await _repository.WithDetailsAsync(x => x.Leads);
            var otherProspect = allProspects.FirstOrDefault(p => p.Id != id && p.Leads.Any(l => l.LeadId == leadId));
            if (otherProspect != null)
            {
                var ex = new BusinessException(MyERPDomainErrorCodes.LeadAlreadyInAnotherProspect)
                    .WithData("leadId", leadId)
                    .WithData("leadName", leadName ?? leadId.ToString());

                var canReadProspect = false;
                try
                {
                    var principal = LazyServiceProvider.LazyGetService<Volo.Abp.Security.Claims.ICurrentPrincipalAccessor>()?.Principal
                        ?? new System.Security.Claims.ClaimsPrincipal();
                    var authResult = await AuthorizationService.AuthorizeAsync(
                        principal,
                        otherProspect,
                        MyERPPermissions.Leads.Default);
                    canReadProspect = authResult.Succeeded;
                }
                catch
                {
                }

                if (canReadProspect)
                {
                    ex.WithData("prospectName", otherProspect.ProspectName);
                }

                throw ex;
            }
        }

        LeadStatus? leadStatus = null;
        if (leadId != Guid.Empty)
        {
            var leadRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Lead, Guid>>();
            var lead = await leadRepo.FindAsync(leadId);
            if (lead != null)
            {
                leadName ??= lead.GetFullName();
                email ??= lead.Email;
                leadStatus = lead.Status;
            }
        }

        entity.AddLead(GuidGenerator.Create(), leadId, leadName, email, leadStatus);
        await _repository.UpdateAsync(entity);
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entity = await _repository.FindAsync(id);
        if (entity == null) return;
        if (entity.IsConverted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "Prospect")
                .WithData("detail", "Cannot delete a Prospect that has already been converted to a Customer.");
        }
        await _repository.DeleteAsync(entity);
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<ProspectDto> UpdateAsync(Guid id, CreateProspectDto input)
    {
        var entity = await _repository.GetAsync(id);
        entity.ProspectName = input.ProspectName;
        entity.CompanyName = input.CompanyName;
        entity.Industry = input.Industry;
        entity.Website = input.Website;
        entity.Territory = input.Territory;
        entity.CustomerGroup = input.CustomerGroup;
        entity.AnnualRevenue = input.AnnualRevenue;
        entity.NumberOfEmployees = input.NumberOfEmployees;
        entity.Notes = input.Notes;
        await _repository.UpdateAsync(entity);
        return MapToDto(entity);
    }

    private static ProspectDto MapToDto(Prospect e) => new()
    {
        Id = e.Id,
        CompanyId = e.CompanyId,
        ProspectName = e.ProspectName,
        CompanyName = e.CompanyName,
        Industry = e.Industry,
        Website = e.Website,
        Territory = e.Territory,
        AnnualRevenue = e.AnnualRevenue,
        NumberOfEmployees = e.NumberOfEmployees,
        IsConverted = e.IsConverted,
        ConvertedCustomerId = e.ConvertedCustomerId,
        LeadCount = e.Leads.Count,
        OpportunityCount = e.Opportunities.Count,
        Notes = e.Notes,
        Leads = e.Leads.Select(l => new ProspectLeadDto
        {
            Id = l.Id,
            ProspectId = l.ProspectId,
            LeadId = l.LeadId,
            LeadName = l.LeadName,
            Email = l.Email,
            Status = l.Status,
        }).ToList()
    };
}

[Authorize(MyERPPermissions.Leads.Default)]
public class ContractAppService : ApplicationService, IContractAppService
{
    private readonly IRepository<Contract, Guid> _repository;
    private readonly IRepository<ContractTemplate, Guid> _templateRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public ContractAppService(IRepository<Contract, Guid> repository,
        IRepository<ContractTemplate, Guid> templateRepository,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _templateRepository = templateRepository;
        _numberGenerator = numberGenerator;
    }

    public async Task<ContractDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return MapToDto(entity);
    }

    public async Task<PagedResultDto<ContractDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var queryable = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            queryable = queryable.Where(x => x.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
            queryable = queryable.Where(x => x.ContractNumber.Contains(input.Filter)
                || (x.ContractName != null && x.ContractName.Contains(input.Filter)));
        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<ContractStatus>(input.Status, true, out var contractStatus))
            queryable = queryable.Where(x => x.Status == contractStatus);
        if (input.FromDate.HasValue)
            queryable = queryable.Where(x => x.StartDate >= input.FromDate.Value.Date);
        if (input.ToDate.HasValue)
            queryable = queryable.Where(x => x.StartDate < input.ToDate.Value.Date.AddDays(1));

        var totalCount = queryable.Count();
        var items = queryable
            .OrderByDescending(x => x.StartDate)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();
        return new PagedResultDto<ContractDto>(totalCount, items.Select(MapToDto).ToList());
    }

    [Authorize(MyERPPermissions.Leads.Create)]
    public async Task<ContractDto> CreateAsync(CreateContractDto input)
    {
        var number = await _numberGenerator.GenerateAsync("Contract", input.CompanyId);
        var entity = new Contract(GuidGenerator.Create(), input.CompanyId, number,
            input.PartyType, input.PartyId, input.StartDate, CurrentTenant.Id);
        entity.ContractName = input.ContractName;
        entity.EndDate = input.EndDate;
        entity.ValidateDates();
        entity.ContractTerms = input.ContractTerms;
        entity.RequiresFulfilment = input.RequiresFulfilment;

        if (input.ContractTemplateId.HasValue)
        {
            var template = await _templateRepository.GetAsync(input.ContractTemplateId.Value);
            entity.ContractTemplateId = template.Id;
            // Per ERPNext commits 0da5e761b1 & 120142341c: apply template defaults only when ContractTerms is blank;
            // filled terms indicate the form already applied the template (preserving unchecked RequiresFulfilment).
            if (string.IsNullOrWhiteSpace(entity.ContractTerms))
            {
                if (!entity.RequiresFulfilment && !entity.FulfilmentChecklist.Any())
                    entity.RequiresFulfilment = template.RequiresFulfilment;

                if (entity.RequiresFulfilment && !entity.FulfilmentChecklist.Any())
                {
                    foreach (var term in template.FulfilmentTerms)
                        entity.AddFulfilmentChecklistItem(
                            new ContractFulfilmentChecklistItem(GuidGenerator.Create(), entity.Id, term.TermText));
                }

                if (!string.IsNullOrWhiteSpace(template.ContractTerms))
                    entity.ContractTerms = template.ContractTerms;
            }
        }

        entity.ContractValue = input.ContractValue;
        entity.CurrencyCode = input.CurrencyCode;
        entity.IsAutoRenewal = input.IsAutoRenewal;
        entity.RenewalReminderDays = input.RenewalReminderDays;
        entity.FulfilmentDeadline = input.FulfilmentDeadline;
        entity.Notes = input.Notes;
        entity.RecalculateFulfilmentStatus(MalaysiaTime.Now);

        await _repository.InsertAsync(entity);
        await LogDocumentActivityAsync(entity, "Created", string.Empty, entity.Status.ToString(), $"Created Contract {entity.ContractNumber}");
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<ContractDto> AddFulfilmentItemAsync(Guid id, string requirement)
    {
        var entity = await _repository.GetAsync(id);
        entity.AddFulfilmentChecklistItem(
            new ContractFulfilmentChecklistItem(GuidGenerator.Create(), entity.Id, requirement));
        await _repository.UpdateAsync(entity);
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<ContractDto> SetFulfilmentItemStatusAsync(Guid id, Guid itemId, bool fulfilled, string? notes = null)
    {
        var entity = await _repository.GetAsync(id);
        entity.SetFulfilmentItemStatus(itemId, fulfilled, notes);
        await _repository.UpdateAsync(entity);
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<ContractDto> RemoveFulfilmentItemAsync(Guid id, Guid itemId)
    {
        var entity = await _repository.GetAsync(id);
        entity.RemoveFulfilmentChecklistItem(itemId);
        await _repository.UpdateAsync(entity);
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<ContractDto> SignAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var fromStatus = entity.Status.ToString();
        entity.Sign(MalaysiaTime.Now);
        await _repository.UpdateAsync(entity);
        await LogDocumentActivityAsync(entity, "Signed", fromStatus, entity.Status.ToString(), $"Signed Contract {entity.ContractNumber}");
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<ContractDto> RenewAsync(Guid id, DateTime newEndDate)
    {
        var entity = await _repository.GetAsync(id);
        var fromStatus = entity.Status.ToString();
        entity.Renew(newEndDate);
        await _repository.UpdateAsync(entity);
        await LogDocumentActivityAsync(entity, "Renewed", fromStatus, entity.Status.ToString(), $"Renewed Contract {entity.ContractNumber} until {newEndDate:yyyy-MM-dd}");
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<ContractDto> CancelAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var fromStatus = entity.Status.ToString();
        entity.Cancel();
        await _repository.UpdateAsync(entity);
        await LogDocumentActivityAsync(entity, "Cancelled", fromStatus, entity.Status.ToString(), $"Cancelled Contract {entity.ContractNumber}");
        return MapToDto(entity);
    }

    private async Task LogDocumentActivityAsync(Contract entity, string action, string fromStatus, string toStatus, string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        var id = LazyServiceProvider?.LazyGetService<Volo.Abp.Guids.IGuidGenerator>()?.Create() ?? Guid.NewGuid();
        var userId = LazyServiceProvider?.LazyGetService<Volo.Abp.Users.ICurrentUser>()?.Id;
        var tenantId = LazyServiceProvider?.LazyGetService<Volo.Abp.MultiTenancy.ICurrentTenant>()?.Id;
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            id, "Contract", entity.Id, action, entity.CompanyId,
            entity.ContractNumber, fromStatus, toStatus, userId, description, tenantId));
    }

    [Authorize(MyERPPermissions.Leads.Edit)]
    public async Task<ContractDto> UpdateAsync(Guid id, CreateContractDto input)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.Status != ContractStatus.Unsigned)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "Contract")
                .WithData("status", entity.Status.ToString());
        entity.ContractName = input.ContractName;
        entity.EndDate = input.EndDate;
        entity.ValidateDates();
        entity.ContractTerms = input.ContractTerms;
        entity.ContractValue = input.ContractValue;
        entity.CurrencyCode = input.CurrencyCode;
        entity.RequiresFulfilment = input.RequiresFulfilment;
        entity.ContractTemplateId = input.ContractTemplateId;
        if (input.ContractTemplateId.HasValue && string.IsNullOrWhiteSpace(entity.ContractTerms))
        {
            var template = await _templateRepository.GetAsync(input.ContractTemplateId.Value);
            if (!entity.RequiresFulfilment && !entity.FulfilmentChecklist.Any())
                entity.RequiresFulfilment = template.RequiresFulfilment;

            if (entity.RequiresFulfilment && !entity.FulfilmentChecklist.Any())
            {
                foreach (var term in template.FulfilmentTerms)
                    entity.AddFulfilmentChecklistItem(
                        new ContractFulfilmentChecklistItem(GuidGenerator.Create(), entity.Id, term.TermText));
            }

            if (!string.IsNullOrWhiteSpace(template.ContractTerms))
                entity.ContractTerms = template.ContractTerms;
        }
        entity.IsAutoRenewal = input.IsAutoRenewal;
        entity.FulfilmentDeadline = input.FulfilmentDeadline;
        entity.Notes = input.Notes;
        entity.RecalculateFulfilmentStatus(MalaysiaTime.Now);
        await _repository.UpdateAsync(entity);
        return MapToDto(entity);
    }

    private static ContractDto MapToDto(Contract e) => new()
    {
        Id = e.Id,
        CompanyId = e.CompanyId,
        ContractNumber = e.ContractNumber,
        ContractName = e.ContractName,
        PartyType = e.PartyType,
        PartyId = e.PartyId,
        PartyName = e.PartyName,
        StartDate = e.StartDate,
        EndDate = e.EndDate,
        SigningDate = e.SigningDate,
        Status = e.Status,
        ContractValue = e.ContractValue,
        CurrencyCode = e.CurrencyCode,
        RequiresFulfilment = e.RequiresFulfilment,
        IsAutoRenewal = e.IsAutoRenewal,
        Notes = e.Notes,
        ContractTemplateId = e.ContractTemplateId,
        ContractTerms = e.ContractTerms,
        FulfilmentDeadline = e.FulfilmentDeadline,
        FulfilmentStatus = e.FulfilmentStatus,
        FulfilmentChecklist = e.FulfilmentChecklist.Select(i => new ContractFulfilmentChecklistItemDto
        {
            Id = i.Id,
            Requirement = i.Requirement,
            Fulfilled = i.Fulfilled,
            Notes = i.Notes,
        }).ToList(),
    };
}

[Authorize(MyERPPermissions.SalesOrders.Default)]
public class ShipmentAppService : ApplicationService, IShipmentAppService
{
    private readonly IRepository<Shipment, Guid> _repository;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public ShipmentAppService(IRepository<Shipment, Guid> repository,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _numberGenerator = numberGenerator;
    }

    public async Task<ShipmentDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        return MapToDto(entity);
    }

    public async Task<PagedResultDto<ShipmentDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var queryable = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            queryable = queryable.Where(x => x.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
            queryable = queryable.Where(x => x.ShipmentNumber.Contains(input.Filter) ||
                                            (x.Carrier != null && x.Carrier.Contains(input.Filter)) ||
                                            (x.TrackingNumber != null && x.TrackingNumber.Contains(input.Filter)));
        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<ShipmentStatus>(input.Status, true, out var shipmentStatus))
            queryable = queryable.Where(x => x.Status == shipmentStatus);
        if (input.FromDate.HasValue)
            queryable = queryable.Where(x => x.CreationTime >= input.FromDate.Value.Date);
        if (input.ToDate.HasValue)
            queryable = queryable.Where(x => x.CreationTime < input.ToDate.Value.Date.AddDays(1));

        var totalCount = queryable.Count();
        var items = queryable
            .OrderByDescending(x => x.CreationTime)
            .Skip(input.SkipCount)
            .Take(input.MaxResultCount)
            .ToList();
        return new PagedResultDto<ShipmentDto>(totalCount, items.Select(MapToDto).ToList());
    }

    [Authorize(MyERPPermissions.SalesOrders.Create)]
    public async Task<ShipmentDto> CreateAsync(CreateShipmentDto input)
    {
        var number = await _numberGenerator.GenerateAsync("SHIP", input.CompanyId);
        var entity = new Shipment(GuidGenerator.Create(), input.CompanyId, number, CurrentTenant.Id);
        entity.PickupFromType = input.PickupFromType;
        entity.PickupFromId = input.PickupFromId;
        entity.PickupAddressId = input.PickupAddressId;
        entity.DeliveryToType = input.DeliveryToType;
        entity.DeliveryToId = input.DeliveryToId;
        entity.DeliveryAddressId = input.DeliveryAddressId;
        entity.PickupDate = input.PickupDate;
        entity.Carrier = input.Carrier;
        entity.CarrierService = input.CarrierService;
        entity.TotalNetWeight = input.TotalNetWeight;
        entity.TotalGrossWeight = input.TotalGrossWeight;
        entity.WeightUom = input.WeightUom;
        entity.ValueOfGoods = input.ValueOfGoods;
        entity.CurrencyCode = input.CurrencyCode;
        entity.Notes = input.Notes;

        entity.PickupFromName = await ResolvePartyNameAsync(input.PickupFromType, input.PickupFromId, input.CompanyId);
        entity.DeliveryToName = await ResolvePartyNameAsync(input.DeliveryToType, input.DeliveryToId, input.CompanyId);

        // Per ERPNext PR #70265: populate Company pickup/delivery contact from CurrentUser / Company
        // without requiring Identity.Users read permission.
        if (string.Equals(input.PickupFromType, "Company", StringComparison.OrdinalIgnoreCase))
        {
            var contact = await ResolveCompanyContactAsync(input.PickupFromId ?? input.CompanyId);
            entity.PickupContactName = contact.FullName;
            entity.PickupContactPhone = contact.Phone;
        }
        if (string.Equals(input.DeliveryToType, "Company", StringComparison.OrdinalIgnoreCase))
        {
            var contact = await ResolveCompanyContactAsync(input.DeliveryToId ?? input.CompanyId);
            entity.DeliveryContactName = contact.FullName;
            entity.DeliveryContactPhone = contact.Phone;
        }

        var dnRepo = LazyServiceProvider?.LazyGetService<IRepository<DeliveryNote, Guid>>();
        foreach (var dnId in (input.DeliveryNoteIds ?? []).Distinct())
        {
            var dn = dnRepo != null ? await dnRepo.FindAsync(dnId) : null;
            var baseGrandTotal = dn != null ? dn.GrandTotal * (dn.ExchangeRate > 0 ? dn.ExchangeRate : 1m) : (decimal?)null;
            entity.AddDeliveryNote(GuidGenerator.Create(), dnId, dn?.DeliveryNumber, baseGrandTotal);
        }

        await _repository.InsertAsync(entity);
        await LogDocumentActivityAsync(entity, "Created", string.Empty, entity.Status.ToString(), $"Created Shipment {entity.ShipmentNumber}");
        return MapToDto(entity);
    }

    private async Task<string?> ResolvePartyNameAsync(string? partyType, Guid? partyId, Guid fallbackCompanyId)
    {
        if (string.IsNullOrWhiteSpace(partyType))
        {
            return null;
        }

        if (string.Equals(partyType, "Company", StringComparison.OrdinalIgnoreCase))
        {
            var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
            if (companyRepo == null) return null;
            var company = await companyRepo.FindAsync(partyId ?? fallbackCompanyId);
            return company?.Name;
        }

        if (!partyId.HasValue || partyId.Value == Guid.Empty)
        {
            return null;
        }

        if (string.Equals(partyType, "Customer", StringComparison.OrdinalIgnoreCase))
        {
            var customerRepo = LazyServiceProvider?.LazyGetService<IRepository<Customer, Guid>>();
            return customerRepo != null ? (await customerRepo.FindAsync(partyId.Value))?.Name : null;
        }

        if (string.Equals(partyType, "Supplier", StringComparison.OrdinalIgnoreCase))
        {
            var supplierRepo = LazyServiceProvider?.LazyGetService<IRepository<Purchasing.Entities.Supplier, Guid>>();
            return supplierRepo != null ? (await supplierRepo.FindAsync(partyId.Value))?.Name : null;
        }

        return null;
    }

    /// <summary>
    /// Resolves company contact details for a Shipment without requiring User read permissions
    /// per ERPNext PR #70265 (<c>shipment.py: get_company_contact</c>).
    /// </summary>
    private async Task<(string? FullName, string? Email, string? Phone)> ResolveCompanyContactAsync(Guid companyId)
    {
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.Company, Guid>>();
        var company = companyRepo != null ? await companyRepo.FindAsync(companyId) : null;

        return BuildCompanyContact(
            currentUserName: CurrentUser?.Name,
            currentUserSurName: CurrentUser?.SurName,
            currentUserUserName: CurrentUser?.UserName,
            currentUserEmail: CurrentUser?.Email,
            currentUserPhone: CurrentUser?.PhoneNumber,
            companyContactFallback: company?.DefaultSalesContact ?? company?.Name,
            companyEmailFallback: company?.Email,
            companyPhoneFallback: company?.Phone);
    }

    public static (string? FullName, string? Email, string? Phone) BuildCompanyContact(
        string? currentUserName,
        string? currentUserSurName,
        string? currentUserUserName,
        string? currentUserEmail,
        string? currentUserPhone,
        string? companyContactFallback = null,
        string? companyEmailFallback = null,
        string? companyPhoneFallback = null)
    {
        var fullName = string.Join(" ",
            new[] { currentUserName?.Trim(), currentUserSurName?.Trim() }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(fullName))
        {
            fullName = !string.IsNullOrWhiteSpace(companyContactFallback)
                ? companyContactFallback.Trim()
                : currentUserUserName?.Trim();
        }

        var email = !string.IsNullOrWhiteSpace(currentUserEmail)
            ? currentUserEmail.Trim()
            : companyEmailFallback?.Trim();
        var phone = !string.IsNullOrWhiteSpace(currentUserPhone)
            ? currentUserPhone.Trim()
            : companyPhoneFallback?.Trim();

        return (
            string.IsNullOrWhiteSpace(fullName) ? null : fullName,
            string.IsNullOrWhiteSpace(email) ? null : email,
            string.IsNullOrWhiteSpace(phone) ? null : phone);
    }

    [Authorize(MyERPPermissions.SalesOrders.Submit)]
    public async Task<ShipmentDto> SubmitAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var fromStatus = entity.Status.ToString();
        entity.Submit();
        await _repository.UpdateAsync(entity);
        await LogDocumentActivityAsync(entity, "Submitted", fromStatus, entity.Status.ToString(), $"Submitted Shipment {entity.ShipmentNumber}");
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<ShipmentDto> MarkInTransitAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var fromStatus = entity.Status.ToString();
        entity.MarkInTransit();
        await _repository.UpdateAsync(entity);
        await LogDocumentActivityAsync(entity, "InTransit", fromStatus, entity.Status.ToString(), $"Marked Shipment {entity.ShipmentNumber} in transit");
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.SalesOrders.Edit)]
    public async Task<ShipmentDto> MarkDeliveredAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var fromStatus = entity.Status.ToString();
        entity.MarkDelivered(DateTime.UtcNow);
        await _repository.UpdateAsync(entity);
        await LogDocumentActivityAsync(entity, "Delivered", fromStatus, entity.Status.ToString(), $"Marked Shipment {entity.ShipmentNumber} delivered");
        return MapToDto(entity);
    }

    [Authorize(MyERPPermissions.SalesOrders.Cancel)]
    public async Task<ShipmentDto> CancelAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        var fromStatus = entity.Status.ToString();
        entity.Cancel();
        await _repository.UpdateAsync(entity);
        await LogDocumentActivityAsync(entity, "Cancelled", fromStatus, entity.Status.ToString(), $"Cancelled Shipment {entity.ShipmentNumber}");
        return MapToDto(entity);
    }

    private async Task LogDocumentActivityAsync(Shipment entity, string action, string fromStatus, string toStatus, string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        var id = LazyServiceProvider?.LazyGetService<Volo.Abp.Guids.IGuidGenerator>()?.Create() ?? Guid.NewGuid();
        var userId = LazyServiceProvider?.LazyGetService<Volo.Abp.Users.ICurrentUser>()?.Id;
        var tenantId = LazyServiceProvider?.LazyGetService<Volo.Abp.MultiTenancy.ICurrentTenant>()?.Id;
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            id, "Shipment", entity.Id, action, entity.CompanyId,
            entity.ShipmentNumber, fromStatus, toStatus, userId, description, tenantId));
    }

    [Authorize(MyERPPermissions.SalesOrders.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.Status != ShipmentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "Shipment")
                .WithData("status", entity.Status.ToString());
        await _repository.DeleteAsync(entity);
    }

    private static ShipmentDto MapToDto(Shipment e) => new()
    {
        Id = e.Id,
        CompanyId = e.CompanyId,
        ShipmentNumber = e.ShipmentNumber,
        PickupFromName = e.PickupFromName,
        DeliveryToName = e.DeliveryToName,
        PickupDate = e.PickupDate,
        DeliveryDate = e.DeliveryDate,
        Carrier = e.Carrier,
        TrackingNumber = e.TrackingNumber,
        TrackingUrl = e.TrackingUrl,
        Status = e.Status,
        DeliveryNoteCount = e.DeliveryNotes.Count,
        TotalNetWeight = e.TotalNetWeight,
        ValueOfGoods = e.ValueOfGoods,
        CurrencyCode = e.CurrencyCode,
        Notes = e.Notes
    };
}
