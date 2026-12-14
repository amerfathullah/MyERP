using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Manufacturing;

[Authorize(MyERPPermissions.Manufacturing.Default)]
public class BomCreatorAppService : ApplicationService, IBomCreatorAppService
{
    private readonly IRepository<BomCreator, Guid> _repository;
    private readonly BomCreatorService _bomCreatorService;
    private readonly IDocumentNumberGenerator _numberGenerator;

    public BomCreatorAppService(
        IRepository<BomCreator, Guid> repository,
        BomCreatorService bomCreatorService,
        IDocumentNumberGenerator numberGenerator)
    {
        _repository = repository;
        _bomCreatorService = bomCreatorService;
        _numberGenerator = numberGenerator;
    }

    public async Task<PagedResultDto<BomCreatorDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(b => b.CompanyId == input.CompanyId.Value);

        var totalCount = query.Count();
        var items = query.OrderByDescending(b => b.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<BomCreatorDto>(totalCount, items.Select(ObjectMapper.Map<BomCreator, BomCreatorDto>).ToList());
    }

    public async Task<BomCreatorDto> GetAsync(Guid id)
    {
        var creator = (await _repository.WithDetailsAsync()).First(b => b.Id == id);
        return ObjectMapper.Map<BomCreator, BomCreatorDto>(creator);
    }

    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<BomCreatorDto> CreateAsync(CreateUpdateBomCreatorDto input)
    {
        var creator = new BomCreator(GuidGenerator.Create(), input.CompanyId, input.FinishedGoodItemId, input.Qty, CurrentTenant.Id);
        await ApplyInputAsync(creator, input, previousItems: null);
        await _repository.InsertAsync(creator);
        return ObjectMapper.Map<BomCreator, BomCreatorDto>(creator);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<BomCreatorDto> UpdateAsync(Guid id, CreateUpdateBomCreatorDto input)
    {
        var creator = (await _repository.WithDetailsAsync()).First(b => b.Id == id);
        if (creator.Status == BomCreatorStatus.Completed)
            throw new BusinessException(MyERPDomainErrorCodes.BomCreatorAlreadyProcessed);

        var previousItems = creator.Items.ToList();
        creator.FinishedGoodItemId = input.FinishedGoodItemId;
        creator.Qty = input.Qty;
        await ApplyInputAsync(creator, input, previousItems);
        await _repository.UpdateAsync(creator);
        return ObjectMapper.Map<BomCreator, BomCreatorDto>(creator);
    }

    [Authorize(MyERPPermissions.Manufacturing.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var creator = await _repository.GetAsync(id);
        if (creator.Status == BomCreatorStatus.Completed)
            throw new BusinessException(MyERPDomainErrorCodes.BomCreatorAlreadyProcessed);

        await _repository.DeleteAsync(id);
    }

    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<BomCreatorDto> CreateBomsAsync(Guid id)
    {
        var creator = (await _repository.WithDetailsAsync()).First(b => b.Id == id);
        await _bomCreatorService.CreateBomsAsync(creator, _ => _numberGenerator.GenerateAsync("BOM", creator.CompanyId));
        await _repository.UpdateAsync(creator);
        return ObjectMapper.Map<BomCreator, BomCreatorDto>(creator);
    }

    private async Task ApplyInputAsync(BomCreator creator, CreateUpdateBomCreatorDto input, List<BomCreatorItem>? previousItems)
    {
        if (input.DefaultWarehouseId.HasValue && input.DefaultWarehouseId.Value != Guid.Empty)
        {
            var whRepo = LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var warehouse = await whRepo.FindAsync(input.DefaultWarehouseId.Value)
                    ?? (await whRepo.GetQueryableAsync()).FirstOrDefault(w => w.Id == input.DefaultWarehouseId.Value);
                if (warehouse != null)
                {
                    // Per ERPNext PR #65938: BOM Creator default warehouse must belong to the company
                    if (input.CompanyId != Guid.Empty && warehouse.CompanyId != Guid.Empty && warehouse.CompanyId != input.CompanyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("warehouseCompany", warehouse.CompanyId)
                            .WithData("bomCreatorCompany", input.CompanyId);
                    }
                    // Per ERPNext PR #70547: group warehouses cannot be used on manufacturing/stock transactions
                    if (warehouse.IsGroup)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Group warehouse '{warehouse.Name}' cannot be used in stock transactions.");
                    }
                }
            }
        }

        creator.CompanyId = input.CompanyId;
        creator.Uom = input.Uom;
        creator.IsPhantom = input.IsPhantom;
        creator.RoutingId = input.RoutingId;
        creator.DefaultWarehouseId = input.DefaultWarehouseId;
        creator.RmCostAsPer = input.RmCostAsPer;
        creator.Remarks = input.Remarks;

        var itemRepo = LazyServiceProvider?.LazyGetService<IRepository<Item, Guid>>();
        var uomConversionService = LazyServiceProvider?.LazyGetService<UomConversionService>();
        Dictionary<Guid, Item>? itemMap = null;
        if (itemRepo != null && input.Items.Count > 0)
        {
            var ids = input.Items.Select(x => x.ItemId).Distinct().ToList();
            var itemQuery = await itemRepo.GetQueryableAsync();
            if (itemQuery != null)
            {
                itemMap = itemQuery
                    .Where(x => ids.Contains(x.Id))
                    .ToList()
                    .ToDictionary(x => x.Id);
            }
        }

        creator.ClearItems();
        for (int idx = 0; idx < input.Items.Count; idx++)
        {
            var i = input.Items[idx];
            var uom = i.Uom;
            var stockUom = i.StockUom;
            var conversionFactor = i.ConversionFactor;

            // Per ERPNext PR #70550: align row UOM and conversion factor with item's stock UOM;
            // reset stale factor carried over from a previous item on update.
            Item? itemEntity = null;
            itemMap?.TryGetValue(i.ItemId, out itemEntity);
            if (itemEntity != null && !string.IsNullOrWhiteSpace(itemEntity.Uom))
            {
                stockUom = itemEntity.Uom;
            }

            if (previousItems != null && idx < previousItems.Count)
            {
                var prev = previousItems[idx];
                if (prev.ItemId != i.ItemId
                    && string.Equals(prev.Uom, uom, StringComparison.OrdinalIgnoreCase)
                    && prev.ConversionFactor == conversionFactor)
                {
                    conversionFactor = 0m;
                }
            }

            if (string.IsNullOrWhiteSpace(uom)
                || (!string.IsNullOrWhiteSpace(stockUom) && string.Equals(uom, stockUom, StringComparison.OrdinalIgnoreCase)))
            {
                uom = !string.IsNullOrWhiteSpace(stockUom) ? stockUom : uom;
                conversionFactor = 1m;
            }
            else if (!string.IsNullOrWhiteSpace(stockUom))
            {
                decimal resolvedFactor = 0m;
                if (uomConversionService != null)
                {
                    resolvedFactor = await uomConversionService.GetConversionFactorAsync(
                        i.ItemId, uom, stockUom, itemEntity?.VariantOfId);
                }
                if (resolvedFactor > 0m && resolvedFactor != 1m)
                {
                    conversionFactor = resolvedFactor;
                }
                else if (conversionFactor <= 0m)
                {
                    // No valid conversion factor for the carried UOM — fall back to item's stock UOM
                    uom = stockUom;
                    conversionFactor = 1m;
                }
            }

            var item = creator.AddItem(i.ItemId, i.ItemName, i.FgItemId, i.Qty, i.Rate,
                i.IsExpandable, uom, conversionFactor, stockUom);
            item.OperationId = i.OperationId;
            item.IsSubcontracted = i.IsSubcontracted;
            item.IsPhantomItem = i.IsPhantomItem;
            item.SourcedBySupplier = i.SourcedBySupplier;
            item.Instruction = i.Instruction;
        }

        creator.RecalculateCost();
    }
}
