using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.DomainServices;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Settings;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;

namespace MyERP.Inventory;

public class ItemAppService :
    CrudAppService<
        Item,
        ItemDto,
        Guid,
        GetItemListDto,
        CreateUpdateItemDto>,
    IItemAppService
{
    public ItemAppService(IRepository<Item, Guid> repository)
        : base(repository)
    {
        GetPolicyName = MyERPPermissions.Items.Default;
        GetListPolicyName = MyERPPermissions.Items.Default;
        CreatePolicyName = MyERPPermissions.Items.Create;
        UpdatePolicyName = MyERPPermissions.Items.Edit;
        DeletePolicyName = MyERPPermissions.Items.Delete;
    }

    public override async Task<ItemDto> CreateAsync(CreateUpdateItemDto input)
    {
        await ValidateDefaultUomsAsync(Guid.Empty, input);
        await PopulateItemGroupDefaultsSnapshotOnCreateAsync(input);
        await ValidateItemDefaultReferencesAsync(input);
        var created = await base.CreateAsync(input);
        await EnsureItemDefaultSnapshotFromGroupAsync(created.Id, input);
        if (input.StandardSellingPrice > 0)
        {
            await TryCreateStandardSellingItemPriceAsync(created.Id, input.CompanyId);
        }
        return await GetAsync(created.Id);
    }

    /// <summary>
    /// Copies complete defaults from the selected Item Group into the new Item at creation time
    /// per ERPNext commit e563af5dc1, so subsequent edits to Item Group defaults do not retroactively
    /// alter existing items' snapshotted defaults while empty fields still inherit via resolution.
    /// </summary>
    private async Task PopulateItemGroupDefaultsSnapshotOnCreateAsync(CreateUpdateItemDto input)
    {
        var group = await ResolveItemGroupForInputAsync(input);
        if (group == null)
            return;

        input.ItemGroupId ??= group.Id;
        if (string.IsNullOrWhiteSpace(input.ItemGroup))
        {
            input.ItemGroup = group.Name;
        }

        input.DefaultWarehouseId ??= group.DefaultWarehouseId;
        input.DefaultIncomeAccountId ??= group.DefaultIncomeAccountId;
        input.DefaultExpenseAccountId ??= group.DefaultExpenseAccountId;
        input.DefaultInventoryAccountId ??= group.DefaultInventoryAccountId;

        if (group.DefaultSupplierId.HasValue
            && !input.Suppliers.Any(s => s.SupplierId == group.DefaultSupplierId.Value))
        {
            input.Suppliers.Add(new CreateItemSupplierDto
            {
                SupplierId = group.DefaultSupplierId.Value
            });
        }
    }

    private async Task EnsureItemDefaultSnapshotFromGroupAsync(Guid itemId, CreateUpdateItemDto input)
    {
        if (input.CompanyId == Guid.Empty)
            return;

        var group = await ResolveItemGroupForInputAsync(input);
        if (group == null)
            return;

        var hasAnyGroupDefault = group.DefaultWarehouseId.HasValue
            || group.DefaultIncomeAccountId.HasValue
            || group.DefaultExpenseAccountId.HasValue
            || group.DefaultSupplierId.HasValue;
        if (!hasAnyGroupDefault)
            return;

        var itemDefaultRepo = LazyServiceProvider?.LazyGetService<IRepository<ItemDefault, Guid>>();
        if (itemDefaultRepo == null)
            return;

        var existingQuery = await itemDefaultRepo.GetQueryableAsync();
        if (existingQuery != null && existingQuery.Any(d => d.ItemId == itemId && d.CompanyId == input.CompanyId))
            return;

        var snapshot = new ItemDefault(GuidGenerator.Create(), itemId, input.CompanyId, CurrentTenant.Id)
        {
            DefaultWarehouseId = input.DefaultWarehouseId ?? group.DefaultWarehouseId,
            IncomeAccountId = input.DefaultIncomeAccountId ?? group.DefaultIncomeAccountId,
            ExpenseAccountId = input.DefaultExpenseAccountId ?? group.DefaultExpenseAccountId,
            DefaultSupplierId = group.DefaultSupplierId
        };
        await itemDefaultRepo.InsertAsync(snapshot);
    }

    private async Task<ItemGroup?> ResolveItemGroupForInputAsync(CreateUpdateItemDto input)
    {
        var groupRepo = LazyServiceProvider?.LazyGetService<IRepository<ItemGroup, Guid>>();
        if (groupRepo == null)
            return null;

        if (input.ItemGroupId.HasValue && input.ItemGroupId.Value != Guid.Empty)
        {
            return await groupRepo.FindAsync(input.ItemGroupId.Value);
        }

        if (!string.IsNullOrWhiteSpace(input.ItemGroup))
        {
            var query = await groupRepo.GetQueryableAsync();
            return query?.FirstOrDefault(g => g.Name == input.ItemGroup);
        }

        return null;
    }

    /// <summary>
    /// Override UpdateAsync to prevent deactivation of items in active orders.
    /// Per DO-NOT: "Show disabled/variant-template/expired items in link field queries"
    /// </summary>
    public override async Task<ItemDto> UpdateAsync(Guid id, CreateUpdateItemDto input)
    {
        await ValidateDefaultUomsAsync(id, input);
        await ValidateItemDefaultReferencesAsync(input);
        var existing = await Repository.GetAsync(id);

        // If changing default Unit of Measure (Stock UOM), validate no transactions or active documents exist (ERPNext PR #60318 / commit 56d058f26c)
        if (!string.Equals(existing.Uom, input.Uom, StringComparison.OrdinalIgnoreCase))
        {
            await ValidateCanChangeStockUomAsync(id, existing.ItemCode);
        }

        // If toggling MaintainStock (is_stock_item), validate per ERPNext PR #60318 & PR #72719:
        // - Always block if non-cancelled Stock Ledger Entries exist.
        // - Turning OFF MaintainStock checks open Bin quantities instead of blocking on non-stock orders/invoices.
        // - Turning ON MaintainStock checks active SO/PO/MR/WO/BOM links.
        if (existing.MaintainStock != input.MaintainStock)
        {
            await ValidateCanChangeMaintainStockAsync(id, existing.ItemCode, input.MaintainStock);
        }

        // If deactivating (was active → now inactive), validate no active orders use this item
        if (existing.IsActive && !input.IsActive)
        {
            await ValidateCanDeactivateAsync(id);
        }

        // If unsetting HasSerialNo, validate no active serial numbers or bundles exist (ERPNext PR #56773)
        if (existing.HasSerialNo && !input.HasSerialNo)
        {
            var serialRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SerialNo, Guid>>();
            var serialQuery = await serialRepo.GetQueryableAsync();
            var hasActiveSerials = serialQuery.Any(s => s.ItemId == id && s.Status == SerialNoStatus.Active);
            if (hasActiveSerials)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot change Item {existing.ItemName} from serialized to non-serialized because active serial numbers exist for it. Please delete or cancel them first.");
            }

            var bundleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SerialAndBatchBundle, Guid>>();
            var bundleQuery = await bundleRepo.GetQueryableAsync();
            var hasBundles = bundleQuery.Any(b => b.ItemId == id && !b.IsCancelled);
            if (hasBundles)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot change Item {existing.ItemName} from serialized to non-serialized because a Serial and Batch Bundle exists for it. Please delete or cancel the Serial and Batch Bundle first.");
            }
        }

        // Per ERPNext restricted_fields (commit 8ad6e49938 & item.py validate_cant_change_item_restricted_fields):
        // lock HasBatchNo (both directions) and enabling HasSerialNo once non-cancelled stock transactions exist.
        if (existing.HasBatchNo != input.HasBatchNo || (!existing.HasSerialNo && input.HasSerialNo))
        {
            var sleRepoForFlags = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
            var sleQueryForFlags = await sleRepoForFlags.GetQueryableAsync();
            var hasActiveSles = sleQueryForFlags.Any(s => s.ItemId == id && !s.IsCancelled);
            if (hasActiveSles)
            {
                if (existing.HasBatchNo != input.HasBatchNo)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Cannot change 'Has Batch No' for Item {existing.ItemName} because stock transactions already exist.");
                }
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Cannot enable 'Has Serial No' for Item {existing.ItemName} because stock transactions already exist.");
            }
        }

        // MapToEntity assigns ValuationMethod directly (shared with CreateAsync, which has no
        // prior stock history to protect) — for an update, route a real change through the
        // domain guard first so StandardCost lock / WeightedAverage-to-FIFO restrictions still
        // apply once the item has stock ledger entries, instead of being silently bypassed.
        if (existing.ValuationMethod != input.ValuationMethod)
        {
            var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
            var sleQuery = await sleRepo.GetQueryableAsync();
            var hasStockLedgerEntries = sleQuery.Any(s => s.ItemId == id);
            existing.SetValuationMethod(input.ValuationMethod, hasStockLedgerEntries);
        }

        var previousItemCode = existing.ItemCode;
        var updated = await base.UpdateAsync(id, input);
        if (!string.Equals(previousItemCode, input.ItemCode, StringComparison.Ordinal))
        {
            var leadTimeRepo = LazyServiceProvider?.LazyGetService<IRepository<ItemLeadTime, Guid>>();
            if (leadTimeRepo != null)
            {
                var ltQuery = await leadTimeRepo.GetQueryableAsync();
                var leadTime = ltQuery?.FirstOrDefault(lt => lt.ItemId == id);
                leadTime?.SyncOnItemRename(input.ItemCode);
            }
        }
        if (input.StandardSellingPrice > 0)
        {
            await TryCreateStandardSellingItemPriceAsync(id, input.CompanyId);
        }
        return updated;
    }

    private async Task TryCreateStandardSellingItemPriceAsync(Guid itemId, Guid companyId)
    {
        var autoInsertService = LazyServiceProvider?.LazyGetService<DomainServices.ItemPriceAutoInsertService>();
        var priceListRepo = LazyServiceProvider?.LazyGetService<IRepository<PriceList, Guid>>();
        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<Company, Guid>>();
        if (autoInsertService == null || priceListRepo == null || companyRepo == null)
            return;

        var item = await Repository.FindAsync(itemId);
        if (item == null || item.HasVariants || (item.StandardSellingPrice ?? 0m) <= 0m)
            return;

        var company = await companyRepo.FindAsync(companyId);
        var defaultCurrency = company?.CurrencyCode ?? "MYR";

        Guid? defaultPriceListId = null;
        var itemDefaultRepo = LazyServiceProvider?.LazyGetService<IRepository<ItemDefault, Guid>>();
        if (itemDefaultRepo != null)
        {
            var idQuery = await itemDefaultRepo.GetQueryableAsync();
            defaultPriceListId = idQuery
                .Where(d => d.ItemId == itemId && d.CompanyId == companyId && d.DefaultPriceListId.HasValue)
                .Select(d => d.DefaultPriceListId)
                .FirstOrDefault();
        }

        var plQuery = await priceListRepo.GetQueryableAsync();
        PriceList? priceList = null;
        if (defaultPriceListId.HasValue)
        {
            var candidate = plQuery.FirstOrDefault(pl => pl.Id == defaultPriceListId.Value && pl.IsSelling && pl.IsActive);
            if (candidate != null)
                priceList = candidate;
        }

        priceList ??= plQuery
            .Where(pl => pl.IsSelling && pl.IsActive && (!pl.CompanyId.HasValue || pl.CompanyId == companyId))
            .OrderByDescending(pl => pl.CompanyId == companyId)
            .ThenByDescending(pl => pl.IsDefault)
            .ThenByDescending(pl => pl.Name == "Standard Selling")
            .FirstOrDefault();

        if (priceList == null)
            return;

        decimal? exchangeRate = 1m;
        if (!string.Equals(priceList.CurrencyCode, defaultCurrency, StringComparison.OrdinalIgnoreCase))
        {
            exchangeRate = null;
            var fxRepo = LazyServiceProvider?.LazyGetService<IRepository<Accounting.Entities.CurrencyExchange, Guid>>();
            if (fxRepo != null)
            {
                var fxQuery = await fxRepo.GetQueryableAsync();
                var today = DateTime.UtcNow.Date;
                var direct = fxQuery
                    .Where(e => e.FromCurrency == priceList.CurrencyCode && e.ToCurrency == defaultCurrency && e.Date <= today)
                    .OrderByDescending(e => e.Date)
                    .FirstOrDefault();
                if (direct != null && direct.ExchangeRate > 0m)
                {
                    exchangeRate = direct.ExchangeRate;
                }
                else
                {
                    var reverse = fxQuery
                        .Where(e => e.FromCurrency == defaultCurrency && e.ToCurrency == priceList.CurrencyCode && e.Date <= today)
                        .OrderByDescending(e => e.Date)
                        .FirstOrDefault();
                    if (reverse != null && reverse.ExchangeRate > 0m)
                    {
                        exchangeRate = 1m / reverse.ExchangeRate;
                    }
                }
            }
        }

        await autoInsertService.EnsureStandardSellingPriceAsync(item, defaultCurrency, priceList, exchangeRate);
    }

    private async Task ValidateCanDeactivateAsync(Guid itemId)
    {
        // Check SO items in active status (not Draft/Cancelled/Completed)
        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        var soQuery = await soRepo.GetQueryableAsync();
        var hasActiveSO = soQuery.Any(so =>
            so.Items.Any(i => i.ItemId == itemId)
            && so.Status != DocumentStatus.Draft
            && so.Status != DocumentStatus.Cancelled
            && so.Status != DocumentStatus.Completed);

        if (hasActiveSO)
        {
            throw new BusinessException("MyERP:05017")
                .WithData("itemId", itemId)
                .WithData("reason", "Item is used in active Sales Orders.");
        }

        // Check PO items in active status
        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
        var poQuery = await poRepo.GetQueryableAsync();
        var hasActivePO = poQuery.Any(po =>
            po.Items.Any(i => i.ItemId == itemId)
            && po.Status != DocumentStatus.Draft
            && po.Status != DocumentStatus.Cancelled
            && po.Status != DocumentStatus.Completed);

        if (hasActivePO)
        {
            throw new BusinessException("MyERP:05017")
                .WithData("itemId", itemId)
                .WithData("reason", "Item is used in active Purchase Orders.");
        }

        // Check MR items in active status (PR #60318 / commit 56d058f26c)
        var mrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaterialRequest, Guid>>();
        var mrQuery = await mrRepo.GetQueryableAsync();
        var hasActiveMR = mrQuery.Any(mr =>
            mr.Items.Any(i => i.ItemId == itemId)
            && mr.Status != DocumentStatus.Draft
            && mr.Status != DocumentStatus.Cancelled
            && mr.Status != DocumentStatus.Completed);

        if (hasActiveMR)
        {
            throw new BusinessException("MyERP:05017")
                .WithData("itemId", itemId)
                .WithData("reason", "Item is used in active Material Requests.");
        }

        // Check Work Orders in active status (PR #60318 / commit 56d058f26c)
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var woQuery = await woRepo.GetQueryableAsync();
        var hasActiveWO = woQuery.Any(wo =>
            (wo.ItemId == itemId || wo.RequiredItems.Any(i => i.ItemId == itemId))
            && wo.Status != WorkOrderStatus.Draft
            && wo.Status != WorkOrderStatus.Cancelled
            && wo.Status != WorkOrderStatus.Completed
            && wo.Status != WorkOrderStatus.Stopped);

        if (hasActiveWO)
        {
            throw new BusinessException("MyERP:05017")
                .WithData("itemId", itemId)
                .WithData("reason", "Item is used in active Work Orders.");
        }
    }

    private async Task ValidateCanChangeStockUomAsync(Guid itemId, string itemCode)
    {
        // Check for existing Stock Ledger Entries
        var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
        var sleQuery = await sleRepo.GetQueryableAsync();
        // Cancelled ledger entries are ignored (ERPNext commit c2238b0218 / PR #62160)
        var hasSle = sleQuery.Any(s => s.ItemId == itemId && !s.IsCancelled);
        if (hasSle)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeStockUom)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Default Unit of Measure cannot be changed because stock transactions already exist for this item.");
        }

        // Check for Bin quantities (actual, ordered, planned, reserved, indented)
        var binRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Bin, Guid>>();
        var binQuery = await binRepo.GetQueryableAsync();
        var hasActiveBin = binQuery.Any(b => b.ItemId == itemId && (
            b.ActualQty != 0 ||
            b.OrderedQty > 0 ||
            b.PlannedQty > 0 ||
            b.ReservedQty > 0 ||
            b.IndentedQty > 0 ||
            b.ReservedQtyForProduction > 0 ||
            b.ReservedQtyForSubContract > 0 ||
            b.ReservedQtyForProductionPlan > 0
        ));
        if (hasActiveBin)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeStockUom)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Default Unit of Measure cannot be changed because reserved, ordered, indented, planned, or actual quantities exist in stock bins.");
        }

        // Check active Sales Orders
        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        var soQuery = await soRepo.GetQueryableAsync();
        var hasActiveSo = soQuery.Any(so =>
            so.Items.Any(i => i.ItemId == itemId)
            && so.Status != DocumentStatus.Draft
            && so.Status != DocumentStatus.Cancelled
            && so.Status != DocumentStatus.Completed);
        if (hasActiveSo)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeStockUom)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Default Unit of Measure cannot be changed because active Sales Orders exist for this item.");
        }

        // Check active Purchase Orders
        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
        var poQuery = await poRepo.GetQueryableAsync();
        var hasActivePo = poQuery.Any(po =>
            po.Items.Any(i => i.ItemId == itemId)
            && po.Status != DocumentStatus.Draft
            && po.Status != DocumentStatus.Cancelled
            && po.Status != DocumentStatus.Completed);
        if (hasActivePo)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeStockUom)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Default Unit of Measure cannot be changed because active Purchase Orders exist for this item.");
        }

        // Check active Material Requests
        var mrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaterialRequest, Guid>>();
        var mrQuery = await mrRepo.GetQueryableAsync();
        var hasActiveMr = mrQuery.Any(mr =>
            mr.Items.Any(i => i.ItemId == itemId)
            && mr.Status != DocumentStatus.Draft
            && mr.Status != DocumentStatus.Cancelled
            && mr.Status != DocumentStatus.Completed);
        if (hasActiveMr)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeStockUom)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Default Unit of Measure cannot be changed because active Material Requests exist for this item.");
        }

        // Check active Work Orders (ERPNext PR #60318 / commit 56d058f26c)
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var woQuery = await woRepo.GetQueryableAsync();
        var hasActiveWo = woQuery.Any(wo =>
            (wo.ItemId == itemId || wo.RequiredItems.Any(i => i.ItemId == itemId))
            && wo.Status != WorkOrderStatus.Draft
            && wo.Status != WorkOrderStatus.Cancelled
            && wo.Status != WorkOrderStatus.Completed
            && wo.Status != WorkOrderStatus.Stopped);
        if (hasActiveWo)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeStockUom)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Default Unit of Measure cannot be changed because active Work Orders exist for this item.");
        }

        // Check active BOMs
        var bomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>();
        var bomQuery = await bomRepo.GetQueryableAsync();
        var hasActiveBom = bomQuery.Any(bom =>
            (bom.ItemId == itemId || bom.Items.Any(i => i.ItemId == itemId))
            && bom.IsActive);
        if (hasActiveBom)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeStockUom)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Default Unit of Measure cannot be changed because active Bill of Materials exist for this item.");
        }
    }

    private async Task ValidateCanChangeMaintainStockAsync(Guid itemId, string itemCode, bool newMaintainStock)
    {
        // Check for existing non-cancelled Stock Ledger Entries (ERPNext PR #72719)
        var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
        var sleQuery = await sleRepo.GetQueryableAsync();
        var hasSle = sleQuery.Any(s => s.ItemId == itemId && !s.IsCancelled);
        if (hasSle)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeMaintainStock)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Cannot change Maintain Stock because stock transactions already exist for this item.");
        }

        // Per ERPNext PR #72719: when turning OFF Maintain Stock, check open Bin quantities
        // (reserved/ordered/indented/planned/production/subcontract/PP) rather than blocking on
        // orders or non-stock invoices that hold no open stock quantities.
        if (!newMaintainStock)
        {
            var binRepo = LazyServiceProvider?.LazyGetService<IRepository<Bin, Guid>>();
            if (binRepo != null)
            {
                var binQuery = await binRepo.GetQueryableAsync();
                var openBin = binQuery?.FirstOrDefault(b =>
                    b.ItemId == itemId
                    && (b.ReservedQty != 0m
                        || b.OrderedQty != 0m
                        || b.IndentedQty != 0m
                        || b.PlannedQty != 0m
                        || b.ReservedQtyForProduction != 0m
                        || b.ReservedQtyForSubContract != 0m
                        || b.ReservedQtyForProductionPlan != 0m));

                if (openBin != null)
                {
                    var openParts = new List<string>();
                    if (openBin.ReservedQty != 0m) openParts.Add($"Reserved Qty: {openBin.ReservedQty:G29}");
                    if (openBin.OrderedQty != 0m) openParts.Add($"Ordered Qty: {openBin.OrderedQty:G29}");
                    if (openBin.IndentedQty != 0m) openParts.Add($"Requested Qty: {openBin.IndentedQty:G29}");
                    if (openBin.PlannedQty != 0m) openParts.Add($"Planned Qty: {openBin.PlannedQty:G29}");
                    if (openBin.ReservedQtyForProduction != 0m) openParts.Add($"Reserved Qty for Production: {openBin.ReservedQtyForProduction:G29}");
                    if (openBin.ReservedQtyForSubContract != 0m) openParts.Add($"Reserved Qty for Subcontract: {openBin.ReservedQtyForSubContract:G29}");
                    if (openBin.ReservedQtyForProductionPlan != 0m) openParts.Add($"Reserved Qty for Production Plan: {openBin.ReservedQtyForProductionPlan:G29}");

                    throw new BusinessException(MyERPDomainErrorCodes.CannotChangeMaintainStock)
                        .WithData("item", itemCode)
                        .WithData("itemId", itemId)
                        .WithData("warehouseId", openBin.WarehouseId)
                        .WithData("reason", $"Cannot disable Maintain Stock for Item {itemCode} because warehouse has open quantities ({string.Join(", ", openParts)}). Complete, close or cancel the transactions that hold them first.");
                }
            }

            return;
        }

        // Turning ON Maintain Stock: check active Sales Orders, Purchase Orders, MRs, WOs, BOMs
        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesOrder, Guid>>();
        var soQuery = await soRepo.GetQueryableAsync();
        var hasActiveSo = soQuery.Any(so =>
            so.Items.Any(i => i.ItemId == itemId)
            && so.Status != DocumentStatus.Draft
            && so.Status != DocumentStatus.Cancelled
            && so.Status != DocumentStatus.Completed);
        if (hasActiveSo)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeMaintainStock)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Cannot change Maintain Stock because active Sales Orders exist for this item.");
        }

        // Check active Purchase Orders
        var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
        var poQuery = await poRepo.GetQueryableAsync();
        var hasActivePo = poQuery.Any(po =>
            po.Items.Any(i => i.ItemId == itemId)
            && po.Status != DocumentStatus.Draft
            && po.Status != DocumentStatus.Cancelled
            && po.Status != DocumentStatus.Completed);
        if (hasActivePo)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeMaintainStock)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Cannot change Maintain Stock because active Purchase Orders exist for this item.");
        }

        // Check active Material Requests
        var mrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MaterialRequest, Guid>>();
        var mrQuery = await mrRepo.GetQueryableAsync();
        var hasActiveMr = mrQuery.Any(mr =>
            mr.Items.Any(i => i.ItemId == itemId)
            && mr.Status != DocumentStatus.Draft
            && mr.Status != DocumentStatus.Cancelled
            && mr.Status != DocumentStatus.Completed);
        if (hasActiveMr)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeMaintainStock)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Cannot change Maintain Stock because active Material Requests exist for this item.");
        }

        // Check active Work Orders (ERPNext PR #60318 / commit 56d058f26c)
        var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<WorkOrder, Guid>>();
        var woQuery = await woRepo.GetQueryableAsync();
        var hasActiveWo = woQuery.Any(wo =>
            (wo.ItemId == itemId || wo.RequiredItems.Any(i => i.ItemId == itemId))
            && wo.Status != WorkOrderStatus.Draft
            && wo.Status != WorkOrderStatus.Cancelled
            && wo.Status != WorkOrderStatus.Completed
            && wo.Status != WorkOrderStatus.Stopped);
        if (hasActiveWo)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeMaintainStock)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Cannot change Maintain Stock because active Work Orders exist for this item.");
        }

        // Check active BOMs
        var bomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>();
        var bomQuery = await bomRepo.GetQueryableAsync();
        var hasActiveBom = bomQuery.Any(bom =>
            (bom.ItemId == itemId || bom.Items.Any(i => i.ItemId == itemId))
            && bom.IsActive);
        if (hasActiveBom)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotChangeMaintainStock)
                .WithData("item", itemCode)
                .WithData("itemId", itemId)
                .WithData("reason", "Cannot change Maintain Stock because active Bill of Materials exist for this item.");
        }
    }

    private async Task ValidateDefaultUomsAsync(Guid itemId, CreateUpdateItemDto input)
    {
        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Company, Guid>>();
        var company = await companyRepo.FindAsync(input.CompanyId);
        var globalSetting = await SettingProvider.IsTrueAsync(MyERPSettings.Stock.AllowUomWithConversionRateDefinedInItem);
        var isEnabled = (company?.AllowUomWithConversionRateDefinedInItem ?? false) || globalSetting;

        if (!isEnabled) return;

        var stockUom = input.Uom;
        var uomsToCheck = new List<string>();
        if (!string.IsNullOrWhiteSpace(input.SalesUom) && !string.Equals(input.SalesUom, stockUom, StringComparison.OrdinalIgnoreCase))
            uomsToCheck.Add(input.SalesUom);
        if (!string.IsNullOrWhiteSpace(input.PurchaseUom) && !string.Equals(input.PurchaseUom, stockUom, StringComparison.OrdinalIgnoreCase))
            uomsToCheck.Add(input.PurchaseUom);

        if (!uomsToCheck.Any()) return;

        var uomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<UomConversion, Guid>>();
        var query = await uomRepo.GetQueryableAsync();

        foreach (var uom in uomsToCheck)
        {
            var hasConversion = query.Any(c =>
                ((c.ItemId == itemId) || (input.VariantOfId.HasValue && c.ItemId == input.VariantOfId.Value))
                && ((string.Equals(c.FromUom, uom, StringComparison.OrdinalIgnoreCase) && string.Equals(c.ToUom, stockUom, StringComparison.OrdinalIgnoreCase) && c.ConversionFactor > 0)
                    || (string.Equals(c.FromUom, stockUom, StringComparison.OrdinalIgnoreCase) && string.Equals(c.ToUom, uom, StringComparison.OrdinalIgnoreCase) && c.ConversionFactor > 0)));

            if (!hasConversion)
            {
                throw new BusinessException(MyERPDomainErrorCodes.UomNotConfiguredForItem)
                    .WithData("uom", uom)
                    .WithData("item", input.ItemCode);
            }
        }
    }

    /// <summary>
    /// Override DeleteAsync to prevent deletion of items with stock ledger entries.
    /// Items with any stock history cannot be deleted (only deactivated).
    /// </summary>
    public override async Task DeleteAsync(Guid id)
    {
        // Check for stock ledger entries
        var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
        var sleQuery = await sleRepo.GetQueryableAsync();
        var hasStockHistory = sleQuery.Any(s => s.ItemId == id);

        if (hasStockHistory)
        {
            throw new BusinessException("MyERP:05018")
                .WithData("itemId", id)
                .WithData("reason", "Item has stock ledger history. Deactivate instead of deleting.");
        }

        // Check for active orders (same as deactivation)
        await ValidateCanDeactivateAsync(id);

        await base.DeleteAsync(id);
    }

    public override async Task<PagedResultDto<ItemDto>> GetListAsync(GetItemListDto input)
    {
        await CheckGetListPolicyAsync();

        var filter = input.Filter;
        var companyId = input.CompanyId;

        var queryable = await Repository.GetQueryableAsync();

        // Filter out restricted items that don't allow the specified company
        if (companyId.HasValue)
        {
            var restrictionRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.CompanyRestrictionEntry, Guid>>();
            var restrictionQuery = await restrictionRepo.GetQueryableAsync();
            var allowedItemIds = restrictionQuery
                .Where(r => r.ParentType == "Item" && r.CompanyId == companyId.Value)
                .Select(r => r.ParentId)
                .ToList();

            queryable = queryable.Where(i =>
                !i.RestrictToCompanies || allowedItemIds.Contains(i.Id));
        }

        if (companyId.HasValue)
        {
            queryable = queryable.Where(i => i.CompanyId == companyId.Value);
        }

        if (!string.IsNullOrWhiteSpace(input.ItemType) && Enum.TryParse<ItemType>(input.ItemType, true, out var itemType))
        {
            queryable = queryable.Where(i => i.ItemType == itemType);
        }

        if (input.HasVariants.HasValue)
        {
            queryable = queryable.Where(i => i.HasVariants == input.HasVariants.Value);
        }

        if (input.HasBatchNo.HasValue)
        {
            queryable = queryable.Where(i => i.HasBatchNo == input.HasBatchNo.Value);
        }

        if (input.HasSerialNo.HasValue)
        {
            queryable = queryable.Where(i => i.HasSerialNo == input.HasSerialNo.Value);
        }

        if (input.MaintainStock.HasValue)
        {
            queryable = queryable.Where(i => i.MaintainStock == input.MaintainStock.Value);
        }

        if (input.CustomerId.HasValue || input.SupplierId.HasValue)
        {
            var partyFilter = await GetPartySpecificItemFilterAsync(input.CustomerId, input.SupplierId);
            if (!partyFilter.IsEmpty)
            {
                queryable = queryable.Where(i =>
                    !partyFilter.ExcludedItemIds.Contains(i.Id)
                    && (!i.ItemGroupId.HasValue || !partyFilter.ExcludedItemGroupIds.Contains(i.ItemGroupId.Value))
                    && (i.Brand == null || !partyFilter.ExcludedBrandNames.Contains(i.Brand)));
            }
        }

        int totalCount;
        List<Item> items;

        if (!string.IsNullOrWhiteSpace(filter))
        {
            // Per ERPNext PR #65020 & PR #65117: fold accents, character widths, kana, and script digits
            // and match all whitespace-separated query tokens across code, name, and description.
            var tokens = ItemSearchNormalizationService.FoldText(filter.Trim())
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var candidates = queryable.OrderBy(i => i.ItemName).ToList();
            var matched = candidates
                .Where(i =>
                {
                    var foldedCode = ItemSearchNormalizationService.FoldText(i.ItemCode);
                    var foldedName = ItemSearchNormalizationService.FoldText(i.ItemName);
                    var foldedDesc = string.IsNullOrEmpty(i.Description)
                        ? string.Empty
                        : ItemSearchNormalizationService.FoldText(i.Description);

                    return tokens.All(t =>
                        foldedCode.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || foldedName.Contains(t, StringComparison.OrdinalIgnoreCase)
                        || foldedDesc.Contains(t, StringComparison.OrdinalIgnoreCase));
                })
                .ToList();

            totalCount = matched.Count;
            items = matched
                .Skip(input.SkipCount)
                .Take(input.MaxResultCount)
                .ToList();
        }
        else
        {
            totalCount = queryable.Count();
            items = queryable
                .OrderBy(i => i.ItemName)
                .Skip(input.SkipCount)
                .Take(input.MaxResultCount)
                .ToList();
        }

        var dtos = items.Select(ObjectMapper.Map<Item, ItemDto>).ToList();

        // Resolve stock levels from Bin
        var binRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Bin, Guid>>();
        var binQuery = await binRepo.GetQueryableAsync();
        var itemIds = items.Select(i => i.Id).ToList();
        var stockByItem = binQuery
            .Where(b => itemIds.Contains(b.ItemId))
            .GroupBy(b => b.ItemId)
            .Select(g => new { ItemId = g.Key, TotalQty = g.Sum(b => b.ActualQty) })
            .ToDictionary(x => x.ItemId, x => x.TotalQty);

        foreach (var dto in dtos)
        {
            if (stockByItem.TryGetValue(dto.Id, out var qty))
                dto.TotalStockQty = qty;
            dto.IsLowStock = dto.MaintainStock && dto.ReorderLevel > 0 && dto.TotalStockQty <= dto.ReorderLevel;
        }

        return new PagedResultDto<ItemDto>(totalCount, dtos);
    }

    private async Task<Sales.DomainServices.PartySpecificItemFilter> GetPartySpecificItemFilterAsync(Guid? customerId, Guid? supplierId)
    {
        var filterService = LazyServiceProvider.LazyGetRequiredService<Sales.DomainServices.PartySpecificItemFilterService>();

        if (customerId.HasValue)
        {
            var customerRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Customer, Guid>>();
            var customer = await customerRepo.FindAsync(customerId.Value);
            return await filterService.GetItemFilterAsync(
                Sales.PartySpecificItemPartyType.Customer, customerId.Value,
                Sales.PartySpecificItemPartyType.CustomerGroup, customer?.CustomerGroupId);
        }

        var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
        var supplier = await supplierRepo.FindAsync(supplierId!.Value);
        return await filterService.GetItemFilterAsync(
            Sales.PartySpecificItemPartyType.Supplier, supplierId.Value,
            Sales.PartySpecificItemPartyType.SupplierGroup, supplier?.SupplierGroupId);
    }

    protected override Item MapToEntity(CreateUpdateItemDto input)
    {
        var item = new Item(
            GuidGenerator.Create(), input.CompanyId,
            input.ItemCode, input.ItemName, input.ItemType, CurrentTenant.Id);
        MapToEntity(input, item);
        item.ValidateOpeningStockSettings(input.OpeningStock, input.SerialNoSeries);
        return item;
    }

    protected override void MapToEntity(CreateUpdateItemDto input, Item entity)
    {
        entity.SetItemCode(input.ItemCode);
        entity.SetItemName(input.ItemName);
        entity.Barcode = input.Barcode;
        entity.Description = input.Description;
        entity.ItemType = input.ItemType;
        entity.ItemGroup = input.ItemGroup;
        if (input.ItemGroupId.HasValue)
        {
            entity.ItemGroupId = input.ItemGroupId;
        }
        entity.Brand = input.Brand;
        entity.Uom = input.Uom;
        entity.SalesUom = input.SalesUom;
        entity.PurchaseUom = input.PurchaseUom;
        if (input.VariantOfId.HasValue)
        {
            entity.VariantOfId = input.VariantOfId.Value;
        }
        entity.ValuationMethod = input.ValuationMethod;
        entity.StandardSellingPrice = input.StandardSellingPrice;
        entity.StandardBuyingPrice = input.StandardBuyingPrice;
        entity.TaxCategoryId = input.TaxCategoryId;
        entity.MaintainStock = input.MaintainStock;
        entity.HasSerialNo = input.HasSerialNo;
        entity.SerialNoSeries = input.SerialNoSeries;
        entity.HasBatchNo = input.HasBatchNo;
        entity.CreateNewBatch = input.CreateNewBatch;
        entity.BatchNumberSeries = input.BatchNumberSeries;
        entity.HasExpiryDate = input.HasExpiryDate;
        entity.ShelfLifeInDays = input.ShelfLifeInDays;
        entity.RetainSample = input.RetainSample;
        entity.SampleQuantity = input.SampleQuantity;
        entity.AllowNegativeStock = input.AllowNegativeStock;
        entity.DefaultIncomeAccountId = input.DefaultIncomeAccountId;
        entity.DefaultExpenseAccountId = input.DefaultExpenseAccountId;
        entity.DefaultInventoryAccountId = input.DefaultInventoryAccountId;
        entity.GrantCommission = input.GrantCommission;
        entity.MaxDiscount = input.MaxDiscount;
        entity.OverBillingAllowance = input.OverBillingAllowance;
        entity.IsActive = input.IsActive;
        entity.ReorderLevel = input.ReorderLevel;
        entity.ReorderQty = input.ReorderQty;
        entity.SafetyStock = input.SafetyStock;
        entity.DefaultWarehouseId = input.DefaultWarehouseId;
        entity.MinOrderQty = input.MinOrderQty;
        entity.InspectionRequiredBeforePurchase = input.InspectionRequiredBeforePurchase;
        entity.InspectionRequiredBeforeDelivery = input.InspectionRequiredBeforeDelivery;
        entity.LhdnClassificationCode = EInvoice.LhdnClassificationCodes.NormalizeAndValidate(input.LhdnClassificationCode);

        entity.ValidateBatchSettings();

        entity.Barcodes.Clear();
        foreach (var b in input.Barcodes)
        {
            entity.Barcodes.Add(new ItemBarcode(GuidGenerator.Create(), entity.Id, b.Barcode, b.BarcodeType, b.IsDefault));
        }

        entity.Suppliers.Clear();
        foreach (var s in input.Suppliers)
        {
            entity.Suppliers.Add(new ItemSupplier(GuidGenerator.Create(), entity.Id, s.SupplierId, s.SupplierPartNo));
        }

        entity.CustomerDetails.Clear();
        foreach (var c in input.CustomerDetails)
        {
            entity.CustomerDetails.Add(new ItemCustomerDetail(GuidGenerator.Create(), entity.Id, c.CustomerId, c.RefCode));
        }

        entity.Reorders.Clear();
        foreach (var r in input.Reorders)
        {
            entity.Reorders.Add(new ItemReorder(
                GuidGenerator.Create(), entity.Id, r.WarehouseId,
                r.WarehouseReorderLevel, r.WarehouseReorderQty, r.MaterialRequestType, r.WarehouseGroupId));
        }
    }

    /// <summary>
    /// Overridden to include the item's Barcodes child collection on the detail DTO
    /// (list view omits it — see MapToEntity/GetListAsync for the lean list projection).
    /// </summary>
    public override async Task<ItemDto> GetAsync(Guid id)
    {
        await CheckGetPolicyAsync();

        var item = await Repository.GetAsync(id);
        var dto = ObjectMapper.Map<Item, ItemDto>(item);
        dto.Barcodes = item.Barcodes
            .Select(b => new ItemBarcodeDto { Id = b.Id, Barcode = b.Barcode, BarcodeType = b.BarcodeType, IsDefault = b.IsDefault })
            .ToList();
        dto.Suppliers = item.Suppliers
            .Select(s => new ItemSupplierDto { Id = s.Id, SupplierId = s.SupplierId, SupplierPartNo = s.SupplierPartNo })
            .ToList();
        dto.CustomerDetails = item.CustomerDetails
            .Select(c => new ItemCustomerDetailDto { Id = c.Id, CustomerId = c.CustomerId, RefCode = c.RefCode })
            .ToList();
        dto.Reorders = item.Reorders
            .Select(r => new ItemReorderDto
            {
                Id = r.Id,
                WarehouseId = r.WarehouseId,
                WarehouseGroupId = r.WarehouseGroupId,
                WarehouseReorderLevel = r.WarehouseReorderLevel,
                WarehouseReorderQty = r.WarehouseReorderQty,
                MaterialRequestType = r.MaterialRequestType,
            })
            .ToList();
        return dto;
    }

    /// <summary>
    /// Create a variant item from a template item with specified attribute values.
    /// Per ERPNext: template items (HasVariants=true) define attributes,
    /// variants are concrete items with specific attribute values.
    /// </summary>
    [Authorize(MyERPPermissions.Items.Create)]
    public async Task<ItemDto> CreateVariantAsync(Guid templateItemId, CreateItemVariantDto input)
    {
        var variantService = LazyServiceProvider.LazyGetRequiredService<DomainServices.ItemVariantService>();

        // Validate attribute values against definitions (numeric range/increment, text value-set)
        var attributes = input.Attributes.Select(a => new DomainServices.VariantAttributeInput
        {
            AttributeId = a.AttributeId,
            Value = a.Value,
        }).ToList();
        await variantService.ValidateAttributeValuesAsync(attributes);

        // Create the variant (generates code, checks duplicates, copies template properties)
        var variant = await variantService.CreateVariantAsync(templateItemId, attributes);

        return ObjectMapper.Map<Item, ItemDto>(variant);
    }

    /// <summary>
    /// Get price history for an item — shows how buying/selling rates changed over time.
    /// Per ERPNext: Item Price records with valid_from dates create a pricing timeline.
    /// </summary>
    [Authorize(MyERPPermissions.Items.Default)]
    public async Task<List<ItemPriceHistoryDto>> GetPriceHistoryAsync(Guid itemId)
    {
        var priceRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ItemPrice, Guid>>();
        var priceQuery = await priceRepo.GetQueryableAsync();
        var priceListRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PriceList, Guid>>();
        var plQuery = await priceListRepo.GetQueryableAsync();

        var prices = priceQuery
            .Where(p => p.ItemId == itemId)
            .OrderByDescending(p => p.ValidFrom ?? p.CreationTime)
            .Take(50)
            .ToList();

        // Resolve price list names and selling/buying flags
        var plIds = prices.Select(p => p.PriceListId).Distinct().ToArray();
        var priceLists = plQuery
            .Where(pl => plIds.Contains(pl.Id))
            .ToDictionary(pl => pl.Id, pl => new { pl.Name, pl.IsSelling, pl.IsBuying });

        return prices.Select(p =>
        {
            var pl = priceLists.GetValueOrDefault(p.PriceListId);
            return new ItemPriceHistoryDto
            {
                Id = p.Id,
                PriceListName = pl?.Name,
                Rate = p.PriceListRate,
                Currency = p.CurrencyCode,
                ValidFrom = p.ValidFrom,
                ValidUpto = p.ValidUpto,
                IsSelling = pl?.IsSelling ?? false,
                IsBuying = pl?.IsBuying ?? false,
                PartyName = null, // Party resolution would need join to Customer/Supplier
                Uom = p.Uom,
                CreatedAt = p.CreationTime,
            };
        }).ToList();
    }

    /// <summary>
    /// Get recent stock movements for an item (last N SLE entries).
    /// Provides quick visibility into recent stock activity on the item detail page.
    /// </summary>
    [Authorize(MyERPPermissions.Items.Default)]
    public async Task<List<ItemStockMovementDto>> GetRecentMovementsAsync(Guid itemId, int maxCount = 20)
    {
        var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
        var sleQuery = await sleRepo.GetQueryableAsync();

        var entries = sleQuery
            .Where(s => s.ItemId == itemId)
            .OrderByDescending(s => s.PostingDate)
            .ThenByDescending(s => s.CreationTime)
            .Take(maxCount)
            .ToList();

        var warehouseRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
        var warehouseQuery = await warehouseRepo.GetQueryableAsync();
        var warehouseIds = entries.Select(e => e.WarehouseId).Distinct().ToArray();
        var warehouses = warehouseQuery
            .Where(w => warehouseIds.Contains(w.Id))
            .ToDictionary(w => w.Id, w => w.Name);

        return entries.Select(e => new ItemStockMovementDto
        {
            PostingDate = e.PostingDate,
            WarehouseName = warehouses.GetValueOrDefault(e.WarehouseId, ""),
            QuantityChange = e.QuantityChange,
            ValuationRate = e.ValuationRate,
            BalanceQty = e.BalanceQuantity,
            BalanceValue = e.BalanceValue,
            VoucherType = e.VoucherType ?? "",
            VoucherId = e.VoucherId,
        }).ToList();
    }

    /// <summary>
    /// Get BOM references that use this item as a raw material (Where Used).
    /// Per ERPNext: item_where_used report (gotcha #5934) — 8-query 2-section architecture.
    /// Returns BOMs where this item appears as component.
    /// </summary>
    [Authorize(MyERPPermissions.Items.Default)]
    public async Task<List<ItemWhereUsedDto>> GetWhereUsedAsync(Guid itemId)
    {
        var bomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Manufacturing.Entities.BillOfMaterials, Guid>>();
        var bomQuery = await bomRepo.GetQueryableAsync();

        // Find all active BOMs that contain this item as a raw material
        var boms = bomQuery
            .Where(b => b.IsActive && b.Items.Any(i => i.ItemId == itemId))
            .OrderBy(b => b.BomNumber)
            .Take(50)
            .ToList();

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var fgItemIds = boms.Select(b => b.ItemId).Distinct().ToArray();
        var itemQuery = await itemRepo.GetQueryableAsync();
        var fgItems = itemQuery
            .Where(i => fgItemIds.Contains(i.Id))
            .ToDictionary(i => i.Id, i => new { i.ItemCode, i.ItemName });

        return boms.Select(b =>
        {
            var bomItem = b.Items.First(i => i.ItemId == itemId);
            var fgItem = fgItems.GetValueOrDefault(b.ItemId);
            return new ItemWhereUsedDto
            {
                BomId = b.Id,
                BomNumber = b.BomNumber ?? "",
                FgItemCode = fgItem?.ItemCode ?? "",
                FgItemName = fgItem?.ItemName ?? "",
                QuantityPerUnit = b.Quantity > 0 ? bomItem.Quantity / b.Quantity : bomItem.Quantity,
                BomQuantity = b.Quantity,
            };
        }).ToList();
    }

    /// <summary>
    /// Get item variants for a template item.
    /// </summary>
    [Authorize(MyERPPermissions.Items.Default)]
    public async Task<List<ItemVariantDto>> GetVariantsAsync(Guid templateItemId)
    {
        var queryable = await Repository.GetQueryableAsync();
        var variants = queryable
            .Where(i => i.VariantOfId == templateItemId)
            .OrderBy(i => i.ItemCode)
            .ToList();

        return variants.Select(v => new ItemVariantDto
        {
            Id = v.Id,
            ItemCode = v.ItemCode,
            ItemName = v.ItemName,
            IsActive = v.IsActive,
            StandardSellingPrice = v.StandardSellingPrice,
            StandardBuyingPrice = v.StandardBuyingPrice,
        }).ToList();
    }

    /// <summary>
    /// Returns aggregate purchase/sales metrics for an item over the last 12 months.
    /// Per ERPNext: Item dashboard shows procurement vs sales activity for inventory planning.
    /// </summary>
    [Authorize(MyERPPermissions.Items.Default)]
    public async Task<ItemTransactionSummaryDto> GetTransactionSummaryAsync(Guid itemId, Guid? companyId = null)
    {
        var item = await Repository.GetAsync(itemId);
        var twelveMonthsAgo = DateTime.UtcNow.Date.AddMonths(-12);

        var result = new ItemTransactionSummaryDto
        {
            ItemId = item.Id,
            ItemCode = item.ItemCode,
            ItemName = item.ItemName,
            ReorderLevel = item.ReorderLevel,
        };

        // Purchase metrics from PO items
        var poItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseOrderItem, Guid>>();
        var poQuery = await poItemRepo.GetQueryableAsync();
        var poItems = poQuery.Where(i => i.ItemId == itemId).ToList();
        if (poItems.Count > 0)
        {
            var poIds = poItems.Select(i => i.PurchaseOrderId).Distinct().ToList();
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.PurchaseOrder, Guid>>();
            var poQ = await poRepo.GetQueryableAsync();
            var recentPos = poQ
                .Where(p => poIds.Contains(p.Id)
                    && p.OrderDate >= twelveMonthsAgo
                    && p.Status != Core.DocumentStatus.Draft
                    && p.Status != Core.DocumentStatus.Cancelled
                    && (companyId == null || p.CompanyId == companyId))
                .ToList();
            var poFxById = recentPos.ToDictionary(p => p.Id, p => p.ExchangeRate > 0 ? p.ExchangeRate : 1m);

            var recentPoItems = poItems.Where(i => poFxById.ContainsKey(i.PurchaseOrderId)).ToList();
            result.PurchaseOrderCount = recentPos.Count;
            result.TotalPurchasedQty = recentPoItems.Sum(i => i.Quantity);
            result.TotalPurchasedValue = recentPoItems.Sum(i => i.Quantity * i.UnitPrice * poFxById[i.PurchaseOrderId]);

            // Per ERPNext PR #47693 / commit c3b17024bd: skip free items (rate = 0)
            var paidPoItems = recentPoItems.Where(i => i.UnitPrice > 0).ToList();
            if (paidPoItems.Count > 0)
            {
                var latestPo = recentPos
                    .Where(p => paidPoItems.Any(i => i.PurchaseOrderId == p.Id))
                    .OrderByDescending(p => p.OrderDate)
                    .First();
                var latestPoItem = paidPoItems.FirstOrDefault(i => i.PurchaseOrderId == latestPo.Id);
                result.LastPurchaseRate = latestPoItem != null
                    ? latestPoItem.UnitPrice * poFxById[latestPo.Id]
                    : null;
                result.LastPurchaseDate = latestPo.OrderDate;
            }
        }

        // Sales metrics from SO items
        var soItemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrderItem, Guid>>();
        var soQuery = await soItemRepo.GetQueryableAsync();
        var soItems = soQuery.Where(i => i.ItemId == itemId).ToList();
        if (soItems.Count > 0)
        {
            var soIds = soItems.Select(i => i.SalesOrderId).Distinct().ToList();
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var soQ = await soRepo.GetQueryableAsync();
            var recentSos = soQ
                .Where(s => soIds.Contains(s.Id)
                    && s.OrderDate >= twelveMonthsAgo
                    && s.Status != Core.DocumentStatus.Draft
                    && s.Status != Core.DocumentStatus.Cancelled
                    && (companyId == null || s.CompanyId == companyId))
                .ToList();
            var soFxById = recentSos.ToDictionary(s => s.Id, s => s.ExchangeRate > 0 ? s.ExchangeRate : 1m);

            var recentSoItems = soItems.Where(i => soFxById.ContainsKey(i.SalesOrderId)).ToList();
            result.SalesOrderCount = recentSos.Count;
            result.TotalSoldQty = recentSoItems.Sum(i => i.Quantity);
            result.TotalSoldValue = recentSoItems.Sum(i => i.Quantity * i.UnitPrice * soFxById[i.SalesOrderId]);

            if (result.TotalSoldQty > 0)
            {
                result.AverageSellingRate = result.TotalSoldValue / result.TotalSoldQty;
                var latestSo = recentSos.OrderByDescending(s => s.OrderDate).First();
                result.LastSaleDate = latestSo.OrderDate;
            }
        }

        // Stock metrics from Bins
        var binRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Bin, Guid>>();
        var binQuery = await binRepo.GetQueryableAsync();
        var bins = binQuery.Where(b => b.ItemId == itemId).ToList();
        result.CurrentStock = bins.Sum(b => b.ActualQty);
        result.IsLowStock = item.ReorderLevel > 0 && result.CurrentStock <= item.ReorderLevel;

        // Days of stock remaining = current stock / avg daily consumption
        if (result.TotalSoldQty > 0)
        {
            var avgDailyConsumption = result.TotalSoldQty / 365m;
            result.DaysOfStockRemaining = avgDailyConsumption > 0
                ? (int)(result.CurrentStock / avgDailyConsumption)
                : 0;
        }

        return result;
    }

    /// <summary>
    /// Calculates suggested reorder levels for items based on actual consumption patterns.
    /// Per ERPNext Recommended Reorder Level report: avg_daily_consumption × lead_time_days.
    /// </summary>
    [Authorize(MyERPPermissions.Items.Default)]
    public async Task<List<ReorderSuggestionDto>> GetReorderSuggestionsAsync(Guid companyId, int lookbackDays = 90)
    {
        var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
        var binRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Bin, Guid>>();

        var cutoffDate = DateTime.UtcNow.Date.AddDays(-lookbackDays);
        var sleQuery = await sleRepo.GetQueryableAsync();

        // Get all outgoing stock movements (consumption) in the lookback period
        var outgoingSles = sleQuery
            .Where(s => s.PostingDateTime >= cutoffDate && !s.IsCancelled && s.QuantityChange < 0)
            .ToList();

        if (outgoingSles.Count == 0)
            return new List<ReorderSuggestionDto>();

        // Group consumption by item
        var consumptionByItem = outgoingSles
            .GroupBy(s => s.ItemId)
            .Select(g => new { ItemId = g.Key, TotalConsumed = Math.Abs(g.Sum(s => s.QuantityChange)) })
            .ToList();

        var itemIds = consumptionByItem.Select(c => c.ItemId).ToList();

        // Batch-load items and bins
        var itemQuery = await Repository.GetQueryableAsync();
        var items = itemQuery.Where(i => itemIds.Contains(i.Id) && i.IsActive && i.MaintainStock && i.CompanyId == companyId).ToList();
        var itemMap = items.ToDictionary(i => i.Id);

        var binQuery = await binRepo.GetQueryableAsync();
        var bins = binQuery.Where(b => itemIds.Contains(b.ItemId)).ToList();
        var stockByItem = bins.GroupBy(b => b.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(b => b.ActualQty));

        var suggestions = new List<ReorderSuggestionDto>();
        foreach (var consumption in consumptionByItem)
        {
            if (!itemMap.TryGetValue(consumption.ItemId, out var item))
                continue;

            var avgDailyConsumption = consumption.TotalConsumed / lookbackDays;
            var leadTimeDays = item.LeadTimeDays > 0 ? item.LeadTimeDays : 7; // default 7 days
            var suggestedReorderLevel = Math.Ceiling(avgDailyConsumption * leadTimeDays);
            var safetyStock = Math.Ceiling(avgDailyConsumption * 3); // 3-day safety buffer
            var suggestedReorderQty = Math.Ceiling(avgDailyConsumption * 30); // 30-day economic order qty

            stockByItem.TryGetValue(consumption.ItemId, out var currentStock);
            var daysOfStockRemaining = avgDailyConsumption > 0
                ? (int)(currentStock / avgDailyConsumption)
                : 999;

            suggestions.Add(new ReorderSuggestionDto
            {
                ItemId = item.Id,
                ItemCode = item.ItemCode,
                ItemName = item.ItemName,
                CurrentReorderLevel = item.ReorderLevel,
                SuggestedReorderLevel = suggestedReorderLevel,
                SuggestedReorderQty = suggestedReorderQty,
                SuggestedSafetyStock = safetyStock,
                AvgDailyConsumption = Math.Round(avgDailyConsumption, 2),
                CurrentStock = currentStock,
                DaysOfStockRemaining = daysOfStockRemaining,
                LeadTimeDays = leadTimeDays,
                IsUnderstocked = item.ReorderLevel > 0 && suggestedReorderLevel > item.ReorderLevel * 1.2m,
                IsOverstocked = daysOfStockRemaining > 90,
            });
        }

        return suggestions
            .OrderByDescending(s => s.IsUnderstocked)
            .ThenBy(s => s.DaysOfStockRemaining)
            .ToList();
    }

    private async Task ValidateItemDefaultReferencesAsync(CreateUpdateItemDto input)
    {
        if (LazyServiceProvider == null)
            return;

        if (input.DefaultWarehouseId.HasValue && input.DefaultWarehouseId.Value != Guid.Empty)
        {
            var whRepo = LazyServiceProvider.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var wh = await whRepo.FindAsync(input.DefaultWarehouseId.Value)
                    ?? (await whRepo.GetQueryableAsync())?.FirstOrDefault(w => w.Id == input.DefaultWarehouseId.Value);
                if (wh != null)
                {
                    if (input.CompanyId != Guid.Empty && wh.CompanyId != Guid.Empty && wh.CompanyId != input.CompanyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("warehouseCompany", wh.CompanyId)
                            .WithData("itemCompany", input.CompanyId);
                    }
                    if (wh.IsGroup)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock)
                            .WithData("warehouse", wh.Name);
                    }
                }
            }
        }

        var accountIds = new[]
        {
            input.DefaultIncomeAccountId ?? Guid.Empty,
            input.DefaultExpenseAccountId ?? Guid.Empty,
            input.DefaultInventoryAccountId ?? Guid.Empty,
        }.Where(id => id != Guid.Empty).Distinct().ToList();

        if (accountIds.Count > 0)
        {
            var accountRepo = LazyServiceProvider.LazyGetService<IRepository<Accounting.Entities.Account, Guid>>();
            if (accountRepo != null)
            {
                IQueryable<Accounting.Entities.Account>? queryable = null;
                foreach (var accountId in accountIds)
                {
                    var acc = await accountRepo.FindAsync(accountId);
                    if (acc == null)
                    {
                        queryable ??= await accountRepo.GetQueryableAsync();
                        acc = queryable?.FirstOrDefault(a => a.Id == accountId);
                    }
                    if (acc == null) continue;

                    if (input.CompanyId != Guid.Empty && acc.CompanyId != Guid.Empty && acc.CompanyId != input.CompanyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("accountCompany", acc.CompanyId)
                            .WithData("itemCompany", input.CompanyId);
                    }
                    if (acc.IsGroup)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                            .WithData("accountCode", acc.AccountCode)
                            .WithData("accountName", acc.AccountName);
                    }
                }
            }
        }
    }
}

