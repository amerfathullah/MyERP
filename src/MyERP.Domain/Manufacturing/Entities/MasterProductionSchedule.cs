using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Manufacturing.Entities;

/// <summary>
/// Master Production Schedule — stages demand from open Sales Orders and Material Requests
/// (optionally narrowed to a selected subset), then aggregates it per item/delivery-date into
/// a lead-time-adjusted order release schedule. Maps to ERPNext
/// manufacturing/doctype/master_production_schedule. Complements the already-migrated
/// Production Plan, which handles BOM explosion and Work Order / Material Request generation;
/// MPS is the upstream demand-aggregation and release-date planning step.
/// </summary>
public class MasterProductionSchedule : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string ScheduleNumber { get; set; } = null!;
    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    public DateTime PostingDate { get; set; }
    public DateTime FromDate { get; set; }
    public DateTime? ToDate { get; private set; }

    /// <summary>When set, demand is aggregated across all child warehouses under this one.</summary>
    public Guid? ParentWarehouseId { get; set; }

    /// <summary>Source Sales Forecast this schedule was created from, if any (ERPNext create_mps).</summary>
    public Guid? SalesForecastId { get; set; }

    private readonly List<MpsSalesOrderRef> _salesOrders = new();
    public IReadOnlyList<MpsSalesOrderRef> SalesOrders => _salesOrders.AsReadOnly();

    private readonly List<MpsMaterialRequestRef> _materialRequests = new();
    public IReadOnlyList<MpsMaterialRequestRef> MaterialRequests => _materialRequests.AsReadOnly();

    private readonly List<MasterProductionScheduleItem> _items = new();
    public IReadOnlyList<MasterProductionScheduleItem> Items => _items.AsReadOnly();

    protected MasterProductionSchedule() { }

    public MasterProductionSchedule(Guid id, Guid companyId, string scheduleNumber, DateTime postingDate, DateTime fromDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        ScheduleNumber = Check.NotNullOrWhiteSpace(scheduleNumber, nameof(scheduleNumber), 50);
        PostingDate = postingDate;
        FromDate = fromDate;
        TenantId = tenantId;
    }

    public void SetSalesOrders(IEnumerable<MpsSalesOrderRef> refs)
    {
        _salesOrders.Clear();
        _salesOrders.AddRange(refs);
    }

    public void SetMaterialRequests(IEnumerable<MpsMaterialRequestRef> refs)
    {
        _materialRequests.Clear();
        _materialRequests.AddRange(refs);
    }

    /// <summary>Replaces the aggregated Items table and recomputes ToDate, per ERPNext set_to_date().</summary>
    public void SetItems(IEnumerable<MasterProductionScheduleItem> items)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        _items.Clear();
        _items.AddRange(items);

        ExtendToDate(ToDate);
    }

    /// <summary>
    /// Extends ToDate so it always covers the latest row DeliveryDate, explicit ToDate, or Sales Forecast dates.
    /// Per ERPNext commit 38b9280852 (set_to_date):
    /// - Always includes all child row delivery_dates.
    /// - If ToDate is already set (or explicitToDate is provided), includes it in the candidate dates;
    ///   otherwise includes forecastDeliveryDates.
    /// - Sets ToDate = max(dates).
    /// </summary>
    public void ExtendToDate(DateTime? explicitToDate = null, IEnumerable<DateTime>? forecastDeliveryDates = null)
    {
        var dates = _items
            .Where(i => i.DeliveryDate != default)
            .Select(i => i.DeliveryDate.Date)
            .ToList();

        var currentToDate = explicitToDate ?? ToDate;
        if (currentToDate.HasValue && currentToDate.Value != default)
        {
            dates.Add(currentToDate.Value.Date);
        }
        else if (forecastDeliveryDates != null)
        {
            dates.AddRange(forecastDeliveryDates.Where(d => d != default).Select(d => d.Date));
        }

        ToDate = dates.Count > 0 ? dates.Max() : null;
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (_items.Count == 0)
            throw new BusinessException(MyERPDomainErrorCodes.MasterProductionScheduleHasNoItems);
        Status = DocumentStatus.Submitted;
    }

    public void Cancel()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>
    /// Returns false because Master Production Schedule submission no longer auto-enqueues background
    /// MRP Log creation per ERPNext PR #67991 (<c>master_production_schedule.py</c> removed
    /// <c>on_submit -> enqueue_mrp_creation</c>).
    /// </summary>
    public static bool ShouldAutoEnqueueMrpOnSubmit() => false;

    /// <summary>
    /// Computes MRP bucket capacity from an item's <c>CapacityPerDay</c> and reporting bucket size
    /// per ERPNext PR #68091 (<c>material_requirements_planning_report.py: get_capacity</c>):
    /// <c>Daily = 1</c>, <c>Weekly = 7</c>, default/Monthly = <c>30</c> days.
    /// </summary>
    public static decimal ComputeMrpBucketCapacity(decimal? capacityPerDay, string? bucketSize)
    {
        if (!capacityPerDay.HasValue || capacityPerDay.Value <= 0m)
            return 0m;

        var days = bucketSize?.Trim() switch
        {
            "Daily" => 1,
            "Weekly" => 7,
            _ => 30
        };

        return Math.Ceiling(Math.Truncate(capacityPerDay.Value) * days);
    }

    /// <summary>
    /// Computes MRP release date by subtracting <c>ceil(leadTimeDays)</c> from <paramref name="deliveryDate"/>
    /// per ERPNext PR #68091 (<c>material_requirements_planning_report.py: set_lead_time</c>).
    /// </summary>
    public static DateTime ComputeMrpReleaseDate(DateTime deliveryDate, decimal leadTimeDays)
    {
        var roundedLeadDays = (int)Math.Ceiling(Math.Max(0m, leadTimeDays));
        return deliveryDate.Date.AddDays(-roundedLeadDays);
    }

    /// <summary>
    /// Computes cumulative lead time across a multi-level BOM per ERPNext PR #67494
    /// (<c>master_production_schedule.py: get_cumulative_lead_time</c>):
    /// - Purchased leaf items (<paramref name="bomId"/> is null) return supplier-aware purchase lead days.
    /// - Manufactured items sum their own manufacturing lead days plus the maximum cumulative lead time
    ///   of their BOM components (guarded against cycles).
    /// </summary>
    public static decimal ComputeCumulativeLeadTimeDays(
        Guid itemId,
        Guid? bomId,
        decimal qty,
        Func<Guid, decimal> getPurchaseLeadDays,
        Func<Guid, decimal, decimal> getManufactureOwnLeadDays,
        Func<Guid, IReadOnlyList<(Guid ComponentItemId, Guid? ComponentBomId, decimal QtyPerUnit)>> getBomComponents)
    {
        return ComputeCumulativeLeadTimeRecursive(
            itemId, bomId, qty, getPurchaseLeadDays, getManufactureOwnLeadDays, getBomComponents, new HashSet<Guid>());
    }

    private static decimal ComputeCumulativeLeadTimeRecursive(
        Guid itemId,
        Guid? bomId,
        decimal qty,
        Func<Guid, decimal> getPurchaseLeadDays,
        Func<Guid, decimal, decimal> getManufactureOwnLeadDays,
        Func<Guid, IReadOnlyList<(Guid ComponentItemId, Guid? ComponentBomId, decimal QtyPerUnit)>> getBomComponents,
        HashSet<Guid> activeBoms)
    {
        if (!bomId.HasValue || bomId.Value == Guid.Empty)
        {
            return getPurchaseLeadDays(itemId);
        }

        var ownTime = getManufactureOwnLeadDays(itemId, qty);
        if (!activeBoms.Add(bomId.Value))
        {
            return ownTime;
        }

        decimal maxChild = 0m;
        var components = getBomComponents(bomId.Value);
        if (components != null)
        {
            foreach (var comp in components)
            {
                var childTime = ComputeCumulativeLeadTimeRecursive(
                    comp.ComponentItemId,
                    comp.ComponentBomId,
                    qty * comp.QtyPerUnit,
                    getPurchaseLeadDays,
                    getManufactureOwnLeadDays,
                    getBomComponents,
                    activeBoms);
                if (childTime > maxChild)
                {
                    maxChild = childTime;
                }
            }
        }

        activeBoms.Remove(bomId.Value);
        return ownTime + maxChild;
    }
}

