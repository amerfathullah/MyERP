using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using MyERP.Core;
using Volo.Abp;
using Volo.Abp.Domain.Entities.Auditing;
using Volo.Abp.MultiTenancy;

namespace MyERP.Inventory.Entities;

/// <summary>
/// Pick List — warehouse picking document for SO→DN fulfillment or MR→SE transfer.
/// Supports partial transfers (transferred_qty per row, multi-SE support).
/// Maps to ERPNext stock/doctype/pick_list.
/// </summary>
public class PickList : FullAuditedAggregateRoot<Guid>, IMultiTenant
{
    public Guid? TenantId { get; set; }
    public Guid CompanyId { get; set; }

    public string? PickListNumber { get; set; }

    /// <summary>Purpose: Delivery, Material Transfer, Material Transfer for Manufacture.</summary>
    public string Purpose { get; set; } = "Delivery";

    /// <summary>Parent Sales Order (for Delivery purpose).</summary>
    public Guid? SalesOrderId { get; set; }

    /// <summary>Parent Material Request (for Transfer purpose).</summary>
    public Guid? MaterialRequestId { get; set; }

    /// <summary>Parent Work Order (for Manufacture purpose).</summary>
    public Guid? WorkOrderId { get; set; }

    /// <summary>Customer for the pick list (used when creating DN without SO reference).</summary>
    public Guid? CustomerId { get; set; }

    /// <summary>
    /// When true, item picking locations are specified manually and auto-allocation does not overwrite them.
    /// Per ERPNext PR #59170 / commit 4bbd07944d.
    /// </summary>
    public bool PickManually { get; set; }

    public DocumentStatus Status { get; private set; } = DocumentStatus.Draft;

    private readonly List<PickListItem> _items = new();
    public IReadOnlyList<PickListItem> Items => _items.AsReadOnly();

    protected PickList() { }

    public PickList(Guid id, Guid companyId, string purpose, Guid? tenantId = null) : base(id)
    {
        CompanyId = companyId;
        Purpose = purpose;
        TenantId = tenantId;
    }

    public void AddItem(Guid itemId, Guid warehouseId, decimal qty,
        decimal stockQty = 0, string? itemName = null, Guid? batchId = null,
        Guid? productBundleItemId = null, Guid? sourceDocumentItemId = null,
        Guid? serialAndBatchBundleId = null, string? uom = null, decimal conversionFactor = 1m,
        string? stockUom = null)
    {
        if (Status != DocumentStatus.Draft)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        var item = new PickListItem(Guid.NewGuid(), Id, itemId, warehouseId, qty, stockQty, itemName, batchId, productBundleItemId, serialAndBatchBundleId, uom, conversionFactor, stockUom);
        if (sourceDocumentItemId.HasValue)
            item.SourceDocumentItemId = sourceDocumentItemId.Value;
        _items.Add(item);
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
        if (Status != DocumentStatus.Submitted)
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition);
        // Cannot cancel if any item has been transferred, delivered, or has active stock reservations
        if (_items.Any(i => i.TransferredQty > 0 || i.DeliveredQty > 0 || i.StockReservedQty > 0))
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("detail", "Cannot cancel: items already transferred, delivered, or reserved. Cancel reservations first.");
        Status = DocumentStatus.Cancelled;
    }

    /// <summary>Check if all items are fully transferred.</summary>
    public bool IsFullyTransferred => _items.Count > 0 && _items.All(i => i.TransferredQty >= i.Qty);

    /// <summary>Check if partially transferred.</summary>
    public bool IsPartiallyTransferred => _items.Any(i => i.TransferredQty > 0) && !IsFullyTransferred;

    /// <summary>Delivery percentage across items (for Delivery purpose).</summary>
    public decimal PerDelivered => _items.Count == 0 ? 0 :
        Math.Min(100m, Math.Round(_items.Sum(i => Math.Min(i.Qty, i.DeliveredQty)) / _items.Sum(i => i.Qty) * 100m, 2));

    /// <summary>Check if all items are fully delivered.</summary>
    public bool IsFullyDelivered => _items.Count > 0 && _items.All(i => i.DeliveredQty >= i.Qty);

    /// <summary>Check if partially delivered.</summary>
    public bool IsPartiallyDelivered => _items.Any(i => i.DeliveredQty > 0) && !IsFullyDelivered;

    /// <summary>Delivery status: Not Delivered, Partly Delivered, Fully Delivered (for Delivery purpose).</summary>
    public string DeliveryStatus => IsFullyDelivered ? "Fully Delivered" : (IsPartiallyDelivered ? "Partly Delivered" : "Not Delivered");
}

