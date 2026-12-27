using System;
using System.ComponentModel.DataAnnotations;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;
using MyERP.Settings;

namespace MyERP.Purchasing;

[Authorize(MyERPPermissions.PurchaseOrders.Default)]
public class SubcontractingAppService : ApplicationService, ISubcontractingAppService
{
    private readonly IRepository<SubcontractingOrder, Guid> _scoRepository;
    private readonly IRepository<SubcontractingReceipt, Guid> _scrRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly StockValuationService _stockValuationService;
    private readonly BinService _binService;

    public SubcontractingAppService(
        IRepository<SubcontractingOrder, Guid> scoRepository,
        IRepository<SubcontractingReceipt, Guid> scrRepository,
        IDocumentNumberGenerator numberGenerator,
        StockValuationService stockValuationService,
        BinService binService)
    {
        _scoRepository = scoRepository;
        _scrRepository = scrRepository;
        _numberGenerator = numberGenerator;
        _stockValuationService = stockValuationService;
        _binService = binService;
    }

    // === Subcontracting Order ===

    public async Task<SubcontractingOrderDto> GetOrderAsync(Guid id)
    {
        var sco = await _scoRepository.GetAsync(id, includeDetails: true);
        return ObjectMapper.Map<SubcontractingOrder, SubcontractingOrderDto>(sco);
    }

