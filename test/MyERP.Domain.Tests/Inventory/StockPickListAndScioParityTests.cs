using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Inventory;

/// <summary>
/// Regression tests for Stock Entry FG valuation & additional cost fixes, Pick List cancel SRE release,
/// StockReservationManager Bin.ReservedQty delivery sync, and SubcontractingInwardOrder cancel stock reversal.
/// </summary>
public class StockPickListAndScioParityTests
{
    [Fact]
    public async Task StockPostingService_WorkOrderManufacture_ComputesFgRateFromConsumedRawMaterialValue()
    {
        var companyId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var rmItemId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var wipWhId = Guid.NewGuid();
        var fgWhId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var entry = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.Manufacture, postingDate)
        {
            WorkOrderId = woId,
            FgCompletedQty = 2m,
            TotalAdditionalCosts = 10m,
        };
        entry.AddItem(rmItemId, 5m, sourceWarehouseId: wipWhId, targetWarehouseId: null, valuationRate: null, isFinishedItem: false);
        // Draft FG item starts with stale/zero rate — posting MUST compute from consumed RM (5 * 20 = 100) + addl (10) = 110 -> 55/unit
        entry.AddItem(fgItemId, 2m, sourceWarehouseId: null, targetWarehouseId: fgWhId, valuationRate: 0m, isFinishedItem: true);
        StockEntryManager.DistributeAdditionalCosts(entry);

