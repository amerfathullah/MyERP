using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using MyERP.Projects.Entities;
using MyERP.Purchasing.DTOs;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Purchasing;

[Authorize(MyERPPermissions.MaterialRequests.Default)]
public class MaterialRequestAppService : ApplicationService, IMaterialRequestAppService
{
    private readonly IRepository<MaterialRequest, Guid> _repository;
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<FiscalYear, Guid> _fiscalYearRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly BudgetValidationService _budgetValidation;
    private readonly ItemDefaultsResolutionService _itemDefaultsResolution;

    public MaterialRequestAppService(
        IRepository<MaterialRequest, Guid> repository,
        IRepository<Item, Guid> itemRepository,
        IRepository<FiscalYear, Guid> fiscalYearRepository,
        IDocumentNumberGenerator numberGenerator,
        BudgetValidationService budgetValidation,
        ItemDefaultsResolutionService itemDefaultsResolution)
    {
        _repository = repository;
        _itemRepository = itemRepository;
        _fiscalYearRepository = fiscalYearRepository;
        _numberGenerator = numberGenerator;
        _budgetValidation = budgetValidation;
        _itemDefaultsResolution = itemDefaultsResolution;
    }

    public async Task<MaterialRequestDto> GetAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id, includeDetails: true);
        return ObjectMapper.Map<MaterialRequest, MaterialRequestDto>(entity);
    }

    public async Task<PagedResultDto<MaterialRequestDto>> GetListAsync(GetMaterialRequestListDto input)
    {
        var query = await _repository.GetQueryableAsync();

        if (input.RequestType.HasValue)
            query = query.Where(x => x.RequestType == input.RequestType.Value);
        if (input.CompanyId.HasValue)
            query = query.Where(x => x.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(x => x.RequestNumber.Contains(f));
        }
        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<Core.DocumentStatus>(input.Status, true, out var status))
            query = query.Where(x => x.Status == status);

        var totalCount = query.Count();
        var sorted = SortingHelper.ApplySorting(query, input.Sorting,
            q => q.OrderByDescending(x => x.CreationTime),
            ("requestNumber", x => (object)(x.RequestNumber ?? string.Empty)),
            ("requestDate", x => x.RequestDate),
            ("requestType", x => x.RequestType),
            ("status", x => x.Status));
        var items = sorted
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();

        return new PagedResultDto<MaterialRequestDto>(totalCount, items.Select(x => ObjectMapper.Map<MaterialRequest, MaterialRequestDto>(x)).ToList());
    }

    [Authorize(MyERPPermissions.MaterialRequests.Create)]
    public async Task<MaterialRequestDto> CreateAsync(CreateMaterialRequestDto input)
    {
        if (input.RequiredByDate.HasValue && input.RequiredByDate.Value.Date < input.RequestDate.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Required By Date cannot be before the Request Date.");
        }

        if (input.Items == null || input.Items.Count == 0)
            throw new Volo.Abp.BusinessException("MyERP:01007")
                .WithData("documentType", "Material Request");

        // Validate all items are active
        var itemIds = input.Items.Select(i => i.ItemId).ToArray();
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        await itemValidation.ValidateItemsForTransactionAsync(itemIds);

        await ValidateCompanyBoundariesAsync(input, input.CompanyId);

        var number = await _numberGenerator.GenerateAsync("MR", input.CompanyId);
        var entity = new MaterialRequest(
            GuidGenerator.Create(), input.CompanyId, number,
            input.RequestType, input.RequestDate, CurrentTenant.Id)
        {
            ProjectId = input.ProjectId,
            RequiredByDate = input.RequiredByDate,
            WorkOrderId = input.WorkOrderId,
            JobCardId = input.JobCardId,
            SourceWarehouseId = input.RequestType == MaterialRequestType.MaterialTransfer ? input.SourceWarehouseId : null,
            TargetWarehouseId = input.TargetWarehouseId,
            Notes = input.Notes,
        };
        entity.ClearSourceWarehouseIfNotTransfer();

        foreach (var item in input.Items)
        {
            entity.AddItem(
                item.ItemId,
                item.ItemName,
                item.Quantity,
                item.Uom,
                item.WarehouseId,
                item.SalesOrderId,
                item.SalesOrderItemId,
                item.ProjectId ?? input.ProjectId,
                item.ConversionFactor > 0 ? item.ConversionFactor : 1m,
                item.ProductionPlanId,
                item.ProductionPlanMrItemId,
                item.JobCardItemId,
                item.PriceListRate,
                item.Rate);
        }

        await ValidateItemsAgainstSalesOrderAsync(entity);
        await ValidateProductionPlanQuantitiesAsync(entity);

        await _repository.InsertAsync(entity);
        return ObjectMapper.Map<MaterialRequest, MaterialRequestDto>(entity);
    }

    [Authorize(MyERPPermissions.MaterialRequests.Edit)]
    public async Task<MaterialRequestDto> UpdateAsync(Guid id, CreateMaterialRequestDto input)
    {
        var entity = await _repository.GetAsync(id, includeDetails: true);
        if (entity.Status != Core.DocumentStatus.Draft)
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft material requests can be edited");

        if (input.CompanyId != Guid.Empty && input.CompanyId != entity.CompanyId)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("entityCompany", entity.CompanyId)
                .WithData("inputCompany", input.CompanyId);
        }

        if (input.RequiredByDate.HasValue && input.RequiredByDate.Value.Date < input.RequestDate.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Required By Date cannot be before the Request Date.");
        }

        if (input.Items == null || input.Items.Count == 0)
            throw new Volo.Abp.BusinessException("MyERP:01007")
                .WithData("documentType", "Material Request");

        // Validate all items are active
        var itemIds = input.Items.Select(i => i.ItemId).ToArray();
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        await itemValidation.ValidateItemsForTransactionAsync(itemIds);

        await ValidateCompanyBoundariesAsync(input, entity.CompanyId);

        entity.RequestType = input.RequestType;
        entity.RequestDate = input.RequestDate;
        entity.RequiredByDate = input.RequiredByDate;
        entity.ProjectId = input.ProjectId;
        entity.WorkOrderId = input.WorkOrderId;
        entity.JobCardId = input.JobCardId;
        entity.SourceWarehouseId = input.RequestType == MaterialRequestType.MaterialTransfer ? input.SourceWarehouseId : null;
        entity.TargetWarehouseId = input.TargetWarehouseId;
        entity.Notes = input.Notes;
        entity.ClearSourceWarehouseIfNotTransfer();

        entity.ClearItems();
        foreach (var item in input.Items)
        {
            entity.AddItem(
                item.ItemId,
                item.ItemName,
                item.Quantity,
                item.Uom,
                item.WarehouseId,
                item.SalesOrderId,
                item.SalesOrderItemId,
                item.ProjectId ?? input.ProjectId,
                item.ConversionFactor > 0 ? item.ConversionFactor : 1m,
                item.ProductionPlanId,
                item.ProductionPlanMrItemId,
                item.JobCardItemId,
                item.PriceListRate,
                item.Rate);
        }

        await ValidateItemsAgainstSalesOrderAsync(entity);
        await ValidateProductionPlanQuantitiesAsync(entity);

        await _repository.UpdateAsync(entity);
        return ObjectMapper.Map<MaterialRequest, MaterialRequestDto>(entity);
    }

    [Authorize(MyERPPermissions.MaterialRequests.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id);
        if (entity.Status != Core.DocumentStatus.Draft)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Only Draft Material Requests can be deleted; cancel instead.");
        }

        await _repository.DeleteAsync(entity);
    }

    [Authorize(MyERPPermissions.MaterialRequests.Submit)]
    public async Task<MaterialRequestDto> SubmitAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id, includeDetails: true);

        // Re-checked at submit per ERPNext's before_update_after_submit re-validation — RequiredByDate
        // has a public setter and could have been changed after Create.
        if (entity.RequiredByDate.HasValue && entity.RequiredByDate.Value.Date < entity.RequestDate.Date)
        {
            throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Required By Date cannot be before the Request Date.");
        }

        await ValidateItemsAgainstSalesOrderAsync(entity);
        await ValidateProductionPlanQuantitiesAsync(entity);

        // Budget validation (Level 1: MR enforcement) — only for Purchase type
        if (entity.RequestType == MaterialRequestType.Purchase)
        {
            var requestDay = entity.RequestDate.Date;
            var nextDay = requestDay == DateTime.MaxValue.Date ? DateTime.MaxValue : requestDay.AddDays(1);
            var fiscalYear = (await _fiscalYearRepository.GetQueryableAsync())
                .Where(fy => fy.CompanyId == entity.CompanyId
                             && fy.StartDate < nextDay
                             && fy.EndDate >= requestDay)
                .OrderBy(fy => fy.IsClosed)
                .ThenByDescending(fy => fy.StartDate)
                .FirstOrDefault();

            if (fiscalYear != null)
            {
                // Batch load item data (price only — expense account resolved via fallback chain below)
                var mrItemIds = entity.Items.Select(i => i.ItemId).Distinct().ToArray();
                var itemQuery = await _itemRepository.GetQueryableAsync();
                var itemData = itemQuery
                    .Where(i => mrItemIds.Contains(i.Id))
                    .Select(i => new { i.Id, i.StandardBuyingPrice })
                    .ToDictionary(i => i.Id);

                var budgetItems = new List<BudgetCheckItem>();
                foreach (var mrItem in entity.Items)
                {
                    if (!itemData.TryGetValue(mrItem.ItemId, out var item)) continue;

                    // Falls back to Item Default -> Item Group hierarchy when the item has no expense account of its own
                    var expenseAccountId = await _itemDefaultsResolution.ResolveExpenseAccountAsync(mrItem.ItemId, entity.CompanyId);
                    if (!expenseAccountId.HasValue) continue;

                    // Use MR item rate if set (e.g. from Buying Price List), else item's standard buying price or 1m as estimate
                    var unitRate = mrItem.Rate > 0m ? mrItem.Rate : (item.StandardBuyingPrice ?? 1m);
                    var estimatedAmount = mrItem.Quantity * unitRate;
                    budgetItems.Add(new BudgetCheckItem(
                        expenseAccountId.Value,
                        estimatedAmount,
                        null,
                        mrItem.ProjectId ?? entity.ProjectId));
                }

                if (budgetItems.Any())
                {
                    await _budgetValidation.ValidateForMaterialRequestAsync(
                        entity.CompanyId, fiscalYear.Id, entity.RequestDate, budgetItems, entity.TenantId);
                }
            }
        }

        entity.Submit();
        await _repository.UpdateAsync(entity);
        await ApplyIndentedQtyAsync(entity, sign: 1);
        await ApplySalesOrderRequestedQtyAsync(entity, sign: 1);
        await ApplyJobCardRequestedQtyAsync(entity);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "MaterialRequest", entity.Id, "Submitted",
            entity.CompanyId, entity.RequestNumber, "Draft", "Submitted",
            CurrentUser.Id, tenantId: entity.TenantId));

        return ObjectMapper.Map<MaterialRequest, MaterialRequestDto>(entity);
    }

    [Authorize(MyERPPermissions.MaterialRequests.Cancel)]
    public async Task<MaterialRequestDto> CancelAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id, includeDetails: true);

        // Guard: cannot cancel Material Request while active Purchase Orders or Work Orders reference it
        var mrItemIds = entity.Items.Select(i => i.Id).ToList();
        var poRepo = LazyServiceProvider.LazyGetService<IRepository<PurchaseOrder, Guid>>();
        if (poRepo != null && mrItemIds.Count > 0)
        {
            var poQuery = await poRepo.WithDetailsAsync(p => p.Items);
            var hasActivePo = poQuery.Any(po =>
                po.Status != Core.DocumentStatus.Draft
                && po.Status != Core.DocumentStatus.Cancelled
                && po.Items.Any(i => i.MaterialRequestItemId.HasValue && mrItemIds.Contains(i.MaterialRequestItemId.Value)));
            if (hasActivePo)
            {
                throw new Volo.Abp.BusinessException("MyERP:01010")
                    .WithData("documentType", "Material Request")
                    .WithData("dependent", "Purchase Order");
            }
        }

        var woRepo = LazyServiceProvider.LazyGetService<IRepository<Manufacturing.Entities.WorkOrder, Guid>>();
        if (woRepo != null)
        {
            var woQuery = await woRepo.GetQueryableAsync();
            var hasActiveWo = woQuery.Any(wo =>
                wo.MaterialRequestId == entity.Id
                && wo.Status != Manufacturing.WorkOrderStatus.Draft
                && wo.Status != Manufacturing.WorkOrderStatus.Cancelled);
            if (hasActiveWo)
            {
                throw new Volo.Abp.BusinessException("MyERP:01010")
                    .WithData("documentType", "Material Request")
                    .WithData("dependent", "Work Order");
            }
        }

        // Guard: cannot cancel Material Request while active Stock Entries reference its items (ERPNext back-link check)
        var seRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        if (seRepo != null && mrItemIds.Count > 0)
        {
            var hasActiveSe = (await seRepo.WithDetailsAsync(s => s.Items)).Any(se =>
                se.Status != Core.DocumentStatus.Draft
                && se.Status != Core.DocumentStatus.Cancelled
                && se.Items.Any(i => i.MaterialRequestItemId.HasValue && mrItemIds.Contains(i.MaterialRequestItemId.Value)));
            if (!hasActiveSe)
            {
                hasActiveSe = (await seRepo.GetQueryableAsync()).Any(se =>
                    se.Status != Core.DocumentStatus.Draft
                    && se.Status != Core.DocumentStatus.Cancelled
                    && se.Items.Any(i => i.MaterialRequestItemId.HasValue && mrItemIds.Contains(i.MaterialRequestItemId.Value)));
            }
            if (hasActiveSe)
            {
                throw new Volo.Abp.BusinessException("MyERP:01010")
                    .WithData("documentType", "Material Request")
                    .WithData("dependent", "Stock Entry");
            }
        }

        entity.Cancel();
        await _repository.UpdateAsync(entity);
        await ApplyIndentedQtyAsync(entity, sign: -1);
        await ApplySalesOrderRequestedQtyAsync(entity, sign: -1);
        await ApplyJobCardRequestedQtyAsync(entity);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "MaterialRequest", entity.Id, "Cancelled",
            entity.CompanyId, entity.RequestNumber, "Submitted", "Cancelled",
            CurrentUser.Id, tenantId: entity.TenantId));

        return ObjectMapper.Map<MaterialRequest, MaterialRequestDto>(entity);
    }

    [Authorize(MyERPPermissions.MaterialRequests.Edit)]
    public async Task<MaterialRequestDto> StopAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id, includeDetails: true);
        entity.Stop();
        await _repository.UpdateAsync(entity);
        await ApplyIndentedQtyAsync(entity, sign: -1);
        await ApplySalesOrderRequestedQtyAsync(entity, sign: -1);
        await ApplyJobCardRequestedQtyAsync(entity);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "MaterialRequest", entity.Id, "Stopped",
            entity.CompanyId, entity.RequestNumber, "Submitted", "Closed",
            CurrentUser.Id, tenantId: entity.TenantId));

        return ObjectMapper.Map<MaterialRequest, MaterialRequestDto>(entity);
    }

    [Authorize(MyERPPermissions.MaterialRequests.Edit)]
    public async Task<MaterialRequestDto> ReopenAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id, includeDetails: true);
        entity.Reopen();
        await _repository.UpdateAsync(entity);
        await ApplyIndentedQtyAsync(entity, sign: 1);
        await ApplySalesOrderRequestedQtyAsync(entity, sign: 1);
        await ApplyJobCardRequestedQtyAsync(entity);

        var activityRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.DocumentActivityLog, Guid>>();
        await activityRepo.InsertAsync(new MyERP.Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "MaterialRequest", entity.Id, "Reopened",
            entity.CompanyId, entity.RequestNumber, "Closed", "Submitted",
            CurrentUser.Id, tenantId: entity.TenantId));

        return ObjectMapper.Map<MaterialRequest, MaterialRequestDto>(entity);
    }

    /// <summary>
    /// Updates SalesOrderItem.RequestedQty on MR submit (+1) and cancel (-1) per ERPNext PR #52835, #52825.
    /// </summary>
    private async Task ApplySalesOrderRequestedQtyAsync(MaterialRequest entity, int sign)
    {
        var soItems = entity.Items.Where(i => i.SalesOrderId.HasValue && i.SalesOrderItemId.HasValue).ToList();
        if (!soItems.Any()) return;

        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
        var soGroups = soItems.GroupBy(i => i.SalesOrderId!.Value);
        foreach (var group in soGroups)
        {
            var so = await soRepo.FindAsync(group.Key);
            if (so == null) continue;

            foreach (var mrItem in group)
            {
                var targetSoItem = so.Items.FirstOrDefault(i => i.Id == mrItem.SalesOrderItemId!.Value);
                if (targetSoItem != null)
                {
                    targetSoItem.RequestedQty = Math.Max(0, targetSoItem.RequestedQty + (sign * mrItem.Quantity));
                }
            }
            await soRepo.UpdateAsync(so);
        }
    }

    /// <summary>
    /// Updates JobCard.RequestedQty from linked Material Requests per ERPNext PR #60650 (commit 15c19b0931).
    /// </summary>
    private async Task ApplyJobCardRequestedQtyAsync(MaterialRequest entity)
    {
        if (!entity.JobCardId.HasValue) return;

        var jcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Manufacturing.Entities.JobCard, Guid>>();
        var jc = await jcRepo.FindAsync(entity.JobCardId.Value);
        if (jc != null)
        {
            var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Manufacturing.Entities.WorkOrder, Guid>>();
            var jcManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.JobCardManager>();
            await jcManager.UpdateRequestedQtyAsync(jc, woRepo, _repository);
            await jcRepo.UpdateAsync(jc, autoSave: true);
        }
    }

    /// <summary>
    /// Per material-request-rfq-full.md's Submit/Cancel effects: updates Bin.IndentedQty ("requested
    /// but not yet fulfilled") for every stock item with a warehouse set.
    /// Per ERPNext PR #59652 / commit 3e6deac96e (stock_balance.py get_indented_qty):
    /// Inward types (Purchase, Manufacture, Customer Provided, Material Transfer) increase indented qty (+sign).
    /// Outward types (Material Issue) decrease indented qty (-sign) because outward requested qty reduces projected stock.
    /// </summary>
    private async Task ApplyIndentedQtyAsync(MaterialRequest entity, int sign)
    {
        var candidateItemIds = entity.Items.Where(i => i.WarehouseId.HasValue)
            .Select(i => i.ItemId).Distinct().ToArray();
        if (candidateItemIds.Length == 0) return;

        var itemQuery = await _itemRepository.GetQueryableAsync();
        var stockItemIds = itemQuery
            .Where(i => candidateItemIds.Contains(i.Id) && i.MaintainStock)
            .Select(i => i.Id)
            .ToHashSet();
        if (stockItemIds.Count == 0) return;

        var binService = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.BinService>();
        var typeSign = entity.RequestType == MaterialRequestType.MaterialIssue ? -1 : 1;
        foreach (var item in entity.Items.Where(i => i.WarehouseId.HasValue && stockItemIds.Contains(i.ItemId)))
        {
            // Per ERPNext stock_balance.py get_indented_qty: only pending (unfulfilled) qty in stock UOM affects Bin.IndentedQty
            var factor = item.ConversionFactor > 0m ? item.ConversionFactor : 1m;
            var pendingStockQty = Math.Max(0m, (item.Quantity - item.OrderedQuantity) * factor);
            if (pendingStockQty <= 0m) continue;

            await binService.UpdateIndentedQtyAsync(
                item.ItemId, item.WarehouseId!.Value, sign * typeSign * pendingStockQty, entity.TenantId);
        }
    }

    /// <summary>
    /// Gets the fulfillment status of a Material Request.
    /// Per ERPNext: MR is fully fulfilled when all items are ordered/transferred at ≥99.99%.
    /// </summary>
    public async Task<MrFulfillmentStatusDto> GetFulfillmentStatusAsync(Guid id)
    {
        var entity = await _repository.GetAsync(id, includeDetails: true);
        var mrManager = LazyServiceProvider
            .LazyGetRequiredService<MyERP.Purchasing.DomainServices.MaterialRequestManager>();

        var isFullyFulfilled = mrManager.IsFullyFulfilled(entity);

        var items = entity.Items.Select(item => new MrItemFulfillmentDto
        {
            ItemId = item.ItemId,
            RequestedQty = item.Quantity,
            OrderedQty = item.OrderedQuantity,
            ReceivedQty = item.ReceivedQuantity,
            PendingQty = MyERP.Purchasing.DomainServices.MaterialRequestManager.GetPendingQty(item),
            PerOrdered = item.Quantity > 0 ? Math.Round(item.OrderedQuantity / item.Quantity * 100, 2) : 0,
            PerReceived = item.Quantity > 0 ? Math.Round(item.ReceivedQuantity / item.Quantity * 100, 2) : 0,
        }).ToList();

        return new MrFulfillmentStatusDto
        {
            MaterialRequestId = entity.Id,
            IsFullyFulfilled = isFullyFulfilled,
            Items = items,
        };
    }

    /// <summary>
    /// Validates Material Request items against linked Sales Order lines (gotcha upstream #58443).
    /// If an item line links to a Sales Order, verifies item matches, UOM matches, and conversion factor matches.
    /// </summary>
    private async Task ValidateItemsAgainstSalesOrderAsync(MaterialRequest mr)
    {
        if (!mr.Items.Any(i => i.SalesOrderId.HasValue))
            return;

        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
        var mrManager = LazyServiceProvider.LazyGetRequiredService<MyERP.Purchasing.DomainServices.MaterialRequestManager>();
        await mrManager.ValidateWithSalesOrderAsync(mr, soRepo);
    }

    private async Task ValidateCompanyBoundariesAsync(CreateMaterialRequestDto input, Guid companyId)
    {
        var allProjectIds = input.Items
            .Where(i => i.ProjectId.HasValue)
            .Select(i => i.ProjectId!.Value)
            .ToList();
        if (input.ProjectId.HasValue)
        {
            allProjectIds.Add(input.ProjectId.Value);
        }
        allProjectIds = allProjectIds.Distinct().ToList();

        if (allProjectIds.Count > 0)
        {
            var projRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Projects.Entities.Project, Guid>>();
            var projects = await projRepo.GetListAsync(p => allProjectIds.Contains(p.Id));
            var projMismatch = projects.FirstOrDefault(p => p.CompanyId != companyId);
            if (projMismatch != null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("projectCompany", projMismatch.CompanyId)
                    .WithData("materialRequestCompany", companyId);
            }
        }

        if (input.WorkOrderId.HasValue)
        {
            var woRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Manufacturing.Entities.WorkOrder, Guid>>();
            var wo = await woRepo.FindAsync(input.WorkOrderId.Value);
            if (wo != null && wo.CompanyId != companyId)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("workOrderCompany", wo.CompanyId)
                    .WithData("materialRequestCompany", companyId);
            }
        }

        var allWarehouseIds = input.Items
            .Where(i => i.WarehouseId.HasValue)
            .Select(i => i.WarehouseId!.Value)
            .ToList();
        if (input.SourceWarehouseId.HasValue)
            allWarehouseIds.Add(input.SourceWarehouseId.Value);
        if (input.TargetWarehouseId.HasValue)
            allWarehouseIds.Add(input.TargetWarehouseId.Value);
        allWarehouseIds = allWarehouseIds.Distinct().ToList();

        if (allWarehouseIds.Count > 0)
        {
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>();
            var warehouses = await whRepo.GetListAsync(w => allWarehouseIds.Contains(w.Id));
            var whMismatch = warehouses.FirstOrDefault(w => w.CompanyId != companyId);
            if (whMismatch != null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("warehouseCompany", whMismatch.CompanyId)
                    .WithData("materialRequestCompany", companyId);
            }
            // Per ERPNext PR #70547: group warehouses cannot be used on stock transaction rows
            var groupWarehouse = warehouses.FirstOrDefault(w => w.IsGroup);
            if (groupWarehouse != null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group warehouse '{groupWarehouse.Name}' cannot be used in stock transactions.");
            }
        }

        var linkedSoIds = input.Items
            .Where(i => i.SalesOrderId.HasValue)
            .Select(i => i.SalesOrderId!.Value)
            .Distinct()
            .ToList();
        if (linkedSoIds.Count > 0)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
            var salesOrders = await soRepo.GetListAsync(s => linkedSoIds.Contains(s.Id));
            var soMismatch = salesOrders.FirstOrDefault(s => s.CompanyId != companyId);
            if (soMismatch != null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("salesOrderCompany", soMismatch.CompanyId)
                    .WithData("materialRequestCompany", companyId);
            }

            // ERPNext check_for_on_hold_or_closed_status("Sales Order", "sales_order")
            var closedSo = salesOrders.FirstOrDefault(s => s.Status == Core.DocumentStatus.Closed);
            if (closedSo != null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.LinkedSalesOrderClosed)
                    .WithData("salesOrderNumber", closedSo.OrderNumber);
            }
        }

        var linkedSoItemIds = input.Items
            .Where(i => i.SalesOrderItemId.HasValue)
            .Select(i => i.SalesOrderItemId!.Value)
            .Distinct()
            .ToList();
        if (linkedSoItemIds.Count > 0)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Sales.Entities.SalesOrder, Guid>>();
            var soQuery = await soRepo.GetQueryableAsync();
            var crossCompanySo = soQuery
                .Where(so => so.Items.Any(i => linkedSoItemIds.Contains(i.Id)) && so.CompanyId != companyId)
                .FirstOrDefault();
            if (crossCompanySo != null)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("salesOrderCompany", crossCompanySo.CompanyId)
                    .WithData("materialRequestCompany", companyId);
            }
        }

        var itemIds = input.Items.Select(i => i.ItemId).Distinct().ToList();
        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "MaterialRequest", companyId,
            itemIds: itemIds,
            warehouseIds: allWarehouseIds.Count > 0 ? allWarehouseIds : null);
    }

    /// <summary>
    /// Validates requested quantities against linked Production Plan items.
    /// Per ERPNext PR #59615 (commit ee3346fe4f): validates that neither an individual row nor
    /// the combined requested quantity across repeated references to the same plan item exceeds available_qty.
    /// </summary>
    private async Task ValidateProductionPlanQuantitiesAsync(MaterialRequest entity)
    {
        var planLinkedItems = entity.Items
            .Where(i => i.ProductionPlanMrItemId.HasValue)
            .ToList();

        if (!planLinkedItems.Any()) return;

        var planItemIds = planLinkedItems
            .Select(i => i.ProductionPlanMrItemId!.Value)
            .Distinct()
            .ToList();

        var ppItemRepo = LazyServiceProvider
            .LazyGetRequiredService<IRepository<Manufacturing.Entities.ProductionPlanMrItem, Guid>>();
        var ppItems = (await ppItemRepo.GetListAsync(pi => planItemIds.Contains(pi.Id))) ?? new List<Manufacturing.Entities.ProductionPlanMrItem>();
        var ppItemMap = ppItems.ToDictionary(pi => pi.Id);

        var requestedTotals = planLinkedItems
            .GroupBy(i => i.ProductionPlanMrItemId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));

        foreach (var item in planLinkedItems)
        {
            if (!ppItemMap.TryGetValue(item.ProductionPlanMrItemId!.Value, out var planRow))
                continue;

            var limit = planRow.AvailableQty > 0 ? planRow.AvailableQty : planRow.PlannedQty;
            var combinedTotal = requestedTotals[item.ProductionPlanMrItemId!.Value];

            if (item.Quantity > limit || combinedTotal > limit)
            {
                throw new Volo.Abp.BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Quantity cannot be greater than {limit} for Item {item.ItemName}");
            }
        }
    }

    /// <summary>
    /// Creates Work Orders from this Material Request if it is a submitted Manufacture request.
    /// Per ERPNext stock/doctype/material_request/material_request.py:raise_work_orders (PR #59584 / commit 6e24ef9cce).
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<MyERP.Manufacturing.BatchCreateWorkOrdersResultDto> RaiseWorkOrdersAsync(Guid id)
    {
        var mfgAppService = LazyServiceProvider.LazyGetRequiredService<MyERP.Manufacturing.IManufacturingAppService>();
        return await mfgAppService.CreateWorkOrdersFromMaterialRequestAsync(id);
    }

    /// <summary>
    /// Updates Material Request item rates from the selected Buying Price List.
    /// Per ERPNext stock/doctype/material_request/material_request.py update_item_rates (commit e65c791473):
    /// updates PriceListRate, Rate, and Amount on each matching item.
    /// </summary>
    [Authorize(MyERPPermissions.MaterialRequests.Edit)]
    public async Task<MaterialRequestDto> UpdateItemRatesAsync(Guid id, Guid buyingPriceListId)
    {
        var entity = await _repository.GetAsync(id, includeDetails: true);
        var itemPriceRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ItemPrice, Guid>>();
        var itemIds = entity.Items.Select(i => i.ItemId).Distinct().ToList();
        var priceQuery = await itemPriceRepo.GetQueryableAsync();
        var prices = priceQuery
            .Where(p => p.PriceListId == buyingPriceListId && itemIds.Contains(p.ItemId))
            .ToList()
            .Where(p => p.IsValidOnDate(entity.RequestDate))
            .ToList();

        entity.UpdateItemRatesFromPriceList(mrItem =>
        {
            var uomMatch = prices
                .Where(p => p.ItemId == mrItem.ItemId
                         && string.Equals(p.Uom, mrItem.Uom, StringComparison.OrdinalIgnoreCase)
                         && p.MinQty <= mrItem.Quantity)
                .OrderByDescending(p => p.MinQty)
                .FirstOrDefault();
            if (uomMatch != null)
                return uomMatch.PriceListRate;

            var anyMatch = prices
                .Where(p => p.ItemId == mrItem.ItemId && p.MinQty <= mrItem.Quantity)
                .OrderByDescending(p => p.MinQty)
                .FirstOrDefault();
            return anyMatch?.PriceListRate;
        });

        await _repository.UpdateAsync(entity, autoSave: true);
        return ObjectMapper.Map<MaterialRequest, MaterialRequestDto>(entity);
    }
}