/// <summary>Staged reference to an open Sales Order pulled in for demand aggregation.</summary>
public class MpsSalesOrderRef : FullAuditedEntity<Guid>
{
    public Guid MasterProductionScheduleId { get; set; }
    public Guid SalesOrderId { get; set; }
    public DateTime SalesOrderDate { get; set; }
    public Guid CustomerId { get; set; }
    public decimal GrandTotal { get; set; }
    public string? Status { get; set; }

    protected MpsSalesOrderRef() { }

    public MpsSalesOrderRef(Guid id, Guid masterProductionScheduleId, Guid salesOrderId, DateTime salesOrderDate,
        Guid customerId, decimal grandTotal, string? status) : base(id)
    {
        MasterProductionScheduleId = masterProductionScheduleId;
        SalesOrderId = salesOrderId;
        SalesOrderDate = salesOrderDate;
        CustomerId = customerId;
        GrandTotal = grandTotal;
        Status = status;
    }
}

/// <summary>Staged reference to an open Material Request pulled in for demand aggregation.</summary>
public class MpsMaterialRequestRef : FullAuditedEntity<Guid>
{
    public Guid MasterProductionScheduleId { get; set; }
    public Guid MaterialRequestId { get; set; }
    public DateTime MaterialRequestDate { get; set; }

