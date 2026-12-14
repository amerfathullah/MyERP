using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.DomainServices;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 157):
/// - PR #71649 (selling/doctype/sales_order/sales_order.py): update Sales Order billing_status when Update Items changes per_billed
/// - PR #71622 (stock/doctype/purchase_receipt/services/billing_status.py &amp; mapper.py): count returned qty in receipt row UOM and drop float residue after debit notes
/// - PR #71611 &amp; PR #71612 (stock/services/serial_batch_validation_service.py): validate reserved batches net per (batch, warehouse) across current and future ledger order
/// </summary>
public class UpstreamBatch157ParityTests
{
    #region PR #71649 — Sales Order billing status updates on Update Items

    [Fact]
    public void UpdateBillingPercentage_TransitionsBillingStatusToFullyBilledWhenUpdateItemsReducesQty()
    {
        var so = new SalesOrder(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "SO-71649-001",
            new DateTime(2026, 12, 13));
        so.AddItem(Guid.NewGuid(), "Widget", 10m, 100m, 0m);
        so.Submit();

        so.BillingStatus.ShouldBe("Not Billed");

        var item = so.Items.First();
        item.BilledQty = 8m;
        so.UpdateBillingPercentage();

        so.PerBilled.ShouldBe(80m);
        so.BillingStatus.ShouldBe("Partly Billed");
        so.Status.ShouldBe(DocumentStatus.ToDeliverAndBill);

        // Simulate Update Items reducing ordered qty from 10 to 8
        item.Quantity = 8m;
        so.RecalculateTotals();
        var (perBilled, billingStatus) = so.UpdateBillingPercentage();

        perBilled.ShouldBe(100m);
        billingStatus.ShouldBe("Fully Billed");
        so.PerBilled.ShouldBe(100m);
        so.BillingStatus.ShouldBe("Fully Billed");
        so.Status.ShouldBe(DocumentStatus.ToDeliver);
    }

    [Fact]
    public void SalesOrder_BillingAndDeliveryStatus_RespectClosedAndSkipDeliveryFlags()
    {
        var so = new SalesOrder(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "SO-71649-002",
            new DateTime(2026, 12, 13))
        {
            SkipDeliveryNote = true,
        };
        so.AddItem(Guid.NewGuid(), "Service", 5m, 50m, 0m);
        so.Submit();

        so.DeliveryStatus.ShouldBe("Not Applicable");
        so.BillingStatus.ShouldBe("Not Billed");

        so.Close();
        so.BillingStatus.ShouldBe("Closed");
        so.DeliveryStatus.ShouldBe("Not Applicable");
    }

    #endregion

    #region PR #71622 — Purchase Receipt returned qty in receipt row UOM & debit note float residue

    [Fact]
    public void ComputeItemWiseReturnedQtyInReceiptUom_ConvertsSummedStockQtyIntoReceiptUom()
    {
        var prItemId = Guid.NewGuid();
        // Receipt row is in Boxes (1 Box = 12 Nos); two partial returns are in Nos (1 No = 1)
        var receiptFactors = new Dictionary<Guid, decimal> { [prItemId] = 12m };
        var returns = new[]
        {
            new PurchaseReceiptReturnUomRow(Guid.NewGuid(), prItemId, Qty: -4m, ConversionFactor: 1m),
            new PurchaseReceiptReturnUomRow(Guid.NewGuid(), prItemId, Qty: -2m, ConversionFactor: 1m),
            // Rejected-warehouse return and draft return must be excluded
            new PurchaseReceiptReturnUomRow(Guid.NewGuid(), prItemId, Qty: -6m, ConversionFactor: 1m, ReturnQtyFromRejectedWarehouse: true),
            new PurchaseReceiptReturnUomRow(Guid.NewGuid(), prItemId, Qty: -6m, ConversionFactor: 1m, IsSubmitted: false),
        };

        var returned = PurchaseReceiptManager.ComputeItemWiseReturnedQtyInReceiptUom(returns, receiptFactors);

        // (4 * 1 + 2 * 1) / 12 = 0.5 Box
        returned[prItemId].ShouldBe(0.5m);
    }

    [Fact]
    public void ComputeReturnedQtyLeftForInvoiceDebitNotes_ConvertsBothReturnAndReturnInvoiceToReceiptUom()
    {
        var prItemId = Guid.NewGuid();
        var returnItemId = Guid.NewGuid();
        // Receipt row in Box (CF=10), return receipt in Nos (CF=1, qty=-10 => 1 Box),
        // debit note billed directly on return receipt in Pack (CF=5, qty=-1 => 0.5 Box)
        var receiptFactors = new Dictionary<Guid, decimal> { [prItemId] = 10m };
        var returnRows = new[]
        {
            new PurchaseReceiptReturnUomRow(returnItemId, prItemId, Qty: -10m, ConversionFactor: 1m),
        };
        var billedOnReturns = new[]
        {
            new PurchaseInvoiceReturnUomRow(returnItemId, Qty: -1m, ConversionFactor: 5m),
        };

        var left = PurchaseReceiptManager.ComputeReturnedQtyLeftForInvoiceDebitNotes(
            returnRows,
            billedOnReturns,
            receiptFactors);

        left[prItemId].ShouldBe(0.5m);
    }

