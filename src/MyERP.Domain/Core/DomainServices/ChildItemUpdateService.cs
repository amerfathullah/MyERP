using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Volo.Abp;
using Volo.Abp.Domain.Services;

namespace MyERP.Core.DomainServices;

/// <summary>
/// Child Item Update Service — validates child item deletion and updates on orders and quotations.
/// Per ERPNext validate_child_on_delete() (gotcha #6206):
/// - Sales Order item: cannot delete if delivered_qty > 0, work_order_qty > 0, or billed_qty > 0.
/// - Purchase Order item: cannot delete if received_qty > 0 or billed_qty > 0.
/// - Quotation item: cannot delete if already converted to an ordered Sales Order item.
/// </summary>
public class ChildItemUpdateService : DomainService
{
    /// <summary>
    /// Validates whether a Sales Order child row can be deleted or removed.
    /// Throws BusinessException if the item has already been partially delivered, returned, ordered on a Purchase Order, or billed
    /// (per ERPNext commits a4819db4f9, 14a3847119, 01c271e467, 11bdd53d53).
    /// </summary>
    public void ValidateSalesOrderItemDeletion(
        SalesOrderItem item,
        bool hasKeptStockReservation = false,
        string? linkedPurchaseOrderNumber = null)
    {
        if (item.IsClosed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot delete Sales Order item '{item.Description}' because it is closed. Reopen the row first.");
        }

        if (hasKeptStockReservation)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot delete Sales Order item '{item.Description}' because stock is reserved. Unreserve stock before deleting the item.");
        }

