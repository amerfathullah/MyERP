using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch234ParityTests
{
    [Fact]
    public void ItemPrice_CouponCode_PricingRule_DateOnlyValidityWindow_AllowsTimestampedValidUptoDay()
    {
        var itemId = Guid.NewGuid();
        var price = new ItemPrice(Guid.NewGuid(), itemId, Guid.NewGuid(), 100m, "Nos", "MYR")
        {
            ValidFrom = new DateTime(2026, 6, 1),
            ValidUpto = new DateTime(2026, 6, 30),
        };
        price.IsValidOnDate(new DateTime(2026, 6, 30, 23, 59, 59)).ShouldBeTrue();
        price.IsValidOnDate(new DateTime(2026, 7, 1, 0, 0, 0)).ShouldBeFalse();

        var coupon = new CouponCode(Guid.NewGuid(), "SAVE10", "Save 10", CouponType.Promotional, Guid.NewGuid())
        {
            ValidFrom = new DateTime(2026, 6, 1),
            ValidUpto = new DateTime(2026, 6, 30),
        };
        coupon.IsValid(new DateTime(2026, 6, 30, 23, 59, 59)).ShouldBeTrue();
        coupon.IsValid(new DateTime(2026, 7, 1, 0, 0, 0)).ShouldBeFalse();

        var rule = new PricingRule(Guid.NewGuid(), "June Promo", PricingRuleApplyOn.ItemCode, PricingRuleType.Discount)
        {
            ApplyOnId = itemId,
            ValidFrom = new DateTime(2026, 6, 1),
            ValidUpto = new DateTime(2026, 6, 30),
        };
        rule.Matches(itemId, null, 1m, 100m, new DateTime(2026, 6, 30, 23, 59, 59)).ShouldBeTrue();
        rule.Matches(itemId, null, 1m, 100m, new DateTime(2026, 7, 1, 0, 0, 0)).ShouldBeFalse();
    }

    [Fact]
    public async Task LoyaltyPointService_GetAvailablePointsAsync_IncludesPointsExpiringOnTimestampedAsOfDay()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var programId = Guid.NewGuid();

        var earn = new LoyaltyPointEntry(
            Guid.NewGuid(), companyId, customerId, programId, 250,
            new DateTime(2026, 1, 15, 10, 0, 0),
            expiryDate: new DateTime(2026, 6, 30));

        var entryRepo = Substitute.For<IRepository<LoyaltyPointEntry, Guid>>();
        entryRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { earn }.AsQueryable()));

        var service = new LoyaltyPointService(Substitute.For<IRepository<LoyaltyProgram, Guid>>(), entryRepo);

        // Timestamped check on expiry day must still treat points as valid
        (await service.GetAvailablePointsAsync(customerId, programId, new DateTime(2026, 6, 30, 18, 45, 0)))
            .ShouldBe(250);

        // Next day: expired
        (await service.GetAvailablePointsAsync(customerId, programId, new DateTime(2026, 7, 1, 0, 0, 0)))
            .ShouldBe(0);
    }

    [Fact]
    public async Task JournalEntryAppService_PostAsync_BlocksTimestampedEntryOnAccountsFrozenTillDate()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var jeId = Guid.NewGuid();

        var company = new Company(companyId, "Frozen JE Co")
        {
            AccountsFrozenTillDate = new DateTime(2026, 3, 31)
        };
        var je = new JournalEntry(jeId, companyId, fyId, new DateTime(2026, 3, 31, 15, 30, 0));
        je.AddLine(Guid.NewGuid(), 100m, isDebit: true);
        je.AddLine(Guid.NewGuid(), 100m, isDebit: false);

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetAsync(jeId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(je);

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var svc = new JournalEntryAppService(
            jeRepo,
            Substitute.For<IDocumentNumberGenerator>(),
            companyRepo,
            Substitute.For<IRepository<AccountingPeriod, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>());

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.PostAsync(jeId));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);
    }

    [Fact]
    public async Task StockPostingService_PostStockEntryAsync_BlocksTimestampedEntryOnStockFrozenUptoDay()
    {
        var companyId = Guid.NewGuid();
        var company = new Company(companyId, "Frozen Stock Co")
        {
            StockFrozenUpto = new DateTime(2026, 3, 31)
        };

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var service = new StockPostingService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            companyRepo,
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>(),
            binService: null!,
            valuationService: null!,
            bomSecondaryItemRepository: Substitute.For<IRepository<BomSecondaryItem, Guid>>());

        var se = new StockEntry(
            Guid.NewGuid(), companyId, StockEntryType.MaterialReceipt,
            new DateTime(2026, 3, 31, 15, 30, 0));

        var ex = await Should.ThrowAsync<BusinessException>(() => service.PostStockEntryAsync(se));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.StockFrozenPeriod);
    }
}
