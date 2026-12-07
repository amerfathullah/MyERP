using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.DistributedLocking;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP;

public class UpstreamBatch124ParityTests
{
    [Fact]
    public async Task ItemWiseSalesAndPurchaseRegisters_OrderByPostingDateDescAndBlankItemGroupLast_PR71007()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemWithGroupA = Guid.NewGuid();
        var itemWithGroupZ = Guid.NewGuid();
        var itemBlankGroup = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 5);

        var items = new[]
        {
            new Item(itemWithGroupA, companyId, "ITEM-A", "Bolt", ItemType.Goods) { ItemGroup = "Alpha" },
            new Item(itemWithGroupZ, companyId, "ITEM-Z", "Nut", ItemType.Goods) { ItemGroup = "Zeta" },
            new Item(itemBlankGroup, companyId, "ITEM-BLANK", "Misc", ItemType.Goods) { ItemGroup = string.Empty },
        };

        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SINV-124", postingDate);
        si.AddItem(itemBlankGroup, "Misc", 1m, 10m, 0m);
        si.AddItem(itemWithGroupA, "Bolt", 1m, 20m, 0m);
        si.AddItem(itemWithGroupZ, "Nut", 1m, 30m, 0m);
        si.Submit();
        si.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { si }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(_ => Task.FromResult(items.AsQueryable()));

        var lazySales = Substitute.For<IAbpLazyServiceProvider>();
        lazySales.LazyGetService<IRepository<Item, Guid>>().Returns(itemRepo);

        var salesSvc = new SalesRegisterAppService(
            siRepo,
            Substitute.For<IRepository<PaymentEntry, Guid>>())
        { LazyServiceProvider = lazySales };

        var salesReport = await salesSvc.GetItemWiseReportAsync(new ItemWiseSalesRegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 31),
        });

        // For DESC order, MariaDB places non-empty groups descending ("Zeta", "Alpha") and blank groups LAST
        salesReport.Items.Select(r => r.ItemGroup).ShouldBe(new[] { "Zeta", "Alpha", "" });

        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, supplierId, "PINV-124", postingDate);
        pi.AddItem(itemBlankGroup, "Misc", 1m, 10m, 0m);
        pi.AddItem(itemWithGroupA, "Bolt", 1m, 20m, 0m);
        pi.AddItem(itemWithGroupZ, "Nut", 1m, 30m, 0m);
        pi.Submit();
        pi.Post();

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { pi }.AsQueryable()));

        var purchaseSvc = new PurchaseRegisterAppService(
            piRepo,
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            itemRepository: itemRepo);

        var purchaseReport = await purchaseSvc.GetItemWiseReportAsync(new ItemWiseRegisterFilterDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 31),
        });

        purchaseReport.Items.Select(r => r.ItemGroup).ShouldBe(new[] { "Zeta", "Alpha", "" });
    }

    [Fact]
    public async Task PickList_AcquiresPerItemAllocationLocksInDeterministicSortedOrder_PR71051()
    {
        var companyId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var itemHigh = Guid.Parse("ffffffff-0000-0000-0000-000000000002");
        var itemLow = Guid.Parse("00000001-0000-0000-0000-000000000001");

        var pl = new PickList(Guid.NewGuid(), companyId, "Delivery");
        pl.AddItem(itemHigh, whId, 2m);
        pl.AddItem(itemLow, whId, 3m);
        pl.AddItem(itemHigh, whId, 1m); // Duplicate item -> locked once

        var expectedKeys = new[]
        {
            $"pick-allocate:{itemLow:N}",
            $"pick-allocate:{itemHigh:N}",
        };
        PickListAppService.GetSortedPickAllocationLockKeys(pl).ShouldBe(expectedKeys);

        var acquiredKeys = new List<string>();
        var disposedCount = 0;

        var lockHandle = Substitute.For<IAbpDistributedLockHandle>();
        lockHandle.DisposeAsync().Returns(_ =>
        {
            disposedCount++;
            return ValueTask.CompletedTask;
        });

        var distributedLock = Substitute.For<IAbpDistributedLock>();
        distributedLock.TryAcquireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                acquiredKeys.Add(ci.Arg<string>());
                return Task.FromResult<IAbpDistributedLockHandle?>(lockHandle);
            });

        var plRepo = Substitute.For<IRepository<PickList, Guid>>();
        plRepo.WithDetailsAsync().Returns(Task.FromResult(new[] { pl }.AsQueryable()));
        plRepo.UpdateAsync(Arg.Any<PickList>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<PickList>()));

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<PickList, PickListDto>(Arg.Any<PickList>()).Returns(new PickListDto { Id = pl.Id });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IAbpDistributedLock>().Returns(distributedLock);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var svc = new PickListAppService(plRepo)
        { LazyServiceProvider = lazy };

        await svc.SubmitAsync(pl.Id);

        acquiredKeys.ShouldBe(expectedKeys);
        disposedCount.ShouldBe(2);
    }
}
