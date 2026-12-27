using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Manufacturing;

/// <summary>
/// Material Requirements Planning (MRP) Report App Service.
/// Implements time-bucketed planning across MPS, Sales Orders, BOM explosions, and scheduled receipts.
/// Maps to ERPNext manufacturing/report/material_requirements_planning_report.
/// </summary>
[Authorize(MyERPPermissions.Manufacturing.Default)]
public class MaterialRequirementsPlanningAppService : ApplicationService, IMaterialRequirementsPlanningAppService
{
    private readonly IRepository<Item, Guid> _itemRepository;
    private readonly IRepository<BillOfMaterials, Guid> _bomRepository;
    private readonly IRepository<MasterProductionSchedule, Guid> _mpsRepository;
    private readonly IRepository<SalesOrder, Guid> _salesOrderRepository;
    private readonly IRepository<WorkOrder, Guid> _workOrderRepository;
    private readonly IRepository<PurchaseOrder, Guid> _purchaseOrderRepository;
    private readonly IRepository<Bin, Guid> _binRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly MasterProductionScheduleService _leadTimeService;

    public MaterialRequirementsPlanningAppService(
        IRepository<Item, Guid> itemRepository,
        IRepository<BillOfMaterials, Guid> bomRepository,
        IRepository<MasterProductionSchedule, Guid> mpsRepository,
        IRepository<SalesOrder, Guid> salesOrderRepository,
        IRepository<WorkOrder, Guid> workOrderRepository,
        IRepository<PurchaseOrder, Guid> purchaseOrderRepository,
        IRepository<Bin, Guid> binRepository,
        IDocumentNumberGenerator numberGenerator,
        MasterProductionScheduleService leadTimeService)
    {
        _itemRepository = itemRepository;
        _bomRepository = bomRepository;
        _mpsRepository = mpsRepository;
        _salesOrderRepository = salesOrderRepository;
        _workOrderRepository = workOrderRepository;
        _purchaseOrderRepository = purchaseOrderRepository;
        _binRepository = binRepository;
        _numberGenerator = numberGenerator;
        _leadTimeService = leadTimeService;
    }

    /// <summary>
    /// Generates time buckets according to bucket size and date range.
    /// Per ERPNext PR #59143 (commit 5d5eeb5e02):
    /// Uses 'while (from_date <= to_date)' so that a to_date landing on a bucket boundary
    /// is included in the period columns.
    /// </summary>
    public static List<MrpPeriodBucketDto> GenerateBuckets(DateTime fromDate, DateTime toDate, MrpBucketSize bucketSize)
    {
        var from = fromDate.Date;
        if (bucketSize == MrpBucketSize.Weekly)
        {
            // First date of week (Monday)
            int diff = (7 + (from.DayOfWeek - DayOfWeek.Monday)) % 7;
            from = from.AddDays(-1 * diff).Date;
        }
        else if (bucketSize == MrpBucketSize.Monthly)
        {
            from = new DateTime(from.Year, from.Month, 1);
        }

        var buckets = new List<MrpPeriodBucketDto>();

        // PR #59143: include the mrp bucket that ends on to_date (from <= toDate)
        while (from <= toDate.Date)
        {
            var bucketFrom = from;
            DateTime nextDate;
            if (bucketSize == MrpBucketSize.Monthly)
                nextDate = from.AddMonths(1);
            else if (bucketSize == MrpBucketSize.Weekly)
                nextDate = from.AddDays(7);
            else
                nextDate = from.AddDays(1);

            var bucketTo = nextDate.AddDays(-1);
            var label = bucketSize switch
            {
                MrpBucketSize.Monthly => bucketFrom.ToString("MMM yyyy"),
                MrpBucketSize.Weekly => $"{bucketFrom:dd MMM} - {bucketTo:dd MMM}",
                _ => bucketFrom.ToString("dd-MMM-yyyy")
            };

            buckets.Add(new MrpPeriodBucketDto
            {
                FromDate = bucketFrom,
                ToDate = bucketTo,
                Label = label
            });

            from = nextDate;
        }

        return buckets;
    }

