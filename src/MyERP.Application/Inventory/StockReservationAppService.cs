using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Settings;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;

namespace MyERP.Inventory;

/// <summary>
/// Application service for Stock Reservation Entry management.
/// Per DO-NOT: "Allow stock reservation beyond available qty (actual - already_reserved)"
/// Per DO-NOT: "Allow Stock Reservation Entry amendment (must cancel and recreate)"
/// </summary>
[Authorize(MyERPPermissions.StockEntries.Default)]
public class StockReservationAppService : ApplicationService, IStockReservationAppService
{
    private readonly IRepository<StockReservationEntry, Guid> _repository;
    private readonly ISettingProvider _settingProvider;

    public StockReservationAppService(
        IRepository<StockReservationEntry, Guid> repository,
        ISettingProvider settingProvider)
    {
        _repository = repository;
        _settingProvider = settingProvider;
    }

    public async Task<PagedResultDto<StockReservationEntryDto>> GetListAsync(GetStockReservationListDto input)
    {
        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(s => s.CompanyId == input.CompanyId.Value);
        if (input.ItemId.HasValue)
            query = query.Where(s => s.ItemId == input.ItemId.Value);
        if (input.WarehouseId.HasValue)
        {
            var whRepo = LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var allWarehouses = (await whRepo.GetQueryableAsync()).ToList();
                var targetWhIds = HierarchyTreeHelper.ExpandDescendantIds(
                    input.WarehouseId.Value, allWarehouses, w => w.Id, w => w.ParentWarehouseId);
                query = query.Where(s => targetWhIds.Contains(s.WarehouseId));
            }
            else
            {
                query = query.Where(s => s.WarehouseId == input.WarehouseId.Value);
            }
        }
        if (input.VoucherId.HasValue)
            query = query.Where(s => s.VoucherId == input.VoucherId.Value);
        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(s => s.Status == status);

        var totalCount = query.Count();
        var items = query.OrderByDescending(s => s.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<StockReservationEntryDto>(totalCount, items.Select(x => ObjectMapper.Map<StockReservationEntry, StockReservationEntryDto>(x)).ToList());
    }

    public async Task<StockReservationEntryDto> GetAsync(Guid id)
    {
        var sre = await _repository.GetAsync(id);
        return ObjectMapper.Map<StockReservationEntry, StockReservationEntryDto>(sre);
    }

    /// <summary>
    /// Creates and submits a stock reservation entry.
    /// Validates available stock before reserving.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Create)]
    public async Task<StockReservationEntryDto> CreateAsync(CreateStockReservationDto input)
    {
        if (input.ReservedQty <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "ReservedQty");
        }

        if (!await _settingProvider.IsTrueAsync(MyERPSettings.Stock.EnableStockReservation))
        {
            throw new BusinessException(MyERPDomainErrorCodes.StockReservationDisabled);
        }

        var itemValidation = LazyServiceProvider.LazyGetRequiredService<ItemTransactionValidationService>();
        await itemValidation.ValidateItemAsync(input.ItemId);

