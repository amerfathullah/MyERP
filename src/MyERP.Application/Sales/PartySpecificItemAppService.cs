using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Sales;

/// <summary>
/// CRUD for item-visibility restrictions per Customer/Customer Group/Supplier/Supplier Group.
/// Enforcement lives in ItemAppService.GetListAsync via PartySpecificItemFilterService.
/// Maps to ERPNext selling/doctype/party_specific_item.
/// </summary>
[Authorize(MyERPPermissions.PartySpecificItems.Default)]
public class PartySpecificItemAppService :
    CrudAppService<
        PartySpecificItem,
        PartySpecificItemDto,
        Guid,
        GetPartySpecificItemListDto,
        CreateUpdatePartySpecificItemDto>,
    IPartySpecificItemAppService
{
    private readonly IRepository<Customer, Guid> _customerRepository;
    private readonly IRepository<CustomerGroup, Guid> _customerGroupRepository;
    private readonly IRepository<Supplier, Guid> _supplierRepository;
    private readonly IRepository<SupplierGroup, Guid> _supplierGroupRepository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<ItemGroup, Guid> _itemGroupRepository;
    private readonly IRepository<Brand, Guid> _brandRepository;

    public PartySpecificItemAppService(
        IRepository<PartySpecificItem, Guid> repository,
        IRepository<Customer, Guid> customerRepository,
        IRepository<CustomerGroup, Guid> customerGroupRepository,
        IRepository<Supplier, Guid> supplierRepository,
        IRepository<SupplierGroup, Guid> supplierGroupRepository,
        IRepository<Item, Guid> itemRepository,
        IRepository<ItemGroup, Guid> itemGroupRepository,
        IRepository<Brand, Guid> brandRepository)
        : base(repository)
    {
        _customerRepository = customerRepository;
        _customerGroupRepository = customerGroupRepository;
        _supplierRepository = supplierRepository;
        _supplierGroupRepository = supplierGroupRepository;
        _itemRepository = itemRepository;
        _itemGroupRepository = itemGroupRepository;
        _brandRepository = brandRepository;

        GetPolicyName = MyERPPermissions.PartySpecificItems.Default;
        GetListPolicyName = MyERPPermissions.PartySpecificItems.Default;
        CreatePolicyName = MyERPPermissions.PartySpecificItems.Create;
        UpdatePolicyName = MyERPPermissions.PartySpecificItems.Edit;
        DeletePolicyName = MyERPPermissions.PartySpecificItems.Delete;
    }

    public override async Task<PagedResultDto<PartySpecificItemDto>> GetListAsync(GetPartySpecificItemListDto input)
    {
        var queryable = await Repository.GetQueryableAsync();

        if (input.PartyType.HasValue)
        {
            queryable = queryable.Where(r => r.PartyType == input.PartyType.Value);
        }
        if (input.PartyId.HasValue)
        {
            queryable = queryable.Where(r => r.PartyId == input.PartyId.Value);
        }

        var totalCount = queryable.Count();
        var entities = queryable
            .OrderBy(r => r.PartyType).ThenBy(r => r.RestrictBasedOn)
            .Skip(input.SkipCount).Take(input.MaxResultCount)
            .ToList();

        var dtos = await MapToGetListOutputDtosAsync(entities);
        return new PagedResultDto<PartySpecificItemDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.PartySpecificItems.Create)]
    public override async Task<PartySpecificItemDto> CreateAsync(CreateUpdatePartySpecificItemDto input)
    {
        ValidateRequiredReferences(input);

        var existing = await Repository.FindAsync(r =>
            r.PartyType == input.PartyType &&
            r.PartyId == input.PartyId &&
            r.RestrictBasedOn == input.RestrictBasedOn &&
            r.BasedOnValueId == input.BasedOnValueId);

        if (existing != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "This item filter has already been applied for the party.");
        }

        if (input.RestrictBasedOn == PartySpecificItemRestrictBasedOn.Item)
        {
            var itemValidation = LazyServiceProvider?.LazyGetService<Inventory.DomainServices.ItemTransactionValidationService>();
            if (itemValidation != null)
            {
                await itemValidation.ValidateItemAsync(input.BasedOnValueId);
            }
        }

        var entity = new PartySpecificItem(
            GuidGenerator.Create(),
            input.PartyType, input.PartyId,
            input.RestrictBasedOn, input.BasedOnValueId,
            CurrentTenant.Id);

        await Repository.InsertAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new DocumentActivityLog(
                GuidGenerator.Create(), "PartySpecificItem", entity.Id,
                "Created", Guid.Empty,
                entity.PartyId.ToString()[..8], "Draft", "Active", CurrentUser.Id,
                $"Party-specific item rule created for {entity.PartyType} {entity.PartyId.ToString()[..8]} restricting {entity.RestrictBasedOn}", CurrentTenant.Id));
        }

        return await MapToDtoWithNamesAsync(entity);
    }

    [Authorize(MyERPPermissions.PartySpecificItems.Edit)]
    public override async Task<PartySpecificItemDto> UpdateAsync(Guid id, CreateUpdatePartySpecificItemDto input)
    {
        ValidateRequiredReferences(input);
        var entity = await Repository.GetAsync(id);

        var existing = await Repository.FindAsync(r =>
            r.Id != id &&
            r.PartyType == input.PartyType &&
            r.PartyId == input.PartyId &&
            r.RestrictBasedOn == input.RestrictBasedOn &&
            r.BasedOnValueId == input.BasedOnValueId);

        if (existing != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "This item filter has already been applied for the party.");
        }

        if (input.RestrictBasedOn == PartySpecificItemRestrictBasedOn.Item)
        {
            var itemValidation = LazyServiceProvider?.LazyGetService<Inventory.DomainServices.ItemTransactionValidationService>();
            if (itemValidation != null)
            {
                await itemValidation.ValidateItemAsync(input.BasedOnValueId);
            }
        }

        entity.PartyType = input.PartyType;
        entity.PartyId = input.PartyId;
        entity.RestrictBasedOn = input.RestrictBasedOn;
        entity.BasedOnValueId = input.BasedOnValueId;

        await Repository.UpdateAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new DocumentActivityLog(
                GuidGenerator.Create(), "PartySpecificItem", entity.Id,
                "Updated", Guid.Empty,
                entity.PartyId.ToString()[..8], "Active", "Active", CurrentUser.Id,
                $"Party-specific item rule updated for {entity.PartyType} {entity.PartyId.ToString()[..8]}", CurrentTenant.Id));
        }

        return await MapToDtoWithNamesAsync(entity);
    }

    private static void ValidateRequiredReferences(CreateUpdatePartySpecificItemDto input)
    {
        if (input.PartyId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", nameof(input.PartyId))
                .WithData("detail", "Party is required.");
        }

        if (input.BasedOnValueId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("field", nameof(input.BasedOnValueId))
                .WithData("detail", "Based-on value is required.");
        }
    }

    protected override Task<PartySpecificItemDto> MapToGetOutputDtoAsync(PartySpecificItem entity)
    {
        return MapToDtoWithNamesAsync(entity);
    }

    protected override async Task<List<PartySpecificItemDto>> MapToGetListOutputDtosAsync(List<PartySpecificItem> entities)
    {
        if (entities.Count == 0)
            return new List<PartySpecificItemDto>();

        var customerIds = entities.Where(e => e.PartyType == PartySpecificItemPartyType.Customer).Select(e => e.PartyId).Distinct().ToList();
        var customerGroupIds = entities.Where(e => e.PartyType == PartySpecificItemPartyType.CustomerGroup).Select(e => e.PartyId).Distinct().ToList();
        var supplierIds = entities.Where(e => e.PartyType == PartySpecificItemPartyType.Supplier).Select(e => e.PartyId).Distinct().ToList();
        var supplierGroupIds = entities.Where(e => e.PartyType == PartySpecificItemPartyType.SupplierGroup).Select(e => e.PartyId).Distinct().ToList();

        var itemIds = entities.Where(e => e.RestrictBasedOn == PartySpecificItemRestrictBasedOn.Item).Select(e => e.BasedOnValueId).Distinct().ToList();
        var itemGroupIds = entities.Where(e => e.RestrictBasedOn == PartySpecificItemRestrictBasedOn.ItemGroup).Select(e => e.BasedOnValueId).Distinct().ToList();
        var brandIds = entities.Where(e => e.RestrictBasedOn == PartySpecificItemRestrictBasedOn.Brand).Select(e => e.BasedOnValueId).Distinct().ToList();

        var customers = customerIds.Count > 0 ? (await _customerRepository.GetListAsync(c => customerIds.Contains(c.Id))).ToDictionary(c => c.Id, c => c.Name) : new Dictionary<Guid, string>();
        var customerGroups = customerGroupIds.Count > 0 ? (await _customerGroupRepository.GetListAsync(g => customerGroupIds.Contains(g.Id))).ToDictionary(g => g.Id, g => g.Name) : new Dictionary<Guid, string>();
        var suppliers = supplierIds.Count > 0 ? (await _supplierRepository.GetListAsync(s => supplierIds.Contains(s.Id))).ToDictionary(s => s.Id, s => s.Name) : new Dictionary<Guid, string>();
        var supplierGroups = supplierGroupIds.Count > 0 ? (await _supplierGroupRepository.GetListAsync(g => supplierGroupIds.Contains(g.Id))).ToDictionary(g => g.Id, g => g.Name) : new Dictionary<Guid, string>();

        var items = itemIds.Count > 0 ? (await _itemRepository.GetListAsync(i => itemIds.Contains(i.Id))).ToDictionary(i => i.Id, i => i.ItemName) : new Dictionary<Guid, string>();
        var itemGroups = itemGroupIds.Count > 0 ? (await _itemGroupRepository.GetListAsync(g => itemGroupIds.Contains(g.Id))).ToDictionary(g => g.Id, g => g.Name) : new Dictionary<Guid, string>();
        var brands = brandIds.Count > 0 ? (await _brandRepository.GetListAsync(b => brandIds.Contains(b.Id))).ToDictionary(b => b.Id, b => b.Name) : new Dictionary<Guid, string>();

        return entities.Select(entity =>
        {
            var dto = ObjectMapper.Map<PartySpecificItem, PartySpecificItemDto>(entity);
            dto.PartyName = entity.PartyType switch
            {
                PartySpecificItemPartyType.Customer => customers.GetValueOrDefault(entity.PartyId),
                PartySpecificItemPartyType.CustomerGroup => customerGroups.GetValueOrDefault(entity.PartyId),
                PartySpecificItemPartyType.Supplier => suppliers.GetValueOrDefault(entity.PartyId),
                PartySpecificItemPartyType.SupplierGroup => supplierGroups.GetValueOrDefault(entity.PartyId),
                _ => null,
            };
            dto.BasedOnValueName = entity.RestrictBasedOn switch
            {
                PartySpecificItemRestrictBasedOn.Item => items.GetValueOrDefault(entity.BasedOnValueId),
                PartySpecificItemRestrictBasedOn.ItemGroup => itemGroups.GetValueOrDefault(entity.BasedOnValueId),
                PartySpecificItemRestrictBasedOn.Brand => brands.GetValueOrDefault(entity.BasedOnValueId),
                _ => null,
            };
            return dto;
        }).ToList();
    }

    private async Task<PartySpecificItemDto> MapToDtoWithNamesAsync(PartySpecificItem entity)
    {
        return (await MapToGetListOutputDtosAsync(new List<PartySpecificItem> { entity })).Single();
    }
}
