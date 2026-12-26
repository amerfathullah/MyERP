using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch309ParityTests
{
    #region PR #64012 — Value manual BOM secondary items in company currency

    [Fact]
    public void CalculateManualSecondaryItemRateInCompanyCurrency_DividesBaseCostByStockQty()
    {
        // Foreign-currency BOM (USD -> MYR at 4.50): cost = 100 USD, baseCost = 450 MYR, stockQty = 10
        // Manual rate must be 450 / 10 = 45 MYR (company currency), NOT 100 / 10 = 10 USD
        var rate = BomCostPropagationService.CalculateManualSecondaryItemRateInCompanyCurrency(
            valuationType: "Manual",
            baseCost: 450m,
            stockQty: 10m);
        rate.ShouldBe(45m);

        // Zero stock qty safely returns 0 instead of throwing DivideByZeroException
        BomCostPropagationService.CalculateManualSecondaryItemRateInCompanyCurrency(
            valuationType: "Manual",
            baseCost: 450m,
            stockQty: 0m).ShouldBe(0m);

        // Non-Manual valuation type returns null (handled by valuation/percentage path)
        BomCostPropagationService.CalculateManualSecondaryItemRateInCompanyCurrency(
            valuationType: "Valuation Rate",
            baseCost: 450m,
            stockQty: 10m).ShouldBeNull();
    }

    #endregion
}
