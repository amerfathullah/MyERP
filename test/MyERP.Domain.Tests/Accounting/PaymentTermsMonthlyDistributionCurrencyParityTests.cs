using System;
using MyERP.Accounting.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Accounting;

public class PaymentTermsMonthlyDistributionCurrencyParityTests
{
    [Fact]
    public void PaymentTermsTemplate_ReplaceTerms_ValidatesPortionsPositiveAndNoDuplicates()
    {
        var template = new PaymentTermsTemplate(Guid.NewGuid(), "  Split 50/50  ");
        template.Name.ShouldBe("Split 50/50");

        template.ReplaceTerms(new[]
        {
            (50m, 0, (string?)"Advance", (Guid?)null),
            (50m, 30, (string?)"Balance", (Guid?)null),
        });
        template.Terms.Count.ShouldBe(2);

        Should.Throw<BusinessException>(() => template.ReplaceTerms(new[]
        {
            (50m, 30, (string?)"Net 30", (Guid?)null),
            (50m, 30, (string?)"net 30", (Guid?)null),
        })).Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        Should.Throw<BusinessException>(() => template.ReplaceTerms(new[]
        {
            (0m, 0, (string?)"Zero", (Guid?)null),
            (100m, 30, (string?)"Full", (Guid?)null),
        })).Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);

        Should.Throw<BusinessException>(() => template.ReplaceTerms(new[]
        {
            (100m, -5, (string?)"Neg", (Guid?)null),
        })).Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);
    }

    [Fact]
    public void MonthlyDistribution_SetPercentages_RejectsNegativeAndDuplicateMonths()
    {
        var dist = new MonthlyDistribution(Guid.NewGuid(), "  Peak Season  ");
        dist.DistributionName.ShouldBe("Peak Season");

        Should.Throw<BusinessException>(() => dist.SetPercentages(new[]
        {
            (1, -10m),
            (2, 110m),
        })).Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);

        Should.Throw<BusinessException>(() => dist.SetPercentages(new[]
        {
            (1, 50m),
            (1, 50m),
        })).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public void CurrencyExchange_NormalizesCurrencies_AndValidateRejectsSameCurrencyOrNonPositiveRate()
    {
        var ce = new CurrencyExchange(Guid.NewGuid(), " usd ", " myr ", 4.45m, DateTime.UtcNow.Date);
        ce.Validate();
        ce.FromCurrency.ShouldBe("USD");
        ce.ToCurrency.ShouldBe("MYR");

        var same = new CurrencyExchange(Guid.NewGuid(), "myr", "MYR", 1m, DateTime.UtcNow.Date);
        Should.Throw<BusinessException>(() => same.Validate())
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var zero = new CurrencyExchange(Guid.NewGuid(), "USD", "MYR", 0m, DateTime.UtcNow.Date);
        Should.Throw<BusinessException>(() => zero.Validate())
            .Code.ShouldBe(MyERPDomainErrorCodes.AmountMustBePositive);
    }
}
