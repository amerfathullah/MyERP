using System;
using System.Collections.Generic;
using System.Linq;
using Volo.Abp;
using Volo.Abp.Domain.Entities;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Purchasing.Entities;

/// <summary>
/// Subcontracting Order — order placed to a subcontractor to manufacture finished goods
/// using raw materials supplied by the company.
/// Flow: PO (with subcontract items) → SCO → Supply RM → Receive FG via SubcontractingReceipt.
/// </summary>
public class SubcontractingOrder : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string OrderNumber { get; set; } = null!;
    public DateTime OrderDate { get; set; }

    public Guid SupplierId { get; set; }

    /// <summary>Source Purchase Order (if created from PO).</summary>
    public Guid? PurchaseOrderId { get; set; }

    public string CurrencyCode { get; set; } = "MYR";
    public decimal ExchangeRate { get; set; } = 1m;
    public decimal NetTotal { get; set; }
    public decimal GrandTotal { get; set; }

    public SubcontractingOrderStatus Status { get; private set; } = SubcontractingOrderStatus.Draft;

    /// <summary>Percentage of items received (0-100).</summary>
    public decimal PerReceived { get; set; }

    public string? Notes { get; set; }

    /// <summary>Warehouse where RM is sent to the subcontractor. Per ERPNext: supplier_warehouse.</summary>
    public Guid? SupplierWarehouseId { get; set; }

    /// <summary>
    /// Company warehouse the raw materials are reserved in and sent from. Per ERPNext:
    /// set_reserve_warehouse; falls back to the finished good row's own warehouse.
    /// </summary>
    public Guid? ReserveWarehouseId { get; set; }

    /// <summary>Linked Project (propagated from PO and enforced across subcontracting flow per PR #58965).</summary>
    public Guid? ProjectId { get; set; }

    private readonly List<SubcontractingOrderItem> _items = new();
    public IReadOnlyList<SubcontractingOrderItem> Items => _items.AsReadOnly();

    private readonly List<SubcontractingOrderSuppliedItem> _suppliedItems = new();
    public IReadOnlyList<SubcontractingOrderSuppliedItem> SuppliedItems => _suppliedItems.AsReadOnly();

    protected SubcontractingOrder() { }

    public SubcontractingOrder(Guid id, Guid companyId, string orderNumber, DateTime orderDate,
        Guid supplierId, Guid? tenantId = null)
        : base(id)
    {
        CompanyId = companyId;
        OrderNumber = orderNumber;
        OrderDate = orderDate;
        SupplierId = supplierId;
        TenantId = tenantId;
    }

    public void AddItem(SubcontractingOrderItem item)
    {
        if (Status != SubcontractingOrderStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        _items.Add(item);
        RecalculateTotals();
    }

    public void AddSuppliedItem(SubcontractingOrderSuppliedItem item)
    {
        _suppliedItems.Add(item);
    }

    public void Submit()
    {
        if (Status != SubcontractingOrderStatus.Draft || !_items.Any())
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = SubcontractingOrderStatus.Open;
    }

    public void Cancel()
    {
        if (Status == SubcontractingOrderStatus.Cancelled)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        var heldReservation = ReservesRawMaterials;
        Status = SubcontractingOrderStatus.Cancelled;
        // Draft, Completed and Closed orders hold no reservation, so there is nothing to release.
        if (heldReservation)
            AddLocalEvent(new Events.SubcontractingOrderClosedOrCancelledEvent(Id, TenantId));
    }

    public void Close()
    {
        if (Status is not (SubcontractingOrderStatus.Open or SubcontractingOrderStatus.PartiallyReceived))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = SubcontractingOrderStatus.Closed;
        AddLocalEvent(new Events.SubcontractingOrderClosedOrCancelledEvent(Id, TenantId));
    }

    public void Reopen()
    {
        if (Status != SubcontractingOrderStatus.Closed)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        Status = PerReceived > 0
            ? (PerReceived >= 100m ? SubcontractingOrderStatus.Completed : SubcontractingOrderStatus.PartiallyReceived)
            : SubcontractingOrderStatus.Open;
    }

    /// <summary>Whether pending raw materials of this order count as reserved in Bin.</summary>
    public bool ReservesRawMaterials =>
        Status is SubcontractingOrderStatus.Open or SubcontractingOrderStatus.PartiallyReceived;

    /// <summary>Raw material qty Bin currently holds in reserve for a supplied row of this order.</summary>
    public decimal GetReservedRawMaterialQty(SubcontractingOrderSuppliedItem row)
        => ReservesRawMaterials
            ? CalculatePendingRawMaterialReserveQty(row.RequiredQty, row.TransferredQty, row.ConsumedQty)
            : 0m;

    /// <summary>
    /// Sets the warehouses raw materials move between. Per ERPNext validate_supplied_items: the
    /// reserve warehouse must differ from the supplier warehouse. A submitted order only accepts the
    /// supplier warehouse it lacks: without one it can neither send nor consume raw materials.
    /// </summary>
    public void SetWarehouses(Guid? supplierWarehouseId, Guid? reserveWarehouseId)
    {
        var fillsMissingSupplierWarehouse = IsMissingSupplierWarehouse && reserveWarehouseId == ReserveWarehouseId;
        if (Status != SubcontractingOrderStatus.Draft && !fillsMissingSupplierWarehouse)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);

        SupplierWarehouseId = supplierWarehouseId;
        ReserveWarehouseId = reserveWarehouseId;
        ValidateWarehousesDiffer();
    }

    private bool IsMissingSupplierWarehouse =>
        !SupplierWarehouseId.HasValue
        && Status is (SubcontractingOrderStatus.Open or SubcontractingOrderStatus.PartiallyReceived);

    public void ValidateWarehousesDiffer()
    {
        if (!SupplierWarehouseId.HasValue) return;

        if (ReserveWarehouseId == SupplierWarehouseId
            || _suppliedItems.Any(s => s.ReserveWarehouseId == SupplierWarehouseId))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", "Reserve Warehouse must be different from Supplier Warehouse.");
        }
    }

    public void MarkPartiallyReceived()
    {
        if (Status is not SubcontractingOrderStatus.Open)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        Status = SubcontractingOrderStatus.PartiallyReceived;
    }

    public void UpdateStatus()
    {
        if (Status is SubcontractingOrderStatus.Cancelled or SubcontractingOrderStatus.Closed or SubcontractingOrderStatus.Draft)
            return;

        if (PerReceived >= 100m)
            Status = SubcontractingOrderStatus.Completed;
        else if (PerReceived > 0m)
            Status = SubcontractingOrderStatus.PartiallyReceived;
        else
            Status = SubcontractingOrderStatus.Open;
    }

    /// <summary>
    /// Computes the raw material transfer status of this Subcontracting Order
    /// per ERPNext commit e9d264a6a4 (<c>get_transfer_status</c> in <c>subcontracting_order.py</c>):
    /// Returns <c>"Material Transferred"</c> only when every distinct raw material (<c>ItemId</c>) is fully supplied
    /// across all supplied item rows; returns <c>"Partial Material Transferred"</c> if any raw material is short while
    /// some material has been supplied; returns <c>"Open"</c> if no raw material has been supplied.
    /// </summary>
    public string GetMaterialTransferStatus(int precision = 4)
    {
        var requiredByRm = new Dictionary<Guid, decimal>();
        var suppliedByRm = new Dictionary<Guid, decimal>();

        foreach (var item in _suppliedItems)
        {
            requiredByRm[item.ItemId] = requiredByRm.GetValueOrDefault(item.ItemId, 0m) + item.RequiredQty;
            suppliedByRm[item.ItemId] = suppliedByRm.GetValueOrDefault(item.ItemId, 0m) + item.TransferredQty;
        }

        if (!suppliedByRm.Values.Any(q => q > 0m))
        {
            return "Open";
        }

        foreach (var (rmItemId, reqQty) in requiredByRm)
        {
            var supQty = suppliedByRm.GetValueOrDefault(rmItemId, 0m);
            if (Math.Round(supQty, precision, MidpointRounding.AwayFromZero) <
                Math.Round(reqQty, precision, MidpointRounding.AwayFromZero))
            {
                return "Partial Material Transferred";
            }
        }

        return "Material Transferred";
    }

    private void RecalculateTotals()
    {
        NetTotal = _items.Sum(i => i.Amount);
        GrandTotal = NetTotal;
    }

    /// <summary>
    /// Computes the remaining reserve quantity in the company's reserve warehouse for a supplied raw material row
    /// when closing or reopening a Subcontracting Order, deducting <c>Max(TransferredQty, ConsumedQty)</c> from
    /// <c>RequiredQty</c> so already-supplied raw materials are not double-deducted or double-reserved
    /// per ERPNext commit 42258d5660.
    /// </summary>
    public static decimal CalculatePendingRawMaterialReserveQty(
        decimal requiredQty,
        decimal transferredQty,
        decimal consumedQty)
    {
        return Math.Max(0m, requiredQty - Math.Max(transferredQty, consumedQty));
    }

    /// <summary>
    /// Pairs a Subcontracting Order finished-good item row with its service row by <c>PurchaseOrderItemId</c>
    /// (instead of positional row index) and updates the matched service row's quantity to
    /// <c>finishedGoodQty * conversionFactor</c> per ERPNext PR #67366 (<c>subcontracting_order.js: get_service_item</c>).
    /// Unmatched rows are left untouched.
    /// </summary>
    public static IReadOnlyList<SubcontractingServiceRowSpec> SyncServiceItemQuantityByPurchaseOrderItem(
        IReadOnlyList<SubcontractingServiceRowSpec>? serviceRows,
        Guid purchaseOrderItemId,
        decimal finishedGoodQty,
        int precision = 4)
    {
        if (serviceRows == null || serviceRows.Count == 0)
        {
            return Array.Empty<SubcontractingServiceRowSpec>();
        }

        var updated = new List<SubcontractingServiceRowSpec>(serviceRows.Count);
        var matchedOnce = false;
        foreach (var row in serviceRows)
        {
            if (!matchedOnce && purchaseOrderItemId != Guid.Empty && row.PurchaseOrderItemId == purchaseOrderItemId)
            {
                matchedOnce = true;
                var syncedQty = Math.Round(finishedGoodQty * row.ConversionFactor, precision, MidpointRounding.AwayFromZero);
                updated.Add(row with { Qty = syncedQty });
            }
            else
            {
                updated.Add(row);
            }
        }

        return updated;
    }

    /// <summary>
    /// Removes the service row paired to a deleted Subcontracting Order item row by <c>PurchaseOrderItemId</c>
    /// (instead of positional row index) per ERPNext PR #67366 (<c>before_items_remove</c>).
    /// When no matching service row exists, returns the original rows unchanged.
    /// </summary>
    public static IReadOnlyList<SubcontractingServiceRowSpec> RemoveServiceItemByPurchaseOrderItem(
        IReadOnlyList<SubcontractingServiceRowSpec>? serviceRows,
        Guid purchaseOrderItemId)
    {
        if (serviceRows == null || serviceRows.Count == 0)
        {
            return Array.Empty<SubcontractingServiceRowSpec>();
        }

        if (purchaseOrderItemId == Guid.Empty)
        {
            return serviceRows.ToList();
        }

        var remaining = new List<SubcontractingServiceRowSpec>(serviceRows.Count);
        var removedOnce = false;
        foreach (var row in serviceRows)
        {
            if (!removedOnce && row.PurchaseOrderItemId == purchaseOrderItemId)
            {
                removedOnce = true;
                continue;
            }
            remaining.Add(row);
        }

        return remaining;
    }
}