        // Seed RM opening balance in WIP warehouse: 10 units @ 20 = 200
        var sles = new List<StockLedgerEntry>
        {
            new(Guid.NewGuid(), companyId, rmItemId, wipWhId, postingDate.AddDays(-1), 10m, 20m, 10m, 200m)
            {
                StockValueDifference = 200m,
                StockQueue = "[[10,20]]",
            },
        };
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(_ => Task.FromResult(sles.AsQueryable()));
        sleRepo.InsertAsync(Arg.Any<StockLedgerEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var s = ci.ArgAt<StockLedgerEntry>(0); sles.Add(s); return Task.FromResult(s); });
        sleRepo.UpdateAsync(Arg.Any<StockLedgerEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<StockLedgerEntry>(0)));

        var rmItem = new Item(rmItemId, companyId, "RM-1", "Steel", ItemType.Goods) { MaintainStock = true, ValuationMethod = ValuationMethod.FIFO };
        var fgItem = new Item(fgItemId, companyId, "FG-1", "Frame", ItemType.Goods) { MaintainStock = true, ValuationMethod = ValuationMethod.FIFO };
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(rmItemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(rmItem);
        itemRepo.GetAsync(rmItemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(rmItem);
        itemRepo.FindAsync(fgItemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(fgItem);
        itemRepo.GetAsync(fgItemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(fgItem);

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new Company(companyId, "Mfg Co"));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(SimpleGuidGenerator.Instance);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(SimpleGuidGenerator.Instance);

        var valuationService = new StockValuationService(sleRepo, itemRepo, Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = lazy,
        };
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new List<Bin>().AsQueryable()));
        var binService = new BinService(binRepo) { LazyServiceProvider = lazy };

        var postingService = new StockPostingService(
            sleRepo, companyRepo, itemRepo,
            Substitute.For<IRepository<Warehouse, Guid>>(), binService, valuationService)
        {
            LazyServiceProvider = lazy,
        };

        await postingService.PostStockEntryAsync(entry);

        var fgSle = sles.Single(s => s.ItemId == fgItemId);
        fgSle.ValuationRate.ShouldBe(55m);
        fgSle.StockValueDifference.ShouldBe(110m);
    }

    [Fact]
    public void DistributeAdditionalCosts_ManufactureWithoutIsFinishedFlag_FallsBackToTargetOnlyRows()
    {
        var entry = new StockEntry(Guid.NewGuid(), Guid.NewGuid(), StockEntryType.Repack, DateTime.UtcNow)
        {
            TotalAdditionalCosts = 60m,
        };
        entry.AddItem(Guid.NewGuid(), 10m, sourceWarehouseId: Guid.NewGuid(), targetWarehouseId: null, valuationRate: 5m, isFinishedItem: false);
        entry.AddItem(Guid.NewGuid(), 3m, sourceWarehouseId: null, targetWarehouseId: Guid.NewGuid(), valuationRate: 0m, isFinishedItem: false);

        StockEntryManager.DistributeAdditionalCosts(entry);

        entry.Items[0].AdditionalCost.ShouldBe(0m);
        entry.Items[1].AdditionalCost.ShouldBe(60m);
    }

    [Fact]
    public async Task StockReservationManager_ConsumeAndRestoreDelivery_UpdatesBinReservedQty()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var soId = Guid.NewGuid();

        var sre = new StockReservationEntry(Guid.NewGuid(), companyId, itemId, warehouseId, "SalesOrder", soId, 10m);
        sre.Submit();
        var bin = new Bin(Guid.NewGuid(), itemId, warehouseId) { ActualQty = 20m, ReservedQty = 10m };

        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { sre }.AsQueryable()));
        sreRepo.UpdateAsync(Arg.Any<StockReservationEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<StockReservationEntry>(0)));

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { bin }.AsQueryable()));
        binRepo.UpdateAsync(Arg.Any<Bin>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<Bin>(0)));

        var manager = new StockReservationManager(sreRepo, binRepo, Substitute.For<IRepository<StockLedgerEntry, Guid>>());

        await manager.ConsumeOnDeliveryAsync(itemId, warehouseId, 6m, soId);
        bin.ReservedQty.ShouldBe(4m);
        sre.DeliveredQty.ShouldBe(6m);

        await manager.RestoreOnCancelDeliveryAsync(itemId, warehouseId, 6m, soId);
        bin.ReservedQty.ShouldBe(10m);
        sre.DeliveredQty.ShouldBe(0m);
    }

    [Fact]
    public async Task PickListAppService_CancelAsync_CancelsReservationsFromPickListAndResetsReservedQty()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var plId = Guid.NewGuid();

        var pl = new PickList(plId, companyId, "Delivery") { SalesOrderId = soId };
        pl.AddItem(itemId, warehouseId, 5m);
        pl.Submit();
        pl.Items[0].SetStockReservedQty(5m);

        // SRE created from Pick List has VoucherId = soId, FromVoucherType = "Pick List", FromVoucherId = plId
        var sre = new StockReservationEntry(Guid.NewGuid(), companyId, itemId, warehouseId, "SalesOrder", soId, 5m)
        {
            FromVoucherType = "Pick List",
            FromVoucherId = plId,
        };
        sre.Submit();
        var bin = new Bin(Guid.NewGuid(), itemId, warehouseId) { ActualQty = 10m, ReservedQty = 5m };

        var plRepo = Substitute.For<IRepository<PickList, Guid>>();
        plRepo.WithDetailsAsync().Returns(_ => Task.FromResult(new[] { pl }.AsQueryable()));
        plRepo.UpdateAsync(Arg.Any<PickList>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<PickList>(0)));

        var so = new SalesOrder(soId, companyId, Guid.NewGuid(), "SO-PL-1", DateTime.UtcNow.Date);
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(_ => Task.FromResult(new[] { so }.AsQueryable()));
        soRepo.WithDetailsAsync().Returns(_ => Task.FromResult(new[] { so }.AsQueryable()));
        soRepo.FindAsync(soId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(so);
        soRepo.GetAsync(soId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(so);

        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { sre }.AsQueryable()));
        sreRepo.UpdateAsync(Arg.Any<StockReservationEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<StockReservationEntry>(0)));

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { bin }.AsQueryable()));
        binRepo.UpdateAsync(Arg.Any<Bin>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<Bin>(0)));

        var sreManager = new StockReservationManager(sreRepo, binRepo, Substitute.For<IRepository<StockLedgerEntry, Guid>>());
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<PickList, PickListDto>(Arg.Any<PickList>()).Returns(new PickListDto { Id = plId });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<StockReservationManager>().Returns(sreManager);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IRepository<SalesOrder, Guid>>().Returns(soRepo);

        var appService = new PickListAppService(plRepo, salesOrderRepository: soRepo)
        {
            LazyServiceProvider = lazy,
        };

        await appService.CancelAsync(plId);

        pl.Status.ShouldBe(DocumentStatus.Cancelled);
        pl.Items[0].StockReservedQty.ShouldBe(0m);
        sre.Status.ShouldBe(DocumentStatus.Cancelled);
        bin.ReservedQty.ShouldBe(0m);
    }

    [Fact]
    public async Task SubcontractingInwardOrder_CancelAsync_ReversesReceivedStock()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        var order = new SubcontractingInwardOrder(Guid.NewGuid(), companyId, "SCIO-001", DateTime.UtcNow.Date, supplierId, tenantId);
        var orderItem = new SubcontractingInwardOrderItem(Guid.NewGuid(), order.Id, itemId, 10m, 100m, tenantId)
        {
            ServiceCostPerQty = 25m,
            WarehouseId = warehouseId,
        };
        order.AddItem(orderItem);
        order.Submit();
        orderItem.ReceivedQty = 4m;
        order.UpdateReceivedStatus();

        var sles = new List<StockLedgerEntry>
        {
            new(Guid.NewGuid(), companyId, itemId, warehouseId, DateTime.UtcNow.Date.AddDays(-1),
                quantityChange: 4m, valuationRate: 25m, balanceQuantity: 4m, balanceValue: 100m, tenantId: tenantId)
            {
                VoucherType = "SubcontractingInwardOrder",
                VoucherId = order.Id,
                StockValueDifference = 100m,
                StockQueue = "[[4,25]]",
            },
        };
        var bins = new List<Bin>
        {
            new(Guid.NewGuid(), itemId, warehouseId, tenantId) { ActualQty = 4m, StockValue = 100m },
        };

        var orderRepo = Substitute.For<IRepository<SubcontractingInwardOrder, Guid>>();
        orderRepo.GetAsync(order.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(order);

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(_ => Task.FromResult(sles.AsQueryable()));
        sleRepo.GetListAsync(Arg.Any<Expression<Func<StockLedgerEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(sles.Where(ci.ArgAt<Expression<Func<StockLedgerEntry, bool>>>(0).Compile()).ToList()));
        sleRepo.InsertAsync(Arg.Any<StockLedgerEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { var s = ci.ArgAt<StockLedgerEntry>(0); sles.Add(s); return Task.FromResult(s); });

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(_ => Task.FromResult(bins.AsQueryable()));
        binRepo.UpdateAsync(Arg.Any<Bin>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<Bin>(0)));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<StockLedgerEntry, Guid>>().Returns(sleRepo);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(SimpleGuidGenerator.Instance);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(SimpleGuidGenerator.Instance);

        var scioItemRepo = Substitute.For<IRepository<Item, Guid>>();
        var scioItem = new Item(itemId, companyId, "SCIO-ITEM", "Part", ItemType.Goods) { MaintainStock = true, ValuationMethod = ValuationMethod.FIFO };
        scioItemRepo.FindAsync(itemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(scioItem);
        scioItemRepo.GetAsync(itemId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(scioItem);

        var valuationService = new StockValuationService(sleRepo, scioItemRepo, Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = lazy,
        };
        var binService = new BinService(binRepo) { LazyServiceProvider = lazy };

        var appService = new SubcontractingInwardOrderAppService(
            orderRepo,
            Substitute.For<IRepository<DocumentSeries, Guid>>(),
            valuationService,
            binService)
        {
            LazyServiceProvider = lazy,
        };

        await appService.CancelAsync(order.Id);

        order.Status.ShouldBe(SubcontractingInwardOrderStatus.Cancelled);
        orderItem.ReceivedQty.ShouldBe(0m);
        sles.Count.ShouldBe(2);
        sles.Last().QuantityChange.ShouldBe(-4m);
        sles.Last().BalanceQuantity.ShouldBe(0m);
        bins[0].ActualQty.ShouldBe(0m);
    }
}
