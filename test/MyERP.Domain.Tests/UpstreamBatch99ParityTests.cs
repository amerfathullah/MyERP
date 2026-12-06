using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Projects.Entities;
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
/// Parity tests for Batch 99:
/// - ProcurementTrackerAppService expands parent CostCenterId tree.
/// - RequestedItemsToOrderAndReceiveAppService expands parent WarehouseId tree.
/// - ExponentialSmoothingForecastingAppService populates SalesOrder/SalesInvoice WarehouseId and expands parent WarehouseId tree.
/// - SalesPaymentSummaryAppService expands parent WarehouseId tree.
/// - ItemVariantDetailsAppService expands parent WarehouseId tree.
/// - SalesAnalyticsAppService.GetAvailableStockForPackingItemsReportAsync expands parent WarehouseId tree.
/// </summary>
public class UpstreamBatch99ParityTests
{
    [Fact]
    public async Task ProcurementTracker_ExpandsParentCostCenter()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var parentCcId = Guid.NewGuid();
        var childCcId = Guid.NewGuid();
        var orderDate = new DateTime(2026, 9, 10);

        var parentCc = new CostCenter(parentCcId, companyId, "Main", isGroup: true);
        var childCc = new CostCenter(childCcId, companyId, "R&D", isGroup: false, parentId: parentCcId);
        var item = new Item(itemId, companyId, "PT-99", "Sensor", ItemType.Goods);
        var supplier = new Supplier(supplierId, companyId, "SensorCo");

        var po = new PurchaseOrder(Guid.NewGuid(), companyId, supplierId, "PO-99-1", orderDate)
        {
            CostCenterId = childCcId,
        };
        po.AddItem(itemId, "Sensor", 10m, 50m, 0m);
        po.Submit();

