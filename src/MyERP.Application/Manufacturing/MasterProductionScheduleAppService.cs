using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Permissions;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Microsoft.AspNetCore.Authorization;
using Volo.Abp;
using Volo.Abp.Application.Dtos;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace MyERP.Manufacturing;

[Authorize(MyERPPermissions.MasterProductionSchedules.Default)]
public class MasterProductionScheduleAppService : ApplicationService, IMasterProductionScheduleAppService
{
    private readonly IRepository<MasterProductionSchedule, Guid> _repository;
    private readonly IRepository<SalesOrder, Guid> _salesOrderRepository;
    private readonly IRepository<MaterialRequest, Guid> _materialRequestRepository;
    private readonly IRepository<ProductionPlan, Guid> _productionPlanRepository;
    private readonly IRepository<BillOfMaterials, Guid> _bomRepository;
    private readonly IDocumentNumberGenerator _numberGenerator;
    private readonly MasterProductionScheduleService _leadTimeService;
    private readonly BomValidationService? _bomValidationService;

    public MasterProductionScheduleAppService(
        IRepository<MasterProductionSchedule, Guid> repository,
        IRepository<SalesOrder, Guid> salesOrderRepository,
        IRepository<MaterialRequest, Guid> materialRequestRepository,
        IRepository<ProductionPlan, Guid> productionPlanRepository,
        IRepository<BillOfMaterials, Guid> bomRepository,
        IDocumentNumberGenerator numberGenerator,
        MasterProductionScheduleService leadTimeService,
        BomValidationService? bomValidationService = null)
    {
        _repository = repository;
        _salesOrderRepository = salesOrderRepository;
        _materialRequestRepository = materialRequestRepository;
        _productionPlanRepository = productionPlanRepository;
        _bomRepository = bomRepository;
        _numberGenerator = numberGenerator;
        _leadTimeService = leadTimeService;
        _bomValidationService = bomValidationService;
    }

    private BomValidationService GetBomValidationService()
    {
        return _bomValidationService
            ?? LazyServiceProvider?.LazyGetService<BomValidationService>()
            ?? new BomValidationService(_bomRepository);
    }

    private static readonly DocumentStatus[] OpenSalesOrderStatuses =
        { DocumentStatus.ToDeliverAndBill, DocumentStatus.ToDeliver, DocumentStatus.ToBill };

    public async Task<MasterProductionScheduleDto> GetAsync(Guid id)
    {
        var schedule = await _repository.GetAsync(id, includeDetails: true);
        return ObjectMapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>(schedule);
    }

    public async Task<PagedResultDto<MasterProductionScheduleDto>> GetListAsync(MyERP.Shared.CompanyFilteredPagedRequestDto input)
    {
        if (input.FromDate.HasValue && input.ToDate.HasValue && input.FromDate.Value.Date > input.ToDate.Value.Date)
        {
            throw new BusinessException(MyERPDomainErrorCodes.DateRangeInvalid)
                .WithData("detail", "From Date cannot be greater than To Date.");
        }

        var query = await _repository.GetQueryableAsync();
        if (input.CompanyId.HasValue)
            query = query.Where(s => s.CompanyId == input.CompanyId.Value);
        if (!string.IsNullOrWhiteSpace(input.Filter))
        {
            var filter = input.Filter;
            query = query.Where(s => s.ScheduleNumber.Contains(filter));
        }
        if (!string.IsNullOrWhiteSpace(input.Status) && Enum.TryParse<DocumentStatus>(input.Status, true, out var status))
            query = query.Where(s => s.Status == status);
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            query = query.Where(s => s.PostingDate >= fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            query = query.Where(s => s.PostingDate < toDateExclusive);
        }

        var totalCount = query.Count();
        var items = query.OrderByDescending(s => s.CreationTime).Skip(input.SkipCount).Take(input.MaxResultCount).ToList();
        return new PagedResultDto<MasterProductionScheduleDto>(totalCount, items.Select(ObjectMapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>).ToList());
    }