    protected MpsMaterialRequestRef() { }

    public MpsMaterialRequestRef(Guid id, Guid masterProductionScheduleId, Guid materialRequestId, DateTime materialRequestDate)
        : base(id)
    {
        MasterProductionScheduleId = masterProductionScheduleId;
        MaterialRequestId = materialRequestId;
        MaterialRequestDate = materialRequestDate;
    }
}

/// <summary>
/// Aggregated demand for a single (item, delivery date) pair, with a lead-time-backed
/// order release date. Per ERPNext get_item_wise_mps_data / add_mps_data.
/// </summary>
public class MasterProductionScheduleItem : FullAuditedEntity<Guid>
{
    public Guid MasterProductionScheduleId { get; set; }
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public Guid? BomId { get; set; }
    public string Uom { get; set; } = "Unit";
    public Guid? WarehouseId { get; set; }

    public DateTime DeliveryDate { get; set; }
    public decimal PlannedQty { get; set; }

    /// <summary>Cumulative manufacturing/purchase lead time in days, summed recursively down the BOM tree.</summary>
    public int CumulativeLeadTimeDays { get; set; }

    /// <summary>DeliveryDate minus CumulativeLeadTimeDays — when the order/production must be released.</summary>
    public DateTime OrderReleaseDate { get; set; }

    protected MasterProductionScheduleItem() { }

    public MasterProductionScheduleItem(Guid id, Guid masterProductionScheduleId, Guid itemId, string itemName,
        DateTime deliveryDate, decimal plannedQty, int cumulativeLeadTimeDays) : base(id)
    {
        MasterProductionScheduleId = masterProductionScheduleId;
        ItemId = itemId;
        ItemName = itemName;
        DeliveryDate = deliveryDate;
        PlannedQty = plannedQty;
        CumulativeLeadTimeDays = cumulativeLeadTimeDays;
        OrderReleaseDate = deliveryDate.AddDays(-cumulativeLeadTimeDays);
    }
}