public sealed record SubcontractingServiceRowSpec(
    Guid RowId,
    Guid PurchaseOrderItemId,
    decimal Qty,
    decimal ConversionFactor);

/// <summary>Finished good item to be manufactured by subcontractor.</summary>
public class SubcontractingOrderItem : Entity<Guid>
{
    public Guid SubcontractingOrderId { get; set; }
    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public decimal Qty { get; set; }
    public decimal Rate { get; set; }
    /// <summary>Service cost per quantity converted to company currency (PR #59334 / commit ce3b63ae25).</summary>
    public decimal ServiceCostPerQty { get; set; }
    public decimal Amount => Qty * Rate;
    public decimal ReceivedQty { get; set; }

    /// <summary>
    /// Supplier's charge per unit in company currency. Orders without an explicit service cost
    /// carry it as the row rate.
    /// </summary>
    public decimal GetServiceCostPerQty(decimal exchangeRate)
        => ServiceCostPerQty != 0m ? ServiceCostPerQty : Rate * (exchangeRate > 0m ? exchangeRate : 1m);

    public Guid? BomId { get; set; }
    public Guid? WarehouseId { get; set; }
    public Guid? ProjectId { get; set; }

    protected SubcontractingOrderItem() { }
    public SubcontractingOrderItem(Guid id, Guid scoId, Guid itemId, string itemName, decimal qty, decimal rate, Guid? projectId = null, decimal serviceCostPerQty = 0m)
        : base(id)
    {
        SubcontractingOrderId = scoId; ItemId = itemId; ItemName = itemName; Qty = qty; Rate = rate; ProjectId = projectId; ServiceCostPerQty = serviceCostPerQty;
    }
}