        if (!string.IsNullOrWhiteSpace(linkedPurchaseOrderNumber))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail",
                    $"Cannot delete Sales Order item '{item.Description}' which is already ordered on Purchase Order {linkedPurchaseOrderNumber}.");
        }

        if (item.DeliveredQty > 0 || item.ReturnedQty > 0)
        {
            var detail = item.DeliveredQty > 0
                ? $"Cannot delete Sales Order item '{item.Description}' — {item.DeliveredQty} units have already been delivered."
                : $"Cannot delete Sales Order item '{item.Description}' which has already been delivered.";
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", detail);
        }

        if (item.BilledQty > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot delete Sales Order item '{item.Description}' — {item.BilledQty} units have already been billed.");
        }
    }

    /// <summary>
    /// Validates whether a Purchase Order child row can be deleted or removed.
    /// Throws BusinessException if the item has already been partially received, returned, or billed,
    /// is closed, or is linked by an inter-company Sales Order (ERPNext PR #66992 &amp; commit a4819db4f9).
    /// </summary>
    public void ValidatePurchaseOrderItemDeletion(
        PurchaseOrderItem item,
        string? linkedInterCompanySalesOrderNumber = null,
        bool hasReturnedReceipt = false)
    {
        if (item.IsClosed)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot delete Purchase Order item '{item.Description}' because it is closed. Reopen the row first.");
        }

        if (!string.IsNullOrWhiteSpace(linkedInterCompanySalesOrderNumber))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail",
                    $"Cannot delete Purchase Order item '{item.Description}' which is already ordered on Sales Order {linkedInterCompanySalesOrderNumber}.");
        }

        if (item.ReceivedQty > 0 || hasReturnedReceipt || item.FirstReceiptDate.HasValue)
        {
            var detail = item.ReceivedQty > 0
                ? $"Cannot delete Purchase Order item '{item.Description}' — {item.ReceivedQty} units have already been received."
                : $"Cannot delete Purchase Order item '{item.Description}' which has already been received.";
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", detail);
        }

        if (item.BilledQty > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot delete Purchase Order item '{item.Description}' — {item.BilledQty} units have already been billed.");
        }
    }

    /// <summary>
    /// Validates whether a Sales Order child row can be modified.
    /// Per ERPNext PR #58609: closed rows cannot be modified without reopening first.
    /// </summary>
    public void ValidateSalesOrderItemUpdate(SalesOrderItem item, decimal newQty, decimal newRate)
    {
        if (item.IsClosed && (item.Quantity != newQty || item.UnitPrice != newRate))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot modify Sales Order item '{item.Description}' because it is closed. Reopen the row first.");
        }
    }

    /// <summary>
    /// Validates whether a Purchase Order child row can be modified.
    /// Per ERPNext PR #58609: closed rows cannot be modified without reopening first.
    /// </summary>
    public void ValidatePurchaseOrderItemUpdate(PurchaseOrderItem item, decimal newQty, decimal newRate)
    {
        if (item.IsClosed && (item.Quantity != newQty || item.UnitPrice != newRate))
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot modify Purchase Order item '{item.Description}' because it is closed. Reopen the row first.");
        }
    }

    /// <summary>
    /// Validates requested quantity and conversion factor against already delivered and reserved quantity in stock UOM (per ERPNext PR #58603 &amp; PR #61634).
    /// </summary>
    public void ValidateSalesOrderItemStockQty(SalesOrderItem item, decimal newQty, decimal? newConversionFactor = null, decimal stockReservedQty = 0m)
    {
        var factor = newConversionFactor.HasValue && newConversionFactor.Value > 0 ? newConversionFactor.Value : item.ConversionFactor;
        var requestedStockQty = newQty * factor;
        var deliveredStockQty = item.DeliveredQty * item.ConversionFactor;

        if (requestedStockQty < deliveredStockQty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot set quantity less than delivered quantity ({deliveredStockQty} in stock UOM).");
        }

        if (stockReservedQty > 0 && requestedStockQty < deliveredStockQty + stockReservedQty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot set quantity less than delivered and reserved quantity ({deliveredStockQty + stockReservedQty} in stock UOM). Unreserve stock before reducing the quantity.");
        }
    }

    /// <summary>
    /// Validates requested quantity and conversion factor against already received quantity in stock UOM (per ERPNext PR #58603).
    /// </summary>
    public void ValidatePurchaseOrderItemStockQty(PurchaseOrderItem item, decimal newQty, decimal? newConversionFactor = null)
    {
        var factor = newConversionFactor.HasValue && newConversionFactor.Value > 0 ? newConversionFactor.Value : item.ConversionFactor;
        var requestedStockQty = newQty * factor;
        var receivedStockQty = item.ReceivedQty * item.ConversionFactor;

        if (requestedStockQty < receivedStockQty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot set quantity less than received quantity ({receivedStockQty} in stock UOM).");
        }
    }

    /// <summary>
    /// Validates whether a Quotation child row can be modified.
    /// Per ERPNext commit c755e24731 / PR #58603: rate cannot be changed once ordered.
    /// </summary>
    public void ValidateQuotationItemUpdate(QuotationItem item, decimal newQty, decimal newRate)
    {
        if (item.OrderedQty > 0 && item.UnitPrice != newRate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot change rate for item '{item.Description}' as it is already ordered.");
        }
    }

    /// <summary>
    /// Validates requested quantity and conversion factor against already ordered quantity in stock UOM (per ERPNext commit c755e24731 / PR #58603).
    /// </summary>
    public void ValidateQuotationItemStockQty(QuotationItem item, decimal newQty, decimal? newConversionFactor = null)
    {
        var factor = newConversionFactor.HasValue && newConversionFactor.Value > 0 ? newConversionFactor.Value : item.ConversionFactor;
        var requestedStockQty = newQty * factor;
        var orderedStockQty = item.OrderedQty;

        if (requestedStockQty < orderedStockQty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot set quantity less than ordered quantity ({orderedStockQty} in stock UOM).");
        }
    }

    /// <summary>
    /// Validates whether a Quotation child row can be deleted or removed.
    /// </summary>
    public void ValidateQuotationItemDeletion(QuotationItem item, bool isOrdered)
    {
        if (isOrdered || item.OrderedQty > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot delete Quotation item '{item.Description}' — quotation has already been converted to an order.");
        }
    }

    public void ValidateQuotationItemDeletion(QuotationItem item) => ValidateQuotationItemDeletion(item, item.OrderedQty > 0);

    /// <summary>
    /// Validates whether a Supplier Quotation child row can be deleted or removed.
    /// Per ERPNext: cannot delete if already ordered.
    /// </summary>
    public void ValidateSupplierQuotationItemDeletion(SupplierQuotationItem item)
    {
        if (item.OrderedQty > 0)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot delete Supplier Quotation item '{item.ItemName}' — quotation has already been ordered ({item.OrderedQty} in stock UOM).");
        }
    }

    /// <summary>
    /// Validates whether a Supplier Quotation child row can be modified.
    /// Per ERPNext commit c755e24731 / PR #58603: rate cannot be changed once ordered.
    /// </summary>
    public void ValidateSupplierQuotationItemUpdate(SupplierQuotationItem item, decimal newQty, decimal newRate)
    {
        if (item.OrderedQty > 0 && item.Rate != newRate)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot change rate for item '{item.ItemName}' as it is already ordered.");
        }
    }

    /// <summary>
    /// Validates requested quantity and conversion factor against already ordered quantity in stock UOM (per ERPNext commit c755e24731 / PR #58603).
    /// </summary>
    public void ValidateSupplierQuotationItemStockQty(SupplierQuotationItem item, decimal newQty, decimal? newConversionFactor = null)
    {
        var factor = newConversionFactor.HasValue && newConversionFactor.Value > 0 ? newConversionFactor.Value : item.ConversionFactor;
        var requestedStockQty = newQty * factor;
        var orderedStockQty = item.OrderedQty;

        if (requestedStockQty < orderedStockQty)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", $"Cannot set quantity less than ordered quantity ({orderedStockQty} in stock UOM).");
        }
    }

    /// <summary>
    /// Validates whether an order's document status permits post-submit item updates.
    /// Per ERPNext PR #59832 (commit 008fb0c12e):
    /// - Rejects Draft and Cancelled ("Only submitted orders can have items updated. Use Edit for draft orders.").
    /// - Rejects Closed and OnHold ("Cannot update items on a Closed/OnHold order.").
    /// </summary>
    public void ValidateOrderStatusForItemUpdate(DocumentStatus status, string orderType, string? orderNumber = null)
    {
        if (status == DocumentStatus.Draft || status == DocumentStatus.Cancelled)
        {
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", orderType)
                .WithData("status", status.ToString())
                .WithData("detail", "Only submitted orders can have items updated. Use Edit for draft orders.");
        }

        if (status == DocumentStatus.Closed)
        {
            var refLabel = string.IsNullOrWhiteSpace(orderNumber) ? orderType : $"{orderType} {orderNumber}";
            throw new BusinessException(MyERPDomainErrorCodes.InvalidStatusTransition)
                .WithData("documentType", orderType)
                .WithData("status", status.ToString())
                .WithData("detail", $"Cannot update items on {refLabel} because it is {status}.");
        }
    }

    /// <summary>
    /// Validates that UOM and conversion factor are not changed after an order item has already been
    /// partially or fully fulfilled (received on Purchase Order or delivered on Sales Order).
    /// Per ERPNext PR #59832 (commit 008fb0c12e) &amp; PR #73141 (<c>child_item_update.py</c>):
    /// - Blocks UOM or conversion factor changes once fulfilled, EXCEPT when
    ///   <paramref name="allowEditStockQty"/> is true on a Purchase Order and UOM itself is unchanged
    ///   (in which case <paramref name="newQty"/>, when supplied, must cover <paramref name="fulfilledQty"/>).
    /// </summary>
    public void ValidateUomUnchangedAfterFulfilment(
        string itemDescription,
        decimal fulfilledQty,
        string currentUom,
        string? newUom,
        decimal currentConversionFactor,
        decimal? newConversionFactor,
        bool hasKeptStockReservation = false,
        bool allowEditStockQty = false,
        decimal? newQty = null)
    {
        var uomChanged = !string.IsNullOrWhiteSpace(newUom)
            && !string.Equals(currentUom, newUom, StringComparison.OrdinalIgnoreCase);

        var factorChanged = newConversionFactor.HasValue
            && newConversionFactor.Value > 0
            && newConversionFactor.Value != currentConversionFactor;

        if ((uomChanged || factorChanged) && hasKeptStockReservation)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("item", itemDescription)
                .WithData("detail", $"Cannot change the UOM or conversion factor of Item '{itemDescription}' while stock is reserved. Unreserve stock first.");
        }

        if (fulfilledQty <= 0)
            return;

        if (!uomChanged && allowEditStockQty)
        {
            if (newQty.HasValue && newQty.Value < fulfilledQty)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("item", itemDescription)
                    .WithData("fulfilledQty", fulfilledQty)
                    .WithData("requestedQty", newQty.Value)
                    .WithData("detail", $"Cannot set quantity less than received quantity ({fulfilledQty}).");
            }
            return;
        }

        if (uomChanged || factorChanged)
        {
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("item", itemDescription)
                .WithData("fulfilledQty", fulfilledQty)
                .WithData("detail", $"Cannot change the UOM or conversion factor of Item '{itemDescription}' after part of it was received or delivered.");
        }
    }

    /// <summary>
    /// Resolves the Purchase Order number of any non-cancelled (Draft or Submitted) Purchase Order row
    /// that links to a Sales Order row directly (<c>SalesOrderItemId</c>) or through one of its Product Bundle
    /// packed rows (<c>SalesOrderPackedItemId</c>) per ERPNext commits 0fda60d8c7 and 14a3847119.
    /// </summary>
    public static string? ResolveLinkedPurchaseOrderNumberForSalesOrderRow(
        Guid salesOrderId,
        Guid salesOrderItemId,
        IReadOnlyCollection<Guid>? packedItemIds,
        IEnumerable<(Guid PurchaseOrderId, string PurchaseOrderNumber, DocumentStatus Status, Guid? SalesOrderId, Guid? SalesOrderItemId, Guid? SalesOrderPackedItemId)> purchaseOrderRows)
    {
        if (purchaseOrderRows == null)
        {
            return null;
        }

        var packedSet = packedItemIds != null && packedItemIds.Count > 0
            ? packedItemIds.ToHashSet()
            : null;

        foreach (var row in purchaseOrderRows)
        {
            if (row.Status == DocumentStatus.Cancelled)
            {
                continue;
            }

            if (row.SalesOrderId.HasValue && row.SalesOrderId.Value != salesOrderId)
            {
                continue;
            }

            if (row.SalesOrderItemId == salesOrderItemId)
            {
                return row.PurchaseOrderNumber;
            }

            if (packedSet != null &&
                row.SalesOrderPackedItemId.HasValue &&
                packedSet.Contains(row.SalesOrderPackedItemId.Value))
            {
                return row.PurchaseOrderNumber;
            }
        }

        return null;
    }

    /// <summary>
    /// Validates that every item row ID referenced in an Update Items request belongs to the target order.
    /// Per ERPNext PR #69227 (<c>child_item_update.py: _validate_rows_belong_to_parent</c>).
    /// </summary>
    public void ValidateRowsBelongToParent(
        IEnumerable<Guid> existingRowIds,
        IEnumerable<Guid>? requestedRowIds,
        string parentDocType,
        string parentOrderNumber)
    {
        if (requestedRowIds == null)
            return;

        var validRowIds = existingRowIds.ToHashSet();
        foreach (var rowId in requestedRowIds)
        {
            if (rowId != Guid.Empty && !validRowIds.Contains(rowId))
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("rowId", rowId)
                    .WithData("detail", $"Item row {rowId} does not belong to {parentDocType} {parentOrderNumber}.");
            }
        }
    }

    /// <summary>
    /// Builds the bin refresh plan for child rows deleted during Update Items per ERPNext PR #67448
    /// (<c>child_item_update.py: update_bin_on_delete</c>):
    /// - Skips Quotation / Supplier Quotation.
    /// - For Sales Order: schedules parent <c>UpdateReservedQty</c> for all deleted row IDs so Product Bundle
    ///   component bins are refreshed alongside regular item bins.
    /// - For Purchase Order: schedules parent <c>UpdateOrderedQty</c> for all deleted row IDs and groups
    ///   linked Material Request item IDs by Material Request ID so each request refreshes <c>requested_qty</c>
    ///   in the request's own warehouse (even when the PO row's warehouse changed).
    /// </summary>
    public static DeletedRowBinRefreshPlan BuildDeletedRowBinRefreshPlan(
        string parentDocType,
        IEnumerable<DeletedOrderItemBinInput>? deletedRows)
    {
        if (deletedRows == null
            || string.Equals(parentDocType, "Quotation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parentDocType, "Supplier Quotation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parentDocType, "SupplierQuotation", StringComparison.OrdinalIgnoreCase))
        {
            return DeletedRowBinRefreshPlan.Empty;
        }

        var rows = deletedRows.Where(r => r.RowId != Guid.Empty).ToList();
        if (rows.Count == 0)
        {
            return DeletedRowBinRefreshPlan.Empty;
        }

        var rowIds = rows.Select(r => r.RowId).Distinct().ToList();
        if (string.Equals(parentDocType, "Sales Order", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parentDocType, "SalesOrder", StringComparison.OrdinalIgnoreCase))
        {
            return new DeletedRowBinRefreshPlan(
                rowIds,
                Array.Empty<Guid>(),
                new Dictionary<Guid, IReadOnlyList<Guid>>());
        }

        var requestItems = new Dictionary<Guid, List<Guid>>();
        foreach (var row in rows)
        {
            if (row.MaterialRequestId.HasValue
                && row.MaterialRequestId.Value != Guid.Empty
                && row.MaterialRequestItemId.HasValue
                && row.MaterialRequestItemId.Value != Guid.Empty)
            {
                if (!requestItems.TryGetValue(row.MaterialRequestId.Value, out var items))
                {
                    items = new List<Guid>();
                    requestItems[row.MaterialRequestId.Value] = items;
                }

                if (!items.Contains(row.MaterialRequestItemId.Value))
                {
                    items.Add(row.MaterialRequestItemId.Value);
                }
            }
        }

        return new DeletedRowBinRefreshPlan(
            Array.Empty<Guid>(),
            rowIds,
            requestItems.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<Guid>)kv.Value));
    }

    /// <summary>
    /// Validates that newly added rows during post-submit Update Items satisfy the order's item-type rule
    /// (ERPNext PR #70555 / <c>child_item_update.py:_validate_new_item_types</c>):
    /// added rows on Sales Order / Quotation must have <c>IsSalesItem == true</c>, while added rows
    /// on Purchase Order / Supplier Quotation must have <c>IsPurchaseItem == true</c>.
    /// Existing rows (with a non-empty <c>ExistingRowId</c>) are untouched.
    /// </summary>
    public static void ValidateNewItemTypes(
        string parentDocType,
        IEnumerable<UpdateItemRowTypeInput> rows)
    {
        Check.NotNullOrWhiteSpace(parentDocType, nameof(parentDocType));
        if (rows == null)
        {
            return;
        }

        var isSelling = string.Equals(parentDocType, "Sales Order", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parentDocType, "SalesOrder", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parentDocType, "Quotation", StringComparison.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            if (row.ExistingRowId.HasValue && row.ExistingRowId.Value != Guid.Empty)
            {
                continue;
            }

            if (isSelling && !row.IsSalesItem)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("itemCode", row.ItemCode)
                    .WithData("detail", $"Item {row.ItemCode} must be a sales item.");
            }

            if (!isSelling && !row.IsPurchaseItem)
            {
                throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                    .WithData("itemCode", row.ItemCode)
                    .WithData("detail", $"Item {row.ItemCode} must be a purchase item.");
            }
        }
    }

    /// <summary>
    /// Resolves <c>Rate</c> and <c>PriceListRate</c> for a newly added order child item during
    /// post-submit Update Items per ERPNext PR #70564 (<c>child_item_update.py: set_order_defaults</c>):
    /// when the caller omits <paramref name="providedRate"/> (<c>null</c>), prices the row from
    /// <paramref name="fetchedPriceListRate"/> (rounded to <paramref name="precision"/>) for both
    /// <c>PriceListRate</c> and <c>Rate</c>; when <paramref name="providedRate"/> is supplied
    /// (including <c>0</c>), preserves the caller's values.
    /// </summary>
    public static ResolvedOrderChildItemRates ResolveNewOrderChildItemRates(
        decimal? providedRate,
        decimal? providedPriceListRate,
        decimal fetchedPriceListRate,
        int precision = 2)
    {
        if (!providedRate.HasValue)
        {
            var rounded = Math.Round(fetchedPriceListRate, precision, MidpointRounding.AwayFromZero);
            return new ResolvedOrderChildItemRates(Rate: rounded, PriceListRate: rounded);
        }

        return new ResolvedOrderChildItemRates(
            Rate: providedRate.Value,
            PriceListRate: providedPriceListRate ?? 0m);
    }
}

/// <summary>Resolved rate pair for a newly added order child item (ERPNext PR #70564).</summary>
public readonly record struct ResolvedOrderChildItemRates(
    decimal Rate,
    decimal PriceListRate);

public readonly record struct UpdateItemRowTypeInput(
    Guid? ExistingRowId,
    string ItemCode,
    bool IsSalesItem,
    bool IsPurchaseItem);

public readonly record struct DeletedOrderItemBinInput(
    Guid RowId,
    Guid? MaterialRequestId = null,
    Guid? MaterialRequestItemId = null);

public sealed record DeletedRowBinRefreshPlan(
    IReadOnlyList<Guid> SalesOrderRowIdsForReservedQty,
    IReadOnlyList<Guid> PurchaseOrderRowIdsForOrderedQty,
    IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> MaterialRequestItemIdsByRequestId)
{
    public static DeletedRowBinRefreshPlan Empty { get; } = new(
        Array.Empty<Guid>(),
        Array.Empty<Guid>(),
        new Dictionary<Guid, IReadOnlyList<Guid>>());
}