    [Authorize(MyERPPermissions.MasterProductionSchedules.Create)]
    public async Task<MasterProductionScheduleDto> CreateAsync(CreateMasterProductionScheduleDto input)
    {
        await ValidateWarehouseCompanyAsync(input.CompanyId, input.ParentWarehouseId, allowGroup: true);
        SalesForecast? linkedForecast = null;
        IRepository<SalesForecast, Guid>? forecastRepo = null;
        if (input.SalesForecastId.HasValue)
        {
            forecastRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesForecast, Guid>>();
            linkedForecast = await forecastRepo.GetAsync(input.SalesForecastId.Value);
            if (linkedForecast.CompanyId != input.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "The Company of Sales Forecast does not match with the Company of Master Production Schedule.");
            }
            if (linkedForecast.Status != DocumentStatus.Submitted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);
            }
            if (linkedForecast.ForecastStatus != SalesForecastStatus.Planned)
            {
                throw new BusinessException(MyERPDomainErrorCodes.SalesForecastAlreadyUsedForMps);
            }

            var mpsQuery = await _repository.GetQueryableAsync();
            if (mpsQuery.Any(m => m.SalesForecastId == input.SalesForecastId.Value))
            {
                throw new BusinessException(MyERPDomainErrorCodes.SalesForecastAlreadyUsedForMps);
            }
        }

        var number = await _numberGenerator.GenerateAsync("MPS", input.CompanyId);
        var schedule = new MasterProductionSchedule(GuidGenerator.Create(), input.CompanyId, number, input.PostingDate, input.FromDate, CurrentTenant.Id)
        {
            ParentWarehouseId = input.ParentWarehouseId,
            SalesForecastId = input.SalesForecastId,
        };
        await _repository.InsertAsync(schedule);

        if (linkedForecast != null && forecastRepo != null)
        {
            linkedForecast.MarkMpsGenerated();
            await forecastRepo.UpdateAsync(linkedForecast);
        }

        await LogDocumentActivityAsync(schedule, "Created", string.Empty, schedule.Status.ToString(), $"Created Master Production Schedule {schedule.ScheduleNumber}");
        return ObjectMapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>(schedule);
    }

    [Authorize(MyERPPermissions.MasterProductionSchedules.Edit)]
    public async Task<MasterProductionScheduleDto> UpdateAsync(Guid id, UpdateMasterProductionScheduleDto input)
    {
        var schedule = await _repository.GetAsync(id, includeDetails: true);
        if (schedule.Status != DocumentStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "MasterProductionSchedule")
                .WithData("status", schedule.Status.ToString());
        }

        await ValidateWarehouseCompanyAsync(schedule.CompanyId, input.ParentWarehouseId, allowGroup: true);
        foreach (var rowWhId in input.Items.Where(i => i.WarehouseId.HasValue).Select(i => i.WarehouseId!.Value).Distinct())
        {
            await ValidateWarehouseCompanyAsync(schedule.CompanyId, rowWhId, allowGroup: false);
        }

        var oldForecastId = schedule.SalesForecastId;
        var forecastRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesForecast, Guid>>();
        SalesForecast? newForecast = null;

        if (input.SalesForecastId.HasValue && input.SalesForecastId != oldForecastId)
        {
            newForecast = await forecastRepo.GetAsync(input.SalesForecastId.Value);
            if (newForecast.CompanyId != schedule.CompanyId)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", "The Company of Sales Forecast does not match with the Company of Master Production Schedule.");
            }
            if (newForecast.Status != DocumentStatus.Submitted)
            {
                throw new BusinessException(MyERPDomainErrorCodes.DocumentMustBeSubmittedForConversion);
            }
            if (newForecast.ForecastStatus != SalesForecastStatus.Planned)
            {
                throw new BusinessException(MyERPDomainErrorCodes.SalesForecastAlreadyUsedForMps);
            }

            var mpsQuery = await _repository.GetQueryableAsync();
            if (mpsQuery.Any(m => m.SalesForecastId == input.SalesForecastId.Value && m.Id != schedule.Id))
            {
                throw new BusinessException(MyERPDomainErrorCodes.SalesForecastAlreadyUsedForMps);
            }
        }

        schedule.PostingDate = input.PostingDate;
        schedule.FromDate = input.FromDate;
        schedule.ParentWarehouseId = input.ParentWarehouseId;
        schedule.SalesForecastId = input.SalesForecastId;

        if (input.Items.Count > 0)
        {
            var bomValidationService = GetBomValidationService();
            var byId = schedule.Items.ToDictionary(i => i.Id);
            var updatedItems = schedule.Items.ToList();
            var validatedUomPairs = new HashSet<(Guid ItemId, string Uom)>();

            foreach (var itemInput in input.Items)
            {
                if (byId.TryGetValue(itemInput.Id, out var item))
                {
                    item.PlannedQty = itemInput.PlannedQty;
                    if (!string.IsNullOrWhiteSpace(itemInput.Uom))
                    {
                        item.Uom = itemInput.Uom;
                    }
                    if (itemInput.DeliveryDate != default)
                    {
                        item.DeliveryDate = itemInput.DeliveryDate;
                    }
                    if (itemInput.WarehouseId.HasValue)
                    {
                        item.WarehouseId = itemInput.WarehouseId;
                    }

                    if (!string.IsNullOrWhiteSpace(item.Uom) && validatedUomPairs.Add((item.ItemId, item.Uom)))
                    {
                        await ValidateMpsItemUomConversionAsync(item.ItemId, item.Uom);
                    }

                    if (itemInput.BomId.HasValue && itemInput.BomId.Value != Guid.Empty)
                    {
                        await bomValidationService.ValidateProductionBomAsync(item.ItemId, itemInput.BomId.Value, schedule.CompanyId);
                        item.BomId = itemInput.BomId.Value;
                    }
                    else
                    {
                        item.BomId = null;
                    }
                }
                else if (itemInput.ItemId != Guid.Empty)
                {
                    var uom = string.IsNullOrWhiteSpace(itemInput.Uom) ? "Unit" : itemInput.Uom;
                    if (validatedUomPairs.Add((itemInput.ItemId, uom)))
                    {
                        await ValidateMpsItemUomConversionAsync(itemInput.ItemId, uom);
                    }

                    if (itemInput.BomId.HasValue && itemInput.BomId.Value != Guid.Empty)
                    {
                        await bomValidationService.ValidateProductionBomAsync(itemInput.ItemId, itemInput.BomId.Value, schedule.CompanyId);
                    }

                    var newRow = new MasterProductionScheduleItem(
                        itemInput.Id != Guid.Empty ? itemInput.Id : GuidGenerator.Create(),
                        schedule.Id,
                        itemInput.ItemId,
                        string.IsNullOrWhiteSpace(itemInput.ItemName) ? "Item" : itemInput.ItemName,
                        itemInput.DeliveryDate != default ? itemInput.DeliveryDate : schedule.FromDate,
                        itemInput.PlannedQty,
                        itemInput.CumulativeLeadTimeDays)
                    {
                        Uom = uom,
                        BomId = itemInput.BomId.HasValue && itemInput.BomId.Value != Guid.Empty ? itemInput.BomId.Value : null,
                        WarehouseId = itemInput.WarehouseId ?? schedule.ParentWarehouseId
                    };
                    updatedItems.Add(newRow);
                }
            }

            if (updatedItems.Count != schedule.Items.Count)
            {
                schedule.SetItems(updatedItems.OrderBy(i => i.DeliveryDate));
            }
            else
            {
                schedule.ExtendToDate(schedule.ToDate);
            }
        }

        await _repository.UpdateAsync(schedule);

        if (newForecast != null)
        {
            newForecast.MarkMpsGenerated();
            await forecastRepo.UpdateAsync(newForecast);
        }

        if (oldForecastId.HasValue && oldForecastId != input.SalesForecastId)
        {
            var mpsQuery = await _repository.GetQueryableAsync();
            var anyRemaining = mpsQuery.Any(m => m.SalesForecastId == oldForecastId.Value && m.Id != schedule.Id);
            if (!anyRemaining)
            {
                var oldForecast = await forecastRepo.FindAsync(oldForecastId.Value);
                if (oldForecast != null)
                {
                    oldForecast.ResetMpsStatus();
                    await forecastRepo.UpdateAsync(oldForecast);
                }
            }
        }

        return ObjectMapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>(schedule);
    }

    [Authorize(MyERPPermissions.MasterProductionSchedules.Delete)]
    public async Task DeleteAsync(Guid id)
    {
        var schedule = await _repository.FindAsync(id);
        if (schedule == null) return;
        if (schedule.Status != DocumentStatus.Draft)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", "MasterProductionSchedule")
                .WithData("status", schedule.Status.ToString());
        }

        var forecastId = schedule.SalesForecastId;
        await _repository.DeleteAsync(id);

        if (forecastId.HasValue)
        {
            var mpsQuery = await _repository.GetQueryableAsync();
            var anyRemaining = mpsQuery.Any(m => m.SalesForecastId == forecastId.Value && m.Id != id);
            if (!anyRemaining)
            {
                var forecastRepo = LazyServiceProvider.LazyGetRequiredService<IRepository<SalesForecast, Guid>>();
                var forecast = await forecastRepo.FindAsync(forecastId.Value);
                if (forecast != null)
                {
                    forecast.ResetMpsStatus();
                    await forecastRepo.UpdateAsync(forecast);
                }
            }
        }
    }

    [Authorize(MyERPPermissions.MasterProductionSchedules.Edit)]
    public async Task<MasterProductionScheduleDto> FetchSalesOrdersAsync(Guid id, FetchSalesOrdersDto input)
    {
        var schedule = await _repository.GetAsync(id, includeDetails: true);

        var query = await _salesOrderRepository.WithDetailsAsync(so => so.Items);
        var soQuery = query.Where(so =>
            so.CompanyId == schedule.CompanyId
            && OpenSalesOrderStatuses.Contains(so.Status)
            && so.Items.Any(i => !i.IsClosed));
        if (input.CustomerId.HasValue)
            soQuery = soQuery.Where(so => so.CustomerId == input.CustomerId.Value);
        if (input.ItemId.HasValue)
            soQuery = soQuery.Where(so => so.Items.Any(i => !i.IsClosed && i.ItemId == input.ItemId.Value));
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            soQuery = soQuery.Where(so => so.OrderDate >= fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            soQuery = soQuery.Where(so => so.OrderDate < toDateExclusive);
        }

        // Per ERPNext PR #71052: sort undated Sales Orders first on PostgreSQL (matching MariaDB NULL ordering)
        var orders = soQuery
            .OrderBy(so => so.DeliveryDate.HasValue)
            .ThenBy(so => so.DeliveryDate)
            .ToList()
            .DistinctBy(so => so.Id)
            .ToList();
        schedule.SetSalesOrders(orders.Select(so => new MpsSalesOrderRef(
            GuidGenerator.Create(),
            schedule.Id,
            so.Id,
            so.OrderDate,
            so.CustomerId,
            so.GrandTotal * (so.ExchangeRate > 0 ? so.ExchangeRate : 1m),
            so.Status.ToString())));

        await _repository.UpdateAsync(schedule);
        return ObjectMapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>(schedule);
    }

    [Authorize(MyERPPermissions.MasterProductionSchedules.Edit)]
    public async Task<MasterProductionScheduleDto> FetchMaterialRequestsAsync(Guid id, FetchMaterialRequestsDto input)
    {
        var schedule = await _repository.GetAsync(id, includeDetails: true);

        var query = await _materialRequestRepository.GetQueryableAsync();
        query = query.Where(mr => mr.CompanyId == schedule.CompanyId && mr.Status == DocumentStatus.Submitted);
        if (input.FromDate.HasValue)
        {
            var fromDate = DateRangeHelper.StartOfDay(input.FromDate.Value);
            query = query.Where(mr => mr.RequestDate >= fromDate);
        }
        if (input.ToDate.HasValue)
        {
            var toDateExclusive = DateRangeHelper.ExclusiveNextDay(input.ToDate.Value);
            query = query.Where(mr => mr.RequestDate < toDateExclusive);
        }

        var requests = query.OrderBy(mr => mr.RequestDate).ToList();
        schedule.SetMaterialRequests(requests.Select(mr => new MpsMaterialRequestRef(
            GuidGenerator.Create(), schedule.Id, mr.Id, mr.RequestDate)));

        await _repository.UpdateAsync(schedule);
        return ObjectMapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>(schedule);
    }

    /// <summary>
    /// Aggregates staged (or, when none staged, all open) Sales Order and Material Request
    /// demand into the Items table: qty summed per (item, delivery date), with a
    /// lead-time-backed order release date. Per ERPNext get_actual_demand().
    /// </summary>
    [Authorize(MyERPPermissions.MasterProductionSchedules.Edit)]
    public async Task<MasterProductionScheduleDto> ComputeActualDemandAsync(Guid id)
    {
        var schedule = await _repository.GetAsync(id, includeDetails: true);

        var soIds = schedule.SalesOrders.Select(s => s.SalesOrderId).ToHashSet();
        var soQuery = (await _salesOrderRepository.WithDetailsAsync())
            .Where(so => so.CompanyId == schedule.CompanyId && OpenSalesOrderStatuses.Contains(so.Status));
        if (soIds.Count > 0)
            soQuery = soQuery.Where(so => soIds.Contains(so.Id));

        var demand = new Dictionary<(Guid ItemId, DateTime DeliveryDate), (string ItemName, decimal Qty, Guid? WarehouseId)>();

        foreach (var so in soQuery.ToList())
        {
            if (so.Status == DocumentStatus.Closed || so.Status == DocumentStatus.Completed)
                continue;

            foreach (var line in so.Items)
            {
                if (line.IsClosed)
                    continue;

                var pendingQty = line.PendingDeliveryQty * line.ConversionFactor;
                if (pendingQty <= 0) continue;

                var deliveryDate = (line.DeliveryDate ?? so.DeliveryDate ?? so.OrderDate).Date;
                Accumulate(demand, line.ItemId, deliveryDate, pendingQty, line.WarehouseId ?? schedule.ParentWarehouseId);
            }
        }

        var mrIds = schedule.MaterialRequests.Select(m => m.MaterialRequestId).ToHashSet();
        var mrQuery = (await _materialRequestRepository.WithDetailsAsync())
            .Where(mr => mr.CompanyId == schedule.CompanyId && mr.Status == DocumentStatus.Submitted);
        if (mrIds.Count > 0)
            mrQuery = mrQuery.Where(mr => mrIds.Contains(mr.Id));

        foreach (var mr in mrQuery.ToList())
        {
            if (mr.Status == DocumentStatus.Closed || mr.Status == DocumentStatus.Completed || mr.Status == DocumentStatus.Cancelled)
                continue;

            var deliveryDate = (mr.RequiredByDate ?? mr.RequestDate).Date;
            foreach (var line in mr.Items)
            {
                var pendingQty = line.StockQty > 0 ? (line.StockQty - line.OrderedQuantity) : (line.Quantity - line.OrderedQuantity);
                if (pendingQty <= 0) continue;

                Accumulate(demand, line.ItemId, deliveryDate, pendingQty, line.WarehouseId ?? schedule.ParentWarehouseId);
            }
        }

        var (itemNames, itemUoms) = await ResolveItemMetadataAsync(demand.Keys.Select(k => k.ItemId).Distinct());

        var scheduleItems = new List<MasterProductionScheduleItem>();
        foreach (var (key, value) in demand)
        {
            var leadTimeDays = await _leadTimeService.GetCumulativeLeadTimeDaysAsync(key.ItemId, null, value.Qty);
            scheduleItems.Add(new MasterProductionScheduleItem(
                GuidGenerator.Create(), schedule.Id, key.ItemId,
                itemNames.GetValueOrDefault(key.ItemId, value.ItemName), key.DeliveryDate, value.Qty, leadTimeDays)
            {
                Uom = itemUoms.GetValueOrDefault(key.ItemId, "Unit"),
                WarehouseId = value.WarehouseId,
            });
        }

        schedule.SetItems(scheduleItems.OrderBy(i => i.DeliveryDate));

        await _repository.UpdateAsync(schedule);
        return ObjectMapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>(schedule);
    }

    [Authorize(MyERPPermissions.MasterProductionSchedules.Submit)]
    public async Task<MasterProductionScheduleDto> SubmitAsync(Guid id)
    {
        var schedule = await _repository.GetAsync(id, includeDetails: true);

        // Validate that any BOM assigned on MPS rows belongs to the item and is active (ERPNext b8e3c8d8f2)
        // and that any non-stock UOM has a valid conversion factor (ERPNext 7754616e80, 65a1498c04)
        var bomValidationService = GetBomValidationService();
        var validatedBoms = new HashSet<(Guid ItemId, Guid BomId)>();
        var validatedUoms = new HashSet<(Guid ItemId, string Uom)>();

        foreach (var item in schedule.Items)
        {
            if (!string.IsNullOrWhiteSpace(item.Uom) && validatedUoms.Add((item.ItemId, item.Uom)))
            {
                await ValidateMpsItemUomConversionAsync(item.ItemId, item.Uom);
            }

            if (item.BomId.HasValue && item.BomId.Value != Guid.Empty && validatedBoms.Add((item.ItemId, item.BomId.Value)))
            {
                await bomValidationService.ValidateProductionBomAsync(item.ItemId, item.BomId!.Value, schedule.CompanyId);
            }
        }

        schedule.ExtendToDate(schedule.ToDate);
        schedule.Submit();
        await _repository.UpdateAsync(schedule);
        return ObjectMapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>(schedule);
    }

    [Authorize(MyERPPermissions.MasterProductionSchedules.Cancel)]
    public async Task<MasterProductionScheduleDto> CancelAsync(Guid id)
    {
        var schedule = await _repository.GetAsync(id, includeDetails: true);
        schedule.Cancel();
        await _repository.UpdateAsync(schedule);
        return ObjectMapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>(schedule);
    }

    private static void Accumulate(
        Dictionary<(Guid, DateTime), (string, decimal, Guid?)> demand,
        Guid itemId, DateTime deliveryDate, decimal qty, Guid? warehouseId)
    {
        var key = (itemId, deliveryDate);
        if (demand.TryGetValue(key, out var existing))
            demand[key] = (existing.Item1, existing.Item2 + qty, existing.Item3 ?? warehouseId);
        else
            demand[key] = (string.Empty, qty, warehouseId);
    }

    private async Task<(Dictionary<Guid, string> Names, Dictionary<Guid, string> Uoms)> ResolveItemMetadataAsync(IEnumerable<Guid> itemIds)
    {
        var ids = itemIds.ToList();
        if (ids.Count == 0) return (new Dictionary<Guid, string>(), new Dictionary<Guid, string>());

        var itemRepo = LazyServiceProvider?.LazyGetService<IRepository<Inventory.Entities.Item, Guid>>();
        if (itemRepo == null) return (new Dictionary<Guid, string>(), new Dictionary<Guid, string>());
        var query = await itemRepo.GetQueryableAsync();
        var items = query.Where(i => ids.Contains(i.Id)).Select(i => new { i.Id, i.ItemName, i.Uom }).ToList();
        return (
            items.ToDictionary(i => i.Id, i => i.ItemName),
            items.ToDictionary(i => i.Id, i => string.IsNullOrWhiteSpace(i.Uom) ? "Unit" : i.Uom)
        );
    }

    private async Task ValidateMpsItemUomConversionAsync(Guid itemId, string? uom)
    {
        if (itemId == Guid.Empty || string.IsNullOrWhiteSpace(uom))
            return;

        var itemRepo = LazyServiceProvider?.LazyGetService<IRepository<Inventory.Entities.Item, Guid>>();
        var uomService = LazyServiceProvider?.LazyGetService<Inventory.DomainServices.UomConversionService>();
        if (itemRepo == null || uomService == null)
            return;

        var item = await itemRepo.FindAsync(itemId);
        if (item == null || string.IsNullOrWhiteSpace(item.Uom))
            return;

        if (string.Equals(uom, item.Uom, StringComparison.OrdinalIgnoreCase))
            return;

        await uomService.GetRequiredConversionFactorAsync(item.Id, uom, item.Uom, item.VariantOfId);
    }

    /// <summary>
    /// Creates a draft Production Plan directly from the MPS planned items (Gotcha #6006).
    /// </summary>
    [Authorize(MyERPPermissions.MasterProductionSchedules.Edit)]
    public async Task<Guid> MakeProductionPlanAsync(Guid id, CreateProductionPlanFromMpsInput? input = null)
    {
        var schedule = await _repository.GetAsync(id, includeDetails: true);
        if (schedule.Items.Count == 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.MasterProductionScheduleHasNoItems);
        }

        var planNumber = await _numberGenerator.GenerateAsync("PP", schedule.CompanyId);
        var plan = new ProductionPlan(Guid.NewGuid(), schedule.CompanyId, planNumber, MalaysiaTime.Now, schedule.TenantId)
        {
            ForWarehouseId = input?.ForWarehouseId ?? schedule.ParentWarehouseId,
            CombineItems = input?.CombineItems ?? false
        };

        var bomValidationService = GetBomValidationService();
        var bomQuery = await _bomRepository.GetQueryableAsync();
        var activeBoms = bomQuery
            .Where(b => b.CompanyId == schedule.CompanyId && b.IsActive)
            .ToList();

        foreach (var item in schedule.Items.Where(i => Math.Round(i.PlannedQty, 4) > 0))
        {
            var bomId = item.BomId;
            if (bomId.HasValue && bomId.Value != Guid.Empty)
            {
                await bomValidationService.ValidateProductionBomAsync(item.ItemId, bomId.Value, schedule.CompanyId);
            }
            else
            {
                var defaultBom = activeBoms.FirstOrDefault(b => b.ItemId == item.ItemId && b.IsDefault)
                    ?? activeBoms.FirstOrDefault(b => b.ItemId == item.ItemId);
                if (defaultBom != null)
                {
                    bomId = defaultBom.Id;
                }
            }

            if (!bomId.HasValue || bomId.Value == Guid.Empty)
            {
                // Per ERPNext PR #58511: prompt/throw when manufactured item has no BOM
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("detail", $"Default BOM for item '{item.ItemName}' not found. Please assign a default BOM before creating a Production Plan from MPS.");
            }

            var planItem = new ProductionPlanItem(
                Guid.NewGuid(),
                plan.Id,
                item.ItemId,
                item.ItemName,
                bomId.Value,
                item.PlannedQty)
            {
                WarehouseId = item.WarehouseId ?? schedule.ParentWarehouseId,
                PlannedStartDate = item.OrderReleaseDate
            };

            plan.AddPlannedItem(planItem);
        }

        await _productionPlanRepository.InsertAsync(plan, autoSave: true);
        await LogDocumentActivityAsync(schedule, "CreatedProductionPlan", schedule.Status.ToString(), schedule.Status.ToString(), $"Created Production Plan {plan.PlanNumber} from MPS {schedule.ScheduleNumber}");
        return plan.Id;
    }

    private async Task LogDocumentActivityAsync(MasterProductionSchedule schedule, string action, string fromStatus, string toStatus, string description)
    {
        var activityLogRepo = LazyServiceProvider?.LazyGetService<IRepository<Core.Entities.DocumentActivityLog, Guid>>();
        if (activityLogRepo == null) return;

        var id = LazyServiceProvider?.LazyGetService<Volo.Abp.Guids.IGuidGenerator>()?.Create() ?? Guid.NewGuid();
        var userId = LazyServiceProvider?.LazyGetService<Volo.Abp.Users.ICurrentUser>()?.Id;
        var tenantId = LazyServiceProvider?.LazyGetService<Volo.Abp.MultiTenancy.ICurrentTenant>()?.Id;
        await activityLogRepo.InsertAsync(new Core.Entities.DocumentActivityLog(
            id, "MasterProductionSchedule", schedule.Id, action, schedule.CompanyId,
            schedule.ScheduleNumber, fromStatus, toStatus, userId, description, tenantId));
    }

    /// <summary>
    /// Computes summary metrics for a Master Production Schedule document (Gotcha #6006).
    /// </summary>
    [Authorize(MyERPPermissions.MasterProductionSchedules.Default)]
    public async Task<MasterProductionScheduleSummaryDto> GetSummaryAsync(Guid id)
    {
        var schedule = await _repository.GetAsync(id, includeDetails: true);
        return new MasterProductionScheduleSummaryDto
        {
            Id = schedule.Id,
            ScheduleNumber = schedule.ScheduleNumber,
            Status = (int)schedule.Status,
            TotalItemsCount = schedule.Items.Count,
            TotalPlannedQty = schedule.Items.Sum(i => i.PlannedQty),
            EarliestReleaseDate = schedule.Items.Count > 0 ? schedule.Items.Min(i => i.OrderReleaseDate) : null,
            LatestDeliveryDate = schedule.Items.Count > 0 ? schedule.Items.Max(i => i.DeliveryDate) : null,
            SalesOrdersCount = schedule.SalesOrders.Count,
            MaterialRequestsCount = schedule.MaterialRequests.Count
        };
    }

    private async Task ValidateWarehouseCompanyAsync(Guid companyId, Guid? warehouseId, bool allowGroup)
    {
        if (!warehouseId.HasValue || warehouseId.Value == Guid.Empty || LazyServiceProvider == null)
            return;

        var whRepo = LazyServiceProvider.LazyGetService<IRepository<MyERP.Inventory.Entities.Warehouse, Guid>>();
        if (whRepo == null)
            return;

        var wh = await whRepo.FindAsync(warehouseId.Value)
            ?? (await whRepo.GetQueryableAsync())?.FirstOrDefault(w => w.Id == warehouseId.Value);
        if (wh == null)
            return;

        if (companyId != Guid.Empty && wh.CompanyId != Guid.Empty && wh.CompanyId != companyId)
        {
            throw new BusinessException(MyERPDomainErrorCodes.CompanyMismatch)
                .WithData("warehouseCompany", wh.CompanyId)
                .WithData("documentCompany", companyId);
        }

        if (!allowGroup && wh.IsGroup)
        {
            throw new BusinessException(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock)
                .WithData("warehouseName", wh.Name)
                .WithData("detail", $"Group warehouse '{wh.Name}' cannot be used in stock transactions.");
        }
    }
}
