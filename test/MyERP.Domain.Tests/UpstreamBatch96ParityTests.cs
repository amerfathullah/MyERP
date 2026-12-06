using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Core;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 96:
/// - DelayedItemReportAppService expands parent ItemGroupId hierarchy.
/// - ItemPriceStockAppService expands parent WarehouseId (including group roots) and parent ItemGroupId.
/// - ItemsToBeRequestedAppService expands parent WarehouseId and parent ItemGroupId.
/// - ItemPriceAppService.BulkUpdateAsync expands parent ItemGroupId to descendant groups.
/// </summary>
public class UpstreamBatch96ParityTests
{
    [Fact]
    public async Task DelayedItemReport_ExpandsParentItemGroup()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var orderDate = new DateTime(2026, 8, 1);
        var deliveryDate = new DateTime(2026, 8, 5);
        var actualShipDate = new DateTime(2026, 8, 10);

        var parentIg = new ItemGroup(parentIgId, "Apparel", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Jackets", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "JKT-1", "Rain Jacket", ItemType.Goods) { ItemGroupId = childIgId };

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-DEL-1", orderDate)
        {
            DeliveryDate = deliveryDate,
        };
        so.AddItem(itemId, "Rain Jacket", 2m, 100m, 0m);
        var soItemId = so.Items.First().Id;
        so.Submit();

        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-DEL-1", actualShipDate)
        {
            UpdateStock = true,
        };
        si.AddItem(itemId, "Rain Jacket", 2m, 100m, 0m);
        si.Items.First().SalesOrderItemId = soItemId;
        si.Submit();
        si.Post();

        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(Task.FromResult(new[] { si }.AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { so }.AsQueryable()));
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { new Customer(customerId, companyId, "Buyer") }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));

        var svc = new DelayedItemReportAppService(dnRepo, siRepo, soRepo, custRepo, itemRepo, igRepo);

        var report = await svc.GetReportAsync(new DelayedItemFilterDto
        {
            CompanyId = companyId,
            BasedOn = "Sales Invoice",
            ItemGroupId = parentIgId,
            FromDate = new DateTime(2026, 8, 1),
            ToDate = new DateTime(2026, 8, 31),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("JKT-1");
        report.Rows[0].DelayedDays.ShouldBe(5);
    }

    [Fact]
    public async Task ItemPriceStock_ExpandsGroupWarehouseAndParentItemGroup()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var plId = Guid.NewGuid();

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "KL Store") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var parentIg = new ItemGroup(parentIgId, "Drinks", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Coffee", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "COF-1", "Espresso Beans", ItemType.Goods)
        {
            ItemGroupId = childIgId,
            MaintainStock = true,
            IsActive = true,
        };
        var bin = new Bin(Guid.NewGuid(), itemId, childWhId);
        bin.UpdateActualQty(30m, 600m);
        var pl = new PriceList(plId, "Selling", "MYR", isSelling: true, isBuying: false) { IsActive = true };
        var ip = new ItemPrice(Guid.NewGuid(), itemId, plId, 45m, "Unit", "MYR");

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var ipRepo = Substitute.For<IRepository<ItemPrice, Guid>>();
        ipRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { ip }.AsQueryable()));
        var plRepo = Substitute.For<IRepository<PriceList, Guid>>();
        plRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pl }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));

        var svc = new ItemPriceStockAppService(itemRepo, binRepo, whRepo, ipRepo, plRepo, igRepo);

        var report = await svc.GetReportAsync(new ItemPriceStockFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            ItemGroupId = parentIgId,
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("COF-1");
        report.Rows[0].WarehouseId.ShouldBe(childWhId);
        report.Rows[0].SellingRate.ShouldBe(45m);
    }

    [Fact]
    public async Task ItemsToBeRequested_ExpandsGroupWarehouseAndParentItemGroup()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Factory Store") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var parentIg = new ItemGroup(parentIgId, "Metals", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Copper", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "COP-1", "Copper Wire", ItemType.Goods)
        {
            ItemGroupId = childIgId,
            MaintainStock = true,
            IsActive = true,
            StandardBuyingPrice = 12m,
        };
        var bin = new Bin(Guid.NewGuid(), itemId, childWhId)
        {
            ReservedQty = 15m,
        };
        bin.UpdateActualQty(5m, 60m);

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));

        var svc = new ItemsToBeRequestedAppService(binRepo, itemRepo, whRepo, igRepo);

        var report = await svc.GetReportAsync(new ItemsToBeRequestedFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            ItemGroupId = parentIgId,
        });

        report.Items.ShouldHaveSingleItem();
        report.Items[0].ItemCode.ShouldBe("COP-1");
        report.Items[0].ShortfallQty.ShouldBe(10m);
    }

    [Fact]
    public async Task ItemPriceBulkUpdate_ExpandsParentItemGroup()
    {
        var companyId = Guid.NewGuid();
        var priceListId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var parentIg = new ItemGroup(parentIgId, "All Items", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Accessories", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "ACC-1", "USB Hub", ItemType.Goods) { ItemGroupId = childIgId };
        var price = new ItemPrice(Guid.NewGuid(), itemId, priceListId, 100m, "Unit", "MYR");

        var ipRepo = Substitute.For<IRepository<ItemPrice, Guid>>();
        ipRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { price }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var plRepo = Substitute.For<IRepository<PriceList, Guid>>();
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        var suppRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));

        var lazySp = Substitute.For<IAbpLazyServiceProvider>();
        lazySp.LazyGetService<IRepository<ItemGroup, Guid>>().Returns(igRepo);

        var svc = new ItemPriceAppService(ipRepo, itemRepo, plRepo, custRepo, suppRepo)
        {
            LazyServiceProvider = lazySp,
        };

        var result = await svc.BulkUpdateAsync(new BulkPriceUpdateDto
        {
            PriceListId = priceListId,
            ItemGroupId = parentIgId,
            PercentageChange = 10m,
        });

        result.UpdatedCount.ShouldBe(1);
        price.PriceListRate.ShouldBe(110m);
    }
}
