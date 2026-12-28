using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Accounting;

public abstract class AccountingTemplatesAndCurrencyParityAppServiceTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task PaymentTermsTemplateAppService_UpdatesInPlaceWithoutPkConflict_AndEnforcesUniqueness()
    {
        var service = GetRequiredService<IPaymentTermsTemplateAppService>();

        var created = await service.CreateAsync(new CreateUpdatePaymentTermsTemplateDto
        {
            Name = "Net 30/60 Parity",
            Terms =
            [
                new CreatePaymentTermDto { CreditDays = 30, InvoicePortion = 40m, Description = "First" },
                new CreatePaymentTermDto { CreditDays = 60, InvoicePortion = 60m, Description = "Second" },
            ],
        });
        created.Terms.Length.ShouldBe(2);

        // Duplicate name rejected case-insensitively
        var dupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdatePaymentTermsTemplateDto
        {
            Name = "net 30/60 parity",
            Terms =
            [
                new CreatePaymentTermDto { CreditDays = 30, InvoicePortion = 100m, Description = "Full" },
            ],
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        // In-place update replaces terms without soft-delete + PK collision
        var updated = await service.UpdateAsync(created.Id, new CreateUpdatePaymentTermsTemplateDto
        {
            Name = "Net 45 Parity",
            Terms =
            [
                new CreatePaymentTermDto { CreditDays = 45, InvoicePortion = 100m, Description = "Net 45" },
            ],
        });
        updated.Id.ShouldBe(created.Id);
        updated.Name.ShouldBe("Net 45 Parity");
        updated.Terms.Length.ShouldBe(1);
        updated.Terms[0].CreditDays.ShouldBe(45);

        // Reload confirms persisted changes
        var reloaded = await service.GetAsync(created.Id);
        reloaded.Name.ShouldBe("Net 45 Parity");
        reloaded.Terms.Single().CreditDays.ShouldBe(45);
    }

    [Fact]
    public async Task MonthlyDistributionAppService_EnforcesUniqueName_AndThrowsEntityNotFoundOnMissingGet()
    {
        var service = GetRequiredService<IMonthlyDistributionAppService>();

        var percentages = Enumerable.Range(1, 12)
            .Select(m => new MonthlyDistributionPercentageDto { Month = m, PercentageAllocation = m == 12 ? 12m : 8m })
            .ToList();

        var created = await service.CreateAsync(new CreateUpdateMonthlyDistributionDto
        {
            DistributionName = "Seasonal Parity 2026",
            Percentages = percentages,
        });
        created.Percentages.Count.ShouldBe(12);

        var dupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateMonthlyDistributionDto
        {
            DistributionName = "seasonal parity 2026",
            Percentages = percentages,
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);

        var missingEx = await Should.ThrowAsync<BusinessException>(() => service.GetAsync(Guid.NewGuid()));
        missingEx.Code.ShouldBe(MyERPDomainErrorCodes.EntityNotFound);
    }

    [Fact]
    public async Task CurrencyExchangeAppService_RejectsSameCurrency_AndDuplicateSameDayPair()
    {
        var service = GetRequiredService<ICurrencyExchangeAppService>();
        var rateDate = new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc);

        var sameEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateCurrencyExchangeDto
        {
            FromCurrency = "usd",
            ToCurrency = "USD",
            ExchangeRate = 1m,
            Date = rateDate,
        }));
        sameEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var created = await service.CreateAsync(new CreateCurrencyExchangeDto
        {
            FromCurrency = " sgd ",
            ToCurrency = " myr ",
            ExchangeRate = 3.45m,
            Date = rateDate,
        });
        created.FromCurrency.ShouldBe("SGD");
        created.ToCurrency.ShouldBe("MYR");

        var dupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateCurrencyExchangeDto
        {
            FromCurrency = "SGD",
            ToCurrency = "MYR",
            ExchangeRate = 3.50m,
            Date = rateDate.AddHours(6),
        }));
        dupEx.Code.ShouldBe(MyERPDomainErrorCodes.DuplicateRecord);
    }
}
