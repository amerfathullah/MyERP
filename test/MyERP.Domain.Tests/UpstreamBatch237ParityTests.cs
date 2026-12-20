using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.HumanResources;
using MyERP.HumanResources.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP;

public class UpstreamBatch237ParityTests
{
    [Fact]
    public async Task CostCenterAllocationService_GetActiveAllocationAsync_IncludesTimestampedValidFromOnSameDay()
    {
        var companyId = Guid.NewGuid();
        var mainCcId = Guid.NewGuid();
        var allocation = new CostCenterAllocation(
            Guid.NewGuid(), companyId, mainCcId, new DateTime(2026, 6, 1, 9, 30, 0))
        {
            IsActive = true
        };

        var allocRepo = Substitute.For<IRepository<CostCenterAllocation, Guid>>();
        allocRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { allocation }.AsQueryable()));

        var service = new CostCenterAllocationService(
            allocRepo,
            Substitute.For<IRepository<JournalEntry, Guid>>());

        // Timestamped ValidFrom on June 1 09:30 must still match asOfDate June 1 00:00
        var active = await service.GetActiveAllocationAsync(mainCcId, new DateTime(2026, 6, 1));
        active.ShouldNotBeNull();
        active!.Id.ShouldBe(allocation.Id);
    }

    [Fact]
    public async Task StockReservationManager_ValidateAvailabilityAsync_IncludesTimestampedSleOnAsOfDate()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();

        var sle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, warehouseId,
            postingDate: new DateTime(2026, 6, 15, 14, 30, 0),
            quantityChange: 20m,
            valuationRate: 10m,
            balanceQuantity: 20m,
            balanceValue: 200m);

        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<StockReservationEntry>().AsQueryable()));

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));

        var manager = new StockReservationManager(
            sreRepo,
            Substitute.For<IRepository<Bin, Guid>>(),
            sleRepo);

        // Reserving 15 on June 15 00:00 must see the 20 units received on June 15 14:30
        await Should.NotThrowAsync(() =>
            manager.ValidateAvailabilityAsync(itemId, warehouseId, 15m, asOfDate: new DateTime(2026, 6, 15)));
    }

    [Fact]
    public async Task LeaveAllocationAppService_GetBalanceAsync_ReturnsBalanceOnTimestampedToDate()
    {
        var companyId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var leaveTypeId = Guid.NewGuid();

        var allocation = new LeaveAllocation(
            Guid.NewGuid(), companyId, employeeId, leaveTypeId,
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), 14m);

        var repo = Substitute.For<IRepository<LeaveAllocation, Guid>>();
        repo.GetQueryableAsync().Returns(Task.FromResult(new[] { allocation }.AsQueryable()));

        var service = new LeaveAllocationAppService(repo, Substitute.For<IRepository<LeaveType, Guid>>());

        // Timestamped Dec 31 18:00 must still return 14 days (not 0)
        var balance = await service.GetBalanceAsync(employeeId, leaveTypeId, new DateTime(2026, 12, 31, 18, 0, 0));
        balance.ShouldBe(14m);
    }

    [Fact]
    public async Task ExchangeRateRevaluationService_GetEligibleAccountsAsync_IncludesTimestampedJeOnPostingDate()
    {
        var companyId = Guid.NewGuid();
        var usdAccountId = Guid.NewGuid();
        var jeId = Guid.NewGuid();

        var usdAccount = new Account(usdAccountId, companyId, "1120", "USD Bank", AccountType.Asset)
        {
            Currency = "USD",
            IsGroup = false,
        };

        var je = new JournalEntry(jeId, companyId, Guid.NewGuid(), new DateTime(2026, 12, 31, 17, 15, 0));
        je.AddLine(usdAccountId, 1000m, isDebit: true);
        je.AddLine(Guid.NewGuid(), 1000m, isDebit: false);
        je.Post();

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { usdAccount }.AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { je }.AsQueryable()));

        var lineRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();
        lineRepo.GetQueryableAsync().Returns(Task.FromResult(je.Lines.AsQueryable()));

        var rateRepo = Substitute.For<IRepository<CurrencyExchange, Guid>>();
        rateRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CurrencyExchange>().AsQueryable()));
        var exchangeProvider = Substitute.For<ICurrencyExchangeProvider>();
        exchangeProvider.FetchRateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>()).Returns(4.5m);
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);

        var exchangeService = new CurrencyExchangeService(
            rateRepo,
            exchangeProvider,
            NullLogger<CurrencyExchangeService>.Instance)
        {
            LazyServiceProvider = lazyProvider
        };

        var service = new ExchangeRateRevaluationService(accountRepo, jeRepo, lineRepo, exchangeService);

        // Timestamped Dec 31 17:15 JE must be included when revaluating as of Dec 31 00:00
        var eligible = await service.GetEligibleAccountsAsync(companyId, "MYR", new DateTime(2026, 12, 31));
        eligible.Count.ShouldBe(1);
        eligible[0].AccountId.ShouldBe(usdAccountId);
        eligible[0].BalanceInCompanyCurrency.ShouldBe(1000m);
    }
}
