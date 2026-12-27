using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory;

/// <summary>Runs Putaway Rules over the rows of a Purchase Receipt or Stock Entry form.</summary>
public class PutawayRowAllocator : ITransientDependency
{
    private readonly PutawayService _putawayService;
    private readonly UomConversionService _uomConversionService;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<Uom, Guid> _uomRepository;

    public PutawayRowAllocator(
        PutawayService putawayService,
        UomConversionService uomConversionService,
        IRepository<Item, Guid> itemRepository,
        IRepository<Uom, Guid> uomRepository)
    {
        _putawayService = putawayService;
        _uomConversionService = uomConversionService;
        _itemRepository = itemRepository;
        _uomRepository = uomRepository;
    }

    public async Task<List<PutawayAllocationResultDto>> AllocateAsync(Guid companyId, List<PutawayItemInput> rows)
    {
        var wholeNumberUoms = (await _uomRepository.GetListAsync(u => u.MustBeWholeNumber))
            .Select(u => u.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var requests = new List<PutawayBatchItem>();
        var rowIndexes = new List<int>();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var item = await _itemRepository.FindAsync(row.ItemId);
            if (item == null || !item.MaintainStock) continue;

            var uom = string.IsNullOrWhiteSpace(row.Uom) ? item.Uom : row.Uom.Trim();
            var factor = row.ConversionFactor is > 0m and not 1m
                ? row.ConversionFactor.Value
                : await _uomConversionService.GetConversionFactorAsync(item.Id, uom, item.Uom, item.VariantOfId);

            requests.Add(new PutawayBatchItem
            {
                ItemId = item.Id,
                Qty = row.Qty,
                RejectedQty = row.RejectedQty,
                ConversionFactor = factor,
                ItemGroupId = item.ItemGroupId,
                SourceWarehouseId = row.SourceWarehouseId,
                MustBeWholeNumber = wholeNumberUoms.Contains(uom),
            });
            rowIndexes.Add(index);
        }

        var allocations = await _putawayService.AllocateBatchAsync(companyId, requests);

        return allocations.Select(a => new PutawayAllocationResultDto
        {
            RowIndex = rowIndexes[a.RowIndex],
            ItemId = a.ItemId,
            WarehouseId = a.WarehouseId,
            Qty = a.Qty,
            RejectedQty = a.RejectedQty,
            ReceivedQty = a.ReceivedQty,
            IsUnallocated = a.IsUnallocated,
        }).ToList();
    }
}
