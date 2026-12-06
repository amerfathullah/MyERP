using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Users;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 87:
/// - InvoiceDiscountingAppService.GetEligibleInvoicesAsync returns OutstandingAmount in
///   company base currency (matching GL sanction/disbursement posting currency).
/// - PaymentRequestAppService.PayAsync propagates the referenced foreign-currency document's
///   ExchangeRate into CreatePaymentEntryDto instead of defaulting to 1m.
/// </summary>
public class UpstreamBatch87ParityTests
{
    [Fact]
    public async Task InvoiceDiscounting_GetEligibleInvoices_ReturnsBaseCurrencyOutstanding()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "Demo Sdn Bhd") { CurrencyCode = "MYR" };
        var customer = new Customer(customerId, companyId, "US Buyer");

        // 1000 USD invoice, 200 USD paid => 800 USD outstanding @ 4.50 = 3600 MYR
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-DISC-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            AmountPaid = 200m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 1000m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var discRepo = Substitute.For<IRepository<InvoiceDiscounting, Guid>>();
        discRepo.WithDetailsAsync(Arg.Any<Expression<Func<InvoiceDiscounting, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<InvoiceDiscounting>().AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(company));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);

        var svc = new InvoiceDiscountingAppService(
            new InvoiceDiscountingService(),
            discRepo,
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            siRepo,
            custRepo,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var eligible = await svc.GetEligibleInvoicesAsync(companyId);

        eligible.ShouldHaveSingleItem();
        eligible[0].InvoiceId.ShouldBe(usdSi.Id);
        eligible[0].OutstandingAmount.ShouldBe(3600m);
    }

    [Fact]
    public async Task PaymentRequest_PayAsync_PropagatesReferenceInvoiceExchangeRateToPaymentEntry()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var bankId = Guid.NewGuid();
        var arId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "Demo Sdn Bhd")
        {
            CurrencyCode = "MYR",
            DefaultBankAccountId = bankId,
            DefaultReceivableAccountId = arId,
        };

        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-PR-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);

        var pr = new PaymentRequest(
            Guid.NewGuid(), companyId, "SalesInvoice", usdSi.Id, customerId, "Customer", 100m)
        {
            Currency = "USD",
            ReferenceNumber = "SI-PR-USD",
        };
        pr.Submit();

        var prRepo = Substitute.For<IRepository<PaymentRequest, Guid>>();
        prRepo.GetAsync(pr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(pr));
        prRepo.UpdateAsync(Arg.Any<PaymentRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<PaymentRequest>()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(company));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(usdSi.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<SalesInvoice?>(usdSi));

        CreatePaymentEntryDto? capturedPeInput = null;
        var peService = Substitute.For<IPaymentEntryAppService>();
        peService.CreateAsync(Arg.Do<CreatePaymentEntryDto>(x => capturedPeInput = x))
            .Returns(Task.FromResult(new PaymentEntryDto { Id = Guid.NewGuid() }));
        peService.SubmitAsync(Arg.Any<Guid>()).Returns(Task.FromResult(new PaymentEntryDto()));
        peService.PostAsync(Arg.Any<Guid>()).Returns(Task.FromResult(new PaymentEntryDto()));

        var logRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        logRepo.InsertAsync(Arg.Any<DocumentActivityLog>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<DocumentActivityLog>()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<PaymentRequest, PaymentRequestDto>(Arg.Any<PaymentRequest>())
            .Returns(new PaymentRequestDto { Id = pr.Id, Currency = "USD" });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IPaymentEntryAppService>().Returns(peService);
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(logRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(Substitute.For<ICurrentUser>());
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(Substitute.For<ICurrentTenant>());
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var svc = new PaymentRequestAppService(prRepo) { LazyServiceProvider = lazy };
        await svc.PayAsync(pr.Id);

        capturedPeInput.ShouldNotBeNull();
        capturedPeInput!.PaymentCurrency.ShouldBe("USD");
        capturedPeInput.ExchangeRate.ShouldBe(4.5m);
    }
}