public class PickListItem : FullAuditedEntity<Guid>
{
    public Guid PickListId { get; set; }
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public Guid WarehouseId { get; set; }
    public Guid? BatchId { get; set; }

    public decimal Qty { get; set; }
    public string? Uom { get; set; }
    public decimal ConversionFactor { get; set; } = 1m;
    public decimal StockQty { get; set; }

    /// <summary>Stock UOM of the item (per ERPNext PR #65210 / commit e8c9d1948f).</summary>
    [NotMapped]
    public string? StockUom { get; set; }

    /// <summary>Qty already transferred to Stock Entry (supports partial).</summary>
    public decimal TransferredQty { get; set; }

    /// <summary>Qty already delivered via Delivery Note / Sales Invoice (supports partial & product bundles).</summary>
    public decimal DeliveredQty { get; set; }

    /// <summary>Qty reserved via Stock Reservation Entry from this Pick List (supports product bundles and standard items, per ERPNext PR #59134).</summary>
    public decimal StockReservedQty { get; set; }

    /// <summary>Link to parent product bundle item or packed item ID if this picked item is a bundle component.</summary>
    public Guid? ProductBundleItemId { get; set; }

    /// <summary>Link to Serial and Batch Bundle (if item has batch/serial tracking). Per ERPNext PR #60301.</summary>
    public Guid? SerialAndBatchBundleId { get; set; }

    /// <summary>Pending = Qty - TransferredQty (for next SE creation).</summary>
    public decimal PendingQty => Qty - TransferredQty;

    /// <summary>Source document row link (SO Item, MR Item).</summary>
    public Guid? SourceDocumentItemId { get; set; }

    protected PickListItem() { }

    public PickListItem(Guid id, Guid pickListId, Guid itemId, Guid warehouseId,
        decimal qty, decimal stockQty, string? itemName, Guid? batchId, Guid? productBundleItemId = null,
        Guid? serialAndBatchBundleId = null, string? uom = null, decimal conversionFactor = 1m,
        string? stockUom = null) : base(id)
    {
        PickListId = pickListId;
        ItemId = itemId;
        WarehouseId = warehouseId;
        Qty = qty;
        Uom = uom;
        ConversionFactor = conversionFactor > 0 ? conversionFactor : 1m;
        StockQty = stockQty > 0 ? stockQty : Math.Round(qty * ConversionFactor, 4);
        ItemName = itemName;
        BatchId = batchId;
        ProductBundleItemId = productBundleItemId;
        SerialAndBatchBundleId = serialAndBatchBundleId;
        StockUom = stockUom ?? uom;
    }

    public void RecordTransfer(decimal qty)
    {
        if (qty <= 0) throw new ArgumentException("Qty must be positive.");
        if (TransferredQty + qty > Qty)
            throw new BusinessException(MyERPDomainErrorCodes.InsufficientStock)
                .WithData("pending", PendingQty).WithData("requested", qty);
        TransferredQty += qty;
    }

    public void RecordDelivery(decimal qty)
    {
        if (qty <= 0) throw new ArgumentException("Qty must be positive.");
        DeliveredQty += qty;
    }

    public void RevertDelivery(decimal qty)
    {
        if (qty <= 0) throw new ArgumentException("Qty must be positive.");
        DeliveredQty = Math.Max(0, DeliveredQty - qty);
    }

    public void SetStockReservedQty(decimal qty)
    {
        if (qty < 0) throw new ArgumentException("Reserved qty cannot be negative.");
        StockReservedQty = qty;
    }

    /// <summary>
    /// Preserves <c>use_serial_batch_fields</c> when mapping a Pick List location row onto a downstream
    /// Delivery Note or Stock Entry item and exposes the Pick List's Work Order as the reserved-serial
    /// source voucher per ERPNext PR #63189 (<c>pick_list/mapper.py: update_common_item_properties</c> &amp;
    /// <c>serial_and_batch_bundle.py: get_reserved_voucher_details</c>).
    /// </summary>
    public static (bool UseSerialBatchFields, Guid? ReservedWorkOrderId) ResolveMappedItemSerialBatchSettings(
        bool locationUseSerialBatchFields,
        Guid? pickListWorkOrderId)
    {
        var woId = pickListWorkOrderId.HasValue && pickListWorkOrderId.Value != Guid.Empty
            ? pickListWorkOrderId
            : null;
        return (locationUseSerialBatchFields, woId);
    }
}
