using System;
using System.Collections.Generic;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream Batch 320 parity tests covering ERPNext PRs:
/// #63382 (drop zero qty rows from supplier portal Purchase Invoice),
/// #63176 (keep price_list_rate and recalculate discount/margin on Update Items across all doctypes),
/// #63179 (deliver reserved serial nos from stock-updating Sales Invoice),
/// #63175 (Work Order material demand per-row transfer coverage + whole-number UOM rounding),
/// #63369 (load proforma settings through Sales Order onload for non-draft orders).
/// </summary>
public class UpstreamBatch320ParityTests
{
    [Fact]
    public void PR63382_FilterSupplierPortalInvoiceRows_DropsZeroQtyCatchUpRows()
    {
        var rows = new[]
        {
            (Code: "ITEM-A", Qty: 5m),
            (Code: "ITEM-B-CATCHUP", Qty: 0m),
            (Code: "ITEM-C", Qty: 2.5m),
            (Code: "ITEM-D-ZERO", Qty: 0.00m)
        };

        var filtered = PurchaseOrder.FilterSupplierPortalInvoiceRows(rows, r => r.Qty);

        filtered.Count.ShouldBe(2);
        filtered[0].Code.ShouldBe("ITEM-A");
        filtered[1].Code.ShouldBe("ITEM-C");
    }

    [Fact]
    public void PR63176_RecalculateUpdatedChildItemRateAndDiscount_AppliesDiscountAndMarginWheneverPriceListRateSet()
    {
        // Discount scenario (rate <= price_list_rate): applies across Quotation/SQ/SO/PO alike
        var discounted = PurchaseOrder.RecalculateUpdatedChildItemRateAndDiscount(
            newRate: 85m,
            priceListRate: 100m);

        discounted.Recalculated.ShouldBeTrue();
        discounted.Rate.ShouldBe(85m);
        discounted.PriceListRate.ShouldBe(100m);
        discounted.DiscountAmount.ShouldBe(15m);
        discounted.DiscountPercentage.ShouldBe(0m);
        discounted.MarginType.ShouldBe(string.Empty);
        discounted.MarginRateOrAmount.ShouldBe(0m);
        discounted.RateWithMargin.ShouldBe(100m);

        // Margin scenario (rate > price_list_rate)
        var withMargin = PurchaseOrder.RecalculateUpdatedChildItemRateAndDiscount(
            newRate: 125.5m,
            priceListRate: 100m);

        withMargin.Recalculated.ShouldBeTrue();
        withMargin.MarginType.ShouldBe("Amount");
        withMargin.MarginRateOrAmount.ShouldBe(25.5m);
        withMargin.RateWithMargin.ShouldBe(125.5m);
        withMargin.DiscountAmount.ShouldBe(0m);

        // Zero price_list_rate skips recalculation
        var noPriceList = PurchaseOrder.RecalculateUpdatedChildItemRateAndDiscount(
            newRate: 85m,
            priceListRate: 0m);

        noPriceList.Recalculated.ShouldBeFalse();
        noPriceList.Rate.ShouldBe(85m);
        noPriceList.DiscountAmount.ShouldBe(0m);
        noPriceList.MarginRateOrAmount.ShouldBe(0m);
    }

    [Fact]
    public void PR63179_ResolveReservedSourceVoucherIds_IncludesSalesInvoiceAlongsideDeliveryNote()
    {
        var soId = Guid.NewGuid();
        var fallbackSoId = Guid.NewGuid();

        var siDirect = SerialAndBatchBundle.ResolveReservedSourceVoucherIdsForSerialLookup(
            "Sales Invoice",
            againstSalesOrderId: soId);
        siDirect.ShouldBe(new[] { soId });

        var siFromRow = SerialAndBatchBundle.ResolveReservedSourceVoucherIdsForSerialLookup(
            "Sales Invoice",
            againstSalesOrderId: null,
            voucherRowLinkedSourceId: fallbackSoId);
        siFromRow.ShouldBe(new[] { fallbackSoId });

        var dnDirect = SerialAndBatchBundle.ResolveReservedSourceVoucherIdsForSerialLookup(
            "Delivery Note",
            againstSalesOrderId: soId);
        dnDirect.ShouldBe(new[] { soId });

        var siMapping = SerialAndBatchBundle.GetReservedVoucherSourceMapping("Sales Invoice");
        siMapping.ShouldNotBeNull();
        siMapping.Value.SourceTable.ShouldBe("Sales Invoice Item");
        siMapping.Value.LinkField.ShouldBe("sales_order");

        SerialAndBatchBundle.GetReservedVoucherSourceMapping("Journal Entry").ShouldBeNull();
    }

