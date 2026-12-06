using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 94:
/// - ItemWisePurchaseHistoryAppService expands parent ItemGroupId to descendant Item Groups and trims ItemCode.
/// - InactiveSalesItemsAppService expands parent ItemGroupId and parent TerritoryId so child-territory sales
///   prevent false-inactive hits and child-group items are included.
/// - TotalStockSummaryAppService expands parent WarehouseId and parent ItemGroupId hierarchies.
/// - StockProjectedQtyAppService expands parent ItemGroupId hierarchy alongside Warehouse hierarchy.
/// </summary>
public class UpstreamBatch94ParityTests
{
    [Fact]
    public async Task ItemWisePurchaseHistory_ExpandsParentItemGroupAndTrimsItemCode()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var today = new DateTime(2026, 9, 10);

        var parentIg = new ItemGroup(parentIgId, "Raw Materials", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Metals", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "ALU-1", "Aluminum Bar", ItemType.Goods)
        {
            ItemGroupId = childIgId,
        };

        var po = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-TREE-1", today)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.2m,
        };
        po.AddItem(itemId, "Aluminum Bar", 10m, 50m, 0m);
        po.Submit();

        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { po }.AsQueryable()));
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        suppRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Supplier(supplierId, companyId, "Metal Co") }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Company(companyId, "MY Co") { CurrencyCode = "MYR" } }.AsQueryable()));
        var sgRepo = Substitute.For<IRepository<SupplierGroup, Guid>>();
        sgRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<SupplierGroup>().AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));

        var svc = new ItemWisePurchaseHistoryAppService(poRepo, suppRepo, itemRepo, compRepo, sgRepo, igRepo);

        var report = await svc.GetHistoryAsync(new GetItemWisePurchaseHistoryDto
        {
            CompanyId = companyId,
            ItemGroupId = parentIgId,
            ItemCode = "  ALU-1  ",
            FromDate = today.AddDays(-1),
            ToDate = today.AddDays(1),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("ALU-1");
        report.Rows[0].ItemGroup.ShouldBe("Metals");
        report.Rows[0].Amount.ShouldBe(2100m); // 10 * 50 * 4.2
    }

    [Fact]
    public async Task InactiveSalesItems_ExpandsParentItemGroupAndParentTerritory()
    {
        var companyId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var parentTerrId = Guid.NewGuid();
        var childTerrId = Guid.NewGuid();
        var activeItemId = Guid.NewGuid();
        var staleItemId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var asOf = new DateTime(2026, 9, 20);

        var parentIg = new ItemGroup(parentIgId, "Electronics", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Audio", isGroup: false, parentId: parentIgId);
        var parentTerr = new Territory(parentTerrId, "Malaysia", isGroup: true);
        var childTerr = new Territory(childTerrId, "Kuala Lumpur", parentId: parentTerrId, isGroup: false);

        var activeItem = new Item(activeItemId, companyId, "SPK-ACTIVE", "Speaker", ItemType.Goods)
        {
            ItemGroupId = childIgId,
            MaintainStock = true,
            IsActive = true,
        };
        var staleItem = new Item(staleItemId, companyId, "SPK-STALE", "Old Radio", ItemType.Goods)
        {
            ItemGroupId = childIgId,
            MaintainStock = true,
            IsActive = true,
        };

        var customer = new Customer(customerId, companyId, "KL Buyer")
        {
            TerritoryId = childTerrId,
        };

        // Active item sold 5 days ago in child territory KL -> must NOT appear as inactive under parent territory Malaysia
        var recentSo = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-KL-1", asOf.AddDays(-5));
        recentSo.AddItem(activeItemId, "Speaker", 2m, 100m, 0m);
        recentSo.Submit();

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { activeItem, staleItem }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { recentSo }.AsQueryable()));
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var terrRepo = Substitute.For<IRepository<Territory, Guid>>();
        terrRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentTerr, childTerr }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { customer }.AsQueryable()));

        var svc = new InactiveSalesItemsAppService(itemRepo, soRepo, siRepo, terrRepo, igRepo, custRepo);

        var report = await svc.GetReportAsync(new InactiveSalesItemsFilterDto
        {
            CompanyId = companyId,
            DocType = "Sales Order",
            ItemGroupId = parentIgId,
            TerritoryId = parentTerrId,
            DaysSinceLastOrder = 30,
            AsOfDate = asOf,
        });

        report.Items.ShouldHaveSingleItem();
        report.Items[0].ItemCode.ShouldBe("SPK-STALE");
        report.Items[0].ItemGroup.ShouldBe("Audio");
    }

    [Fact]
    public async Task TotalStockSummary_ExpandsParentWarehouseAndParentItemGroup()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var parentWh = new Warehouse(parentWhId, companyId, "All Warehouses") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Stores - MY") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var parentIg = new ItemGroup(parentIgId, "Products", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Sub-Products", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "PRD-1", "Widget", ItemType.Goods) { ItemGroupId = childIgId };
        var bin = new Bin(Guid.NewGuid(), itemId, childWhId);
        bin.UpdateActualQty(10m, 500m);

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Company(companyId, "MY Co") }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));

        var lazySp = Substitute.For<IAbpLazyServiceProvider>();
        lazySp.LazyGetService<IRepository<ItemGroup, Guid>>().Returns(igRepo);

        var svc = new TotalStockSummaryAppService(binRepo, whRepo, itemRepo, compRepo)
        {
            LazyServiceProvider = lazySp,
        };

        var report = await svc.GetReportAsync(new TotalStockSummaryFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            ItemGroupId = parentIgId,
            GroupBy = "Warehouse",
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].GroupId.ShouldBe(childWhId);
        report.Rows[0].CurrentQty.ShouldBe(10m);
        report.Rows[0].StockValue.ShouldBe(500m);
    }

    [Fact]
    public async Task StockProjectedQty_ExpandsParentItemGroupHierarchy()
    {
        var companyId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var wh = new Warehouse(whId, companyId, "Main WH") { IsGroup = false, IsActive = true };
        var parentIg = new ItemGroup(parentIgId, "Components", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Sensors", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "SNS-1", "Temp Sensor", ItemType.Goods)
        {
            ItemGroupId = childIgId,
            MaintainStock = true,
            IsActive = true,
            ReorderLevel = 20m,
        };
        var bin = new Bin(Guid.NewGuid(), itemId, whId);
        bin.UpdateActualQty(5m, 250m);

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { wh }.AsQueryable()));
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));
        var reorderRepo = Substitute.For<IRepository<ItemReorder, Guid>>();
        reorderRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<ItemReorder>().AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));

        var lazySp = Substitute.For<IAbpLazyServiceProvider>();
        lazySp.LazyGetService<IRepository<ItemGroup, Guid>>().Returns(igRepo);

        var svc = new StockProjectedQtyAppService(itemRepo, whRepo, binRepo, reorderRepo)
        {
            LazyServiceProvider = lazySp,
        };

        var report = await svc.GetReportAsync(new StockProjectedQtyFilterDto
        {
            CompanyId = companyId,
            ItemGroupId = parentIgId,
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("SNS-1");
        report.Rows[0].ShortageQty.ShouldBe(15m);
    }
}
