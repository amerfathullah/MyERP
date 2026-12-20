using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP;

public class UpstreamBatch239ParityTests
{
    [Fact]
    public async Task OpeningBalanceAppService_CreateOpeningPurchaseInvoicesAsync_SetsSupplierInvoiceNumber_PR72107()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var payableAccountId = Guid.NewGuid();
        var tempOpeningId = Guid.NewGuid();

        var company = new Company(companyId, "Opening PI Co")
        {
            DefaultPayableAccountId = payableAccountId
        };
        var tempOpening = new Account(tempOpeningId, companyId, "3999", "Temporary Opening", AccountType.Equity)
        {
            AccountSubType = AccountSubType.TemporaryOpening
        };
        var openFy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(tempOpening);

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { openFy }.AsQueryable()));

        var insertedPis = new List<PurchaseInvoice>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.InsertAsync(Arg.Any<PurchaseInvoice>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pi = ci.Arg<PurchaseInvoice>();
                insertedPis.Add(pi);
                return Task.FromResult(pi);
            });

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<JournalEntry>()));

        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.InsertAsync(Arg.Any<PaymentLedgerEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<PaymentLedgerEntry>()));

        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        numberGen.GenerateAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<DateTime?>())
            .Returns("PINV-OPEN-001", "PINV-OPEN-002");

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazyProvider.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazyProvider.LazyGetService<ICurrentTenant>().Returns(currentTenant);
        lazyProvider.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentTenant);

        var pleService = new PaymentLedgerService(pleRepo)
        {
            LazyServiceProvider = lazyProvider
        };

        var service = new OpeningBalanceAppService(
            jeRepo,
            Substitute.For<IRepository<JournalEntryLine, Guid>>(),
            accountRepo,
            companyRepo,
            fyRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            piRepo,
            numberGen,
            pleService)
        {
            LazyServiceProvider = lazyProvider
        };

        var result = await service.CreateOpeningPurchaseInvoicesAsync(new CreateOpeningInvoicesDto
        {
            CompanyId = companyId,
            PostingDate = new DateTime(2026, 1, 1),
            Invoices = new List<OpeningInvoiceLineDto>
            {
                new()
                {
                    SupplierId = supplierId,
                    ItemId = itemId,
                    OutstandingAmount = 500m,
                    SupplierInvoiceNumber = "  SUP-INV-001  "
                },
                new()
                {
                    SupplierId = supplierId,
                    ItemId = itemId,
                    OutstandingAmount = 250m,
                    SupplierInvoiceNumber = "   "
                }
            }
        });

        result.Created.ShouldBe(2);
        result.Failed.ShouldBe(0);
        insertedPis.Count.ShouldBe(2);
        insertedPis[0].SupplierInvoiceNumber.ShouldBe("SUP-INV-001");
        insertedPis[1].SupplierInvoiceNumber.ShouldBeNull();
    }

    [Fact]
    public void ItemDetailsResolverService_PreservesExplicitEnteredZeroRate_PR71707()
    {
        // Explicit 0 entered without discount/margin -> keep zero rate
        var keep = ItemDetailsResolverService.ShouldKeepEnteredZeroRate(
            enteredRate: 0m,
            rateWasLeftOut: false);
        keep.ShouldBeTrue();

        ItemDetailsResolverService.ResolveRatePreservingEnteredZero(
            currentRate: 0m,
            calculatedRate: 120m,
            hasPricingRules: false,
            keepZeroRate: keep)
            .ShouldBe(0m);

        // Pricing rules still take precedence over entered 0
        ItemDetailsResolverService.ResolveRatePreservingEnteredZero(
            currentRate: 0m,
            calculatedRate: 95m,
            hasPricingRules: true,
            keepZeroRate: keep)
            .ShouldBe(95m);

        // Omitted (null / rateWasLeftOut) rate falls back to calculated price-list rate
        ItemDetailsResolverService.ShouldKeepEnteredZeroRate(
            enteredRate: null,
            rateWasLeftOut: true).ShouldBeFalse();
        ItemDetailsResolverService.ResolveRatePreservingEnteredZero(
            currentRate: 0m,
            calculatedRate: 120m,
            hasPricingRules: false,
            keepZeroRate: false)
            .ShouldBe(120m);

        // Explicit 0 combined with discount/margin does NOT freeze rate at 0
        ItemDetailsResolverService.ShouldKeepEnteredZeroRate(
            enteredRate: 0m,
            rateWasLeftOut: false,
            discountPercentage: 10m).ShouldBeFalse();
    }
}
