using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 98:
/// - StockBalanceAppService expands parent WarehouseId across GetItemsAvailability, GetStockBalanceReport, GetBatchWiseBalance.
/// - StockLedgerAppService.GetStockLedgerAsync expands parent WarehouseId tree.
/// - BatchItemExpiryStatusAppService expands parent WarehouseId tree.
/// - CogsByItemGroupAppService expands parent WarehouseId tree.
/// - ItemWiseConsumptionAppService expands parent WarehouseId tree.
/// </summary>
public class UpstreamBatch98ParityTests
{
    [Fact]
    public async Task StockBalance_GetItemsAvailability_And_Report_ExpandParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 9, 10);

        var parentWh = new Warehouse(parentWhId, companyId, "All Warehouses") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Main Store") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "ITM-98", "Bearing", ItemType.Goods) { IsActive = true };
        var bin = new Bin(Guid.NewGuid(), itemId, childWhId);
        bin.UpdateActualQty(25m, 500m);
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, 25m, 20m, 25m, 500m);

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        whRepo.GetListAsync(Arg.Any<Expression<Func<Warehouse, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse> { childWh }));
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Batch>().AsQueryable()));
        var binService = new BinService(binRepo);

        var svc = new StockBalanceAppService(binRepo, itemRepo, whRepo, sleRepo, batchRepo, binService);

        var avail = await svc.GetItemsAvailabilityAsync(new GetItemsAvailabilityInput
        {
            ItemIds = new List<Guid> { itemId },
            WarehouseId = parentWhId,
        });
        avail.ShouldHaveSingleItem();
        avail[0].ActualQty.ShouldBe(25m);

        var report = await svc.GetStockBalanceReportAsync(new GetStockBalanceReportRequestDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });
        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].WarehouseId.ShouldBe(childWhId);
        report.Rows[0].BalanceQty.ShouldBe(25m);
    }

    [Fact]
    public async Task StockBalance_GetBatchWiseBalance_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 9, 10);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Cold Room") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "BATCH-98", "Vaccine", ItemType.Goods) { HasBatchNo = true };
        var batch = new Batch(batchId, itemId, "B-98-01");
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, 12m, 10m, 12m, 120m)
        {
            BatchId = batchId,
        };

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { batch }.AsQueryable()));
        var binService = new BinService(binRepo);

        var svc = new StockBalanceAppService(binRepo, itemRepo, whRepo, sleRepo, batchRepo, binService);

        var report = await svc.GetBatchWiseBalanceAsync(new GetBatchWiseBalanceRequestDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].BatchNo.ShouldBe("B-98-01");
        report.Rows[0].WarehouseId.ShouldBe(childWhId);
        report.Rows[0].Balance.ShouldBe(12m);
    }

    [Fact]
    public async Task StockLedger_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 9, 15);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Depot A") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "SL-98", "Bolt", ItemType.Goods);
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, 40m, 2m, 40m, 80m);

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        whRepo.GetListAsync(Arg.Any<Expression<Func<Warehouse, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse> { childWh }));

        var svc = new StockLedgerAppService(sleRepo, itemRepo, whRepo);

        var report = await svc.GetStockLedgerAsync(new StockLedgerRequestDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].WarehouseName.ShouldBe("Depot A");
        report.TotalIn.ShouldBe(40m);
    }

    [Fact]
    public async Task BatchItemExpiryStatus_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var created = DateTime.UtcNow.Date;

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Chiller 1") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "MILK-98", "Fresh Milk", ItemType.Goods) { HasBatchNo = true };
        var batch = new Batch(batchId, itemId, "B-EXP-98")
        {
            ExpiryDate = created.AddDays(10),
        };
        typeof(Batch).GetProperty("CreationTime")!.SetValue(batch, created);

        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, created, 15m, 5m, 15m, 75m)
        {
            BatchId = batchId,
        };

        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { batch }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));

        var svc = new BatchItemExpiryStatusAppService(batchRepo, itemRepo, sleRepo, whRepo);

        var report = await svc.GetReportAsync(new BatchItemExpiryStatusRequestDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = created.AddDays(-1),
            ToDate = created.AddDays(1),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].BatchNo.ShouldBe("B-EXP-98");
        report.Rows[0].WarehouseId.ShouldBe(childWhId);
        report.Rows[0].Quantity.ShouldBe(15m);
    }

    [Fact]
    public async Task CogsByItemGroup_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var igId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 9, 12);

        var company = new Company(companyId, "Acme Sdn Bhd");
        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Dispatch Bay") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var ig = new ItemGroup(igId, "Spare Parts", isGroup: false);
        var item = new Item(itemId, companyId, "SP-98", "Gasket", ItemType.Goods) { ItemGroupId = igId };
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, -5m, 30m, 10m, 300m)
        {
            StockValueDifference = -150m,
        };

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<ItemGroup> { ig }));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId).Returns(Task.FromResult<Company?>(company));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var svc = new CogsByItemGroupAppService(sleRepo, itemRepo, igRepo, companyRepo)
        {
            LazyServiceProvider = lazyProvider,
        };

        var report = await svc.GetReportAsync(new CogsByItemGroupFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.TotalCogsDebit.ShouldBe(150m);
        report.Rows.ShouldContain(r => r.ItemGroupId == igId && r.CogsDebit == 150m);
    }

    [Fact]
    public async Task ItemWiseConsumption_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 9, 14);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Shop Floor") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "RM-98", "Resin", ItemType.Goods);
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, -8m, 25m, 12m, 300m)
        {
            StockValueDifference = -200m,
            VoucherType = "StockEntry",
        };

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<StockEntry>().AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.WithDetailsAsync(Arg.Any<Expression<Func<Item, object>>[]>())
            .Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Supplier>().AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var svc = new ItemWiseConsumptionAppService(sleRepo, seRepo, itemRepo, supplierRepo)
        {
            LazyServiceProvider = lazyProvider,
        };

        var report = await svc.GetReportAsync(new ItemWiseConsumptionRequestDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("RM-98");
        report.Rows[0].TotalQty.ShouldBe(8m);
    }
}