/// <summary>Raw material supplied to subcontractor.</summary>
public class SubcontractingOrderSuppliedItem : Entity<Guid>
{
    public Guid SubcontractingOrderId { get; set; }

    /// <summary>
    /// Finished good row this material is for (ERPNext reference_name). Null on orders submitted
    /// before the link existed; those consume by the order-wide received ratio.
    /// </summary>
    public Guid? SubcontractingOrderItemId { get; set; }

    public Guid ItemId { get; set; }
    public string ItemName { get; set; } = null!;
    public decimal RequiredQty { get; set; }
    public decimal TransferredQty { get; set; }
    public decimal ConsumedQty { get; set; }
    public Guid? ReserveWarehouseId { get; set; }
    public Guid? ExpenseAccountId { get; set; }
    public Guid? CostCenterId { get; set; }

    /// <summary>Batch ID for batch-tracked supplied raw material (PR #61505).</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Guid? BatchId { get; set; }

    protected SubcontractingOrderSuppliedItem() { }
    public SubcontractingOrderSuppliedItem(Guid id, Guid scoId, Guid itemId, string itemName, decimal requiredQty)
        : base(id)
    {
        SubcontractingOrderId = scoId; ItemId = itemId; ItemName = itemName; RequiredQty = requiredQty;
    }
}