        var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
        poRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { po }.AsQueryable()));
        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        mrRepo.WithDetailsAsync(Arg.Any<Expression<Func<MaterialRequest, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<MaterialRequest>().AsQueryable()));
        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseReceipt, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<PurchaseReceipt>().AsQueryable()));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.WithDetailsAsync(Arg.Any<Expression<Func<PurchaseInvoice, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<PurchaseInvoice>().AsQueryable()));
        var supRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { supplier }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Warehouse>().AsQueryable()));
        var projRepo = Substitute.For<IRepository<Project, Guid>>();
        projRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<Project>().AsQueryable()));
        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentCc, childCc }.AsQueryable()));

        var svc = new ProcurementTrackerAppService(
            poRepo, mrRepo, prRepo, piRepo, supRepo, itemRepo, whRepo, projRepo, ccRepo);

        var report = await svc.GetReportAsync(new ProcurementTrackerFilterDto
        {
            CompanyId = companyId,
            CostCenterId = parentCcId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].PurchaseOrderNo.ShouldBe("PO-99-1");
        report.Rows[0].CostCenter.ShouldBe("R&D");
    }

    [Fact]
    public async Task RequestedItemsToOrderAndReceive_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var reqDate = new DateTime(2026, 9, 12);

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Plant 2") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "MR-99", "Cable", ItemType.Goods) { Uom = "Meter" };

        var mr = new MaterialRequest(Guid.NewGuid(), companyId, "MR-99-01", MaterialRequestType.Purchase, reqDate);
        mr.AddItem(itemId, "Cable", 100m, "Meter", warehouseId: childWhId);
        mr.Submit();

        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        mrRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { mr }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));

        var svc = new RequestedItemsToOrderAndReceiveAppService(mrRepo, itemRepo, whRepo);

        var report = await svc.GetReportAsync(new RequestedItemsFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("MR-99");
        report.Rows[0].WarehouseName.ShouldBe("Plant 2");
        report.Rows[0].Qty.ShouldBe(100m);
    }

    [Fact]
    public async Task ExponentialSmoothingForecasting_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "East Hub") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var item = new Item(itemId, companyId, "FC-99", "Filter", ItemType.Goods);

        var so = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-FC-99", new DateTime(2026, 6, 15));
        so.AddItem(itemId, "Filter", 20m, 15m, 0m);
        so.Items.First().WarehouseId = childWhId;
        so.Submit();

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(new[] { so }.AsQueryable()));
        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Warehouse> { parentWh, childWh }));

        var svc = new ExponentialSmoothingForecastingAppService(soRepo, dnRepo, siRepo, itemRepo, whRepo);

        var report = await svc.GetForecastAsync(new ExponentialSmoothingForecastingFilterDto
        {
            CompanyId = companyId,
            BasedOnDocument = "Sales Order",
            BasedOnField = "Qty",
            Periodicity = "Monthly",
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 11, 30),
            NoOfYears = 1,
            WarehouseId = parentWhId,
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].ItemCode.ShouldBe("FC-99");
        report.Rows[0].WarehouseId.ShouldBe(childWhId);
        report.Rows[0].TotalDemand.ShouldBe(20m);
    }

    [Fact]
    public async Task SalesPaymentSummary_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var issueDate = new DateTime(2026, 9, 10);

        var parentWh = new Warehouse(parentWhId, companyId, "All Retail") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "KLCC Counter") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };

        var posInv = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "POS-99-1", issueDate)
        {
            IsPos = true,
            WarehouseId = childWhId,
        };
        posInv.AddItem(Guid.NewGuid(), "Latte", 2m, 15m, 0m);
        posInv.Submit();
        posInv.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { posInv }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));
        var posRepo = Substitute.For<IRepository<PosProfile, Guid>>();
        posRepo.GetListAsync(Arg.Any<Expression<Func<PosProfile, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<PosProfile>()));
        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PaymentEntry>().AsQueryable()));

        var svc = new SalesPaymentSummaryAppService(siRepo, whRepo, posRepo, peRepo);

        var report = await svc.GetReportAsync(new SalesPaymentSummaryFilterDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
            FromDate = new DateTime(2026, 9, 1),
            ToDate = new DateTime(2026, 9, 30),
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].WarehouseId.ShouldBe(childWhId);
        report.Rows[0].WarehouseName.ShouldBe("KLCC Counter");
        report.TotalNet.ShouldBe(30m);
    }

    [Fact]
    public async Task ItemVariantDetails_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var templateId = Guid.NewGuid();
        var variantId = Guid.NewGuid();

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Showroom") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var template = new Item(templateId, companyId, "SHIRT", "T-Shirt", ItemType.Goods) { HasVariants = true };
        var variant = new Item(variantId, companyId, "SHIRT-M", "T-Shirt Medium", ItemType.Goods) { VariantOfId = templateId };
        var bin = new Bin(Guid.NewGuid(), variantId, childWhId);
        bin.UpdateActualQty(18m, 360m);

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.FindAsync(templateId).Returns(Task.FromResult<Item?>(template));
        itemRepo.WithDetailsAsync(Arg.Any<Expression<Func<Item, object>>[]>())
            .Returns(Task.FromResult(new[] { variant }.AsQueryable()));
        var attrRepo = Substitute.For<IRepository<ItemAttribute, Guid>>();
        attrRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<ItemAttribute>().AsQueryable()));
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));
        var ipRepo = Substitute.For<IRepository<ItemPrice, Guid>>();
        ipRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<ItemPrice>().AsQueryable()));
        var plRepo = Substitute.For<IRepository<PriceList, Guid>>();
        plRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PriceList>().AsQueryable()));
        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesOrder, object>>[]>())
            .Returns(Task.FromResult(Array.Empty<SalesOrder>().AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var svc = new ItemVariantDetailsAppService(itemRepo, attrRepo, binRepo, ipRepo, plRepo, soRepo)
        {
            LazyServiceProvider = lazyProvider,
        };

        var report = await svc.GetReportAsync(new ItemVariantDetailsFilterDto
        {
            TemplateItemId = templateId,
            WarehouseId = parentWhId,
        });

        report.Rows.ShouldHaveSingleItem();
        report.Rows[0].VariantCode.ShouldBe("SHIRT-M");
        report.Rows[0].CurrentStock.ShouldBe(18m);
    }

    [Fact]
    public async Task SalesAnalytics_AvailableStockForPackingItems_ExpandsParentWarehouse()
    {
        var companyId = Guid.NewGuid();
        var parentWhId = Guid.NewGuid();
        var childWhId = Guid.NewGuid();
        var bundleItemId = Guid.NewGuid();
        var componentItemId = Guid.NewGuid();

        var parentWh = new Warehouse(parentWhId, companyId, "All WH") { IsGroup = true, IsActive = true };
        var childWh = new Warehouse(childWhId, companyId, "Pack Bay") { ParentWarehouseId = parentWhId, IsGroup = false, IsActive = true };
        var bundleItem = new Item(bundleItemId, companyId, "KIT-99", "Starter Kit", ItemType.Goods);
        var componentItem = new Item(componentItemId, companyId, "CMP-99", "Battery", ItemType.Goods);

        var bundle = new ProductBundle(Guid.NewGuid(), bundleItemId);
        bundle.Activate();
        bundle.AddItem(componentItemId, 2m, "Battery", "Unit");

        var bin = new Bin(Guid.NewGuid(), componentItemId, childWhId);
        bin.UpdateActualQty(11m, 110m);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bundleItem, componentItem }.AsQueryable()));
        var bundleRepo = Substitute.For<IRepository<ProductBundle, Guid>>();
        bundleRepo.WithDetailsAsync(Arg.Any<Expression<Func<ProductBundle, object>>[]>())
            .Returns(Task.FromResult(new[] { bundle }.AsQueryable()));
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { bin }.AsQueryable()));
        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { parentWh, childWh }.AsQueryable()));

        var lazyProvider = Substitute.For<IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IRepository<ProductBundle, Guid>>().Returns(bundleRepo);
        lazyProvider.LazyGetRequiredService<IRepository<Bin, Guid>>().Returns(binRepo);
        lazyProvider.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var svc = new SalesAnalyticsAppService(siRepo, custRepo, itemRepo)
        {
            LazyServiceProvider = lazyProvider,
        };

        var rows = await svc.GetAvailableStockForPackingItemsReportAsync(new AvailableStockForPackingItemsInputDto
        {
            CompanyId = companyId,
            WarehouseId = parentWhId,
        });

        rows.ShouldHaveSingleItem();
        rows[0].WarehouseId.ShouldBe(childWhId);
        rows[0].AvailablePackableBundles.ShouldBe(5m);
    }
}
