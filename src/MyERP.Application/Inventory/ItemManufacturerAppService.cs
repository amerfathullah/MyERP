using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory;

[Authorize(MyERPPermissions.ItemManufacturers.Default)]
public class ItemManufacturerAppService :
    CrudAppService<
        ItemManufacturer,
        ItemManufacturerDto,
        Guid,
        PagedAndSortedResultRequestDto,
        CreateUpdateItemManufacturerDto>,
    IItemManufacturerAppService
{
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Manufacturer, Guid> _manufacturerRepository;

    public ItemManufacturerAppService(
        IRepository<ItemManufacturer, Guid> repository,
        IRepository<Item, Guid> itemRepository,
        IRepository<Manufacturer, Guid> manufacturerRepository)
        : base(repository)
    {
        _itemRepository = itemRepository;
        _manufacturerRepository = manufacturerRepository;

        GetPolicyName = MyERPPermissions.ItemManufacturers.Default;
        GetListPolicyName = MyERPPermissions.ItemManufacturers.Default;
        CreatePolicyName = MyERPPermissions.ItemManufacturers.Create;
        UpdatePolicyName = MyERPPermissions.ItemManufacturers.Edit;
        DeletePolicyName = MyERPPermissions.ItemManufacturers.Delete;
    }

    [Authorize(MyERPPermissions.ItemManufacturers.Create)]
    public override async Task<ItemManufacturerDto> CreateAsync(CreateUpdateItemManufacturerDto input)
    {
        var existing = await Repository.FindAsync(im =>
            im.CompanyId == input.CompanyId &&
            im.ItemId == input.ItemId &&
            im.ManufacturerId == input.ManufacturerId &&
            im.ManufacturerPartNo == input.ManufacturerPartNo.Trim());

        if (existing != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "An entry for this item, manufacturer, and part number already exists.");
        }

        var itemValidation = LazyServiceProvider?.LazyGetService<DomainServices.ItemTransactionValidationService>();
        if (itemValidation != null)
        {
            await itemValidation.ValidateItemAsync(input.ItemId);
        }

        var entity = new ItemManufacturer(
            GuidGenerator.Create(),
            input.CompanyId,
            input.ItemId,
            input.ManufacturerId,
            input.ManufacturerPartNo,
            input.IsDefault)
        {
            Description = input.Description,
        };

        if (input.IsDefault)
        {
            await ClearOtherDefaultsAsync(input.CompanyId, input.ItemId);
            await UpdateItemDefaultManufacturerAsync(entity.ItemId, entity.ManufacturerId, entity.ManufacturerPartNo);
        }

        await Repository.InsertAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ItemManufacturer", entity.Id,
                "Created", entity.CompanyId,
                entity.ManufacturerPartNo, "Draft", "Active", CurrentUser.Id,
                $"Item manufacturer part '{entity.ManufacturerPartNo}' created for item {entity.ItemId.ToString()[..8]}", CurrentTenant.Id));
        }

        return await MapToDtoWithNamesAsync(entity);
    }

    [Authorize(MyERPPermissions.ItemManufacturers.Edit)]
    public override async Task<ItemManufacturerDto> UpdateAsync(Guid id, CreateUpdateItemManufacturerDto input)
    {
        var entity = await Repository.GetAsync(id);
        var wasDefault = entity.IsDefault;
        var prevItemId = entity.ItemId;
        var prevManufacturerId = entity.ManufacturerId;
        var prevPartNo = entity.ManufacturerPartNo;

        var existing = await Repository.FindAsync(im =>
            im.Id != id &&
            im.CompanyId == input.CompanyId &&
            im.ItemId == input.ItemId &&
            im.ManufacturerId == input.ManufacturerId &&
            im.ManufacturerPartNo == input.ManufacturerPartNo.Trim());

        if (existing != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "An entry for this item, manufacturer, and part number already exists.");
        }

        var itemValidation = LazyServiceProvider?.LazyGetService<DomainServices.ItemTransactionValidationService>();
        if (itemValidation != null)
        {
            await itemValidation.ValidateItemAsync(input.ItemId);
        }

        entity.ItemId = input.ItemId;
        entity.ManufacturerId = input.ManufacturerId;
        entity.SetManufacturerPartNo(input.ManufacturerPartNo);
        entity.Description = input.Description;
        entity.IsDefault = input.IsDefault;

        // Per ERPNext item_manufacturer.py manage_default_item_manufacturer():
        // clear previous item's default when IsDefault was unchecked or identifying fields changed
        var defaultChanged = wasDefault != entity.IsDefault
            || prevItemId != entity.ItemId
            || prevManufacturerId != entity.ManufacturerId
            || !string.Equals(prevPartNo, entity.ManufacturerPartNo, StringComparison.Ordinal);

        if (wasDefault && defaultChanged)
        {
            await ClearItemDefaultIfMatchingAsync(prevItemId, prevManufacturerId, prevPartNo);
        }

        if (entity.IsDefault)
        {
            await ClearOtherDefaultsAsync(input.CompanyId, entity.ItemId, id);
            await UpdateItemDefaultManufacturerAsync(entity.ItemId, entity.ManufacturerId, entity.ManufacturerPartNo);
        }

        await Repository.UpdateAsync(entity, autoSave: true);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator.Create(), "ItemManufacturer", entity.Id,
                "Updated", entity.CompanyId,
                entity.ManufacturerPartNo, "Active", "Active", CurrentUser.Id,
                $"Item manufacturer part '{entity.ManufacturerPartNo}' updated for item {entity.ItemId.ToString()[..8]}", CurrentTenant.Id));
        }

        return await MapToDtoWithNamesAsync(entity);
    }

    /// <summary>
    /// Clears the parent Item's default manufacturer fields when deleting the default ItemManufacturer
    /// per ERPNext item_manufacturer.py on_trash().
    /// </summary>
    [Authorize(MyERPPermissions.ItemManufacturers.Delete)]
    public override async Task DeleteAsync(Guid id)
    {
        var entity = await Repository.FindAsync(id);
        if (entity == null) return;

        if (entity.IsDefault)
        {
            await ClearItemDefaultIfMatchingAsync(entity.ItemId, entity.ManufacturerId, entity.ManufacturerPartNo);
        }

        await Repository.DeleteAsync(entity, autoSave: true);
    }

    public async Task<List<ItemManufacturerDto>> GetListByItemAsync(Guid itemId)
    {
        var entities = await Repository.GetListAsync(im => im.ItemId == itemId);
        return await MapToGetListOutputDtosAsync(entities);
    }

    private async Task ClearOtherDefaultsAsync(Guid companyId, Guid itemId, Guid? currentId = null)
    {
        var defaults = await Repository.GetListAsync(im =>
            im.CompanyId == companyId &&
            im.ItemId == itemId &&
            im.IsDefault &&
            (!currentId.HasValue || im.Id != currentId.Value));

        foreach (var item in defaults)
        {
            item.IsDefault = false;
            await Repository.UpdateAsync(item, autoSave: true);
        }
    }

    private async Task UpdateItemDefaultManufacturerAsync(Guid itemId, Guid manufacturerId, string partNo)
    {
        var item = await _itemRepository.FindAsync(itemId);
        if (item != null)
        {
            item.DefaultManufacturerId = manufacturerId;
            item.DefaultManufacturerPartNo = partNo;
            await _itemRepository.UpdateAsync(item, autoSave: true);
        }
    }

    private async Task ClearItemDefaultIfMatchingAsync(Guid itemId, Guid manufacturerId, string partNo)
    {
        var item = await _itemRepository.FindAsync(itemId);
        if (item != null
            && item.DefaultManufacturerId == manufacturerId
            && string.Equals(item.DefaultManufacturerPartNo, partNo, StringComparison.Ordinal))
        {
            item.DefaultManufacturerId = null;
            item.DefaultManufacturerPartNo = null;
            await _itemRepository.UpdateAsync(item, autoSave: true);
        }
    }

    protected override Task<ItemManufacturerDto> MapToGetOutputDtoAsync(ItemManufacturer entity)
    {
        return MapToDtoWithNamesAsync(entity);
    }

    protected override async Task<List<ItemManufacturerDto>> MapToGetListOutputDtosAsync(List<ItemManufacturer> entities)
    {
        var itemIds = entities.Select(e => e.ItemId).Distinct().ToList();
        var mfrIds = entities.Select(e => e.ManufacturerId).Distinct().ToList();

        var items = itemIds.Count > 0
            ? (await _itemRepository.GetListAsync(i => itemIds.Contains(i.Id))).ToDictionary(i => i.Id)
            : new Dictionary<Guid, Item>();

        var manufacturers = mfrIds.Count > 0
            ? (await _manufacturerRepository.GetListAsync(m => mfrIds.Contains(m.Id))).ToDictionary(m => m.Id)
            : new Dictionary<Guid, Manufacturer>();

        return entities.Select(entity =>
        {
            var dto = ObjectMapper.Map<ItemManufacturer, ItemManufacturerDto>(entity);
            if (items.TryGetValue(entity.ItemId, out var item))
            {
                dto.ItemCode = item.ItemCode;
                dto.ItemName = item.ItemName;
            }
            if (manufacturers.TryGetValue(entity.ManufacturerId, out var mfr))
            {
                dto.ManufacturerShortName = mfr.ShortName;
            }
            return dto;
        }).ToList();
    }

    private async Task<ItemManufacturerDto> MapToDtoWithNamesAsync(ItemManufacturer entity)
    {
        var dto = ObjectMapper.Map<ItemManufacturer, ItemManufacturerDto>(entity);
        var item = await _itemRepository.FindAsync(entity.ItemId);
        if (item != null)
        {
            dto.ItemCode = item.ItemCode;
            dto.ItemName = item.ItemName;
        }

        var mfr = await _manufacturerRepository.FindAsync(entity.ManufacturerId);
        if (mfr != null)
        {
            dto.ManufacturerShortName = mfr.ShortName;
        }

        return dto;
    }
}
