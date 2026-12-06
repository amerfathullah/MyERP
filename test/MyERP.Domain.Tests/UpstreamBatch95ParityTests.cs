using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 95:
/// - StockAgeingAppService expands parent WarehouseId and parent ItemGroupId trees.
/// - StockAnalyticsAppService expands parent WarehouseId and parent ItemGroupId trees.
/// - WarehouseWiseItemBalanceAgeAndValueAppService expands parent WarehouseId (including group roots) and parent ItemGroupId.
/// - ItemwiseRecommendedReorderLevelAppService expands parent ItemGroupId and trims Brand.
/// - CustomerWiseItemPriceAppService expands parent ItemGroupId.
/// </summary>
public class UpstreamBatch95ParityTests
{
    [Fact]
    public async Task StockAgeing_ExpandsParentWarehouseAndParentItemGroup()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 8, 1);
        var toDate = new DateTime(2026, 8, 20);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Main Store") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var parentIg = new ItemGroup(parentIgId, "Finished Goods", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Gadgets", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "GDG-1", "Smart Watch", ItemType.Goods)
        {
            ItemGroupId = childIgId,
            MaintainStock = true,
            IsActive = true,
        };
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, 10m, 50m, 10m, 500m);

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));
        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Batch>().AsQueryable()));

        var svc = new StockAgeingAppService(sleRepo, itemRepo, whRepo, igRepo, batchRepo);

        var report = await svc.GetReportAsync(new StockAgeingFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            ItemGroupId = parentIgId,
            ToDate = toDate,
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("GDG-1");
        report.Rows[0].TotalQty.ShouldBe(10m);
    }

    [Fact]
    public async Task StockAnalytics_ExpandsParentWarehouseAndParentItemGroup()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 7, 10);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Penang Store") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var parentIg = new ItemGroup(parentIgId, "Parts", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Bearings", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "BRG-1", "Ball Bearing", ItemType.Goods)
        {
            ItemGroupId = childIgId,
            MaintainStock = true,
            IsActive = true,
        };
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, 5m, 40m, 5m, 200m)
        {
            StockValueDifference = 200m,
        };

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(new Company(companyId, "MY Co") { CurrencyCode = "MYR" }));

        var svc = new StockAnalyticsAppService(sleRepo, itemRepo, whRepo, igRepo, compRepo);

        var report = await svc.GetReportAsync(new StockAnalyticsRequestDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            ItemGroupId = parentIgId,
            FromDate = new DateTime(2026, 7, 1),
            ToDate = new DateTime(2026, 7, 31),
            Range = "Monthly",
            ValueOrQuantity = "Value",
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("BRG-1");
        report.Rows[0].ClosingBalance.ShouldBe(200m);
    }

    [Fact]
    public async Task WarehouseWiseBalanceAgeAndValue_ExpandsGroupWarehouseAndParentItemGroup()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 8, 5);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Johor WH") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var parentIg = new ItemGroup(parentIgId, "Supplies", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Packaging", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "BOX-1", "Carton Box", ItemType.Goods)
        {
            ItemGroupId = childIgId,
            MaintainStock = true,
            IsActive = true,
        };
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, childWhId, postingDate, 20m, 5m, 20m, 100m);

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));
        var batchRepo = Substitute.For<IRepository<Batch, Guid>>();
        batchRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Batch>().AsQueryable()));

        var svc = new WarehouseWiseItemBalanceAgeAndValueAppService(whRepo, itemRepo, igRepo, sleRepo, batchRepo);

        var report = await svc.GetReportAsync(new WarehouseWiseItemBalanceAgeAndValueFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            ItemGroupId = parentIgId,
            ToDate = new DateTime(2026, 8, 25),
        });

        report.WarehouseColumns.ShouldHaveSingleItem();
        report.WarehouseColumns[0].WarehouseId.ShouldBe(childWhId);
        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].TotalQty.ShouldBe(20m);
        report.Rows[0].TotalStockValue.ShouldBe(100m);
    }

    [Fact]
    public async Task ItemwiseRecommendedReorderLevel_ExpandsParentItemGroupAndTrimsBrand()
    {
        var companyId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();

        var parentIg = new ItemGroup(parentIgId, "Consumables", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Toner", isGroup: false, parentId: parentIgId);
        var item = new Item(itemId, companyId, "TNR-1", "Black Toner", ItemType.Goods)
        {
            ItemGroupId = childIgId,
            Brand = "HP",
            MaintainStock = true,
            LeadTimeDays = 5,
            SafetyStock = 2m,
        };
        var outSle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, whId, new DateTime(2026, 8, 10), -10m, 20m, 0m, 0m)
        {
            VoucherType = "DeliveryNote",
        };

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { outSle }.AsQueryable()));
        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<StockEntry>().AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Company?>(new Company(companyId, "MY Co")));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));

        var lazySp = Substitute.For<IAbpLazyServiceProvider>();
        lazySp.LazyGetService<IRepository<ItemGroup, Guid>>().Returns(igRepo);

        var svc = new ItemwiseRecommendedReorderLevelAppService(sleRepo, seRepo, itemRepo, compRepo)
        {
            LazyServiceProvider = lazySp,
        };

        var report = await svc.GetReportAsync(new ItemwiseRecommendedReorderLevelFilterDto
        {
            CompanyId = companyId,
            ItemGroupId = parentIgId,
            Brand = "  HP  ",
            FromDate = new DateTime(2026, 8, 1),
            ToDate = new DateTime(2026, 8, 10),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("TNR-1");
        report.Rows[0].TotalOutgoing.ShouldBe(10m);
    }

    [Fact]
    public async Task CustomerWiseItemPrice_ExpandsParentItemGroup()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var parentIgId = Guid.NewGuid();
        var childIgId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var priceListId = Guid.NewGuid();

        var parentIg = new ItemGroup(parentIgId, "Hardware", isGroup: true);
        var childIg = new ItemGroup(childIgId, "Cables", isGroup: false, parentId: parentIgId);
        var customer = new Customer(customerId, companyId, "Acme Corp") { DefaultPriceListId = priceListId };
        var priceList = new PriceList(priceListId, "Standard Selling", "MYR", isSelling: true, isBuying: false)
        {
            CompanyId = companyId,
            IsActive = true,
            IsDefault = true,
        };
        var item = new Item(itemId, companyId, "CBL-1", "HDMI Cable", ItemType.Goods)
        {
            ItemGroupId = childIgId,
            IsActive = true,
        };
        var itemPrice = new ItemPrice(Guid.NewGuid(), itemId, priceListId, 25m, "Unit", "MYR");

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.FindAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Customer?>(customer));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var plRepo = Substitute.For<IRepository<PriceList, Guid>>();
        plRepo.FindAsync(priceListId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PriceList?>(priceList));
        plRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { priceList }.AsQueryable()));
        var ipRepo = Substitute.For<IRepository<ItemPrice, Guid>>();
        ipRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { itemPrice }.AsQueryable()));
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Bin>().AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Warehouse>().AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentIg, childIg }.AsQueryable()));

        var lazySp = Substitute.For<IAbpLazyServiceProvider>();
        lazySp.LazyGetService<IRepository<ItemGroup, Guid>>().Returns(igRepo);

        var svc = new CustomerWiseItemPriceAppService(custRepo, itemRepo, plRepo, ipRepo, binRepo, whRepo)
        {
            LazyServiceProvider = lazySp,
        };

        var report = await svc.GetReportAsync(new GetCustomerWiseItemPriceInput
        {
            CompanyId = companyId,
            CustomerId = customerId,
            ItemGroupId = parentIgId,
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("CBL-1");
        report.Rows[0].SellingRate.ShouldBe(25m);
    }
}