        // Validate warehouse belongs to company and is non-group (ERPNext PR #59647 / commit c7a9f069b7)
        var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
        var warehouse = await whRepo.GetAsync(input.WarehouseId);
        if (warehouse.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock)
                .WithData("warehouse", warehouse.Name);
        }
        if (warehouse.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("warehouseCompany", warehouse.CompanyId)
                .WithData("voucherCompany", input.CompanyId);
        }

        // Validate voucher detail belongs to voucher (ERPNext PR #59838 / commit ec3dbd2e37)
        if (input.VoucherDetailId.HasValue &&
            (string.Equals(input.VoucherType, "SalesOrder", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(input.VoucherType, "Sales Order", StringComparison.OrdinalIgnoreCase)))
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var so = await soRepo.GetAsync(input.VoucherId);
            var soItem = so.Items.FirstOrDefault(i => i.Id == input.VoucherDetailId.Value);
            if (soItem == null || soItem.ItemId != input.ItemId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.SalesOrderItemDoesNotBelongToOrder)
                    .WithData("itemId", input.VoucherDetailId.Value)
                    .WithData("orderNumber", so.OrderNumber);
            }
        }

        // Validate availability using domain service
        var reservationManager = LazyServiceProvider.LazyGetRequiredService<StockReservationManager>();
        await reservationManager.ValidateAvailabilityAsync(input.ItemId, input.WarehouseId, input.ReservedQty, input.BatchId);

        var sre = new StockReservationEntry(
            GuidGenerator.Create(), input.CompanyId, input.ItemId, input.WarehouseId,
            input.VoucherType, input.VoucherId, input.ReservedQty,
            voucherQty: input.ReservedQty, tenantId: CurrentTenant.Id)
        {
            VoucherDetailId = input.VoucherDetailId,
            BatchId = input.BatchId,
        };

        sre.Submit(); // Auto-submit on creation (per ERPNext pattern)
        await _repository.InsertAsync(sre);

        // Update Bin reserved qty
        var binService = LazyServiceProvider.LazyGetRequiredService<BinService>();
        await binService.UpdateReservedQtyAsync(input.ItemId, input.WarehouseId, input.ReservedQty, sre.TenantId);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "StockReservationEntry", sre.Id,
            "Submitted", sre.CompanyId,
            sre.Id.ToString()[..8], "Draft", "Submitted", CurrentUser.Id,
            $"Reserved {sre.ReservedQty} qty of item {sre.ItemId.ToString()[..8]} for {sre.VoucherType} {sre.VoucherId.ToString()[..8]}", CurrentTenant.Id));

        return ObjectMapper.Map<StockReservationEntry, StockReservationEntryDto>(sre);
    }

    /// <summary>
    /// Cancels a stock reservation entry and releases the reserved stock.
    /// Per DO-NOT: amendment is not allowed — must cancel and recreate.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Cancel)]
    public async Task<StockReservationEntryDto> CancelAsync(Guid id)
    {
        var sre = await _repository.GetAsync(id);

        var reservationManager = LazyServiceProvider.LazyGetRequiredService<StockReservationManager>();
        var woRepo = LazyServiceProvider.LazyGetService<IRepository<Manufacturing.Entities.WorkOrder, Guid>>();
        var scoRepo = LazyServiceProvider.LazyGetService<IRepository<Purchasing.Entities.SubcontractingOrder, Guid>>();
        await reservationManager.ValidateCanCancelAsync(sre, woRepo, scoRepo);

        var remainingReserved = sre.AvailableQty;
        sre.Cancel();
        await _repository.UpdateAsync(sre);

        // Release reserved qty from Bin
        if (remainingReserved > 0)
        {
            var binService = LazyServiceProvider.LazyGetRequiredService<BinService>();
            await binService.UpdateReservedQtyAsync(sre.ItemId, sre.WarehouseId, -remainingReserved, sre.TenantId);
        }

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "StockReservationEntry", sre.Id,
            "Cancelled", sre.CompanyId,
            sre.Id.ToString()[..8], "Submitted", "Cancelled", CurrentUser.Id,
            $"Cancelled reservation of {sre.ReservedQty} qty for item {sre.ItemId.ToString()[..8]}", CurrentTenant.Id));

        return ObjectMapper.Map<StockReservationEntry, StockReservationEntryDto>(sre);
    }

    /// <summary>
    /// Gets total reserved qty for an item at a warehouse.
    /// </summary>
    public async Task<decimal> GetReservedQtyAsync(Guid itemId, Guid warehouseId)
    {
        var reservationManager = LazyServiceProvider.LazyGetRequiredService<StockReservationManager>();
        return await reservationManager.GetReservedQtyAsync(itemId, warehouseId);
    }

    /// <summary>
    /// Cancels all active reservations for a Sales Order.
    /// Per ERPNext PR #71861 (<c>SalesOrder.cancel_stock_reservation_entries</c>), direct API callers must hold
    /// Sales Order write permission (<see cref="MyERPPermissions.SalesOrders.Edit"/>) in addition to reservation cancel permission.
    /// Internal order cancel/close flows call <see cref="StockReservationManager.CancelReservationsForOrderAsync"/> directly.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Cancel)]
    public async Task CancelForOrderAsync(Guid salesOrderId)
    {
        if (StockReservationManager.RequiresOrderWritePermissionForCancellation(isDirectUserCall: true))
        {
            await AuthorizationService.CheckAsync(MyERPPermissions.SalesOrders.Edit);
        }

        var reservationManager = LazyServiceProvider.LazyGetRequiredService<StockReservationManager>();
        await reservationManager.CancelReservationsForOrderAsync(salesOrderId);
    }
}
