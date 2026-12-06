using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Linq;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 83:
/// - SalesInvoiceAppService.CalculateLoyaltyEligibleBaseAmount deducts LoyaltyRedemptionAmount
///   and submitted returns in company base currency (ERPNext sales_invoice/services/loyalty.py).
/// - LoyaltyPointService.GetTotalSpentAsync exposes cumulative spend for tier upgrade on earn.
/// - EInvoiceAppService.GetSalesStatusReportAsync &amp; GetPurchaseStatusReportAsync convert
///   FX GrandTotal and TaxAmount to MYR company currency.
/// </summary>
public class UpstreamBatch83ParityTests
{
    [Fact]
    public void LoyaltyEligibleBaseAmount_DeductsRedemptionAndReturnsInCompanyCurrency()
    {
        // USD 200 grand total, USD 40 redeemed via loyalty points @ FX 4.50 => 720 MYR net of redemption
        // Minus MYR 45 returned (USD 10 @ 4.50) => 675 MYR eligible
        var eligible = SalesInvoiceAppService.CalculateLoyaltyEligibleBaseAmount(
            invoiceGrandTotal: 200m,
            loyaltyRedemptionAmount: 40m,
            invoiceExchangeRate: 4.5m,
            returnedBaseAmount: 45m);

        eligible.ShouldBe(675m);

        // Redemption + returns exceeding grand total clamps at 0
        var clamped = SalesInvoiceAppService.CalculateLoyaltyEligibleBaseAmount(
            invoiceGrandTotal: 50m,
            loyaltyRedemptionAmount: 40m,
            invoiceExchangeRate: 4.0m,
            returnedBaseAmount: 100m);

        clamped.ShouldBe(0m);
    }

    [Fact]
    public async Task LoyaltyPointService_EarnPoints_UsesCumulativeTotalSpentForTierUpgrade()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var program = new LoyaltyProgram(Guid.NewGuid(), companyId, "Rewards", conversionFactor: 10m);
        program.AddTier("Bronze", 0m, collectionFactor: 1m, redemptionFactor: 0.1m);
        program.AddTier("Gold", 1000m, collectionFactor: 2m, redemptionFactor: 0.2m);

        // Prior earning entry: 100 points × conversionFactor 10 = RM 1,000 historical spend
        var priorEarn = new LoyaltyPointEntry(
            Guid.NewGuid(), companyId, customerId, program.Id, points: 100, today.AddDays(-10));

        var programRepo = Substitute.For<IRepository<LoyaltyProgram, Guid>>();
        programRepo.GetAsync(program.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(program));

        var entryRepo = Substitute.For<IRepository<LoyaltyPointEntry, Guid>>();
        entryRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { priorEarn }.AsQueryable()));
        entryRepo.InsertAsync(Arg.Any<LoyaltyPointEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<LoyaltyPointEntry>()));

        var service = new LoyaltyPointService(programRepo, entryRepo);

        var totalSpent = await service.GetTotalSpentAsync(customerId, program.Id);
        totalSpent.ShouldBe(1000m);

        // New RM 100 invoice qualifies for Gold (2x) because totalSpent (1000) + 100 >= 1000
        var entry = await service.EarnPointsAsync(
            program.Id, customerId, companyId,
            eligibleAmount: 100m,
            totalSpent: totalSpent,
            postingDate: today,
            invoiceType: "SalesInvoice",
            invoiceId: Guid.NewGuid());

        entry.ShouldNotBeNull();
        entry!.TierName.ShouldBe("Gold");
        entry.Points.ShouldBe(20); // FLOOR(100 / 10) * 2
    }

    [Fact]
    public async Task EInvoiceStatusReports_ConvertForeignCurrencyTotalsAndTaxToMyr()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = DateTime.UtcNow.Date;

        var customer = new Customer(customerId, companyId, "Global Buyer");
        var supplier = new Supplier(supplierId, companyId, "Overseas Vendor");

        // USD Sales Invoice: 100 + 6 tax = 106 USD @ 4.5 => 477 MYR grand total, 27 MYR tax
        var usdSi = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-STAT-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
        };
        usdSi.AddItem(itemId, "Export Item", 1m, 100m, 6m);

        // USD Purchase Invoice: 50 + 5 tax = 55 USD @ 4.0 => 220 MYR grand total, 20 MYR tax
        var usdPi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PI-STAT-USD", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.0m,
        };
        usdPi.AddItem(itemId, "Import Item", 1m, 50m, 5m);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdSi }.AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdPi }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));
        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        subRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<EInvoiceSubmission>().AsQueryable()));

        var asyncExecuter = Substitute.For<IAsyncQueryableExecuter>();
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<LhdnStatusReportItemDto>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<LhdnStatusReportItemDto>>().ToList()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IAsyncQueryableExecuter>().Returns(asyncExecuter);

        var svc = new EInvoiceAppService(
            null!, null!, null!, null!, null!, null!,
            subRepo,
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            siRepo,
            piRepo,
            custRepo,
            suppRepo,
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = lazy,
        };

        var salesReport = await svc.GetSalesStatusReportAsync(new LhdnStatusReportRequestDto { CompanyId = companyId });
        salesReport.ShouldHaveSingleItem();
        salesReport[0].GrandTotal.ShouldBe(477m);
        salesReport[0].TaxAmount.ShouldBe(27m);

        var purchaseReport = await svc.GetPurchaseStatusReportAsync(new LhdnStatusReportRequestDto { CompanyId = companyId });
        purchaseReport.ShouldHaveSingleItem();
        purchaseReport[0].GrandTotal.ShouldBe(220m);
        purchaseReport[0].TaxAmount.ShouldBe(20m);
    }
}
