using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Core.DomainServices;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Manufacturing.Services;
using MyERP.Permissions;
using MyERP.Purchasing;
using MyERP.Purchasing.DTOs;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Shared;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Manufacturing;

[Authorize(MyERPPermissions.Manufacturing.Default)]
[RemoteService(false)] // Explicit controller in HttpApi project handles routing
public class ManufacturingAppService : ApplicationService, IManufacturingAppService
{
    private readonly IRepository<BillOfMaterials, Guid> _bomRepository;
    private readonly IRepository<WorkOrder, Guid> _workOrderRepository;
    private readonly IRepository<MaterialRequest, Guid> _materialRequestRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly StockValuationService _valuationService;
    private readonly BinService _binService;

    public ManufacturingAppService(
        IRepository<BillOfMaterials, Guid> bomRepository,
        IRepository<WorkOrder, Guid> workOrderRepository,
        IRepository<MaterialRequest, Guid> materialRequestRepository,
        IDocumentNumberGenerator numberGenerator,
        StockValuationService valuationService,
        BinService binService)
    {
        _bomRepository = bomRepository;
        _workOrderRepository = workOrderRepository;
        _materialRequestRepository = materialRequestRepository;
        _numberGenerator = numberGenerator;
        _valuationService = valuationService;
        _binService = binService;
    }

    // === BOM ===

    public async Task<BomDto> GetBomAsync(Guid id)
    {
        var bom = await _bomRepository.GetAsync(id, includeDetails: true);
        var dto = ObjectMapper.Map<BillOfMaterials, BomDto>(bom);

        // Resolve finished good item name (entity only stores ItemId)
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        var fgItem = await itemRepo.FindAsync(bom.ItemId);
        if (fgItem != null)
            dto.ItemName = fgItem.ItemName;

        return dto;
    }

    public async Task<PagedResultDto<BomDto>> GetBomListAsync(CompanyFilteredPagedRequestDto input)
    {
        var query = await _bomRepository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(b => b.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(b => b.BomNumber.Contains(f));
        }
        var totalCount = query.Count();
        var items = query.OrderByDescending(b => b.CreationTime)
            .Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<BomDto>(totalCount, items.Select(ObjectMapper.Map<BillOfMaterials, BomDto>).ToList());
    }

    /// <summary>
    /// Loads BOM component Item master records for stock UOM / variant template resolution
    /// per ERPNext PR #70557 (fix/bom-conversion-factor-like-form).
    /// </summary>
    private async Task<Dictionary<Guid, MyERP.Inventory.Entities.Item>> LoadBomComponentItemsAsync(
        IReadOnlyList<CreateBomItemDto> bomItems)
    {
        var result = new Dictionary<Guid, MyERP.Inventory.Entities.Item>();
        var itemRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        if (itemRepo == null || bomItems.Count == 0)
            return result;

        var compItemIds = bomItems.Select(i => i.ItemId).Distinct().ToList();
        var compItemQuery = await itemRepo.GetQueryableAsync();
        return compItemQuery
            .Where(i => compItemIds.Contains(i.Id))
            .ToDictionary(i => i.Id);
    }

    private MyERP.Inventory.DomainServices.UomConversionService? GetOptionalUomConversionService()
        => LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.UomConversionService>();

