using System;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch301ParityTests
{
    #region PR #67458 — Reset stock UOM conversion factor before computing stock UOM rate

    [Fact]
    public void CalculateStockUomRateWithFactorReset_ResetsStaleFactorWhenUomMatchesStockUom()
    {
        // Row switched back to Stock UOM ("Nos") while still carrying stale factor 10 from "Box"
        var (factor, stockRate) = UomConversionService.CalculateStockUomRateWithFactorReset(
            uom: "Nos",
            stockUom: "Nos",
            conversionFactor: 10m,
            rate: 100m);

        factor.ShouldBe(1m);
        stockRate.ShouldBe(100m);

        // Non-stock UOM keeps its conversion factor and divides rate by factor
        var (boxFactor, boxStockRate) = UomConversionService.CalculateStockUomRateWithFactorReset(
            uom: "Box",
            stockUom: "Nos",
            conversionFactor: 10m,
            rate: 100m);

        boxFactor.ShouldBe(10m);
        boxStockRate.ShouldBe(10m);

        // Blank transaction UOM treated as stock UOM
        var (blankFactor, blankStockRate) = UomConversionService.CalculateStockUomRateWithFactorReset(
            uom: null,
            stockUom: "Kg",
            conversionFactor: 25m,
            rate: 50m);

        blankFactor.ShouldBe(1m);
        blankStockRate.ShouldBe(50m);
    }

    #endregion

    #region PR #66583 — Remaining qty to order in source row's own UOM

    [Fact]
    public void CalculateRemainingQtyToOrderInSourceUom_UsesUnroundedStockQtyAndSourceUom()
    {
        var row1 = Guid.NewGuid();
        var row2 = Guid.NewGuid();

        // Source row 1: 3 Boxes (factor = 12 pcs/box = 36 pcs).
        // Submitted PO ordered 18 pcs (factor = 1) -> 1.5 Boxes left; draft PO ignored.
        // Source row 2: 10 Units (factor = 0.3333333m). PO ordered 5 Units (factor = 0.3333333m) -> exactly 5 left.
        var remaining = PurchaseOrderManager.CalculateRemainingQtyToOrderInSourceUom(
            sourceRows: new[]
            {
                new SourceRowForPurchaseOrder(row1, Qty: 3m, ConversionFactor: 12m),
                new SourceRowForPurchaseOrder(row2, Qty: 10m, ConversionFactor: 0.3333333m),
            },
            submittedPoRows: new[]
            {
                new SubmittedPoLinkedRow(row1, Qty: 18m, ConversionFactor: 1m, IsSubmitted: true),
                new SubmittedPoLinkedRow(row1, Qty: 6m, ConversionFactor: 1m, IsSubmitted: false),
                new SubmittedPoLinkedRow(row2, Qty: 5m, ConversionFactor: 0.3333333m, IsSubmitted: true),
            });

        remaining[row1].ShouldBe(1.5m);
        remaining[row2].ShouldBe(5m);
    }

    #endregion

    #region PR #67505 — Subcontracting Inward Order skip fully received materials

    [Fact]
    public void BuildPendingCustomerProvidedMaterialRows_SkipsFullyReceivedAndNonCustomerItems()
    {
        var fullyReceivedRow = Guid.NewGuid();
        var partialRow = Guid.NewGuid();
        var returnedWithLossRow = Guid.NewGuid();
        var ownMaterialRow = Guid.NewGuid();
        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();
        var itemC = Guid.NewGuid();
        var wh = Guid.NewGuid();

        var pending = SubcontractingInwardOrder.BuildPendingCustomerProvidedMaterialRows(new[]
        {
            // Fully received (10 required, 10 received) -> skipped
            new ScioCustomerMaterialInput(fullyReceivedRow, itemA, IsCustomerProvidedItem: true, RequiredQty: 10m, ReceivedQty: 10m),
            // Partially received (10 required, 4 received) -> 6 pending
            new ScioCustomerMaterialInput(partialRow, itemB, IsCustomerProvidedItem: true, RequiredQty: 10m, ReceivedQty: 4m, TargetWarehouseId: wh, StockUom: "Kg"),
            // Fully received but 2 returned + process loss 0.5 * 2 = 1 -> 3 pending
            new ScioCustomerMaterialInput(returnedWithLossRow, itemC, IsCustomerProvidedItem: true, RequiredQty: 10m, ReceivedQty: 10m, ReturnedQty: 2m, QtyConsumedPerUnit: 2m, ProcessLossQty: 0.5m, TargetWarehouseId: wh, StockUom: "Nos"),
            // Own material (not customer provided) -> skipped
            new ScioCustomerMaterialInput(ownMaterialRow, itemA, IsCustomerProvidedItem: false, RequiredQty: 10m, ReceivedQty: 0m),
        });

        pending.Count.ShouldBe(2);
        pending[0].RowId.ShouldBe(partialRow);
        pending[0].PendingQty.ShouldBe(6m);
        pending[1].RowId.ShouldBe(returnedWithLossRow);
        pending[1].PendingQty.ShouldBe(3m);
    }

    #endregion
}