    [Fact]
    public void ComputeBilledQtyAndAmountForPurchaseReceiptRows_DropsFloatResidueButKeepsExactSmallQty()
    {
        var residuePrItem = Guid.NewGuid();
        var smallQtyPrItem = Guid.NewGuid();
        var origPiItem1 = Guid.NewGuid();
        var origPiItem2 = Guid.NewGuid();

        var invoiceRows = new[]
        {
            // Billed 1.0, debit note returns 0.9999999996 (residue < 1e-9 -> snaps to 0)
            new PurchaseInvoiceReceiptRowSnapshot(residuePrItem, 100m, 1.0m, IsReturn: false, UpdateStock: false, null),
            new PurchaseInvoiceReceiptRowSnapshot(residuePrItem, -100m, -0.9999999996m, IsReturn: true, UpdateStock: false, origPiItem1),

            // Billed 1.0, debit note returns 0.9999 (genuine remaining 0.0001 -> preserved exact)
            new PurchaseInvoiceReceiptRowSnapshot(smallQtyPrItem, 100m, 1.0m, IsReturn: false, UpdateStock: false, null),
            new PurchaseInvoiceReceiptRowSnapshot(smallQtyPrItem, -99.99m, -0.9999m, IsReturn: true, UpdateStock: false, origPiItem2),
        };

        var returnedLeft = new Dictionary<Guid, decimal>
        {
            [residuePrItem] = 1.0m,
            [smallQtyPrItem] = 1.0m,
        };

        var billed = PurchaseReceiptManager.ComputeBilledQtyAndAmountForPurchaseReceiptRows(invoiceRows, returnedLeft);

        billed[residuePrItem].Qty.ShouldBe(0m);
        billed[smallQtyPrItem].Qty.ShouldBe(0.0001m);
    }

    #endregion

    #region PR #71611 & PR #71612 — Reserved batch validation in current & future ledger order

    [Fact]
    public void GetOutwardBatchKeys_ReturnsOnlyNetNegativeSubmittedPairs()
    {
        var batchA = Guid.NewGuid();
        var batchB = Guid.NewGuid();
        var wh1 = Guid.NewGuid();
        var wh2 = Guid.NewGuid();

        var entries = new[]
        {
            // Net negative in wh1 (-5 + 2 = -3) -> included
            new VoucherBatchBundleEntry(batchA, wh1, -5m),
            new VoucherBatchBundleEntry(batchA, wh1, 2m),
            // Net zero in wh2 (-3 + 3 = 0) -> excluded
            new VoucherBatchBundleEntry(batchA, wh2, -3m),
            new VoucherBatchBundleEntry(batchA, wh2, 3m),
            // Draft outward entry -> excluded
            new VoucherBatchBundleEntry(batchB, wh1, -4m, IsSubmitted: false),
        };

        var keys = SerialBatchBundleValidationService.GetOutwardBatchKeys(entries);

        keys.Count.ShouldBe(1);
        keys.ShouldContain((batchA, wh1));
    }

    [Fact]
    public void ValidateReservedBatchConflict_BackdatedIssueChecksCurrentAndFutureLowestQty()
    {
        var batchId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 13, 12, 0, 0);
        var backdatedPosting = now.AddDays(-2);

        var voucherEntries = new[] { new VoucherBatchBundleEntry(batchId, whId, -3m) };
        var reservations = new[] { new ReservedBatchAllocationSnapshot(soId, batchId, whId, ReservedQty: 5m) };

        // Balance at now is 6 (>= 5), BUT a future issue at now+1h drops balance to 4 (< 5)
        // even though a later receipt at now+2h brings it back to 10!
        var balances = new Dictionary<(Guid, Guid), decimal> { [(batchId, whId)] = 6m };
        var futureMovements = new[]
        {
            new FutureBatchLedgerMovement(batchId, whId, -2m, now.AddHours(1), now.AddMinutes(5), "StockEntry", Guid.NewGuid()),
            new FutureBatchLedgerMovement(batchId, whId, 6m, now.AddHours(2), now.AddMinutes(6), "StockEntry", Guid.NewGuid()),
        };

        var ex = Should.Throw<BusinessException>(() =>
            SerialBatchBundleValidationService.ValidateReservedBatchConflict(
                "StockEntry",
                backdatedPosting,
                now,
                voucherEntries,
                reservations,
                balances,
                futureMovements));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.InsufficientStock);
        ex.Data["availableQty"].ShouldBe(4m);
        ex.Data["reservedQty"].ShouldBe(5m);
        ex.Data["fromDateTime"].ShouldBe(now);
    }

    [Fact]
    public void ValidateReservedBatchConflict_FutureIssueChecksFromOwnPostingTimeAndIgnoresOtherWarehouse()
    {
        var batchId = Guid.NewGuid();
        var whIssued = Guid.NewGuid();
        var whReservedElsewhere = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 13, 12, 0, 0);
        var futurePosting = now.AddDays(3);

        var voucherEntries = new[] { new VoucherBatchBundleEntry(batchId, whIssued, -2m) };
        var reservations = new[]
        {
            // Shortfall in another warehouse must be ignored because voucher does not reduce whReservedElsewhere
            new ReservedBatchAllocationSnapshot(soId, batchId, whReservedElsewhere, ReservedQty: 10m),
            new ReservedBatchAllocationSnapshot(soId, batchId, whIssued, ReservedQty: 5m),
        };

        // At futurePosting (check start), whIssued has balance 6 >= 5; an earlier shortfall at now+1d is before futurePosting and ignored
        var balances = new Dictionary<(Guid, Guid), decimal>
        {
            [(batchId, whIssued)] = 6m,
            [(batchId, whReservedElsewhere)] = 0m,
        };
        var earlierDip = new[]
        {
            new FutureBatchLedgerMovement(batchId, whIssued, -4m, now.AddDays(1), now.AddMinutes(10), "StockEntry", Guid.NewGuid()),
        };

        Should.NotThrow(() =>
            SerialBatchBundleValidationService.ValidateReservedBatchConflict(
                "StockEntry",
                futurePosting,
                now,
                voucherEntries,
                reservations,
                balances,
                earlierDip));
    }

    #endregion
}
