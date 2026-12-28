using System.Linq;
using MyERP.EInvoice.Services;
using MyERP.Tax.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Tax;

public class DocumentDiscountTests
{
    [Theory]
    [InlineData(1000, 60, 106, "Grand Total", 900, 54)]
    [InlineData(1000, 60, 100, "Net Total", 900, 54)]
    [InlineData(1000, 0, 100, null, 900, 0)]
    [InlineData(-250, -15, -26.5, "GrandTotal", -225, -13.5)]
    [InlineData(1000, 60, 5000, "GrandTotal", 0, 0)]
    [InlineData(1000, 60, -10, "GrandTotal", 1000, 60)]
    public void Apply_Shrinks_Net_And_Tax_Together(
        decimal net, decimal tax, decimal discount, string? applyOn, decimal expectedNet, decimal expectedTax)
        => DocumentDiscount.Apply(net, tax, discount, applyOn).ShouldBe((expectedNet, expectedTax));

    [Fact]
    public void Apply_Leaves_No_Rounding_Gap()
    {
        var (net, tax) = DocumentDiscount.Apply(333.33m, 26.67m, 10m, DocumentDiscount.OnGrandTotal);
        (net + tax).ShouldBe(350m);
    }

    [Fact]
    public void Resolve_Keeps_A_Typed_Amount_Over_Its_Rounded_Percentage()
    {
        DocumentDiscount.Resolve(3.33m, 33.33m, 1000m).ShouldBe((3.33m, 33.33m));
        DocumentDiscount.Resolve(10m, 0m, 1060m).ShouldBe((10m, 106m));
        DocumentDiscount.Resolve(0m, 100m, 1000m).ShouldBe((10m, 100m));
        Should.Throw<BusinessException>(() => DocumentDiscount.Resolve(0m, 101m, 100m));
        Should.Throw<BusinessException>(() => DocumentDiscount.Resolve(101m, 0m, 100m));
    }

    [Fact]
    public void Row_Tax_Survives_Recalculation_Without_Tax_Rows()
    {
        var totals = TransactionTaxRecalculationService.CalculateFromItemRows(new TaxRecalculationInput
        {
            ExchangeRate = 4m,
            Items = [new TaxItemInput { Quantity = 2m, UnitPrice = 250m, TaxAmount = 30m }],
        });

        totals.GrandTotal.ShouldBe(530m);
        totals.BaseTaxAmount.ShouldBe(120m);
        totals.BaseGrandTotal.ShouldBe(2120m);
    }

    [Fact]
    public void EInvoice_Tax_Subtotals_Add_Up_To_The_Discounted_Document()
    {
        EInvoiceLineData[] lines =
        [
            new() { Quantity = 1m, UnitPrice = 600m, TaxAmount = 60m, TaxRate = 10m, TaxCategoryCode = "01" },
            new() { Quantity = 1m, UnitPrice = 400m, TaxAmount = 24m, TaxRate = 6m, TaxCategoryCode = "02" },
        ];
        var (net, tax) = DocumentDiscount.Apply(1000m, 84m, 100m, DocumentDiscount.OnGrandTotal);

        var discount = InvoiceDocumentBuilder.GetNetDiscount(lines, net, 100m);
        var breakdown = InvoiceDocumentBuilder.BuildTaxBreakdown(lines, discount, tax);

        (1000m - discount).ShouldBe(net);
        breakdown.Sum(b => b.TaxableAmount).ShouldBe(net);
        breakdown.Sum(b => b.TaxAmount).ShouldBe(tax);
    }
}
