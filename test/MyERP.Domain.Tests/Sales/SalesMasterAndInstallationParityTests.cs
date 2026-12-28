using System;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Sales;

public class SalesMasterAndInstallationParityTests
{
    [Fact]
    public void DunningType_RejectsCaseInsensitiveDuplicateLanguagesAndMultipleDefaults()
    {
        var dt = new DunningType(Guid.NewGuid(), Guid.NewGuid(), "  First Notice  ");
        dt.DunningTypeName.ShouldBe("First Notice");

        Should.Throw<BusinessException>(() => dt.SetLetterText(new[]
        {
            ((string?)"en", true, (string?)"Body 1", (string?)"Close 1"),
            ((string?)"EN", false, (string?)"Body 2", (string?)"Close 2"),
        })).Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        Should.Throw<BusinessException>(() => dt.SetLetterText(new[]
        {
            ((string?)"en", true, (string?)"Body 1", (string?)"Close 1"),
            ((string?)"ms", true, (string?)"Body 2", (string?)"Close 2"),
        })).Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        dt.SetLetterText(new[]
        {
            ((string?)" en ", true, (string?)"Body 1", (string?)"Close 1"),
            ((string?)" ms ", false, (string?)"Body 2", (string?)"Close 2"),
        });
        dt.LetterText.Count.ShouldBe(2);
        dt.LetterText[0].Language.ShouldBe("en");
    }

    [Fact]
    public void PartySpecificItem_RejectsEmptyPartyOrValueGuid()
    {
        Should.Throw<BusinessException>(() => new PartySpecificItem(
            Guid.NewGuid(),
            PartySpecificItemPartyType.Customer,
            Guid.Empty,
            PartySpecificItemRestrictBasedOn.Item,
            Guid.NewGuid())).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        Should.Throw<BusinessException>(() => new PartySpecificItem(
            Guid.NewGuid(),
            PartySpecificItemPartyType.Customer,
            Guid.NewGuid(),
            PartySpecificItemRestrictBasedOn.Item,
            Guid.Empty)).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }
}