    /// <summary>
    /// Resolves BOM operations from a linked Routing per ERPNext commit 6b88c48720
    /// (<c>BOM.set_routing_operations</c> / <c>is_routing_changed_alone</c>):
    /// populates operations from the Routing when <c>WithOperations</c> is enabled and either
    /// no operations were supplied or only <c>RoutingId</c> changed on update while operations
    /// still match the previous routing's sequence.
    /// </summary>
    private async Task<List<CreateBomOperationDto>> ResolveBomOperationsFromRoutingAsync(
        Guid? routingId,
        bool withOperations,
        List<CreateBomOperationDto> inputOperations,
        Guid? defaultTargetWarehouseId,
        bool routingChanged,
        IReadOnlyList<Guid>? previousOperationIds = null)
    {
        if (!routingId.HasValue)
            return inputOperations;

        var routingRepo = LazyServiceProvider?.LazyGetService<IRepository<Routing, Guid>>();
        if (routingRepo == null)
            return inputOperations;

        var routing = await routingRepo.FindAsync(routingId.Value, includeDetails: true);
        if (routing == null)
            return inputOperations;

        if (routingChanged && routing.IsDisabled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Routing '{routing.Name}' is disabled and cannot be used on a BOM.");
        }

        if (!withOperations)
            return inputOperations;

        var isRoutingChangedAlone = routingChanged
            && previousOperationIds != null
            && previousOperationIds.SequenceEqual(
                inputOperations.OrderBy(o => o.SequenceId).Select(o => o.OperationId));

        if (inputOperations.Count > 0 && !isRoutingChangedAlone)
            return inputOperations;

        if (routing.Operations.Count == 0)
            return inputOperations;

        return routing.Operations
            .OrderBy(o => o.SequenceId)
            .Select(o => new CreateBomOperationDto
            {
                OperationId = o.OperationId,
                SequenceId = o.SequenceId,
                TimeInMins = o.TimeInMins,
                WorkstationId = o.WorkstationId,
                WorkstationHourRate = o.HourRate,
                BatchSize = (int)o.BatchSize,
                FixedTime = o.IsFixedTime ? o.TimeInMins : 0m,
                BatchSplit = o.BatchSplit,
                WeightPerPiece = o.WeightPerPiece,
                Description = o.Description,
                TargetWarehouseId = defaultTargetWarehouseId,
            })
            .ToList();
    }

    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<BomDto> CreateBomAsync(CreateBomDto input)
    {
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));
        Check.NotDefaultOrNull<Guid>(input.ItemId, nameof(input.ItemId));
        if (input.Items == null || input.Items.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        await ValidateNoFixedAssetBomItemsAsync(input.Items.Select(i => i.ItemId));

        var allBomItemIds = new[] { input.ItemId }
            .Concat(input.Items.Select(i => i.ItemId))
            .Concat((input.SecondaryItems ?? Enumerable.Empty<CreateBomSecondaryItemDto>()).Select(s => s.ItemId))
            .Concat(input.Operations.Where(o => o.FinishedGoodItemId.HasValue).Select(o => o.FinishedGoodItemId!.Value));
        await ValidateNoDisabledBomItemsAsync(allBomItemIds);

        await ValidateBomCompanyAsync(input.CompanyId, input.ItemId, input.Items.Select(i => i.ItemId),
            input.SourceWarehouseId, input.TargetWarehouseId, input.ScrapWarehouseId);

        var number = await _numberGenerator.GenerateAsync("BOM", input.CompanyId);
        var bom = new BillOfMaterials(GuidGenerator.Create(), input.CompanyId, number, input.ItemId, CurrentTenant.Id)
        {
            Quantity = input.Quantity,
            Uom = input.Uom,
            IsDefault = input.IsDefault,
            WithOperations = input.WithOperations || input.Operations.Count > 0,
            IsPhantomBom = input.IsPhantomBom,
            FgBasedOperatingCost = input.FgBasedOperatingCost,
            OperatingCostPerBomQuantity = input.OperatingCostPerBomQuantity,
            SourceWarehouseId = input.SourceWarehouseId,
            TargetWarehouseId = input.TargetWarehouseId,
            RoutingId = input.RoutingId,
            ScrapWarehouseId = input.ScrapWarehouseId,
            ProcessLossPercentage = input.ProcessLossPercentage,
            SetQtyBasedOnPercentage = input.SetQtyBasedOnPercentage,
        };

        var bomComponentItemMap = await LoadBomComponentItemsAsync(input.Items);
        var uomConversionService = GetOptionalUomConversionService();

        foreach (var item in input.Items)
        {
            var rate = item.Rate;
            if (item.SubBomId.HasValue && item.SubBomId.Value != Guid.Empty)
            {
                // PR #64463 / commit 4ab6adb935: BOM row sub-BOM must produce the row item
                var bomValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Manufacturing.DomainServices.BomValidationService>();
                var subBom = await bomValidation.ValidateProductionBomAsync(item.ItemId, item.SubBomId.Value, bom.CompanyId != Guid.Empty ? bom.CompanyId : input.CompanyId);

                if (item.SetRateOfSubAssemblyItemBasedOnBom && rate == 0)
                {
                    rate = subBom.UnitCost;
                }
            }

            bomComponentItemMap.TryGetValue(item.ItemId, out var compItem);
            var stockUom = !string.IsNullOrWhiteSpace(compItem?.Uom) ? compItem.Uom : "Unit";
            var effectiveUom = !string.IsNullOrWhiteSpace(item.Uom) ? item.Uom : stockUom;
            var conversionFactor = 1m;
            if (!string.Equals(effectiveUom, stockUom, StringComparison.OrdinalIgnoreCase)
                && uomConversionService != null)
            {
                conversionFactor = await uomConversionService.GetConversionFactorAsync(
                    item.ItemId, effectiveUom, stockUom, compItem?.VariantOfId);
            }

            bom.AddItem(new BomItem(
                GuidGenerator.Create(), bom.Id, item.ItemId, item.ItemName, item.Quantity, rate,
                uom: effectiveUom, conversionFactor: conversionFactor, stockUom: stockUom)
            {
                Percentage = item.Percentage,
                IsBalanceItem = item.IsBalanceItem,
                DoNotExplode = item.DoNotExplode,
                SubBomId = item.SubBomId,
                SetRateOfSubAssemblyItemBasedOnBom = item.SetRateOfSubAssemblyItemBasedOnBom,
            });
        }

        // Per ERPNext commit 6b88c48720 (set_routing_operations): populate operations from Routing when empty
        var effectiveCreateOperations = await ResolveBomOperationsFromRoutingAsync(
            bom.RoutingId,
            bom.WithOperations,
            input.Operations,
            input.TargetWarehouseId,
            routingChanged: bom.RoutingId.HasValue);

        // Add operations (sorted by SequenceId to enforce monotonic insertion)
        foreach (var op in effectiveCreateOperations.OrderBy(o => o.SequenceId))
        {
            var bomOp = new BomOperation(GuidGenerator.Create(), bom.Id, op.OperationId,
                op.SequenceId, op.TimeInMins, op.WorkstationId, CurrentTenant.Id)
            {
                WorkstationTypeId = op.WorkstationTypeId,
                BatchSize = op.BatchSize,
                FixedTime = op.FixedTime,
                Description = op.Description,
                IsSubcontracted = op.IsSubcontracted,
                QualityInspectionRequired = op.QualityInspectionRequired,
                FinishedGoodItemId = op.FinishedGoodItemId,
                SetCostBasedOnBomQty = op.SetCostBasedOnBomQty,
                TargetWarehouseId = op.TargetWarehouseId ?? input.TargetWarehouseId,
            };
            var hourRate = op.WorkstationHourRate;
            if (hourRate <= 0)
            {
                if (op.WorkstationId.HasValue)
                {
                    var wsRepo = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Domain.Repositories.IRepository<Workstation, Guid>>();
                    var ws = await wsRepo.FindAsync(op.WorkstationId.Value);
                    if (ws != null && ws.HourRate > 0)
                        hourRate = ws.HourRate;
                }
                else if (op.WorkstationTypeId.HasValue)
                {
                    var wsTypeRepo = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Domain.Repositories.IRepository<WorkstationType, Guid>>();
                    var wsType = await wsTypeRepo.FindAsync(op.WorkstationTypeId.Value);
                    if (wsType != null && wsType.HourRate > 0)
                        hourRate = wsType.HourRate;
                }
            }
            if (hourRate > 0)
                bomOp.CalculateCost(hourRate);
            bom.AddOperation(bomOp);
        }

        // Add secondary items (co-products, by-products, scrap)
        foreach (var si in input.SecondaryItems ?? Enumerable.Empty<CreateBomSecondaryItemDto>())
        {
            var secondaryItem = new BomSecondaryItem(
                GuidGenerator.Create(), bom.Id, si.ItemId, si.SecondaryItemType, si.Quantity, CurrentTenant.Id)
            {
                ItemName = si.ItemName,
                StockUom = si.StockUom,
                Rate = si.Rate,
                ValuationType = si.ValuationType,
                CostAllocationPercentage = si.CostAllocationPercentage,
                ProcessLossPercentage = si.ProcessLossPercentage,
                WarehouseId = si.WarehouseId,
            };
            bom.AddSecondaryItem(secondaryItem);
        }

        if (input.FgCostAllocationPercentage.HasValue)
        {
            bom.SetFgCostAllocation(input.FgCostAllocationPercentage.Value);
        }
        else
        {
            bom.SetFgCostAllocation();
        }

        // Validate cost allocation totals 100%
        if (!bom.ValidateCostAllocation())
            throw new BusinessException(MyERPDomainErrorCodes.SecondaryItemCostAllocationInvalid);

        bom.ValidateOperationsConfiguration();
        bom.ValidateSecondaryItemsValuationTypes();
        bom.RecalculateCost();
        bom.ValidateSecondaryItemsCost();

        await _bomRepository.InsertAsync(bom);
        return ObjectMapper.Map<BillOfMaterials, BomDto>(bom);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<BomDto> UpdateBomAsync(Guid id, CreateBomDto input)
    {
        if (input.Items == null || input.Items.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        await ValidateNoFixedAssetBomItemsAsync(input.Items.Select(i => i.ItemId));

        var bom = await _bomRepository.GetAsync(id, includeDetails: true);

        var allBomItemIds = new[] { bom.ItemId, input.ItemId }
            .Concat(input.Items.Select(i => i.ItemId))
            .Concat((input.SecondaryItems ?? Enumerable.Empty<CreateBomSecondaryItemDto>()).Select(s => s.ItemId))
            .Concat(input.Operations.Where(o => o.FinishedGoodItemId.HasValue).Select(o => o.FinishedGoodItemId!.Value));
        await ValidateNoDisabledBomItemsAsync(allBomItemIds);

        await ValidateBomCompanyAsync(bom.CompanyId, bom.ItemId, input.Items.Select(i => i.ItemId),
            input.SourceWarehouseId, input.TargetWarehouseId, input.ScrapWarehouseId);

        var previousRoutingId = bom.RoutingId;
        var previousOperationIds = bom.Operations
            .OrderBy(o => o.SequenceId)
            .Select(o => o.OperationId)
            .ToList();

        bom.Quantity = input.Quantity;
        bom.Uom = input.Uom;
        bom.IsDefault = input.IsDefault;
        bom.IsPhantomBom = input.IsPhantomBom;
        bom.FgBasedOperatingCost = input.FgBasedOperatingCost;
        bom.OperatingCostPerBomQuantity = input.OperatingCostPerBomQuantity;
        bom.SourceWarehouseId = input.SourceWarehouseId;
        bom.TargetWarehouseId = input.TargetWarehouseId;
        bom.RoutingId = input.RoutingId;
        bom.ScrapWarehouseId = input.ScrapWarehouseId;
        bom.ProcessLossPercentage = input.ProcessLossPercentage;
        bom.SetQtyBasedOnPercentage = input.SetQtyBasedOnPercentage;

        bom.Items.Clear();
        var bomComponentItemMap = await LoadBomComponentItemsAsync(input.Items);
        var uomConversionService = GetOptionalUomConversionService();

        foreach (var item in input.Items)
        {
            var rate = item.Rate;
            if (item.SubBomId.HasValue && item.SubBomId.Value != Guid.Empty)
            {
                // PR #64463 / commit 4ab6adb935: BOM row sub-BOM must produce the row item
                var bomValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Manufacturing.DomainServices.BomValidationService>();
                var subBom = await bomValidation.ValidateProductionBomAsync(item.ItemId, item.SubBomId.Value, bom.CompanyId != Guid.Empty ? bom.CompanyId : input.CompanyId);

                if (item.SetRateOfSubAssemblyItemBasedOnBom && rate == 0)
                {
                    rate = subBom.UnitCost;
                }
            }

            bomComponentItemMap.TryGetValue(item.ItemId, out var compItem);
            var stockUom = !string.IsNullOrWhiteSpace(compItem?.Uom) ? compItem.Uom : "Unit";
            var effectiveUom = !string.IsNullOrWhiteSpace(item.Uom) ? item.Uom : stockUom;
            var conversionFactor = 1m;
            if (!string.Equals(effectiveUom, stockUom, StringComparison.OrdinalIgnoreCase)
                && uomConversionService != null)
            {
                conversionFactor = await uomConversionService.GetConversionFactorAsync(
                    item.ItemId, effectiveUom, stockUom, compItem?.VariantOfId);
            }

            bom.AddItem(new BomItem(
                GuidGenerator.Create(), bom.Id, item.ItemId, item.ItemName, item.Quantity, rate,
                uom: effectiveUom, conversionFactor: conversionFactor, stockUom: stockUom)
            {
                Percentage = item.Percentage,
                IsBalanceItem = item.IsBalanceItem,
                DoNotExplode = item.DoNotExplode,
                SubBomId = item.SubBomId,
                SetRateOfSubAssemblyItemBasedOnBom = item.SetRateOfSubAssemblyItemBasedOnBom,
            });
        }

        // Per ERPNext PR #67335: snapshot existing operation workstation/rate pairs before replacing so changing
        // WorkstationId or WorkstationTypeId without updating WorkstationHourRate refetches the new hour rate.
        var previousOpsBySeq = bom.Operations
            .GroupBy(o => (o.SequenceId, o.OperationId))
            .ToDictionary(g => g.Key, g => g.First());

        bom.Operations.Clear();
        bom.WithOperations = input.WithOperations || input.Operations.Count > 0;
        // Per ERPNext commit 6b88c48720 (is_routing_changed_alone): replace operations when only Routing changed
        var effectiveUpdateOperations = await ResolveBomOperationsFromRoutingAsync(
            bom.RoutingId,
            bom.WithOperations,
            input.Operations,
            input.TargetWarehouseId,
            routingChanged: previousRoutingId != bom.RoutingId,
            previousOperationIds: previousOperationIds);

        foreach (var op in effectiveUpdateOperations.OrderBy(o => o.SequenceId))
        {
            var bomOp = new BomOperation(GuidGenerator.Create(), bom.Id, op.OperationId,
                op.SequenceId, op.TimeInMins, op.WorkstationId, CurrentTenant.Id)
            {
                WorkstationTypeId = op.WorkstationTypeId,
                BatchSize = op.BatchSize,
                FixedTime = op.FixedTime,
                Description = op.Description,
                IsSubcontracted = op.IsSubcontracted,
                QualityInspectionRequired = op.QualityInspectionRequired,
                FinishedGoodItemId = op.FinishedGoodItemId,
                SetCostBasedOnBomQty = op.SetCostBasedOnBomQty,
                TargetWarehouseId = op.TargetWarehouseId ?? input.TargetWarehouseId,
            };
            var hourRate = op.WorkstationHourRate;
            if (previousOpsBySeq.TryGetValue((op.SequenceId, op.OperationId), out var prevOp))
            {
                var workstationChanged = prevOp.WorkstationId != op.WorkstationId
                    || prevOp.WorkstationTypeId != op.WorkstationTypeId;
                var prevImpliedRate = prevOp.TimeInMins > 0m
                    ? Math.Round(prevOp.OperatingCost * 60m / prevOp.TimeInMins, 4)
                    : 0m;
                if (workstationChanged && hourRate > 0m && Math.Abs(hourRate - prevImpliedRate) <= 0.01m)
                {
                    hourRate = 0m;
                }
            }
            if (hourRate <= 0)
            {
                if (op.WorkstationId.HasValue)
                {
                    var wsRepo = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Domain.Repositories.IRepository<Workstation, Guid>>();
                    var ws = await wsRepo.FindAsync(op.WorkstationId.Value);
                    if (ws != null && ws.HourRate > 0)
                        hourRate = ws.HourRate;
                }
                else if (op.WorkstationTypeId.HasValue)
                {
                    var wsTypeRepo = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Domain.Repositories.IRepository<WorkstationType, Guid>>();
                    var wsType = await wsTypeRepo.FindAsync(op.WorkstationTypeId.Value);
                    if (wsType != null && wsType.HourRate > 0)
                        hourRate = wsType.HourRate;
                }
            }
            if (hourRate > 0)
                bomOp.CalculateCost(hourRate);
            bom.AddOperation(bomOp);
        }

        bom.SecondaryItems.Clear();
        foreach (var si in input.SecondaryItems ?? Enumerable.Empty<CreateBomSecondaryItemDto>())
        {
            var secondaryItem = new BomSecondaryItem(
                GuidGenerator.Create(), bom.Id, si.ItemId, si.SecondaryItemType, si.Quantity, CurrentTenant.Id)
            {
                ItemName = si.ItemName,
                StockUom = si.StockUom,
                Rate = si.Rate,
                ValuationType = si.ValuationType,
                CostAllocationPercentage = si.CostAllocationPercentage,
                ProcessLossPercentage = si.ProcessLossPercentage,
                WarehouseId = si.WarehouseId,
            };
            bom.AddSecondaryItem(secondaryItem);
        }

        if (input.FgCostAllocationPercentage.HasValue)
        {
            bom.SetFgCostAllocation(input.FgCostAllocationPercentage.Value);
        }
        else
        {
            bom.SetFgCostAllocation();
        }

        // Validate cost allocation totals 100%
        if (!bom.ValidateCostAllocation())
            throw new BusinessException(MyERPDomainErrorCodes.SecondaryItemCostAllocationInvalid);

        bom.ValidateSecondaryItemsValuationTypes();
        bom.RecalculateCost();
        bom.ValidateSecondaryItemsCost();
        await _bomRepository.UpdateAsync(bom);
        return ObjectMapper.Map<BillOfMaterials, BomDto>(bom);
    }

    [Authorize(MyERPPermissions.Manufacturing.Delete)]
    public async Task DeleteBomAsync(Guid id)
    {
        // Guard: cannot delete BOM used by active Work Orders
        var woQuery = await _workOrderRepository.GetQueryableAsync();
        var hasActiveWO = woQuery.Any(wo =>
            wo.BomId == id
            && wo.Status != WorkOrderStatus.Draft
            && wo.Status != WorkOrderStatus.Cancelled
            && wo.Status != WorkOrderStatus.Completed);

        if (hasActiveWO)
        {
            throw new Volo.Abp.BusinessException("MyERP:10009")
                .WithData("reason", "BOM is used by active Work Orders. Cancel or complete them first.");
        }

        // Guard: cannot delete BOM referenced as a sub-assembly by another active BOM
        var bomQuery = await _bomRepository.WithDetailsAsync(b => b.Items);
        var hasParentBom = bomQuery.Any(b => b.Id != id && b.IsActive && b.Items.Any(i => i.SubBomId == id));
        if (hasParentBom)
        {
            throw new Volo.Abp.BusinessException("MyERP:10009")
                .WithData("reason", "BOM is referenced as a sub-assembly by another active BOM.");
        }

        // Guard: cannot delete/deactivate BOM used by an active Subcontracting BOM (ERPNext PR #67359)
        var subcontractingBomRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Purchasing.Entities.SubcontractingBom, Guid>>();
        if (subcontractingBomRepo != null)
        {
            var subBomQuery = await subcontractingBomRepo.GetQueryableAsync();
            var activeSubBom = subBomQuery.FirstOrDefault(sb => sb.IsActive && sb.FinishedGoodBomId == id);
            BillOfMaterials.ValidateNotUsedByActiveSubcontractingBom(activeSubBom?.Id.ToString());
        }

        await _bomRepository.DeleteAsync(id);
    }

    /// <summary>
    /// Recalculate BOM cost and propagate to all parent BOMs that use this as a sub-assembly.
    /// Per ERPNext: when Item Price changes or sub-assembly cost changes, all referencing BOMs
    /// must update their costs bottom-up (leaf BOMs first, then parents).
    /// Per DO-NOT: concurrency=1 for BOM Update Log.
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    /// <summary>
    /// Gets BOM raw materials for a given FG item (used by subcontracting PO form to auto-populate supplied items).
    /// Returns the default active BOM items for the specified item, or empty if no BOM exists.
    /// Per ERPNext: subcontracting PO auto-loads BOM components as raw materials to supply.
    /// </summary>
    public async Task<SubcontractingBomItemsDto> GetBomItemsForSubcontractingAsync(Guid itemId, Guid companyId, decimal fgQty = 1)
    {
        var query = await _bomRepository.GetQueryableAsync();
        var bom = query
            .Where(b => b.ItemId == itemId && b.CompanyId == companyId && b.IsActive)
            .OrderByDescending(b => b.IsDefault)
            .ThenByDescending(b => b.CreationTime)
            .FirstOrDefault();

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();

        // PR #59373: If finished good is a variant without its own BOM, fall back to template BOM
        if (bom == null)
        {
            var item = await itemRepo.FindAsync(itemId);
            if (item?.VariantOfId.HasValue == true)
            {
                bom = query
                    .Where(b => b.ItemId == item.VariantOfId.Value && b.CompanyId == companyId && b.IsActive)
                    .OrderByDescending(b => b.IsDefault)
                    .ThenByDescending(b => b.CreationTime)
                    .FirstOrDefault();
            }
        }

        if (bom == null)
            return new SubcontractingBomItemsDto { Items = new(), BomId = null, BomNumber = null };

        // BOM items are auto-included via EF
        var bomQty = bom.Quantity > 0 ? bom.Quantity : 1m;
        var ratio = fgQty / bomQty;

        var itemIds = bom.Items.Select(i => i.ItemId).Distinct().ToList();
        var itemQuery = await itemRepo.GetQueryableAsync();
        var itemLookup = itemQuery.Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.ItemName, i.ItemCode, i.Uom })
            .ToList();
        var itemNames = itemLookup.ToDictionary(i => i.Id, i => (ItemName: i.ItemName, ItemCode: i.ItemCode, Uom: i.Uom));

        var items = bom.Items.Select(bi =>
        {
            itemNames.TryGetValue(bi.ItemId, out var resolved);
            return new SubcontractingBomItemLineDto
            {
                ItemId = bi.ItemId,
                ItemName = resolved.ItemName ?? bi.ItemName,
                ItemCode = resolved.ItemCode ?? "",
                RequiredQty = Math.Round(bi.Quantity * ratio, 4),
                Rate = bi.Rate,
                Uom = bi.Uom ?? resolved.Uom ?? "Unit",
                SourceWarehouseId = bom.SourceWarehouseId,
            };
        }).ToList();

        return new SubcontractingBomItemsDto
        {
            BomId = bom.Id,
            BomNumber = bom.BomNumber,
            FgItemId = bom.ItemId,
            FgQty = fgQty,
            Items = items,
            SourceWarehouseId = bom.SourceWarehouseId,
        };
    }

    /// <summary>
    /// Creates a new BOM based on a completed/in-process Work Order.
    /// Sets BOM output quantity to produced quantity (or planned quantity).
    /// Gathers consumed raw material quantities from submitted Manufacture stock entries (or fallback to RequiredItems).
    /// Scales operation times proportionally while preserving fixed and batch-based operation times.
    /// Maps to ERPNext WorkOrder.make_bom (PR #60647 / commits 97c559cc40 & e8e732aca5).
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<BomDto> CreateBomFromWorkOrderAsync(Guid workOrderId)
    {
        var wo = await _workOrderRepository.GetAsync(workOrderId, includeDetails: true);
        var sourceBom = await _bomRepository.FindAsync(wo.BomId, includeDetails: true);

        var bomQty = wo.ProducedQuantity > 0 ? wo.ProducedQuantity : wo.Quantity;
        if (bomQty <= 0) bomQty = 1m;

        // Query consumed materials from submitted Manufacture and Material Consumption Stock Entries
        // Per ERPNext PR #65856 (commit 82153f0458): include MaterialConsumptionForManufacture entries
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var seQuery = await seRepo.WithDetailsAsync(se => se.Items)
            ?? await seRepo.GetQueryableAsync();
        var submittedManufactureEntries = seQuery
            .Where(se => se.WorkOrderId == wo.Id
                && (se.EntryType == StockEntryType.Manufacture
                    || se.EntryType == StockEntryType.MaterialConsumptionForManufacture)
                && se.Status == Core.DocumentStatus.Posted
                && !se.IsReturn)
            .ToList();

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        var fgItem = await itemRepo.GetAsync(wo.ItemId);

        var bomItems = new List<CreateBomItemDto>();

        if (submittedManufactureEntries.Any())
        {
            var consumedLines = submittedManufactureEntries
                .SelectMany(se => se.Items)
                .Where(i => i.SourceWarehouseId.HasValue && !i.TargetWarehouseId.HasValue && !i.IsFinishedItem)
                .GroupBy(i => new { i.ItemId, i.SourceWarehouseId })
                .Select(g => new
                {
                    g.Key.ItemId,
                    g.Key.SourceWarehouseId,
                    TotalQty = g.Sum(x => x.Quantity),
                    AvgRate = g.Sum(x => x.Quantity) > 0 ? g.Sum(x => x.Quantity * (x.ValuationRate ?? 0m)) / g.Sum(x => x.Quantity) : 0m
                })
                .ToList();

            var consumedItemIds = consumedLines.Select(c => c.ItemId).Distinct().ToList();
            var consumedItemMap = (await itemRepo.GetListAsync(i => consumedItemIds.Contains(i.Id)))
                .ToDictionary(i => i.Id);

            foreach (var line in consumedLines)
            {
                consumedItemMap.TryGetValue(line.ItemId, out var cItem);
                bomItems.Add(new CreateBomItemDto
                {
                    ItemId = line.ItemId,
                    ItemName = cItem?.ItemName ?? "Item",
                    Quantity = line.TotalQty,
                    Rate = line.AvgRate,
                    Uom = cItem?.Uom ?? "Unit"
                });
            }
        }
        else
        {
            var reqItemIds = wo.RequiredItems.Select(r => r.ItemId).Distinct().ToList();
            var reqItemMap = (await itemRepo.GetListAsync(i => reqItemIds.Contains(i.Id)))
                .ToDictionary(i => i.Id);

            var ratio = wo.Quantity > 0 ? bomQty / wo.Quantity : 1m;
            foreach (var req in wo.RequiredItems)
            {
                reqItemMap.TryGetValue(req.ItemId, out var rItem);
                var rate = sourceBom?.Items.FirstOrDefault(b => b.ItemId == req.ItemId)?.Rate ?? 0m;
                bomItems.Add(new CreateBomItemDto
                {
                    ItemId = req.ItemId,
                    ItemName = req.ItemName,
                    Quantity = Math.Round(req.RequiredQuantity * ratio, 4),
                    Rate = rate,
                    Uom = req.StockUom
                });
            }
        }

        if (!bomItems.Any())
        {
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems)
                .WithData("detail", "Cannot create BOM from Work Order without consumed materials.");
        }

        // Build operations with actual or proportional times (ERPNext PR #62257 / commit d08e441524)
        var bomOps = new List<CreateBomOperationDto>();
        if (sourceBom != null && sourceBom.Operations.Any())
        {
            var jcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
            var jcQueryable = await jcRepo.GetQueryableAsync();
            var workOrderJobCards = jcQueryable
                .Where(j => j.WorkOrderId == wo.Id && j.Status != JobCardStatus.Cancelled && !j.IsCorrective)
                .ToList();

            foreach (var op in sourceBom.Operations)
            {
                decimal timeInMins;
                int batchSize = op.BatchSize;

                var opJobCards = workOrderJobCards
                    .Where(j => j.OperationId == op.OperationId)
                    .ToList();

                var actualTime = opJobCards.Sum(j => j.TotalTimeInMins);
                var completedQty = opJobCards.Sum(j => j.CompletedQty);
                var forQty = opJobCards.Sum(j => j.ForQuantity);

                if (completedQty > 0 && actualTime > 0)
                {
                    // Scale completed quantity to work order units for semi-finished goods (ERPNext commit d08e441524)
                    var normalizedCompletedQty = wo.TrackSemiFinishedGoods && forQty > 0 && wo.Quantity > 0
                        ? (completedQty * wo.Quantity) / forQty
                        : completedQty;

                    var timePerUnit = actualTime / (normalizedCompletedQty > 0 ? normalizedCompletedQty : 1m);
                    timeInMins = Math.Round(timePerUnit * bomQty, 2);
                }
                else if (op.FixedTime > 0 || op.BatchSize > 0)
                {
                    timeInMins = op.TimeInMins;
                }
                else
                {
                    var sourceBomQty = sourceBom.Quantity > 0 ? sourceBom.Quantity : 1m;
                    var timePerUnit = op.TimeInMins / sourceBomQty;
                    timeInMins = Math.Round(timePerUnit * bomQty, 2);
                }

                bomOps.Add(new CreateBomOperationDto
                {
                    OperationId = op.OperationId,
                    WorkstationId = op.WorkstationId,
                    TimeInMins = timeInMins,
                    FixedTime = op.FixedTime,
                    BatchSize = batchSize,
                    SequenceId = op.SequenceId,
                    WorkstationTypeId = op.WorkstationTypeId,
                    Description = op.Description,
                    IsSubcontracted = op.IsSubcontracted,
                    QualityInspectionRequired = op.QualityInspectionRequired,
                    BatchSplit = op.BatchSplit,
                    WeightPerPiece = op.WeightPerPiece,
                    FinishedGoodItemId = op.FinishedGoodItemId
                });
            }
        }

        var createBomDto = new CreateBomDto
        {
            CompanyId = wo.CompanyId,
            ItemId = wo.ItemId,
            Quantity = bomQty,
            Uom = fgItem.Uom ?? "Unit",
            Items = bomItems,
            Operations = bomOps,
            SourceWarehouseId = wo.SourceWarehouseId,
            TargetWarehouseId = wo.FgWarehouseId,
            ScrapWarehouseId = wo.ScrapWarehouseId,
            ProcessLossPercentage = wo.ProcessLossPercentage
        };

        return await CreateBomAsync(createBomDto);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<BomDto> UpdateBomCostAsync(Guid bomId)
    {
        var bom = await _bomRepository.GetAsync(bomId, includeDetails: true);
        bom.RecalculateCost();
        await _bomRepository.UpdateAsync(bom);

        // Propagate cost change to all parent BOMs that reference this BOM
        var propagationService = LazyServiceProvider.LazyGetRequiredService<MyERP.Manufacturing.DomainServices.BomCostPropagationService>();
        await propagationService.UpdateCostAndPropagateAsync(bomId);

        return ObjectMapper.Map<BillOfMaterials, BomDto>(bom);
    }

    /// <summary>
    /// Replaces one sub-assembly BOM with another across every parent BOM that references it,
    /// then recosts and propagates upward. Per ERPNext "BOM Update Tool" (Replace BOM).
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<ReplaceBomResultDto> ReplaceBomAsync(ReplaceBomDto input)
    {
        var propagationService = LazyServiceProvider.LazyGetRequiredService<MyERP.Manufacturing.DomainServices.BomCostPropagationService>();
        var (updatedItemCount, recostedCount) = await propagationService.ReplaceBomAsync(input.CurrentBomId, input.NewBomId);

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        var newBom = await _bomRepository.GetAsync(input.NewBomId);
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "BillOfMaterials", newBom.Id,
            "ReplacedBom", newBom.CompanyId,
            newBom.BomNumber, "Active", "Active", CurrentUser.Id,
            $"BOM {newBom.BomNumber} replaced {updatedItemCount} sub-assembly reference(s) across {recostedCount} BOM(s)", CurrentTenant.Id));

        return new ReplaceBomResultDto
        {
            UpdatedBomItemCount = updatedItemCount,
            RecostedBomCount = recostedCount,
        };
    }

    /// <summary>
    /// Compares two Bill of Materials and returns differences in header fields and child tables.
    /// Preserves repeated rows per ERPNext PR #60755 (commit 5461b27589 / 1795a37bef / 88b92db7ce).
    /// </summary>
    public async Task<BomDiffResultDto> GetBomDiffAsync(BomDiffRequestDto input)
    {
        if (input.BomId1 == Guid.Empty || input.BomId2 == Guid.Empty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Both BOM 1 and BOM 2 must be selected.");
        }

        if (input.BomId1 == input.BomId2)
        {
            throw new BusinessException(MyERPDomainErrorCodes.BomDiffSameBom);
        }

        var bom1 = await _bomRepository.GetAsync(input.BomId1, includeDetails: true);
        var bom2 = await _bomRepository.GetAsync(input.BomId2, includeDetails: true);

        // Collect all item IDs for display resolution
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        var allItemIds = new HashSet<Guid> { bom1.ItemId, bom2.ItemId };
        foreach (var item in bom1.Items) allItemIds.Add(item.ItemId);
        foreach (var item in bom2.Items) allItemIds.Add(item.ItemId);
        foreach (var sec in bom1.SecondaryItems) allItemIds.Add(sec.ItemId);
        foreach (var sec in bom2.SecondaryItems) allItemIds.Add(sec.ItemId);

        var itemMap = new Dictionary<Guid, (string Code, string Name)>();
        if (allItemIds.Count > 0)
        {
            var itemQuery = await itemRepo.GetQueryableAsync();
            var items = itemQuery
                .Where(i => allItemIds.Contains(i.Id))
                .Select(i => new { i.Id, i.ItemCode, i.ItemName })
                .ToList();
            foreach (var i in items)
            {
                itemMap[i.Id] = (i.ItemCode, i.ItemName);
            }
        }

        // Collect all operation IDs for display resolution
        var opRepo = LazyServiceProvider.LazyGetService<IRepository<Operation, Guid>>();
        var allOpIds = new HashSet<Guid>();
        foreach (var op in bom1.Operations) allOpIds.Add(op.OperationId);
        foreach (var op in bom2.Operations) allOpIds.Add(op.OperationId);

        var opMap = new Dictionary<Guid, string>();
        if (opRepo != null && allOpIds.Count > 0)
        {
            var opQuery = await opRepo.GetQueryableAsync();
            var ops = opQuery
                .Where(o => allOpIds.Contains(o.Id))
                .Select(o => new { o.Id, o.Name })
                .ToList();
            foreach (var o in ops)
            {
                opMap[o.Id] = o.Name;
            }
        }

        var result = new BomDiffResultDto
        {
            BomId1 = bom1.Id,
            BomNumber1 = bom1.BomNumber,
            BomId2 = bom2.Id,
            BomNumber2 = bom2.BomNumber,
        };

        // 1. Header Differences
        CompareHeader(bom1, bom2, itemMap, result.HeaderChanges);

        // 2. Child tables diff with repeated rows preservation (ERPNext PR #60755)
        CompareBomItems(bom1.Items, bom2.Items, itemMap, result);
        CompareBomOperations(bom1.Operations, bom2.Operations, opMap, result);
        CompareBomSecondaryItems(bom1.SecondaryItems, bom2.SecondaryItems, itemMap, result);

        return result;
    }

    private static void CompareHeader(
        BillOfMaterials b1,
        BillOfMaterials b2,
        Dictionary<Guid, (string Code, string Name)> itemMap,
        List<BomFieldChangeDto> headerChanges)
    {
        if (b1.ItemId != b2.ItemId)
        {
            itemMap.TryGetValue(b1.ItemId, out var i1);
            itemMap.TryGetValue(b2.ItemId, out var i2);
            headerChanges.Add(new BomFieldChangeDto
            {
                FieldName = "ItemId",
                FieldLabel = "Finished Good",
                OldValue = !string.IsNullOrEmpty(i1.Name) ? i1.Name : b1.ItemId.ToString(),
                NewValue = !string.IsNullOrEmpty(i2.Name) ? i2.Name : b2.ItemId.ToString(),
            });
        }

        if (b1.Quantity != b2.Quantity)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "Quantity", FieldLabel = "Quantity", OldValue = b1.Quantity.ToString("G29"), NewValue = b2.Quantity.ToString("G29") });

        if (!string.Equals(b1.Uom, b2.Uom, StringComparison.OrdinalIgnoreCase))
            headerChanges.Add(new BomFieldChangeDto { FieldName = "Uom", FieldLabel = "UOM", OldValue = b1.Uom, NewValue = b2.Uom });

        if (b1.WithOperations != b2.WithOperations)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "WithOperations", FieldLabel = "With Operations", OldValue = b1.WithOperations.ToString(), NewValue = b2.WithOperations.ToString() });

        if (b1.RoutingId != b2.RoutingId)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "RoutingId", FieldLabel = "Routing", OldValue = b1.RoutingId?.ToString(), NewValue = b2.RoutingId?.ToString() });

        if (b1.TotalMaterialCost != b2.TotalMaterialCost)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "TotalMaterialCost", FieldLabel = "Total Material Cost", OldValue = b1.TotalMaterialCost.ToString("F2"), NewValue = b2.TotalMaterialCost.ToString("F2") });

        if (b1.OperatingCost != b2.OperatingCost)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "OperatingCost", FieldLabel = "Operating Cost", OldValue = b1.OperatingCost.ToString("F2"), NewValue = b2.OperatingCost.ToString("F2") });

        if (b1.TotalCost != b2.TotalCost)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "TotalCost", FieldLabel = "Total Cost", OldValue = b1.TotalCost.ToString("F2"), NewValue = b2.TotalCost.ToString("F2") });

        if (b1.ProcessLossPercentage != b2.ProcessLossPercentage)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "ProcessLossPercentage", FieldLabel = "Process Loss %", OldValue = b1.ProcessLossPercentage.ToString("G29"), NewValue = b2.ProcessLossPercentage.ToString("G29") });

        if (b1.FgCostAllocationPercentage != b2.FgCostAllocationPercentage)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "FgCostAllocationPercentage", FieldLabel = "Cost Allocation %", OldValue = b1.FgCostAllocationPercentage.ToString("G29"), NewValue = b2.FgCostAllocationPercentage.ToString("G29") });

        if (b1.ScrapWarehouseId != b2.ScrapWarehouseId)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "ScrapWarehouseId", FieldLabel = "Scrap Warehouse", OldValue = b1.ScrapWarehouseId?.ToString(), NewValue = b2.ScrapWarehouseId?.ToString() });

        if (b1.SetQtyBasedOnPercentage != b2.SetQtyBasedOnPercentage)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "SetQtyBasedOnPercentage", FieldLabel = "Set Qty Based On %", OldValue = b1.SetQtyBasedOnPercentage.ToString(), NewValue = b2.SetQtyBasedOnPercentage.ToString() });

        if (b1.IsActive != b2.IsActive)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "IsActive", FieldLabel = "Is Active", OldValue = b1.IsActive.ToString(), NewValue = b2.IsActive.ToString() });

        if (b1.IsDefault != b2.IsDefault)
            headerChanges.Add(new BomFieldChangeDto { FieldName = "IsDefault", FieldLabel = "Is Default", OldValue = b1.IsDefault.ToString(), NewValue = b2.IsDefault.ToString() });
    }

    private static void CompareBomItems(
        IReadOnlyList<BomItem> oldItems,
        IReadOnlyList<BomItem> newItems,
        Dictionary<Guid, (string Code, string Name)> itemMap,
        BomDiffResultDto result)
    {
        // Group old rows by ItemId (candidate pool per identifier)
        var oldRows = oldItems
            .GroupBy(i => i.ItemId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var unmatched = new List<(int Index, BomItem Row)>();

        // Pass 1: Pop unchanged rows first (exact match on all compared fields per ERPNext PR #60755)
        for (var i = 0; i < newItems.Count; i++)
        {
            var row = newItems[i];
            if (oldRows.TryGetValue(row.ItemId, out var candidates))
            {
                var candidateIdx = candidates.FindIndex(c =>
                    c.Quantity == row.Quantity &&
                    c.Rate == row.Rate &&
                    string.Equals(c.Uom, row.Uom, StringComparison.OrdinalIgnoreCase) &&
                    c.ConversionFactor == row.ConversionFactor &&
                    c.DoNotExplode == row.DoNotExplode &&
                    c.Percentage == row.Percentage &&
                    c.IsBalanceItem == row.IsBalanceItem &&
                    c.SetRateOfSubAssemblyItemBasedOnBom == row.SetRateOfSubAssemblyItemBasedOnBom &&
                    c.SubBomId == row.SubBomId &&
                    c.SourceWarehouseId == row.SourceWarehouseId);

                if (candidateIdx >= 0)
                {
                    candidates.RemoveAt(candidateIdx);
                    continue;
                }
            }

            unmatched.Add((i, row));
        }

        // Pass 2: Diff unmatched rows against remaining candidates, or mark added
        foreach (var (index, row) in unmatched)
        {
            itemMap.TryGetValue(row.ItemId, out var itemInfo);
            var identifier = !string.IsNullOrEmpty(itemInfo.Name) ? itemInfo.Name : (row.ItemName ?? row.ItemId.ToString());

            if (oldRows.TryGetValue(row.ItemId, out var candidates) && candidates.Count > 0)
            {
                var candidate = candidates[0];
                candidates.RemoveAt(0);

                var changes = new List<BomFieldChangeDto>();
                if (candidate.Quantity != row.Quantity)
                    changes.Add(new BomFieldChangeDto { FieldName = "Quantity", FieldLabel = "Quantity", OldValue = candidate.Quantity.ToString("G29"), NewValue = row.Quantity.ToString("G29") });
                if (candidate.Rate != row.Rate)
                    changes.Add(new BomFieldChangeDto { FieldName = "Rate", FieldLabel = "Rate", OldValue = candidate.Rate.ToString("F2"), NewValue = row.Rate.ToString("F2") });
                if (candidate.Amount != row.Amount)
                    changes.Add(new BomFieldChangeDto { FieldName = "Amount", FieldLabel = "Amount", OldValue = candidate.Amount.ToString("F2"), NewValue = row.Amount.ToString("F2") });
                if (!string.Equals(candidate.Uom, row.Uom, StringComparison.OrdinalIgnoreCase))
                    changes.Add(new BomFieldChangeDto { FieldName = "Uom", FieldLabel = "UOM", OldValue = candidate.Uom, NewValue = row.Uom });
                if (candidate.ConversionFactor != row.ConversionFactor)
                    changes.Add(new BomFieldChangeDto { FieldName = "ConversionFactor", FieldLabel = "Conversion Factor", OldValue = candidate.ConversionFactor.ToString("G29"), NewValue = row.ConversionFactor.ToString("G29") });
                if (candidate.DoNotExplode != row.DoNotExplode)
                    changes.Add(new BomFieldChangeDto { FieldName = "DoNotExplode", FieldLabel = "Do Not Explode", OldValue = candidate.DoNotExplode.ToString(), NewValue = row.DoNotExplode.ToString() });
                if (candidate.Percentage != row.Percentage)
                    changes.Add(new BomFieldChangeDto { FieldName = "Percentage", FieldLabel = "Percentage", OldValue = candidate.Percentage.ToString("G29"), NewValue = row.Percentage.ToString("G29") });
                if (candidate.IsBalanceItem != row.IsBalanceItem)
                    changes.Add(new BomFieldChangeDto { FieldName = "IsBalanceItem", FieldLabel = "Balance Item", OldValue = candidate.IsBalanceItem.ToString(), NewValue = row.IsBalanceItem.ToString() });
                if (candidate.SetRateOfSubAssemblyItemBasedOnBom != row.SetRateOfSubAssemblyItemBasedOnBom)
                    changes.Add(new BomFieldChangeDto { FieldName = "SetRateOfSubAssemblyItemBasedOnBom", FieldLabel = "Set Rate Based On BOM", OldValue = candidate.SetRateOfSubAssemblyItemBasedOnBom.ToString(), NewValue = row.SetRateOfSubAssemblyItemBasedOnBom.ToString() });
                if (candidate.SubBomId != row.SubBomId)
                    changes.Add(new BomFieldChangeDto { FieldName = "SubBomId", FieldLabel = "Sub-BOM", OldValue = candidate.SubBomId?.ToString(), NewValue = row.SubBomId?.ToString() });
                if (candidate.SourceWarehouseId != row.SourceWarehouseId)
                    changes.Add(new BomFieldChangeDto { FieldName = "SourceWarehouseId", FieldLabel = "Source Warehouse", OldValue = candidate.SourceWarehouseId?.ToString(), NewValue = row.SourceWarehouseId?.ToString() });

                if (changes.Count > 0)
                {
                    result.RowChanges.Add(new BomRowChangedDto
                    {
                        TableName = "Items",
                        RowIndex = index,
                        Identifier = identifier,
                        Changes = changes,
                    });
                }
            }
            else
            {
                result.AddedRows.Add(new BomChildRowDiffDto
                {
                    TableName = "Items",
                    ItemId = row.ItemId,
                    ItemCode = itemInfo.Code,
                    ItemName = identifier,
                    Quantity = row.Quantity,
                    Rate = row.Rate,
                    Amount = row.Amount,
                    Uom = row.Uom,
                });
            }
        }

        // Pass 3: Any remaining candidates were removed
        foreach (var candidates in oldRows.Values)
        {
            foreach (var candidate in candidates)
            {
                itemMap.TryGetValue(candidate.ItemId, out var itemInfo);
                var identifier = !string.IsNullOrEmpty(itemInfo.Name) ? itemInfo.Name : (candidate.ItemName ?? candidate.ItemId.ToString());
                result.RemovedRows.Add(new BomChildRowDiffDto
                {
                    TableName = "Items",
                    ItemId = candidate.ItemId,
                    ItemCode = itemInfo.Code,
                    ItemName = identifier,
                    Quantity = candidate.Quantity,
                    Rate = candidate.Rate,
                    Amount = candidate.Amount,
                    Uom = candidate.Uom,
                });
            }
        }
    }

    private static void CompareBomOperations(
        IReadOnlyList<BomOperation> oldOps,
        IReadOnlyList<BomOperation> newOps,
        Dictionary<Guid, string> opMap,
        BomDiffResultDto result)
    {
        var oldRows = oldOps
            .GroupBy(o => o.OperationId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var unmatched = new List<(int Index, BomOperation Row)>();

        // Pass 1: Pop unchanged rows (exact match on all compared fields per ERPNext PR #60755)
        for (var i = 0; i < newOps.Count; i++)
        {
            var row = newOps[i];
            if (oldRows.TryGetValue(row.OperationId, out var candidates))
            {
                var candidateIdx = candidates.FindIndex(c =>
                    c.SequenceId == row.SequenceId &&
                    c.WorkstationId == row.WorkstationId &&
                    c.WorkstationTypeId == row.WorkstationTypeId &&
                    c.TimeInMins == row.TimeInMins &&
                    c.OperatingCost == row.OperatingCost &&
                    c.BatchSize == row.BatchSize &&
                    c.FixedTime == row.FixedTime &&
                    c.IsSubcontracted == row.IsSubcontracted &&
                    c.QualityInspectionRequired == row.QualityInspectionRequired);

                if (candidateIdx >= 0)
                {
                    candidates.RemoveAt(candidateIdx);
                    continue;
                }
            }

            unmatched.Add((i, row));
        }

        // Pass 2: Diff unmatched or mark added
        foreach (var (index, row) in unmatched)
        {
            opMap.TryGetValue(row.OperationId, out var opName);
            var identifier = !string.IsNullOrEmpty(opName) ? opName : row.OperationId.ToString();

            if (oldRows.TryGetValue(row.OperationId, out var candidates) && candidates.Count > 0)
            {
                var candidate = candidates[0];
                candidates.RemoveAt(0);

                var changes = new List<BomFieldChangeDto>();
                if (candidate.SequenceId != row.SequenceId)
                    changes.Add(new BomFieldChangeDto { FieldName = "SequenceId", FieldLabel = "Sequence", OldValue = candidate.SequenceId.ToString(), NewValue = row.SequenceId.ToString() });
                if (candidate.WorkstationId != row.WorkstationId)
                    changes.Add(new BomFieldChangeDto { FieldName = "WorkstationId", FieldLabel = "Workstation", OldValue = candidate.WorkstationId?.ToString(), NewValue = row.WorkstationId?.ToString() });
                if (candidate.WorkstationTypeId != row.WorkstationTypeId)
                    changes.Add(new BomFieldChangeDto { FieldName = "WorkstationTypeId", FieldLabel = "Workstation Type", OldValue = candidate.WorkstationTypeId?.ToString(), NewValue = row.WorkstationTypeId?.ToString() });
                if (candidate.TimeInMins != row.TimeInMins)
                    changes.Add(new BomFieldChangeDto { FieldName = "TimeInMins", FieldLabel = "Time (Minutes)", OldValue = candidate.TimeInMins.ToString("G29"), NewValue = row.TimeInMins.ToString("G29") });
                if (candidate.OperatingCost != row.OperatingCost)
                    changes.Add(new BomFieldChangeDto { FieldName = "OperatingCost", FieldLabel = "Operating Cost", OldValue = candidate.OperatingCost.ToString("F2"), NewValue = row.OperatingCost.ToString("F2") });
                if (candidate.BatchSize != row.BatchSize)
                    changes.Add(new BomFieldChangeDto { FieldName = "BatchSize", FieldLabel = "Batch Size", OldValue = candidate.BatchSize.ToString(), NewValue = row.BatchSize.ToString() });
                if (candidate.FixedTime != row.FixedTime)
                    changes.Add(new BomFieldChangeDto { FieldName = "FixedTime", FieldLabel = "Fixed Time", OldValue = candidate.FixedTime.ToString("G29"), NewValue = row.FixedTime.ToString("G29") });
                if (candidate.IsSubcontracted != row.IsSubcontracted)
                    changes.Add(new BomFieldChangeDto { FieldName = "IsSubcontracted", FieldLabel = "Subcontracted", OldValue = candidate.IsSubcontracted.ToString(), NewValue = row.IsSubcontracted.ToString() });
                if (candidate.QualityInspectionRequired != row.QualityInspectionRequired)
                    changes.Add(new BomFieldChangeDto { FieldName = "QualityInspectionRequired", FieldLabel = "QI Required", OldValue = candidate.QualityInspectionRequired.ToString(), NewValue = row.QualityInspectionRequired.ToString() });

                if (changes.Count > 0)
                {
                    result.RowChanges.Add(new BomRowChangedDto
                    {
                        TableName = "Operations",
                        RowIndex = index,
                        Identifier = identifier,
                        Changes = changes,
                    });
                }
            }
            else
            {
                result.AddedRows.Add(new BomChildRowDiffDto
                {
                    TableName = "Operations",
                    OperationId = row.OperationId,
                    OperationName = identifier,
                    SequenceId = row.SequenceId,
                    TimeInMins = row.TimeInMins,
                    OperatingCost = row.OperatingCost,
                });
            }
        }

        // Pass 3: Removed
        foreach (var candidates in oldRows.Values)
        {
            foreach (var candidate in candidates)
            {
                opMap.TryGetValue(candidate.OperationId, out var opName);
                var identifier = !string.IsNullOrEmpty(opName) ? opName : candidate.OperationId.ToString();
                result.RemovedRows.Add(new BomChildRowDiffDto
                {
                    TableName = "Operations",
                    OperationId = candidate.OperationId,
                    OperationName = identifier,
                    SequenceId = candidate.SequenceId,
                    TimeInMins = candidate.TimeInMins,
                    OperatingCost = candidate.OperatingCost,
                });
            }
        }
    }

    private static void CompareBomSecondaryItems(
        IReadOnlyList<BomSecondaryItem> oldSecs,
        IReadOnlyList<BomSecondaryItem> newSecs,
        Dictionary<Guid, (string Code, string Name)> itemMap,
        BomDiffResultDto result)
    {
        var oldRows = oldSecs
            .GroupBy(s => s.ItemId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var unmatched = new List<(int Index, BomSecondaryItem Row)>();

        // Pass 1: Pop unchanged rows (exact match on all compared fields per ERPNext PR #60755)
        for (var i = 0; i < newSecs.Count; i++)
        {
            var row = newSecs[i];
            if (oldRows.TryGetValue(row.ItemId, out var candidates))
            {
                var candidateIdx = candidates.FindIndex(c =>
                    c.SecondaryItemType == row.SecondaryItemType &&
                    c.Quantity == row.Quantity &&
                    c.Rate == row.Rate &&
                    c.CostAllocationPercentage == row.CostAllocationPercentage &&
                    c.ProcessLossPercentage == row.ProcessLossPercentage &&
                    string.Equals(c.StockUom, row.StockUom, StringComparison.OrdinalIgnoreCase));

                if (candidateIdx >= 0)
                {
                    candidates.RemoveAt(candidateIdx);
                    continue;
                }
            }

            unmatched.Add((i, row));
        }

        // Pass 2: Diff unmatched or mark added
        foreach (var (index, row) in unmatched)
        {
            itemMap.TryGetValue(row.ItemId, out var itemInfo);
            var identifier = !string.IsNullOrEmpty(itemInfo.Name) ? itemInfo.Name : (row.ItemName ?? row.ItemId.ToString());

            if (oldRows.TryGetValue(row.ItemId, out var candidates) && candidates.Count > 0)
            {
                var candidate = candidates[0];
                candidates.RemoveAt(0);

                var changes = new List<BomFieldChangeDto>();
                if (candidate.SecondaryItemType != row.SecondaryItemType)
                    changes.Add(new BomFieldChangeDto { FieldName = "SecondaryItemType", FieldLabel = "Type", OldValue = candidate.SecondaryItemType.ToString(), NewValue = row.SecondaryItemType.ToString() });
                if (candidate.Quantity != row.Quantity)
                    changes.Add(new BomFieldChangeDto { FieldName = "Quantity", FieldLabel = "Quantity", OldValue = candidate.Quantity.ToString("G29"), NewValue = row.Quantity.ToString("G29") });
                if (candidate.Rate != row.Rate)
                    changes.Add(new BomFieldChangeDto { FieldName = "Rate", FieldLabel = "Rate", OldValue = candidate.Rate.ToString("F2"), NewValue = row.Rate.ToString("F2") });
                if (candidate.Amount != row.Amount)
                    changes.Add(new BomFieldChangeDto { FieldName = "Amount", FieldLabel = "Amount", OldValue = candidate.Amount.ToString("F2"), NewValue = row.Amount.ToString("F2") });
                if (candidate.CostAllocationPercentage != row.CostAllocationPercentage)
                    changes.Add(new BomFieldChangeDto { FieldName = "CostAllocationPercentage", FieldLabel = "Cost Allocation %", OldValue = candidate.CostAllocationPercentage.ToString("G29"), NewValue = row.CostAllocationPercentage.ToString("G29") });
                if (candidate.ProcessLossPercentage != row.ProcessLossPercentage)
                    changes.Add(new BomFieldChangeDto { FieldName = "ProcessLossPercentage", FieldLabel = "Process Loss %", OldValue = candidate.ProcessLossPercentage.ToString("G29"), NewValue = row.ProcessLossPercentage.ToString("G29") });
                if (!string.Equals(candidate.StockUom, row.StockUom, StringComparison.OrdinalIgnoreCase))
                    changes.Add(new BomFieldChangeDto { FieldName = "StockUom", FieldLabel = "Stock UOM", OldValue = candidate.StockUom, NewValue = row.StockUom });

                if (changes.Count > 0)
                {
                    result.RowChanges.Add(new BomRowChangedDto
                    {
                        TableName = "SecondaryItems",
                        RowIndex = index,
                        Identifier = identifier,
                        Changes = changes,
                    });
                }
            }
            else
            {
                result.AddedRows.Add(new BomChildRowDiffDto
                {
                    TableName = "SecondaryItems",
                    ItemId = row.ItemId,
                    ItemCode = itemInfo.Code,
                    ItemName = identifier,
                    Quantity = row.Quantity,
                    Rate = row.Rate,
                    Amount = row.Amount,
                    Uom = row.StockUom,
                });
            }
        }

        // Pass 3: Removed
        foreach (var candidates in oldRows.Values)
        {
            foreach (var candidate in candidates)
            {
                itemMap.TryGetValue(candidate.ItemId, out var itemInfo);
                var identifier = !string.IsNullOrEmpty(itemInfo.Name) ? itemInfo.Name : (candidate.ItemName ?? candidate.ItemId.ToString());
                result.RemovedRows.Add(new BomChildRowDiffDto
                {
                    TableName = "SecondaryItems",
                    ItemId = candidate.ItemId,
                    ItemCode = itemInfo.Code,
                    ItemName = identifier,
                    Quantity = candidate.Quantity,
                    Rate = candidate.Rate,
                    Amount = candidate.Amount,
                    Uom = candidate.StockUom,
                });
            }
        }
    }

    // === Work Order ===


    public async Task<WorkOrderDto> GetWorkOrderAsync(Guid id)
    {
        var wo = await _workOrderRepository.GetAsync(id, includeDetails: true);
        var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
        await woManager.SetAvailableQuantitiesAsync(wo, _binService.GetStockQuantitiesForItemsAsync);
        return await ToWorkOrderDtoAsync(wo);
    }

    /// <summary>
    /// Maps an order with the values that are not stored on it. Every endpoint that returns an order uses this:
    /// the screen replaces its order with the reply and takes its quantity limits from these percentages.
    /// </summary>
    private async Task<WorkOrderDto> ToWorkOrderDtoAsync(WorkOrder wo)
    {
        var dto = ObjectMapper.Map<WorkOrder, WorkOrderDto>(wo);
        var settings = await GetManufacturingSettingsAsync(wo.CompanyId);
        dto.OverproductionPercentage = settings?.OverproductionPercentage ?? 5m;
        dto.TransferExtraMaterialsPercentage = settings?.TransferExtraMaterialsPercentage ?? 0m;
        var itemRepository = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        dto.ItemName = (await itemRepository.FindAsync(wo.ItemId))?.ItemName;
        return dto;
    }

    public async Task<PagedResultDto<WorkOrderDto>> GetWorkOrderListAsync(GetWorkOrderListDto input)
    {
        var query = await _workOrderRepository.GetQueryableAsync();
        if (input.Status.HasValue)
            query = query.Where(w => w.Status == input.Status.Value);
        if (input.CompanyId.HasValue)
            query = query.Where(w => w.CompanyId == input.CompanyId.Value);
        if (input.FromDate.HasValue)
        {
            var fromDay = input.FromDate.Value.Date;
            query = query.Where(w => w.PlannedStartDate >= fromDay);
        }
        if (input.ToDate.HasValue)
        {
            var toExclusive = input.ToDate.Value.Date == DateTime.MaxValue.Date
                ? DateTime.MaxValue
                : input.ToDate.Value.Date.AddDays(1);
            query = query.Where(w => w.PlannedStartDate < toExclusive);
        }
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var f = input.Filter;
            query = query.Where(w => w.WorkOrderNumber.Contains(f));
        }

        var totalCount = query.Count();
        query = SortingHelper.ApplySorting(query, input.Sorting,
            q => q.OrderByDescending(w => w.CreationTime),
            ("workOrderNumber", w => w.WorkOrderNumber),
            ("quantity", w => w.Quantity),
            ("producedQuantity", w => w.ProducedQuantity));
        var items = query.Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        var dtos = items.Select(ObjectMapper.Map<WorkOrder, WorkOrderDto>).ToList();

        // Resolve item names
        var itemIds = dtos.Select(d => d.ItemId).Distinct().ToList();
        if (itemIds.Count > 0)
        {
            var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
            var itemQuery = await itemRepo.GetQueryableAsync();
            var itemNames = itemQuery.Where(i => itemIds.Contains(i.Id))
                .Select(i => new { i.Id, i.ItemName }).ToList()
                .ToDictionary(i => i.Id, i => i.ItemName);
            foreach (var dto in dtos)
            {
                if (itemNames.TryGetValue(dto.ItemId, out var name))
                    dto.ItemName = name;
            }
        }

        return new PagedResultDto<WorkOrderDto>(totalCount, dtos);
    }

    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<WorkOrderDto> CreateWorkOrderAsync(CreateWorkOrderDto input)
    {
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));
        Check.NotDefaultOrNull<Guid>(input.ItemId, nameof(input.ItemId));
        Check.NotDefaultOrNull<Guid>(input.BomId, nameof(input.BomId));
        if (input.Quantity <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "Quantity");

        if (input.PlannedEndDate.HasValue && input.PlannedEndDate.Value < input.PlannedStartDate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        // Validate item eligibility and BOM (per WorkOrderManager domain logic)
        var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
        await woManager.ValidateProductionItemAsync(input.ItemId);
        await woManager.ValidateBomAsync(input.BomId, input.ItemId);

        var bom = await _bomRepository.GetAsync(input.BomId, includeDetails: true);

        if (bom.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("bomCompany", bom.CompanyId)
                .WithData("workOrderCompany", input.CompanyId);
        }

        // Validate active items for FG and all BOM raw materials
        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        await itemValidation.ValidateItemsForTransactionAsync(bom.Items.Select(i => i.ItemId).Concat(new[] { input.ItemId }).Distinct().ToArray());

        var number = await _numberGenerator.GenerateAsync("WO", input.CompanyId);
        var itemDefaultsService = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemDefaultsResolutionService>();
        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var company = await companyRepo.FindAsync(input.CompanyId);

        // Per ERPNext PR #61652 & PR #72164 (commit f1985456cc):
        // Default BOM warehouses (target, source, scrap) are only inherited when they belong to the WO's company.
        async Task<Guid?> ResolveValidBomWarehouseAsync(Guid? candidateWarehouseId)
        {
            if (!candidateWarehouseId.HasValue) return null;
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var wh = await whRepo.FindAsync(candidateWarehouseId.Value);
            return wh != null && wh.CompanyId == input.CompanyId ? candidateWarehouseId.Value : null;
        }

        var validBomTargetWarehouseId = await ResolveValidBomWarehouseAsync(bom.TargetWarehouseId);
        var validBomSourceWarehouseId = await ResolveValidBomWarehouseAsync(bom.SourceWarehouseId);
        var validBomScrapWarehouseId = await ResolveValidBomWarehouseAsync(bom.ScrapWarehouseId);

        var fgWarehouseId = input.FgWarehouseId
            ?? validBomTargetWarehouseId
            ?? company?.DefaultFgWarehouseId
            ?? await itemDefaultsService.ResolveWarehouseAsync(input.ItemId, input.CompanyId);

        var wipWarehouseId = input.WipWarehouseId
            ?? company?.DefaultWipWarehouseId;

        var sourceWarehouseId = input.SourceWarehouseId
            ?? validBomSourceWarehouseId;

        // Per ERPNext PR #70518: default scrap warehouse from BOM (same company) then Company default
        var scrapWarehouseId = input.ScrapWarehouseId
            ?? validBomScrapWarehouseId
            ?? company?.DefaultScrapWarehouseId;

        if (wipWarehouseId.HasValue && fgWarehouseId.HasValue && wipWarehouseId.Value == fgWarehouseId.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Work-in-Progress Warehouse and Target Warehouse cannot be the same.");
        }

        var plannedStartDate = input.PlannedStartDate;
        var plannedEndDate = input.PlannedEndDate;

        if (input.SalesOrderId.HasValue)
        {
            plannedEndDate = await ValidateSalesOrderReferenceAsync(
                input.CompanyId, input.ItemId, input.SalesOrderId.Value, input.SalesOrderItemId, plannedEndDate);
        }

        var wo = new WorkOrder(GuidGenerator.Create(), input.CompanyId, number, input.ItemId, input.BomId, input.Quantity, CurrentTenant.Id)
        {
            SalesOrderId = input.SalesOrderId,
            SalesOrderItemId = input.SalesOrderItemId,
            ProductionPlanId = input.ProductionPlanId,
            ProductionPlanItemId = input.ProductionPlanItemId,
            ProductionPlanSubAssemblyItemId = input.ProductionPlanSubAssemblyItemId,
            MaterialRequestId = input.MaterialRequestId,
            MaterialRequestItemId = input.MaterialRequestItemId,
            SourceWarehouseId = sourceWarehouseId,
            WipWarehouseId = wipWarehouseId,
            FgWarehouseId = fgWarehouseId,
            ScrapWarehouseId = scrapWarehouseId,
            TrackSemiFinishedGoods = bom.TrackSemiFinishedGoods,
            SkipTransfer = input.SkipTransfer,
            FromWipWarehouse = input.FromWipWarehouse,
            ReserveStock = input.ReserveStock,
            BatchSize = input.BatchSize,
            AdditionalOperatingCost = input.AdditionalOperatingCost,
            Notes = input.Notes,
        };
        wo.ValidateBatchSize();
        wo.SetPlannedDates(plannedStartDate, plannedEndDate);
        RecalculateWorkOrderOperatingCost(wo, bom);

        // Populate required items from BOM (with recursive phantom explosion per PR #59445)
        // Per ERPNext PR #72226: user-picked WO header SourceWarehouseId wins over BOM-item source warehouse
        var itemGroupRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.ItemGroup, Guid>>();
        var reqs = await woManager.CalculateMaterialRequirementsAsync(bom.Id, input.Quantity, itemGroupRepo);
        foreach (var req in reqs)
        {
            var rawWarehouseId = WorkOrder.ResolveRequiredItemSourceWarehouse(
                sourceWarehouseId,
                validBomSourceWarehouseId,
                req.SourceWarehouseId)
                ?? await itemDefaultsService.ResolveWarehouseAsync(req.ItemId, wo.CompanyId);

            wo.RequiredItems.Add(new WorkOrderItem(
                GuidGenerator.Create(), wo.Id, req.ItemId, req.ItemName, req.RequiredQty)
            { SourceWarehouseId = rawWarehouseId });
        }

        // Validate warehouses belong to the WO's company and aren't group warehouses (including all required item warehouses)
        var warehouseRepoForValidation = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Warehouse, Guid>>();
        await woManager.ValidateWarehouseCompanyAsync(wo, warehouseRepoForValidation);

        await ValidateWorkOrderCompanyAsync(
            input.CompanyId,
            input.ItemId,
            wo.RequiredItems.Select(r => r.ItemId),
            sourceWarehouseId,
            wipWarehouseId,
            fgWarehouseId,
            scrapWarehouseId,
            wo.RequiredItems.Select(r => r.SourceWarehouseId));

        await woManager.SetAvailableQuantitiesAsync(wo, _binService.GetStockQuantitiesForItemsAsync);

        await _workOrderRepository.InsertAsync(wo);
        return await ToWorkOrderDtoAsync(wo);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<WorkOrderDto> UpdateWorkOrderAsync(Guid id, CreateWorkOrderDto input)
    {
        Check.NotDefaultOrNull<Guid>(input.CompanyId, nameof(input.CompanyId));
        Check.NotDefaultOrNull<Guid>(input.ItemId, nameof(input.ItemId));
        Check.NotDefaultOrNull<Guid>(input.BomId, nameof(input.BomId));
        if (input.Quantity <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "Quantity");

        if (input.PlannedEndDate.HasValue && input.PlannedEndDate.Value < input.PlannedStartDate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidDateRange);
        }

        var wo = await _workOrderRepository.GetAsync(id, includeDetails: true);

        if (wo.Status != WorkOrderStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "WorkOrder")
                .WithData("status", wo.Status.ToString());
        }

        if (wo.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("workOrderCompany", wo.CompanyId)
                .WithData("inputCompany", input.CompanyId);
        }

        var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
        await woManager.ValidateProductionItemAsync(input.ItemId);
        await woManager.ValidateBomAsync(input.BomId, input.ItemId);

        var bom = await _bomRepository.GetAsync(input.BomId, includeDetails: true);
        if (bom.CompanyId != input.CompanyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("bomCompany", bom.CompanyId)
                .WithData("workOrderCompany", input.CompanyId);
        }

        var itemValidation = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemTransactionValidationService>();
        await itemValidation.ValidateItemsForTransactionAsync(bom.Items.Select(i => i.ItemId).Concat(new[] { input.ItemId }).Distinct().ToArray());

        var itemDefaultsService = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.ItemDefaultsResolutionService>();
        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var company = await companyRepo.FindAsync(input.CompanyId);

        // Per ERPNext PR #61652 & PR #72164: BOM default warehouses are only inherited when they belong to the WO's company.
        async Task<Guid?> ResolveValidBomWarehouseForUpdateAsync(Guid? candidateWarehouseId)
        {
            if (!candidateWarehouseId.HasValue) return null;
            var whRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
            var wh = await whRepo.FindAsync(candidateWarehouseId.Value);
            return wh != null && wh.CompanyId == input.CompanyId ? candidateWarehouseId.Value : null;
        }

        var validBomTargetWarehouseId = await ResolveValidBomWarehouseForUpdateAsync(bom.TargetWarehouseId);
        var validBomSourceWarehouseId = await ResolveValidBomWarehouseForUpdateAsync(bom.SourceWarehouseId);
        var validBomScrapWarehouseId = await ResolveValidBomWarehouseForUpdateAsync(bom.ScrapWarehouseId);

        var fgWarehouseId = input.FgWarehouseId
            ?? validBomTargetWarehouseId
            ?? company?.DefaultFgWarehouseId
            ?? await itemDefaultsService.ResolveWarehouseAsync(input.ItemId, input.CompanyId);

        var wipWarehouseId = input.WipWarehouseId
            ?? company?.DefaultWipWarehouseId;

        var sourceWarehouseId = input.SourceWarehouseId
            ?? validBomSourceWarehouseId;

        // Per ERPNext PR #70518: default scrap warehouse from BOM (same company) then Company default
        var scrapWarehouseId = input.ScrapWarehouseId
            ?? validBomScrapWarehouseId
            ?? company?.DefaultScrapWarehouseId;

        if (wipWarehouseId.HasValue && fgWarehouseId.HasValue && wipWarehouseId.Value == fgWarehouseId.Value)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Work-in-Progress Warehouse and Target Warehouse cannot be the same.");
        }

        var plannedStartDate = input.PlannedStartDate;
        var plannedEndDate = input.PlannedEndDate;

        if (input.SalesOrderId.HasValue)
        {
            plannedEndDate = await ValidateSalesOrderReferenceAsync(
                input.CompanyId, input.ItemId, input.SalesOrderId.Value, input.SalesOrderItemId, plannedEndDate);
        }

        wo.ItemId = input.ItemId;
        wo.BomId = input.BomId;
        wo.Quantity = input.Quantity;
        wo.SalesOrderId = input.SalesOrderId;
        wo.SalesOrderItemId = input.SalesOrderItemId;
        wo.ProductionPlanId = input.ProductionPlanId;
        wo.ProductionPlanItemId = input.ProductionPlanItemId;
        wo.ProductionPlanSubAssemblyItemId = input.ProductionPlanSubAssemblyItemId;
        wo.MaterialRequestId = input.MaterialRequestId;
        wo.MaterialRequestItemId = input.MaterialRequestItemId;
        wo.SourceWarehouseId = sourceWarehouseId;
        wo.WipWarehouseId = wipWarehouseId;
        wo.FgWarehouseId = fgWarehouseId;
        wo.ScrapWarehouseId = scrapWarehouseId;
        wo.TrackSemiFinishedGoods = bom.TrackSemiFinishedGoods;
        wo.SkipTransfer = input.SkipTransfer;
        wo.FromWipWarehouse = input.FromWipWarehouse;
        wo.ReserveStock = input.ReserveStock;
        wo.BatchSize = input.BatchSize;
        wo.AdditionalOperatingCost = input.AdditionalOperatingCost;
        wo.Notes = input.Notes;
        wo.ValidateBatchSize();
        wo.SetPlannedDates(plannedStartDate, plannedEndDate);
        RecalculateWorkOrderOperatingCost(wo, bom);

        // Repopulate required items (with recursive phantom explosion per PR #59445)
        // Per ERPNext PR #72226: user-picked WO header SourceWarehouseId wins over BOM-item source warehouse
        wo.ClearRequiredItems();
        var itemGroupRepo = LazyServiceProvider.LazyGetService<IRepository<Inventory.Entities.ItemGroup, Guid>>();
        var reqs = await woManager.CalculateMaterialRequirementsAsync(bom.Id, input.Quantity, itemGroupRepo);
        foreach (var req in reqs)
        {
            var rawWarehouseId = WorkOrder.ResolveRequiredItemSourceWarehouse(
                sourceWarehouseId,
                validBomSourceWarehouseId,
                req.SourceWarehouseId)
                ?? await itemDefaultsService.ResolveWarehouseAsync(req.ItemId, wo.CompanyId);

            wo.RequiredItems.Add(new WorkOrderItem(
                GuidGenerator.Create(), wo.Id, req.ItemId, req.ItemName, req.RequiredQty)
            { SourceWarehouseId = rawWarehouseId });
        }

        var warehouseRepoForValidation = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Warehouse, Guid>>();
        await woManager.ValidateWarehouseCompanyAsync(wo, warehouseRepoForValidation);

        await ValidateWorkOrderCompanyAsync(
            input.CompanyId,
            input.ItemId,
            wo.RequiredItems.Select(r => r.ItemId),
            sourceWarehouseId,
            wipWarehouseId,
            fgWarehouseId,
            scrapWarehouseId,
            wo.RequiredItems.Select(r => r.SourceWarehouseId));

        await woManager.SetAvailableQuantitiesAsync(wo, _binService.GetStockQuantitiesForItemsAsync);

        await _workOrderRepository.UpdateAsync(wo);
        return await ToWorkOrderDtoAsync(wo);
    }

    /// <summary>
    /// Creates a Work Order from a Sales Order (make-to-order manufacturing).
    /// Auto-resolves the default BOM for the item and pulls the exact delivery date for the SO item row.
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<WorkOrderDto> CreateWorkOrderFromSalesOrderAsync(
        Guid salesOrderId, Guid itemId, decimal quantity, Guid companyId, Guid? salesOrderItemId = null)
    {
        if (salesOrderId != default)
        {
            await AuthorizationService.CheckAsync(MyERPPermissions.SalesOrders.Default);
        }

        // Find the default active BOM for this item (or its template if it's a variant)
        var bomQuery = await _bomRepository.GetQueryableAsync();
        var bom = bomQuery.FirstOrDefault(b =>
            b.ItemId == itemId && b.IsActive && b.IsDefault && b.CompanyId == companyId)
            ?? bomQuery.FirstOrDefault(b => b.ItemId == itemId && b.IsActive && b.CompanyId == companyId);

        if (bom == null)
        {
            var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
            var item = await itemRepo.FindAsync(itemId);
            if (item?.VariantOfId.HasValue == true)
            {
                var templateItemId = item.VariantOfId.Value;
                bom = bomQuery.FirstOrDefault(b =>
                    b.ItemId == templateItemId && b.IsActive && b.IsDefault && b.CompanyId == companyId)
                    ?? bomQuery.FirstOrDefault(b => b.ItemId == templateItemId && b.IsActive && b.CompanyId == companyId);
            }
        }

        if (bom == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("message", $"No active BOM found for item {itemId}");
        }

        DateTime? plannedEndDate = null;
        if (salesOrderId != default)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var so = await soRepo.FindAsync(salesOrderId);
            if (so != null)
            {
                if (salesOrderItemId.HasValue)
                {
                    var soItem = so.Items.FirstOrDefault(i => i.Id == salesOrderItemId.Value);
                    plannedEndDate = soItem?.DeliveryDate;
                }

                if (!plannedEndDate.HasValue)
                {
                    var matchingSoItem = so.Items.FirstOrDefault(i => i.ItemId == itemId);
                    if (matchingSoItem?.DeliveryDate.HasValue == true)
                    {
                        plannedEndDate = matchingSoItem.DeliveryDate.Value;
                    }
                    else
                    {
                        // Per ERPNext PR #58568 (commit db56080285): use packed row delivery date from parent bundle
                        var bundleDecompositionService = LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();
                        foreach (var item in so.Items)
                        {
                            if (await bundleDecompositionService.IsBundleItemAsync(item.ItemId))
                            {
                                var components = await bundleDecompositionService.DecomposeAsync(item.ItemId, item.Quantity, item.UnitPrice, item.WarehouseId);
                                if (components.Any(c => c.ComponentItemId == itemId))
                                {
                                    if (item.DeliveryDate.HasValue)
                                    {
                                        plannedEndDate = item.DeliveryDate.Value;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }

                plannedEndDate ??= so.DeliveryDate;
            }
        }

        var input = new CreateWorkOrderDto
        {
            ItemId = itemId,
            BomId = bom.Id,
            Quantity = quantity,
            CompanyId = companyId,
            SalesOrderId = salesOrderId,
            SalesOrderItemId = salesOrderItemId,
            SourceWarehouseId = bom.SourceWarehouseId,
            FgWarehouseId = bom.TargetWarehouseId,
            PlannedStartDate = MalaysiaTime.Now,
            PlannedEndDate = plannedEndDate,
        };

        return await CreateWorkOrderAsync(input);
    }

    /// <summary>
    /// Creates Work Orders for ALL SO items that have active BOMs.
    /// Per ERPNext SO "Make Work Orders": one WO per item with pending production qty.
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<BatchCreateWorkOrdersResultDto> CreateWorkOrdersFromSalesOrderAsync(Guid salesOrderId)
    {
        await AuthorizationService.CheckAsync(MyERPPermissions.SalesOrders.Default);

        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
        var so = await soRepo.GetAsync(salesOrderId, includeDetails: true);
        var companyId = so.CompanyId;
        var bomQuery = await _bomRepository.GetQueryableAsync();
        var activeBoms = bomQuery.Where(b => b.IsActive && b.CompanyId == companyId).ToList();

        var bundleDecompositionService = LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();

        var woQuery = await _workOrderRepository.GetQueryableAsync();
        var existingWos = woQuery
            .Where(w => w.SalesOrderId == salesOrderId
                && w.Status != WorkOrderStatus.Draft
                && w.Status != WorkOrderStatus.Cancelled)
            .ToList();

        var created = new List<CreatedWorkOrderInfo>();
        var skipped = 0;

        foreach (var item in so.Items)
        {
            if (item.IsClosed) { skipped++; continue; }

            var stockQty = item.StockQty > 0 ? item.StockQty : item.Quantity;
            var totalWorkOrderQty = existingWos
                .Where(w => (w.SalesOrderItemId.HasValue && w.SalesOrderItemId.Value == item.Id)
                         || (!w.SalesOrderItemId.HasValue && w.ItemId == item.ItemId))
                .Sum(w => Manufacturing.DomainServices.WorkOrderManager.GetWorkOrderQtyAgainstSalesOrder(w, forOpenWorkOrderQty: true));
            var pendingQty = stockQty - totalWorkOrderQty;
            if (pendingQty <= 0) { skipped++; continue; }

            // Per ERPNext PR #58568 (commit db56080285): handle Product Bundle items by decomposing to components
            // and propagating the parent row's delivery date to each component work order.
            if (await bundleDecompositionService.IsBundleItemAsync(item.ItemId))
            {
                var components = await bundleDecompositionService.DecomposeAsync(item.ItemId, pendingQty, item.UnitPrice, item.WarehouseId);
                foreach (var comp in components)
                {
                    var compBom = activeBoms.FirstOrDefault(b => b.ItemId == comp.ComponentItemId && b.IsDefault)
                                  ?? activeBoms.FirstOrDefault(b => b.ItemId == comp.ComponentItemId);
                    if (compBom == null) { skipped++; continue; }

                    try
                    {
                        var wo = await CreateWorkOrderFromSalesOrderAsync(salesOrderId, comp.ComponentItemId, comp.Qty, companyId, item.Id);
                        created.Add(new CreatedWorkOrderInfo
                        {
                            WorkOrderId = wo.Id,
                            WorkOrderNumber = wo.WorkOrderNumber,
                            ItemName = comp.ComponentItemName ?? comp.ComponentItemId.ToString(),
                            Quantity = comp.Qty
                        });
                    }
                    catch
                    {
                        skipped++;
                    }
                }
                continue;
            }

            var bom = activeBoms.FirstOrDefault(b => b.ItemId == item.ItemId && b.IsDefault)
                      ?? activeBoms.FirstOrDefault(b => b.ItemId == item.ItemId);
            if (bom == null) { skipped++; continue; }

            try
            {
                var wo = await CreateWorkOrderFromSalesOrderAsync(salesOrderId, item.ItemId, pendingQty, companyId, item.Id);
                created.Add(new CreatedWorkOrderInfo
                {
                    WorkOrderId = wo.Id,
                    WorkOrderNumber = wo.WorkOrderNumber,
                    ItemName = item.Description,
                    Quantity = pendingQty
                });
            }
            catch
            {
                skipped++;
            }
        }

        return new BatchCreateWorkOrdersResultDto
        {
            CreatedCount = created.Count,
            SkippedCount = skipped,
            WorkOrders = created
        };
    }

    /// <summary>
    /// Creates Work Orders from a submitted Manufacture Material Request.
    /// Per ERPNext stock/doctype/material_request/material_request.py:raise_work_orders (PR #59584 / commit 6e24ef9cce).
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<BatchCreateWorkOrdersResultDto> CreateWorkOrdersFromMaterialRequestAsync(Guid materialRequestId)
    {
        await AuthorizationService.CheckAsync(MyERPPermissions.MaterialRequests.Default);

        var mrRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Purchasing.Entities.MaterialRequest, Guid>>();
        var mr = await mrRepo.GetAsync(materialRequestId, includeDetails: true);

        if (mr.Status == Core.DocumentStatus.Closed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Cannot create Work Orders from a stopped Material Request.");
        }

        if (mr.Status != Core.DocumentStatus.Submitted && mr.Status != Core.DocumentStatus.Completed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Material Request must be submitted to create Work Orders.");
        }

        if (mr.RequestType != Purchasing.MaterialRequestType.Manufacture)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Material Request type must be Manufacture.");
        }

        var companyId = mr.CompanyId;
        var companyRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.Company, Guid>>();
        var company = await companyRepo.FindAsync(companyId);
        var defaultWipWarehouse = company?.DefaultWipWarehouseId;

        var bomQuery = await _bomRepository.GetQueryableAsync();
        var activeBoms = bomQuery.Where(b => b.IsActive && b.CompanyId == companyId).ToList();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();

        var created = new List<CreatedWorkOrderInfo>();
        var skipped = 0;
        var fulfilledLines = new List<(Guid MaterialRequestItemId, decimal Quantity)>();

        foreach (var item in mr.Items)
        {
            var pendingQty = (item.StockQty > 0 ? item.StockQty : item.Quantity) - item.OrderedQuantity;
            if (pendingQty <= 0)
            {
                skipped++;
                continue;
            }

            var bom = activeBoms.FirstOrDefault(b => b.ItemId == item.ItemId && b.IsDefault)
                      ?? activeBoms.FirstOrDefault(b => b.ItemId == item.ItemId);

            if (bom == null)
            {
                var itemEntity = await itemRepo.FindAsync(item.ItemId);
                if (itemEntity?.VariantOfId.HasValue == true)
                {
                    var templateItemId = itemEntity.VariantOfId.Value;
                    bom = activeBoms.FirstOrDefault(b => b.ItemId == templateItemId && b.IsDefault)
                          ?? activeBoms.FirstOrDefault(b => b.ItemId == templateItemId);
                }
            }

            if (bom == null)
            {
                skipped++;
                continue;
            }

            try
            {
                var input = new CreateWorkOrderDto
                {
                    ItemId = item.ItemId,
                    BomId = bom.Id,
                    Quantity = pendingQty,
                    CompanyId = companyId,
                    MaterialRequestId = mr.Id,
                    MaterialRequestItemId = item.Id,
                    SalesOrderId = item.SalesOrderId,
                    SalesOrderItemId = item.SalesOrderItemId,
                    SourceWarehouseId = bom.SourceWarehouseId,
                    WipWarehouseId = defaultWipWarehouse,
                    FgWarehouseId = item.WarehouseId ?? bom.TargetWarehouseId,
                    PlannedStartDate = mr.RequestDate,
                    PlannedEndDate = mr.RequiredByDate,
                };

                var wo = await CreateWorkOrderAsync(input);
                created.Add(new CreatedWorkOrderInfo
                {
                    WorkOrderId = wo.Id,
                    WorkOrderNumber = wo.WorkOrderNumber,
                    ItemName = item.ItemName,
                    Quantity = pendingQty
                });
                fulfilledLines.Add((item.Id, pendingQty));
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to create Work Order for Material Request item {ItemId}", item.ItemId);
                skipped++;
            }
        }

        if (fulfilledLines.Count > 0)
        {
            var mrManager = LazyServiceProvider.LazyGetRequiredService<Purchasing.DomainServices.MaterialRequestManager>();
            await mrManager.UpdateFulfillmentForItemsAsync(fulfilledLines);
        }

        return new BatchCreateWorkOrdersResultDto
        {
            CreatedCount = created.Count,
            SkippedCount = skipped,
            WorkOrders = created
        };
    }

    [Authorize(MyERPPermissions.Manufacturing.Delete)]
    public async Task DeleteWorkOrderAsync(Guid id)
    {
        var wo = await _workOrderRepository.FindAsync(id);
        if (wo != null && wo.MaterialRequestItemId.HasValue)
        {
            var mrManager = LazyServiceProvider.LazyGetRequiredService<Purchasing.DomainServices.MaterialRequestManager>();
            await mrManager.UpdateFulfillmentForItemsAsync(new[] { (wo.MaterialRequestItemId.Value, wo.Quantity) }, reverse: true);
        }
        await _workOrderRepository.DeleteAsync(id);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<WorkOrderDto> SubmitWorkOrderAsync(Guid id)
    {
        var wo = await _workOrderRepository.GetAsync(id, includeDetails: true);
        var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
        woManager.ValidateMandatoryWarehouses(wo, wo.SkipTransfer);
        await woManager.ValidateSerialAndBatchRequirementsAsync(wo);

        if (wo.ProductionPlanId.HasValue)
        {
            var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
            var settings = await settingsRepo.FindAsync(s => s.CompanyId == wo.CompanyId);
            var overproductionPct = settings?.OverproductionPercentage ?? 5m;
            var planRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ProductionPlan, Guid>>();
            await woManager.ValidateProductionPlanQuantityAsync(wo, planRepo, _workOrderRepository, overproductionPct);
        }

        if (wo.SalesOrderId.HasValue)
        {
            var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
            var settings = await settingsRepo.FindAsync(s => s.CompanyId == wo.CompanyId);
            var soOverproductionPct = settings?.OverproductionPercentageForSalesOrder ?? 0m;
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            await woManager.ValidateWorkOrderAgainstSalesOrderAsync(wo, soRepo, _workOrderRepository, soOverproductionPct);
        }

        wo.Submit();

        if (wo.ReserveStock)
        {
            var sreManager = LazyServiceProvider.LazyGetService<Inventory.DomainServices.StockReservationManager>();
            if (sreManager != null)
            {
                await sreManager.ReserveOrTransferForWorkOrderAsync(wo);
            }
        }

        await _workOrderRepository.UpdateAsync(wo);

        if (wo.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            await woManager.UpdateSalesOrderWorkOrderQtyAsync(wo.SalesOrderId.Value, soRepo, _workOrderRepository);
        }

        // Per ERPNext PR #59419 / commit d687024b88: refresh planned qty after status update
        if (wo.FgWarehouseId.HasValue)
        {
            await woManager.RefreshPlannedQtyAsync(_workOrderRepository, _binService, wo.ItemId, wo.FgWarehouseId.Value, wo.TenantId);
        }

        // Per ERPNext PR #59429: offset linked Production Plan bin reservations across warehouses
        if (wo.ProductionPlanId.HasValue)
        {
            await SyncProductionPlanReservationsAsync(wo.ProductionPlanId.Value, wo.TenantId);
        }

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "WorkOrder", wo.Id,
            "Submitted", wo.CompanyId,
            wo.WorkOrderNumber, "Draft", "Submitted", CurrentUser.Id,
            $"Work Order {wo.WorkOrderNumber} submitted", CurrentTenant.Id));

        return await ToWorkOrderDtoAsync(wo);
    }

    /// <summary>
    /// Creates Job Cards for a Work Order from its BOM operations.
    /// Splits by batch_size per operation. Per ERPNext: WO detail → "Create Job Cards" button.
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<List<WorkOrderJobCardDto>> CreateJobCardsForWorkOrderAsync(Guid workOrderId)
    {
        var wo = await _workOrderRepository.GetAsync(workOrderId, includeDetails: true);
        if (wo.Status == WorkOrderStatus.Draft) throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
            .WithData("documentType", "WorkOrder").WithData("status", "Draft");

        var bom = await _bomRepository.GetAsync(wo.BomId, includeDetails: true);
        if (bom.RoutingId == null && !bom.Operations.Any())
            throw new BusinessException(MyERPDomainErrorCodes.BomHasNoRouting).WithData("reason", "BOM has no routing or operations configured");

        var jobCardManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.JobCardManager>();
        JobCard[] jobCards;

        if (bom.RoutingId != null)
        {
            var routingRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Routing, Guid>>();
            var routing = await routingRepo.GetAsync(bom.RoutingId.Value, includeDetails: true);
            jobCards = await jobCardManager.CreateJobCardsFromWorkOrderAsync(wo, routing, CurrentTenant.Id, bom);
            return jobCards.Select(jc => new WorkOrderJobCardDto
            {
                Id = jc.Id,
                SequenceId = jc.SequenceId,
                OperationName = routing.Operations.FirstOrDefault(o => o.Id == jc.BomOperationId)?.Description,
                ForQuantity = jc.ForQuantity,
                CompletedQty = 0,
                TotalTimeInMins = 0,
                Status = 0,
                PlannedTimeInMins = jc.PlannedTimeInMins
            }).ToList();
        }
        else
        {
            jobCards = await jobCardManager.CreateJobCardsFromBomOperationsAsync(wo, bom.Operations, CurrentTenant.Id, bom);
            return jobCards.Select(jc => new WorkOrderJobCardDto
            {
                Id = jc.Id,
                SequenceId = jc.SequenceId,
                OperationName = bom.Operations.FirstOrDefault(o => o.Id == jc.BomOperationId)?.Description,
                ForQuantity = jc.ForQuantity,
                CompletedQty = 0,
                TotalTimeInMins = 0,
                Status = 0,
                PlannedTimeInMins = jc.PlannedTimeInMins
            }).ToList();
        }
    }

    /// <summary>
    /// Batch material readiness check for all active WOs (dashboard use).
    /// Per ERPNext Shop Floor: shows which WOs can start production immediately.
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Default)]
    public async Task<List<WorkOrderMaterialReadinessDto>> GetBatchMaterialReadinessAsync(Guid? companyId)
    {
        var query = await _workOrderRepository.GetQueryableAsync();
        var activeOrders = query
            .Where(wo => wo.Status == WorkOrderStatus.Submitted
                      || wo.Status == WorkOrderStatus.NotStarted
                      || wo.Status == WorkOrderStatus.StockReserved
                      || wo.Status == WorkOrderStatus.StockPartiallyReserved
                      || wo.Status == WorkOrderStatus.InProcess)
            .Where(wo => companyId == null || wo.CompanyId == companyId)
            // Per ERPNext PR #71052 / #71053: keep undated/unscheduled work orders first on PostgreSQL too
            .OrderBy(wo => wo.PlannedStartDate.HasValue)
            .ThenBy(wo => wo.PlannedStartDate)
            .Take(50)
            .ToList();

        if (!activeOrders.Any())
            return new List<WorkOrderMaterialReadinessDto>();

        var binService = LazyServiceProvider.LazyGetRequiredService<BinService>();
        var result = new List<WorkOrderMaterialReadinessDto>();

        foreach (var wo in activeOrders)
        {
            int totalMaterials = wo.RequiredItems.Count;
            int available = 0;
            int shortage = 0;
            decimal totalShortageValue = 0;

            foreach (var item in wo.RequiredItems)
            {
                var pending = Math.Max(0, item.RequiredQuantity - item.TransferredQuantity);
                if (pending <= 0) { available++; continue; }

                var warehouseId = item.SourceWarehouseId ?? wo.SourceWarehouseId ?? Guid.Empty;
                decimal stockQty = 0;
                try
                {
                    var bin = await binService.GetBalanceAsync(item.ItemId, warehouseId);
                    stockQty = bin.ActualQty;
                }
                catch { /* no bin = zero stock */ }

                if (stockQty >= pending) { available++; }
                else
                {
                    shortage++;
                    totalShortageValue += (pending - stockQty);
                }
            }

            result.Add(new WorkOrderMaterialReadinessDto
            {
                WorkOrderId = wo.Id,
                WorkOrderNumber = wo.WorkOrderNumber ?? "—",
                ItemName = wo.RequiredItems.FirstOrDefault()?.ItemName ?? "—",
                TotalMaterials = totalMaterials,
                MaterialsAvailable = available,
                MaterialsShort = shortage,
                TotalShortageValue = totalShortageValue,
                IsReady = totalMaterials > 0 && shortage == 0,
                IsPartial = available > 0 && shortage > 0,
                HasShortage = shortage > 0,
            });
        }

        return result;
    }

    /// <summary>
    /// Pre-flight material availability check before starting production.
    /// Per ERPNext: shows per-item required vs available qty with shortage highlighting.
    /// Returns list of materials with stock status — enables informed production decisions.
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Default)]
    public async Task<List<MaterialAvailabilityDto>> GetMaterialAvailabilityAsync(Guid workOrderId)
    {
        var wo = await _workOrderRepository.GetAsync(workOrderId, includeDetails: true);
        var binService = LazyServiceProvider.LazyGetRequiredService<BinService>();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();

        var result = new List<MaterialAvailabilityDto>();
        foreach (var item in wo.RequiredItems)
        {
            var itemEntity = await itemRepo.FindAsync(item.ItemId);
            var warehouseId = item.SourceWarehouseId ?? wo.SourceWarehouseId ?? Guid.Empty;

            decimal available = 0;
            try
            {
                var bin = await binService.GetBalanceAsync(item.ItemId, warehouseId);
                available = bin.ActualQty;
            }
            catch { /* warehouse may not have bin yet */ }

            var required = item.RequiredQuantity;
            var transferred = item.TransferredQuantity;
            var pending = Math.Max(0, required - transferred);

            result.Add(new MaterialAvailabilityDto
            {
                ItemId = item.ItemId,
                ItemName = itemEntity?.ItemName ?? item.ItemName ?? "—",
                ItemCode = itemEntity?.ItemCode ?? "—",
                RequiredQty = required,
                TransferredQty = transferred,
                PendingQty = pending,
                AvailableQty = available,
                Shortage = Math.Max(0, pending - available),
                HasSufficientStock = available >= pending,
                WarehouseId = warehouseId,
            });
        }

        return result;
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<WorkOrderDto> StartWorkOrderAsync(Guid id)
    {
        var wo = await _workOrderRepository.GetAsync(id, includeDetails: true);
        wo.Start();
        await _workOrderRepository.UpdateAsync(wo);
        return await ToWorkOrderDtoAsync(wo);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<WorkOrderDto> RecordProductionAsync(Guid id, decimal quantity, decimal processLossQty = 0)
    {
        var wo = await _workOrderRepository.GetAsync(id, includeDetails: true);

        // Validate posting period is not frozen/closed before creating SLE entries
        var postingOrchestrator = LazyServiceProvider
            .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        await postingOrchestrator.ValidatePostingPeriodAsync(wo.CompanyId, MalaysiaTime.Now, "WorkOrder");

        // Read overproduction percentage + backflush method from ManufacturingSettings
        var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        var settingsQuery = await settingsRepo.GetQueryableAsync();
        var settings = settingsQuery.FirstOrDefault(s => s.CompanyId == wo.CompanyId);
        var overproductionPct = settings?.OverproductionPercentage ?? 5m;
        var backflushMethod = settings?.BackflushRawMaterialsBasedOn ?? "BOM";

        // Use WorkOrderProductionService for validated production parameters
        // Per gotcha #524: fg_completed_qty = produce_qty + process_loss_qty (exact balance)
        var productionService = LazyServiceProvider
            .LazyGetRequiredService<Manufacturing.Services.WorkOrderProductionService>();
        var productionParams = productionService.ValidateAndGetProductionParams(
            wo, quantity, processLossQty, overproductionPct);

        // Validate against transferred qty (unless SkipTransfer / Job Card transfer / not yet transferred)
        var bomForValidation = wo.BomId != Guid.Empty ? await _bomRepository.FindAsync(wo.BomId) : null;
        var transferAgainstJobCardForProd = string.Equals(bomForValidation?.TransferMaterialAgainst, "Job Card", StringComparison.OrdinalIgnoreCase);
        DomainServices.WorkOrderManager.ValidateQtyAgainstTransferredQty(
            wo, productionParams.TotalFgQty, overproductionPct, transferAgainstJobCardForProd);

        // Calculate RM consumption using domain service before updating ProducedQuantity
        // Per gotcha #453: MIN-capped formula for BOM mode uses remaining unproduced qty prior to this batch
        // Per gotcha #491: caps at available (transferred - consumed) for MaterialTransferred mode
        var consumptionItems = productionService.CalculateRawMaterialConsumption(
            wo, productionParams.TotalFgQty, backflushMethod);

        // Record production on the entity (uses produce_qty only for ProducedQuantity tracking, passes processLossQty)
        wo.StartWithoutTransfer();
        wo.RecordProduction(quantity, overproductionPercentage: overproductionPct, processLoss: processLossQty);

        // Load prior transfers and consumptions for Work Order (ERPNext PR #59600 & #60090)
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        var priorStockEntries = await seRepo.GetListAsync(
            se => se.WorkOrderId == wo.Id
                && (se.Status == Core.DocumentStatus.Submitted || se.Status == Core.DocumentStatus.Posted),
            includeDetails: true);

        var transferItems = priorStockEntries
            .Where(se => se.EntryType == StockEntryType.MaterialTransferForManufacture && !se.IsReturn)
            .SelectMany(se => se.Items)
            .ToList();

        var priorConsumedItems = priorStockEntries
            .Where(se => se.EntryType == StockEntryType.Manufacture
                || se.EntryType == StockEntryType.MaterialConsumptionForManufacture
                || (se.EntryType == StockEntryType.MaterialTransferForManufacture && se.IsReturn))
            .SelectMany(se => se.Items)
            .Where(i => !i.IsFinishedItem)
            .ToList();

        // Calculate alternative item splits if alternative items were transferred (PR #60090)
        var plannedConsumptions = new List<(MaterialConsumptionSplit Split, Guid WarehouseId)>();
        foreach (var rmItem in consumptionItems)
        {
            var warehouseId = (wo.SkipTransfer && !wo.FromWipWarehouse)
                ? (rmItem.SourceWarehouseId ?? productionParams.SourceWarehouseId ?? wo.SourceWarehouseId)
                : (productionParams.SourceWarehouseId ?? rmItem.SourceWarehouseId ?? wo.WipWarehouseId);

            if (warehouseId.HasValue)
            {
                var altSplits = productionService.CalculateAlternativeItemConsumption(
                    rmItem.ItemId,
                    rmItem.Quantity,
                    transferItems,
                    priorConsumedItems);

                foreach (var split in altSplits)
                {
                    plannedConsumptions.Add((split, warehouseId.Value));
                }
            }
        }

        // Validate sufficient stock for all raw materials (and alternative items) BEFORE consuming any
        foreach (var (split, warehouseId) in plannedConsumptions)
        {
            var balance = await _valuationService.GetCurrentBalanceAsync(split.ItemId, warehouseId);
            if (balance.Quantity < split.Quantity)
            {
                throw new BusinessException("MyERP:10008")
                    .WithData("itemId", split.ItemId)
                    .WithData("warehouseId", warehouseId)
                    .WithData("required", split.Quantity)
                    .WithData("available", balance.Quantity);
            }
        }

        // Build a real Manufacture Stock Entry instead of moving stock directly — previously this
        // method called _valuationService/_binService straight through with voucherType="WorkOrder",
        // which created SLE/Bin movement with NO backing Stock Entry document and NO GL posting at
        // all (confirmed: no DocumentPostingOrchestrator/AccountingRuleEngine call existed anywhere in
        // this method). The "Manufacture" dialog's other button (createManufactureStockEntry) already
        // builds a real, auditable, GL-posted Stock Entry for the same action — this one-click
        // shortcut silently skipped both the audit trail and the accounting impact for every unit
        // ever produced through it.
        var entry = new Inventory.Entities.StockEntry(
            GuidGenerator.Create(), wo.CompanyId, StockEntryType.Manufacture,
            MalaysiaTime.Today, CurrentTenant.Id)
        {
            WorkOrderId = wo.Id,
            EntryNumber = await _numberGenerator.GenerateAsync("SE", wo.CompanyId),
            FgCompletedQty = productionParams.TotalFgQty,
            ProcessLossQty = processLossQty,
            Notes = $"Production recorded — WO {wo.WorkOrderNumber}",
        };

        var stockReservationManager = LazyServiceProvider
            .LazyGetService<Inventory.DomainServices.StockReservationManager>();

        // Issue raw materials and track total cost for FG valuation
        decimal totalRmCost = 0;
        var priorConsumedByWoItemId = new Dictionary<Guid, decimal>();
        foreach (var (split, warehouseId) in plannedConsumptions)
        {
            var matchedWoItem = wo.RequiredItems.FirstOrDefault(i =>
                i.ItemId == split.ItemId && (!i.SourceWarehouseId.HasValue || i.SourceWarehouseId == warehouseId));
            decimal ResolveAndAdvanceProductionRelease(decimal qtyDelta)
            {
                if (matchedWoItem == null) return qtyDelta;
                var prevOffset = priorConsumedByWoItemId.GetValueOrDefault(matchedWoItem.Id);
                var release = matchedWoItem.CalculateProductionReservationReleaseForConsumption(
                    qtyDelta, matchedWoItem.ConsumedQuantity + prevOffset);
                priorConsumedByWoItemId[matchedWoItem.Id] = prevOffset + qtyDelta;
                return release;
            }

            var rmBalance = await _valuationService.GetCurrentBalanceAsync(split.ItemId, warehouseId);
            var rmRate = rmBalance.ValuationRate;

            var itemTransfers = transferItems.Where(i => i.ItemId == split.ItemId && i.BatchId.HasValue).ToList();
            if (itemTransfers.Any())
            {
                var candidateBatchIds = itemTransfers.Select(i => i.BatchId!.Value).Distinct().ToList();
                Dictionary<Guid, decimal>? unreservedMap = null;

                if (stockReservationManager != null)
                {
                    unreservedMap = await stockReservationManager.GetUnreservedBatchQuantitiesAsync(
                        split.ItemId,
                        warehouseId,
                        candidateBatchIds,
                        ignoreVoucherType: "Work Order",
                        ignoreVoucherId: wo.Id);
                }

                var batchSplits = productionService.CalculateTransferredBatchConsumption(
                    split.ItemId,
                    split.Quantity,
                    transferItems,
                    priorConsumedItems,
                    unreservedMap);

                foreach (var bSplit in batchSplits)
                {
                    totalRmCost += bSplit.Quantity * rmRate;
                    entry.AddItem(
                        itemId: split.ItemId, quantity: bSplit.Quantity,
                        sourceWarehouseId: warehouseId, targetWarehouseId: null,
                        valuationRate: rmRate, batchId: bSplit.BatchId,
                        originalItemId: split.OriginalItemId,
                        allowAlternativeItem: split.OriginalItemId.HasValue || wo.AllowAlternativeItem);

                    var releaseQty = ResolveAndAdvanceProductionRelease(bSplit.Quantity);
                    if (releaseQty > 0m)
                    {
                        await _binService.UpdateReservedQtyForProductionAsync(
                            split.ItemId, warehouseId, -releaseQty, wo.TenantId);
                    }
                }
            }
            else
            {
                totalRmCost += split.Quantity * rmRate;

                entry.AddItem(
                    itemId: split.ItemId, quantity: split.Quantity,
                    sourceWarehouseId: warehouseId, targetWarehouseId: null,
                    valuationRate: rmRate,
                    originalItemId: split.OriginalItemId,
                    allowAlternativeItem: split.OriginalItemId.HasValue || wo.AllowAlternativeItem);

                var releaseQty = ResolveAndAdvanceProductionRelease(split.Quantity);
                if (releaseQty > 0m)
                {
                    await _binService.UpdateReservedQtyForProductionAsync(
                        split.ItemId, warehouseId, -releaseQty, wo.TenantId);
                }
            }
        }

        foreach (var rmItem in consumptionItems)
        {
            // Track consumed qty on Work Order item (per ERPNext work_order.py update_consumed_qty)
            var woItem = wo.RequiredItems.FirstOrDefault(i => i.ItemId == rmItem.ItemId);
            if (woItem != null)
            {
                woItem.ConsumedQuantity += rmItem.Quantity;
            }
        }

        // Fold in the value of RM already recorded as consumed via a prior, separate Material
        // Consumption entry for this WO — CalculateRawMaterialConsumption's ConsumedQuantity-aware
        // formula already excludes that RM from consumptionItems above (correctly, so it isn't
        // physically re-issued), but nothing previously added its VALUE back into the FG's cost,
        // silently undervaluing every FG produced whenever Material Consumption was used ahead of
        // recording production (confirmed no test exercised this combination).
        totalRmCost += await GetPriorMaterialConsumptionValueAsync(wo.Id);

        // Receive finished goods (excluding process loss qty — only good items enter stock)
        // When BOM has secondary items with cost allocation: FG gets only its allocated share
        // Per DO-NOT: "Skip FG cost_allocation_per validation (FG + all secondary items MUST total exactly 100%)"
        var bom = await _bomRepository.GetAsync(wo.BomId, includeDetails: true);
        var fgCostAllocationPct = bom.FgCostAllocationPercentage;
        var fgAllocatedCost = totalRmCost * (fgCostAllocationPct / 100m);

        // Operating costs scale by total manufactured qty (including process loss)
        entry.TotalAdditionalCosts += CalculateManufactureAdditionalCosts(wo, bom, productionParams.TotalFgQty);

        // Per PR #57334: when consumed RM cost is known to be zero (free inputs),
        // the FG rate should also be zero — don't fall back to BOM cost/valuation rate.
        // has_consumption_basis = true when any RM was consumed (even at zero rate)
        var hasConsumptionBasis = consumptionItems.Any();

        // Quality Inspection gate: validate FG item has passed QI before entering stock
        var qiEnforcement = LazyServiceProvider
            .LazyGetRequiredService<QualityInspectionEnforcementService>();
        await qiEnforcement.ValidateForManufactureAsync(wo.Id, wo.ItemId, wo.TenantId);

        if (productionParams.TargetWarehouseId.HasValue && quantity > 0)
        {
            var fgRate = fgAllocatedCost / quantity;

            entry.AddItem(
                itemId: wo.ItemId, quantity: quantity,
                sourceWarehouseId: null, targetWarehouseId: productionParams.TargetWarehouseId.Value,
                valuationRate: fgRate, isFinishedItem: true);

            await _binService.UpdatePlannedQtyAsync(
                wo.ItemId, productionParams.TargetWarehouseId.Value, -quantity, wo.TenantId);
        }

        // Produce secondary items (co-products, by-products, scrap) when BOM defines them
        // Per gotcha #85: v16 secondary items replace v15 scrap items
        // Per gotcha #518: cost distributed by CostAllocationPercentage
        AddManufactureSecondaryItems(
            entry, wo, bom, productionParams.TotalFgQty, totalRmCost, productionParams.TargetWarehouseId);

        // Distribute operating / additional costs to finished items
        if (entry.TotalAdditionalCosts > 0)
        {
            Inventory.DomainServices.StockEntryManager.DistributeAdditionalCosts(entry);
        }

        // Process loss: consumed materials but no FG output for the loss portion
        // The cost of process loss is absorbed into the FG rate (already included in totalRmCost)
        // Per gotcha #442: process_loss_qty = fg_completed_qty × (process_loss_percentage / 100)

        // Validate consumed quantities against BOM requirements (PR #60090)
        var seManager = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockEntryManager>();
        var bomComponentTuples = bom.Items
            .Select(bi => (bi.ItemId, bi.ItemName, bi.GetQtyConsumedPerUnit(bom.Quantity)))
            .ToList();
        seManager.ValidateManufactureBomComponentQty(entry, bomComponentTuples, bom.BomNumber);

        // Submit + post the entry: StockPostingService creates the SLE/Bin movement (same mechanism
        // StockEntryAppService.PostAsync uses for a manually-created Manufacture Stock Entry),
        // DocumentPostingOrchestrator posts the GL Journal Entry, then the entry itself is persisted
        // so this production event is auditable via the normal Stock Entry list like any other.
        entry.Submit();
        entry.Post();
        var stockPostingService = LazyServiceProvider
            .LazyGetRequiredService<Inventory.DomainServices.StockPostingService>();
        await stockPostingService.PostStockEntryAsync(entry);
        await FlushPendingChangesAsync();
        await postingOrchestrator.PostStockEntryAsync(entry);

        await seRepo.InsertAsync(entry, autoSave: true);

        // Notify the user who recorded production when the WO completes. Was previously created
        // with UserId = Guid.Empty (no real user ever matches that), so the notification was
        // created but permanently invisible — matches CurrentUser.Id being the notification target
        // for the other interactive BusinessNotificationService calls in this codebase (auto-reorder,
        // credit limit warning, payment received).
        if (wo.Status == WorkOrderStatus.Completed && CurrentUser.Id.HasValue)
        {
            try
            {
                var notificationService = LazyServiceProvider
                    .LazyGetRequiredService<Notification.DomainServices.BusinessNotificationService>();
                await notificationService.NotifyWorkOrderCompletedAsync(
                    CurrentUser.Id.Value, wo.WorkOrderNumber, wo.ProducedQuantity, wo.TenantId);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to send WO completion notification for {WoNumber}", wo.WorkOrderNumber);
            }
        }

        var woDateManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
        var jcRepo = LazyServiceProvider.LazyGetService<IRepository<JobCard, Guid>>();
        await woDateManager.UpdateActualDatesAsync(wo, seRepo, jcRepo, currentStockEntry: entry);
        await _workOrderRepository.UpdateAsync(wo);

        // Per ERPNext PR #59419 / commit d687024b88: refresh planned qty after status update
        var targetWarehouseId = productionParams.TargetWarehouseId ?? wo.FgWarehouseId;
        if (targetWarehouseId.HasValue)
        {
            var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
            await woManager.RefreshPlannedQtyAsync(_workOrderRepository, _binService, wo.ItemId, targetWarehouseId.Value, wo.TenantId);
        }

        // Sync linked Production Plan item ProducedQty if applicable
        var planItemRepo = LazyServiceProvider.LazyGetService<IRepository<ProductionPlanItem, Guid>>();
        if (planItemRepo != null)
        {
            var planItemQuery = await planItemRepo.GetQueryableAsync();
            var linkedPlanItem = planItemQuery.FirstOrDefault(p => p.WorkOrderId == wo.Id);
            if (linkedPlanItem != null)
            {
                linkedPlanItem.ProducedQty = wo.ProducedQuantity;
                await planItemRepo.UpdateAsync(linkedPlanItem, autoSave: true);
            }
        }

        if (wo.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
            await woManager.UpdateSalesOrderWorkOrderQtyAsync(wo.SalesOrderId.Value, soRepo, _workOrderRepository);
        }

        return await ToWorkOrderDtoAsync(wo);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<WorkOrderDto> StopWorkOrderAsync(Guid id)
    {
        var wo = await _workOrderRepository.GetAsync(id, includeDetails: true);
        wo.Stop();
        await _workOrderRepository.UpdateAsync(wo);
        if (wo.FgWarehouseId.HasValue)
        {
            var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
            await woManager.RefreshPlannedQtyAsync(_workOrderRepository, _binService, wo.ItemId, wo.FgWarehouseId.Value, wo.TenantId);
        }
        return await ToWorkOrderDtoAsync(wo);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<WorkOrderDto> UnstopWorkOrderAsync(Guid id)
    {
        var wo = await _workOrderRepository.GetAsync(id, includeDetails: true);
        wo.Unstop();
        await _workOrderRepository.UpdateAsync(wo);
        if (wo.FgWarehouseId.HasValue)
        {
            var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
            await woManager.RefreshPlannedQtyAsync(_workOrderRepository, _binService, wo.ItemId, wo.FgWarehouseId.Value, wo.TenantId);
        }
        return await ToWorkOrderDtoAsync(wo);
    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<WorkOrderDto> CloseWorkOrderAsync(Guid id)
    {
        var wo = await _workOrderRepository.GetAsync(id, includeDetails: true);

        var startedJobCardRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
        var startedJobCards = await startedJobCardRepo.CountAsync(
            jc => jc.WorkOrderId == id && jc.Status == JobCardStatus.WorkInProgress);
        if (startedJobCards > 0)
            throw new BusinessException(MyERPDomainErrorCodes.WorkOrderStatusTransitionRestricted)
                .WithData("workOrder", wo.WorkOrderNumber)
                .WithData("detail", $"Cannot close Work Order {wo.WorkOrderNumber}: {startedJobCards} Job Card(s) are in Work In Progress state.");

        wo.Close();
        await _workOrderRepository.UpdateAsync(wo);
        if (wo.FgWarehouseId.HasValue)
        {
            var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
            await woManager.RefreshPlannedQtyAsync(_workOrderRepository, _binService, wo.ItemId, wo.FgWarehouseId.Value, wo.TenantId);
        }

        // Discard draft job cards of cancelled or closed work order (per ERPNext PR #60650 / commit 04d1d32f6e)
        await DiscardDraftJobCardsAsync(wo.Id);

        // Cancel any active stock reservations for this Work Order (per ERPNext PR #50773 / commit 9b5d215a7a)
        var sreManager = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
        await sreManager.CancelReservationsForVoucherAsync(wo.Id);

        // Per ERPNext PR #59449: check if closing this WO completes the linked Production Plan
        if (wo.ProductionPlanId.HasValue)
        {
            var planRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ProductionPlan, Guid>>();
            var plan = await planRepo.GetAsync(wo.ProductionPlanId.Value, includeDetails: true);
            if (plan.Status != ProductionPlanStatus.Closed)
            {
                var allProduced = plan.PlannedItems.All(p => p.PlannedQty - p.ProducedQty < 0.0001m);
                var woQuery = await _workOrderRepository.GetQueryableAsync();
                var openWos = woQuery.Where(w => w.ProductionPlanId == plan.Id
                    && w.Status != WorkOrderStatus.Cancelled
                    && w.Status != WorkOrderStatus.Closed).ToList();
                var allWosCompleted = openWos.Count == 0 || openWos.All(w => w.Status == WorkOrderStatus.Completed);
                var anyProduced = plan.PlannedItems.Any(p => p.ProducedQty > 0);

                plan.UpdateProducedStatus(allProduced && allWosCompleted, anyProduced);
                await planRepo.UpdateAsync(plan);
            }

            // Per ERPNext PR #59429: recalculate Production Plan bin reservations across warehouses
            await SyncProductionPlanReservationsAsync(wo.ProductionPlanId.Value, wo.TenantId);
        }

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "WorkOrder", wo.Id,
            "Closed", wo.CompanyId,
            wo.WorkOrderNumber, wo.Status.ToString(), "Closed", CurrentUser.Id,
            $"Work Order {wo.WorkOrderNumber} closed", CurrentTenant.Id));

        if (wo.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
            await woManager.UpdateSalesOrderWorkOrderQtyAsync(wo.SalesOrderId.Value, soRepo, _workOrderRepository);
        }

        return await ToWorkOrderDtoAsync(wo);

    }

    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<WorkOrderDto> CancelWorkOrderAsync(Guid id)
    {
        var wo = await _workOrderRepository.GetAsync(id, includeDetails: true);

        // Per DO-NOT: "Cancel Work Order when submitted Stock Entries exist (must cancel all SEs first)"
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        var queryable = await seRepo.GetQueryableAsync();
        var hasSubmittedSE = queryable.Any(se =>
            se.WorkOrderId == wo.Id &&
            se.Status != Core.DocumentStatus.Draft &&
            se.Status != Core.DocumentStatus.Cancelled);
        if (hasSubmittedSE)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents)
                .WithData("documentType", "WorkOrder")
                .WithData("dependent", "StockEntry");
        }

        // Per ERPNext work_order.py: only Draft (Open) Job Cards are discarded on cancel; active/completed Job Cards block WO cancellation
        var jcRepo = LazyServiceProvider.LazyGetService<IRepository<JobCard, Guid>>();
        if (jcRepo != null)
        {
            var jcQueryable = await jcRepo.GetQueryableAsync();
            var hasActiveOrCompletedJc = jcQueryable.Any(jc =>
                jc.WorkOrderId == wo.Id &&
                (jc.Status == JobCardStatus.WorkInProgress
                 || jc.Status == JobCardStatus.OnHold
                 || jc.Status == JobCardStatus.Completed));
            if (hasActiveOrCompletedJc)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents)
                    .WithData("documentType", "WorkOrder")
                    .WithData("dependent", "JobCard");
            }
        }

        // Reverse stock entries: return consumed RM and remove produced FG
        if (wo.ProducedQuantity > 0)
        {
            var productionRatio = wo.Quantity > 0 ? wo.ProducedQuantity / wo.Quantity : 0m;

            // Return raw materials to source warehouse
            foreach (var item in wo.RequiredItems)
            {
                var issueQty = Math.Round(item.RequiredQuantity * productionRatio, 4);
                var warehouseId = item.SourceWarehouseId ?? wo.SourceWarehouseId;
                if (issueQty > 0 && warehouseId.HasValue)
                {
                    await _valuationService.CreateLedgerEntryAsync(
                        wo.CompanyId, item.ItemId, warehouseId.Value,
                        MalaysiaTime.Now, issueQty, 0, // Positive = stock back in
                        voucherType: "WorkOrder", voucherId: wo.Id,
                        tenantId: wo.TenantId);

                    await _binService.ApplyStockMovementAsync(
                        item.ItemId, warehouseId.Value, issueQty, 0, wo.TenantId);
                }
            }

            // Remove finished goods from FG warehouse
            if (wo.FgWarehouseId.HasValue)
            {
                await _valuationService.CreateLedgerEntryAsync(
                    wo.CompanyId, wo.ItemId, wo.FgWarehouseId.Value,
                    MalaysiaTime.Now, -wo.ProducedQuantity, 0, // Negative = stock out
                    voucherType: "WorkOrder", voucherId: wo.Id,
                    tenantId: wo.TenantId);

                await _binService.ApplyStockMovementAsync(
                    wo.ItemId, wo.FgWarehouseId.Value, -wo.ProducedQuantity, 0, wo.TenantId);
            }
        }

        var previousStatus = wo.Status.ToString();
        wo.Cancel();
        await _workOrderRepository.UpdateAsync(wo);

        // Discard draft job cards of cancelled or closed work order (per ERPNext PR #60650 / commit 04d1d32f6e)
        await DiscardDraftJobCardsAsync(wo.Id);

        // Per ERPNext PR #59419 / commit d687024b88: refresh planned qty after status update
        if (wo.FgWarehouseId.HasValue)
        {
            var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
            await woManager.RefreshPlannedQtyAsync(_workOrderRepository, _binService, wo.ItemId, wo.FgWarehouseId.Value, wo.TenantId);
        }

        // Cancel any active stock reservations for this Work Order (per ERPNext PR #50773 / commit 9b5d215a7a)
        var cancelSreManager = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockReservationManager>();
        await cancelSreManager.CancelReservationsForVoucherAsync(wo.Id);

        // Reverse Material Request item fulfillment if created from MR
        if (wo.MaterialRequestItemId.HasValue)
        {
            var mrManager = LazyServiceProvider.LazyGetRequiredService<Purchasing.DomainServices.MaterialRequestManager>();
            await mrManager.UpdateFulfillmentForItemsAsync(new[] { (wo.MaterialRequestItemId.Value, wo.Quantity) }, reverse: true);
        }

        // Per ERPNext PR #59429: recalculate Production Plan bin reservations when a linked WO is cancelled
        if (wo.ProductionPlanId.HasValue)
        {
            await SyncProductionPlanReservationsAsync(wo.ProductionPlanId.Value, wo.TenantId);
        }

        var activityLogRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            GuidGenerator.Create(), "WorkOrder", wo.Id,
            "Cancelled", wo.CompanyId,
            wo.WorkOrderNumber, previousStatus, "Cancelled", CurrentUser.Id,
            $"Work Order {wo.WorkOrderNumber} cancelled", CurrentTenant.Id));

        if (wo.SalesOrderId.HasValue)
        {
            var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
            var woManager = LazyServiceProvider.LazyGetRequiredService<Manufacturing.DomainServices.WorkOrderManager>();
            await woManager.UpdateSalesOrderWorkOrderQtyAsync(wo.SalesOrderId.Value, soRepo, _workOrderRepository);
        }

        return await ToWorkOrderDtoAsync(wo);
    }

    private async Task SyncProductionPlanReservationsAsync(Guid productionPlanId, Guid? tenantId)
    {
        if (CurrentUnitOfWork != null)
        {
            await CurrentUnitOfWork.SaveChangesAsync();
        }

        var reservationService = LazyServiceProvider?.LazyGetService<Manufacturing.DomainServices.ProductionPlanReservationService>();
        if (reservationService == null)
        {
            var planRepo = LazyServiceProvider?.LazyGetService<IRepository<ProductionPlan, Guid>>();
            if (planRepo == null) return;
            reservationService = new Manufacturing.DomainServices.ProductionPlanReservationService(planRepo, _workOrderRepository);
        }

        await reservationService.SyncBinReservationsForPlanAsync(productionPlanId, _binService, tenantId);
    }

    /// <summary>
    /// Discards draft job cards when a Work Order is cancelled or closed.
    /// Per ERPNext PR #60650 (commit 04d1d32f6e) / work_order.py discard_draft_job_cards.
    /// </summary>
    private async Task DiscardDraftJobCardsAsync(Guid workOrderId)
    {
        var jcRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
        var jcQuery = await jcRepo.GetQueryableAsync();
        var draftJobCards = jcQuery
            .Where(jc => jc.WorkOrderId == workOrderId && jc.Status == JobCardStatus.Open)
            .ToList();

        foreach (var draftJc in draftJobCards)
        {
            draftJc.Cancel();
            await jcRepo.UpdateAsync(draftJc, autoSave: true);
        }
    }

    /// <summary>
    /// Creates a Material Consumption for Manufacture stock entry — records actual RM usage
    /// separately from the Manufacture SE (which only produces FG).
    /// Per DO-NOT: "Consume raw materials twice when material_consumption ON"
    /// Per DO-NOT: "Skip Material Consumption separation when get_rm_cost_from_consumption_entry is enabled"
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<MaterialConsumptionResultDto> CreateMaterialConsumptionAsync(CreateMaterialConsumptionDto input)
    {
        var wo = await _workOrderRepository.GetAsync(input.WorkOrderId, includeDetails: true);

        // WO must be in process
        if (wo.Status != WorkOrderStatus.InProcess)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Work Order must be In Process to record material consumption");

        // Check MaterialConsumption setting is enabled for the company
        var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        var settingsQuery = await settingsRepo.GetQueryableAsync();
        var settings = settingsQuery.FirstOrDefault(s => s.CompanyId == wo.CompanyId);
        if (settings == null || !settings.MaterialConsumption)
            throw new BusinessException("MyERP:10014")
                .WithData("reason", "Material Consumption setting is not enabled for this company");

        // Per DO-NOT: check for existing submitted Material Consumption SE (no double consumption)
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        var seQuery = await seRepo.GetQueryableAsync();
        var existingConsumption = seQuery.Any(se =>
            se.WorkOrderId == wo.Id &&
            se.EntryType == StockEntryType.MaterialConsumptionForManufacture &&
            se.Status != Core.DocumentStatus.Draft &&
            se.Status != Core.DocumentStatus.Cancelled);
        if (existingConsumption)
            throw new BusinessException("MyERP:10015")
                .WithData("reason", "A submitted Material Consumption entry already exists for this Work Order. Cancel it before creating a new one.");

        // Validate items are non-empty
        if (input.Items == null || !input.Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.DocumentMustHaveItems);

        // Create the consumption Stock Entry
        var numberGenerator = LazyServiceProvider.LazyGetRequiredService<IDocumentNumberGenerator>();
        var entry = new Inventory.Entities.StockEntry(
            GuidGenerator.Create(), wo.CompanyId,
            StockEntryType.MaterialConsumptionForManufacture,
            MalaysiaTime.Today, CurrentTenant.Id);

        entry.WorkOrderId = wo.Id;
        entry.EntryNumber = await numberGenerator.GenerateAsync("SE", wo.CompanyId);
        entry.Notes = $"Material Consumption for Work Order {wo.WorkOrderNumber ?? wo.Id.ToString()}";

        // Validate and add items
        decimal totalConsumedValue = 0;
        var wipWarehouseId = wo.WipWarehouseId ?? wo.SourceWarehouseId;

        foreach (var item in input.Items)
        {
            // Validate consumption qty does not exceed transferred qty per gotcha #491
            var woItem = wo.RequiredItems.FirstOrDefault(ri => ri.ItemId == item.ItemId);
            if (woItem != null && item.Quantity > woItem.TransferredQuantity - woItem.ConsumedQuantity)
            {
                throw new BusinessException("MyERP:10016")
                    .WithData("itemId", item.ItemId)
                    .WithData("consumed", item.Quantity)
                    .WithData("transferred", woItem.TransferredQuantity);
            }

            var warehouseId = item.WarehouseId ?? wipWarehouseId;
            if (!warehouseId.HasValue)
                throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse)
                    .WithData("field", "Consumption Warehouse");

            // Get current valuation rate for the item
            var balance = await _valuationService.GetCurrentBalanceAsync(item.ItemId, warehouseId.Value);
            var rate = balance.ValuationRate;
            totalConsumedValue += item.Quantity * rate;

            entry.AddItem(
                itemId: item.ItemId,
                quantity: item.Quantity,
                sourceWarehouseId: warehouseId.Value,
                targetWarehouseId: null,
                valuationRate: rate);

            // Per DO-NOT: "Consume raw materials twice when material_consumption ON" — this method's
            // own doc comment already claims this rule is enforced, but nothing here ever updated
            // WorkOrderItem.ConsumedQuantity. RecordProductionAsync's CalculateRawMaterialConsumption
            // derives "already consumed" purely from this field (unconsumed = RequiredQuantity -
            // ConsumedQuantity) — with it never incremented here, completing production later saw
            // zero prior consumption and recalculated + re-issued the SAME raw materials a second time.
            if (woItem != null)
            {
                woItem.ConsumedQuantity += item.Quantity;
            }
        }

        // Submit + post: StockPostingService creates the SLE/Bin movement (same mechanism
        // StockEntryAppService.PostAsync uses), DocumentPostingOrchestrator posts the GL Journal
        // Entry — this previously moved stock via a raw _valuationService/_binService loop and
        // never called DocumentPostingOrchestrator at all, same GL-skip gap RecordProductionAsync
        // and CreateDisassemblyStockEntryAsync had (both fixed earlier this session).
        entry.Submit();
        entry.Post();
        var stockPostingService = LazyServiceProvider
            .LazyGetRequiredService<Inventory.DomainServices.StockPostingService>();
        await stockPostingService.PostStockEntryAsync(entry);
        await FlushPendingChangesAsync();
        var postingOrchestrator = LazyServiceProvider
            .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        await postingOrchestrator.PostStockEntryAsync(entry);

        await seRepo.InsertAsync(entry, autoSave: true);
        await _workOrderRepository.UpdateAsync(wo, autoSave: true);

        return new MaterialConsumptionResultDto
        {
            StockEntryId = entry.Id,
            EntryNumber = entry.EntryNumber,
            TotalConsumedValue = totalConsumedValue,
            ItemCount = input.Items.Count
        };
    }

    /// <summary>
    /// Creates a draft Material Request for the raw materials of <paramref name="quantity"/> finished goods
    /// (all that is left when omitted), less what was already transferred, requested or picked.
    /// Maps to ERPNext <c>work_order/mapper.py make_material_request</c>.
    /// </summary>
    [Authorize(MyERPPermissions.MaterialRequests.Create)]
    public async Task<MaterialRequestDto> CreateMaterialRequestFromWorkOrderAsync(Guid workOrderId, decimal? quantity = null)
    {
        var wo = await _workOrderRepository.GetAsync(workOrderId, includeDetails: true);

        if (wo.Status is not (WorkOrderStatus.Submitted or WorkOrderStatus.NotStarted or WorkOrderStatus.StockReserved or WorkOrderStatus.StockPartiallyReserved or WorkOrderStatus.InProcess))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        if (quantity is <= 0m)
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Quantity must be greater than zero.");

        var itemIds = wo.RequiredItems.Select(r => r.ItemId).Distinct().ToList();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var stockUomByItem = (await itemRepo.GetListAsync(i => itemIds.Contains(i.Id)))
            .Where(i => !string.IsNullOrWhiteSpace(i.Uom))
            .ToDictionary(i => i.Id, i => i.Uom);
        var uomRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Uom, Guid>>();
        var wholeNumberUoms = (await uomRepo.GetListAsync(u => u.MustBeWholeNumber))
            .Select(u => u.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var demand = DomainServices.WorkOrderManager.CalculatePendingMaterialDemand(
            wo,
            await GetRequestedOrPickedQtyByItemAsync(wo.Id),
            quantity.HasValue ? quantity.Value / wo.Quantity : 1m,
            itemId => stockUomByItem.TryGetValue(itemId, out var uom) && wholeNumberUoms.Contains(uom));

        if (demand.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.MaterialRequestAlreadyExists)
                .WithData("detail", "All required items have already been transferred, requested or picked.");

        // The request has one source warehouse; leave it open when the materials come from several.
        var sourceWarehouseIds = wo.RequiredItems
            .Where(r => demand.Any(d => d.ItemId == r.ItemId))
            .Select(r => r.SourceWarehouseId ?? wo.SourceWarehouseId)
            .Distinct()
            .ToList();

        var number = await _numberGenerator.GenerateAsync("MR", wo.CompanyId);
        var mr = new MaterialRequest(
            GuidGenerator.Create(), wo.CompanyId, number,
            MaterialRequestType.MaterialTransfer, MalaysiaTime.Today, CurrentTenant.Id)
        {
            WorkOrderId = wo.Id,
            RequiredByDate = MalaysiaTime.Today,
            SourceWarehouseId = sourceWarehouseIds.Count == 1 ? sourceWarehouseIds[0] : null,
            TargetWarehouseId = wo.WipWarehouseId,
        };

        foreach (var line in demand)
        {
            // A request row's warehouse is where the material is needed, so WIP and not the store it comes from.
            mr.AddItem(line.ItemId, line.ItemName, line.Quantity,
                stockUomByItem.GetValueOrDefault(line.ItemId, "Unit"), wo.WipWarehouseId);
        }

        await _materialRequestRepository.InsertAsync(mr);

        return ObjectMapper.Map<MaterialRequest, MaterialRequestDto>(mr);
    }

    /// <summary>
    /// Material already on its way to the order: open Material Transfer requests, plus pick lists that do not
    /// serve one of those requests. Per ERPNext <c>RequiredItemsService._material_request_pending_qty_by_item</c>
    /// and <c>_pick_list_pending_qty_by_item</c>.
    /// </summary>
    private async Task<Dictionary<Guid, decimal>> GetRequestedOrPickedQtyByItemAsync(Guid workOrderId)
    {
        var openRequests = await _materialRequestRepository.GetListAsync(
            mr => mr.WorkOrderId == workOrderId
                && mr.JobCardId == null
                && mr.RequestType == MaterialRequestType.MaterialTransfer
                && (mr.Status == Core.DocumentStatus.Submitted || mr.Status == Core.DocumentStatus.Completed),
            includeDetails: true);
        var openRequestIds = openRequests.Select(mr => mr.Id).ToHashSet();

        var pickListRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.PickList, Guid>>();
        var pickLists = await pickListRepo.GetListAsync(
            p => p.WorkOrderId == workOrderId && p.Status == Core.DocumentStatus.Submitted,
            includeDetails: true);

        var requested = openRequests.SelectMany(mr => mr.Items)
            .Select(i => (i.ItemId, Qty: (i.Quantity - i.OrderedQuantity) * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m)));
        var picked = pickLists
            .Where(p => !p.MaterialRequestId.HasValue || !openRequestIds.Contains(p.MaterialRequestId.Value))
            .SelectMany(p => p.Items)
            .Select(i => (i.ItemId, Qty: i.PendingQty * (i.ConversionFactor > 0 ? i.ConversionFactor : 1m)));

        return requested.Concat(picked)
            .Where(x => x.Qty > 0)
            .GroupBy(x => x.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Qty));
    }

    /// <summary>
    /// Creates a Material Transfer for Manufacture Stock Entry from a Work Order.
    /// Transfers raw materials from source warehouse to WIP warehouse.
    /// 
    /// Per ERPNext WO → SE mapper:
    /// - Purpose = "Material Transfer for Manufacture"
    /// - Items come from WO.RequiredItems with pending qty (required - already_transferred)
    /// - Source warehouse from WO item or WO.SourceWarehouse
    /// - Target warehouse = WO.WipWarehouse
    /// - Per DO-NOT: "Allow excess material transfer beyond required_qty - already_transferred_qty"
    ///   (exceptions: returns and "Material Transferred" backflush mode)
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<StockEntryResultDto> CreateMaterialTransferForManufactureAsync(Guid workOrderId, decimal? quantity = null)
    {
        var wo = await _workOrderRepository.GetAsync(workOrderId, includeDetails: true);

        if (!wo.IsAwaitingStart && wo.Status != WorkOrderStatus.InProcess)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Work Order must be Submitted or In Process to transfer materials");

        var wipWarehouseId = wo.WipWarehouseId ?? wo.SourceWarehouseId;
        if (!wipWarehouseId.HasValue)
            throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse)
                .WithData("field", "WIP Warehouse");

        var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        var settings = await settingsRepo.FindAsync(x => x.CompanyId == wo.CompanyId);
        var allowancePct = settings?.TransferExtraMaterialsPercentage > 0
            ? settings.TransferExtraMaterialsPercentage
            : settings?.OverproductionPercentage ?? 0m;
        var woManager = LazyServiceProvider.LazyGetRequiredService<DomainServices.WorkOrderManager>();
        var takesAnyQuantity = string.Equals(
            await woManager.GetBackflushMethodAsync(wo.BomId, wo.CompanyId),
            "Material Transferred for Manufacture", StringComparison.OrdinalIgnoreCase);

        if (quantity.HasValue)
        {
            var maxQuantity = Math.Max(0m, Math.Round(
                wo.Quantity * (1m + allowancePct / 100m) - wo.MaterialTransferred, 4));
            if (quantity.Value <= 0m || quantity.Value > maxQuantity)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Quantity to transfer ({quantity.Value:0.####}) must be more than 0 and at most {maxQuantity:0.####}, the quantity still transferable for Work Order {wo.WorkOrderNumber}.");
        }

        // Rows of one item stay apart per source warehouse (ERPNext PR #60647).
        var pendingItems = wo.RequiredItems
            .GroupBy(i => new { i.ItemId, SourceWarehouseId = i.SourceWarehouseId ?? wo.SourceWarehouseId })
            .Select(g =>
            {
                var required = g.Sum(i => i.RequiredQuantity);
                var transferred = g.Sum(i => i.TransferredQuantity);
                var wanted = quantity.HasValue
                    ? required * quantity.Value / wo.Quantity
                    : required - transferred;
                if (quantity.HasValue && !takesAnyQuantity)
                    wanted = Math.Min(wanted, required * (1m + allowancePct / 100m) - transferred);
                return new
                {
                    g.Key.ItemId,
                    g.Key.SourceWarehouseId,
                    Quantity = Math.Round(wanted, 4),
                    FirstRowId = g.First().Id,
                };
            })
            .Where(i => i.Quantity > 0)
            .ToList();

        if (!pendingItems.Any())
            throw new BusinessException(MyERPDomainErrorCodes.AllMaterialsAlreadyTransferred)
                .WithData("reason", "All required materials have already been transferred");

        // Create Stock Entry
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        var entry = new Inventory.Entities.StockEntry(
            GuidGenerator.Create(), wo.CompanyId,
            StockEntryType.MaterialTransferForManufacture,
            MalaysiaTime.Today, CurrentTenant.Id)
        {
            WorkOrderId = wo.Id,
            EntryNumber = await _numberGenerator.GenerateAsync("SE", wo.CompanyId),
            Notes = $"Material Transfer for Manufacture — WO {wo.WorkOrderNumber}",
        };

        var isShort = false;
        var sreManager = LazyServiceProvider.LazyGetRequiredService<MyERP.Inventory.DomainServices.StockReservationManager>();
        foreach (var item in pendingItems)
        {
            if (!item.SourceWarehouseId.HasValue)
            {
                isShort = true;
                continue;
            }

            var sourceWarehouseId = item.SourceWarehouseId.Value;
            var balance = await _valuationService.GetCurrentBalanceAsync(item.ItemId, sourceWarehouseId);
            var transferQty = Math.Min(item.Quantity, balance.Quantity); // Cap at available
            if (transferQty < item.Quantity) isShort = true;
            if (transferQty <= 0) continue;

            var allocations = await sreManager.AllocateReservedMaterialsForTransferAsync(
                "WorkOrder", wo.Id, item.ItemId, sourceWarehouseId, transferQty, item.FirstRowId);

            foreach (var alloc in allocations)
            {
                var seItem = entry.AddItem(
                    itemId: item.ItemId,
                    quantity: alloc.Quantity,
                    sourceWarehouseId: sourceWarehouseId,
                    targetWarehouseId: wipWarehouseId.Value,
                    valuationRate: balance.ValuationRate);
                seItem.BatchId = alloc.BatchId;
            }
        }

        // State the finished-good quantity only when the entry covers it in full. Left at zero, the order
        // derives its coverage from the items, so a shortage does not count as supplied.
        entry.FgCompletedQty = isShort
            ? 0m
            : quantity ?? Math.Max(0m, wo.Quantity - wo.MaterialTransferred);

        if (!entry.Items.Any())
            throw new BusinessException("MyERP:10018")
                .WithData("reason", "No materials available for transfer (insufficient stock)");

        await seRepo.InsertAsync(entry);

        return new StockEntryResultDto
        {
            StockEntryId = entry.Id,
            EntryNumber = entry.EntryNumber,
            EntryType = StockEntryType.MaterialTransferForManufacture.ToString(),
            ItemCount = entry.Items.Count,
            TotalValue = entry.TotalIncomingValue,
        };
    }

    /// <summary>
    /// Creates a Material Return Stock Entry from a Work Order, returning unconsumed materials from WIP back to source store.
    /// Per ERPNext make_stock_return_entry / PR #59310 (commit a46930e10a):
    /// Available returnable materials = TransferredQuantity - ConsumedQuantity
    /// where consumption excludes both "Manufacture" and "Material Consumption for Manufacture" entries.
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<StockEntryResultDto> CreateMaterialReturnForManufactureAsync(Guid workOrderId)
    {
        var wo = await _workOrderRepository.GetAsync(workOrderId, includeDetails: true);

        // Per ERPNext PR #59617 / commit b4d6595f94: components can be returned only after Work Order is Completed or Closed
        if (wo.Status is not (WorkOrderStatus.Completed or WorkOrderStatus.Closed))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", $"Components can be returned only after Work Order {wo.WorkOrderNumber ?? wo.Id.ToString()} is Completed or Closed");

        var wipWarehouseId = wo.WipWarehouseId ?? wo.SourceWarehouseId;
        if (!wipWarehouseId.HasValue)
            throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse)
                .WithData("field", "WIP Warehouse");

        // Available returnable materials = TransferredQuantity - ConsumedQuantity
        // Per ERPNext PR #59310: both Manufacture and Material Consumption entries are subtracted
        var returnableItems = wo.RequiredItems
            .Where(i => i.TransferredQuantity - i.ConsumedQuantity > 0)
            .ToList();

        if (!returnableItems.Any())
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "No unconsumed materials available to return for this Work Order");

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        var priorStockEntries = await seRepo.GetListAsync(
            se => se.WorkOrderId == wo.Id
                && (se.Status == Core.DocumentStatus.Submitted || se.Status == Core.DocumentStatus.Posted),
            includeDetails: true);

        var transferItems = priorStockEntries
            .Where(se => se.EntryType == StockEntryType.MaterialTransferForManufacture && !se.IsReturn)
            .SelectMany(se => se.Items)
            .ToList();

        var priorConsumedItems = priorStockEntries
            .Where(se => se.EntryType == StockEntryType.Manufacture
                || se.EntryType == StockEntryType.MaterialConsumptionForManufacture
                || (se.EntryType == StockEntryType.MaterialTransferForManufacture && se.IsReturn))
            .SelectMany(se => se.Items)
            .Where(i => !i.IsFinishedItem)
            .ToList();

        var productionService = LazyServiceProvider
            .LazyGetRequiredService<Manufacturing.Services.WorkOrderProductionService>();

        var entry = new Inventory.Entities.StockEntry(
            GuidGenerator.Create(), wo.CompanyId,
            StockEntryType.MaterialTransferForManufacture,
            MalaysiaTime.Today, CurrentTenant.Id)
        {
            WorkOrderId = wo.Id,
            EntryNumber = await _numberGenerator.GenerateAsync("SE", wo.CompanyId),
            IsReturn = true,
            Notes = $"Material Return for Manufacture — WO {wo.WorkOrderNumber}",
        };

        foreach (var item in returnableItems)
        {
            var targetWarehouseId = item.SourceWarehouseId ?? wo.SourceWarehouseId;
            if (!targetWarehouseId.HasValue)
                continue;

            var returnQty = item.TransferredQuantity - item.ConsumedQuantity;
            // Per ERPNext PR #61581 (commit d6468175a8): keep transferred materials in stock UOM (StockQty) for return calculation
            var itemTransferred = transferItems.Where(i => i.ItemId == item.ItemId).Sum(i => i.StockQty > 0 ? i.StockQty : i.Quantity);
            var itemConsumedOrReturned = priorConsumedItems.Where(i => i.ItemId == item.ItemId).Sum(i => i.StockQty > 0 ? i.StockQty : i.Quantity);
            if (itemTransferred > 0)
            {
                var netAvailable = Math.Max(0m, itemTransferred - itemConsumedOrReturned);
                returnQty = Math.Min(returnQty, netAvailable);
            }

            if (returnQty <= 0)
                continue;

            var balance = await _valuationService.GetCurrentBalanceAsync(item.ItemId, wipWarehouseId.Value);

            var itemTransfers = transferItems.Where(i => i.ItemId == item.ItemId && i.BatchId.HasValue).ToList();
            if (itemTransfers.Any())
            {
                var batchSplits = productionService.CalculateTransferredBatchConsumption(
                    item.ItemId,
                    returnQty,
                    transferItems,
                    priorConsumedItems);

                foreach (var split in batchSplits)
                {
                    entry.AddItem(
                        itemId: item.ItemId,
                        quantity: split.Quantity,
                        sourceWarehouseId: wipWarehouseId.Value,
                        targetWarehouseId: targetWarehouseId.Value,
                        valuationRate: balance.ValuationRate,
                        batchId: split.BatchId);
                }
            }
            else
            {
                entry.AddItem(
                    itemId: item.ItemId,
                    quantity: returnQty,
                    sourceWarehouseId: wipWarehouseId.Value,
                    targetWarehouseId: targetWarehouseId.Value,
                    valuationRate: balance.ValuationRate);
            }
        }

        if (!entry.Items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "No valid return items could be added");

        await seRepo.InsertAsync(entry);

        return new StockEntryResultDto
        {
            StockEntryId = entry.Id,
            EntryNumber = entry.EntryNumber,
            EntryType = StockEntryType.MaterialTransferForManufacture.ToString(),
            ItemCount = entry.Items.Count,
            TotalValue = entry.TotalIncomingValue,
        };
    }

    /// <summary>
    /// Creates a Manufacture Stock Entry from a Work Order.
    /// Consumes raw materials from WIP warehouse and produces finished goods.
    /// 
    /// Per ERPNext WO → SE mapper (purpose = "Manufacture"):
    /// - Outgoing items (RM): from WIP warehouse, quantities from WO.RequiredItems × ratio
    /// - Incoming item (FG): to FG warehouse, qty = fg_completed_qty
    /// - FG rate = sum(RM consumed value) / fg_qty (cost rollup)
    /// - Process loss absorbed into FG rate (no separate entry)
    /// Per DO-NOT: "Allow multiple different FG items in Manufacture stock entry (only ONE unique FG allowed)"
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<StockEntryResultDto> CreateManufactureStockEntryAsync(CreateManufactureStockEntryDto input)
    {
        var wo = await _workOrderRepository.GetAsync(input.WorkOrderId, includeDetails: true);

        if (wo.Status != WorkOrderStatus.InProcess
            && !(wo.SkipTransfer && wo.IsAwaitingStart))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Work Order must be In Process to record manufacture");

        if (input.FgQuantity <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "FG Quantity");

        if (input.ProcessLossQty < 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Process Loss Qty cannot be negative.");
        }

        // Per ERPNext PR #59567 / commit c625a6bafa: manufacture qty must exceed process loss to produce a finished good
        if (input.ProcessLossQty > 0 && (input.FgQuantity - input.ProcessLossQty) <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Qty for Manufacture must be greater than the process loss of {input.ProcessLossQty} to produce a finished good.");
        }

        // Overproduction check includes cumulative ProcessLossQty (ERPNext PR #58847)
        var settings = await GetManufacturingSettingsAsync(wo.CompanyId);
        var overproductionPct = settings?.OverproductionPercentage ?? 5m;
        var maxAllowed = wo.Quantity * (1 + overproductionPct / 100m);
        if (wo.ProducedQuantity + wo.ProcessLossQty + input.FgQuantity > maxAllowed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.WorkOrderOverproduction)
                .WithData("maxAllowed", maxAllowed)
                .WithData("produced", wo.ProducedQuantity + wo.ProcessLossQty)
                .WithData("attempted", input.FgQuantity);
        }

        var bomForMfg = wo.BomId != Guid.Empty ? await _bomRepository.FindAsync(wo.BomId) : null;
        var transferAgainstJobCardForMfg = string.Equals(bomForMfg?.TransferMaterialAgainst, "Job Card", StringComparison.OrdinalIgnoreCase);
        DomainServices.WorkOrderManager.ValidateQtyAgainstTransferredQty(
            wo, input.FgQuantity, overproductionPct, transferAgainstJobCardForMfg);

        var fgWarehouseId = wo.FgWarehouseId ?? wo.WipWarehouseId;
        var wipWarehouseId = wo.WipWarehouseId ?? wo.SourceWarehouseId;
        if (!fgWarehouseId.HasValue)
            throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse)
                .WithData("field", "FG Warehouse");

        // Create Manufacture Stock Entry
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        var entry = new Inventory.Entities.StockEntry(
            GuidGenerator.Create(), wo.CompanyId,
            StockEntryType.Manufacture,
            MalaysiaTime.Today, CurrentTenant.Id)
        {
            WorkOrderId = wo.Id,
            EntryNumber = await _numberGenerator.GenerateAsync("SE", wo.CompanyId),
            FgCompletedQty = input.FgQuantity,
            ProcessLossQty = input.ProcessLossQty,
            Notes = $"Manufacture — WO {wo.WorkOrderNumber}",
        };

        // Add RM consumption items (outgoing from WIP). Delegates the quantity calc to
        // WorkOrderProductionService.CalculateRawMaterialConsumption (the same domain method
        // RecordProductionAsync uses) instead of the old `RequiredQuantity * ratio` formula this
        // method used to inline — that formula ignored WorkOrderItem.ConsumedQuantity entirely, so
        // any RM already recorded via a separate Material Consumption entry got re-consumed a
        // second time here (a real double-consumption bug, not just a valuation nuance — the same
        // "Consume raw materials twice when material_consumption ON" case CreateMaterialConsumptionAsync's
        // own doc comment already calls out, just from the other creation path).
        decimal totalRmCost = 0;
        var productionService = LazyServiceProvider
            .LazyGetRequiredService<Manufacturing.Services.WorkOrderProductionService>();
        var backflushMethod = settings?.BackflushRawMaterialsBasedOn ?? "BOM";
        var consumptionItems = productionService.CalculateRawMaterialConsumption(wo, input.FgQuantity, backflushMethod);

        // Load prior transfers and consumptions for Work Order (ERPNext PR #59600 & #59601)
        var priorStockEntries = await seRepo.GetListAsync(
            se => se.WorkOrderId == wo.Id
                && (se.Status == Core.DocumentStatus.Submitted || se.Status == Core.DocumentStatus.Posted),
            includeDetails: true);

        var transferItems = priorStockEntries
            .Where(se => se.EntryType == StockEntryType.MaterialTransferForManufacture && !se.IsReturn)
            .SelectMany(se => se.Items)
            .ToList();

        var priorConsumedItems = priorStockEntries
            .Where(se => se.EntryType == StockEntryType.Manufacture
                || se.EntryType == StockEntryType.MaterialConsumptionForManufacture
                || (se.EntryType == StockEntryType.MaterialTransferForManufacture && se.IsReturn))
            .SelectMany(se => se.Items)
            .Where(i => !i.IsFinishedItem)
            .ToList();

        var stockReservationManager = LazyServiceProvider
            .LazyGetService<Inventory.DomainServices.StockReservationManager>();

        foreach (var rmItem in consumptionItems)
        {
            var sourceWh = (wo.SkipTransfer && !wo.FromWipWarehouse)
                ? (rmItem.SourceWarehouseId ?? wo.SourceWarehouseId ?? wipWarehouseId)
                : (wipWarehouseId ?? rmItem.SourceWarehouseId);
            if (!sourceWh.HasValue) continue;

            var altSplits = productionService.CalculateAlternativeItemConsumption(
                rmItem.ItemId,
                rmItem.Quantity,
                transferItems,
                priorConsumedItems);

            foreach (var altSplit in altSplits)
            {
                var balance = await _valuationService.GetCurrentBalanceAsync(altSplit.ItemId, sourceWh.Value);
                var rate = balance.ValuationRate;

                var itemTransfers = transferItems.Where(i => i.ItemId == altSplit.ItemId && i.BatchId.HasValue).ToList();
                if (itemTransfers.Any())
                {
                    var candidateBatchIds = itemTransfers.Select(i => i.BatchId!.Value).Distinct().ToList();
                    Dictionary<Guid, decimal>? unreservedMap = null;

                    if (stockReservationManager != null)
                    {
                        unreservedMap = await stockReservationManager.GetUnreservedBatchQuantitiesAsync(
                            altSplit.ItemId,
                            sourceWh.Value,
                            candidateBatchIds,
                            ignoreVoucherType: "Work Order",
                            ignoreVoucherId: wo.Id);
                    }

                    var batchSplits = productionService.CalculateTransferredBatchConsumption(
                        altSplit.ItemId,
                        altSplit.Quantity,
                        transferItems,
                        priorConsumedItems,
                        unreservedMap);

                    foreach (var split in batchSplits)
                    {
                        totalRmCost += split.Quantity * rate;

                        entry.AddItem(
                            itemId: altSplit.ItemId,
                            quantity: split.Quantity,
                            sourceWarehouseId: sourceWh.Value,
                            targetWarehouseId: null,
                            valuationRate: rate,
                            batchId: split.BatchId,
                            originalItemId: altSplit.OriginalItemId,
                            allowAlternativeItem: altSplit.OriginalItemId.HasValue || wo.AllowAlternativeItem);
                    }
                }
                else
                {
                    totalRmCost += altSplit.Quantity * rate;

                    entry.AddItem(
                        itemId: altSplit.ItemId,
                        quantity: altSplit.Quantity,
                        sourceWarehouseId: sourceWh.Value,
                        targetWarehouseId: null,
                        valuationRate: rate,
                        originalItemId: altSplit.OriginalItemId,
                        allowAlternativeItem: altSplit.OriginalItemId.HasValue || wo.AllowAlternativeItem);
                }
            }
        }

        // Fold in RM value already recorded via a prior, separate Material Consumption entry —
        // CalculateRawMaterialConsumption correctly excludes that RM from consumptionItems above
        // (so it isn't re-issued), but its value must still land in the FG's cost.
        totalRmCost += await GetPriorMaterialConsumptionValueAsync(wo.Id);

        // Operating cost from BOM operations and WO additional operating cost
        var bom = await _bomRepository.GetAsync(wo.BomId, includeDetails: true);
        entry.TotalAdditionalCosts += CalculateManufactureAdditionalCosts(wo, bom, input.FgQuantity);

        // Add good FG production item (excluding process loss so process loss absorbs into FG rate)
        // Per PR #57334: when consumed cost is known (RM rows present) but zero (free inputs),
        // preserve zero rate — do NOT fall back to BOM cost or existing valuation rate.
        var fgOutputQty = input.FgQuantity - input.ProcessLossQty;
        var fgAllocatedCost = totalRmCost * (bom.FgCostAllocationPercentage / 100m);
        var hasConsumptionBasis = entry.Items.Any(i => i.SourceWarehouseId.HasValue);
        var fgRate = fgOutputQty > 0 ? fgAllocatedCost / fgOutputQty : 0m;
        entry.AddItem(
            itemId: wo.ItemId,
            quantity: fgOutputQty,
            sourceWarehouseId: null,
            targetWarehouseId: fgWarehouseId.Value,
            valuationRate: fgRate,
            isFinishedItem: true);

        AddManufactureSecondaryItems(entry, wo, bom, input.FgQuantity, totalRmCost, fgWarehouseId);

        if (entry.TotalAdditionalCosts > 0)
        {
            Inventory.DomainServices.StockEntryManager.DistributeAdditionalCosts(entry);
        }

        // Validate consumed quantities against BOM requirements (PR #60090)
        var seManager = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockEntryManager>();
        var bomComponentTuples = bom.Items
            .Select(bi => (bi.ItemId, bi.ItemName, bi.GetQtyConsumedPerUnit(bom.Quantity)))
            .ToList();
        seManager.ValidateManufactureBomComponentQty(entry, bomComponentTuples, bom.BomNumber);

        await seRepo.InsertAsync(entry);

        return new StockEntryResultDto
        {
            StockEntryId = entry.Id,
            EntryNumber = entry.EntryNumber,
            EntryType = StockEntryType.Manufacture.ToString(),
            ItemCount = entry.Items.Count,
            TotalValue = totalRmCost,
        };
    }

    private static decimal CalculateManufactureAdditionalCosts(
        WorkOrder wo, BillOfMaterials bom, decimal totalManufacturedQty)
    {
        var unitOperatingCost = (bom.Quantity > 0 && bom.OperatingCost > 0)
            ? bom.OperatingCost / bom.Quantity
            : 0m;
        var operatingCost = Math.Round(unitOperatingCost * totalManufacturedQty, 4);

        var addlCost = (wo.AdditionalOperatingCost > 0 && wo.Quantity > 0)
            ? Math.Round((wo.AdditionalOperatingCost / wo.Quantity) * totalManufacturedQty, 4)
            : 0m;

        return operatingCost + addlCost;
    }

    private static void AddManufactureSecondaryItems(
        Inventory.Entities.StockEntry entry,
        WorkOrder wo,
        BillOfMaterials bom,
        decimal totalManufacturedQty,
        decimal totalRmCost,
        Guid? fallbackTargetWarehouseId)
    {
        if (bom.Quantity <= 0 || totalManufacturedQty <= 0) return;

        foreach (var secItem in bom.SecondaryItems)
        {
            var secQty = secItem.EffectiveQuantity * (totalManufacturedQty / bom.Quantity);
            if (secQty <= 0) continue;

            var secCost = totalRmCost * (secItem.CostAllocationPercentage / 100m);
            var secRate = secCost / secQty;

            var secWarehouseId = secItem.SecondaryItemType == SecondaryItemType.Scrap
                ? (wo.ScrapWarehouseId ?? bom.ScrapWarehouseId ?? fallbackTargetWarehouseId)
                : fallbackTargetWarehouseId;

            if (secWarehouseId.HasValue)
            {
                entry.AddItem(
                    itemId: secItem.ItemId,
                    quantity: secQty,
                    sourceWarehouseId: null,
                    targetWarehouseId: secWarehouseId.Value,
                    valuationRate: secRate,
                    secondaryItemType: secItem.SecondaryItemType.ToString(),
                    valuationType: secItem.ValuationType,
                    bomSecondaryItemId: secItem.Id,
                    processLossPercentage: secItem.ProcessLossPercentage);
            }
        }
    }

    /// <summary>
    /// Gets alternative finished goods details and available convertible qty for a Work Order (upstream PR #58479).
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Default)]
    public async Task<AlternativeFinishedGoodsDetailsDto> GetFgConversionDetailsAsync(Guid workOrderId)
    {
        var wo = await _workOrderRepository.GetAsync(workOrderId);
        var productionItem = wo.ItemId;

        var altRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ItemAlternative, Guid>>();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Item, Guid>>();
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();

        var altQuery = await altRepo.GetQueryableAsync();
        var directAlts = altQuery.Where(a => a.ItemId == productionItem).Select(a => a.AlternativeItemId).ToList();
        var twoWayAlts = altQuery.Where(a => a.AlternativeItemId == productionItem && a.TwoWay).Select(a => a.ItemId).ToList();
        var allowedAltIds = directAlts.Concat(twoWayAlts).Distinct().ToList();

        var itemQuery = await itemRepo.GetQueryableAsync();
        var altItems = itemQuery
            .Where(i => allowedAltIds.Contains(i.Id))
            .Select(i => new AlternativeFinishedGoodItemDto
            {
                ItemId = i.Id,
                ItemCode = i.ItemCode,
                ItemName = i.ItemName
            })
            .ToList();

        var seQuery = await seRepo.GetQueryableAsync();
        var alreadyConvertedQty = seQuery
            .Where(s => s.WorkOrderId == wo.Id && s.IsFgConversion && s.Status != Core.DocumentStatus.Cancelled)
            .SelectMany(s => s.Items)
            .Where(i => i.ItemId == productionItem && i.SourceWarehouseId.HasValue)
            .Sum(i => (decimal?)i.Quantity) ?? 0m;

        var availableQty = Math.Max(0m, wo.ProducedQuantity - alreadyConvertedQty);

        return new AlternativeFinishedGoodsDetailsDto
        {
            AlternativeItems = altItems,
            AvailableQty = availableQty
        };
    }

    /// <summary>
    /// Creates a Repack Stock Entry converting produced Work Order finished goods to alternative finished goods
    /// (upstream PR #58479 / commit 1f7f8cd9d3).
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<StockEntryResultDto> CreateFgConversionEntryAsync(CreateFgConversionEntryDto input)
    {
        if (input.Quantity <= 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "The qty to convert must be greater than zero.");
        }

        var wo = await _workOrderRepository.GetAsync(input.WorkOrderId);

        // Validate manufacturing setting allow_alternative_finished_goods
        var settings = await GetManufacturingSettingsAsync(wo.CompanyId);
        if (!(settings?.AllowAlternativeFinishedGoods ?? false))
        {
            var abpSettingVal = await SettingProvider.GetOrNullAsync(MyERP.Settings.MyERPSettings.Manufacturing.AllowAlternativeFinishedGoods);
            if (string.IsNullOrEmpty(abpSettingVal) || !bool.TryParse(abpSettingVal, out var parsed) || !parsed)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "Enable 'Allow Alternative Finished Goods' in Manufacturing Settings to make a finished good conversion entry.");
            }
        }

        var fgWarehouseId = wo.FgWarehouseId ?? wo.WipWarehouseId;
        if (!fgWarehouseId.HasValue)
        {
            throw new BusinessException(MyERPDomainErrorCodes.MissingWarehouse)
                .WithData("field", "Finished Goods Warehouse");
        }

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        var entry = new Inventory.Entities.StockEntry(
            GuidGenerator.Create(),
            wo.CompanyId,
            StockEntryType.Repack,
            MalaysiaTime.Today,
            CurrentTenant.Id)
        {
            WorkOrderId = wo.Id,
            IsFgConversion = true,
            EntryNumber = await _numberGenerator.GenerateAsync("SE", wo.CompanyId),
            Notes = $"Finished Good Conversion — WO {wo.WorkOrderNumber}",
        };

        // Source item (consumed production item from FG warehouse)
        var balance = await _valuationService.GetCurrentBalanceAsync(wo.ItemId, fgWarehouseId.Value);
        var sourceValuationRate = balance.ValuationRate;

        entry.AddItem(
            itemId: wo.ItemId,
            quantity: input.Quantity,
            sourceWarehouseId: fgWarehouseId.Value,
            targetWarehouseId: null,
            valuationRate: sourceValuationRate,
            isFinishedItem: false);

        // Target item (produced alternative item to FG warehouse)
        entry.AddItem(
            itemId: input.AlternativeItemId,
            quantity: input.Quantity,
            sourceWarehouseId: null,
            targetWarehouseId: fgWarehouseId.Value,
            valuationRate: sourceValuationRate,
            isFinishedItem: true);

        // Validate via StockEntryManager
        var seManager = LazyServiceProvider.LazyGetRequiredService<StockEntryManager>();
        var altRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ItemAlternative, Guid>>();
        var mfgSettingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        await seManager.ValidateFgConversionAsync(entry, _workOrderRepository, altRepo, seRepo, mfgSettingsRepo);

        await seRepo.InsertAsync(entry);

        return new StockEntryResultDto
        {
            StockEntryId = entry.Id,
            EntryNumber = entry.EntryNumber,
            EntryType = StockEntryType.Repack.ToString(),
            ItemCount = entry.Items.Count,
            TotalValue = input.Quantity * sourceValuationRate,
        };
    }

    private async Task<ManufacturingSettings?> GetManufacturingSettingsAsync(Guid companyId)
    {
        var settingsRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        var q = await settingsRepo.GetQueryableAsync();
        return q.FirstOrDefault(s => s.CompanyId == companyId);
    }

    /// <summary>
    /// Flushes pending changes (e.g. StockPostingService's just-inserted SLEs) to the DB without
    /// completing/committing the ambient UnitOfWork — a later exception in the same method still
    /// rolls everything back together under a real transactional UnitOfWork. Needed before
    /// DocumentPostingOrchestrator.PostStockEntryAsync's own `_sleRepository.GetListAsync(...)` call:
    /// without this, that query can see zero rows (nothing having been saved yet), so its GL switch
    /// never runs and the Journal Entry silently never gets built or inserted — the caller still
    /// returns successfully, so this fails 100% silently. Confirmed via
    /// RecordProductionAsync_JournalIsReadableAfterTheCallCompletes (MaterialConsumptionFgValuationTests).
    /// </summary>
    private async Task FlushPendingChangesAsync()
    {
        var uowManager = LazyServiceProvider.LazyGetRequiredService<Volo.Abp.Uow.IUnitOfWorkManager>();
        if (uowManager.Current != null)
        {
            await uowManager.Current.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Sums the value of raw materials already recorded as consumed via posted
    /// MaterialConsumptionForManufacture stock entries for this Work Order. RM consumed this way
    /// is correctly excluded from re-issue by CalculateRawMaterialConsumption's ConsumedQuantity-aware
    /// formula, but its cost must still be folded into the FG's valuation — otherwise every FG
    /// produced after a Material Consumption entry silently drops that portion of its cost.
    /// </summary>
    private async Task<decimal> GetPriorMaterialConsumptionValueAsync(Guid workOrderId)
    {
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        var priorEntries = await seRepo.GetListAsync(
            se => se.WorkOrderId == workOrderId
                && se.EntryType == StockEntryType.MaterialConsumptionForManufacture
                && se.Status == Core.DocumentStatus.Posted,
            includeDetails: true);
        return priorEntries.SelectMany(se => se.Items).Sum(i => i.Quantity * (i.ValuationRate ?? 0));
    }

    /// <summary>
    /// Returns production cost breakdown for a completed/in-process Work Order.
    /// Per ERPNext BOM Costing: compares actual consumed cost vs BOM standard cost.
    /// </summary>
    public async Task<ProductionCostBreakdownDto> GetProductionCostBreakdownAsync(Guid workOrderId)
    {
        var wo = await _workOrderRepository.GetAsync(workOrderId, includeDetails: true);
        var bom = await _bomRepository.GetAsync(wo.BomId, includeDetails: true);

        // Actual RM cost from SLE entries for this WO (outgoing = consumed)
        var sleRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockLedgerEntry, Guid>>();
        var sleQuery = await sleRepo.GetQueryableAsync();
        var consumedEntries = sleQuery
            .Where(s => s.VoucherType == "WorkOrder" && s.VoucherId == workOrderId && s.QuantityChange < 0)
            .ToList();
        var totalRmCost = consumedEntries.Sum(s => Math.Abs(s.QuantityChange * s.ValuationRate));

        // Process loss
        var processLossQty = wo.ProcessLossQty;
        var processLossValue = wo.ProducedQuantity > 0 && processLossQty > 0
            ? totalRmCost * (processLossQty / (wo.ProducedQuantity + processLossQty))
            : 0m;

        // Additional costs (operations from BOM)
        var additionalCosts = bom.OperatingCost * (wo.ProducedQuantity / (bom.Quantity > 0 ? bom.Quantity : 1m));

        var totalProductionCost = totalRmCost + additionalCosts;
        var fgUnitCost = wo.ProducedQuantity > 0 ? totalProductionCost / wo.ProducedQuantity : 0m;
        var bomStandardCost = bom.TotalCost / (bom.Quantity > 0 ? bom.Quantity : 1m);
        var costVariance = fgUnitCost - bomStandardCost;
        var costVariancePercent = bomStandardCost > 0 ? costVariance / bomStandardCost * 100 : 0m;

        // Resolve item name
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        var item = await itemRepo.FindAsync(wo.ItemId);

        return new ProductionCostBreakdownDto
        {
            WorkOrderId = wo.Id,
            WorkOrderNumber = wo.WorkOrderNumber,
            ItemId = wo.ItemId,
            ItemName = item?.ItemName,
            ProducedQty = wo.ProducedQuantity,
            TotalRmCost = Math.Round(totalRmCost, 4),
            ProcessLossQty = processLossQty,
            ProcessLossValue = Math.Round(processLossValue, 4),
            AdditionalCosts = Math.Round(additionalCosts, 4),
            TotalProductionCost = Math.Round(totalProductionCost, 4),
            FgUnitCost = Math.Round(fgUnitCost, 4),
            BomStandardCost = Math.Round(bomStandardCost, 4),
            CostVariance = Math.Round(costVariance, 4),
            CostVariancePercent = Math.Round(costVariancePercent, 2),
        };
    }

    /// <summary>
    /// Returns Job Cards linked to a Work Order for operations progress display.
    /// Per ERPNext: WO detail shows per-operation Job Card status with completed qty and time.
    /// </summary>
    public async Task<PagedResultDto<WorkOrderJobCardDto>> GetWorkOrderJobCardsAsync(Guid workOrderId)
    {
        var jobCardRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<JobCard, Guid>>();
        var query = (await jobCardRepo.GetQueryableAsync())
            .Where(j => j.WorkOrderId == workOrderId)
            .OrderBy(j => j.SequenceId);

        var totalCount = query.Count();
        var items = query.Take(50).ToList();

        var result = items.Select(jc => new WorkOrderJobCardDto
        {
            Id = jc.Id,
            SequenceId = jc.SequenceId,
            OperationId = jc.OperationId,
            Status = (int)jc.Status,
            ForQuantity = jc.ForQuantity,
            CompletedQty = jc.CompletedQty,
            TotalTimeInMins = jc.TotalTimeInMins,
            PlannedTimeInMins = jc.PlannedTimeInMins,
        }).ToList();

        return new PagedResultDto<WorkOrderJobCardDto>(totalCount, result);
    }

    /// <summary>
    /// Creates a Disassemble Stock Entry that reverses a prior Manufacture Stock Entry.
    /// Breaks finished goods back into raw material components.
    /// Per ERPNext stock_entry.py: disassembly reverses production — FG goes out, RM comes back in.
    /// Per DO-NOT: "Use source_stock_entry from a different Work Order for Disassembly (cross-WO guard)"
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Edit)]
    public async Task<DisassemblyResultDto> CreateDisassemblyStockEntryAsync(CreateDisassemblyDto input)
    {
        var wo = await _workOrderRepository.GetAsync(input.WorkOrderId, includeDetails: true);

        // WO must be Completed or InProcess (has produced qty to disassemble)
        if (wo.ProducedQuantity <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "WorkOrder")
                .WithData("reason", "No production to disassemble");

        // Per DO-NOT: "Allow Disassemble qty to exceed source manufacture qty minus already-disassembled"
        var availableForDisassembly = wo.ProducedQuantity - wo.DisassembledQuantity;
        if (input.Quantity > availableForDisassembly)
            throw new BusinessException(MyERPDomainErrorCodes.WorkOrderOverproduction)
                .WithData("maxAllowed", availableForDisassembly)
                .WithData("attempted", input.Quantity);

        if (input.Quantity <= 0)
            throw new BusinessException(MyERPDomainErrorCodes.AmountMustBePositive)
                .WithData("field", "quantity");

        // Create Disassemble Stock Entry
        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.StockEntry, Guid>>();
        var numberGen = LazyServiceProvider.LazyGetRequiredService<IDocumentNumberGenerator>();
        var entryNumber = await numberGen.GenerateAsync("SE", wo.CompanyId);

        var entry = new Inventory.Entities.StockEntry(
            GuidGenerator.Create(), wo.CompanyId, Inventory.StockEntryType.Disassemble, MalaysiaTime.Now, wo.TenantId);
        entry.EntryNumber = entryNumber;
        entry.WorkOrderId = wo.Id;
        entry.SourceStockEntryId = input.SourceStockEntryId;
        entry.FgCompletedQty = input.Quantity;

        // Per stock-entry-full.md "3-Tier Source Priority": resolve RM items from the actual
        // posted Manufacture Stock Entry(ies) for this WO where possible, not the WO's planned
        // RequiredItems — a completed WO's actual consumption can differ from plan (process loss,
        // partial production, substitutions), so reversing against RequiredItems silently returns
        // the WRONG quantities whenever it does. RecordProductionAsync and
        // CreateManufactureStockEntryAsync both now always create a real Manufacture Stock Entry
        // (fixed earlier this session/71st session), so this data exists for any WO produced from
        // here on.
        var seManager = LazyServiceProvider.LazyGetRequiredService<Inventory.DomainServices.StockEntryManager>();

        Inventory.Entities.StockEntry? sourceEntry = null;
        List<Inventory.Entities.StockEntry>? aggregateSourceEntries = null;
        var seWithDetails = await seRepo.WithDetailsAsync(s => s.Items);

        if (input.SourceStockEntryId.HasValue)
        {
            // Tier 1: exact reversal of one explicitly-chosen Manufacture Stock Entry.
            sourceEntry = seWithDetails.FirstOrDefault(s => s.Id == input.SourceStockEntryId.Value)
                ?? await seRepo.GetAsync(input.SourceStockEntryId.Value, includeDetails: true);

            // ERPNext validate_source_stock_entry (+ the disassembly tamper checks): the source must
            // be a live Manufacture entry of this very Work Order, otherwise the reversal would mint
            // raw materials from an unrelated, draft or cancelled document.
            if (sourceEntry.WorkOrderId != wo.Id)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Source Stock Entry {sourceEntry.EntryNumber} does not belong to Work Order {wo.WorkOrderNumber}. Please use a manufacture entry from the same Work Order.");
            if (sourceEntry.EntryType != Inventory.StockEntryType.Manufacture
                || sourceEntry.Status == Core.DocumentStatus.Draft
                || sourceEntry.Status == Core.DocumentStatus.Cancelled)
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Source Stock Entry {sourceEntry.EntryNumber} must be a submitted Manufacture entry.");
        }
        else
        {
            var manufactureEntries = seWithDetails
                .Where(se => se.WorkOrderId == wo.Id
                    && se.EntryType == Inventory.StockEntryType.Manufacture
                    && se.Status != Core.DocumentStatus.Draft
                    && se.Status != Core.DocumentStatus.Cancelled)
                .ToList()
                .OrderBy(se => se.CreationTime)
                .ThenBy(se => (se.EntryNumber ?? string.Empty).ToLowerInvariant(), StringComparer.Ordinal)
                .ThenBy(se => se.EntryNumber ?? string.Empty, StringComparer.Ordinal)
                .ToList();

            if (manufactureEntries.Count == 1)
                sourceEntry = manufactureEntries[0]; // Auto-select: only one candidate, deterministic.
            else if (manufactureEntries.Count > 1)
                aggregateSourceEntries = manufactureEntries; // Tier 2: WO-aggregated average.
            // else: Tier 3 fallback below — no posted Manufacture SE exists for this WO at all.
        }

        // Per ERPNext commits b9121c2188 & 54fcf4abd5: build available batch pool by subtracting
        // batches already reversed by earlier non-draft, non-cancelled Disassemble Stock Entries.
        var sourceEntriesForBatchPool = sourceEntry != null
            ? new List<Inventory.Entities.StockEntry> { sourceEntry }
            : (aggregateSourceEntries ?? new List<Inventory.Entities.StockEntry>());

        var priorDisassembleEntries = seWithDetails
            .Where(se => se.WorkOrderId == wo.Id
                && se.EntryType == Inventory.StockEntryType.Disassemble
                && se.Status != Core.DocumentStatus.Draft
                && se.Status != Core.DocumentStatus.Cancelled
                && (sourceEntry == null || !se.SourceStockEntryId.HasValue || se.SourceStockEntryId == sourceEntry.Id))
            .ToList()
            .OrderBy(se => se.CreationTime)
            .ThenBy(se => (se.EntryNumber ?? string.Empty).ToLowerInvariant(), StringComparer.Ordinal)
            .ToList();

        var batchPool = Inventory.DomainServices.StockEntryManager.BuildAvailableDisassemblyBatchPool(
            sourceEntriesForBatchPool, priorDisassembleEntries);

        decimal sourceFgQty;
        List<(Guid ItemId, decimal Qty, decimal? Rate, Guid WarehouseId, Guid? SourceDetailId)> rmSourceItems;

        if (sourceEntry != null)
        {
            sourceFgQty = Inventory.DomainServices.StockEntryManager.GetSourceManufactureFinishedGoodQty(
                sourceEntry.FgCompletedQty, sourceEntry.ProcessLossQty);
            rmSourceItems = sourceEntry.Items
                .Where(i => i.SourceWarehouseId.HasValue && !i.TargetWarehouseId.HasValue)
                .GroupBy(i => (i.ItemId, WarehouseId: i.SourceWarehouseId!.Value))
                .Select(g =>
                {
                    var totalQty = g.Sum(x => x.Quantity);
                    var avgRate = totalQty > 0
                        ? (decimal?)(g.Sum(x => x.Quantity * (x.ValuationRate ?? 0m)) / totalQty)
                        : g.First().ValuationRate;
                    var detailId = g.Count() == 1 ? (Guid?)g.First().Id : null;
                    return (g.Key.ItemId, totalQty, avgRate, g.Key.WarehouseId, detailId);
                })
                .ToList();
        }
        else if (aggregateSourceEntries != null)
        {
            sourceFgQty = aggregateSourceEntries.Sum(se =>
                Inventory.DomainServices.StockEntryManager.GetSourceManufactureFinishedGoodQty(
                    se.FgCompletedQty, se.ProcessLossQty));
            // Representative line ordered by entry precedence (CreationTime, EntryNumber casefolded), then item index (ERPNext PR #59131)
            var orderedLines = aggregateSourceEntries
                .SelectMany(se => se.Items.Where(i => i.SourceWarehouseId.HasValue && !i.TargetWarehouseId.HasValue)
                    .Select((item, idx) => new { Entry = se, Item = item, Idx = idx }))
                .OrderBy(x => x.Entry.CreationTime)
                .ThenBy(x => (x.Entry.EntryNumber ?? string.Empty).ToLowerInvariant(), StringComparer.Ordinal)
                .ThenBy(x => x.Entry.EntryNumber ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(x => x.Idx)
                .ToList();

            rmSourceItems = orderedLines
                .GroupBy(x => x.Item.ItemId)
                .Select(g =>
                {
                    var totalQty = g.Sum(x => x.Item.Quantity);
                    // Qty-weighted average rate across all contributing entries.
                    var avgRate = totalQty > 0 ? g.Sum(x => x.Item.Quantity * (x.Item.ValuationRate ?? 0m)) / totalQty : 0m;
                    var representativeWarehouse = g.First().Item.SourceWarehouseId!.Value;
                    return (g.Key, totalQty, (decimal?)avgRate, representativeWarehouse, (Guid?)null);
                })
                .ToList();
        }
        else
        {
            // Tier 3: no posted Manufacture Stock Entry exists for this WO at all (e.g. it was
            // produced before Stock-Entry-backed production existed) — fall back to the WO's
            // planned RequiredItems, valued at current balance rather than a stored rate.
            sourceFgQty = wo.Quantity;
            rmSourceItems = wo.RequiredItems
                .Where(i => (i.SourceWarehouseId ?? wo.SourceWarehouseId).HasValue)
                .Select(i => (i.ItemId, i.RequiredQuantity, (decimal?)null, (i.SourceWarehouseId ?? wo.SourceWarehouseId)!.Value, (Guid?)null))
                .ToList();
        }

        var scaleFactor = sourceFgQty > 0 ? input.Quantity / sourceFgQty : 0m;

        // FG item goes OUT (source warehouse = FG warehouse) — finished goods consumed.
        // No valuationRate needed here: StockPostingService prices outgoing lines off the
        // item's own current balance, same as every other stock-out.
        var fgWarehouse = wo.FgWarehouseId ?? wo.SourceWarehouseId;
        if (fgWarehouse.HasValue)
        {
            var fgBatches = Inventory.DomainServices.StockEntryManager.CollectDisassemblyBatches(
                batchPool, wo.ItemId, fgWarehouse.Value, isFinishedItem: true, input.Quantity);
            if (fgBatches.Count > 0)
            {
                var allocatedFg = 0m;
                foreach (var (batchId, batchQty) in fgBatches)
                {
                    entry.AddItem(wo.ItemId, batchQty, sourceWarehouseId: fgWarehouse.Value, targetWarehouseId: null,
                        isFinishedItem: true, batchId: batchId);
                    allocatedFg += batchQty;
                }
                var remainderFg = Math.Round(input.Quantity - allocatedFg, 4);
                if (remainderFg > 0m)
                {
                    entry.AddItem(wo.ItemId, remainderFg, sourceWarehouseId: fgWarehouse.Value, targetWarehouseId: null,
                        isFinishedItem: true);
                }
            }
            else
            {
                entry.AddItem(wo.ItemId, input.Quantity, sourceWarehouseId: fgWarehouse.Value, targetWarehouseId: null,
                    isFinishedItem: true);
            }
        }

        // RM items come back IN, proportional to scale factor. Tier 1/2 rows carry a real rate
        // from the source entry(ies); Tier 3 falls back to current balance (no stored rate to use).
        foreach (var rm in rmSourceItems)
        {
            var returnQty = Math.Round(rm.Qty * scaleFactor, 4);
            if (returnQty <= 0) continue;

            var rate = rm.Rate ?? (await _valuationService.GetCurrentBalanceAsync(rm.ItemId, rm.WarehouseId)).ValuationRate;
            var rmBatches = Inventory.DomainServices.StockEntryManager.CollectDisassemblyBatches(
                batchPool, rm.ItemId, rm.WarehouseId, isFinishedItem: false, returnQty);

            if (rmBatches.Count > 0)
            {
                var allocatedRm = 0m;
                foreach (var (batchId, batchQty) in rmBatches)
                {
                    var added = entry.AddItem(rm.ItemId, batchQty, sourceWarehouseId: null, targetWarehouseId: rm.WarehouseId,
                        valuationRate: rate, batchId: batchId);
                    added.SourceStockEntryDetailId = rm.SourceDetailId;
                    allocatedRm += batchQty;
                }
                var remainderRm = Math.Round(returnQty - allocatedRm, 4);
                if (remainderRm > 0m)
                {
                    var unbatched = entry.AddItem(rm.ItemId, remainderRm, sourceWarehouseId: null, targetWarehouseId: rm.WarehouseId,
                        valuationRate: rate);
                    unbatched.SourceStockEntryDetailId = rm.SourceDetailId;
                }
            }
            else
            {
                var added = entry.AddItem(rm.ItemId, returnQty, sourceWarehouseId: null, targetWarehouseId: rm.WarehouseId,
                    valuationRate: rate);
                added.SourceStockEntryDetailId = rm.SourceDetailId;
            }
        }

        // Validate against the real source row-by-row where a single source entry exists (Tiers 1
        // and auto-select); the aggregated (Tier 2) and fallback (Tier 3) cases have no single
        // source to cross-check against a specific row.
        seManager.ValidateDisassembleItems(entry, sourceEntry);
        if (sourceEntry != null)
        {
            seManager.ValidateDisassembleScaleFactor(entry.Items, sourceEntry.Items, input.Quantity, sourceFgQty);
        }

        // Submit + post: StockPostingService creates the SLE/Bin movement (same mechanism
        // StockEntryAppService.PostAsync uses), DocumentPostingOrchestrator posts the GL Journal
        // Entry — this previously moved stock via raw _valuationService/_binService calls (RM
        // legs hardcoded at rate 0) and never posted GL at all, same gap RecordProductionAsync had.
        entry.Submit();
        entry.Post();
        var stockPostingService = LazyServiceProvider
            .LazyGetRequiredService<Inventory.DomainServices.StockPostingService>();
        await stockPostingService.PostStockEntryAsync(entry);
        await FlushPendingChangesAsync();
        var postingOrchestrator = LazyServiceProvider
            .LazyGetRequiredService<Accounting.DomainServices.DocumentPostingOrchestrator>();
        await postingOrchestrator.PostStockEntryAsync(entry);

        // Update WO disassembled quantity
        wo.RecordDisassembly(input.Quantity);
        await _workOrderRepository.UpdateAsync(wo);

        await seRepo.InsertAsync(entry, autoSave: true);

        return new DisassemblyResultDto
        {
            StockEntryId = entry.Id,
            EntryNumber = entryNumber,
            DisassembledQty = input.Quantity,
            ItemCount = entry.Items.Count,
            RemainingDisassemblable = wo.ProducedQuantity - wo.DisassembledQuantity
        };
    }

    public async Task<ProductionScheduleDto> GetProductionScheduleAsync(Guid companyId)
    {
        var queryable = await _workOrderRepository.GetQueryableAsync();
        var orders = queryable
            .Where(wo => wo.CompanyId == companyId && wo.Status >= WorkOrderStatus.Submitted && wo.Status <= WorkOrderStatus.Stopped)
            // Per ERPNext PR #71052 / #71053: keep undated/unscheduled work orders first on PostgreSQL too
            .OrderBy(wo => wo.PlannedStartDate.HasValue)
            .ThenBy(wo => wo.PlannedStartDate)
            .Take(100)
            .ToList();

        var itemIds = orders.Select(wo => wo.ItemId).Distinct().ToList();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        var itemQueryable = await itemRepo.GetQueryableAsync();
        var itemNames = itemQueryable.Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.ItemName }).ToList()
            .ToDictionary(x => x.Id, x => x.ItemName);

        var today = MalaysiaTime.Today;
        var items = orders.Select(wo =>
        {
            var isOverdue = wo.PlannedEndDate.HasValue && wo.PlannedEndDate.Value.Date < today && wo.Status < WorkOrderStatus.Completed;
            var daysOverdue = isOverdue ? (int)(today - wo.PlannedEndDate!.Value.Date).TotalDays : 0;

            return new ProductionScheduleItemDto
            {
                WorkOrderId = wo.Id,
                WorkOrderNumber = wo.WorkOrderNumber ?? wo.Id.ToShortCode(),
                ItemName = itemNames.GetValueOrDefault(wo.ItemId, wo.ItemId.ToShortCode()),
                Quantity = wo.Quantity,
                ProducedQuantity = wo.ProducedQuantity,
                PercentComplete = wo.Quantity > 0 ? Math.Min(100, wo.ProducedQuantity / wo.Quantity * 100) : 0,
                Status = (int)wo.Status,
                StatusLabel = GetWoStatusLabel((int)wo.Status),
                PlannedStartDate = wo.PlannedStartDate,
                PlannedEndDate = wo.PlannedEndDate,
                ActualStartDate = wo.ActualStartDate,
                ActualEndDate = wo.ActualEndDate,
                IsOverdue = isOverdue,
                DaysOverdue = daysOverdue,
                StatusColor = GetWoStatusColor((int)wo.Status)
            };
        }).ToList();

        return new ProductionScheduleDto
        {
            Items = items,
            TotalOrders = items.Count,
            NotStarted = items.Count(i => i.Status == (int)WorkOrderStatus.Submitted
                || i.Status == (int)WorkOrderStatus.NotStarted
                || i.Status == (int)WorkOrderStatus.StockReserved
                || i.Status == (int)WorkOrderStatus.StockPartiallyReserved),
            InProcess = items.Count(i => i.Status == (int)WorkOrderStatus.InProcess),
            Completed = items.Count(i => i.Status == (int)WorkOrderStatus.Completed),
            Overdue = items.Count(i => i.IsOverdue),
            OverallCompletionRate = items.Count > 0 ? items.Average(i => i.PercentComplete) : 0
        };
    }

    public async Task<MaterialShortageAcrossOrdersDto> GetMaterialShortageAcrossOrdersAsync(Guid companyId)
    {
        var queryable = await _workOrderRepository.GetQueryableAsync();
        var activeOrders = queryable
            .Where(wo => wo.CompanyId == companyId && wo.Status >= WorkOrderStatus.Submitted && wo.Status <= WorkOrderStatus.InProcess)
            .ToList();

        if (!activeOrders.Any())
            return new MaterialShortageAcrossOrdersDto();

        var allRequiredItems = activeOrders
            .SelectMany(wo => wo.RequiredItems.Select(ri => new
            {
                ri.ItemId,
                PendingQty = Math.Max(0, ri.RequiredQuantity - ri.TransferredQuantity),
                WoNumber = wo.WorkOrderNumber ?? wo.Id.ToShortCode()
            }))
            .Where(x => x.PendingQty > 0)
            .ToList();

        if (!allRequiredItems.Any())
            return new MaterialShortageAcrossOrdersDto();

        var itemIds = allRequiredItems.Select(x => x.ItemId).Distinct().ToList();

        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        var binRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Bin, Guid>>();

        var itemQ = await itemRepo.GetQueryableAsync();
        var itemLookup = itemQ.Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.ItemCode, i.ItemName, i.StandardBuyingPrice })
            .ToList().ToDictionary(x => x.Id);

        var binQ = await binRepo.GetQueryableAsync();
        var stockByItem = binQ.Where(b => itemIds.Contains(b.ItemId))
            .GroupBy(b => b.ItemId)
            .Select(g => new { ItemId = g.Key, Available = g.Sum(b => b.ActualQty) })
            .ToList().ToDictionary(x => x.ItemId, x => x.Available);

        var grouped = allRequiredItems
            .GroupBy(x => x.ItemId)
            .Select(g =>
            {
                var totalRequired = g.Sum(x => x.PendingQty);
                var available = stockByItem.GetValueOrDefault(g.Key, 0);
                var shortage = Math.Max(0, totalRequired - available);
                var item = itemLookup.GetValueOrDefault(g.Key);
                return new MaterialShortageItemDto
                {
                    ItemId = g.Key,
                    ItemCode = item?.ItemCode ?? "—",
                    ItemName = item?.ItemName ?? "—",
                    TotalRequired = totalRequired,
                    TotalAvailable = available,
                    ShortageQty = shortage,
                    AffectedWorkOrders = g.Select(x => x.WoNumber).Distinct().Count(),
                    MostUrgentWO = g.First().WoNumber
                };
            })
            .Where(x => x.ShortageQty > 0)
            .OrderByDescending(x => x.ShortageQty)
            .ToList();

        return new MaterialShortageAcrossOrdersDto
        {
            Items = grouped,
            TotalItemsShort = grouped.Count,
            TotalAffectedOrders = grouped.Sum(x => x.AffectedWorkOrders),
            TotalShortageValue = grouped.Sum(x =>
                x.ShortageQty * (itemLookup.GetValueOrDefault(x.ItemId)?.StandardBuyingPrice ?? 0))
        };
    }

    /// <summary>
    /// Open Work Orders report: returns submitted work orders where production is incomplete
    /// and no submitted stock entry has been linked.
    /// Per ERPNext PR #60657 / commit ff9e9f88af:
    /// - Excludes inactive orders: Closed, Stopped, Completed, Cancelled, Draft.
    /// - Condition: produced_qty < qty
    /// - Condition: NOT EXISTS (submitted stock entry linked to work order)
    /// </summary>
    public async Task<List<OpenWorkOrderItemDto>> GetOpenWorkOrdersReportAsync(Guid companyId)
    {
        var woQuery = await _workOrderRepository.GetQueryableAsync();
        var candidateOrders = woQuery
            .Where(wo => wo.CompanyId == companyId
                && wo.Status != WorkOrderStatus.Draft
                && wo.Status != WorkOrderStatus.Closed
                && wo.Status != WorkOrderStatus.Stopped
                && wo.Status != WorkOrderStatus.Completed
                && wo.Status != WorkOrderStatus.Cancelled
                && wo.ProducedQuantity < wo.Quantity)
            .OrderBy(wo => wo.CreationTime)
            .ToList();

        if (candidateOrders.Count == 0) return new List<OpenWorkOrderItemDto>();

        var candidateIds = candidateOrders.Select(wo => wo.Id).ToList();

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var seQuery = await seRepo.GetQueryableAsync();
        var wosWithSubmittedStockEntries = seQuery
            .Where(se => se.WorkOrderId.HasValue
                && candidateIds.Contains(se.WorkOrderId.Value)
                && (se.Status == Core.DocumentStatus.Submitted || se.Status == Core.DocumentStatus.Posted))
            .Select(se => se.WorkOrderId!.Value)
            .Distinct()
            .ToHashSet();

        var openOrders = candidateOrders
            .Where(wo => !wosWithSubmittedStockEntries.Contains(wo.Id))
            .ToList();

        if (openOrders.Count == 0) return new List<OpenWorkOrderItemDto>();

        var itemIds = openOrders.Select(wo => wo.ItemId).Distinct().ToList();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        var itemQueryable = await itemRepo.GetQueryableAsync();
        var itemLookup = itemQueryable.Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.ItemCode, i.ItemName })
            .ToList()
            .ToDictionary(x => x.Id);

        return openOrders.Select(wo =>
        {
            var item = itemLookup.GetValueOrDefault(wo.ItemId);
            return new OpenWorkOrderItemDto
            {
                WorkOrderId = wo.Id,
                WorkOrderNumber = wo.WorkOrderNumber ?? wo.Id.ToShortCode(),
                CreationTime = wo.CreationTime,
                ItemId = wo.ItemId,
                ItemCode = item?.ItemCode ?? "—",
                ItemName = item?.ItemName ?? "—",
                Quantity = wo.Quantity,
                ProducedQuantity = wo.ProducedQuantity,
                Status = (int)wo.Status,
                StatusLabel = GetWoStatusLabel((int)wo.Status),
                PlannedStartDate = wo.PlannedStartDate,
                PlannedEndDate = wo.PlannedEndDate
            };
        }).ToList();
    }

    /// <summary>
    /// Work Orders in Progress report: returns submitted work orders where production is incomplete
    /// and at least one submitted stock entry has been created.
    /// Per ERPNext PR #60657 / commit ff9e9f88af:
    /// - Excludes inactive orders: Stopped, Closed, Completed, Cancelled, Draft.
    /// - Condition: produced_qty < qty
    /// - Condition: EXISTS (submitted stock entry linked to work order)
    /// </summary>
    public async Task<List<WorkOrderInProgressItemDto>> GetWorkOrdersInProgressReportAsync(Guid companyId)
    {
        var woQuery = await _workOrderRepository.GetQueryableAsync();
        var candidateOrders = woQuery
            .Where(wo => wo.CompanyId == companyId
                && wo.Status != WorkOrderStatus.Draft
                && wo.Status != WorkOrderStatus.Closed
                && wo.Status != WorkOrderStatus.Stopped
                && wo.Status != WorkOrderStatus.Completed
                && wo.Status != WorkOrderStatus.Cancelled
                && (wo.ProducedQuantity + wo.ProcessLossQty) < wo.Quantity)
            .OrderBy(wo => wo.CreationTime)
            .ToList();

        if (candidateOrders.Count == 0) return new List<WorkOrderInProgressItemDto>();

        var candidateIds = candidateOrders.Select(wo => wo.Id).ToList();

        var seRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<StockEntry, Guid>>();
        var seQuery = await seRepo.GetQueryableAsync();
        var seCounts = seQuery
            .Where(se => se.WorkOrderId.HasValue
                && candidateIds.Contains(se.WorkOrderId.Value)
                && (se.Status == Core.DocumentStatus.Submitted || se.Status == Core.DocumentStatus.Posted))
            .GroupBy(se => se.WorkOrderId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());

        var inProgressOrders = candidateOrders
            .Where(wo => seCounts.ContainsKey(wo.Id))
            .ToList();

        if (inProgressOrders.Count == 0) return new List<WorkOrderInProgressItemDto>();

        var itemIds = inProgressOrders.Select(wo => wo.ItemId).Distinct().ToList();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        var itemQueryable = await itemRepo.GetQueryableAsync();
        var itemLookup = itemQueryable.Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.ItemCode, i.ItemName })
            .ToList()
            .ToDictionary(x => x.Id);

        return inProgressOrders.Select(wo =>
        {
            var item = itemLookup.GetValueOrDefault(wo.ItemId);
            return new WorkOrderInProgressItemDto
            {
                WorkOrderId = wo.Id,
                WorkOrderNumber = wo.WorkOrderNumber ?? wo.Id.ToShortCode(),
                CreationTime = wo.CreationTime,
                ItemId = wo.ItemId,
                ItemCode = item?.ItemCode ?? "—",
                ItemName = item?.ItemName ?? "—",
                Quantity = wo.Quantity,
                ProducedQuantity = wo.ProducedQuantity,
                ProcessLossQty = wo.ProcessLossQty,
                Status = (int)wo.Status,
                StatusLabel = GetWoStatusLabel((int)wo.Status),
                PlannedStartDate = wo.PlannedStartDate,
                PlannedEndDate = wo.PlannedEndDate,
                StockEntryCount = seCounts.GetValueOrDefault(wo.Id, 0)
            };
        }).ToList();
    }

    /// <summary>
    /// Completed Work Orders report: returns submitted work orders with Completed status.
    /// Maps to ERPNext manufacturing/report/completed_work_orders.
    /// </summary>
    public async Task<List<CompletedWorkOrderItemDto>> GetCompletedWorkOrdersReportAsync(Guid companyId)
    {
        var woQuery = await _workOrderRepository.GetQueryableAsync();
        var completedOrders = woQuery
            .Where(wo => wo.CompanyId == companyId && wo.Status == WorkOrderStatus.Completed)
            .OrderByDescending(wo => wo.ActualEndDate ?? wo.CreationTime)
            .ToList();

        if (completedOrders.Count == 0) return new List<CompletedWorkOrderItemDto>();

        var itemIds = completedOrders.Select(wo => wo.ItemId).Distinct().ToList();
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<MyERP.Inventory.Entities.Item, Guid>>();
        var itemQueryable = await itemRepo.GetQueryableAsync();
        var itemLookup = itemQueryable.Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.ItemCode, i.ItemName })
            .ToList()
            .ToDictionary(x => x.Id);

        return completedOrders.Select(wo =>
        {
            var item = itemLookup.GetValueOrDefault(wo.ItemId);
            return new CompletedWorkOrderItemDto
            {
                WorkOrderId = wo.Id,
                WorkOrderNumber = wo.WorkOrderNumber ?? wo.Id.ToShortCode(),
                CreationTime = wo.CreationTime,
                ItemId = wo.ItemId,
                ItemCode = item?.ItemCode ?? "—",
                ItemName = item?.ItemName ?? "—",
                Quantity = wo.Quantity,
                ProducedQuantity = wo.ProducedQuantity,
                ProcessLossQty = wo.ProcessLossQty,
                Status = (int)wo.Status,
                StatusLabel = GetWoStatusLabel((int)wo.Status),
                PlannedStartDate = wo.PlannedStartDate,
                PlannedEndDate = wo.PlannedEndDate,
                ActualStartDate = wo.ActualStartDate,
                ActualEndDate = wo.ActualEndDate,
            };
        }).ToList();
    }

    private static string GetWoStatusLabel(int status) => status switch
    {
        0 => "Draft", 1 => "Submitted", 2 => "Not Started",
        3 => "In Process", 4 => "Completed", 5 => "Stopped",
        6 => "Cancelled", 7 => "Closed", 8 => "Stock Reserved",
        9 => "Stock Partially Reserved", _ => "Unknown"
    };

    private static string GetWoStatusColor(int status) => status switch
    {
        0 => "secondary", 1 => "info", 2 => "warning",
        3 => "primary", 4 => "success", 5 => "danger",
        6 => "dark", 7 => "secondary", 8 => "primary",
        9 => "warning", _ => "secondary"
    };

    /// <summary>
    /// Recalculates planned and total operating cost on Work Order from BOM operations or FG-based rate.
    /// Resets operating costs when a draft Work Order changes to a BOM without operations (PR #64987 / commit 00a1268b74).
    /// </summary>
    private static void RecalculateWorkOrderOperatingCost(WorkOrder wo, BillOfMaterials bom)
    {
        decimal plannedOperatingCost = 0m;
        if (bom.WithOperations || (bom.Operations != null && bom.Operations.Any()))
        {
            var bomQty = bom.Quantity > 0 ? bom.Quantity : 1m;
            foreach (var op in bom.Operations ?? Enumerable.Empty<BomOperation>())
            {
                var opTimeInMins = op.FixedTime > 0 ? op.FixedTime : (op.TimeInMins * (wo.Quantity / bomQty));
                var hourRate = op.OperatingCost > 0 && op.TimeInMins > 0 ? (op.OperatingCost / (op.TimeInMins / 60m)) : 0m;
                if (hourRate == 0m && op.OperatingCost > 0)
                {
                    plannedOperatingCost += Math.Round(op.OperatingCost * (wo.Quantity / bomQty), 4);
                }
                else
                {
                    plannedOperatingCost += Math.Round(hourRate * (opTimeInMins / 60m), 4);
                }
            }
        }
        else if (bom.FgBasedOperatingCost && !bom.IsPhantomBom)
        {
            plannedOperatingCost = Math.Round(wo.Quantity * bom.OperatingCostPerBomQuantity, 4);
        }

        wo.CalculateOperatingCost(plannedOperatingCost);
    }

    /// <summary>
    /// Validates that fixed asset items are not used in BOMs.
    /// Per ERPNext PR #49064 / commit 760c373eb2.
    /// </summary>
    private async Task ValidateNoFixedAssetBomItemsAsync(IEnumerable<Guid> itemIds)
    {
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        var distinctItemIds = itemIds.Distinct().ToList();
        var itemQuery = await itemRepo.GetQueryableAsync();
        var fixedAssetItems = itemQuery
            .Where(i => distinctItemIds.Contains(i.Id) && i.ItemType == ItemType.FixedAsset)
            .Select(i => i.ItemName)
            .ToList();

        if (fixedAssetItems.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Fixed Asset item(s) '{string.Join(", ", fixedAssetItems)}' cannot be used in BOMs.");
        }
    }

    /// <summary>
    /// Validates that disabled (inactive) items are not used in BOMs.
    /// Covers finished good item, raw materials, secondary items, and operation finished goods.
    /// Per ERPNext PR #58997 / commit e6f431a8d6.
    /// </summary>
    private async Task ValidateNoDisabledBomItemsAsync(IEnumerable<Guid> itemIds)
    {
        var itemRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Inventory.Entities.Item, Guid>>();
        var distinctItemIds = itemIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinctItemIds.Count == 0) return;

        var itemQuery = await itemRepo.GetQueryableAsync();
        var disabledItems = itemQuery
            .Where(i => distinctItemIds.Contains(i.Id) && !i.IsActive)
            .Select(i => i.ItemName)
            .ToList();

        if (disabledItems.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Disabled Item '{string.Join(", ", disabledItems)}' cannot be used in BOMs.");
        }
    }

    /// <summary>
    /// BOM never wired CompanyRestrictionValidationService at all despite referencing the FG
    /// item, every raw-material item, and up to three warehouses — a cross-company reference here
    /// propagates silently into every downstream Work Order/Job Card built from the BOM.
    /// </summary>
    private async Task ValidateBomCompanyAsync(Guid companyId, Guid fgItemId, IEnumerable<Guid> rmItemIds,
        Guid? sourceWarehouseId, Guid? targetWarehouseId, Guid? scrapWarehouseId)
    {
        var itemIds = rmItemIds.Append(fgItemId).Distinct().ToArray();
        var warehouseIds = new[] { sourceWarehouseId, targetWarehouseId, scrapWarehouseId }
            .Where(w => w.HasValue).Select(w => w!.Value).Distinct().ToArray();

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "BOM", companyId, itemIds: itemIds,
            warehouseIds: warehouseIds.Length > 0 ? warehouseIds : null);

        await ValidateNonGroupWarehousesAsync(companyId, warehouseIds);
    }

    /// <summary>
    /// Validates that all items (FG + BOM raw materials) and all warehouses
    /// (source, WIP, FG, scrap, and BOM raw item source warehouses) belong to
    /// or are allowed for the Work Order's company.
    /// </summary>
    private async Task ValidateWorkOrderCompanyAsync(
        Guid companyId,
        Guid fgItemId,
        IEnumerable<Guid> rmItemIds,
        Guid? sourceWarehouseId,
        Guid? wipWarehouseId,
        Guid? fgWarehouseId,
        Guid? scrapWarehouseId,
        IEnumerable<Guid?> rmWarehouseIds)
    {
        var itemIds = rmItemIds.Append(fgItemId).Distinct().ToArray();
        var warehouseIds = new[] { sourceWarehouseId, wipWarehouseId, fgWarehouseId, scrapWarehouseId }
            .Concat(rmWarehouseIds)
            .Where(w => w.HasValue)
            .Select(w => w!.Value)
            .Distinct()
            .ToArray();

        var companyRestriction = LazyServiceProvider.LazyGetRequiredService<MyERP.Core.DomainServices.CompanyRestrictionValidationService>();
        await companyRestriction.ValidateTransactionCompanyAsync(
            "WorkOrder", companyId, itemIds: itemIds,
            warehouseIds: warehouseIds.Length > 0 ? warehouseIds : null);

        await ValidateNonGroupWarehousesAsync(companyId, warehouseIds);
    }

    private async Task ValidateNonGroupWarehousesAsync(Guid companyId, IReadOnlyCollection<Guid> warehouseIds)
    {
        if (warehouseIds.Count == 0) return;

        var whRepo = LazyServiceProvider.LazyGetService<IRepository<Warehouse, Guid>>();
        if (whRepo == null) return;

        foreach (var warehouseId in warehouseIds)
        {
            var warehouse = await whRepo.FindAsync(warehouseId)
                ?? (await whRepo.GetQueryableAsync()).FirstOrDefault(w => w.Id == warehouseId);
            if (warehouse == null) continue;

            if (companyId != Guid.Empty && warehouse.CompanyId != Guid.Empty && warehouse.CompanyId != companyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                    .WithData("warehouseCompany", warehouse.CompanyId)
                    .WithData("manufacturingCompany", companyId);
            }

            // Per ERPNext PR #70547: group warehouses cannot be used on stock/manufacturing transactions
            if (warehouse.IsGroup)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Group warehouse '{warehouse.Name}' cannot be used in stock transactions.");
            }
        }
    }

    /// <summary>
    /// Validates linked Sales Order exists, belongs to company, is not cancelled, and contains production item.
    /// Returns resolved delivery date fallback for planned end date.
    /// </summary>
    private async Task<DateTime?> ValidateSalesOrderReferenceAsync(
        Guid companyId,
        Guid itemId,
        Guid salesOrderId,
        Guid? salesOrderItemId,
        DateTime? currentPlannedEndDate)
    {
        var soRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<Sales.Entities.SalesOrder, Guid>>();
        var so = await soRepo.FindAsync(salesOrderId);
        if (so == null)
        {
            throw new BusinessException(MyERPDomainErrorCodes.EntityNotFound)
                .WithData("entity", "SalesOrder")
                .WithData("id", salesOrderId);
        }

        if (so.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("salesOrderCompany", so.CompanyId)
                .WithData("workOrderCompany", companyId);
        }

        if (so.Status == Core.DocumentStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "SalesOrder")
                .WithData("status", "Cancelled");
        }

        var bundleDecompositionService = LazyServiceProvider.LazyGetRequiredService<ProductBundleDecompositionService>();

        if (salesOrderItemId.HasValue)
        {
            var soItem = so.Items.FirstOrDefault(i => i.Id == salesOrderItemId.Value);
            if (soItem == null)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Sales Order Item {salesOrderItemId.Value} does not exist on Sales Order {salesOrderId}.");
            }

            if (soItem.IsClosed)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Sales Order Item {soItem.Description} on Sales Order {so.OrderNumber} is closed and cannot be manufactured.");
            }

            var itemMatches = soItem.ItemId == itemId;
            if (!itemMatches && await bundleDecompositionService.IsBundleItemAsync(soItem.ItemId))
            {
                var components = await bundleDecompositionService.DecomposeAsync(soItem.ItemId, soItem.Quantity, soItem.UnitPrice, soItem.WarehouseId);
                itemMatches = components.Any(c => c.ComponentItemId == itemId);
            }

            if (!itemMatches)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Item {itemId} does not match Sales Order Item {soItem.ItemId}.");
            }

            if (!currentPlannedEndDate.HasValue && soItem.DeliveryDate.HasValue)
            {
                return soItem.DeliveryDate.Value;
            }
        }
        else
        {
            var itemMatches = so.Items.Any(i => i.ItemId == itemId);
            if (!itemMatches)
            {
                foreach (var item in so.Items)
                {
                    if (await bundleDecompositionService.IsBundleItemAsync(item.ItemId))
                    {
                        var components = await bundleDecompositionService.DecomposeAsync(item.ItemId, item.Quantity, item.UnitPrice, item.WarehouseId);
                        if (components.Any(c => c.ComponentItemId == itemId))
                        {
                            itemMatches = true;
                            break;
                        }
                    }
                }
            }

            if (!itemMatches)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Production Item {itemId} does not exist on Sales Order {salesOrderId}.");
            }
        }

        if (!currentPlannedEndDate.HasValue)
        {
            var matchingSoItem = so.Items.FirstOrDefault(i => i.ItemId == itemId);
            if (matchingSoItem?.DeliveryDate.HasValue == true)
            {
                return matchingSoItem.DeliveryDate.Value;
            }

            foreach (var item in so.Items)
            {
                if (await bundleDecompositionService.IsBundleItemAsync(item.ItemId))
                {
                    var components = await bundleDecompositionService.DecomposeAsync(item.ItemId, item.Quantity, item.UnitPrice, item.WarehouseId);
                    if (components.Any(c => c.ComponentItemId == itemId) && item.DeliveryDate.HasValue)
                    {
                        return item.DeliveryDate.Value;
                    }
                }
            }

            if (so.DeliveryDate.HasValue)
            {
                return so.DeliveryDate.Value;
            }
        }

        return currentPlannedEndDate;
    }
}

