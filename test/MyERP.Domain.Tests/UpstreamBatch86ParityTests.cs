using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Authorization;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Users;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 86:
/// - DunningAppService.CreateAsync validates all referenced invoices share the same currency
///   (ERPNext dunning.py validate_same_currency) and defaults Currency &amp; ConversionRate from
///   the referenced Sales Invoice when omitted.
/// - PaymentEntryAppService.GetPaymentEntryTemplateAsync propagates document ExchangeRate to
///   both the header and Reference row for FX SalesInvoice, PurchaseInvoice, SalesOrder, and
///   PurchaseOrder instead of hardcoding 1m.
/// </summary>
public class UpstreamBatch86ParityTests
{
    [Fact]
    public async Task DunningCreate_RejectsMixedCurrencyInvoices_AndDefaultsFxFromInvoice()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "Demo Sdn Bhd") { CurrencyCode = "MYR" };

        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-DUN-USD", today.AddDays(-20))
        {
            DueDate = today.AddDays(-10),
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var myrSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-DUN-MYR", today.AddDays(-20))
        {
            DueDate = today.AddDays(-10),
            CurrencyCode = "MYR",
            ExchangeRate = 1.0m,
        };
        myrSi.AddItem(itemId, "Local", 1m, 100m, 0m);
        myrSi.Submit();
        myrSi.Post();

        var inserted = new List<Dunning>();
        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        dunningRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Dunning>().AsQueryable()));
        dunningRepo.InsertAsync(Arg.Do<Dunning>(d => inserted.Add(d)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<Dunning>()));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi, myrSi }.AsQueryable()));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<Company?>(company));

        var logRepo = Substitute.For<IRepository<DocumentActivityLog, Guid>>();
        logRepo.InsertAsync(Arg.Any<DocumentActivityLog>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<DocumentActivityLog>()));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();
        var currentUser = Substitute.For<ICurrentUser>();

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CompanyRestrictionEntry>().AsQueryable()));
        var restrictionService = new CompanyRestrictionValidationService(
            restrictionRepo,
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<Dunning, DunningDto>(Arg.Any<Dunning>())
            .Returns(ci =>
            {
                var d = ci.Arg<Dunning>();
                return new DunningDto { Id = d.Id, Currency = d.Currency, ConversionRate = d.ConversionRate };
            });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(restrictionService);
        lazy.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetRequiredService<IRepository<DocumentActivityLog, Guid>>().Returns(logRepo);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(currentUser);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var manager = new DunningManager(dunningRepo);
        var svc = new DunningAppService(dunningRepo, manager) { LazyServiceProvider = lazy };

        // Mixed USD + MYR invoices must be rejected
        var mixedEx = await Should.ThrowAsync<BusinessException>(() => svc.CreateAsync(new CreateDunningDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            PostingDate = today,
            OverduePayments = new[]
            {
                new CreateDunningOverdueDto { SalesInvoiceId = usdSi.Id, OutstandingAmount = 100m, DueDate = today.AddDays(-10), OverdueDays = 10 },
                new CreateDunningOverdueDto { SalesInvoiceId = myrSi.Id, OutstandingAmount = 100m, DueDate = today.AddDays(-10), OverdueDays = 10 },
            },
        }));
        mixedEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Single USD invoice with omitted Currency/ConversionRate inherits USD and 4.5m
        var dto = await svc.CreateAsync(new CreateDunningDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            PostingDate = today,
            OverduePayments = new[]
            {
                new CreateDunningOverdueDto { SalesInvoiceId = usdSi.Id, OutstandingAmount = 100m, DueDate = today.AddDays(-10), OverdueDays = 10 },
            },
        });

        dto.Currency.ShouldBe("USD");
        dto.ConversionRate.ShouldBe(4.5m);
        inserted.ShouldHaveSingleItem();
        inserted[0].Currency.ShouldBe("USD");
        inserted[0].ConversionRate.ShouldBe(4.5m);
    }

    [Fact]
    public async Task PaymentEntryTemplate_PreservesDocumentExchangeRateForFxSalesInvoiceAndPurchaseOrder()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var arId = Guid.NewGuid();
        var apId = Guid.NewGuid();
        var bankId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var company = new Company(companyId, "Demo Sdn Bhd")
        {
            CurrencyCode = "MYR",
            DefaultReceivableAccountId = arId,
            DefaultPayableAccountId = apId,
            DefaultBankAccountId = bankId,
        };
        var customer = new Customer(customerId, companyId, "US Client");
        var supplier = new Supplier(supplierId, companyId, "US Vendor");

        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-PE-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export", 1m, 100m, 0m);
        usdSi.Submit();
        usdSi.Post();

        var usdPo = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-PE-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.2m,
        };
        usdPo.AddItem(itemId, "Import", 1m, 80m, 0m);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(usdSi.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(usdSi));
        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.GetAsync(usdPo.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(usdPo));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(company));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(customer));
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(supplier));
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Account>().AsQueryable()));

        var authService = Substitute.For<IAbpAuthorizationService>();
        authService.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<IEnumerable<IAuthorizationRequirement>>())
            .Returns(Task.FromResult(AuthorizationResult.Success()));
        authService.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(Task.FromResult(AuthorizationResult.Success()));
        authService.CurrentPrincipal.Returns(new ClaimsPrincipal());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetRequiredService<IRepository<Customer, Guid>>().Returns(custRepo);
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(suppRepo);
        lazy.LazyGetRequiredService<IRepository<PurchaseOrder, Guid>>().Returns(poRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetRequiredService<IAuthorizationService>().Returns(authService);
        lazy.LazyGetRequiredService<IAbpAuthorizationService>().Returns(authService);

        var svc = new PaymentEntryAppService(
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            siRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IRepository<PaymentLedgerEntry, Guid>>(),
            null!, null!,
            Substitute.For<IRepository<DocumentActivityLog, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var siTemplate = await svc.GetPaymentEntryTemplateAsync("SalesInvoice", usdSi.Id);
        siTemplate.PaymentCurrency.ShouldBe("USD");
        siTemplate.ExchangeRate.ShouldBe(4.5m);
        siTemplate.References.ShouldHaveSingleItem();
        siTemplate.References[0].ExchangeRate.ShouldBe(4.5m);

        var poTemplate = await svc.GetPaymentEntryTemplateAsync("PurchaseOrder", usdPo.Id);
        poTemplate.PaymentCurrency.ShouldBe("USD");
        poTemplate.ExchangeRate.ShouldBe(4.2m);
        poTemplate.References.ShouldHaveSingleItem();
        poTemplate.References[0].ExchangeRate.ShouldBe(4.2m);
    }
}