    [Fact]
    public void PR63175_RoundMaterialDemandQty_RoundsUpWholeNumberUomWithoutFloatNoiseInflation()
    {
        // Demand below field precision rounds up to 1 for whole-number UOM
        WorkOrderManager.RoundMaterialDemandQty(0.00001m, uomMustBeWholeNumber: true, precision: 4).ShouldBe(1m);
        // Exact integer (30 * 0.1 = 3.0) stays 3 without adding an extra unit
        WorkOrderManager.RoundMaterialDemandQty(30m * 0.1m, uomMustBeWholeNumber: true, precision: 4).ShouldBe(3m);
        // Non-whole-number UOM rounds normally to field precision
        WorkOrderManager.RoundMaterialDemandQty(1.23456m, uomMustBeWholeNumber: false, precision: 3).ShouldBe(1.235m);
    }

    [Fact]
    public void PR63175_AllocateWorkOrderMaterialDemand_CountsRequestedOncePerItemAndTransferredPerRowWithWholeUomCap()
    {
        var itemId = Guid.NewGuid();
        var whA = Guid.NewGuid();
        var whB = Guid.NewGuid();

        // Duplicate item across two operation rows:
        // Total required = 10 + 10 = 20.
        // Item-level requested=2, picked=1 (counted ONCE -> 3).
        // Per-row transferred: row1=4, row2=3 (counted PER ROW -> 7).
        // Total covered = 3 + 7 = 10 -> pendingPool = 10.
        var rows = new List<WorkOrderMaterialDemandRow>
        {
            new(itemId, whA, "Op-1", RequiredQty: 10m, RequestedQty: 2m, PickedQty: 1m, TransferredQty: 4m, UomMustBeWholeNumber: true),
            new(itemId, whB, "Op-2", RequiredQty: 10m, RequestedQty: 2m, PickedQty: 1m, TransferredQty: 3m, UomMustBeWholeNumber: true)
        };

        // Request fraction 0.25 -> item target = ceil(20 * 0.25) = 5; per-group share = min(2.5, 5) -> ceil(2.5) = 3
        // Row 1 gets 3, remaining item cap = 5 - 3 = 2, so Row 2 is capped at 2 (total = 5, not 6!)
        var allocation = WorkOrderManager.AllocateWorkOrderMaterialDemand(rows, fraction: 0.25m, precision: 4);

        var keyA = new WorkOrderMaterialAllocationKey(itemId, whA, "Op-1");
        var keyB = new WorkOrderMaterialAllocationKey(itemId, whB, "Op-2");
        allocation[keyA].ShouldBe(3m);
        allocation[keyB].ShouldBe(2m);
        (allocation[keyA] + allocation[keyB]).ShouldBe(5m);
    }

    [Fact]
    public void PR63369_ResolveProformaOnloadSettings_ExposesSettingsOnlyOnNonDraftWhenEnabled()
    {
        var draft = SalesOrder.ResolveProformaOnloadSettings(
            isDraft: true,
            enableProformaInvoiceSetting: true,
            defaultProformaPrintFormat: "Standard Proforma");
        draft.EnableProformaInvoice.ShouldBeFalse();
        draft.DefaultProformaPrintFormat.ShouldBeNull();

        var disabled = SalesOrder.ResolveProformaOnloadSettings(
            isDraft: false,
            enableProformaInvoiceSetting: false,
            defaultProformaPrintFormat: "Standard Proforma");
        disabled.EnableProformaInvoice.ShouldBeFalse();
        disabled.DefaultProformaPrintFormat.ShouldBeNull();

        var submittedEnabled = SalesOrder.ResolveProformaOnloadSettings(
            isDraft: false,
            enableProformaInvoiceSetting: true,
            defaultProformaPrintFormat: "Standard Proforma");
        submittedEnabled.EnableProformaInvoice.ShouldBeTrue();
        submittedEnabled.DefaultProformaPrintFormat.ShouldBe("Standard Proforma");
    }
}