    public async Task<MaterialRequirementsPlanningReportDto> GetReportAsync(MaterialRequirementsPlanningFilterDto input)
    {
        var from = input.FromDate != default ? input.FromDate.Date : DateTime.UtcNow.Date;
        var to = input.ToDate != default ? input.ToDate.Date : from.AddMonths(3);

        if (to < from)
        {
            to = from;
        }

        var buckets = GenerateBuckets(from, to, input.BucketSize);
        if (buckets.Count == 0)
        {
            return new MaterialRequirementsPlanningReportDto();
        }

        var minDate = buckets.First().FromDate;
        var maxDate = buckets.Last().ToDate;

        // 1. Fetch relevant items
        var itemQuery = await _itemRepository.GetQueryableAsync();
        var allItems = itemQuery
            .Where(i => i.IsActive && i.MaintainStock)
            .WhereIf(input.ItemId.HasValue, i => i.Id == input.ItemId!.Value)
            .ToList();

        if (allItems.Count == 0)
        {
            return new MaterialRequirementsPlanningReportDto { Buckets = buckets };
        }

        var itemMap = allItems.ToDictionary(i => i.Id);
        var itemIds = itemMap.Keys.ToHashSet();

        HashSet<Guid>? targetWarehouseIds = null;
        if (input.WarehouseId.HasValue)
        {
            var whRepo = LazyServiceProvider?.LazyGetService<IRepository<Warehouse, Guid>>();
            if (whRepo != null)
            {
                var allWarehouses = (await whRepo.GetQueryableAsync()).ToList();
                targetWarehouseIds = HierarchyTreeHelper.ExpandDescendantIds(
                    input.WarehouseId.Value, allWarehouses, w => w.Id, w => w.ParentWarehouseId);
            }
            else
            {
                targetWarehouseIds = new HashSet<Guid> { input.WarehouseId.Value };
            }
        }

        // 2. Fetch current stock balances from Bin
        var binQuery = await _binRepository.GetQueryableAsync();
        var bins = binQuery
            .Where(b => itemIds.Contains(b.ItemId))
            .WhereIf(targetWarehouseIds != null, b => targetWarehouseIds!.Contains(b.WarehouseId))
            .ToList();
        var stockMap = bins
            .GroupBy(b => b.ItemId)
            .ToDictionary(g => g.Key, g => g.Sum(b => b.ActualQty));

        // 3. Active BOMs for explosion
        var bomQuery = await _bomRepository.GetQueryableAsync();
        var activeBoms = bomQuery
            .Where(b => b.CompanyId == input.CompanyId && b.IsActive)
            .ToList();
        var activeBomById = activeBoms.ToDictionary(b => b.Id);
        var itemBomMap = activeBoms
            .GroupBy(b => b.ItemId)
            .ToDictionary(g => g.Key, g => g.FirstOrDefault(b => b.IsDefault) ?? g.First());

        // 4. Gross Requirements: Demand
        var demandList = new List<(Guid ItemId, DateTime Date, decimal Qty, Guid? ExplicitBomId)>();
        var uomConversionService = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.UomConversionService>();

        // a. Master Production Schedule demand (ERPNext commit 038d82c65c: filter by child delivery_date and warehouse;
        //    commit 11ea4f022a: convert MPS quantities to stock UOM; commit 2e6a5cd8e6: track MPS items so their SOs aren't double-counted)
        var mpsQuery = await _mpsRepository.GetQueryableAsync();
        var mpsList = mpsQuery
            .Where(m => m.CompanyId == input.CompanyId
                     && (m.Status == DocumentStatus.Submitted || m.Status == DocumentStatus.Draft))
            .WhereIf(targetWarehouseIds != null, m => !m.ParentWarehouseId.HasValue || targetWarehouseIds!.Contains(m.ParentWarehouseId.Value))
            .ToList();

        var mpsPlannedItemIds = new HashSet<Guid>();
        foreach (var mps in mpsList)
        {
            foreach (var item in mps.Items
                .Where(i => itemIds.Contains(i.ItemId))
                .OrderBy(i => i.DeliveryDate))
            {
                if (targetWarehouseIds != null
                    && !(mps.ParentWarehouseId.HasValue && targetWarehouseIds.Contains(mps.ParentWarehouseId.Value))
                    && item.WarehouseId.HasValue
                    && !targetWarehouseIds.Contains(item.WarehouseId.Value))
                {
                    continue;
                }

                var reqDate = item.DeliveryDate.Date;
                if (reqDate >= minDate && reqDate <= maxDate && item.PlannedQty > 0)
                {
                    var factor = 1m;
                    if (uomConversionService != null
                        && itemMap.TryGetValue(item.ItemId, out var mpsItemEntity)
                        && !string.IsNullOrWhiteSpace(item.Uom)
                        && !string.Equals(item.Uom, mpsItemEntity.Uom, StringComparison.OrdinalIgnoreCase))
                    {
                        factor = await uomConversionService.GetConversionFactorAsync(
                            item.ItemId, item.Uom, mpsItemEntity.Uom, mpsItemEntity.VariantOfId);
                    }

                    mpsPlannedItemIds.Add(item.ItemId);
                    demandList.Add((item.ItemId, reqDate, item.PlannedQty * factor, item.BomId));
                }
            }
        }

        // b. Open Sales Orders (ERPNext commit 2e6a5cd8e6: count Sales Orders of an MPS item once;
        //    commit b7fa9539a2 / PR #64317: net delivered Product Bundle demand in MRP)
        var productBundleRepo = LazyServiceProvider?.LazyGetService<IRepository<ProductBundle, Guid>>();
        var bundleByParentItem = new Dictionary<Guid, ProductBundle>();
        if (productBundleRepo != null)
        {
            var pbQuery = await productBundleRepo.WithDetailsAsync(pb => pb.Items);
            bundleByParentItem = pbQuery
                .Where(pb => pb.IsActive && !pb.IsDisabled)
                .ToList()
                .GroupBy(pb => pb.ItemId)
                .ToDictionary(g => g.Key, g => g.First());
        }

        var soQuery = await _salesOrderRepository.GetQueryableAsync();
        var salesOrders = soQuery
            .Where(s => s.CompanyId == input.CompanyId
                     && s.Status != DocumentStatus.Draft
                     && s.Status != DocumentStatus.Cancelled
                     && s.Status != DocumentStatus.Completed
                     && s.Status != DocumentStatus.Closed)
            .ToList();

        foreach (var so in salesOrders)
        {
            foreach (var line in so.Items)
            {
                if (targetWarehouseIds != null
                    && line.WarehouseId.HasValue
                    && !targetWarehouseIds.Contains(line.WarehouseId.Value))
                {
                    continue;
                }

                var remaining = line.Quantity - line.DeliveredQty;
                if (remaining <= 0)
                    continue;

                var reqDate = (line.DeliveryDate ?? so.OrderDate).Date;
                if (reqDate < minDate || reqDate > maxDate)
                    continue;

                var convFactor = line.ConversionFactor > 0 ? line.ConversionFactor : 1m;
                var remainingStockQty = remaining * convFactor;

                // Product Bundle decomposition (ERPNext PR #64317 / commit b7fa9539a2):
                // Only undelivered bundle component quantities count toward MRP demand.
                if (bundleByParentItem.TryGetValue(line.ItemId, out var productBundle))
                {
                    foreach (var comp in productBundle.Items)
                    {
                        if (itemIds.Contains(comp.ComponentItemId) && !mpsPlannedItemIds.Contains(comp.ComponentItemId))
                        {
                            demandList.Add((comp.ComponentItemId, reqDate, comp.Qty * remainingStockQty, null));
                        }
                    }
                    continue;
                }

                // Sales Orders of MPS items are already in their MPS rows (ERPNext commit 2e6a5cd8e6)
                if (itemIds.Contains(line.ItemId) && !mpsPlannedItemIds.Contains(line.ItemId))
                {
                    demandList.Add((line.ItemId, reqDate, remainingStockQty, null));
                }
            }
        }

        // c. Explode BOM requirements for raw materials (using item's own BOM per ERPNext a2172d476a)
        var explodedDemand = new List<(Guid ItemId, DateTime Date, decimal Qty, Guid? ExplicitBomId)>();
        foreach (var d in demandList)
        {
            BillOfMaterials? bom = null;
            if (d.ExplicitBomId.HasValue
                && activeBomById.TryGetValue(d.ExplicitBomId.Value, out var explicitBom)
                && explicitBom.ItemId == d.ItemId)
            {
                bom = explicitBom;
            }
            else
            {
                itemBomMap.TryGetValue(d.ItemId, out bom);
            }

            if (bom != null)
            {
                var baseQty = bom.Quantity > 0 ? bom.Quantity : 1m;
                var scale = d.Qty / baseQty;
                foreach (var bomItem in bom.Items)
                {
                    if (itemIds.Contains(bomItem.ItemId))
                    {
                        explodedDemand.Add((bomItem.ItemId, d.Date, bomItem.StockQty * scale, null));
                    }
                }
            }
        }
        demandList.AddRange(explodedDemand);

        // 5. Scheduled Receipts: Supply
        // a. Open Work Orders
        var woQuery = await _workOrderRepository.GetQueryableAsync();
        var workOrders = woQuery
            .Where(w => w.CompanyId == input.CompanyId
                     && w.Status != WorkOrderStatus.Completed
                     && w.Status != WorkOrderStatus.Cancelled
                     && w.Status != WorkOrderStatus.Draft)
            .ToList();

        var receiptList = new List<(Guid ItemId, DateTime Date, decimal Qty)>();

        foreach (var wo in workOrders.Where(w => itemIds.Contains(w.ItemId)))
        {
            var openQty = wo.Quantity - wo.ProducedQuantity - wo.ProcessLossQty;
            if (openQty > 0)
            {
                var receiptDate = (wo.PlannedEndDate ?? wo.PlannedStartDate ?? DateTime.UtcNow).Date;
                if (receiptDate >= minDate && receiptDate <= maxDate)
                {
                    receiptList.Add((wo.ItemId, receiptDate, openQty));
                }
            }
        }

        // b. Open Purchase Orders (PurchaseOrder.Submit transitions to ToDeliverAndBill/ToDeliver/ToBill/ToPay)
        var poQuery = await _purchaseOrderRepository.GetQueryableAsync();
        var purchaseOrders = poQuery
            .Where(p => p.CompanyId == input.CompanyId
                     && (p.Status == DocumentStatus.Submitted
                         || p.Status == DocumentStatus.ToDeliverAndBill
                         || p.Status == DocumentStatus.ToDeliver
                         || p.Status == DocumentStatus.ToBill
                         || p.Status == DocumentStatus.ToPay))
            .ToList();

        foreach (var po in purchaseOrders)
        {
            foreach (var line in po.Items.Where(i => itemIds.Contains(i.ItemId)))
            {
                var openQty = line.Quantity - line.ReceivedQty;
                if (openQty > 0)
                {
                    var receiptDate = (line.ExpectedDeliveryDate ?? po.OrderDate).Date;
                    if (receiptDate >= minDate && receiptDate <= maxDate)
                    {
                        receiptList.Add((line.ItemId, receiptDate, openQty));
                    }
                }
            }
        }

        // 6. Build MRP Rows per Item
        var rows = new List<MrpItemRowDto>();

        foreach (var item in allItems)
        {
            var currentStock = stockMap.GetValueOrDefault(item.Id, 0m);
            var isRm = !itemBomMap.ContainsKey(item.Id);
            var safetyStock = input.IncludeSafetyStock ? item.SafetyStock : 0m;

            var itemRow = new MrpItemRowDto
            {
                ItemId = item.Id,
                ItemCode = item.ItemCode,
                ItemName = item.ItemName,
                Uom = item.Uom,
                IsRawMaterial = isRm,
                SafetyStock = safetyStock,
                CurrentStock = currentStock,
                Buckets = new()
            };

            var runningBalance = currentStock;

            foreach (var bucket in buckets)
            {
                var grossReq = demandList
                    .Where(d => d.ItemId == item.Id && d.Date >= bucket.FromDate && d.Date <= bucket.ToDate)
                    .Sum(d => d.Qty);

                var scheduledRec = receiptList
                    .Where(r => r.ItemId == item.Id && r.Date >= bucket.FromDate && r.Date <= bucket.ToDate)
                    .Sum(r => r.Qty);

                var projectedBalance = runningBalance + scheduledRec - grossReq;
                var plannedOrders = 0m;

                if (projectedBalance < safetyStock)
                {
                    var shortage = safetyStock - projectedBalance;
                    plannedOrders = Math.Max(0m, shortage);
                    projectedBalance += plannedOrders;
                }

                runningBalance = projectedBalance;

                itemRow.Buckets.Add(new MrpItemBucketDataDto
                {
                    BucketFromDate = bucket.FromDate,
                    GrossRequirements = Math.Round(grossReq, 4),
                    ScheduledReceipts = Math.Round(scheduledRec, 4),
                    ProjectedAvailableBalance = Math.Round(projectedBalance, 4),
                    PlannedOrders = Math.Round(plannedOrders, 4)
                });
            }

            // Include if item has stock, demand, supply, or planned orders
            var hasActivity = currentStock > 0
                || itemRow.Buckets.Any(b => b.GrossRequirements > 0 || b.ScheduledReceipts > 0 || b.PlannedOrders > 0);

            if (hasActivity || input.ItemId.HasValue)
            {
                rows.Add(itemRow);
            }
        }

        // 7. Build Planned Order Requirements (PR #58510 & PR #59007)
        var requirements = new List<MrpPlannedOrderRequirementDto>();
        var supplierRepo = LazyServiceProvider?.LazyGetService<IRepository<Supplier, Guid>>();
        var suppliers = supplierRepo != null
            ? (await supplierRepo.GetQueryableAsync())
                .Where(s => s.CompanyId == input.CompanyId && s.IsActive)
                .ToList()
            : new List<Supplier>();
        var supplierMap = suppliers.ToDictionary(s => s.Id);

        var itemLeadTimeRepo = LazyServiceProvider?.LazyGetService<IRepository<ItemLeadTime, Guid>>();
        var itemLeadTimes = itemLeadTimeRepo != null
            ? (await itemLeadTimeRepo.WithDetailsAsync(lt => lt.Suppliers)).ToList()
            : new List<ItemLeadTime>();
        var itemLeadTimeMap = itemLeadTimes.ToDictionary(lt => lt.ItemId);

        var itemDefaultRepo = LazyServiceProvider?.LazyGetService<IRepository<ItemDefault, Guid>>();
        var itemDefaults = itemDefaultRepo != null
            ? (await itemDefaultRepo.GetQueryableAsync())
                .Where(d => d.CompanyId == input.CompanyId && itemIds.Contains(d.ItemId))
                .ToList()
            : new List<ItemDefault>();
        var itemDefaultMap = itemDefaults
            .Where(d => d.DefaultSupplierId.HasValue)
            .ToDictionary(d => d.ItemId, d => d.DefaultSupplierId!.Value);

        var itemGroupRepo = LazyServiceProvider?.LazyGetService<IRepository<ItemGroup, Guid>>();
        var itemGroups = (itemGroupRepo != null ? await itemGroupRepo.GetListAsync() : null) ?? new List<ItemGroup>();
        var itemGroupMap = itemGroups.ToDictionary(g => g.Id);

        foreach (var itemRow in rows)
        {
            var item = itemMap[itemRow.ItemId];
            var hasBom = itemBomMap.TryGetValue(item.Id, out var bom);

            Guid? defaultSupplierId = null;
            string? defaultSupplierName = null;
            itemLeadTimeMap.TryGetValue(item.Id, out var itemLeadTime);

            // Prefer explicit default supplier in ItemLeadTime, then company ItemDefault, then ItemGroup, then first supplier lead time row
            if (itemLeadTime != null)
            {
                var explicitDefaultSup = itemLeadTime.Suppliers.FirstOrDefault(s => s.IsDefault);
                if (explicitDefaultSup != null)
                {
                    defaultSupplierId = explicitDefaultSup.SupplierId;
                }
            }

            if (!defaultSupplierId.HasValue && itemDefaultMap.TryGetValue(item.Id, out var idSupId))
            {
                defaultSupplierId = idSupId;
            }

            if (!defaultSupplierId.HasValue && item.ItemGroupId.HasValue)
            {
                var curGroupId = (Guid?)item.ItemGroupId.Value;
                int maxDepth = 10;
                while (curGroupId.HasValue && maxDepth-- > 0)
                {
                    if (itemGroupMap.TryGetValue(curGroupId.Value, out var grp))
                    {
                        if (grp.DefaultSupplierId.HasValue)
                        {
                            defaultSupplierId = grp.DefaultSupplierId.Value;
                            break;
                        }
                        curGroupId = grp.ParentId;
                    }
                    else break;
                }
            }

            if (!defaultSupplierId.HasValue && itemLeadTime != null)
            {
                var firstSup = itemLeadTime.Suppliers.FirstOrDefault();
                if (firstSup != null)
                {
                    defaultSupplierId = firstSup.SupplierId;
                }
            }

            if (defaultSupplierId.HasValue)
            {
                defaultSupplierName = supplierMap.GetValueOrDefault(defaultSupplierId.Value)?.Name;
            }

            foreach (var b in itemRow.Buckets)
            {
                if (b.PlannedOrders > 0)
                {
                    // Per ERPNext commits e03a0ac44b & 1cae8b6982: resolve purchase lead time for the row's ordering supplier
                    var leadTimeDays = await _leadTimeService.GetCumulativeLeadTimeDaysAsync(
                        item.Id, bom?.Id, b.PlannedOrders, hasBom ? null : defaultSupplierId);
                    var deliveryDate = b.BucketFromDate;
                    var releaseDate = deliveryDate.AddDays(-leadTimeDays);

                    requirements.Add(new MrpPlannedOrderRequirementDto
                    {
                        ItemId = item.Id,
                        ItemCode = item.ItemCode,
                        ItemName = item.ItemName,
                        Uom = item.Uom,
                        TypeOfMaterial = hasBom ? "Manufacture" : "Purchase",
                        BomId = bom?.Id,
                        BomNo = bom?.BomNumber,
                        RequiredQty = b.PlannedOrders,
                        PlannedQty = b.PlannedOrders,
                        ProjectedQty = b.ProjectedAvailableBalance,
                        SafetyStock = itemRow.SafetyStock,
                        LeadTimeDays = leadTimeDays,
                        DeliveryDate = deliveryDate,
                        ReleaseDate = releaseDate,
                        DefaultSupplierId = defaultSupplierId,
                        DefaultSupplierName = defaultSupplierName,
                        WarehouseId = input.WarehouseId
                    });
                }
            }
        }

        return new MaterialRequirementsPlanningReportDto
        {
            Buckets = buckets,
            Rows = rows.OrderBy(r => r.IsRawMaterial).ThenBy(r => r.ItemCode).ToList(),
            Requirements = requirements.OrderBy(r => r.ReleaseDate).ThenBy(r => r.ItemCode).ToList()
        };
    }

