using System;
using MyERP.Manufacturing;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Purchasing;

/// <summary>Costing of a Subcontracting Receipt row per ERPNext calculate_items_qty_and_amount.</summary>
public class SubcontractingReceiptPricingTests
{
    [Theory]
    [InlineData(10, 0, 0, 25)]       // 200 material + 10 × 5 service over 10 accepted
    [InlineData(8, 2, 0, 31.25)]     // rejected units' cost is carried by the accepted ones
    [InlineData(8, 0, 2, 31.25)]     // so is process loss
    [InlineData(0, 10, 0, 0)]        // nothing accepted, nothing valued
    public void AcceptedQtyCarriesWholeCost(decimal accepted, decimal rejected, decimal loss, decimal expectedRate)
    {
        var row = Row(accepted, rejected, loss);

        SubcontractingReceiptPostingService.PriceFinishedGoodRow(row, Array.Empty<SubcontractingReceiptItem>(), 200m, 5m, NoRate);

        row.Rate.ShouldBe(expectedRate);
        row.RmCostPerQty.ShouldBe(20m);
        row.ServiceCostPerQty.ShouldBe(5m);
    }

    [Fact]
    public void ManualSecondaryItem_IsDeductedFromFinishedGood()
    {
        var row = Row(10m, 0m, 0m);
        var scrap = Row(3m, 0m, 0m, rate: 10m);
        scrap.SecondaryItemType = "Scrap";
        scrap.ValuationType = SecondaryItemValuationType.Manual;

        SubcontractingReceiptPostingService.PriceFinishedGoodRow(row, new[] { scrap }, 200m, 5m, NoRate);

        scrap.Rate.ShouldBe(10m);
        row.SecondaryItemsCostPerQty.ShouldBe(3m);
        row.Rate.ShouldBe(22m);
    }

    [Fact]
    public void ValuationRateSecondaryItem_UsesStockRate()
    {
        var row = Row(10m, 0m, 0m);
        var byProduct = Row(5m, 0m, 0m, rate: 99m);
        byProduct.SecondaryItemType = "By-Product";
        byProduct.ValuationType = SecondaryItemValuationType.ValuationRate;

        SubcontractingReceiptPostingService.PriceFinishedGoodRow(row, new[] { byProduct }, 200m, 5m, (_, _) => 4m);

        byProduct.Rate.ShouldBe(4m);
        row.Rate.ShouldBe(23m);
    }

    private static decimal NoRate(Guid itemId, Guid? warehouseId) => 0m;

    private static SubcontractingReceiptItem Row(decimal qty, decimal rejected, decimal loss, decimal rate = 0m) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Row", qty, rate) { RejectedQty = rejected, ProcessLossQty = loss };
}
