using System;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 164):
/// - PR #66943 (commit aa6aa4b971): value an internal transfer receipt at the rounded stock qty leaving transit.
/// - PR #66843 (commit 071a96ab14): book transit with actual stock value moved by an internal Purchase Invoice.
/// - PR #67191 (commit bb751b05d3): share skips_finished_good_reservation across submit and cancel so
///   cancelling a Manufacture Stock Entry for a Job Card or SCIO releases its finished-good reservation.
/// - PR #66827 (commit c8f96d33d0): resize a draft internal receipt's single-entry package in stock UOM.
/// </summary>
public class UpstreamBatch164ParityTests
{
    // -------------------------------------------------------------------------
    // ERPNext PR #66943: internal transfer transit amount at rounded stock qty
    // -------------------------------------------------------------------------

    [Fact]
    public void PurchaseInvoice_InternalTransferTransitAmountUsesRoundedStockQty_PR66943()
    {
        // 1/3 box with conversion_factor=10 -> raw stock_qty=3.333333..., rounded at precision 4 -> 3.3333.
        // Transit value = 3.3333 * 120 / 10 = 39.9996 (matches SLE outflow from transit, not unrounded 40.0000).
        var amount = PurchaseInvoiceManager.CalculateInternalTransferTransitAmount(
            qty: 1m / 3m,
            conversionFactor: 10m,
            salesIncomingRate: 120m,
            stockQtyPrecision: 4);

        amount.ShouldBe(39.9996m);

        // Return transit net rate sums accepted + rejected transit amounts independently
        var returnNetRate = PurchaseInvoiceManager.CalculateInternalTransferReturnTransitNetRate(
            acceptedQty: -2m,
            rejectedQty: -1m,
            conversionFactor: 12m,
            salesIncomingRate: 120m,
            stockQtyPrecision: 4);

        returnNetRate.ShouldBe(-360m);
    }

    // -------------------------------------------------------------------------
    // ERPNext PR #66843: book transit with stock value moved by internal PI
    // -------------------------------------------------------------------------

    [Fact]
    public void PurchaseInvoice_TransitStockValueNegatesOutflowAndReturnsNullWhenRejectedStaysInTransit_PR66843()
    {
        var transitWh = Guid.NewGuid();
        var rejectedWh = Guid.NewGuid();

        // Receipt moving -850.456 out of transit -> positive 850.456 transit stock value
        var receiptTransit = PurchaseInvoiceManager.ResolveInternalTransferTransitStockValue(
            isInternalTransfer: true,
            fromWarehouseId: transitWh,
            rejectedWarehouseId: rejectedWh,
            fromWarehouseStockValueDifference: -850.456m);
        receiptTransit.ShouldBe(850.456m);

        // Balanced accepted warehouse debit = Round(850.456, 2) - Round(100.124, 2) + 50.00 = 850.46 - 100.12 + 50 = 800.34
        var whDebit = PurchaseInvoiceManager.CalculateInternalTransferWarehouseDebitAmount(
            transitStockValue: receiptTransit!.Value,
            rejectedStockValue: 100.124m,
            landedCostVoucherAmount: 50m,
            precision: 2);
        whDebit.ShouldBe(800.34m);

        // Return moving +500 back into transit -> negative -500 transit stock value
        PurchaseInvoiceManager.ResolveInternalTransferTransitStockValue(
            isInternalTransfer: true,
            fromWarehouseId: transitWh,
            rejectedWarehouseId: null,
            fromWarehouseStockValueDifference: 500m).ShouldBe(-500m);

        // Rejected stays in transit warehouse -> cannot separate values -> null fallback
        PurchaseInvoiceManager.ResolveInternalTransferTransitStockValue(
            isInternalTransfer: true,
            fromWarehouseId: transitWh,
            rejectedWarehouseId: transitWh,
            fromWarehouseStockValueDifference: -500m).ShouldBeNull();

        // Non-internal transfer -> null
        PurchaseInvoiceManager.ResolveInternalTransferTransitStockValue(
            isInternalTransfer: false,
            fromWarehouseId: transitWh,
            rejectedWarehouseId: rejectedWh,
            fromWarehouseStockValueDifference: -500m).ShouldBeNull();
    }