    /// <summary>
    /// Creates draft Purchase Orders and Work Orders directly from MRP planned order rows (PR #58510 & PR #58511).
    /// Grouped by supplier/release date for purchasing, and guarded with mandatory BOM check for manufacturing.
    /// </summary>
    [Authorize(MyERPPermissions.Manufacturing.Create)]
    public async Task<MrpOrdersCreatedDto> CreateOrdersAsync(CreateOrdersFromMrpInput input)
    {
        if (input.SelectedRows == null || input.SelectedRows.Count == 0)
        {
            return new MrpOrdersCreatedDto { Message = "No rows selected." };
        }

        var purchaseRows = input.SelectedRows
            .Where(r => string.Equals(r.TypeOfMaterial, "Purchase", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var manufactureRows = input.SelectedRows
            .Where(r => string.Equals(r.TypeOfMaterial, "Manufacture", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var bomQuery = await _bomRepository.WithDetailsAsync(b => b.Items);
        var activeBoms = bomQuery
            .Where(b => b.CompanyId == input.CompanyId && b.IsActive)
            .ToList();

        var mfgItemIds = manufactureRows.Select(r => r.ItemId).Distinct().ToList();
        var mfgItems = mfgItemIds.Count > 0
            ? await _itemRepository.GetListAsync(i => mfgItemIds.Contains(i.Id))
            : new List<Item>();
        var mfgItemMap = mfgItems.ToDictionary(i => i.Id);

        // PR #58510 & #58511 & commit a2172d476a: ensure each manufactured item uses its own BOM (or its template's BOM for variants)
        var missingBoms = new List<string>();
        foreach (var row in manufactureRows)
        {
            mfgItemMap.TryGetValue(row.ItemId, out var rowItem);
            var templateId = rowItem?.VariantOfId;

            var matchedBom = row.BomId.HasValue && row.BomId.Value != Guid.Empty
                ? activeBoms.FirstOrDefault(b => b.Id == row.BomId.Value &&
                    (b.ItemId == row.ItemId || (templateId.HasValue && b.ItemId == templateId.Value)))
                : null;

            if (matchedBom == null)
            {
                var defaultBom = activeBoms.FirstOrDefault(b => b.ItemId == row.ItemId && b.IsDefault)
                    ?? activeBoms.FirstOrDefault(b => b.ItemId == row.ItemId)
                    ?? (templateId.HasValue
                        ? (activeBoms.FirstOrDefault(b => b.ItemId == templateId.Value && b.IsDefault)
                            ?? activeBoms.FirstOrDefault(b => b.ItemId == templateId.Value))
                        : null);
                if (defaultBom != null)
                {
                    row.BomId = defaultBom.Id;
                }
                else
                {
                    missingBoms.Add(row.ItemCode);
                }
            }
        }

        if (missingBoms.Count > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Default BOM for {string.Join(", ", missingBoms.Distinct())} not found");
        }

        var uomRepo = LazyServiceProvider?.LazyGetService<IRepository<Uom, Guid>>();
        var uomMustBeWholeMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (uomRepo != null)
        {
            var uoms = await uomRepo.GetListAsync();
            if (uoms != null)
            {
                foreach (var u in uoms)
                {
                    uomMustBeWholeMap[u.Name] = u.MustBeWholeNumber;
                }
            }
        }

        var companyRepo = LazyServiceProvider?.LazyGetService<IRepository<MyERP.Core.Entities.Company, Guid>>();
        var company = companyRepo != null ? await companyRepo.FindAsync(input.CompanyId) : null;

        var activeBomById = activeBoms.ToDictionary(b => b.Id);
        var defaultBomByItemId = activeBoms
            .GroupBy(b => b.ItemId)
            .ToDictionary(g => g.Key, g => g.FirstOrDefault(b => b.IsDefault) ?? g.First());

        // ERPNext PR #70788 (commit e72f5a98d1): parent Work Orders whose sub-assembly is ordered alongside
        // them must use single-level BOM (use_multi_level_bom = 0) so the sub-assembly's own WO plans its materials.
        var parentsOfSubAssemblies = manufactureRows
            .Where(r => !string.IsNullOrWhiteSpace(r.ParentRowId))
            .Select(r => r.ParentRowId!)
            .ToHashSet(StringComparer.Ordinal);

        var createdWorkOrderIds = new List<Guid>();
        foreach (var row in manufactureRows)
        {
            mfgItemMap.TryGetValue(row.ItemId, out var fgItemEntity);
            fgItemEntity ??= await _itemRepository.FindAsync(row.ItemId);
            var fgStockUom = fgItemEntity?.Uom ?? row.Uom ?? "Nos";
            var fgMustBeWhole = uomMustBeWholeMap.GetValueOrDefault(fgStockUom, false);
            // Per ERPNext commit 3c4b17dbc9: round work order qty to precision (4 decimals) before rounding up to whole units
            var woQty = fgMustBeWhole ? Math.Ceiling(Math.Round(row.Quantity, 4)) : Math.Round(row.Quantity, 4);

            var woNumber = await _numberGenerator.GenerateAsync("WO", input.CompanyId);
            var plannedStart = row.ReleaseDate ?? row.DeliveryDate;
            var plannedEnd = row.DeliveryDate;
            if (plannedStart > plannedEnd) plannedStart = plannedEnd;

            var bom = activeBoms.FirstOrDefault(b => b.Id == row.BomId!.Value);
            var useMultiLevelBom = ShouldUseMultiLevelBomForMrpWorkOrder(row.RowId, parentsOfSubAssemblies);
            var wo = new WorkOrder(
                GuidGenerator.Create(),
                input.CompanyId,
                woNumber,
                row.ItemId,
                row.BomId!.Value,
                woQty,
                CurrentTenant.Id)
            {
                WipWarehouseId = company?.DefaultWipWarehouseId,
                FgWarehouseId = row.WarehouseId ?? input.WarehouseId ?? bom?.TargetWarehouseId ?? company?.DefaultFgWarehouseId,
                ScrapWarehouseId = bom?.ScrapWarehouseId ?? company?.DefaultScrapWarehouseId,
                Notes = input.MpsId.HasValue ? $"Created from MRP / MPS {input.MpsId.Value}" : "Created from MRP Report"
            };
            wo.SetPlannedDates(plannedStart, plannedEnd);

            if (bom != null)
            {
                var expandedItems = ExpandBomRequiredItems(
                    bom,
                    woQty,
                    useMultiLevelBom,
                    activeBomById,
                    defaultBomByItemId);

                foreach (var bi in expandedItems)
                {
                    var rawWarehouse = bi.SourceWarehouseId ?? row.WarehouseId ?? input.WarehouseId;
                    var itemEntity = await _itemRepository.FindAsync(bi.ItemId);
                    var itemName = itemEntity?.ItemName ?? bi.ItemName ?? "Item";
                    var woItem = new WorkOrderItem(
                        GuidGenerator.Create(),
                        wo.Id,
                        bi.ItemId,
                        itemName,
                        Math.Round(bi.RequiredQty, 4))
                    {
                        SourceWarehouseId = rawWarehouse
                    };
                    wo.RequiredItems.Add(woItem);
                }
            }

            await _workOrderRepository.InsertAsync(wo);
            createdWorkOrderIds.Add(wo.Id);
        }

        var createdPurchaseOrderIds = new List<Guid>();
        if (purchaseRows.Count > 0)
        {
            var itemIds = purchaseRows.Select(r => r.ItemId).Distinct().ToList();
            var items = (await _itemRepository.GetQueryableAsync())
                .Where(i => itemIds.Contains(i.Id))
                .ToList();
            var itemMap = items.ToDictionary(i => i.Id);

            // PR #59349: Resolve supplier per item with ItemGroup fallback; throw if missing
            var itemDefaultsService = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.ItemDefaultsResolutionService>();
            var missingSuppliers = new List<string>();
            foreach (var row in purchaseRows)
            {
                if (!row.DefaultSupplierId.HasValue || row.DefaultSupplierId.Value == Guid.Empty)
                {
                    var resolvedSupplier = itemDefaultsService != null
                        ? await itemDefaultsService.ResolveDefaultSupplierAsync(row.ItemId, input.CompanyId)
                        : null;
                    if (resolvedSupplier.HasValue && resolvedSupplier.Value != Guid.Empty)
                    {
                        row.DefaultSupplierId = resolvedSupplier.Value;
                    }
                    else
                    {
                        missingSuppliers.Add(row.ItemCode);
                    }
                }
            }

            if (missingSuppliers.Count > 0)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Default Supplier for {string.Join(", ", missingSuppliers.Distinct())} not found");
            }

            var groupedPurchases = purchaseRows.GroupBy(r =>
            {
                var releaseDate = (r.ReleaseDate ?? r.DeliveryDate).Date;
                return (SupplierId: r.DefaultSupplierId!.Value, ReleaseDate: releaseDate);
            });

            var uomConversionService = LazyServiceProvider?.LazyGetService<MyERP.Inventory.DomainServices.UomConversionService>();

            foreach (var grp in groupedPurchases)
            {

                var poNumber = await _numberGenerator.GenerateAsync("PurchaseOrder", input.CompanyId);
                var po = new PurchaseOrder(
                    GuidGenerator.Create(),
                    input.CompanyId,
                    grp.Key.SupplierId,
                    poNumber,
                    grp.Key.ReleaseDate)
                {
                    ExpectedDeliveryDate = grp.Max(r => r.DeliveryDate)
                };

                foreach (var row in grp)
                {
                    var itemEntity = itemMap.GetValueOrDefault(row.ItemId);
                    var stockUom = itemEntity?.Uom ?? "Nos";
                    // Per ERPNext commit 11ea4f022a: prefer Item.PurchaseUom, falling back to row.Uom or stockUom
                    var uom = !string.IsNullOrWhiteSpace(itemEntity?.PurchaseUom)
                        ? itemEntity.PurchaseUom!
                        : (!string.IsNullOrWhiteSpace(row.Uom) ? row.Uom! : stockUom);

                    var conversionFactor = 1m;
                    if (uomConversionService != null && !string.Equals(uom, stockUom, StringComparison.OrdinalIgnoreCase))
                    {
                        conversionFactor = await uomConversionService.GetConversionFactorAsync(
                            row.ItemId, uom, stockUom, itemEntity?.VariantOfId);
                    }

                    var mustBeWhole = uomMustBeWholeMap.GetValueOrDefault(uom, false);
                    var poQty = MyERP.Inventory.DomainServices.UomConversionService.CalculateWholePackPurchaseOrderQty(
                        row.Quantity,
                        itemEntity?.MinOrderQty ?? 0m,
                        conversionFactor,
                        mustBeWhole);

                    var warehouse = row.WarehouseId ?? input.WarehouseId;
                    var poItem = po.AddItem(
                        row.ItemId,
                        row.ItemName ?? itemEntity?.ItemName ?? row.ItemCode,
                        poQty,
                        itemEntity?.StandardBuyingPrice ?? 0m,
                        0m,
                        uom,
                        warehouse);
                    poItem.StockUom = stockUom;
                    poItem.ConversionFactor = conversionFactor > 0m ? conversionFactor : 1m;
                }

                await _purchaseOrderRepository.InsertAsync(po);
                createdPurchaseOrderIds.Add(po.Id);
            }
        }

        return new MrpOrdersCreatedDto
        {
            PurchaseOrderIds = createdPurchaseOrderIds,
            WorkOrderIds = createdWorkOrderIds,
            Message = $"Created {createdPurchaseOrderIds.Count} Purchase Order(s) and {createdWorkOrderIds.Count} Work Order(s)."
        };
    }

    /// <summary>
    /// Determines whether an MRP-created Work Order should explode sub-assembly BOMs (<c>use_multi_level_bom</c>)
    /// per ERPNext PR #70788 (commit e72f5a98d1): when a parent row's <paramref name="rowId"/> appears as the
    /// <c>ParentRowId</c> of an ordered sub-assembly row in the same batch, the parent Work Order must use single-level
    /// BOM (<c>false</c>) so the sub-assembly's own Work Order plans its raw materials.
    /// </summary>
    public static bool ShouldUseMultiLevelBomForMrpWorkOrder(
        string? rowId,
        IEnumerable<string?>? orderedParentRowIds)
    {
        if (string.IsNullOrWhiteSpace(rowId) || orderedParentRowIds == null)
        {
            return true;
        }

        return !orderedParentRowIds.Any(p => string.Equals(p, rowId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Expands BOM items for an MRP-created Work Order respecting <paramref name="useMultiLevelBom"/>
    /// per ERPNext PR #70788: single-level when <c>false</c>, recursive multi-level explosion (skipping
    /// <c>DoNotExplode</c> items and guarding against BOM cycles) when <c>true</c>.
    /// </summary>
    public static List<(Guid ItemId, string? ItemName, decimal RequiredQty, Guid? SourceWarehouseId)> ExpandBomRequiredItems(
        BillOfMaterials bom,
        decimal workOrderQty,
        bool useMultiLevelBom,
        IReadOnlyDictionary<Guid, BillOfMaterials> activeBomById,
        IReadOnlyDictionary<Guid, BillOfMaterials> defaultBomByItemId)
    {
        var results = new List<(Guid ItemId, string? ItemName, decimal RequiredQty, Guid? SourceWarehouseId)>();
        var visited = new HashSet<Guid> { bom.Id };

        void Collect(BillOfMaterials currentBom, decimal targetQty)
        {
            var multiplier = currentBom.Quantity > 0 ? targetQty / currentBom.Quantity : targetQty;
            foreach (var bi in currentBom.Items)
            {
                var lineQty = bi.StockQty * multiplier;
                if (useMultiLevelBom && !bi.DoNotExplode)
                {
                    BillOfMaterials? childBom = null;
                    if (bi.SubBomId.HasValue && activeBomById.TryGetValue(bi.SubBomId.Value, out var explicitChild))
                    {
                        childBom = explicitChild;
                    }
                    else if (defaultBomByItemId.TryGetValue(bi.ItemId, out var defaultChild))
                    {
                        childBom = defaultChild;
                    }

                    if (childBom != null && visited.Add(childBom.Id))
                    {
                        Collect(childBom, lineQty);
                        visited.Remove(childBom.Id);
                        continue;
                    }
                }

                results.Add((bi.ItemId, bi.ItemName, lineQty, bi.SourceWarehouseId));
            }
        }

        Collect(bom, workOrderQty);
        return results;
    }
}
