using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 102 (upstream ERPNext PRs #70630, #71052, #70405, #71054):
/// - AccountClosingBalanceService preserves closing balance rows with foreign-currency-only balances (PR #70630).
/// - MasterProductionScheduleAppService.FetchSalesOrdersAsync sorts undated SOs first (PR #71052).
/// - DeliveryScheduleService.SyncScheduleWithItem sorts undated schedules first and tie-breaks by CreationTime (PR #71052).
/// - HolidayList.GetHolidaysInRange includes holidays on the first visible day (inclusive start, exclusive end) (PR #70405).
/// - SalesRegisterAppService.GetItemWiseSalesRegisterAsync keeps empty ItemCode for non-item rows (PR #71054).
/// </summary>
public class UpstreamBatch102ParityTests
{
    [Fact]
    public async Task AccountClosingBalance_KeepsForeignCurrencyOnlyBalanceRows_PR70630()
    {
        var companyId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var closingDate = new DateTime(2026, 9, 30);

        AccountClosingBalanceService.HasBalance(0m, 0m, 100m, 0m).ShouldBeTrue();
        AccountClosingBalanceService.HasBalance(100m, 100m, 25m, 20m).ShouldBeTrue();
        AccountClosingBalanceService.HasBalance(100m, 100m, 25m, 25m).ShouldBeFalse();

        var je = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 9, 15));
        je.AddLine(accountId, isDebit: true, amount: 1m);
        je.AddLine(Guid.NewGuid(), isDebit: false, amount: 1m);
        je.Post();

        // Zero base-currency amount but non-zero account-currency balance (e.g. FX-only entry)
        var fcLine = new JournalEntryLine(Guid.NewGuid(), je.Id, accountId, 0m, isDebit: true)
        {
            AccountCurrency = "USD",
            AmountInAccountCurrency = 50m,
        };

        var inserted = new List<AccountClosingBalance>();
        var cbRepo = Substitute.For<IRepository<AccountClosingBalance, Guid>>();
        cbRepo.GetListAsync(Arg.Any<Expression<Func<AccountClosingBalance, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<AccountClosingBalance>()));
        cbRepo.InsertAsync(Arg.Any<AccountClosingBalance>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var cb = ci.Arg<AccountClosingBalance>();
                inserted.Add(cb);
                return Task.FromResult(cb);
            });

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<JournalEntry> { je }));
        var lineRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();
        lineRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntryLine, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<JournalEntryLine> { fcLine }));

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);

        var svc = new AccountClosingBalanceService(cbRepo, jeRepo, lineRepo)
        {
            LazyServiceProvider = lazyProvider,
        };

        var count = await svc.BuildForPeriodAsync(companyId, closingDate, "2026-09");

        count.ShouldBe(1);
        inserted.ShouldHaveSingleItem();
        inserted[0].AccountId.ShouldBe(accountId);
    }

    [Fact]
    public async Task MasterProductionSchedule_FetchSalesOrders_SortsUndatedOrdersFirst_PR71052()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var mpsId = Guid.NewGuid();

        var mps = new MasterProductionSchedule(mpsId, companyId, "MPS-102", new DateTime(2026, 9, 1), new DateTime(2026, 9, 1));

        var datedSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-DATED", new DateTime(2026, 9, 5))
        {
            DeliveryDate = new DateTime(2026, 9, 20),
        };
        datedSo.AddItem(itemId, "Part", 5m, 10m, 0m);
        datedSo.Submit();

        var undatedSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-UNDATED", new DateTime(2026, 9, 6))
        {
            DeliveryDate = null,
        };
        undatedSo.AddItem(itemId, "Part", 3m, 10m, 0m);
        undatedSo.Submit();

        var mpsRepo = Substitute.For<IRepository<MasterProductionSchedule, Guid>>();
        mpsRepo.GetAsync(mpsId, true, Arg.Any<CancellationToken>()).Returns(Task.FromResult(mps));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { datedSo, undatedSo }.AsQueryable()));
        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        var ppRepo = Substitute.For<IRepository<ProductionPlan, Guid>>();
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        var leadTimeSvc = new MasterProductionScheduleService(itemRepo, bomRepo);

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<MasterProductionSchedule, MasterProductionScheduleDto>(Arg.Any<MasterProductionSchedule>())
            .Returns(new MasterProductionScheduleDto { Id = mpsId });

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazyProvider.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazyProvider.LazyGetService<IObjectMapper>().Returns(mapper);
        lazyProvider.LazyGetRequiredService<IObjectMapper>().Returns(mapper);

        var svc = new MasterProductionScheduleAppService(mpsRepo, soRepo, mrRepo, ppRepo, bomRepo, numGen, leadTimeSvc)
        {
            LazyServiceProvider = lazyProvider,
        };

        await svc.FetchSalesOrdersAsync(mpsId, new FetchSalesOrdersDto());

        mps.SalesOrders.Count.ShouldBe(2);
        mps.SalesOrders[0].SalesOrderId.ShouldBe(undatedSo.Id);
        mps.SalesOrders[1].SalesOrderId.ShouldBe(datedSo.Id);
    }

    [Fact]
    public void DeliverySchedule_SyncScheduleWithItem_SortsUndatedFirstAndTieBreaksByCreation_PR71052()
    {
        var soId = Guid.NewGuid();
        var soItemId = Guid.NewGuid();
        var svc = new DeliveryScheduleService();

        var dated = new DeliveryScheduleEntry(Guid.NewGuid(), soId, soItemId, new DateTime(2026, 9, 20), 5m);
        typeof(DeliveryScheduleEntry).GetProperty("CreationTime")!.SetValue(dated, new DateTime(2026, 9, 1));

        var undatedLater = new DeliveryScheduleEntry(Guid.NewGuid(), soId, soItemId, default, 4m);
        typeof(DeliveryScheduleEntry).GetProperty("CreationTime")!.SetValue(undatedLater, new DateTime(2026, 9, 3));

        var undatedEarlier = new DeliveryScheduleEntry(Guid.NewGuid(), soId, soItemId, default, 4m);
        typeof(DeliveryScheduleEntry).GetProperty("CreationTime")!.SetValue(undatedEarlier, new DateTime(2026, 9, 2));

        var kept = svc.SyncScheduleWithItem(new List<DeliveryScheduleEntry> { dated, undatedLater, undatedEarlier }, 6m, soId, soItemId);

        kept.Count.ShouldBe(2);
        kept[0].Id.ShouldBe(undatedEarlier.Id);
        kept[0].ScheduledQty.ShouldBe(4m);
        kept[1].Id.ShouldBe(undatedLater.Id);
        kept[1].ScheduledQty.ShouldBe(2m);
    }

    [Fact]
    public void HolidayList_GetHolidaysInRange_IncludesFirstVisibleDayAndExcludesEnd_PR70405()
    {
        var hl = new HolidayList(Guid.NewGuid(), Guid.NewGuid(), "MY 2026", 2026);
        hl.AddHoliday(new Holiday(Guid.NewGuid(), hl.Id, new DateTime(2026, 8, 31), "Merdeka"));
        hl.AddHoliday(new Holiday(Guid.NewGuid(), hl.Id, new DateTime(2026, 9, 16), "Malaysia Day"));
        hl.AddHoliday(new Holiday(Guid.NewGuid(), hl.Id, new DateTime(2026, 10, 1), "Next Month Boundary"));

        var inRange = hl.GetHolidaysInRange(new DateTime(2026, 8, 31), new DateTime(2026, 10, 1));

        inRange.Count.ShouldBe(2);
        inRange[0].Description.ShouldBe("Merdeka");
        inRange[1].Description.ShouldBe("Malaysia Day");
    }

    [Fact]
    public async Task ItemWiseSalesRegister_EmptyItemId_KeepsBlankItemCode_PR71054()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var issueDate = new DateTime(2026, 9, 12);

        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-NOITEM-102", issueDate);
        si.AddItem(Guid.NewGuid(), "Ad-hoc Consulting Fee", 1m, 300m, 0m);
        si.Submit();
        si.Post();
        si.Items.First().ItemId = Guid.Empty;

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { si }.AsQueryable()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Customer(customerId, companyId, "Walk-In") }.AsQueryable()));
        var cgRepo = Substitute.For<IRepository<CustomerGroup, Guid>>();
        cgRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CustomerGroup>().AsQueryable()));
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.WithDetailsAsync(Arg.Any<Expression<Func<DeliveryNote, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<DeliveryNote>().AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Item>().AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();

        var svc = new SalesRegisterAppService(siRepo, peRepo, custRepo, cgRepo, jeRepo, soRepo, dnRepo, itemRepo, igRepo);

        var report = await svc.GetItemWiseReportAsync(new ItemWiseSalesRegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Items.ShouldHaveSingleItem();
        report.Items[0].ItemCode.ShouldBe(string.Empty);
        report.Items[0].ItemName.ShouldBe("Ad-hoc Consulting Fee");
    }
}
