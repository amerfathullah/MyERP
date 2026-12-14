using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 178):
/// - PR #70547 / #65938: Reject group warehouses (and foreign-company warehouses) in
///   SubcontractingAppService, RequestForQuotationAppService,
///   AssetCapitalizationAppService (Create + Update), and PlantFloorAppService (Create + Update).
/// </summary>
public class UpstreamBatch178ParityTests
{
    private static ItemTransactionValidationService CreateEmptyItemValidation()
    {
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());
        itemRepo.GetListAsync(
                Arg.Any<Expression<Func<Item, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<Item>());
        return new ItemTransactionValidationService(itemRepo);
    }

    [Fact]
    public async Task SubcontractingOrderCreate_RejectsGroupWarehouse_PR70547()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var groupWh = new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true };

        var supplier = new Supplier(supplierId, companyId, "Subcontractor Co");
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);
        supplierRepo.FindAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(supplier);

        var poManager = new PurchaseOrderManager(
            supplierRepo,
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<MaterialRequest, Guid>>());

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetQueryableAsync().Returns(new[] { groupWh }.AsQueryable());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<PurchaseOrderManager>().Returns(poManager);
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new SubcontractingAppService(
            Substitute.For<IRepository<SubcontractingOrder, Guid>>(),
            Substitute.For<IRepository<SubcontractingReceipt, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateOrderAsync(new CreateSubcontractingOrderDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            OrderDate = new DateTime(2026, 6, 1),
            Items = new List<CreateScoItemDto>
            {
                new() { ItemId = Guid.NewGuid(), ItemName = "Assembly", Qty = 2m, Rate = 100m, WarehouseId = groupWhId },
            },
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");
    }

    [Fact]
    public async Task RequestForQuotationCreate_RejectsGroupWarehouse_PR70547()
    {
        var companyId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var groupWh = new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true };

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(
                Arg.Any<Expression<Func<Warehouse, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<Warehouse> { groupWh });

        var numberGenerator = Substitute.For<IDocumentNumberGenerator>();
        numberGenerator.GenerateAsync("RFQ", companyId, Arg.Any<DateTime?>()).Returns("RFQ-0001");

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();

        var itemValidation = CreateEmptyItemValidation();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentTenant);
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new RequestForQuotationAppService(
            Substitute.For<IRepository<RequestForQuotation, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            numberGenerator)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateRfqDto
        {
            CompanyId = companyId,
            TransactionDate = new DateTime(2026, 6, 1),
            Items = new List<CreateRfqItemDto>
            {
                new() { ItemId = Guid.NewGuid(), Description = "Steel Pipe", Qty = 5m, WarehouseId = groupWhId },
            },
            Suppliers = new List<CreateRfqSupplierDto>
            {
                new() { SupplierId = Guid.NewGuid() },
            },
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");
    }

    [Fact]
    public async Task AssetCapitalizationCreateAndUpdate_RejectGroupAndForeignWarehouses_PR70547_PR65938()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var targetAssetId = Guid.NewGuid();
        var capId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var foreignWhId = Guid.NewGuid();

        var targetAsset = new Asset(targetAssetId, companyA, "AS-001", "Lathe Machine", new DateTime(2026, 6, 1), 10000m);
        var draftCap = new AssetCapitalization(capId, companyA, "AS-CAP-001", new DateTime(2026, 6, 1), targetAssetId);
        var groupWh = new Warehouse(groupWhId, companyA, "All Warehouses") { IsGroup = true };
        var foreignWh = new Warehouse(foreignWhId, companyB, "Foreign Store");

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.GetAsync(targetAssetId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(targetAsset);

        var capRepo = Substitute.For<IRepository<AssetCapitalization, Guid>>();
        capRepo.WithDetailsAsync(Arg.Any<Expression<Func<AssetCapitalization, object>>[]>())
            .Returns(new[] { draftCap }.AsQueryable());

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);
        whRepo.FindAsync(foreignWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignWh);

        var itemValidation = CreateEmptyItemValidation();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new AssetCapitalizationAppService(
            capRepo,
            assetRepo,
            Substitute.For<IRepository<AssetActivity, Guid>>(),
            new AssetCapitalizationMapper(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var groupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetCapitalizationDto
        {
            CompanyId = companyA,
            PostingDate = new DateTime(2026, 6, 1),
            TargetAssetId = targetAssetId,
            StockItems = new List<CreateUpdateAssetCapitalizationStockItemDto>
            {
                new() { ItemId = Guid.NewGuid(), ItemName = "Motor", Qty = 1m, Rate = 500m, WarehouseId = groupWhId },
            },
        }));
        groupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (groupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var foreignEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(capId, new CreateUpdateAssetCapitalizationDto
        {
            CompanyId = companyA,
            PostingDate = new DateTime(2026, 6, 1),
            TargetAssetId = targetAssetId,
            StockItems = new List<CreateUpdateAssetCapitalizationStockItemDto>
            {
                new() { ItemId = Guid.NewGuid(), ItemName = "Motor", Qty = 1m, Rate = 500m, WarehouseId = foreignWhId },
            },
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task PlantFloorCreateAndUpdate_RejectGroupAndForeignWarehouses_PR70547_PR65938()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var foreignWhId = Guid.NewGuid();

        var groupWh = new Warehouse(groupWhId, companyA, "All Warehouses") { IsGroup = true };
        var foreignWh = new Warehouse(foreignWhId, companyB, "Foreign Store");

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);
        whRepo.FindAsync(foreignWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignWh);

        var service = new PlantFloorAppService(
            Substitute.For<IRepository<PlantFloor, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            whRepo);

        var groupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdatePlantFloorDto
        {
            CompanyId = companyA,
            FloorName = "Main Assembly",
            WarehouseId = groupWhId,
            IsActive = true,
        }));
        groupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (groupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var foreignEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(Guid.NewGuid(), new CreateUpdatePlantFloorDto
        {
            CompanyId = companyA,
            FloorName = "Main Assembly",
            WarehouseId = foreignWhId,
            IsActive = true,
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
