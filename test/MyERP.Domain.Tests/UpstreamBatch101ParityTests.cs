using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Linq;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 101:
/// - SerialNoAppService.GetListAsync expands multi-level WarehouseId tree (root -> hub -> leaf).
/// - BatchAppService.GetAvailableBatchesAsync expands parent WarehouseId tree across SLE and SRE.
/// - SerialAndBatchBundleAppService.GetListAsync expands parent WarehouseId tree.
/// - StockReservationAppService.GetListAsync expands parent WarehouseId tree.
/// - StockDiagnosticsAppService expands parent WarehouseId tree in GetIncorrectBalanceQty, GetIncorrectSerialAndBatchBundles, GetStockQtyVsBatchQty.
/// </summary>
public class UpstreamBatch101ParityTests
{
    [Fact]
    public async Task SerialNo_GetList_ExpandsMultiLevelWarehouseTree()
    {
        var companyId = Guid.NewGuid();
        var rootWhId = Guid.NewGuid();
        var hubWhId = Guid.NewGuid();
        var leafWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var rootWh = new Warehouse(rootWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var hubWh = new Warehouse(hubWhId, companyId, "North Hub") { ParentWarehouseId = rootWhId, IsGroup = true, IsActive = true };
        var leafWh = new Warehouse(leafWhId, companyId, "Penang Bin") { ParentWarehouseId = hubWhId, IsGroup = false, IsActive = true };
        var sn = new SerialNo(Guid.NewGuid(), itemId, "SN-MULTI-101", companyId, leafWhId);

        var snRepo = Substitute.For<IRepository<SerialNo, Guid>>();
        snRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sn }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { rootWh, hubWh, leafWh }.AsQueryable()));

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<SerialNo, SerialNoDto>(Arg.Any<SerialNo>())
            .Returns(ci =>
            {
                var e = ci.Arg<SerialNo>();
                return new SerialNoDto { Id = e.Id, SerialNumber = e.SerialNumber, WarehouseId = e.WarehouseId };
            });

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazyProvider.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazyProvider.LazyGetService<IObjectMapper>().Returns(mapper);
        lazyProvider.LazyGetRequiredService<IObjectMapper>().Returns(mapper);

        var svc = new SerialNoAppService(snRepo) { LazyServiceProvider = lazyProvider };

        var result = await svc.GetListAsync(new GetSerialNoListDto { WarehouseId = rootWhId });

        result.TotalCount.ShouldBe(1);
        result.Items.ShouldHaveSingleItem();
        result.Items[0].SerialNumber.ShouldBe("SN-MULTI-101");
        result.Items[0].WarehouseId.ShouldBe(leafWhId);
    }

    [Fact]
    public async Task Batch_GetAvailableBatches_ExpandsParentWarehouseForStockAndReservations()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 9, 10);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Cold Vault") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "BAT-101", "Reagent", ItemType.Goods) { HasBatchNo = true };
        var batch = new Batch(batchId, itemId, "B-101-A");
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, 20m, 10m, 20m, 200m)
        {
            BatchId = batchId,
        };
        var sre = new StockReservationEntry(Guid.NewGuid(), companyId, itemId, childWhId, "SalesOrder", Guid.NewGuid(), 6m)
        {
            BatchId = batchId,
        };
        sre.Submit();

        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { batch }.AsQueryable()));
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var seSvc = Substitute.For<IStockEntryAppService>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sre }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazyProvider.LazyGetService<IRepository<StockReservationEntry, Guid>>().Returns(sreRepo);

        var svc = new BatchAppService(batchRepo, sleRepo, whRepo, seSvc) { LazyServiceProvider = lazyProvider };

        var rows = await svc.GetAvailableBatchesAsync(new GetAvailableBatchesDto
        {
            CompanyId = companyId,
            ItemId = itemId,
            WarehouseId = parentWhId,
        });

        rows.ShouldHaveSingleItem();
        rows[0].BatchNo.ShouldBe("B-101-A");
        rows[0].WarehouseId.ShouldBe(childWhId);
        rows[0].BalanceQuantity.ShouldBe(20m);
        rows[0].ReservedQuantity.ShouldBe(6m);
        rows[0].AvailableQuantity.ShouldBe(14m);
    }

    [Fact]
    public async Task SerialAndBatchBundle_GetList_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Inbound Dock") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "SABB-101", "Module", ItemType.Goods);
        var bundle = new SerialAndBatchBundle(
            Guid.NewGuid(), companyId, itemId, childWhId,
            BundleTransactionType.Inward, "StockEntry", Guid.NewGuid(), new DateTime(2026, 9, 12));
        bundle.AddEntry(new SerialAndBatchEntry(Guid.NewGuid(), bundle.Id, 2m, 50m, serialNo: "MOD-1"));

        var bundleRepo = Substitute.For<IRepository<SerialAndBatchBundle, Guid>>();
        bundleRepo.WithDetailsAsync(Arg.Any<Expression<Func<SerialAndBatchBundle, object>>[]>())
            .Returns(Task.FromResult(new[] { bundle }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var svc = new SerialAndBatchBundleAppService(bundleRepo, itemRepo) { LazyServiceProvider = lazyProvider };

        var result = await svc.GetListAsync(new GetBundleListDto { CompanyId = companyId, WarehouseId = parentWhId });

        result.TotalCount.ShouldBe(1);
        result.Items.ShouldHaveSingleItem();
        result.Items[0].WarehouseId.ShouldBe(childWhId);
    }

    [Fact]
    public async Task StockReservation_GetList_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Pick Zone") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var sre = new StockReservationEntry(Guid.NewGuid(), companyId, itemId, childWhId, "SalesOrder", Guid.NewGuid(), 4m);
        sre.Submit();

        var sreRepo = Substitute.For<IRepository<StockReservationEntry, Guid>>();
        sreRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sre }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var settings = Substitute.For<ISettingProvider>();
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<StockReservationEntry, StockReservationEntryDto>(Arg.Any<StockReservationEntry>())
            .Returns(ci =>
            {
                var e = ci.Arg<StockReservationEntry>();
                return new StockReservationEntryDto { Id = e.Id, WarehouseId = e.WarehouseId, ReservedQty = e.ReservedQty };
            });

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazyProvider.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazyProvider.LazyGetService<IObjectMapper>().Returns(mapper);
        lazyProvider.LazyGetRequiredService<IObjectMapper>().Returns(mapper);

        var svc = new StockReservationAppService(sreRepo, settings) { LazyServiceProvider = lazyProvider };

        var result = await svc.GetListAsync(new GetStockReservationListDto { CompanyId = companyId, WarehouseId = parentWhId });

        result.TotalCount.ShouldBe(1);
        result.Items.ShouldHaveSingleItem();
        result.Items[0].WarehouseId.ShouldBe(childWhId);
        result.Items[0].ReservedQty.ShouldBe(4m);
    }

    [Fact]
    public async Task StockDiagnostics_ExpandsParentWarehouse_InIncorrectBalanceAndBatchQty()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 9, 10);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Store 101") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "DIAG-101", "Liquid", ItemType.Goods) { HasBatchNo = true, IsActive = true };
        var batch = new Batch(batchId, itemId, "B-DIAG-1");
        // Corrupt BalanceQuantity (99 vs actual 10) to trigger mismatch in GetIncorrectBalanceQtyAsync
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, 10m, 5m, 99m, 495m)
        {
            BatchId = batchId,
        };
        var bin = new Bin(Guid.NewGuid(), itemId, childWhId);
        bin.UpdateActualQty(7m, 35m); // Mismatch with batch SLE sum 10m

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        whRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse> { parentWh, childWh }));
        whRepo.GetListAsync(Arg.Any<Expression<Func<Warehouse, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse> { childWh }));
        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { batch }.AsQueryable()));
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));

        var asyncExecuter = Substitute.For<IAsyncQueryableExecuter>();
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<StockLedgerEntry>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<StockLedgerEntry>>().ToList()));
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<Item>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<Item>>().ToList()));
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<Warehouse>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<Warehouse>>().ToList()));
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<Batch>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<Batch>>().ToList()));
        asyncExecuter.ToListAsync(Arg.Any<IQueryable<Bin>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<Bin>>().ToList()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IAsyncQueryableExecuter>().Returns(asyncExecuter);

        var svc = new StockDiagnosticsAppService(
            sleRepo,
            Substitute.For<IRepository<StockReconciliation, Guid>>(),
            Substitute.For<IRepository<StockEntry, Guid>>(),
            Substitute.For<IRepository<PurchaseReceipt, Guid>>(),
            Substitute.For<IRepository<DeliveryNote, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            itemRepo,
            whRepo,
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<SerialAndBatchBundle, Guid>>(),
            Substitute.For<IRepository<SerialNo, Guid>>(),
            batchRepo,
            Substitute.For<IRepository<ItemGroup, Guid>>(),
            binRepo,
            Substitute.For<IRepository<ItemStandardCost, Guid>>(),
            Substitute.For<IRepository<RepostItemValuation, Guid>>(),
            Substitute.For<IRepository<PeriodClosingVoucher, Guid>>())
        {
            LazyServiceProvider = lazyProvider,
        };

        var balReport = await svc.GetIncorrectBalanceQtyAsync(new IncorrectBalanceQtyRequestDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
        });
        balReport.Rows.ShouldHaveSingleItem();
        balReport.Rows[0].WarehouseId.ShouldBe(childWhId);

        var batchQtyReport = await svc.GetStockQtyVsBatchQtyAsync(new StockQtyVsBatchQtyRequestDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            ShowOnlyDifferences = true,
        });
        batchQtyReport.Rows.ShouldHaveSingleItem();
        batchQtyReport.Rows[0].WarehouseId.ShouldBe(childWhId);
        batchQtyReport.Rows[0].IsMismatch.ShouldBeTrue();
    }
}
