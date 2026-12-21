using System;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Tax.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch246ParityTests
{
    [Fact]
    public void PurchaseInvoice_ResetReceiptQty_KeepsDebitNoteReceivedQtyInStepWithReturnedQty_Commit2f2e054f()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var prItemId = Guid.NewGuid();

        // Debit note (IsReturn = true, UpdateStock = false) linked to a Purchase Receipt item
        var debitNote = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-DN-246", new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc))
        {
            IsReturn = true,
            UpdateStock = false,
        };
        debitNote.AddItem(itemId, "Bolt", -10m, 5m, 0m);
        var line = debitNote.Items[0];
        line.PurchaseReceiptItemId = prItemId;
        // Simulate stale mapped received qty from original 60-unit receipt before user edited qty to -10
        line.ReceivedQty = -60m;
        line.RejectedQty = -2m;

        debitNote.ResetReceiptQty();

        // ReceivedQty must follow Quantity + RejectedQty (-12), NOT stay stale at -60
        line.ReceivedQty.ShouldBe(-12m);

        // Unlinked row still resets both ReceivedQty and RejectedQty to 0
        var unlinkedPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-246", new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc))
        {
            UpdateStock = false,
        };
        unlinkedPi.AddItem(itemId, "Nut", 10m, 5m, 0m);
        unlinkedPi.Items[0].ReceivedQty = 10m;
        unlinkedPi.Items[0].RejectedQty = 1m;
        unlinkedPi.ResetReceiptQty();
        unlinkedPi.Items[0].ReceivedQty.ShouldBe(0m);
        unlinkedPi.Items[0].RejectedQty.ShouldBe(0m);
    }

    [Fact]
    public void TaxWithholdingService_ResolveForeignCurrencyWithholdingAmounts_PreservesExactBaseAmount_Commit6b7584b2()
    {
        // Foreign invoice with exchange rate 4.37 and exact base TDS 100.00 MYR:
        // round(100 / 4.37, 2) = 22.88 USD; 22.88 * 4.37 = 99.9856 != 100.00!
        // FixedBaseTaxAmount preserves the exact 100.00 MYR booked in company currency.
        var (txTax, fixedBase) = TaxWithholdingService.ResolveForeignCurrencyWithholdingAmounts(100m, 4.37m);
        txTax.ShouldBe(22.88m);
        fixedBase.ShouldBe(100m);

        TaxWithholdingService.ResolveForeignCurrencyWithholdingAmounts(0m, 4.37m).ShouldBe((0m, 0m));
    }

    [Fact]
    public void SerialBatchBundleValidationService_DefersOutwardBatchCheckForSubmittedStockEntryAndReconciliation_CommitC50f56b4()
    {
        SerialBatchBundleValidationService.ShouldDeferOutwardBatchValidationToVoucher("StockReconciliation", isSubmitted: false).ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldDeferOutwardBatchValidationToVoucher("Stock Reconciliation", isSubmitted: true).ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldDeferOutwardBatchValidationToVoucher("StockEntry", isSubmitted: true).ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldDeferOutwardBatchValidationToVoucher("Stock Entry", isSubmitted: true).ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldDeferOutwardBatchValidationToVoucher("StockEntry", isSubmitted: false).ShouldBeFalse();
        SerialBatchBundleValidationService.ShouldDeferOutwardBatchValidationToVoucher("DeliveryNote", isSubmitted: true).ShouldBeFalse();
    }

    [Fact]
    public void WorkOrder_CalculateSubcontractingInwardWorkOrderQty_HandlesSubPrecisionPerUnitMaterialRatio_Commit66f12163()
    {
        // 1.5 kg received for 1000 finished goods (0.0015 kg/unit — previously rounded to 0.002 -> 750 instead of 1000!)
        var qty1 = WorkOrder.CalculateSubcontractingInwardWorkOrderQty(
            orderQty: 1000m,
            receivedMaterials: new[] { (ReceivedQty: 1.5m, ReturnedQty: 0m, WorkOrderQty: 0m, RequiredQty: 1.5m) },
            qtyPrecision: 3);
        qty1.ShouldBe(1000m);

        // Even smaller ratio (0.0001 kg/unit = 0.1 kg for 1000 units) must NOT divide by zero!
        var qty2 = WorkOrder.CalculateSubcontractingInwardWorkOrderQty(
            orderQty: 1000m,
            receivedMaterials: new[] { (ReceivedQty: 0.05m, ReturnedQty: 0m, WorkOrderQty: 0m, RequiredQty: 0.1m) },
            qtyPrecision: 3);
        qty2.ShouldBe(500m);
    }
}
