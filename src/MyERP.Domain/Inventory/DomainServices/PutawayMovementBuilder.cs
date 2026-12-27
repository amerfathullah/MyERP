using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;

namespace MyERP.Inventory.DomainServices;

/// <summary>
/// The stock each voucher moves, in stock UOM and negative when it goes out, for
/// <see cref="PutawayService.ValidatePutawayCapacityAsync"/>.
/// Maps to the <c>get_stock_movements</c> methods of ERPNext's buying and selling controllers,
/// Stock Entry and Stock Reconciliation.
/// </summary>
public static class PutawayMovementBuilder
{
    public static List<PutawayStockMovement> For(StockEntry entry)
    {
        var movements = new List<PutawayStockMovement>();
        foreach (var row in entry.Items)
        {
            movements.Add(new PutawayStockMovement(row.ItemId, row.SourceWarehouseId, -row.StockQty));
            movements.Add(new PutawayStockMovement(row.ItemId, row.TargetWarehouseId, row.StockQty));
        }

        return movements;
    }

    public static List<PutawayStockMovement> For(StockReconciliation reconciliation) =>
        reconciliation.Items
            .Select(row => new PutawayStockMovement(row.ItemId, row.WarehouseId, row.QuantityDifference))
            .ToList();

    public static List<PutawayStockMovement> For(PurchaseReceipt receipt)
    {
        var movements = new List<PutawayStockMovement>();
        foreach (var row in receipt.Items)
        {
            AddBuyingRow(movements, row.ItemId, row.WarehouseId ?? receipt.WarehouseId, row.RejectedWarehouseId,
                row.FromWarehouseId, row.StockQty, row.RejectedStockQty, row.TotalReceivedStockQty,
                row.ReturnQtyFromRejectedWarehouse);
        }

        return movements;
    }

    public static List<PutawayStockMovement> For(PurchaseInvoice invoice)
    {
        var movements = new List<PutawayStockMovement>();
        if (!invoice.UpdateStock)
        {
            return movements;
        }

        foreach (var row in invoice.Items)
        {
            AddBuyingRow(movements, row.ItemId, row.WarehouseId ?? invoice.WarehouseId,
                row.RejectedWarehouseId ?? invoice.RejectedWarehouseId,
                row.FromWarehouseId, row.StockQty, row.RejectedStockQty, row.TotalReceivedStockQty,
                returnFromRejected: false);
        }

        return movements;
    }

    public static List<PutawayStockMovement> For(SubcontractingReceipt receipt)
    {
        var movements = new List<PutawayStockMovement>();
        foreach (var row in receipt.Items)
        {
            movements.Add(new PutawayStockMovement(row.ItemId, row.WarehouseId ?? receipt.WarehouseId, row.Qty));
            if (!receipt.IsReturn && row.RejectedQty > 0m)
            {
                movements.Add(new PutawayStockMovement(row.ItemId, row.RejectedWarehouseId, row.RejectedQty));
            }
        }

        return movements;
    }

    /// <summary>
    /// Stock a sales return brings back. A Product Bundle is virtual, so its components are what
    /// takes up space.
    /// </summary>
    public static async Task<List<PutawayStockMovement>> ForSalesReturnAsync(
        IEnumerable<SalesReturnRow> rows,
        ProductBundleDecompositionService bundleService)
    {
        var rowList = rows.ToList();
        var bundleItemIds = await bundleService.GetBundleItemIdsAsync(
            rowList.Select(r => r.ItemId).Distinct(), isReturn: true);

        var movements = new List<PutawayStockMovement>();
        foreach (var row in rowList)
        {
            if (!bundleItemIds.Contains(row.ItemId))
            {
                movements.Add(new PutawayStockMovement(row.ItemId, row.WarehouseId, Math.Abs(row.StockQty)));
                continue;
            }

            var components = await bundleService.DecomposeAsync(
                row.ItemId, Math.Abs(row.Quantity), 0m, isReturn: true, productBundleId: row.ProductBundleId);
            movements.AddRange(components.Select(c =>
                new PutawayStockMovement(c.ComponentItemId, row.WarehouseId, Math.Abs(c.Qty))));
        }

        return movements;
    }

    private static void AddBuyingRow(
        List<PutawayStockMovement> movements,
        Guid itemId,
        Guid? acceptedWarehouseId,
        Guid? rejectedWarehouseId,
        Guid? fromWarehouseId,
        decimal acceptedStockQty,
        decimal rejectedStockQty,
        decimal receivedStockQty,
        bool returnFromRejected)
    {
        movements.Add(new PutawayStockMovement(
            itemId, returnFromRejected ? rejectedWarehouseId ?? acceptedWarehouseId : acceptedWarehouseId, acceptedStockQty));

        // Rejected goods left in the transit warehouse never move
        var rejectedStaysInTransit = fromWarehouseId.HasValue && rejectedWarehouseId == fromWarehouseId;
        if (rejectedStockQty != 0m && !rejectedStaysInTransit)
        {
            movements.Add(new PutawayStockMovement(itemId, rejectedWarehouseId, rejectedStockQty));
        }

        if (fromWarehouseId.HasValue)
        {
            movements.Add(new PutawayStockMovement(
                itemId, fromWarehouseId, -(rejectedStaysInTransit ? acceptedStockQty : receivedStockQty)));
        }
    }
}

public sealed record SalesReturnRow(
    Guid ItemId,
    Guid? WarehouseId,
    decimal Quantity,
    decimal StockQty,
    Guid? ProductBundleId = null);
