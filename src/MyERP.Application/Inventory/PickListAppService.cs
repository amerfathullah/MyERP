using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Sales.DomainServices;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Inventory;

[Authorize(MyERPPermissions.StockEntries.Default)]
public class PickListAppService : ApplicationService, IPickListAppService
{
    private readonly IRepository<PickList, Guid> _repository;
    private readonly IRepository<MyERP.Sales.Entities.SalesOrder, Guid>? _salesOrderRepository;
    private readonly IRepository<MyERP.Sales.Entities.ProductBundle, Guid>? _productBundleRepository;
    private readonly IRepository<Item, Guid>? _itemRepository;
    private readonly IRepository<StockReservationEntry, Guid>? _sreRepository;
    private readonly IRepository<Warehouse, Guid>? _warehouseRepository;
    private readonly UomConversionService? _uomConversionService;

    public PickListAppService(
        IRepository<PickList, Guid> repository,
        IRepository<MyERP.Sales.Entities.SalesOrder, Guid>? salesOrderRepository = null,
        IRepository<MyERP.Sales.Entities.ProductBundle, Guid>? productBundleRepository = null,
        IRepository<Item, Guid>? itemRepository = null,
        IRepository<StockReservationEntry, Guid>? sreRepository = null,
        IRepository<Warehouse, Guid>? warehouseRepository = null,
        UomConversionService? uomConversionService = null)
    {
        _repository = repository;
        _salesOrderRepository = salesOrderRepository;
        _productBundleRepository = productBundleRepository;
        _itemRepository = itemRepository;
        _sreRepository = sreRepository;
        _warehouseRepository = warehouseRepository;
        _uomConversionService = uomConversionService;
    }

