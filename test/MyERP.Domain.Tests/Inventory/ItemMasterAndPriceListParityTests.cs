using System;
using MyERP.Inventory.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Inventory;

public class ItemMasterAndPriceListParityTests
{
    [Fact]
    public void PriceList_TrimsNameAndNormalizesCurrencyCode()
    {
        var pl = new PriceList(Guid.NewGuid(), "  Wholesale MYR  ", " myr ", isSelling: true, isBuying: false);
        pl.Name.ShouldBe("Wholesale MYR");
        pl.CurrencyCode.ShouldBe("MYR");

        pl.SetCurrencyCode(" usd ");
        pl.CurrencyCode.ShouldBe("USD");

        Should.Throw<ArgumentException>(() => pl.SetCurrencyCode("   "));
    }

    [Fact]
    public void ItemAttribute_EnforcesUniqueValuesAndUniqueAbbreviationsCaseInsensitively()
    {
        var attr = new ItemAttribute(Guid.NewGuid(), "  Color  ", isNumeric: false);
        attr.AttributeName.ShouldBe("Color");

        attr.AddValue("  Red  ", "  RD ");
        attr.Values.Count.ShouldBe(1);

        var dupVal = Should.Throw<BusinessException>(() => attr.AddValue("red", "R2"));
        dupVal.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateAttributeValue);

        var dupAbbr = Should.Throw<BusinessException>(() => attr.AddValue("Crimson", "rd"));
        dupAbbr.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateAttributeValue);

        Should.Throw<ArgumentException>(() => attr.AddValue("   ", "BL"));
    }
}