    public async Task<PagedResultDto<SubcontractingOrderDto>> GetOrderListAsync(GetScoListDto input)
    {
        var query = await _scoRepository.GetQueryableAsync();
        if (input.Status.HasValue)
            query = query.Where(s => s.Status == input.Status.Value);
        if (input.CompanyId.HasValue)
            query = query.Where(s => s.CompanyId == input.CompanyId.Value);

        var totalCount = query.Count();
        var items = query.OrderByDescending(s => s.OrderDate)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<SubcontractingOrderDto>(totalCount, items.Select(ObjectMapper.Map<SubcontractingOrder, SubcontractingOrderDto>).ToList());
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Create)]
    public async Task<SubcontractingOrderDto> CreateOrderAsync(CreateSubcontractingOrderDto input)
    {
        if (input.Items == null || !input.Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        var poManager = LazyServiceProvider.LazyGetRequiredService<Purchasing.DomainServices.PurchaseOrderManager>();
        await poManager.ValidateSupplierEligibilityAsync(input.SupplierId);

        var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
        var supplier = await supplierRepo.GetAsync(input.SupplierId);
        if (supplier.RepresentsCompanyId.HasValue && supplier.RepresentsCompanyId.Value == input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PartyCannotRepresentOwnCompany);
        }

        PurchaseOrder? po = null;
        if (input.PurchaseOrderId.HasValue)
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
            po = await poRepo.FindAsync(input.PurchaseOrderId.Value, includeDetails: true);
            if (po != null)
            {
                if (po.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("purchaseOrderCompany", po.CompanyId)
                        .WithData("orderCompany", input.CompanyId);
                }

                // Per ERPNext PR #59832: validate PO status, PerReceived, and closed PO item rows
                var scoManager = LazyServiceProvider.LazyGetRequiredService<DomainServices.SubcontractingManager>();
                scoManager.ValidateOrderAgainstPurchaseOrder(po, input.Items.Select(i => i.ItemId));
            }
        }

        // Per ERPNext PR #58965: Project is carried over from Purchase Order and cannot differ
        var projectId = input.ProjectId ?? po?.ProjectId;
        if (po != null && po.ProjectId.HasValue && input.ProjectId.HasValue && input.ProjectId.Value != po.ProjectId.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Subcontracting Order Project cannot differ from Purchase Order Project.");
        }

        await ValidateProjectsCompanyAsync(
            input.CompanyId,
            input.Items.Where(i => i.ProjectId.HasValue).Select(i => i.ProjectId!.Value)
                .Concat(projectId.HasValue ? new[] { projectId.Value } : Array.Empty<Guid>()));


        var warehouseIds = input.Items.Where(i => i.WarehouseId.HasValue).Select(i => i.WarehouseId!.Value).Distinct().ToList();
        if (warehouseIds.Count > 0)
        {
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
            var whQuery = await whRepo.GetQueryableAsync();
            var warehouses = whQuery.Where(w => warehouseIds.Contains(w.Id)).ToList();
            foreach (var wh in warehouses)
            {
                if (wh.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("warehouseCompany", wh.CompanyId)
                        .WithData("orderCompany", input.CompanyId);
                }
                // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
                if (wh.IsGroup)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Group warehouse '{wh.Name}' cannot be used in stock transactions.");
                }
            }
        }

        var itemIds = input.Items.Select(i => i.ItemId).ToArray();
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        await itemValidation.ValidateItemsForTransactionAsync(itemIds);

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var itemEntities = (await itemRepo.GetQueryableAsync()).Where(i => itemIds.Contains(i.Id)).ToList();
        var itemDict = itemEntities.ToDictionary(i => i.Id);

        var templateItemIds = itemEntities
            .Where(i => i.VariantOfId.HasValue)
            .Select(i => i.VariantOfId!.Value)
            .Distinct()
            .ToList();
        var templateDict = templateItemIds.Count > 0
            ? (await itemRepo.GetQueryableAsync()).Where(i => templateItemIds.Contains(i.Id)).ToDictionary(i => i.Id)
            : new Dictionary<Guid, Item>();

        var bomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Manufacturing.Entities.BillOfMaterials, Guid>>();
        var bomQueryable = await bomRepo.GetQueryableAsync();

        for (int i = 0; i < input.Items.Count; i++)
        {
            var item = input.Items[i];
            var itemEntity = itemDict.GetValueOrDefault(item.ItemId);
            Item? templateItem = itemEntity?.VariantOfId.HasValue == true
                ? templateDict.GetValueOrDefault(itemEntity.VariantOfId.Value)
                : null;

            // PR #59373: Auto-resolve BOM; if finished good is a variant, fall back to template BOM
            if (!item.BomId.HasValue)
            {
                if (itemEntity?.DefaultBomId.HasValue == true)
                {
                    item.BomId = itemEntity.DefaultBomId.Value;
                }
                else if (templateItem?.DefaultBomId.HasValue == true)
                {
                    item.BomId = templateItem.DefaultBomId.Value;
                }
                else
                {
                    var targetItemIds = templateItem != null
                        ? new[] { item.ItemId, templateItem.Id }
                        : new[] { item.ItemId };
                    var defaultBom = bomQueryable
                        .Where(b => targetItemIds.Contains(b.ItemId) && b.CompanyId == input.CompanyId && b.IsActive)
                        .OrderByDescending(b => b.ItemId == item.ItemId)
                        .ThenByDescending(b => b.IsDefault)
                        .FirstOrDefault();
                    if (defaultBom != null)
                    {
                        item.BomId = defaultBom.Id;
                    }
                }
            }

            if (item.BomId.HasValue)
            {
                var bom = await bomRepo.FindAsync(item.BomId.Value);
                if (bom != null)
                {
                    if (bom.CompanyId != input.CompanyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("bomCompany", bom.CompanyId)
                            .WithData("orderCompany", input.CompanyId);
                    }

                    // Per ERPNext PR #60689 / commit d95fac279f: Refuse draft or inactive BOMs on subcontracting rows
                    if (!bom.IsActive)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Row {i + 1}: Please select an active BOM for Item {itemEntity?.ItemName ?? item.ItemName}.");
                    }

                    // PR #59373: BOM must belong to finished good or its template item (for variants)
                    bool isApplicable = bom.ItemId == item.ItemId
                        || (templateItem != null && bom.ItemId == templateItem.Id);
                    if (!isApplicable)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"BOM {bom.BomNumber} does not belong to Item {itemEntity?.ItemName ?? item.ItemName}.");
                    }
                }
            }
        }

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "SubcontractingOrder", input.CompanyId,
            itemIds: itemIds,
            supplierIds: new[] { input.SupplierId },
            warehouseIds: warehouseIds.Count > 0 ? warehouseIds.ToArray() : null);

        var number = await _numberGenerator.GenerateAsync("SCO", input.CompanyId);
        var sco = new SubcontractingOrder(GuidGenerator.Create(), input.CompanyId, number,
            input.OrderDate, input.SupplierId, CurrentTenant.Id)
        {
            PurchaseOrderId = input.PurchaseOrderId,
            ProjectId = projectId,
            Notes = input.Notes,
            CurrencyCode = !string.IsNullOrWhiteSpace(input.CurrencyCode) ? input.CurrencyCode : (po?.CurrencyCode ?? "MYR"),
            ExchangeRate = input.ExchangeRate.HasValue && input.ExchangeRate.Value > 0 ? input.ExchangeRate.Value : (po?.ExchangeRate > 0 ? po.ExchangeRate : 1m),
        };

        foreach (var item in input.Items)
        {
            var poItem = po?.Items.FirstOrDefault(p => p.ItemId == item.ItemId);
            var itemProjectId = item.ProjectId ?? poItem?.ProjectId ?? projectId;
            if (poItem != null && poItem.ProjectId.HasValue && item.ProjectId.HasValue && item.ProjectId.Value != poItem.ProjectId.Value)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Subcontracting Order Item Project cannot differ from Purchase Order Item Project.");
            }

            // PR #59334: Convert service cost from PO currency to company currency
            var serviceCost = item.ServiceCostPerQty;
            if (serviceCost == 0 && poItem != null)
            {
                serviceCost = poItem.UnitPrice * sco.ExchangeRate;
            }

            var itemRate = item.Rate;
            if (itemRate == 0 && serviceCost > 0)
            {
                itemRate = serviceCost;
            }

            sco.AddItem(new SubcontractingOrderItem(
                GuidGenerator.Create(), sco.Id, item.ItemId, item.ItemName, item.Qty, itemRate, itemProjectId, serviceCost)
            {
                BomId = item.BomId,
                WarehouseId = item.WarehouseId,
                ServiceCostPerQty = serviceCost
            });
        }

        await _scoRepository.InsertAsync(sco);
        return ObjectMapper.Map<SubcontractingOrder, SubcontractingOrderDto>(sco);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Submit)]
    public async Task<SubcontractingOrderDto> SubmitOrderAsync(Guid id)
    {
        var sco = await _scoRepository.GetAsync(id, includeDetails: true);

        if (sco.PurchaseOrderId.HasValue)
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
            var po = await poRepo.FindAsync(sco.PurchaseOrderId.Value, includeDetails: true);
            if (po != null)
            {
                var scoManager = LazyServiceProvider.LazyGetRequiredService<DomainServices.SubcontractingManager>();
                scoManager.ValidateOrderAgainstPurchaseOrder(po, sco.Items.Select(i => i.ItemId));
            }
        }

        // Populate RM requirements (SuppliedItems) from BOM explosion on first submit.
        // Without this, SuppliedItems stays empty forever: ValidateTransferQuantityAsync
        // (called from StockEntryAppService.SubmitAsync for every "Send to Subcontractor"
        // entry) sums an empty list to a required qty of 0, so ANY transfer qty > 0 exceeds
        // "remaining" and hard-blocks with OverTransfer — every RM transfer against every
        // SCO fails unconditionally. Also reserves the required qty in Bin so
        // CloseOrderAsync's existing release-on-close logic has something real to release.
        if (!sco.SuppliedItems.Any())
        {
            var rmService = LazyServiceProvider.LazyGetRequiredService<DomainServices.SubcontractingRmTransferService>();
            var requirements = await rmService.CalculateRmRequirementsAsync(id);
            foreach (var req in requirements)
            {
                var reserveWarehouseId = req.SourceWarehouseId ?? req.WarehouseId;
                sco.AddSuppliedItem(new SubcontractingOrderSuppliedItem(
                    GuidGenerator.Create(), sco.Id, req.ItemId, req.ItemName ?? string.Empty, req.RequiredQty)
                { ReserveWarehouseId = reserveWarehouseId });

                if (reserveWarehouseId.HasValue)
                {
                    await _binService.UpdateReservedQtyForSubContractAsync(
                        req.ItemId, reserveWarehouseId.Value, req.RequiredQty);
                }
            }
        }

        sco.Submit();
        await _scoRepository.UpdateAsync(sco);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "SubcontractingOrder", sco.Id,
            "Submitted", sco.CompanyId,
            sco.OrderNumber, "Draft", "Submitted", CurrentUser.Id,
            $"Subcontracting Order {sco.OrderNumber} submitted", CurrentTenant.Id));

        return ObjectMapper.Map<SubcontractingOrder, SubcontractingOrderDto>(sco);
    }

    [Authorize(MyERPPermissions.PurchaseOrders.Cancel)]
    public async Task<SubcontractingOrderDto> CancelOrderAsync(Guid id)
    {
        var sco = await _scoRepository.GetAsync(id, includeDetails: true);

        // Guard: cannot cancel Subcontracting Order while submitted Subcontracting Receipts exist
        var scrQuery = await _scrRepository.GetQueryableAsync();
        var hasActiveReceipt = scrQuery.Any(r =>
            r.SubcontractingOrderId == sco.Id
            && r.Status == SubcontractingReceiptStatus.Submitted);
        if (hasActiveReceipt)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents)
                .WithData("documentType", "SubcontractingOrder")
                .WithData("dependent", "SubcontractingReceipt");
        }

        var previousStatus = sco.Status.ToString();
        sco.Cancel();
        await _scoRepository.UpdateAsync(sco);

        var cancelSreManager = LazyServiceProvider.LazyGetService<StockReservationManager>();
        if (cancelSreManager != null)
        {
            await cancelSreManager.CancelReservationsForVoucherAsync(sco.Id);
        }

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "SubcontractingOrder", sco.Id,
            "Cancelled", sco.CompanyId,
            sco.OrderNumber, previousStatus, "Cancelled", CurrentUser.Id,
            $"Subcontracting Order {sco.OrderNumber} cancelled", CurrentTenant.Id));

        return ObjectMapper.Map<SubcontractingOrder, SubcontractingOrderDto>(sco);
    }

    /// <summary>
    /// Close an open/partially-received SCO, releasing RM reservation for unreceived supplied items.
    /// Per upstream PR #57463 &amp; commit 4bf8b4ded2: pending RM reservation must be released on close,
    /// while used Stock Reservation Entry quantities remain reserved.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<SubcontractingOrderDto> CloseOrderAsync(Guid id)
    {
        var sco = await _scoRepository.GetAsync(id, includeDetails: true);
        sco.Close();
        // Clear the local close event because CloseOrderAsync releases pending Bin reservations directly
        // below (immediate visibility within the UoW) — prevents SubcontractingOrderClosedEventHandler
        // from decrementing ReservedQtyForSubContract a second time at UoW completion.
        sco.ClearLocalEvents();

        // Release RM reservation for unreceived supplied items (commit 42258d5660: deduct max(TransferredQty, ConsumedQty))
        foreach (var item in sco.SuppliedItems)
        {
            var pendingQty = SubcontractingOrder.CalculatePendingRawMaterialReserveQty(
                item.RequiredQty, item.TransferredQty, item.ConsumedQty);
            if (pendingQty > 0 && item.ReserveWarehouseId.HasValue)
            {
                await _binService.UpdateReservedQtyForSubContractAsync(
                    item.ItemId, item.ReserveWarehouseId.Value, -pendingQty);
            }
        }

        var closeSreManager = LazyServiceProvider?.LazyGetService<StockReservationManager>();
        if (closeSreManager != null)
        {
            await closeSreManager.CancelReservationsForVoucherAsync(sco.Id);
        }

        await _scoRepository.UpdateAsync(sco);
        return ObjectMapper.Map<SubcontractingOrder, SubcontractingOrderDto>(sco);
    }

    /// <summary>
    /// Reopens a closed Subcontracting Order and re-reserves RM in Bin for pending supplied items (Gotcha #5993).
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Edit)]
    public async Task<SubcontractingOrderDto> ReopenOrderAsync(Guid id)
    {
        var sco = await _scoRepository.GetAsync(id, includeDetails: true);

        // Per ERPNext PR #67362: a closed PO or closed PO item row cannot be reopened on an SCO with pending qty
        if (sco.PurchaseOrderId.HasValue && sco.Status == SubcontractingOrderStatus.Closed)
        {
            var poRepo = LazyServiceProvider?.LazyGetService<IRepository<PurchaseOrder, Guid>>();
            if (poRepo != null)
            {
                var po = await poRepo.FindAsync(sco.PurchaseOrderId.Value, includeDetails: true);
                if (po != null)
                {
                    var scoManager = LazyServiceProvider?.LazyGetService<DomainServices.SubcontractingManager>();
                    if (scoManager != null)
                    {
                        scoManager.ValidatePurchaseOrderRowsAreOpen(po, sco.Items);
                    }
                    else
                    {
                        if (po.Status == Core.DocumentStatus.Closed)
                        {
                            throw new BusinessException(MyERPDomainErrorCodes.LinkedPurchaseOrderClosed)
                                .WithData("orderNumber", po.OrderNumber);
                        }

                        foreach (var scoItem in sco.Items.Where(i => i.ReceivedQty < i.Qty))
                        {
                            var poItem = po.Items.FirstOrDefault(i => i.ItemId == scoItem.ItemId);
                            if (poItem != null && poItem.IsClosed)
                            {
                                throw new BusinessException(MyERPDomainErrorCodes.LinkedPurchaseOrderClosed)
                                    .WithData("orderNumber", po.OrderNumber)
                                    .WithData("itemId", scoItem.ItemId);
                            }
                        }
                    }
                }
            }
        }

        sco.Reopen();

        // Re-apply RM reservation for unreturned/unsupplied items (commit 42258d5660: deduct max(TransferredQty, ConsumedQty))
        foreach (var item in sco.SuppliedItems)
        {
            var pendingQty = SubcontractingOrder.CalculatePendingRawMaterialReserveQty(
                item.RequiredQty, item.TransferredQty, item.ConsumedQty);
            if (pendingQty > 0 && item.ReserveWarehouseId.HasValue)
            {
                await _binService.UpdateReservedQtyForSubContractAsync(
                    item.ItemId, item.ReserveWarehouseId.Value, pendingQty);
            }
        }

        await _scoRepository.UpdateAsync(sco);

        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo != null)
        {
            await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
                GuidGenerator?.Create() ?? Guid.NewGuid(), "SubcontractingOrder", sco.Id,
                "Reopened", sco.CompanyId,
                sco.OrderNumber, "Closed", sco.Status.ToString(), CurrentUser?.Id,
                $"Subcontracting Order {sco.OrderNumber} reopened", CurrentTenant?.Id));
        }

        return new SubcontractingOrderDto
        {
            Id = sco.Id,
            OrderNumber = sco.OrderNumber,
            OrderDate = sco.OrderDate,
            SupplierId = sco.SupplierId,
            CompanyId = sco.CompanyId,
            NetTotal = sco.NetTotal,
            GrandTotal = sco.GrandTotal,
            Status = sco.Status,
            PerReceived = sco.PerReceived,
            SupplierWarehouseId = sco.SupplierWarehouseId,
            Items = sco.Items.Select(i => new ScoItemDto
            {
                Id = i.Id,
                ItemId = i.ItemId,
                ItemName = i.ItemName,
                Qty = i.Qty,
                Rate = i.Rate,
                ReceivedQty = i.ReceivedQty
            }).ToList()
        };
    }

    /// <summary>
    /// Computes summary metrics for a Subcontracting Order (Gotcha #5993).
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseOrders.Default)]
    public async Task<SubcontractingOrderSummaryDto> GetOrderSummaryAsync(Guid id)
    {
        var sco = await _scoRepository.GetAsync(id, includeDetails: true);
        return new SubcontractingOrderSummaryDto
        {
            Id = sco.Id,
            OrderNumber = sco.OrderNumber,
            Status = (int)sco.Status,
            NetTotal = sco.NetTotal,
            PerReceived = sco.PerReceived,
            TotalItemsCount = sco.Items.Count,
            TotalSuppliedItemsCount = sco.SuppliedItems.Count,
            TotalOrderedQty = sco.Items.Sum(i => i.Qty),
            TotalReceivedQty = sco.Items.Sum(i => i.ReceivedQty),
            CanReopen = sco.Status == SubcontractingOrderStatus.Closed,
            CanClose = sco.Status is SubcontractingOrderStatus.Open or SubcontractingOrderStatus.PartiallyReceived,
            CanCancel = sco.Status is not (SubcontractingOrderStatus.Cancelled or SubcontractingOrderStatus.Completed)
        };
    }

    /// <summary>
    /// Creates a Draft Stock Entry (SendToSubcontractor) with pending RM items from the SCO's BOM.
    /// Per ERPNext make_rm_stock_entry: resolves RM requirements, caps at pending qty, creates SE.
    /// </summary>
    [Authorize(MyERPPermissions.StockEntries.Create)]
    public async Task<RmTransferResultDto> CreateRmTransferStockEntryAsync(Guid scoId)
    {
        var sco = await _scoRepository.GetAsync(scoId, includeDetails: true);
        if (sco.Status == SubcontractingOrderStatus.Draft || sco.Status == SubcontractingOrderStatus.Cancelled)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("status", sco.Status.ToString());

        var rmService = LazyServiceProvider.LazyGetRequiredService<DomainServices.SubcontractingRmTransferService>();
        var requirements = await rmService.CalculateRmRequirementsAsync(scoId);

        var pendingItems = requirements.Where(r => r.PendingQty > 0).ToList();
        if (!pendingItems.Any())
            throw new Volo.Abp.BusinessException("MyERP:10013");

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var number = await _numberGenerator.GenerateAsync("SE", sco.CompanyId);
        var se = new StockEntry(GuidGenerator.Create(), sco.CompanyId,
            Inventory.StockEntryType.SendToSubcontractor, DateTime.UtcNow.Date, CurrentTenant.Id)
        { EntryNumber = number, SubcontractingOrderId = sco.Id };

        foreach (var rm in pendingItems)
        {
            se.AddItem(rm.ItemId, rm.PendingQty,
                sourceWarehouseId: rm.SourceWarehouseId ?? rm.WarehouseId,
                targetWarehouseId: sco.SupplierWarehouseId,
                valuationRate: null);
        }

        await seRepo.InsertAsync(se);

        return new RmTransferResultDto
        {
            StockEntryId = se.Id,
            EntryNumber = number,
            ItemCount = pendingItems.Count,
            TotalQty = pendingItems.Sum(i => i.PendingQty),
        };
    }

    private async Task PopulateMissingBomSecondaryItemsAsync(SubcontractingReceipt scr, SubcontractingOrder? sco)
    {
        if (scr.IsReturn || scr.Status != SubcontractingReceiptStatus.Draft)
            return;

        if (scr.Items.Any(MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem))
            return;

        var bomRepo = LazyServiceProvider?.LazyGetService<IRepository<Manufacturing.Entities.BillOfMaterials, Guid>>();
        if (bomRepo == null)
            return;

        if (sco == null && scr.SubcontractingOrderId != Guid.Empty)
        {
            sco = await _scoRepository.FindAsync(scr.SubcontractingOrderId, includeDetails: true);
        }

        var fgItems = scr.Items
            .Where(i => !MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem(i) && i.Qty > 0m)
            .ToList();
        if (fgItems.Count == 0)
            return;

        var addedSecondaryItems = new List<SubcontractingReceiptItem>();
        IQueryable<Manufacturing.Entities.BillOfMaterials>? bomQuery = null;

        foreach (var fgItem in fgItems)
        {
            Manufacturing.Entities.BillOfMaterials? bom = null;
            var scoBomId = sco?.Items.FirstOrDefault(s => s.ItemId == fgItem.ItemId)?.BomId;
            if (scoBomId.HasValue && scoBomId.Value != Guid.Empty)
            {
                bom = await bomRepo.FindAsync(scoBomId.Value, includeDetails: true);
            }
            else
            {
                if (bomQuery == null)
                {
                    bomQuery = await bomRepo.WithDetailsAsync(b => b.SecondaryItems);
                    if (bomQuery == null || !bomQuery.Any())
                    {
                        bomQuery = await bomRepo.GetQueryableAsync();
                    }
                }
                bom = bomQuery?
                    .Where(b => b.CompanyId == scr.CompanyId && b.ItemId == fgItem.ItemId && b.IsActive)
                    .OrderByDescending(b => b.IsDefault)
                    .FirstOrDefault();
            }

            if (bom == null || bom.Quantity <= 0m || bom.SecondaryItems.Count == 0)
                continue;

            var ratio = fgItem.Qty / bom.Quantity;
            foreach (var bomSec in bom.SecondaryItems)
            {
                var qty = Math.Round(bomSec.Quantity * ratio, 4, MidpointRounding.AwayFromZero);
                if (qty <= 0m)
                    continue;

                var secItem = new SubcontractingReceiptItem(
                    GuidGenerator.Create(),
                    scr.Id,
                    bomSec.ItemId,
                    bomSec.ItemName ?? string.Empty,
                    qty,
                    bomSec.Rate,
                    fgItem.ProjectId ?? scr.ProjectId)
                {
                    WarehouseId = bomSec.WarehouseId ?? fgItem.WarehouseId ?? scr.WarehouseId,
                    CostCenterId = fgItem.CostCenterId,
                    ExpenseAccountId = fgItem.ExpenseAccountId,
                    ServiceExpenseAccountId = fgItem.ServiceExpenseAccountId,
                    ReferenceFinishedGoodRowId = fgItem.Id,
                    SecondaryItemType = bomSec.SecondaryItemType.ToString(),
                    ValuationType = bomSec.ValuationType,
                    CostAllocationPercentage = bomSec.CostAllocationPercentage,
                    BomSecondaryItemId = bomSec.Id,
                };
                scr.AddItem(secItem);
                addedSecondaryItems.Add(secItem);
            }
        }

        if (addedSecondaryItems.Count == 0)
            return;

        // Per ERPNext PR #70601 & commit 497b53970b: validate generated secondary items are active stock items
        var addedSecItemIds = addedSecondaryItems.Select(s => s.ItemId).Distinct().ToArray();
        var itemValidation = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        if (itemValidation != null)
        {
            await itemValidation.ValidateItemsForTransactionAsync(addedSecItemIds);
        }

        var secItemRepo = LazyServiceProvider?.LazyGetService<IRepository<Item, Guid>>();
        if (secItemRepo != null)
        {
            var secItemQuery = await secItemRepo.GetQueryableAsync();
            if (secItemQuery != null)
            {
                var nonStockItem = secItemQuery
                    .Where(i => addedSecItemIds.Contains(i.Id) && !i.MaintainStock)
                    .FirstOrDefault();
                if (nonStockItem != null)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Secondary item '{nonStockItem.ItemCode}' must be a stock item to be received in a Subcontracting Receipt.");
                }
            }
        }

        var secWarehouseIds = addedSecondaryItems
            .Where(s => s.WarehouseId.HasValue)
            .Select(s => s.WarehouseId!.Value)
            .Distinct()
            .ToList();
        if (secWarehouseIds.Count > 0)
        {
            var whRepo = LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var whQuery = await whRepo.GetQueryableAsync();
                foreach (var wh in whQuery.Where(w => secWarehouseIds.Contains(w.Id)).ToList())
                {
                    if (wh.CompanyId != scr.CompanyId)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                            .WithData("warehouseCompany", wh.CompanyId)
                            .WithData("receiptCompany", scr.CompanyId);
                    }
                    if (wh.IsGroup)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Group warehouse '{wh.Name}' cannot be used in stock transactions.");
                    }
                }
            }
        }
    }

    // === Subcontracting Receipt ===

    [Authorize(MyERPPermissions.PurchaseReceipts.Create)]
    public async Task<SubcontractingReceiptDto> CreateReceiptAsync(CreateSubcontractingReceiptDto input)
    {
        if (input.Items == null || !input.Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        var supplierRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Supplier, Guid>>();
        var supplier = await supplierRepo.GetAsync(input.SupplierId);
        if (supplier.RepresentsCompanyId.HasValue && supplier.RepresentsCompanyId.Value == input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.PartyCannotRepresentOwnCompany);
        }

        SubcontractingOrder? sco = null;
        if (input.SubcontractingOrderId != Guid.Empty)
        {
            sco = await _scoRepository.FindAsync(input.SubcontractingOrderId, includeDetails: true);
            if (sco != null && sco.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("subcontractingOrderCompany", sco.CompanyId)
                    .WithData("receiptCompany", input.CompanyId);
            }
        }

        // Per ERPNext PR #58965: Project is carried over from Subcontracting Order and cannot differ
        var projectId = input.ProjectId ?? sco?.ProjectId;
        if (sco != null && sco.ProjectId.HasValue && input.ProjectId.HasValue && input.ProjectId.Value != sco.ProjectId.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Subcontracting Receipt Project cannot differ from Subcontracting Order Project.");
        }

        await ValidateProjectsCompanyAsync(
            input.CompanyId,
            input.Items.Where(i => i.ProjectId.HasValue).Select(i => i.ProjectId!.Value)
                .Concat(projectId.HasValue ? new[] { projectId.Value } : Array.Empty<Guid>()));

        var supplierWarehouseId = input.SupplierWarehouseId ?? sco?.SupplierWarehouseId;

        var receiptWarehouseIds = input.Items.Where(i => i.WarehouseId.HasValue).Select(i => i.WarehouseId!.Value)
            .Concat(input.Items.Where(i => i.RejectedWarehouseId.HasValue).Select(i => i.RejectedWarehouseId!.Value))
            .Concat(input.WarehouseId.HasValue ? new[] { input.WarehouseId.Value } : Array.Empty<Guid>())
            .Concat(supplierWarehouseId.HasValue ? new[] { supplierWarehouseId.Value } : Array.Empty<Guid>())
            .Distinct()
            .ToList();
        if (receiptWarehouseIds.Count > 0)
        {
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
            var whQuery = await whRepo.GetQueryableAsync();
            var warehouses = whQuery.Where(w => receiptWarehouseIds.Contains(w.Id)).ToList();
            foreach (var wh in warehouses)
            {
                if (wh.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("warehouseCompany", wh.CompanyId)
                        .WithData("receiptCompany", input.CompanyId);
                }
                // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
                if (wh.IsGroup)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Group warehouse '{wh.Name}' cannot be used in stock transactions.");
                }
            }
        }

        var costCenterIds = input.Items.Where(i => i.CostCenterId.HasValue).Select(i => i.CostCenterId!.Value).Distinct().ToList();
        if (costCenterIds.Count > 0)
        {
            var ccRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<CostCenter, Guid>>();
            var ccQuery = await ccRepo.GetQueryableAsync();
            var costCenters = ccQuery.Where(c => costCenterIds.Contains(c.Id)).ToList();
            foreach (var cc in costCenters)
            {
                if (cc.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("costCenterCompany", cc.CompanyId)
                        .WithData("receiptCompany", input.CompanyId);
                }
                if (cc.IsGroup)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Cost Center '{cc.Name}' cannot be a group.");
                }
            }
        }

        var accountIds = input.Items.Where(i => i.ExpenseAccountId.HasValue).Select(i => i.ExpenseAccountId!.Value)
            .Concat(input.Items.Where(i => i.ServiceExpenseAccountId.HasValue).Select(i => i.ServiceExpenseAccountId!.Value))
            .Distinct()
            .ToList();
        if (accountIds.Count > 0)
        {
            var accRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Account, Guid>>();
            var accQuery = await accRepo.GetQueryableAsync();
            var accounts = accQuery.Where(a => accountIds.Contains(a.Id)).ToList();
            foreach (var acc in accounts)
            {
                if (acc.CompanyId != input.CompanyId)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                        .WithData("accountCompany", acc.CompanyId)
                        .WithData("receiptCompany", input.CompanyId);
                }
                if (acc.IsGroup)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.AccountIsGroup)
                        .WithData("accountCode", acc.AccountCode)
                        .WithData("accountName", acc.AccountName);
                }
            }
        }

        var receiptItemIds = input.Items.Select(i => i.ItemId).ToArray();
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        await itemValidation.ValidateItemsForTransactionAsync(receiptItemIds);

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "SubcontractingReceipt", input.CompanyId,
            itemIds: receiptItemIds,
            supplierIds: new[] { input.SupplierId },
            warehouseIds: receiptWarehouseIds.Count > 0 ? receiptWarehouseIds.ToArray() : null);

        var number = await _numberGenerator.GenerateAsync("SCR", input.CompanyId);
        var scr = new SubcontractingReceipt(GuidGenerator.Create(), input.CompanyId, number,
            input.PostingDate, input.SupplierId, input.SubcontractingOrderId, CurrentTenant.Id)
        {
            WarehouseId = input.WarehouseId,
            SupplierWarehouseId = supplierWarehouseId,
            ProjectId = projectId
        };

        PurchaseOrder? po = null;
        if (sco?.PurchaseOrderId.HasValue == true)
        {
            var poRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>();
            po = await poRepo.FindAsync(sco.PurchaseOrderId.Value, includeDetails: true);
        }

        foreach (var item in input.Items)
        {
            var scoItem = sco?.Items.FirstOrDefault(s => s.ItemId == item.ItemId);
            var poItem = po?.Items.FirstOrDefault(p => p.ItemId == item.ItemId);
            var itemProjectId = item.ProjectId ?? scoItem?.ProjectId ?? poItem?.ProjectId ?? projectId;
            if (scoItem != null && scoItem.ProjectId.HasValue && item.ProjectId.HasValue && item.ProjectId.Value != scoItem.ProjectId.Value)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Subcontracting Receipt Item Project cannot differ from Subcontracting Order Item Project.");
            }
            if (poItem != null && poItem.ProjectId.HasValue && item.ProjectId.HasValue && item.ProjectId.Value != poItem.ProjectId.Value)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Subcontracting Receipt Item Project cannot differ from Purchase Order Item Project.");
            }

            if (item.RejectedQty != 0 && !item.RejectedWarehouseId.HasValue)
            {
                throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse)
                    .WithData("detail", $"Rejected Warehouse is mandatory for rejected Item {item.ItemName}.");
            }
            var effectiveAcceptedWh = item.WarehouseId ?? input.WarehouseId;
            if (item.RejectedWarehouseId.HasValue && effectiveAcceptedWh.HasValue && item.RejectedWarehouseId.Value == effectiveAcceptedWh.Value)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Accepted Warehouse and Rejected Warehouse cannot be same.");
            }

            scr.AddItem(new SubcontractingReceiptItem(
                GuidGenerator.Create(), scr.Id, item.ItemId, item.ItemName, item.Qty, item.Rate, itemProjectId)
            {
                RejectedQty = item.RejectedQty,
                WarehouseId = item.WarehouseId,
                RejectedWarehouseId = item.RejectedWarehouseId,
                CostCenterId = item.CostCenterId,
                ExpenseAccountId = item.ExpenseAccountId,
                ServiceExpenseAccountId = item.ServiceExpenseAccountId,
                SecondaryItemType = item.SecondaryItemType,
                ValuationType = item.ValuationType,
                CostAllocationPercentage = item.CostAllocationPercentage,
                BomSecondaryItemId = item.BomSecondaryItemId
            });
        }

        // Per ERPNext PR #70601: auto-populate BOM secondary items on non-return receipt create/submit
        await PopulateMissingBomSecondaryItemsAsync(scr, sco);

        await _scrRepository.InsertAsync(scr);
        return ObjectMapper.Map<SubcontractingReceipt, SubcontractingReceiptDto>(scr);
    }

    [Authorize(MyERPPermissions.PurchaseReceipts.Submit)]
    public async Task<SubcontractingReceiptDto> SubmitReceiptAsync(Guid id)
    {
        var scr = await _scrRepository.GetAsync(id, includeDetails: true);

        // Per ERPNext PR #70601: ensure BOM secondary items are populated with accounting defaults and validated before submit
        await PopulateMissingBomSecondaryItemsAsync(scr, null);

        // Validate receipt against SCO (qty caps, status guard) via domain service
        var scManager = LazyServiceProvider.LazyGetRequiredService<MyERP.Purchasing.DomainServices.SubcontractingManager>();
        await scManager.ValidateReceiptAgainstOrderAsync(scr);

        // Refuse more stock than the Putaway Rule of a receiving warehouse has space for
        await LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.PutawayService>()
            .ValidatePutawayCapacityAsync(scr.CompanyId, MyERP.Inventory.DomainServices.PutawayMovementBuilder.For(scr));

        scr.Submit();

        // RM consumption: calculate and track consumed quantities
        // Per ERPNext subcontracting_controller: RM consumed proportional to received FG qty
        // Per ERPNext PR #46892 / commit 7479e1ec32: backflush setting is ignored on returns
        // Per ERPNext commit aeb5278994: return rows sending back rejected qty do not reverse RM consumption
        var totalReceivedFgQty = scr.Items
            .Where(i => !MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem(i))
            .Where(i => !scr.IsReturn || !MyERP.Purchasing.DomainServices.SubcontractingManager.IsRejectedSubcontractingReturn(
                i.ReturnQtyFromRejectedWarehouse, i.WarehouseId, i.RejectedWarehouseId))
            .Sum(i => i.Qty);
        var sco = await _scoRepository.GetAsync(scr.SubcontractingOrderId);
        var rmConsumptions = await ResolveRmConsumptionsAsync(scManager, scr, sco, totalReceivedFgQty, isCancel: false);

        // Per ERPNext PR #61505: validate batches on Subcontracting Receipt items and supplied items BEFORE posting SLEs.
        // Supplied items only check for disabled/cancelled batches (expiry is not checked for raw material return/consumption).
        var batchRepo = LazyServiceProvider.LazyGetService<IRepository<Batch, Guid>>();
        if (batchRepo != null)
        {
            foreach (var item in scr.Items.Where(i => i.BatchId.HasValue))
            {
                var batch = await batchRepo.FindAsync(item.BatchId!.Value);
                if (batch != null)
                {
                    if (batch.IsDisabled || batch.IsCancelled)
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                            .WithData("detail", $"Batch {batch.BatchNo} is disabled and cannot be used.");
                    }
                    if (!scr.IsReturn && batch.IsExpired(scr.PostingDate))
                    {
                        throw new BusinessException(MyERPDomainErrorCodes.BatchExpired)
                            .WithData("batchNo", batch.BatchNo);
                    }
                }
            }

            foreach (var rm in rmConsumptions.Where(r => r.BatchId.HasValue && r.ConsumedQty != 0))
            {
                var batch = await batchRepo.FindAsync(rm.BatchId!.Value);
                if (batch != null && (batch.IsDisabled || batch.IsCancelled))
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("detail", $"Batch {batch.BatchNo} for supplied item is disabled and cannot be used.");
                }
            }
        }

        // Per ERPNext PR #64070: post supplied item SLEs BEFORE finished goods SLEs so a backdated repost
        // revalues all consumed raw materials prior to the finished goods made from them.
        foreach (var rm in rmConsumptions)
        {
            // Per ERPNext subcontracting_controller.py: RM consumption occurs at Supplier Warehouse.
            var consumptionWarehouseId = scr.SupplierWarehouseId ?? sco.SupplierWarehouseId ?? rm.WarehouseId;
            if (rm.ConsumedQty == 0 || !consumptionWarehouseId.HasValue) continue;

            // Update SCO supplied item consumed qty
            var suppliedItem = sco.SuppliedItems.FirstOrDefault(si => si.ItemId == rm.ItemId);
            if (suppliedItem != null)
            {
                suppliedItem.ConsumedQty += rm.ConsumedQty;
            }

            if (!scr.IsReturn && rm.ConsumedQty > 0)
            {
                var sreManager = LazyServiceProvider.LazyGetService<StockReservationManager>();
                if (sreManager != null)
                {
                    await sreManager.ApplySubcontractingConsumptionAsync(
                        sco.Id, rm.ItemId, consumptionWarehouseId.Value, rm.ConsumedQty, rm.BatchId, suppliedItem?.Id);
                }
            }

            // Create SLE for RM consumption (stock-out from supplier warehouse if positive, stock-in if negative)
            // Per ERPNext PR #64797 / commit 51e5ba7ec9: return entries carry DependantSleVoucherDetailNo
            var dependantDetailNo = scr.IsReturn
                ? (scr.Items.FirstOrDefault()?.Id ?? suppliedItem?.Id)
                : null;

            // Per ERPNext PR #64951 (commit 5d5edb8ebc): return each batch / item at its consumed rate
            decimal returnIncomingRate = 0m;
            if (scr.IsReturn && scr.ReturnAgainstReceiptId.HasValue)
            {
                var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockLedgerEntry, Guid>>();
                var origSles = await sleRepo.GetListAsync(s =>
                    s.VoucherType == "SubcontractingReceipt" &&
                    s.VoucherId == scr.ReturnAgainstReceiptId.Value &&
                    s.ItemId == rm.ItemId &&
                    s.QuantityChange < 0);

                var origSle = (rm.BatchId.HasValue
                    ? origSles.FirstOrDefault(s => s.BatchId == rm.BatchId)
                    : null) ?? origSles.FirstOrDefault();

                if (origSle != null)
                {
                    returnIncomingRate = origSle.OutgoingRate > 0
                        ? origSle.OutgoingRate
                        : (origSle.QuantityChange != 0
                            ? Math.Abs(origSle.StockValueDifference / origSle.QuantityChange)
                            : origSle.ValuationRate);
                }
            }

            var qtyChange = -rm.ConsumedQty;
            var sle = await _stockValuationService.CreateLedgerEntryAsync(
                scr.CompanyId, rm.ItemId, consumptionWarehouseId.Value, scr.PostingDate,
                qtyChange, returnIncomingRate, "SubcontractingReceipt", scr.Id, scr.TenantId,
                voucherDetailNo: suppliedItem?.Id,
                dependantSleVoucherDetailNo: dependantDetailNo,
                batchId: rm.BatchId);

            var stockValueChange = qtyChange > 0 && returnIncomingRate > 0
                ? qtyChange * returnIncomingRate
                : (sle.StockValueDifference != 0 ? sle.StockValueDifference : 0m);

            await _binService.ApplyStockMovementAsync(rm.ItemId, consumptionWarehouseId.Value, qtyChange, stockValueChange);
        }

        // Stock-in for received finished goods (posted AFTER supplied item SLEs per ERPNext PR #64070)
        foreach (var item in scr.Items)
        {
            var warehouseId = item.WarehouseId ?? scr.WarehouseId
                ?? throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.MissingWarehouse);

            await _stockValuationService.CreateLedgerEntryAsync(
                scr.CompanyId, item.ItemId, warehouseId, scr.PostingDate,
                item.Qty, item.Rate, "SubcontractingReceipt", scr.Id, scr.TenantId,
                voucherDetailNo: item.Id);

            await _binService.ApplyStockMovementAsync(item.ItemId, warehouseId, item.Qty, item.Qty * item.Rate);

            if (!scr.IsReturn && item.RejectedQty > 0 && item.RejectedWarehouseId.HasValue)
            {
                await _stockValuationService.CreateLedgerEntryAsync(
                    scr.CompanyId, item.ItemId, item.RejectedWarehouseId.Value, scr.PostingDate,
                    item.RejectedQty, 0m, "SubcontractingReceipt", scr.Id, scr.TenantId);

                await _binService.ApplyStockMovementAsync(item.ItemId, item.RejectedWarehouseId.Value, item.RejectedQty, 0m);
            }
        }

        // Update linked SCO fulfillment via domain service (replaces inline logic)
        await scManager.UpdateOrderOnReceiptAsync(scr, reverse: false);

        await _scoRepository.UpdateAsync(sco);

        // GL posting: DR Stock, CR Stock Received But Not Billed (perpetual inventory)
        if (scr.NetTotal != 0m)
        {
            var postingOrchestrator = LazyServiceProvider.LazyGetRequiredService<MyERP.Accounting.DomainServices.DocumentPostingOrchestrator>();
            await postingOrchestrator.PostPurchaseReceiptAsync(scr);
        }

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "SubcontractingReceipt", scr.Id,
            "Submitted", scr.CompanyId,
            scr.ReceiptNumber, "Draft", "Submitted", CurrentUser.Id,
            $"Subcontracting Receipt {scr.ReceiptNumber} submitted", CurrentTenant.Id));

        await _scrRepository.UpdateAsync(scr);
        return ObjectMapper.Map<SubcontractingReceipt, SubcontractingReceiptDto>(scr);
    }

    [Authorize(MyERPPermissions.PurchaseReceipts.Cancel)]
    public async Task<SubcontractingReceiptDto> CancelReceiptAsync(Guid id)
    {
        var scr = await _scrRepository.GetAsync(id, includeDetails: true);

        // Guard: cannot cancel Subcontracting Receipt while a submitted Landed Cost Voucher references it
        var lcvRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.LandedCostVoucher, Guid>>();
        if (lcvRepo != null)
        {
            var lcvQuery = await lcvRepo.WithDetailsAsync(v => v.Items);
            var hasSubmittedLcv = lcvQuery.Any(v =>
                v.Status == Core.DocumentStatus.Submitted
                && v.Items.Any(i => i.ReceiptType == "SubcontractingReceipt" && i.ReceiptId == scr.Id));
            if (hasSubmittedLcv)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents)
                    .WithData("documentType", "SubcontractingReceipt")
                    .WithData("dependent", "LandedCostVoucher");
            }
        }

        scr.Cancel();

        // Reverse stock-in for FG items (and rejected warehouse stock-in, mirroring SubmitReceiptAsync)
        foreach (var item in scr.Items)
        {
            var warehouseId = item.WarehouseId ?? scr.WarehouseId;
            if (warehouseId.HasValue)
            {
                await _stockValuationService.CreateLedgerEntryAsync(
                    scr.CompanyId, item.ItemId, warehouseId.Value, scr.PostingDate,
                    -item.Qty, item.Rate, "SubcontractingReceipt", scr.Id, scr.TenantId,
                    voucherDetailNo: item.Id);

                await _binService.ApplyStockMovementAsync(item.ItemId, warehouseId.Value, -item.Qty, -(item.Qty * item.Rate));
            }

            if (!scr.IsReturn && item.RejectedQty > 0 && item.RejectedWarehouseId.HasValue)
            {
                await _stockValuationService.CreateLedgerEntryAsync(
                    scr.CompanyId, item.ItemId, item.RejectedWarehouseId.Value, scr.PostingDate,
                    -item.RejectedQty, 0m, "SubcontractingReceipt", scr.Id, scr.TenantId,
                    voucherDetailNo: item.Id);

                await _binService.ApplyStockMovementAsync(item.ItemId, item.RejectedWarehouseId.Value, -item.RejectedQty, 0m);
            }
        }

        // Reverse SCO fulfillment via domain service
        var scManager = LazyServiceProvider.LazyGetRequiredService<MyERP.Purchasing.DomainServices.SubcontractingManager>();
        await scManager.UpdateOrderOnReceiptAsync(scr, reverse: true);

        // Reverse RM consumption (exclude secondary items and rejected returns, matching SubmitReceiptAsync)
        var totalReceivedFgQty = scr.Items
            .Where(i => !MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem(i))
            .Where(i => !scr.IsReturn || !MyERP.Purchasing.DomainServices.SubcontractingManager.IsRejectedSubcontractingReturn(
                i.ReturnQtyFromRejectedWarehouse, i.WarehouseId, i.RejectedWarehouseId))
            .Sum(i => i.Qty);
        var sco = await _scoRepository.GetAsync(scr.SubcontractingOrderId);
        var rmConsumptions = await ResolveRmConsumptionsAsync(scManager, scr, sco, totalReceivedFgQty, isCancel: true);

        foreach (var rm in rmConsumptions)
        {
            var consumptionWarehouseId = scr.SupplierWarehouseId ?? sco.SupplierWarehouseId ?? rm.WarehouseId;
            if (rm.ConsumedQty == 0 || !consumptionWarehouseId.HasValue) continue;

            var suppliedItem = sco.SuppliedItems.FirstOrDefault(si => si.ItemId == rm.ItemId);
            if (suppliedItem != null)
            {
                suppliedItem.ConsumedQty = Math.Max(0, suppliedItem.ConsumedQty - rm.ConsumedQty);
            }

            if (!scr.IsReturn && rm.ConsumedQty > 0)
            {
                var sreManager = LazyServiceProvider.LazyGetService<StockReservationManager>();
                if (sreManager != null)
                {
                    await sreManager.RevertSubcontractingConsumptionAsync(
                        sco.Id, rm.ItemId, consumptionWarehouseId.Value, rm.ConsumedQty, rm.BatchId, suppliedItem?.Id);
                }
            }

            // Reverse SLE for RM consumption (stock back in / out at Supplier Warehouse)
            var revSle = await _stockValuationService.CreateLedgerEntryAsync(
                scr.CompanyId, rm.ItemId, consumptionWarehouseId.Value, scr.PostingDate,
                rm.ConsumedQty, 0, "SubcontractingReceipt", scr.Id, scr.TenantId,
                batchId: rm.BatchId);

            await _binService.ApplyStockMovementAsync(
                rm.ItemId, consumptionWarehouseId.Value, rm.ConsumedQty,
                revSle.StockValueDifference != 0 ? revSle.StockValueDifference : 0m);
        }

        await _scoRepository.UpdateAsync(sco);

        // Reverse GL Journal Entries posted on submit (DR Stock / CR SRBNB)
        var postingOrchestrator = LazyServiceProvider.LazyGetRequiredService<MyERP.Accounting.DomainServices.DocumentPostingOrchestrator>();
        await postingOrchestrator.ReverseGlForDocumentAsync("SubcontractingReceipt", scr.Id);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "SubcontractingReceipt", scr.Id,
            "Cancelled", scr.CompanyId,
            scr.ReceiptNumber, "Submitted", "Cancelled", CurrentUser.Id,
            $"Subcontracting Receipt {scr.ReceiptNumber} cancelled", CurrentTenant.Id));

        await _scrRepository.UpdateAsync(scr);
        return ObjectMapper.Map<SubcontractingReceipt, SubcontractingReceiptDto>(scr);
    }

    /// <summary>
    /// Creates a return Subcontracting Receipt against an original submitted receipt (Gotcha #5997).
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseReceipts.Create)]
    public async Task<SubcontractingReceiptDto> CreateReceiptReturnAsync(CreateSubcontractingReceiptReturnDto input)
    {
        var original = await _scrRepository.GetAsync(input.ReturnAgainstReceiptId, includeDetails: true);
        if (original.Status != SubcontractingReceiptStatus.Submitted)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot create a return against a non-submitted Subcontracting Receipt.");
        }

        if (original.IsReturn)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot create a return against another return Subcontracting Receipt.");
        }

        if (input.Items == null || !input.Items.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);
        }

        var allReceiptsQuery = await _scrRepository.WithDetailsAsync(r => r.Items)
            ?? await _scrRepository.GetQueryableAsync();
        var priorReturns = allReceiptsQuery
            .Where(r => r.ReturnAgainstReceiptId == original.Id && r.Status != SubcontractingReceiptStatus.Cancelled)
            .ToList();

        var priorReturnedAcceptedByItem = priorReturns
            .SelectMany(r => r.Items)
            .Where(i => !MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem(i))
            .Where(i => !MyERP.Purchasing.DomainServices.SubcontractingManager.IsRejectedSubcontractingReturn(
                i.ReturnQtyFromRejectedWarehouse, i.WarehouseId, i.RejectedWarehouseId))
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Qty)));

        var priorReturnedRejectedByItem = priorReturns
            .SelectMany(r => r.Items)
            .Where(i => !MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem(i))
            .Where(i => MyERP.Purchasing.DomainServices.SubcontractingManager.IsRejectedSubcontractingReturn(
                i.ReturnQtyFromRejectedWarehouse, i.WarehouseId, i.RejectedWarehouseId))
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(i => Math.Abs(i.Qty)));

        var originalItemsByItem = original.Items
            .Where(i => !MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem(i))
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.First());

        foreach (var retItem in input.Items)
        {
            if (!originalItemsByItem.TryGetValue(retItem.ItemId, out var origItem))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Item {retItem.ItemId} does not exist in original receipt.");
            }

            var candidateWarehouseId = retItem.WarehouseId
                ?? (retItem.ReturnQtyFromRejectedWarehouse ? origItem.RejectedWarehouseId : (origItem.WarehouseId ?? original.WarehouseId));

            var isRejectedReturn = MyERP.Purchasing.DomainServices.SubcontractingManager.IsRejectedSubcontractingReturn(
                retItem.ReturnQtyFromRejectedWarehouse,
                candidateWarehouseId,
                origItem.RejectedWarehouseId);

            if (isRejectedReturn)
            {
                var priorReturned = priorReturnedRejectedByItem.GetValueOrDefault(retItem.ItemId, 0m);
                var origRejQty = origItem.RejectedQty;
                var maxReturnable = Math.Round(origRejQty - priorReturned, 4, MidpointRounding.AwayFromZero);
                if (origRejQty > 0m && maxReturnable <= 0m)
                {
                    // Per ERPNext PR #67404 (commit ef84f3c6bd): reject when all rejected qty is already returned.
                    throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                        .WithData("docType", "Subcontracting Receipt")
                        .WithData("documentNumber", original.ReceiptNumber)
                        .WithData("detail", $"All rejected qty of Subcontracting Receipt {original.ReceiptNumber} is already returned.");
                }
                if (retItem.Qty > maxReturnable)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ReturnQtyExceedsOriginal)
                        .WithData("itemId", retItem.ItemId)
                        .WithData("returnQty", retItem.Qty)
                        .WithData("maxReturnable", maxReturnable);
                }
            }
            else
            {
                var priorReturned = priorReturnedAcceptedByItem.GetValueOrDefault(retItem.ItemId, 0m);
                var maxReturnable = origItem.Qty - priorReturned;

                if (retItem.Qty > maxReturnable)
                {
                    throw new BusinessException(MyERPDomainErrorCodes.ReturnQtyExceedsOriginal)
                        .WithData("itemId", retItem.ItemId)
                        .WithData("returnQty", retItem.Qty)
                        .WithData("maxReturnable", maxReturnable);
                }
            }
        }

        string number;
        try
        {
            number = await _numberGenerator.GenerateAsync("SCR-RET", original.CompanyId);
        }
        catch (BusinessException ex) when (ex.Code == MyERPDomainErrorCodes.DocumentSeriesNotConfigured)
        {
            number = $"SCR-RET-{GuidGenerator.Create().ToString("N")[..8].ToUpperInvariant()}";
        }
        var returnReceipt = new SubcontractingReceipt(
            Guid.NewGuid(),
            original.CompanyId,
            number,
            input.PostingDate,
            original.SupplierId,
            original.SubcontractingOrderId,
            original.TenantId)
        {
            IsReturn = true,
            ReturnAgainstReceiptId = original.Id,
            WarehouseId = input.WarehouseId ?? original.WarehouseId,
            SupplierWarehouseId = input.SupplierWarehouseId ?? original.SupplierWarehouseId,
            ProjectId = original.ProjectId
        };

        // Per ERPNext PR #65109 (commit d7feab165b): return must keep original receipt's supplier warehouse
        returnReceipt.ValidateReturnSupplierWarehouse(original.SupplierWarehouseId, original.ReceiptNumber);

        decimal currentNonRejectedReturnFgQty = 0m;
        foreach (var retItem in input.Items)
        {
            var origItem = originalItemsByItem[retItem.ItemId];
            var negativeQty = -Math.Abs(retItem.Qty);
            var candidateWarehouseId = retItem.WarehouseId
                ?? (retItem.ReturnQtyFromRejectedWarehouse ? origItem.RejectedWarehouseId : (origItem.WarehouseId ?? original.WarehouseId));

            // Per ERPNext commits aeb5278994, 0146c3b6d3, 7a711015db:
            // Treat a return row as rejected ONLY while flagged AND in the original rejected warehouse.
            // Rejected return rows have 0 service/RM cost (already in accepted qty); accepted returns use origItem.Rate.
            var isRejectedReturn = MyERP.Purchasing.DomainServices.SubcontractingManager.IsRejectedSubcontractingReturn(
                retItem.ReturnQtyFromRejectedWarehouse,
                candidateWarehouseId,
                origItem.RejectedWarehouseId);

            if (!isRejectedReturn)
            {
                currentNonRejectedReturnFgQty += Math.Abs(retItem.Qty);
            }

            var returnRate = isRejectedReturn ? 0m : origItem.Rate;

            returnReceipt.AddItem(new SubcontractingReceiptItem(
                Guid.NewGuid(),
                returnReceipt.Id,
                retItem.ItemId,
                retItem.ItemName,
                negativeQty,
                returnRate,
                origItem.ProjectId)
            {
                WarehouseId = candidateWarehouseId,
                RejectedWarehouseId = origItem.RejectedWarehouseId,
                ReturnQtyFromRejectedWarehouse = retItem.ReturnQtyFromRejectedWarehouse,
                CostCenterId = origItem.CostCenterId,
                ExpenseAccountId = origItem.ExpenseAccountId,
                ServiceExpenseAccountId = origItem.ServiceExpenseAccountId,
                SecondaryItemType = origItem.SecondaryItemType,
                ValuationType = origItem.ValuationType,
                CostAllocationPercentage = origItem.CostAllocationPercentage,
                BomSecondaryItemId = origItem.BomSecondaryItemId
            });
        }

        // Per ERPNext PR #66400: rebuild secondary items for accepted returns on running FG total;
        // omit rows rounding to 0 and allocate exact remaining secondary qty on the final return.
        var originalSecondaryItems = original.Items
            .Where(MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem)
            .ToList();
        if (originalSecondaryItems.Count > 0 && currentNonRejectedReturnFgQty > 0m)
        {
            var originalTotalFgQty = original.Items
                .Where(i => !MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem(i))
                .Sum(i => i.Qty);
            var priorReturnedFgQty = priorReturnedAcceptedByItem.Values.Sum();
            var priorSecondaryItems = priorReturns
                .SelectMany(r => r.Items)
                .Where(MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem)
                .ToList();

            foreach (var origSec in originalSecondaryItems)
            {
                decimal priorSecQty;
                if (origSec.BomSecondaryItemId.HasValue)
                {
                    priorSecQty = priorSecondaryItems
                        .Where(s => s.BomSecondaryItemId == origSec.BomSecondaryItemId)
                        .Sum(s => Math.Abs(s.Qty));
                }
                else
                {
                    // Per ERPNext commits b180098c37, 2f92fcf85f, 0263dc3b72, 4f03188e04:
                    // Legacy receipt rows without BomSecondaryItemId pair by (ItemId, SecondaryItemType)
                    // ranked by quantity so duplicate secondary items on the same receipt each track their own return qty.
                    var sameKeyOriginals = originalSecondaryItems
                        .Where(x => !x.BomSecondaryItemId.HasValue
                            && x.ItemId == origSec.ItemId
                            && x.SecondaryItemType == origSec.SecondaryItemType)
                        .OrderBy(x => Math.Abs(x.Qty))
                        .ThenBy(x => x.Id)
                        .ToList();
                    var rankIndex = sameKeyOriginals.FindIndex(x => x.Id == origSec.Id);
                    if (rankIndex < 0) rankIndex = 0;

                    priorSecQty = 0m;
                    foreach (var prRet in priorReturns)
                    {
                        var rankedRetSec = prRet.Items
                            .Where(MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem)
                            .Where(s => !s.BomSecondaryItemId.HasValue
                                && s.ItemId == origSec.ItemId
                                && s.SecondaryItemType == origSec.SecondaryItemType)
                            .OrderBy(s => Math.Abs(s.Qty))
                            .ThenBy(s => s.Id)
                            .ToList();
                        if (rankIndex < rankedRetSec.Count)
                        {
                            priorSecQty += Math.Abs(rankedRetSec[rankIndex].Qty);
                        }
                    }
                }

                var secReturnQty = MyERP.Purchasing.DomainServices.SubcontractingManager.CalculateReturnSecondaryQty(
                    originalTotalFgQty,
                    origSec.Qty,
                    priorReturnedFgQty,
                    currentNonRejectedReturnFgQty,
                    priorSecQty);

                if (secReturnQty <= 0m)
                {
                    continue;
                }

                returnReceipt.AddItem(new SubcontractingReceiptItem(
                    Guid.NewGuid(),
                    returnReceipt.Id,
                    origSec.ItemId,
                    origSec.ItemName,
                    -secReturnQty,
                    origSec.Rate,
                    origSec.ProjectId)
                {
                    WarehouseId = input.WarehouseId ?? origSec.WarehouseId ?? original.WarehouseId,
                    CostCenterId = origSec.CostCenterId,
                    ExpenseAccountId = origSec.ExpenseAccountId,
                    ServiceExpenseAccountId = origSec.ServiceExpenseAccountId,
                    SecondaryItemType = origSec.SecondaryItemType,
                    ValuationType = origSec.ValuationType,
                    CostAllocationPercentage = origSec.CostAllocationPercentage,
                    BomSecondaryItemId = origSec.BomSecondaryItemId
                });
            }
        }

        await _scrRepository.InsertAsync(returnReceipt, autoSave: true);
        return new SubcontractingReceiptDto
        {
            Id = returnReceipt.Id,
            ReceiptNumber = returnReceipt.ReceiptNumber,
            PostingDate = returnReceipt.PostingDate,
            SupplierId = returnReceipt.SupplierId,
            SubcontractingOrderId = returnReceipt.SubcontractingOrderId,
            WarehouseId = returnReceipt.WarehouseId,
            SupplierWarehouseId = returnReceipt.SupplierWarehouseId,
            ProjectId = returnReceipt.ProjectId,
            NetTotal = returnReceipt.NetTotal,
            Status = returnReceipt.Status,
            IsReturn = returnReceipt.IsReturn,
            ReturnAgainstReceiptId = returnReceipt.ReturnAgainstReceiptId,
            Items = returnReceipt.Items.Select(i => new SubcontractingReceiptItemDto
            {
                Id = i.Id,
                ItemId = i.ItemId,
                ItemName = i.ItemName,
                Qty = i.Qty,
                RejectedQty = i.RejectedQty,
                Rate = i.Rate,
                Amount = i.Amount,
                WarehouseId = i.WarehouseId,
                RejectedWarehouseId = i.RejectedWarehouseId,
                ReturnQtyFromRejectedWarehouse = i.ReturnQtyFromRejectedWarehouse,
                ExpenseAccountId = i.ExpenseAccountId,
                ServiceExpenseAccountId = i.ServiceExpenseAccountId,
                CostCenterId = i.CostCenterId,
                SecondaryItemType = i.SecondaryItemType,
                ValuationType = i.ValuationType,
                CostAllocationPercentage = i.CostAllocationPercentage,
                BomSecondaryItemId = i.BomSecondaryItemId,
            }).ToList()
        };
    }

    /// <summary>
    /// Lists Subcontracting Receipts (including returns) created against a given Subcontracting Order,
    /// newest first — needed by the UI to offer a return against a specific submitted receipt.
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseReceipts.Default)]
    public async Task<List<SubcontractingReceiptDto>> GetReceiptsForOrderAsync(Guid subcontractingOrderId)
    {
        var query = await _scrRepository.WithDetailsAsync(r => r.Items);
        var receipts = query
            .Where(r => r.SubcontractingOrderId == subcontractingOrderId)
            .OrderByDescending(r => r.CreationTime)
            .ToList();

        var submittedReturns = receipts
            .Where(r => r.IsReturn && r.Status == SubcontractingReceiptStatus.Submitted)
            .ToList();

        return receipts.Select(scr => new SubcontractingReceiptDto
        {
            Id = scr.Id,
            ReceiptNumber = scr.ReceiptNumber,
            PostingDate = scr.PostingDate,
            SupplierId = scr.SupplierId,
            SubcontractingOrderId = scr.SubcontractingOrderId,
            WarehouseId = scr.WarehouseId,
            SupplierWarehouseId = scr.SupplierWarehouseId,
            ProjectId = scr.ProjectId,
            NetTotal = scr.NetTotal,
            Status = scr.Status,
            IsReturn = scr.IsReturn,
            ReturnAgainstReceiptId = scr.ReturnAgainstReceiptId,
            HasRejectedQtyToReturn = MyERP.Purchasing.DomainServices.SubcontractingManager.HasRejectedQtyToReturn(
                scr, submittedReturns),
            Items = scr.Items.Select(i => new SubcontractingReceiptItemDto
            {
                Id = i.Id,
                ItemId = i.ItemId,
                ItemName = i.ItemName,
                Qty = i.Qty,
                RejectedQty = i.RejectedQty,
                Rate = i.Rate,
                Amount = i.Amount,
                WarehouseId = i.WarehouseId,
                RejectedWarehouseId = i.RejectedWarehouseId,
                ReturnQtyFromRejectedWarehouse = i.ReturnQtyFromRejectedWarehouse,
                ExpenseAccountId = i.ExpenseAccountId,
                ServiceExpenseAccountId = i.ServiceExpenseAccountId,
                CostCenterId = i.CostCenterId,
                SecondaryItemType = i.SecondaryItemType,
                ValuationType = i.ValuationType,
                CostAllocationPercentage = i.CostAllocationPercentage,
                BomSecondaryItemId = i.BomSecondaryItemId,
            }).ToList()
        }).ToList();
    }

    /// <summary>
    /// Computes summary metrics for a Subcontracting Receipt (Gotcha #5997).
    /// </summary>
    [Authorize(MyERPPermissions.PurchaseReceipts.Default)]
    public async Task<SubcontractingReceiptSummaryDto> GetReceiptSummaryAsync(Guid id)
    {
        var scr = await _scrRepository.GetAsync(id, includeDetails: true);
        string? returnAgainstNumber = null;
        if (scr.ReturnAgainstReceiptId.HasValue)
        {
            var orig = await _scrRepository.FindAsync(scr.ReturnAgainstReceiptId.Value);
            returnAgainstNumber = orig?.ReceiptNumber;
        }

        return new SubcontractingReceiptSummaryDto
        {
            Id = scr.Id,
            ReceiptNumber = scr.ReceiptNumber,
            Status = (int)scr.Status,
            NetTotal = scr.NetTotal,
            TotalReceivedQty = scr.Items.Sum(i => i.Qty),
            TotalItemsCount = scr.Items.Count,
            IsReturn = scr.IsReturn,
            ReturnAgainstReceiptId = scr.ReturnAgainstReceiptId,
            ReturnAgainstReceiptNumber = returnAgainstNumber
        };
    }

    private async Task<MyERP.Purchasing.DomainServices.SubcontractingRmConsumption[]> ResolveRmConsumptionsAsync(
        MyERP.Purchasing.DomainServices.SubcontractingManager scManager,
        SubcontractingReceipt scr,
        SubcontractingOrder sco,
        decimal totalReceivedFgQty,
        bool isCancel)
    {
        var backflushSetting = await SettingProvider.GetOrNullAsync(
            MyERPSettings.Buying.BackflushSubcontractBasedOn) ?? "BOM";

        var scoRmItemIds = sco.SuppliedItems.Select(si => si.ItemId).Distinct().ToHashSet();
        var sleRepo = LazyServiceProvider.LazyGetService<IRepository<StockLedgerEntry, Guid>>();

        if (isCancel && scr.IsReturn && sleRepo != null && scoRmItemIds.Count > 0)
        {
            var postedReturnSles = await sleRepo.GetListAsync(s =>
                s.VoucherType == "SubcontractingReceipt" &&
                s.VoucherId == scr.Id &&
                !s.IsCancelled &&
                s.QuantityChange > 0 &&
                scoRmItemIds.Contains(s.ItemId));

            if (postedReturnSles.Count > 0)
            {
                return postedReturnSles
                    .GroupBy(s => (s.ItemId, s.BatchId, (Guid?)s.WarehouseId))
                    .Select(g => new MyERP.Purchasing.DomainServices.SubcontractingRmConsumption
                    {
                        ItemId = g.Key.ItemId,
                        BatchId = g.Key.BatchId,
                        WarehouseId = g.Key.Item3,
                        ConsumedQty = -g.Sum(s => s.QuantityChange)
                    })
                    .ToArray();
            }
        }

        var wholeUnitRmItemIds = scr.IsReturn && sco.SuppliedItems.Any()
            ? await GetWholeUnitRmItemIdsAsync(scoRmItemIds)
            : null;

        // Per ERPNext PR #66545: Subcontracting Receipt returns take back the RM quantities
        // actually consumed on the original receipt in proportion to the returned FG qty,
        // capped at remaining unreturned qty across prior submitted returns.
        if (scr.IsReturn && scr.ReturnAgainstReceiptId.HasValue && sleRepo != null && scoRmItemIds.Count > 0)
        {
            var origScr = await _scrRepository.FindAsync(scr.ReturnAgainstReceiptId.Value, includeDetails: true);
            var origReceiptFgQty = origScr?.Items
                .Where(i => !MyERP.Purchasing.DomainServices.SubcontractingManager.IsSecondaryItem(i))
                .Sum(i => i.Qty) ?? 0m;

            if (origReceiptFgQty > 0m)
            {
                var origSles = await sleRepo.GetListAsync(s =>
                    s.VoucherType == "SubcontractingReceipt" &&
                    s.VoucherId == scr.ReturnAgainstReceiptId.Value &&
                    !s.IsCancelled &&
                    s.QuantityChange < 0 &&
                    scoRmItemIds.Contains(s.ItemId));

                if (origSles.Count > 0)
                {
                    var originalConsumedRms = origSles
                        .GroupBy(s => (s.ItemId, s.BatchId, (Guid?)s.WarehouseId))
                        .Select(g => (g.Key.ItemId, g.Key.BatchId, g.Key.Item3, g.Sum(s => -s.QuantityChange)))
                        .ToList();

                    var otherReturns = await _scrRepository.GetListAsync(r =>
                        r.IsReturn &&
                        r.ReturnAgainstReceiptId == scr.ReturnAgainstReceiptId.Value &&
                        r.Id != scr.Id &&
                        r.Status == SubcontractingReceiptStatus.Submitted);
                    var otherReturnIds = otherReturns.Select(r => r.Id).ToList();

                    var priorReturnedByRm = new Dictionary<(Guid ItemId, Guid? BatchId), decimal>();
                    if (otherReturnIds.Count > 0)
                    {
                        var priorSles = await sleRepo.GetListAsync(s =>
                            s.VoucherType == "SubcontractingReceipt" &&
                            s.VoucherId.HasValue &&
                            otherReturnIds.Contains(s.VoucherId.Value) &&
                            !s.IsCancelled &&
                            s.QuantityChange > 0 &&
                            scoRmItemIds.Contains(s.ItemId));

                        foreach (var g in priorSles.GroupBy(s => (s.ItemId, s.BatchId)))
                        {
                            priorReturnedByRm[g.Key] = g.Sum(s => s.QuantityChange);
                        }
                    }

                    return MyERP.Purchasing.DomainServices.SubcontractingManager.CalculateReturnRmFromReceipt(
                        originalConsumedRms,
                        origReceiptFgQty,
                        totalReceivedFgQty,
                        priorReturnedByRm,
                        wholeUnitRmItemIds);
                }
            }
        }

        return scManager.CalculateRmConsumption(sco, totalReceivedFgQty, backflushSetting, scr.IsReturn, wholeUnitRmItemIds);
    }

    private async Task<HashSet<Guid>?> GetWholeUnitRmItemIdsAsync(IReadOnlyCollection<Guid> rmItemIds)
    {
        var itemRepo = LazyServiceProvider.LazyGetService<IRepository<Item, Guid>>();
        var uomRepo = LazyServiceProvider.LazyGetService<IRepository<Uom, Guid>>();
        if (itemRepo == null || rmItemIds.Count == 0)
        {
            return null;
        }

        var rmItems = await itemRepo.GetListAsync(i => rmItemIds.Contains(i.Id));
        var wholeNumberUoms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (uomRepo != null)
        {
            var uoms = await uomRepo.GetListAsync(u => u.MustBeWholeNumber);
            foreach (var u in uoms) wholeNumberUoms.Add(u.Name);
        }

        return rmItems
            .Where(i => i.HasSerialNo || wholeNumberUoms.Contains(i.Uom))
            .Select(i => i.Id)
            .ToHashSet();
    }

    private async Task ValidateProjectsCompanyAsync(Guid companyId, IEnumerable<Guid> projectIds)
    {
        if (LazyServiceProvider == null)
            return;

        var distinctIds = projectIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinctIds.Count == 0)
            return;

        var projRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
        if (projRepo == null)
            return;

        foreach (var projId in distinctIds)
        {
            var proj = await projRepo.FindAsync(projId)
                ?? (await projRepo.GetQueryableAsync())?.FirstOrDefault(p => p.Id == projId);
            if (proj != null && companyId != Guid.Empty && proj.CompanyId != Guid.Empty && proj.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("projectCompany", proj.CompanyId)
                    .WithData("documentCompany", companyId);
            }
        }
    }
}