    public async Task<PagedResultDto<PickListDto>> GetListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = (await _repository.WithDetailsAsync()).AsQueryable();
        if (input.CompanyId.HasValue)
            query = query.Where(p => p.CompanyId == input.CompanyId.Value);

        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter;
            query = query.Where(p => p.PickListNumber != null && p.PickListNumber.Contains(filter));
        }

        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(p => p.Status == status);

        var totalCount = query.Count();
        var items = query.OrderByDescending(p => p.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<PickListDto>(totalCount, items.Select(x => ObjectMapper.Map<PickList, PickListDto>(x)).ToList());
    }

    private async Task ValidateWarehousesForTransactionAsync(Guid companyId, IReadOnlyCollection<Guid> warehouseIds)
    {
        if (warehouseIds.Count == 0) return;

        var whRepo = _warehouseRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
        if (whRepo == null) return;

        foreach (var warehouseId in warehouseIds)
        {
            var warehouse = await whRepo.FindAsync(warehouseId)
                ?? (await whRepo.GetQueryableAsync()).FirstOrDefault(w => w.Id == warehouseId);
            if (warehouse == null) continue;

            // Per ERPNext PR #65938: row warehouses must belong to the Pick List's company
            if (companyId != Guid.Empty && warehouse.CompanyId != Guid.Empty && warehouse.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("warehouseCompany", warehouse.CompanyId)
                    .WithData("pickListCompany", companyId);
            }

            // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
            if (warehouse.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group warehouse '{warehouse.Name}' cannot be used in stock transactions.");
            }
        }
    }

    public async Task<PickListDto> GetAsync(Guid id)
    {
        var pl = (await _repository.WithDetailsAsync()).First(p => p.Id == id);
        var dto = ObjectMapper.Map<PickList, PickListDto>(pl);
        await EnrichPickListDtoAsync(dto);
        return dto;
    }

    private async Task EnrichPickListDtoAsync(PickListDto dto)
    {
        var whIds = dto.Items.Select(i => i.WarehouseId).Where(id => id != Guid.Empty).Distinct().ToList();
        if (whIds.Count > 0)
        {
            var whRepo = _warehouseRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var whMap = (await whRepo.GetQueryableAsync())
                    .Where(w => whIds.Contains(w.Id))
                    .Select(w => new { w.Id, w.Name })
                    .ToDictionary(w => w.Id, w => w.Name);
                foreach (var item in dto.Items)
                {
                    if (whMap.TryGetValue(item.WarehouseId, out var whName))
                    {
                        item.WarehouseName = whName;
                    }
                }
            }
        }

        if (dto.CustomerId.HasValue)
        {
            var custRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
            if (custRepo != null)
            {
                var customer = await custRepo.FindAsync(dto.CustomerId.Value);
                dto.CustomerName = customer?.Name;
            }
        }

        if (dto.SalesOrderId.HasValue)
        {
            var soRepo = _salesOrderRepository ?? LazyServiceProvider?.LazyGetService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
            if (soRepo != null)
            {
                var so = await soRepo.FindAsync(dto.SalesOrderId.Value);
                dto.SalesOrderNumber = so?.OrderNumber;
            }
        }
    }

    [Authorize(MyERPPermissions.StockEntries.Create)]
    public async Task<PickListDto> CreateAsync(CreatePickListDto input)
    {
        // Validate all items are active
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        var itemIds = input.Items.Select(i => i.ItemId).ToArray();
        await itemValidation.ValidateItemsForTransactionAsync(itemIds);

        // Company-restriction check: every other transaction AppService referencing a
        // company-restricted master wires this in. Per ERPNext pick_list.py validate_warehouses:
        // each row's Warehouse must belong to the Pick List's own company.
        var distinctWarehouseIds = input.Items.Select(i => i.WarehouseId).Distinct().ToArray();
        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "PickList", input.CompanyId,
            itemIds: itemIds,
            customerIds: input.CustomerId.HasValue ? new[] { input.CustomerId.Value } : null,
            warehouseIds: distinctWarehouseIds);

        await ValidateWarehousesForTransactionAsync(input.CompanyId, distinctWarehouseIds);

        // SRE conflict check per gotcha #3533
        if (input.SalesOrderId.HasValue)
        {
            var sreRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockReservationEntry, Guid>>();
            var activeSre = await sreRepo.FindAsync(s =>
                s.VoucherType == "SalesOrder"
                && s.VoucherId == input.SalesOrderId.Value
                && s.Status == DocumentStatus.Submitted
                && (s.ReservedQty - s.DeliveredQty - s.TransferredQty - s.ConsumedQty) > 0);

            if (activeSre != null)
            {
                throw new Volo.Abp.BusinessException("MyERP:13020")
                    .WithData("reason", "Cannot create Pick List for Sales Order because stock has already been reserved via Stock Reservation Entries. Deliver directly against the reservation or cancel reservations first.");
            }
        }

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var uomService = LazyServiceProvider.LazyGetService<UomConversionService>();
        var itemsById = (await itemRepo.GetQueryableAsync())
            .Where(i => itemIds.Contains(i.Id))
            .ToDictionary(i => i.Id);

        // Per ERPNext commits d0796ff33b & 0de4680ea9:
        // Build ordered conversion factor lookup keyed by (SourceDocumentItemId, ItemId, UOM)
        // from Sales Order Item and Material Request Item rows.
        var orderedConversionFactors = new Dictionary<(Guid RowId, Guid ItemId, string Uom), decimal>();
        if (input.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
            if (soRepo != null)
            {
                var so = await soRepo.FindAsync(input.SalesOrderId.Value, includeDetails: true);
                if (so != null)
                {
                    foreach (var soRow in so.Items)
                    {
                        if (!string.IsNullOrWhiteSpace(soRow.Uom))
                        {
                            orderedConversionFactors[(soRow.Id, soRow.ItemId, soRow.Uom.Trim().ToUpperInvariant())] =
                                soRow.ConversionFactor > 0 ? soRow.ConversionFactor : 1m;
                        }
                    }
                }
            }
        }
        if (input.MaterialRequestId.HasValue)
        {
            var mrRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Purchasing.Entities.MaterialRequest, Guid>>();
            if (mrRepo != null)
            {
                var mr = await mrRepo.FindAsync(input.MaterialRequestId.Value, includeDetails: true);
                if (mr != null)
                {
                    foreach (var mrRow in mr.Items)
                    {
                        if (!string.IsNullOrWhiteSpace(mrRow.Uom))
                        {
                            orderedConversionFactors[(mrRow.Id, mrRow.ItemId, mrRow.Uom.Trim().ToUpperInvariant())] =
                                mrRow.ConversionFactor > 0 ? mrRow.ConversionFactor : 1m;
                        }
                    }
                }
            }
        }

        var pl = new PickList(GuidGenerator.Create(), input.CompanyId, input.Purpose, CurrentTenant.Id)
        {
            SalesOrderId = input.SalesOrderId,
            MaterialRequestId = input.MaterialRequestId,
            WorkOrderId = input.WorkOrderId,
            CustomerId = input.CustomerId,
            PickManually = input.PickManually,
        };
        foreach (var item in input.Items)
        {
            itemsById.TryGetValue(item.ItemId, out var itemEntity);
            var stockUom = itemEntity?.Uom ?? "Unit";
            var requestedUom = !string.IsNullOrWhiteSpace(item.Uom) ? item.Uom.Trim() : stockUom;
            var itemMasterFactor = item.ConversionFactor > 0 ? item.ConversionFactor : 1m;

            if (item.ProductBundleItemId.HasValue)
            {
                // Per ERPNext PR #65236 / commit 4bc35c4698 / dd2f8b9482:
                // Packed qty is in the component's stock UOM, not the bundle row's UOM
                requestedUom = stockUom;
                itemMasterFactor = 1m;
            }
            else if (!string.Equals(requestedUom, stockUom, StringComparison.OrdinalIgnoreCase) && uomService != null && itemEntity != null)
            {
                try
                {
                    itemMasterFactor = await uomService.GetConversionFactorAsync(
                        itemEntity.Id, requestedUom, stockUom, itemEntity.VariantOfId);
                }
                catch
                {
                    // Fallback to provided factor or 1m if UOM conversion table does not have the entry
                }
            }

            var (resolvedUom, resolvedFactor, resolvedStockQty) = PickListManager.ResolveRowUomAndStockQty(
                item.ItemId,
                stockUom,
                requestedUom,
                item.Qty,
                item.SourceDocumentItemId,
                item.ProductBundleItemId,
                orderedConversionFactors,
                itemMasterFactor,
                savedConversionFactor: item.ConversionFactor > 0 ? item.ConversionFactor : null);

            pl.AddItem(
                item.ItemId,
                item.WarehouseId,
                item.Qty,
                stockQty: item.StockQty > 0 ? item.StockQty : resolvedStockQty,
                itemName: item.ItemName ?? itemEntity?.ItemName,
                batchId: item.BatchId,
                productBundleItemId: item.ProductBundleItemId,
                sourceDocumentItemId: item.SourceDocumentItemId,
                serialAndBatchBundleId: item.SerialAndBatchBundleId,
                uom: resolvedUom,
                conversionFactor: resolvedFactor,
                stockUom: stockUom);
        }
        await ValidateSerialAndBatchBundlesAsync(pl);
        await _repository.InsertAsync(pl);
        await TryLogPickListActivityAsync(pl, "Created", "Draft", pl.Status.ToString(),
            $"Pick List '{pl.PickListNumber}' created with {pl.Items.Count} items");
        return ObjectMapper.Map<PickList, PickListDto>(pl);
    }

    [Authorize(MyERPPermissions.StockEntries.Submit)]
    public async Task<PickListDto> SubmitAsync(Guid id)
    {
        var pl = (await _repository.WithDetailsAsync()).First(p => p.Id == id);
        await using var itemLocks = await AcquirePickAllocationItemLocksAsync(pl);
        await ValidateSerialAndBatchBundlesAsync(pl);
        pl.Submit();
        await _repository.UpdateAsync(pl);
        if (pl.SalesOrderId.HasValue)
        {
            await UpdateSalesOrderPickingStatusAsync(pl, isSubmit: true);
        }
        await TryLogPickListActivityAsync(pl, "Submitted", "Draft", pl.Status.ToString(),
            $"Pick List '{pl.PickListNumber}' submitted");
        return ObjectMapper.Map<PickList, PickListDto>(pl);
    }

    private async Task ValidateSerialAndBatchBundlesAsync(PickList pl)
    {
        var sabbValidator = LazyServiceProvider?.LazyGetService<Inventory.DomainServices.SerialBatchBundleValidationService>();
        if (sabbValidator == null)
        {
            return;
        }

        await sabbValidator.ValidateBundleCompanyAsync(
            pl.CompanyId,
            pl.Items.Select(i => i.SerialAndBatchBundleId),
            expectedVoucherType: "PickList",
            expectedVoucherId: pl.Id);
    }

    [Authorize(MyERPPermissions.StockEntries.Cancel)]
    public async Task<PickListDto> CancelAsync(Guid id)
    {
        var pl = (await _repository.WithDetailsAsync()).First(p => p.Id == id);
        if (pl.Status != DocumentStatus.Submitted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        }
        if (pl.Items.Any(i => i.TransferredQty > 0 || i.DeliveredQty > 0))
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot cancel: items already transferred or delivered.");
        }

        // Release any stock reservations originating from this Pick List BEFORE pl.Cancel()
        // (ERPNext pick_list.py: on_cancel calls cancel_open_stock_reservation_entries with from_voucher_type="Pick List").
        var sreManager = LazyServiceProvider?.LazyGetService<Inventory.DomainServices.StockReservationManager>();
        if (sreManager != null)
        {
            await sreManager.CancelReservationsFromVoucherAsync("Pick List", pl.Id);
            foreach (var item in pl.Items)
            {
                if (item.StockReservedQty > 0m)
                {
                    item.SetStockReservedQty(0m);
                }
            }
        }

        pl.Cancel();
        await _repository.UpdateAsync(pl);

        var bundleIds = pl.Items
            .Where(i => i.SerialAndBatchBundleId.HasValue)
            .Select(i => i.SerialAndBatchBundleId!.Value)
            .Distinct()
            .ToList();
        if (bundleIds.Count > 0)
        {
            var bundleRepo = LazyServiceProvider?.LazyGetService<IRepository<SerialAndBatchBundle, Guid>>();
            if (bundleRepo != null)
            {
                foreach (var bId in bundleIds)
                {
                    var bundle = await bundleRepo.FindAsync(bId);
                    if (bundle != null && bundle.Status == DocumentStatus.Submitted)
                    {
                        bundle.Cancel();
                        await bundleRepo.UpdateAsync(bundle);
                    }
                }
            }
        }

        if (pl.SalesOrderId.HasValue)
        {
            await UpdateSalesOrderPickingStatusAsync(pl, isSubmit: false);
        }
        await TryLogPickListActivityAsync(pl, "Cancelled", "Submitted", pl.Status.ToString(),
            $"Pick List '{pl.PickListNumber}' cancelled");
        return ObjectMapper.Map<PickList, PickListDto>(pl);
    }

    private async Task TryLogPickListActivityAsync(
        PickList pl,
        string action,
        string fromStatus,
        string toStatus,
        string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "PickList", pl.Id,
            action, pl.CompanyId,
            pl.PickListNumber ?? pl.Id.ToString(), fromStatus, toStatus, CurrentUser.Id,
            description, CurrentTenant.Id));
    }

    private async Task<Dictionary<Guid, decimal>> BuildBundleComponentStockQtyMapAsync(
        MyERP.Sales.Entities.ProductBundle bundle,
        IRepository<Inventory.Entities.Item, Guid> itemRepo,
        Inventory.DomainServices.UomConversionService? uomService,
        IEnumerable<PickListItem>? existingPickRows = null,
        decimal soStockQty = 0m)
    {
        var componentStockQtyMap = new Dictionary<Guid, decimal>();
        var compIds = bundle.Items.Select(x => x.ComponentItemId).Distinct().ToList();
        var compItems = (await itemRepo.GetQueryableAsync())
            .Where(i => compIds.Contains(i.Id))
            .ToDictionary(i => i.Id);

        var pickRowList = existingPickRows?.ToList();

        foreach (var comp in bundle.Items)
        {
            // Per ERPNext PR #65001 / PR #65051 (commits 710a59f031, fe42da0c74):
            // If the pick list already has packed rows for the order row, sum component stock qty across all rows
            if (pickRowList != null && soStockQty > 0)
            {
                if (componentStockQtyMap.ContainsKey(comp.ComponentItemId))
                {
                    continue;
                }

                var matchingPicks = pickRowList.Where(p => p.ItemId == comp.ComponentItemId).ToList();
                if (matchingPicks.Count > 0)
                {
                    var totalStockQty = matchingPicks.Sum(p => p.StockQty > 0 ? p.StockQty : p.Qty);
                    componentStockQtyMap[comp.ComponentItemId] = Math.Round(totalStockQty / soStockQty, 4);
                    continue;
                }
            }

            var factor = 1m;
            if (compItems.TryGetValue(comp.ComponentItemId, out var compItem)
                && !string.IsNullOrWhiteSpace(comp.Uom)
                && uomService != null)
            {
                factor = await uomService.GetConversionFactorAsync(compItem.Id, comp.Uom, compItem.Uom, compItem.VariantOfId);
            }

            // Per ERPNext PR #65051: Product bundles with repeated component items accumulate total required qty
            componentStockQtyMap[comp.ComponentItemId] = componentStockQtyMap.GetValueOrDefault(comp.ComponentItemId, 0m) + (comp.Qty * factor);
        }

        return componentStockQtyMap;
    }

    /// <summary>
    /// Updates picked quantities on linked Sales Order items.
    /// Per ERPNext PR #62149 / commit 05bc9ce0fe:
    /// - Counts picked bundles against the version recorded on the order row, not the item's current active version.
    /// - Converts component UOM to stock UOM before computing bundle completion.
    /// </summary>
    private async Task UpdateSalesOrderPickingStatusAsync(PickList pl, bool isSubmit)
    {
        if (!pl.SalesOrderId.HasValue) return;

        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        var so = await soRepo.GetAsync(pl.SalesOrderId.Value);

        var bundleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.ProductBundle, Guid>>();
        var bundleQueryable = await bundleRepo.GetQueryableAsync();

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        var uomService = LazyServiceProvider.LazyGetService<Inventory.DomainServices.UomConversionService>();

        var direction = isSubmit ? 1m : -1m;

        // Group pick list items by source document item id
        var pickedBySoItem = pl.Items
            .Where(i => i.SourceDocumentItemId.HasValue)
            .GroupBy(i => i.SourceDocumentItemId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var soItem in so.Items)
        {
            if (!pickedBySoItem.TryGetValue(soItem.Id, out var pickRows))
            {
                continue;
            }

            // Check if this SO row is a Product Bundle
            // Count picked bundles against the version recorded on the order row,
            // not the item's current active version (PR #62149)
            MyERP.Sales.Entities.ProductBundle? bundle = null;
            if (soItem.ProductBundleId.HasValue)
            {
                bundle = bundleQueryable.FirstOrDefault(b => b.Id == soItem.ProductBundleId.Value);
            }
            bundle ??= bundleQueryable.FirstOrDefault(b => b.ItemId == soItem.ItemId && b.IsActive && !b.IsDisabled);

            if (bundle != null && bundle.Items.Count > 0)
            {
                var componentStockQtyMap = await BuildBundleComponentStockQtyMapAsync(
                    bundle, itemRepo, uomService, pickRows, soItem.StockQty);
                var bundlePickedCount = PickListManager.ComputePickedQtyForBundle(
                    pickRows, soItem.Id, componentStockQtyMap);

                soItem.UpdatePickedQty(direction * bundlePickedCount);
            }
            else
            {
                var standardPickedQty = pickRows.Sum(r => r.StockQty > 0 ? r.StockQty : r.Qty);
                soItem.UpdatePickedQty(direction * standardPickedQty);
            }
        }

        await soRepo.UpdateAsync(so);
    }

    /// <summary>
    /// Allocates stock to pick list items, checking warehouse availability
    /// and deducting quantities already picked by other active pick lists.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Default)]
    public async Task<PickAllocationResultDto> AllocateStockAsync(Guid id)
    {
        var pl = (await _repository.WithDetailsAsync()).First(p => p.Id == id);
        await using var itemLocks = await AcquirePickAllocationItemLocksAsync(pl);
        var pickListManager = LazyServiceProvider.LazyGetRequiredService<PickListManager>();
        var result = await pickListManager.AllocateStockAsync(pl);

        return new PickAllocationResultDto
        {
            HasShortage = result.HasShortage,
            Allocations = result.Allocations.Select(a => new PickAllocationDto
            {
                ItemId = a.ItemId,
                WarehouseId = a.WarehouseId,
                RequestedQty = a.RequestedQty,
                AllocatedQty = a.AllocatedQty,
                ShortageQty = a.ShortageQty,
            }).ToList(),
        };
    }

    /// <summary>
    /// Returns deduplicated, deterministically sorted per-item lock keys for Pick List allocation
    /// per ERPNext PR #71051 (commit <c>f4ab80aed0</c>, <c>PickList.lock_items</c>).
    /// Sorting prevents deadlocks when concurrent Pick Lists touch overlapping items.
    /// </summary>
    public static List<string> GetSortedPickAllocationLockKeys(PickList pickList)
    {
        if (pickList?.Items == null || pickList.Items.Count == 0)
            return new List<string>();

        return pickList.Items
            .Where(i => i.ItemId != Guid.Empty)
            .Select(i => i.ItemId)
            .Distinct()
            .OrderBy(id => id)
            .Select(id => $"pick-allocate:{id:N}")
            .ToList();
    }

    private async Task<CompositeAsyncDisposable> AcquirePickAllocationItemLocksAsync(PickList pickList)
    {
        var handles = new List<IAsyncDisposable>();
        var distributedLock = LazyServiceProvider?.LazyGetService<Volo.Abp.DistributedLocking.IAbpDistributedLock>();
        if (distributedLock == null)
            return new CompositeAsyncDisposable(handles);

        foreach (var key in GetSortedPickAllocationLockKeys(pickList))
        {
            var handle = await distributedLock.TryAcquireAsync(key, TimeSpan.FromSeconds(30));
            if (handle != null)
            {
                handles.Add(handle);
            }
        }

        return new CompositeAsyncDisposable(handles);
    }

    private sealed class CompositeAsyncDisposable : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> _handles;
        public CompositeAsyncDisposable(List<IAsyncDisposable> handles) => _handles = handles;
        public async ValueTask DisposeAsync()
        {
            for (var i = _handles.Count - 1; i >= 0; i--)
            {
                await _handles[i].DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Gets detailed stock availability insights including breakdown of stock held by other pick lists.
    /// Maps to ERPNext get_stock_availability / get_pick_list_holders logic.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Default)]
    [Volo.Abp.Uow.UnitOfWork]
    public async Task<List<StockAvailabilityInsightDto>> GetStockAvailabilityInsightAsync(Guid id)
    {
        var pl = (await _repository.WithDetailsAsync()).First(p => p.Id == id);
        var pickListManager = LazyServiceProvider.LazyGetRequiredService<PickListManager>();
        var sreRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockReservationEntry, Guid>>();
        var insights = await pickListManager.GetStockAvailabilityInsightAsync(pl, sreRepo);

        return insights.Select(i => new StockAvailabilityInsightDto
        {
            ItemId = i.ItemId,
            ItemName = i.ItemName,
            WarehouseId = i.WarehouseId,
            WarehouseName = i.WarehouseName,
            ActualQty = i.ActualQty,
            PickedQty = i.PickedQty,
            ReservedQty = i.ReservedQty,
            FreeQty = i.FreeQty,
            HoldingPickLists = i.HoldingPickLists.Select(h => new HoldingPickListDto
            {
                PickListId = h.PickListId,
                PickListNumber = h.PickListNumber,
                Status = h.Status,
                WarehouseId = h.WarehouseId,
                HoldingQty = h.HoldingQty
            }).ToList()
        }).ToList();
    }

    /// <summary>
    /// Gets pending transfer quantities for creating Stock Entries from this Pick List.
    /// Per DO-NOT: partial transfers are supported — map only pending qty per row.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Default)]
    public async Task<List<PendingTransferDto>> GetPendingTransfersAsync(Guid id)
    {
        var pl = (await _repository.WithDetailsAsync()).First(p => p.Id == id);
        var pickListManager = LazyServiceProvider.LazyGetRequiredService<PickListManager>();
        var pending = pickListManager.GetPendingTransfers(pl);

        return pending.Select(pt => new PendingTransferDto
        {
            PickListItemId = pt.PickListItemId,
            ItemId = pt.ItemId,
            WarehouseId = pt.WarehouseId,
            PendingQty = pt.PendingQty,
            BatchId = pt.BatchId,
        }).ToList();
    }

    /// <summary>
    /// Gets pick list items for a Sales Order, mapping bundle components to packed item rows
    /// with stock UOM (PR #65181), conversion factor = 1 (PR #65241), and calculating remaining
    /// qty to pick per individual component (PR #65115 / commit 51954d883a).
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Default)]
    public async Task<PickListOrderMappingDto> GetPickItemsFromSalesOrderAsync(Guid salesOrderId)
    {
        var soRepo = _salesOrderRepository ?? LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
        var so = await soRepo.FindAsync(salesOrderId, includeDetails: true);
        if (so == null)
        {
            throw new EntityNotFoundException(typeof(MyERP.Sales.Entities.SalesOrder), salesOrderId);
        }

        if (so.Status is DocumentStatus.Draft
            or DocumentStatus.Cancelled
            or DocumentStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Cannot create Pick List from Sales Order in status '{so.Status}'.");
        }

        // SRE conflict check per gotcha #3533
        var sreRepo = _sreRepository ?? LazyServiceProvider.LazyGetRequiredService<IRepository<StockReservationEntry, Guid>>();
        var activeSre = await sreRepo.FindAsync(s =>
            s.VoucherType == "SalesOrder"
            && s.VoucherId == salesOrderId
            && s.Status == DocumentStatus.Submitted
            && (s.ReservedQty - s.DeliveredQty - s.TransferredQty - s.ConsumedQty) > 0);

        if (activeSre != null)
        {
            throw new BusinessException("MyERP:13020")
                .WithData("reason", "Cannot create Pick List for Sales Order because stock has already been reserved via Stock Reservation Entries. Deliver directly against the reservation or cancel reservations first.");
        }

        var bundleRepo = _productBundleRepository ?? LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.ProductBundle, Guid>>();
        var bundleQueryable = await bundleRepo.GetQueryableAsync();
        var itemRepo = _itemRepository ?? LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var uomService = _uomConversionService ?? LazyServiceProvider?.LazyGetService<UomConversionService>();

        // Query existing submitted pick lists to find previously picked and delivered-by-pick-list quantities (PR #70294)
        var existingPickLists = (await _repository.GetQueryableAsync())
            .Where(p => p.SalesOrderId == salesOrderId && p.Status == DocumentStatus.Submitted)
            .ToList();
        var existingPickRows = existingPickLists.SelectMany(p => p.Items).ToList();
        var qtyDeliveredByPickLists = ProductBundleDecompositionService.GetQtyDeliveredByPickLists(
            existingPickRows.Select(p =>
            {
                var pFactor = p.ConversionFactor > 0m ? p.ConversionFactor : 1m;
                var pickedStock = p.StockQty > 0m ? p.StockQty : p.Qty * pFactor;
                var deliveredStock = p.DeliveredQty * pFactor;
                return (p.SourceDocumentItemId, p.ProductBundleItemId, pickedStock, deliveredStock);
            }));

        var defaultWarehouseId = so.Items.FirstOrDefault(i => i.WarehouseId.HasValue)?.WarehouseId;
        if (!defaultWarehouseId.HasValue)
        {
            var whRepo = _warehouseRepository ?? LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var wh = (await whRepo.GetQueryableAsync())
                    .FirstOrDefault(w => w.CompanyId == so.CompanyId && !w.IsGroup && w.IsActive);
                defaultWarehouseId = wh?.Id;
            }
        }

        var result = new PickListOrderMappingDto
        {
            CompanyId = so.CompanyId,
            CustomerId = so.CustomerId,
            SalesOrderId = so.Id,
        };

        foreach (var soItem in so.Items)
        {
            // Per ERPNext commit 754475b51a: skip closed, drop-ship, skip-delivery, and already delivered rows
            if (soItem.IsClosed || soItem.DeliveredBySupplier || soItem.SkipDelivery)
                continue;

            if (Math.Abs(soItem.DeliveredQty) >= Math.Abs(soItem.Quantity))
                continue;

            MyERP.Sales.Entities.ProductBundle? bundle = null;
            if (soItem.ProductBundleId.HasValue)
            {
                bundle = bundleQueryable.FirstOrDefault(b => b.Id == soItem.ProductBundleId.Value);
            }
            bundle ??= bundleQueryable.FirstOrDefault(b => b.ItemId == soItem.ItemId && b.IsActive && !b.IsDisabled);

            if (bundle != null && bundle.Items.Count > 0)
            {
                var compIds = bundle.Items.Select(c => c.ComponentItemId).Distinct().ToList();
                var compItems = (await itemRepo.GetQueryableAsync())
                    .Where(i => compIds.Contains(i.Id))
                    .ToDictionary(i => i.Id);

                var soOrderQty = Math.Abs(soItem.Quantity);
                var soFactor = soItem.ConversionFactor > 0 ? soItem.ConversionFactor : 1m;
                var soStockQty = soOrderQty * soFactor;

                // Resolve component rows & group repeated components so surplus covers sibling rows in order (PR #70294)
                var compDataList = new List<(MyERP.Sales.Entities.ProductBundleItem Comp, Item CompItem, decimal TotalCompStockQty, decimal PickedStockQty, decimal DeliveredByPickLists)>();
                foreach (var comp in bundle.Items)
                {
                    if (comp.Qty <= 0 || !compItems.TryGetValue(comp.ComponentItemId, out var compItem) || !compItem.MaintainStock)
                        continue;

                    var compFactor = 1m;
                    if (!string.IsNullOrWhiteSpace(comp.Uom) && uomService != null)
                    {
                        try
                        {
                            compFactor = await uomService.GetConversionFactorAsync(
                                compItem.Id, comp.Uom, compItem.Uom, compItem.VariantOfId);
                        }
                        catch { }
                    }

                    var totalCompStockQty = comp.Qty * compFactor * soStockQty;
                    var compPickedStockQty = existingPickRows
                        .Where(p => p.SourceDocumentItemId == soItem.Id && (p.ProductBundleItemId == comp.Id || (!p.ProductBundleItemId.HasValue && p.ItemId == comp.ComponentItemId)))
                        .Sum(p => p.StockQty > 0 ? p.StockQty : p.Qty);
                    var compDeliveredByPickList = qtyDeliveredByPickLists.GetValueOrDefault(comp.Id, 0m);

                    compDataList.Add((comp, compItem, totalCompStockQty, compPickedStockQty, compDeliveredByPickList));
                }

                var remainingByCompId = new Dictionary<Guid, decimal>();
                foreach (var group in compDataList.GroupBy(c => c.Comp.ComponentItemId))
                {
                    var groupQuantities = ProductBundleDecompositionService.GetPackedComponentQuantitiesToPick(
                        group.Select(g => (g.Comp.Id, g.TotalCompStockQty, g.PickedStockQty, g.DeliveredByPickLists)).ToList(),
                        soOrderQty,
                        Math.Abs(soItem.DeliveredQty),
                        precision: 4);
                    foreach (var kv in groupQuantities)
                    {
                        remainingByCompId[kv.Key] = kv.Value;
                    }
                }

                foreach (var data in compDataList)
                {
                    var remainingCompStockQty = remainingByCompId.GetValueOrDefault(data.Comp.Id, 0m);
                    if (remainingCompStockQty <= 0m)
                        continue;

                    // Packed qty is in component's stock UOM, conversion factor = 1 (PR #65241 / #65181)
                    var compStockUom = data.CompItem.Uom ?? "Unit";
                    result.Items.Add(new CreatePickListItemDto
                    {
                        ItemId = data.Comp.ComponentItemId,
                        ItemName = data.CompItem.ItemName,
                        WarehouseId = soItem.WarehouseId ?? defaultWarehouseId ?? Guid.Empty,
                        Qty = remainingCompStockQty,
                        StockQty = remainingCompStockQty,
                        Uom = compStockUom,
                        StockUom = compStockUom,
                        ConversionFactor = 1m,
                        ProductBundleItemId = data.Comp.Id,
                        SourceDocumentItemId = soItem.Id,
                    });
                }
            }
            else
            {
                var itemEntity = await itemRepo.FindAsync(soItem.ItemId);
                if (itemEntity != null && !itemEntity.MaintainStock)
                    continue;

                // Per ERPNext PR #70294: compute remaining pickable quantity in stock UOM,
                // subtracting only deliveries made WITHOUT a Pick List alongside PickedQty.
                var factor = soItem.ConversionFactor > 0 ? soItem.ConversionFactor : 1m;
                var orderStockQty = soItem.Quantity * factor;
                var deliveredStockQty = soItem.DeliveredQty * factor;
                var deliveredByPickLists = qtyDeliveredByPickLists.GetValueOrDefault(soItem.Id, 0m);
                var stockQty = ProductBundleDecompositionService.GetStockQtyToPick(
                    orderStockQty,
                    soItem.PickedQty,
                    deliveredStockQty - deliveredByPickLists,
                    precision: 4);
                if (stockQty <= 0m)
                    continue;

                var remainingOrderQty = stockQty / factor;

                var stockUom = itemEntity?.Uom ?? soItem.StockUom ?? "Unit";
                result.Items.Add(new CreatePickListItemDto
                {
                    ItemId = soItem.ItemId,
                    ItemName = itemEntity?.ItemName ?? soItem.Description,
                    WarehouseId = soItem.WarehouseId ?? defaultWarehouseId ?? Guid.Empty,
                    Qty = remainingOrderQty,
                    StockQty = stockQty,
                    Uom = soItem.Uom,
                    StockUom = stockUom,
                    ConversionFactor = factor,
                    ProductBundleItemId = null,
                    SourceDocumentItemId = soItem.Id,
                });
            }
        }

        return result;
    }

    /// <summary>
    /// Creates a Delivery Note from a submitted Pick List.
    /// Per ERPNext PR #57412: maps customer from Pick List when no Sales Order is linked.
    /// Per ERPNext PR #60311 / commit 4eb8ba500c: enforce pick list read permissions when generating delivery notes.
    /// Per ERPNext PR #62326 / commit e3c6082498: maps only undelivered picked quantities (Qty - DeliveredQty)
    /// for both plain items and Product Bundles (sizing parent bundle rows via ComputePickedQtyForBundle(..., pendingOnly: true)).
    /// </summary>
    [Authorize(MyERPPermissions.DeliveryNotes.Create)]
    [Volo.Abp.Uow.UnitOfWork]
    public async Task<Guid> CreateDeliveryNoteFromPickListAsync(Guid pickListId, Guid? salesOrderId = null)
    {
        await AuthorizationService.CheckAsync(MyERPPermissions.StockEntries.Default);

        var pl = await _repository.GetAsync(pickListId, includeDetails: true);

        if (pl.Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);

        if (pl.Purpose != "Delivery")
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Delivery purpose Pick Lists can create Delivery Notes");

        if (salesOrderId.HasValue && pl.SalesOrderId.HasValue && pl.SalesOrderId.Value != salesOrderId.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Specified Sales Order does not match the Pick List Sales Order.");
        }

        var numberGenerator = LazyServiceProvider.LazyGetRequiredService<IDocumentNumberGenerator>();
        var dnRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.DeliveryNote, Guid>>();

        var targetSalesOrderId = salesOrderId ?? pl.SalesOrderId;

        // Resolve customer: SO takes priority, then Pick List customer (per PR #57412)
        Guid? customerId = null;
        Guid? warehouseId = null;
        MyERP.Sales.Entities.SalesOrder? targetSo = null;

        if (targetSalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
            targetSo = await soRepo.GetAsync(targetSalesOrderId.Value);
            customerId = targetSo.CustomerId;
            warehouseId = targetSo.Items.FirstOrDefault(i => i.WarehouseId.HasValue)?.WarehouseId;
        }

        // Per PR #57412: when no SO, use Pick List's own customer
        if (!customerId.HasValue)
            customerId = pl.CustomerId;

        if (!customerId.HasValue)
            throw new BusinessException("MyERP:01007")
                .WithData("documentType", "Delivery Note — no customer on Pick List or linked Sales Order");

        // Resolve warehouse from first pick list item
        warehouseId ??= pl.Items.FirstOrDefault()?.WarehouseId;
        if (!warehouseId.HasValue)
            throw new BusinessException("MyERP:01007")
                .WithData("documentType", "Delivery Note — no warehouse on Pick List items");

        var dnNumber = await numberGenerator.GenerateAsync("DeliveryNote", pl.CompanyId);

        var dn = new MyERP.Sales.Entities.DeliveryNote(
            GuidGenerator.Create(),
            pl.CompanyId,
            customerId.Value,
            warehouseId.Value,
            dnNumber,
            MalaysiaTime.Today,
            pl.TenantId);

        dn.SalesOrderId = targetSalesOrderId;
        dn.PickListId = pl.Id;

        if (targetSo != null)
        {
            dn.CurrencyCode = targetSo.CurrencyCode;
            dn.ExchangeRate = targetSo.ExchangeRate > 0 ? targetSo.ExchangeRate : 1m;
            dn.BillingAddressId = targetSo.BillingAddressId;
            dn.ShippingAddressId = targetSo.ShippingAddressId;
            dn.ContactPersonId = targetSo.ContactPersonId;
            dn.ShippingContactPersonId = targetSo.ShippingContactPersonId;

            var bundleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.ProductBundle, Guid>>();
            var bundleQueryable = await bundleRepo.GetQueryableAsync();
            var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
            var uomService = LazyServiceProvider.LazyGetService<Inventory.DomainServices.UomConversionService>();

            var pickedBySoItem = pl.Items
                .Where(i => i.SourceDocumentItemId.HasValue)
                .GroupBy(i => i.SourceDocumentItemId!.Value)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var soItem in targetSo.Items)
            {
                if (soItem.IsClosed)
                    continue;

                if (!pickedBySoItem.TryGetValue(soItem.Id, out var pickRows))
                    continue;

                MyERP.Sales.Entities.ProductBundle? bundle = null;
                if (soItem.ProductBundleId.HasValue)
                {
                    bundle = bundleQueryable.FirstOrDefault(b => b.Id == soItem.ProductBundleId.Value);
                }
                bundle ??= bundleQueryable.FirstOrDefault(b => b.ItemId == soItem.ItemId && b.IsActive && !b.IsDisabled);

                if (bundle != null && bundle.Items.Count > 0)
                {
                    // Per ERPNext commit e3c6082498: count picked minus delivered per component row and skip bundles with nothing left
                    var componentStockQtyMap = await BuildBundleComponentStockQtyMapAsync(
                        bundle, itemRepo, uomService, pickRows, soItem.StockQty);
                    var pendingBundles = PickListManager.ComputePickedQtyForBundle(
                        pickRows, soItem.Id, componentStockQtyMap, pendingOnly: true);

                    if (pendingBundles <= 0)
                        continue;

                    // Per ERPNext commit cf712fd6d2: map a picked bundle to the delivery note in the order row's UOM
                    var bundleConversionFactor = soItem.ConversionFactor > 0 ? soItem.ConversionFactor : 1m;
                    var pendingOrderQty = Math.Round(pendingBundles / bundleConversionFactor, 4);
                    if (pendingOrderQty <= 0)
                        continue;

                    var perBundleTax = soItem.Quantity != 0
                        ? Math.Round(soItem.TaxAmount / soItem.Quantity * pendingOrderQty, 2)
                        : 0m;

                    dn.AddItem(
                        soItem.ItemId,
                        soItem.Description ?? string.Empty,
                        pendingOrderQty,
                        soItem.UnitPrice,
                        perBundleTax,
                        soItem.Uom ?? "Unit",
                        salesOrderItemId: soItem.Id,
                        pickListItemId: null);

                    var addedBundleRow = dn.Items[^1];
                    addedBundleRow.StockUom = soItem.StockUom;
                    addedBundleRow.ConversionFactor = bundleConversionFactor;
                    addedBundleRow.WarehouseId = soItem.WarehouseId ?? pickRows.First().WarehouseId;
                }
                else
                {
                    var rowFactor = soItem.ConversionFactor > 0 ? soItem.ConversionFactor : 1m;
                    foreach (var pickRow in pickRows)
                    {
                        var pendingStockQty = Math.Max(0m, pickRow.Qty - Math.Max(pickRow.TransferredQty, pickRow.DeliveredQty));
                        if (pendingStockQty <= 0)
                            continue;

                        var pendingOrderUomQty = Math.Round(pendingStockQty / rowFactor, 6);
                        if (pendingOrderUomQty <= 0)
                            continue;

                        var rowTax = soItem.Quantity != 0
                            ? Math.Round(soItem.TaxAmount / soItem.Quantity * pendingOrderUomQty, 2)
                            : 0m;

                        dn.AddItem(
                            pickRow.ItemId,
                            soItem.Description ?? pickRow.ItemName ?? string.Empty,
                            pendingOrderUomQty,
                            soItem.UnitPrice,
                            rowTax,
                            soItem.Uom ?? "Unit",
                            salesOrderItemId: soItem.Id,
                            pickListItemId: pickRow.Id);

                        var addedRow = dn.Items[^1];
                        addedRow.StockUom = soItem.StockUom;
                        addedRow.ConversionFactor = rowFactor;
                        addedRow.WarehouseId = pickRow.WarehouseId;
                        addedRow.BatchId = pickRow.BatchId;
                    }
                }
            }
        }
        else
        {
            // Per ERPNext commits 8fbc02f81b & e4e0d9c707:
            // When creating a Delivery Note from a Pick List without a Sales Order, resolve currency
            // from the Customer's default currency falling back to Company default currency.
            var custRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Sales.Entities.Customer, Guid>>();
            var compRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Core.Entities.Company, Guid>>();
            var customer = custRepo != null ? await custRepo.FindAsync(customerId.Value) : null;
            var company = compRepo != null ? await compRepo.FindAsync(pl.CompanyId) : null;
            dn.CurrencyCode = PickListManager.ResolveCurrencyForDocumentFromPickListWithoutSalesOrder(
                customer?.DefaultCurrency,
                company?.CurrencyCode ?? "MYR");

            foreach (var pickRow in pl.Items)
            {
                var pendingQty = Math.Max(0m, pickRow.Qty - Math.Max(pickRow.TransferredQty, pickRow.DeliveredQty));
                if (pendingQty <= 0)
                    continue;

                dn.AddItem(
                    pickRow.ItemId,
                    pickRow.ItemName ?? string.Empty,
                    pendingQty,
                    0m,
                    0m,
                    "Unit",
                    salesOrderItemId: pickRow.SourceDocumentItemId,
                    pickListItemId: pickRow.Id);

                var addedRow = dn.Items[^1];
                addedRow.WarehouseId = pickRow.WarehouseId;
                addedRow.BatchId = pickRow.BatchId;
            }
        }

        if (dn.Items.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        await dnRepo.InsertAsync(dn, autoSave: true);
        return dn.Id;
    }

    /// <summary>
    /// Creates Stock Reservation Entries for Sales Order Items against this Pick List.
    /// Per ERPNext PR #59134: bundle components reserve against their Packed Item,
    /// because the bundle itself is a non-stock Sales Order Item and cannot hold reserved stock.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Submit)]
    [Volo.Abp.Uow.UnitOfWork]
    public async Task<PickListDto> CreateStockReservationEntriesAsync(Guid id)
    {
        var pl = (await _repository.WithDetailsAsync()).First(p => p.Id == id);

        if (pl.Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion)
                .WithData("detail", "Pick List must be submitted to create stock reservations.");

        if (!pl.SalesOrderId.HasValue)
            throw new BusinessException("MyERP:01007")
                .WithData("documentType", "Pick List must be linked to a Sales Order to reserve stock");

        var sreManager = LazyServiceProvider.LazyGetRequiredService<StockReservationManager>();

        foreach (var item in pl.Items)
        {
            var qtyToReserve = item.Qty - item.StockReservedQty;
            if (qtyToReserve <= 0) continue;

            // Per PR #59134: product_bundle_item or sales_order_item
            var voucherDetailId = item.ProductBundleItemId ?? item.SourceDocumentItemId;

            await sreManager.ReserveStockFromPickListAsync(
                item.ItemId,
                item.WarehouseId,
                pl.CompanyId,
                qtyToReserve,
                voucherType: "SalesOrder",
                voucherId: pl.SalesOrderId.Value,
                fromVoucherType: "Pick List",
                fromVoucherId: pl.Id,
                batchId: item.BatchId,
                voucherDetailId: voucherDetailId,
                fromVoucherDetailId: item.Id,
                tenantId: pl.TenantId);

            item.SetStockReservedQty(item.StockReservedQty + qtyToReserve);
        }

        await _repository.UpdateAsync(pl);
        return ObjectMapper.Map<PickList, PickListDto>(pl);
    }

    /// <summary>
    /// Cancels stock reservations originating from this Pick List (per ERPNext PR #59134).
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Cancel)]
    [Volo.Abp.Uow.UnitOfWork]
    public async Task<PickListDto> CancelStockReservationEntriesAsync(Guid id)
    {
        var pl = (await _repository.WithDetailsAsync()).First(p => p.Id == id);

        if (pl.Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Pick List must be submitted to cancel its stock reservations.");

        var sreManager = LazyServiceProvider.LazyGetRequiredService<StockReservationManager>();
        await sreManager.CancelReservationsFromVoucherAsync("Pick List", pl.Id);

        foreach (var item in pl.Items)
        {
            item.SetStockReservedQty(0m);
        }

        await _repository.UpdateAsync(pl);
        return ObjectMapper.Map<PickList, PickListDto>(pl);
    }
}
