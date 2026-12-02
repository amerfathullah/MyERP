using System;
using System.Linq;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 52: FK-based drop-ship delivery cascade from PurchaseOrder to
/// linked SalesOrder items (preventing cross-order clobbering and removing brittle note-string dependency).
/// </summary>
public class UpstreamBatch52ParityTests
{
    [Fact]
    public void DropShip_ApplyDeliveryToSalesOrders_UpdatesOnlyFkLinkedSalesOrderRowWithoutClobberingOthers()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 12, 1);

        // Two separate Sales Orders for the same drop-ship supplier and item
        var so1 = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-0001", today);
        so1.AddItem(itemId, "Widget", 20m, 10m, 0m, "Unit");
        so1.Items[0].DeliveredBySupplier = true;
        so1.Items[0].SupplierId = supplierId;
        so1.Items[0].ConversionFactor = 1m;
        so1.Submit();

        var so2 = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-0002", today);
        so2.AddItem(itemId, "Widget", 20m, 10m, 0m, "Unit");
        so2.Items[0].DeliveredBySupplier = true;
        so2.Items[0].SupplierId = supplierId;
        so2.Items[0].ConversionFactor = 1m;
        so2.Submit();

        // PO linked via SalesOrderId + SalesOrderItemId ONLY to so1 (with custom Notes, no magic string!)
        var po = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-0001", today)
        {
            Notes = "Urgent direct shipment",
        };
        var poItem = po.AddItem(itemId, "Widget Box", 10m, 15m, 0m, "Box", deliveredBySupplier: true);
        poItem.ConversionFactor = 2m; // 1 Box = 2 Units
        poItem.SalesOrderId = so1.Id;
        poItem.SalesOrderItemId = so1.Items[0].Id;
        po.Submit();
        poItem.ReceivedQty = 6m; // 6 Boxes = 12 Units delivered

        var updated = PurchaseOrderAppService.ApplyDropShipDeliveryToSalesOrders(po, new[] { so1, so2 });

        updated.Count.ShouldBe(1);
        updated[0].Id.ShouldBe(so1.Id);
        so1.Items[0].DeliveredQty.ShouldBe(12m);
        so2.Items[0].DeliveredQty.ShouldBe(0m);
    }

    [Fact]
    public void DropShip_ApplyDeliveryToSalesOrders_PreservesLegacyNoteFallbackWhenFksAbsent()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 12, 1);

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-LEGACY", today);
        so.AddItem(itemId, "Legacy Item", 10m, 10m, 0m, "Unit");
        so.Items[0].DeliveredBySupplier = true;
        so.Items[0].SupplierId = supplierId;
        so.Submit();

        var po = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-LEGACY", today)
        {
            Notes = "Drop-ship order for SO-LEGACY",
        };
        var poItem = po.AddItem(itemId, "Legacy Item", 10m, 8m, 0m, "Unit", deliveredBySupplier: true);
        po.Submit();
        poItem.ReceivedQty = 5m;

        var updated = PurchaseOrderAppService.ApplyDropShipDeliveryToSalesOrders(po, new[] { so });

        updated.Count.ShouldBe(1);
        so.Items[0].DeliveredQty.ShouldBe(5m);
    }
}
