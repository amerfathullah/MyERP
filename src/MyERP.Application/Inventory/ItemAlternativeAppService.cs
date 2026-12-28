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

[Authorize(MyERPPermissions.ItemAlternatives.Default)]
public class ItemAlternativeAppService :
    CrudAppService<
        ItemAlternative,
        ItemAlternativeDto,
        Guid,
        PagedAndSortedResultRequestDto,
        CreateUpdateItemAlternativeDto>,
    IItemAlternativeAppService
{
    private readonly IRepository<Item, Guid> _itemRepository;

    public ItemAlternativeAppService(
        IRepository<ItemAlternative, Guid> repository,
        IRepository<Item, Guid> itemRepository)
        : base(repository)
    {
        _itemRepository = itemRepository;

        GetPolicyName = MyERPPermissions.ItemAlternatives.Default;
        GetListPolicyName = MyERPPermissions.ItemAlternatives.Default;
        CreatePolicyName = MyERPPermissions.ItemAlternatives.Create;
        UpdatePolicyName = MyERPPermissions.ItemAlternatives.Edit;
        DeletePolicyName = MyERPPermissions.ItemAlternatives.Delete;
    }

    private async Task ValidateAlternativeItemAsync(Guid baseItemId, Guid altItemId, bool twoWay = false)
    {
        if (baseItemId == Guid.Empty || altItemId == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "Base item and alternative item are required.");
        }

        if (baseItemId == altItemId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("reason", "Alternative item must not be same as base item");
        }

        var itemValidation = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        if (itemValidation != null)
        {
            await itemValidation.ValidateItemsForTransactionAsync(new[] { baseItemId, altItemId });
        }

        var baseItem = await _itemRepository.GetAsync(baseItemId);
        if (!baseItem.AllowAlternativeItem)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ItemDoesNotAllowAlternatives)
                .WithData("itemCode", baseItem.ItemCode);
        }

        var altItem = await _itemRepository.GetAsync(altItemId);
        if (twoWay && !altItem.AllowAlternativeItem)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ItemDoesNotAllowAlternatives)
                .WithData("itemCode", altItem.ItemCode);
        }

        if (baseItem.MaintainStock != altItem.MaintainStock)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AlternativeItemStockMismatch)
                .WithData("itemCode", baseItem.ItemCode)
                .WithData("alternativeItemCode", altItem.ItemCode);
        }
    }

    [Authorize(MyERPPermissions.ItemAlternatives.Create)]
    public override async Task<ItemAlternativeDto> CreateAsync(CreateUpdateItemAlternativeDto input)
    {
        await ValidateAlternativeItemAsync(input.ItemId, input.AlternativeItemId, input.TwoWay);

        var existing = await Repository.FindAsync(ia =>
            ia.CompanyId == input.CompanyId &&
            ia.ItemId == input.ItemId &&
            ia.AlternativeItemId == input.AlternativeItemId);

        if (existing != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateItemAlternative);
        }

        var entity = new ItemAlternative(
            GuidGenerator.Create(),
            input.CompanyId,
            input.ItemId,
            input.AlternativeItemId,
            input.TwoWay);

        await Repository.InsertAsync(entity, autoSave: true);
        return await MapToDtoWithNamesAsync(entity);
    }

    [Authorize(MyERPPermissions.ItemAlternatives.Edit)]
    public override async Task<ItemAlternativeDto> UpdateAsync(Guid id, CreateUpdateItemAlternativeDto input)
    {
        await ValidateAlternativeItemAsync(input.ItemId, input.AlternativeItemId, input.TwoWay);

        var entity = await Repository.GetAsync(id);

        var existing = await Repository.FindAsync(ia =>
            ia.Id != id &&
            ia.CompanyId == input.CompanyId &&
            ia.ItemId == input.ItemId &&
            ia.AlternativeItemId == input.AlternativeItemId);

        if (existing != null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DuplicateItemAlternative);
        }

        entity.SetItems(input.ItemId, input.AlternativeItemId);
        entity.TwoWay = input.TwoWay;

        await Repository.UpdateAsync(entity, autoSave: true);
        return await MapToDtoWithNamesAsync(entity);
    }

    public async Task<List<ItemAlternativeDto>> GetAlternativesAsync(Guid itemId)
    {
        var direct = await Repository.GetListAsync(ia => ia.ItemId == itemId);
        var reverseTwoWay = await Repository.GetListAsync(ia => ia.AlternativeItemId == itemId && ia.TwoWay);

        var allEntities = direct.Concat(reverseTwoWay).DistinctBy(ia => ia.Id).ToList();
        return await MapToGetListOutputDtosAsync(allEntities);
    }

    protected override Task<ItemAlternativeDto> MapToGetOutputDtoAsync(ItemAlternative entity)
    {
        return MapToDtoWithNamesAsync(entity);
    }

    protected override async Task<List<ItemAlternativeDto>> MapToGetListOutputDtosAsync(List<ItemAlternative> entities)
    {
        var itemIds = entities
            .SelectMany(e => new[] { e.ItemId, e.AlternativeItemId })
            .Distinct()
            .ToList();

        var items = itemIds.Count > 0
            ? (await _itemRepository.GetListAsync(i => itemIds.Contains(i.Id))).ToDictionary(i => i.Id)
            : new Dictionary<Guid, Item>();

        return entities.Select(entity =>
        {
            var dto = ObjectMapper.Map<ItemAlternative, ItemAlternativeDto>(entity);
            if (items.TryGetValue(entity.ItemId, out var item))
            {
                dto.ItemCode = item.ItemCode;
                dto.ItemName = item.ItemName;
            }
            if (items.TryGetValue(entity.AlternativeItemId, out var altItem))
            {
                dto.AlternativeItemCode = altItem.ItemCode;
                dto.AlternativeItemName = altItem.ItemName;
            }
            return dto;
        }).ToList();
    }

    private async Task<ItemAlternativeDto> MapToDtoWithNamesAsync(ItemAlternative entity)
    {
        var dto = ObjectMapper.Map<ItemAlternative, ItemAlternativeDto>(entity);

        var item = await _itemRepository.FindAsync(entity.ItemId);
        if (item != null)
        {
            dto.ItemCode = item.ItemCode;
            dto.ItemName = item.ItemName;
        }

        var altItem = await _itemRepository.FindAsync(entity.AlternativeItemId);
        if (altItem != null)
        {
            dto.AlternativeItemCode = altItem.ItemCode;
            dto.AlternativeItemName = altItem.ItemName;
        }

        return dto;
    }
}