    // -------------------------------------------------------------------------
    // ERPNext PR #67191: release Manufacture FG reservation on cancel
    // -------------------------------------------------------------------------

    [Fact]
    public void StockEntry_SkipsFinishedGoodReservationOnlyForUnlinkedManufacture_PR67191()
    {
        // Unlinked Manufacture skips FG reservation on both submit and cancel
        StockEntryManager.SkipsFinishedGoodReservation(
            StockEntryType.Manufacture,
            workOrderSalesOrderId: null,
            jobCardId: null,
            productionPlanSubAssemblyItemId: null,
            subcontractingInwardOrderId: null).ShouldBeTrue();

        // Manufacture linked to SCIO must NOT skip (fixes reservation leak on cancel!)
        StockEntryManager.SkipsFinishedGoodReservation(
            StockEntryType.Manufacture,
            workOrderSalesOrderId: null,
            jobCardId: null,
            productionPlanSubAssemblyItemId: null,
            subcontractingInwardOrderId: Guid.NewGuid()).ShouldBeFalse();

        // Manufacture linked to Job Card must NOT skip
        StockEntryManager.SkipsFinishedGoodReservation(
            StockEntryType.Manufacture,
            workOrderSalesOrderId: null,
            jobCardId: Guid.NewGuid(),
            productionPlanSubAssemblyItemId: null,
            subcontractingInwardOrderId: null).ShouldBeFalse();

        // Manufacture linked to Sales Order or Production Plan Sub-Assembly must NOT skip
        StockEntryManager.SkipsFinishedGoodReservation(
            StockEntryType.Manufacture,
            workOrderSalesOrderId: Guid.NewGuid(),
            jobCardId: null,
            productionPlanSubAssemblyItemId: null,
            subcontractingInwardOrderId: null).ShouldBeFalse();

        StockEntryManager.SkipsFinishedGoodReservation(
            StockEntryType.Manufacture,
            workOrderSalesOrderId: null,
            jobCardId: null,
            productionPlanSubAssemblyItemId: Guid.NewGuid(),
            subcontractingInwardOrderId: null).ShouldBeFalse();

        // Non-Manufacture purposes never skip
        StockEntryManager.SkipsFinishedGoodReservation(
            StockEntryType.MaterialTransferForManufacture,
            workOrderSalesOrderId: null,
            jobCardId: null,
            productionPlanSubAssemblyItemId: null,
            subcontractingInwardOrderId: null).ShouldBeFalse();
    }

    // -------------------------------------------------------------------------
    // ERPNext PR #66827: resize draft internal receipt package in stock UOM
    // -------------------------------------------------------------------------

    [Fact]
    public void SerialBatchBundle_ResizesSingleEntryDraftInternalReceiptPackageInStockUom_PR66827()
    {
        // 2 Boxes * 12 Nos/Box = 24 Nos (stock UOM, not 2 in transaction UOM)
        SerialBatchBundleValidationService.CalculateDraftInternalReceiptSinglePackageStockQty(
            rowQty: 2m,
            conversionFactor: 12m,
            packageEntryCount: 1,
            stockQtyPrecision: 4).ShouldBe(24m);

        // Multi-entry package is never auto-resized
        SerialBatchBundleValidationService.CalculateDraftInternalReceiptSinglePackageStockQty(
            rowQty: 2m,
            conversionFactor: 12m,
            packageEntryCount: 2,
            stockQtyPrecision: 4).ShouldBeNull();

        // Empty package returns null
        SerialBatchBundleValidationService.CalculateDraftInternalReceiptSinglePackageStockQty(
            rowQty: 2m,
            conversionFactor: 12m,
            packageEntryCount: 0,
            stockQtyPrecision: 4).ShouldBeNull();
    }
}
