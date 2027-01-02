using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Purchasing.Entities;

/// <summary>
/// Material Request — request for materials (purchase, transfer, issue, or manufacture).
/// Maps to ERPNext stock/doctype/material_request.
/// </summary>
public class MaterialRequest : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string RequestNumber { get; set; } = null!;
    public MaterialRequestType RequestType { get; set; }
    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    public DateTime RequestDate { get; set; }
    public DateTime? RequiredByDate { get; set; }

    /// <summary>Source work order (if created from manufacturing).</summary>
    public Guid? WorkOrderId { get; set; }

    /// <summary>Source job card (if created from manufacturing job card transfer).</summary>
    public Guid? JobCardId { get; set; }

    /// <summary>Linked project for budgeting and tracking (ERPNext commit 9eab434ae8).</summary>
    public Guid? ProjectId { get; set; }

    public Guid? SourceWarehouseId { get; set; }
    public Guid? TargetWarehouseId { get; set; }

    public string? Notes { get; set; }

    /// <summary>
    /// Source Warehouse is only used by Material Transfer, so it stays hidden and cleared otherwise.
    /// Per ERPNext commit 372155864e.
    /// </summary>
    public void ClearSourceWarehouseIfNotTransfer()
    {
        if (RequestType != MaterialRequestType.MaterialTransfer)
        {
            SourceWarehouseId = null;
        }
    }

    private readonly List<MaterialRequestItem> _items = new();
    public IReadOnlyList<MaterialRequestItem> Items => _items.AsReadOnly();

    /// <summary>Ordered completion %. MIN% formula per ERPNext StatusUpdater.
    /// Manufacture requests track OrderedQuantity in stock UOM (WorkOrder.Quantity), so denominator is StockQty.</summary>
    public decimal PerOrdered
    {
        get
        {
            if (!_items.Any()) return 0;
            return _items.Min(i =>
            {
                var targetQty = RequestType == MaterialRequestType.Manufacture && i.StockQty > 0
                    ? i.StockQty
                    : i.Quantity;
                return targetQty == 0 ? 100 : Math.Min(100, i.OrderedQuantity / targetQty * 100);
            });
        }
    }

    /// <summary>Received completion %. MIN% formula per ERPNext StatusUpdater.</summary>
    public decimal PerReceived
    {
        get
        {
            if (!_items.Any()) return 0;
            return _items.Min(i => i.Quantity == 0 ? 100 : Math.Min(100, i.ReceivedQuantity / i.Quantity * 100));
        }
    }

    protected MaterialRequest() { }

    public MaterialRequest(Guid id, Guid companyId, string requestNumber,
        MaterialRequestType requestType, DateTime requestDate, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = Check.NotDefaultOrNull<Guid>(companyId, nameof(companyId));
        RequestNumber = Check.NotNullOrWhiteSpace(requestNumber, nameof(requestNumber), MaterialRequestConsts.MaxRequestNumberLength);
        RequestType = requestType;
        RequestDate = requestDate;
        TenantId = tenantId;
    }

    public void AddItem(Guid itemId, string itemName, decimal quantity, string uom,
        Guid? warehouseId = null, Guid? salesOrderId = null, Guid? salesOrderItemId = null, Guid? projectId = null,
        decimal conversionFactor = 1m, Guid? productionPlanId = null, Guid? productionPlanMrItemId = null,
        Guid? jobCardItemId = null, decimal priceListRate = 0m, decimal rate = 0m)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        var effectiveRate = rate != 0m ? rate : priceListRate;
        var effectivePriceListRate = priceListRate != 0m ? priceListRate : effectiveRate;

        _items.Add(new MaterialRequestItem(
            Guid.NewGuid(), Id, itemId, itemName, quantity, uom, warehouseId)
        {
            SalesOrderId = salesOrderId,
            SalesOrderItemId = salesOrderItemId,
            ProjectId = projectId ?? ProjectId,
            ConversionFactor = conversionFactor > 0 ? conversionFactor : 1m,
            ProductionPlanId = productionPlanId,
            ProductionPlanMrItemId = productionPlanMrItemId,
            JobCardItemId = jobCardItemId,
            PriceListRate = effectivePriceListRate,
            Rate = effectiveRate,
            Amount = Math.Round(effectiveRate * quantity, 2, MidpointRounding.AwayFromZero),
        });
    }

    /// <summary>
    /// Updates item rates from a Buying Price List resolver.
    /// Per ERPNext stock/doctype/material_request/material_request.py update_item_rates (commit e65c791473):
    /// updates PriceListRate, Rate, and Amount on each matching item.
    /// </summary>
    public void UpdateItemRatesFromPriceList(Func<MaterialRequestItem, decimal?> resolvePriceListRate)
    {
        Check.NotNull(resolvePriceListRate, nameof(resolvePriceListRate));
        foreach (var item in _items)
        {
            var rate = resolvePriceListRate(item);
            if (rate.HasValue)
            {
                item.SetPriceListRate(rate.Value);
            }
        }
    }

    public void ClearItems()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        _items.Clear();
    }

    public void Submit()
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        if (!_items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Submitted;
    }

    public void Cancel()
    {
        // Per ERPNext before_cancel (check_on_hold_or_closed_status): stopped/closed MRs cannot be cancelled directly;
        // reopen first so pending Bin.IndentedQty and SalesOrderItem.RequestedQty are not double-reversed.
        if (Status is DocumentStatus.Cancelled or DocumentStatus.Draft or DocumentStatus.Closed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>
    /// Stops the Material Request. Per ERPNext: cancels pending procurement/fulfillment
    /// without reversing already ordered or transferred items.
    /// </summary>
    public void Stop()
    {
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Closed;
    }

    /// <summary>
    /// Reopens a stopped Material Request back to Submitted status.
    /// </summary>
    public void Reopen()
    {
        if (Status != DocumentStatus.Closed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = DocumentStatus.Submitted;
    }

    /// <summary>
    /// Updates the fulfillment status based on PerReceived and PerOrdered completion.
    /// Per ERPNext status_updater: transitions to Received (Completed) when PerReceived >= 99.99%.
    /// </summary>
    public void UpdateFulfillmentStatus()
    {
        if (Status is DocumentStatus.Draft or DocumentStatus.Cancelled or DocumentStatus.Closed)
            return;

        if (PerReceived >= 99.99m)
        {
            Status = DocumentStatus.Completed;
        }
        else if (PerOrdered >= 99.99m && RequestType != MaterialRequestType.Purchase)
        {
            Status = DocumentStatus.Completed;
        }
        else
        {
            Status = DocumentStatus.Submitted;
        }
    }

    /// <summary>
    /// Determines whether item rates on a Material Request should be refreshed from the Buying Price List on save:
    /// preserves user-entered item rates on first save (<paramref name="hasDocBeforeSave"/> == <c>false</c>) and
    /// refreshes rates only when an already-saved document changes its <c>buying_price_list</c> to a non-null value
    /// per ERPNext commit 6ce460dc78 (<c>material_request.py</c>).
    /// </summary>
    public static bool ShouldRefreshItemRatesOnPriceListChange(
        bool hasDocBeforeSave,
        Guid? buyingPriceListId,
        bool hasBuyingPriceListChanged)
    {
        return hasDocBeforeSave
            && buyingPriceListId.HasValue
            && buyingPriceListId.Value != Guid.Empty
            && hasBuyingPriceListChanged;
    }

    /// <summary>
    /// Recomputes each item row's <c>Amount = round(Quantity * Rate, precision)</c> on save/validate
    /// (ERPNext PR #70519 / <c>material_request.py: set_item_amounts</c>).
    /// </summary>
    public void RecalculateItemAmounts(int precision = 2)
    {
        foreach (var item in _items)
        {
            item.Amount = Math.Round(item.Quantity * item.Rate, precision, MidpointRounding.AwayFromZero);
        }
    }

    /// <summary>
    /// Determines whether a Material Request Item's expense account applies and should be mapped onto
    /// a generated Purchase Order (ERPNext PR #71433: <c>material_request/mapper.py</c> +
    /// <c>material_request_item.json</c>). Expense Account is only applicable for Purchase MRs and
    /// is skipped when mapping to a subcontracted Purchase Order.
    /// </summary>
    public static bool ShouldMapExpenseAccountToPurchaseOrder(
        MaterialRequestType requestType,
        bool isSubcontracted) =>
        requestType == MaterialRequestType.Purchase && !isSubcontracted;

    /// <summary>
    /// Determines whether a submitted Material Request can be stopped per ERPNext PR #71129
    /// (<c>material_request.js</c>): allowed while not already <c>Stopped</c> and either
    /// <paramref name="perReceived"/> &lt; 100 or <paramref name="perOrdered"/> &lt; 100.
    /// </summary>
    public static bool CanStopSubmittedMaterialRequest(
        bool isSubmitted,
        string? status,
        decimal perReceived,
        decimal perOrdered,
        int precision = 4)
    {
        if (!isSubmitted || string.Equals(status?.Trim(), "Stopped", StringComparison.OrdinalIgnoreCase))
            return false;

        return Math.Round(perReceived, precision, MidpointRounding.AwayFromZero) < 100m
            || Math.Round(perOrdered, precision, MidpointRounding.AwayFromZero) < 100m;
    }

    /// <summary>
    /// Computes the ordered stock quantity contributed by a Purchase Order Item toward its linked
    /// Material Request Item per ERPNext PR #71132
    /// (<c>recalculate_ordered_qty_of_material_requests_ordered_by_old_subcontracting_flow.py</c>):
    /// - Uses <paramref name="fgItemQty"/> ONLY when <paramref name="isSubcontracted"/> is true AND
    ///   <paramref name="fgItemId"/> is set (old subcontracting flow rows without an FG item must not
    ///   sum their unused default <c>fg_item_qty = 1</c>).
    /// - Otherwise uses <c>qty * conversionFactor</c> (rounded when <paramref name="precision"/> is set)
    ///   if stock qty is editable, or <paramref name="stockQty"/> directly.
    /// </summary>
    public static decimal ResolvePurchaseOrderRowOrderedQtyForMaterialRequest(
        bool isSubcontracted,
        Guid? fgItemId,
        decimal fgItemQty,
        decimal stockQty,
        decimal qty,
        decimal conversionFactor,
        bool isStockQtyEditable,
        int? precision = null)
    {
        if (isSubcontracted && fgItemId.HasValue && fgItemId.Value != Guid.Empty)
        {
            return fgItemQty;
        }

        if (isStockQtyEditable)
        {
            var computed = qty * (conversionFactor > 0m ? conversionFactor : 1m);
            return precision.HasValue
                ? Math.Round(computed, precision.Value, MidpointRounding.AwayFromZero)
                : computed;
        }

        return stockQty;
    }

    /// <summary>
    /// Resolves the source warehouse ID passed to bin stock lookup during <c>get_item_details</c>
    /// for a Material Transfer Material Request per ERPNext PR #68731
    /// (<c>get_item_details.py: update_bin_details</c>):
    /// Source Warehouse ignores User Permissions on the Link field itself, so rather than failing
    /// the request with a permission error, hide bin stock by returning <c>null</c> whenever the
    /// user is not permitted to see <paramref name="fromWarehouseId"/>.
    /// </summary>
    public static Guid? ResolveTransferSourceWarehouseForStockLookup(
        MaterialRequestType requestType,
        Guid? fromWarehouseId,
        bool isFromWarehousePermitted)
    {
        if (requestType != MaterialRequestType.MaterialTransfer
            || !fromWarehouseId.HasValue
            || fromWarehouseId.Value == Guid.Empty)
        {
            return null;
        }

        return isFromWarehousePermitted ? fromWarehouseId.Value : null;
    }

    /// <summary>
    /// Resolves the list-view indicator status of a Material Request per ERPNext PR #71128
    /// (<c>material_request_list.js: get_indicator</c>):
    /// - Checks <c>status == "Received"</c> BEFORE <c>per_ordered == 0</c>, so Material Requests
    ///   received directly via Purchase Receipt (without a Purchase Order) display <c>Received</c>
    ///   instead of <c>Pending</c>.
    /// - When <c>per_ordered == 100</c> and <paramref name="status"/> is <c>Partially Ordered</c> or
    ///   <c>Partially Received</c>, preserves <paramref name="status"/> instead of collapsing to <c>Ordered</c>.
    /// </summary>
    public static string ResolveListIndicatorStatus(
        bool isSubmitted,
        string? status,
        decimal perOrdered,
        MaterialRequestType requestType,
        int precision = 4)
    {
        var normalizedStatus = status?.Trim() ?? string.Empty;

        if (string.Equals(normalizedStatus, "Stopped", StringComparison.OrdinalIgnoreCase))
        {
            return "Stopped";
        }

        if (string.Equals(normalizedStatus, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            return "Cancelled";
        }

        if (string.Equals(normalizedStatus, "Received", StringComparison.OrdinalIgnoreCase))
        {
            return "Received";
        }

        if (!isSubmitted)
        {
            return "Draft";
        }

        var roundedPerOrdered = Math.Round(perOrdered, precision, MidpointRounding.AwayFromZero);

        if (roundedPerOrdered == 0m)
        {
            return "Pending";
        }

        if (roundedPerOrdered < 100m)
        {
            return "Partially Ordered";
        }

        if (string.Equals(normalizedStatus, "Partially Ordered", StringComparison.OrdinalIgnoreCase))
        {
            return "Partially Ordered";
        }

        if (string.Equals(normalizedStatus, "Partially Received", StringComparison.OrdinalIgnoreCase))
        {
            return "Partially Received";
        }

        return requestType switch
        {
            MaterialRequestType.Purchase
                or MaterialRequestType.Manufacture
                or MaterialRequestType.Subcontracting => "Ordered",
            MaterialRequestType.MaterialTransfer => "Transferred",
            MaterialRequestType.MaterialIssue => "Issued",
            MaterialRequestType.CustomerProvided => "Received",
            _ => "Ordered"
        };
    }

    /// <summary>
    /// Determines whether a Material Request should validate pending qty against its Work Order
    /// per ERPNext PR #63173 (<c>material_request.py: validate_pending_qty_in_work_order</c>):
    /// skips requests linked to a Job Card because Job Card requests are tracked on the Job Card.
    /// </summary>
    public static bool ShouldValidateWorkOrderPendingQty(
        Guid? workOrderId,
        Guid? jobCardId,
        MaterialRequestType requestType)
    {
        return workOrderId.HasValue
            && workOrderId.Value != Guid.Empty
            && (!jobCardId.HasValue || jobCardId.Value == Guid.Empty)
            && requestType == MaterialRequestType.MaterialTransfer;
    }

    /// <summary>
    /// Clears stale <paramref name="customerId"/> whenever the Material Request type is not
    /// <see cref="MaterialRequestType.CustomerProvided"/> per ERPNext PR #63135
    /// (<c>material_request.py: validate</c>), ensuring party-specific item validation does not
    /// run against a leftover customer from an earlier request type.
    /// </summary>
    public static Guid? NormalizeCustomerForMaterialRequestType(
        MaterialRequestType requestType,
        Guid? customerId)
    {
        return requestType == MaterialRequestType.CustomerProvided ? customerId : null;
    }
}
