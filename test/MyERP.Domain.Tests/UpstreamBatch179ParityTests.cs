using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.Linq;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 179):
/// - PR #70547 / #65938: Reject group warehouses and foreign-company warehouses in
///   AssetRepairAppService (Create + Update), BomCreatorAppService (Create + Update),
///   and RepostItemValuationAppService (Create).
/// </summary>
public class UpstreamBatch179ParityTests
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
    public async Task AssetRepairCreateAndUpdate_RejectGroupAndForeignWarehouses_PR70547_PR65938()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var repairId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var foreignWhId = Guid.NewGuid();

        var asset = new Asset(assetId, companyA, "AS-100", "Hydraulic Press", new DateTime(2026, 6, 1), 25000m);
        asset.Submit();
        var draftRepair = new AssetRepair(repairId, "AS-REP-001", companyA, assetId);
        var groupWh = new Warehouse(groupWhId, companyA, "All Warehouses") { IsGroup = true };
        var foreignWh = new Warehouse(foreignWhId, companyB, "Foreign Store");

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.GetAsync(assetId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(asset);

        var repairRepo = Substitute.For<IRepository<AssetRepair, Guid>>();
        repairRepo.WithDetailsAsync(Arg.Any<Expression<Func<AssetRepair, object>>[]>())
            .Returns(new[] { draftRepair }.AsQueryable());

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);
        whRepo.FindAsync(foreignWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignWh);

        var executer = Substitute.For<IAsyncQueryableExecuter>();
        executer.FirstOrDefaultAsync(
                Arg.Any<IQueryable<AssetRepair>>(),
                Arg.Any<Expression<Func<AssetRepair, bool>>>(),
                Arg.Any<CancellationToken>())
            .Returns(draftRepair);

        var itemValidation = CreateEmptyItemValidation();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IAsyncQueryableExecuter>().Returns(executer);
        lazy.LazyGetService<IAsyncQueryableExecuter>(Arg.Any<Func<IServiceProvider, object>>()).Returns(executer);
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new AssetRepairAppService(
            repairRepo,
            assetRepo,
            Substitute.For<IRepository<AssetActivity, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            new AssetRepairMapper(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var groupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetRepairDto
        {
            CompanyId = companyA,
            AssetId = assetId,
            FailureDate = new DateTime(2026, 6, 1),
            StockItems = new List<CreateUpdateAssetRepairConsumedItemDto>
            {
                new() { ItemId = Guid.NewGuid(), ItemName = "Seal Kit", Qty = 1m, ValuationRate = 50m, WarehouseId = groupWhId },
            },
        }));
        groupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (groupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var foreignEx = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(repairId, new CreateUpdateAssetRepairDto
        {
            CompanyId = companyA,
            AssetId = assetId,
            FailureDate = new DateTime(2026, 6, 1),
            StockItems = new List<CreateUpdateAssetRepairConsumedItemDto>
            {
                new() { ItemId = Guid.NewGuid(), ItemName = "Seal Kit", Qty = 1m, ValuationRate = 50m, WarehouseId = foreignWhId },
            },
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task BomCreatorCreate_RejectsGroupAndForeignDefaultWarehouse_PR70547_PR65938()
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

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(currentTenant);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new BomCreatorAppService(
            Substitute.For<IRepository<BomCreator, Guid>>(),
            null!,
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var groupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateBomCreatorDto
        {
            CompanyId = companyA,
            FinishedGoodItemId = Guid.NewGuid(),
            Qty = 1m,
            DefaultWarehouseId = groupWhId,
            Items = new List<BomCreatorItemDto>(),
        }));
        groupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (groupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var foreignEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateBomCreatorDto
        {
            CompanyId = companyA,
            FinishedGoodItemId = Guid.NewGuid(),
            Qty = 1m,
            DefaultWarehouseId = foreignWhId,
            Items = new List<BomCreatorItemDto>(),
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task RepostItemValuationCreate_RejectsGroupAndForeignWarehouse_PR70547_PR65938()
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

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new RepostItemValuationAppService(
            Substitute.For<IRepository<RepostItemValuation, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var groupEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateRepostItemValuationDto
        {
            CompanyId = companyA,
            BasedOn = 0,
            ItemId = Guid.NewGuid(),
            WarehouseId = groupWhId,
            PostingDate = new DateTime(2026, 6, 1),
        }));
        groupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (groupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Group warehouse");

        var foreignEx = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateRepostItemValuationDto
        {
            CompanyId = companyA,
            BasedOn = 0,
            ItemId = Guid.NewGuid(),
            WarehouseId = foreignWhId,
            PostingDate = new DateTime(2026, 6, 1),
        }));
        foreignEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
