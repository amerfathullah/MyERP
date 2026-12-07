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
using MyERP.Core.Entities;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Maintenance;
using MyERP.Maintenance.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.Linq;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

public class UpstreamBatch117ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var currentTenant = Substitute.For<ICurrentTenant>();
        currentTenant.Id.Returns((Guid?)null);

        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(currentTenant);
        lazy.LazyGetService<ICurrentTenant>().Returns(currentTenant);
        return lazy;
    }

    private static void RegisterMapper<TSrc, TDst>(IAbpLazyServiceProvider lazy, TDst result)
    {
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<TSrc, TDst>(Arg.Any<TSrc>()).Returns(result);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
    }

    [Fact]
    public async Task AssetMaintenance_Update_RecomputesNextDueDateWhenScheduleChanges_CommitB46a89ad54()
    {
        var companyId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var maintId = Guid.NewGuid();
        var startDate = new DateTime(2026, 1, 1);

        var asset = new Asset(assetId, companyId, "AST-117", "Generator", new DateTime(2025, 1, 1), 50000m);
        asset.Submit();

        var maint = new AssetMaintenance(maintId, companyId, assetId) { AssetName = "Generator" };
        var task = maint.AddTask(
            "Oil Change",
            MaintenancePeriodicity.Monthly,
            startDate,
            nextDueDate: new DateTime(2026, 2, 1));

        var openLog = new AssetMaintenanceLog(
            Guid.NewGuid(),
            companyId,
            maintId,
            task.Id,
            assetId,
            "Oil Change",
            new DateTime(2026, 2, 1),
            MaintenancePeriodicity.Monthly);

        var maintRepo = Substitute.For<IRepository<AssetMaintenance, Guid>>();
        maintRepo.WithDetailsAsync(Arg.Any<Expression<Func<AssetMaintenance, object>>[]>())
            .Returns(Task.FromResult(new[] { maint }.AsQueryable()));
        maintRepo.UpdateAsync(Arg.Any<AssetMaintenance>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<AssetMaintenance>()));

        var logRepo = Substitute.For<IRepository<AssetMaintenanceLog, Guid>>();
        logRepo.GetListAsync(Arg.Any<Expression<Func<AssetMaintenanceLog, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<AssetMaintenanceLog> { openLog });

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.GetAsync(assetId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(asset);

        var asyncExec = Substitute.For<IAsyncQueryableExecuter>();
        asyncExec.FirstOrDefaultAsync(Arg.Any<IQueryable<AssetMaintenance>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IQueryable<AssetMaintenance>>().FirstOrDefault()));

        var lazy = BuildLazy();
        RegisterMapper<AssetMaintenance, AssetMaintenanceDto>(lazy, new AssetMaintenanceDto());
        lazy.LazyGetRequiredService<IAsyncQueryableExecuter>().Returns(asyncExec);

        var svc = new AssetMaintenanceAppService(
            maintRepo,
            logRepo,
            assetRepo,
            Substitute.For<IRepository<AssetMaintenanceTeam, Guid>>(),
            Substitute.For<IRepository<Employee, Guid>>())
        { LazyServiceProvider = lazy };

        // Case 1: Change periodicity Monthly -> Quarterly while keeping old NextDueDate -> must recompute to 2026-04-01
        await svc.UpdateAsync(maintId, new CreateUpdateAssetMaintenanceDto
        {
            CompanyId = companyId,
            AssetId = assetId,
            AssetName = "Generator",
            Tasks = new List<CreateUpdateAssetMaintenanceTaskDto>
            {
                new()
                {
                    Id = task.Id,
                    MaintenanceTask = "Oil Change",
                    Periodicity = MaintenancePeriodicity.Quarterly,
                    StartDate = startDate,
                    NextDueDate = new DateTime(2026, 2, 1),
                    MaintenanceStatus = AssetMaintenanceStatus.Planned,
                },
            },
        });

        task.NextDueDate.ShouldBe(new DateTime(2026, 4, 1));
        openLog.DueDate.ShouldBe(new DateTime(2026, 4, 1));

        // Case 2: Change periodicity Quarterly -> Yearly AND explicitly pass a custom NextDueDate -> preserve custom date
        var explicitDue = new DateTime(2026, 9, 15);
        await svc.UpdateAsync(maintId, new CreateUpdateAssetMaintenanceDto
        {
            CompanyId = companyId,
            AssetId = assetId,
            AssetName = "Generator",
            Tasks = new List<CreateUpdateAssetMaintenanceTaskDto>
            {
                new()
                {
                    Id = task.Id,
                    MaintenanceTask = "Oil Change",
                    Periodicity = MaintenancePeriodicity.Yearly,
                    StartDate = startDate,
                    NextDueDate = explicitDue,
                    MaintenanceStatus = AssetMaintenanceStatus.Planned,
                },
            },
        });

        task.NextDueDate.ShouldBe(explicitDue);
        openLog.DueDate.ShouldBe(explicitDue);
    }

    [Fact]
    public async Task StockEntry_Update_PropagatesChangedHeaderCostCenterToRows_CommitA5e4f0a40a()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var ccOldId = Guid.NewGuid();
        var ccNewId = Guid.NewGuid();
        var ccOverrideId = Guid.NewGuid();
        var seId = Guid.NewGuid();

        var item = new Item(itemId, companyId, "ITEM-117", "Cable", ItemType.Goods)
        {
            IsActive = true,
            MaintainStock = true,
        };
        var wh = new Warehouse(whId, companyId, "Main Store");
        var ccOld = new CostCenter(ccOldId, companyId, "Old CC");
        var ccNew = new CostCenter(ccNewId, companyId, "New CC");
        var ccOverride = new CostCenter(ccOverrideId, companyId, "Override CC");

        var entry = new StockEntry(seId, companyId, StockEntryType.MaterialReceipt, new DateTime(2026, 12, 1))
        {
            EntryNumber = "SE-117",
            CostCenterId = ccOldId,
        };
        entry.AddItem(itemId, 5m, null, whId, 10m);
        entry.Items[0].CostCenterId = ccOldId;

        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        seRepo.GetAsync(seId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(entry);
        seRepo.UpdateAsync(Arg.Any<StockEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<StockEntry>()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Item> { item });

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(Arg.Any<Expression<Func<Warehouse, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Warehouse> { wh });
        whRepo.FindAsync(whId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(wh);
        whRepo.GetAsync(whId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(wh);

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetListAsync(Arg.Any<Expression<Func<CostCenter, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<CostCenter> { ccOld, ccNew, ccOverride });

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CompanyRestrictionEntry>().AsQueryable()));
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo, itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            whRepo);

        var seManager = new StockEntryManager(whRepo, itemRepo, companyRestriction);
        var lazy = BuildLazy();
        RegisterMapper<StockEntry, StockEntryDto>(lazy, new StockEntryDto());
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(new ItemTransactionValidationService(itemRepo));
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<StockEntryManager>().Returns(seManager);
        lazy.LazyGetRequiredService<IRepository<MaterialRequest, Guid>>().Returns(Substitute.For<IRepository<MaterialRequest, Guid>>());
        lazy.LazyGetRequiredService<IRepository<WorkOrder, Guid>>().Returns(Substitute.For<IRepository<WorkOrder, Guid>>());
        lazy.LazyGetRequiredService<IRepository<ItemAlternative, Guid>>().Returns(Substitute.For<IRepository<ItemAlternative, Guid>>());
        lazy.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>().Returns(Substitute.For<IRepository<ManufacturingSettings, Guid>>());

        var svc = new StockEntryAppService(
            seRepo,
            Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            Substitute.For<ISettingProvider>())
        { LazyServiceProvider = lazy };

        // Case 1: Header CostCenterId changes ccOld -> ccNew while row still carries ccOld -> row updates to ccNew
        await svc.UpdateAsync(seId, new CreateStockEntryDto
        {
            CompanyId = companyId,
            EntryType = StockEntryType.MaterialReceipt,
            PostingDate = new DateTime(2026, 12, 1),
            CostCenterId = ccNewId,
            Items = new List<CreateStockEntryItemDto>
            {
                new()
                {
                    ItemId = itemId,
                    Quantity = 5m,
                    TargetWarehouseId = whId,
                    ValuationRate = 10m,
                    CostCenterId = ccOldId,
                },
            },
        });

        entry.CostCenterId.ShouldBe(ccNewId);
        entry.Items.Single().CostCenterId.ShouldBe(ccNewId);

        // Case 2: Header CostCenterId stays ccNew while row specifies ccOverride -> row keeps ccOverride
        await svc.UpdateAsync(seId, new CreateStockEntryDto
        {
            CompanyId = companyId,
            EntryType = StockEntryType.MaterialReceipt,
            PostingDate = new DateTime(2026, 12, 1),
            CostCenterId = ccNewId,
            Items = new List<CreateStockEntryItemDto>
            {
                new()
                {
                    ItemId = itemId,
                    Quantity = 5m,
                    TargetWarehouseId = whId,
                    ValuationRate = 10m,
                    CostCenterId = ccOverrideId,
                },
            },
        });

        entry.Items.Single().CostCenterId.ShouldBe(ccOverrideId);
    }
}
