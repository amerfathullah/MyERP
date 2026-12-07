using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch106ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns((Guid?)null);
        var user = Substitute.For<ICurrentUser>();
        user.Id.Returns((Guid?)null);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(user);
        return lazy;
    }

    private static void RegisterMapper<TEntity, TDto>(IAbpLazyServiceProvider lazy, TDto dto)
    {
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<TEntity, TDto>(Arg.Any<TEntity>()).Returns(dto);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
    }

    private static IRepository<Item, Guid> BuildItemRepo(params Item[] items)
    {
        var repo = Substitute.For<IRepository<Item, Guid>>();
        foreach (var item in items)
        {
            repo.FindAsync(item.Id).Returns(item);
            repo.GetAsync(item.Id).Returns(item);
        }
        repo.GetQueryableAsync().Returns(items.AsQueryable());
        repo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>())
            .Returns(ci => items.Where(ci.Arg<Expression<Func<Item, bool>>>().Compile()).ToList());
        return repo;
    }

    private static IRepository<Warehouse, Guid> BuildWarehouseRepo(params Warehouse[] warehouses)
    {
        var repo = Substitute.For<IRepository<Warehouse, Guid>>();
        foreach (var wh in warehouses)
        {
            repo.FindAsync(wh.Id).Returns(wh);
            repo.GetAsync(wh.Id).Returns(wh);
        }
        repo.GetQueryableAsync().Returns(warehouses.AsQueryable());
        return repo;
    }

    private static CompanyRestrictionValidationService BuildCompanyRestriction(
        IRepository<Item, Guid> itemRepo,
        IRepository<Warehouse, Guid> whRepo,
        IRepository<Supplier, Guid>? supplierRepo = null)
    {
        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Array.Empty<CompanyRestrictionEntry>().AsQueryable());
        return new CompanyRestrictionValidationService(
            restrictionRepo,
            itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            supplierRepo ?? Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            whRepo);
    }

    [Fact]
    public async Task WorkOrder_Create_DefaultsScrapWarehouseToBomThenCompany_PR70518()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var rmItemId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var fgWhId = Guid.NewGuid();
        var wipWhId = Guid.NewGuid();
        var companyScrapWhId = Guid.NewGuid();

        var company = new Company(companyId, "Acme")
        {
            DefaultFgWarehouseId = fgWhId,
            DefaultWipWarehouseId = wipWhId,
            DefaultScrapWarehouseId = companyScrapWhId,
        };
        var fgItem = new Item(itemId, companyId, "FG-1", "Finished Good", ItemType.Goods);
        var rmItem = new Item(rmItemId, companyId, "RM-1", "Raw Material", ItemType.Goods);

        var bom = new BillOfMaterials(bomId, companyId, "BOM-1", itemId) { Quantity = 1m, Uom = "Unit", IsActive = true };
        bom.AddItem(new BomItem(Guid.NewGuid(), bomId, rmItemId, "Raw Material", 2m, 10m));

        var warehouses = new List<Warehouse>
        {
            new(fgWhId, companyId, "FG"),
            new(wipWhId, companyId, "WIP"),
            new(companyScrapWhId, companyId, "Scrap"),
        };

        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.GetAsync(bomId, includeDetails: true).Returns(bom);
        bomRepo.GetAsync(bomId).Returns(bom);
        bomRepo.FindAsync(bomId, includeDetails: true).Returns(bom);
        bomRepo.FindAsync(bomId).Returns(bom);
        bomRepo.GetQueryableAsync().Returns(new[] { bom }.AsQueryable());

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        WorkOrder? savedWo = null;
        woRepo.InsertAsync(Arg.Do<WorkOrder>(w => savedWo = w)).Returns(ci => ci.Arg<WorkOrder>());

        var itemRepo = BuildItemRepo(fgItem, rmItem);
        var whRepo = BuildWarehouseRepo(warehouses.ToArray());

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId).Returns(company);

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("WO", companyId).Returns("WO-001");

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Array.Empty<Bin>().AsQueryable());
        var binService = new BinService(binRepo);

        var mfgSettingsRepo = Substitute.For<IRepository<ManufacturingSettings, Guid>>();
        mfgSettingsRepo.GetQueryableAsync().Returns(Array.Empty<ManufacturingSettings>().AsQueryable());
        var woManager = new WorkOrderManager(itemRepo, bomRepo, mfgSettingsRepo);
        var itemValidation = new ItemTransactionValidationService(itemRepo, companyRepo);
        var itemDefaultRepo = Substitute.For<IRepository<ItemDefault, Guid>>();
        itemDefaultRepo.GetQueryableAsync().Returns(Array.Empty<ItemDefault>().AsQueryable());
        var itemDefaults = new ItemDefaultsResolutionService(
            itemRepo,
            Substitute.For<IRepository<ItemGroup, Guid>>(),
            itemDefaultRepo);
        var companyRestriction = BuildCompanyRestriction(itemRepo, whRepo);

        var lazy = BuildLazy();
        RegisterMapper<WorkOrder, WorkOrderDto>(lazy, new WorkOrderDto());
        lazy.LazyGetRequiredService<WorkOrderManager>().Returns(woManager);
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<ItemDefaultsResolutionService>().Returns(itemDefaults);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<IRepository<Company, Guid>>().Returns(companyRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);

        var service = new ManufacturingAppService(
            bomRepo,
            woRepo,
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            numGen,
            new StockValuationService(
                Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
                itemRepo,
                Substitute.For<ISettingProvider>()),
            binService)
        {
            LazyServiceProvider = lazy,
        };

        await service.CreateWorkOrderAsync(new CreateWorkOrderDto
        {
            CompanyId = companyId,
            ItemId = itemId,
            BomId = bomId,
            Quantity = 5m,
        });

        savedWo.ShouldNotBeNull();
        savedWo!.ScrapWarehouseId.ShouldBe(companyScrapWhId);
    }

    [Fact]
    public async Task JobCard_Create_SyncsBomOperationIdBySequence_PR70560()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var opId = Guid.NewGuid();
        var bomOp1Id = Guid.NewGuid();
        var bomOp2Id = Guid.NewGuid();

        var bom = new BillOfMaterials(bomId, companyId, "BOM-1", itemId) { Quantity = 1m, Uom = "Unit" };
        bom.AddOperation(new BomOperation(bomOp1Id, bomId, opId, 10, 15m));
        bom.AddOperation(new BomOperation(bomOp2Id, bomId, opId, 20, 30m));

        var wo = new WorkOrder(woId, companyId, "WO-1", itemId, bomId, 10m);
        wo.Submit();

        var jcRepo = Substitute.For<IRepository<JobCard, Guid>>();
        jcRepo.GetQueryableAsync().Returns(Array.Empty<JobCard>().AsQueryable());
        JobCard? savedJc = null;
        jcRepo.InsertAsync(Arg.Do<JobCard>(j => savedJc = j)).Returns(ci => ci.Arg<JobCard>());

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.GetAsync(woId).Returns(wo);

        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.GetAsync(bomId, includeDetails: true).Returns(bom);

        var settingProvider = Substitute.For<ISettingProvider>();
        settingProvider.GetOrNullAsync(Arg.Any<string>()).Returns((string?)null);

        var lazy = BuildLazy();
        RegisterMapper<JobCard, JobCardDto>(lazy, new JobCardDto());
        lazy.LazyGetRequiredService<IRepository<WorkOrder, Guid>>().Returns(woRepo);
        lazy.LazyGetRequiredService<IRepository<BillOfMaterials, Guid>>().Returns(bomRepo);
        lazy.LazyGetRequiredService<ISettingProvider>().Returns(settingProvider);

        var service = new JobCardAppService(jcRepo) { LazyServiceProvider = lazy };

        await service.CreateAsync(new CreateJobCardDto
        {
            CompanyId = companyId,
            WorkOrderId = woId,
            OperationId = opId,
            ForQuantity = 5m,
            SequenceId = 20,
        });

        savedJc.ShouldNotBeNull();
        savedJc!.BomOperationId.ShouldBe(bomOp2Id);
    }

    [Fact]
    public async Task DeliveryNote_Update_AppliesNewHeaderWarehouse_PR70545()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var oldWhId = Guid.NewGuid();
        var newWhId = Guid.NewGuid();
        var dnId = Guid.NewGuid();

        var dn = new DeliveryNote(dnId, companyId, customerId, oldWhId, "DN-001", new DateTime(2026, 12, 1));
        dn.AddItem(itemId, "Widget", 2m, 50m, 0m);

        var item = new Item(itemId, companyId, "W-1", "Widget", ItemType.Goods);
        var newWh = new Warehouse(newWhId, companyId, "New Warehouse");

        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.GetAsync(dnId).Returns(dn);

        var itemRepo = BuildItemRepo(item);
        var whRepo = BuildWarehouseRepo(newWh);

        var itemValidation = new ItemTransactionValidationService(itemRepo);
        var companyRestriction = BuildCompanyRestriction(itemRepo, whRepo);

        var salesTeamRepo = Substitute.For<IRepository<SalesTeamEntry, Guid>>();
        salesTeamRepo.GetQueryableAsync().Returns(Array.Empty<SalesTeamEntry>().AsQueryable());
        var salesTeamService = new SalesTeamService(
            Substitute.For<IRepository<SalesPerson, Guid>>(),
            salesTeamRepo,
            itemRepo);

        var lazy = BuildLazy();
        RegisterMapper<DeliveryNote, DeliveryNoteDto>(lazy, new DeliveryNoteDto());
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);

        var service = new DeliveryNoteAppService(
            dnRepo,
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            new StockValuationService(
                Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
                itemRepo,
                Substitute.For<ISettingProvider>()),
            new BinService(Substitute.For<IRepository<Bin, Guid>>()),
            null!,
            null!,
            null!,
            null!,
            itemValidation,
            null!,
            salesTeamService)
        {
            LazyServiceProvider = lazy,
        };

        await service.UpdateAsync(dnId, new CreateDeliveryNoteDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            WarehouseId = newWhId,
            PostingDate = new DateTime(2026, 12, 2),
            Items = new List<CreateDeliveryNoteItemDto>
            {
                new() { ItemId = itemId, Description = "Widget", Quantity = 2m, UnitPrice = 50m, Uom = "Unit" },
            },
        });

        dn.WarehouseId.ShouldBe(newWhId);
    }

    [Fact]
    public async Task PurchaseReceipt_Update_PropagatesHeaderWarehouseToUnmodifiedRows_PR70545()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var oldWhId = Guid.NewGuid();
        var newWhId = Guid.NewGuid();
        var customWhId = Guid.NewGuid();
        var prId = Guid.NewGuid();

        var item = new Item(itemId, companyId, "RM-1", "Raw Material", ItemType.Goods);
        var oldWh = new Warehouse(oldWhId, companyId, "Old");
        var newWh = new Warehouse(newWhId, companyId, "New");
        var customWh = new Warehouse(customWhId, companyId, "Custom");

        var itemRepo = BuildItemRepo(item);
        var whRepo = BuildWarehouseRepo(oldWh, newWh, customWh);

        var itemValidation = new ItemTransactionValidationService(itemRepo);
        var companyRestriction = BuildCompanyRestriction(itemRepo, whRepo);
        var uomConvRepo = Substitute.For<IRepository<UomConversion, Guid>>();
        uomConvRepo.GetQueryableAsync().Returns(Array.Empty<UomConversion>().AsQueryable());
        var uomService = new UomConversionService(uomConvRepo);

        PurchaseReceiptAppService BuildService(PurchaseReceipt pr)
        {
            var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
            prRepo.GetAsync(pr.Id).Returns(pr);
            var poRepo = Substitute.For<IRepository<PurchaseOrder, Guid>>();
            var settingProvider = Substitute.For<ISettingProvider>();
            settingProvider.GetOrNullAsync(Arg.Any<string>()).Returns((string?)null);
            var prManager = new MyERP.Purchasing.DomainServices.PurchaseReceiptManager(poRepo, prRepo);

            var lazy = BuildLazy();
            RegisterMapper<PurchaseReceipt, PurchaseReceiptDto>(lazy, new PurchaseReceiptDto());
            lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
            lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
            lazy.LazyGetRequiredService<UomConversionService>().Returns(uomService);
            lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
            lazy.LazyGetRequiredService<ISettingProvider>().Returns(settingProvider);
            lazy.LazyGetRequiredService<MyERP.Purchasing.DomainServices.PurchaseReceiptManager>().Returns(prManager);

            return new PurchaseReceiptAppService(
                prRepo,
                Substitute.For<IRepository<PurchaseOrder, Guid>>(),
                Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
                Substitute.For<IRepository<Company, Guid>>(),
                Substitute.For<IDocumentNumberGenerator>(),
                new StockValuationService(
                    Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
                    itemRepo,
                    Substitute.For<ISettingProvider>()),
                new BinService(Substitute.For<IRepository<Bin, Guid>>()),
                null!,
                null!,
                itemValidation)
            {
                LazyServiceProvider = lazy,
            };
        }

        // Case 1: header changes oldWhId -> newWhId and row still carries oldWhId -> propagates to newWhId
        var prPropagate = new PurchaseReceipt(prId, companyId, supplierId, oldWhId, "PR-1", new DateTime(2026, 12, 1));
        prPropagate.AddItem(itemId, "Raw Material", 5m, 10m, 0m, "Unit", warehouseId: oldWhId);
        await BuildService(prPropagate).UpdateAsync(prId, new CreatePurchaseReceiptDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            WarehouseId = newWhId,
            PostingDate = new DateTime(2026, 12, 1),
            Items = new List<CreatePurchaseReceiptItemDto>
            {
                new() { ItemId = itemId, Description = "Raw Material", Quantity = 5m, UnitPrice = 10m, Uom = "Unit", WarehouseId = oldWhId },
            },
        });
        prPropagate.WarehouseId.ShouldBe(newWhId);
        prPropagate.Items.Single().WarehouseId.ShouldBe(newWhId);

        // Case 2: row explicitly picked customWhId -> keeps customWhId even when header changes
        var prKeep = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, oldWhId, "PR-2", new DateTime(2026, 12, 1));
        prKeep.AddItem(itemId, "Raw Material", 5m, 10m, 0m, "Unit", warehouseId: oldWhId);
        await BuildService(prKeep).UpdateAsync(prKeep.Id, new CreatePurchaseReceiptDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            WarehouseId = newWhId,
            PostingDate = new DateTime(2026, 12, 1),
            Items = new List<CreatePurchaseReceiptItemDto>
            {
                new() { ItemId = itemId, Description = "Raw Material", Quantity = 5m, UnitPrice = 10m, Uom = "Unit", WarehouseId = customWhId },
            },
        });
        prKeep.WarehouseId.ShouldBe(newWhId);
        prKeep.Items.Single().WarehouseId.ShouldBe(customWhId);
    }

    [Fact]
    public async Task SubcontractingReceipt_Create_AutoPopulatesBomSecondaryItems_PR70601()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var scrapItemId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var scoId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var ccId = Guid.NewGuid();
        var expAccId = Guid.NewGuid();

        var supplier = new Supplier(supplierId, companyId, "Subcontractor");
        var fgItem = new Item(fgItemId, companyId, "FG-1", "Widget", ItemType.Goods);
        var scrapItem = new Item(scrapItemId, companyId, "SCRAP-1", "Metal Shavings", ItemType.Goods);
        var wh = new Warehouse(whId, companyId, "Main");
        var cc = new CostCenter(ccId, companyId, "Main CC");
        var expAcc = new Account(expAccId, companyId, "5000", "COGS", AccountType.Expense);

        var bom = new BillOfMaterials(bomId, companyId, "BOM-FG", fgItemId) { Quantity = 2m, Uom = "Unit", IsActive = true };
        var bomSec = new BomSecondaryItem(Guid.NewGuid(), bomId, scrapItemId, SecondaryItemType.Scrap, 0.5m)
        {
            ItemName = "Metal Shavings",
            Rate = 4m,
            ValuationType = SecondaryItemValuationType.ValuationRate,
        };
        bom.AddSecondaryItem(bomSec);

        var sco = new SubcontractingOrder(scoId, companyId, "SCO-1", new DateTime(2026, 12, 1), supplierId, whId);
        sco.AddItem(new SubcontractingOrderItem(Guid.NewGuid(), scoId, fgItemId, "Widget", 10m, 25m) { BomId = bomId });

        var scoRepo = Substitute.For<IRepository<SubcontractingOrder, Guid>>();
        scoRepo.FindAsync(scoId, includeDetails: true).Returns(sco);

        var scrRepo = Substitute.For<IRepository<SubcontractingReceipt, Guid>>();
        SubcontractingReceipt? savedScr = null;
        scrRepo.InsertAsync(Arg.Do<SubcontractingReceipt>(r => savedScr = r)).Returns(ci => ci.Arg<SubcontractingReceipt>());

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.GetAsync(supplierId).Returns(supplier);
        var itemRepo = BuildItemRepo(fgItem, scrapItem);
        var whRepo = BuildWarehouseRepo(wh);
        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetQueryableAsync().Returns(new[] { cc }.AsQueryable());
        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetQueryableAsync().Returns(new[] { expAcc }.AsQueryable());
        var bomRepo = Substitute.For<IRepository<BillOfMaterials, Guid>>();
        bomRepo.FindAsync(bomId, includeDetails: true).Returns(bom);

        var itemValidation = new ItemTransactionValidationService(itemRepo);
        var companyRestriction = BuildCompanyRestriction(itemRepo, whRepo, supplierRepo);

        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("SCR", companyId).Returns("SCR-001");

        var lazy = BuildLazy();
        RegisterMapper<SubcontractingReceipt, SubcontractingReceiptDto>(lazy, new SubcontractingReceiptDto());
        lazy.LazyGetRequiredService<IRepository<Supplier, Guid>>().Returns(supplierRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accRepo);
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<BillOfMaterials, Guid>>().Returns(bomRepo);

        var service = new SubcontractingAppService(
            scoRepo,
            scrRepo,
            numGen,
            new StockValuationService(
                Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
                itemRepo,
                Substitute.For<ISettingProvider>()),
            new BinService(Substitute.For<IRepository<Bin, Guid>>()))
        {
            LazyServiceProvider = lazy,
        };

        await service.CreateReceiptAsync(new CreateSubcontractingReceiptDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            SubcontractingOrderId = scoId,
            PostingDate = new DateTime(2026, 12, 2),
            WarehouseId = whId,
            Items = new List<CreateScrItemDto>
            {
                new()
                {
                    ItemId = fgItemId,
                    ItemName = "Widget",
                    Qty = 6m,
                    Rate = 25m,
                    WarehouseId = whId,
                    CostCenterId = ccId,
                    ExpenseAccountId = expAccId,
                },
            },
        });

        savedScr.ShouldNotBeNull();
        savedScr!.Items.Count.ShouldBe(2);
        var fgRow = savedScr.Items.Single(i => i.ItemId == fgItemId);
        var secRow = savedScr.Items.Single(i => i.ItemId == scrapItemId);
        secRow.Qty.ShouldBe(1.5m); // 0.5 * (6 / 2)
        secRow.SecondaryItemType.ShouldBe("Scrap");
        secRow.BomSecondaryItemId.ShouldBe(bomSec.Id);
        secRow.ReferenceFinishedGoodRowId.ShouldBe(fgRow.Id);
        secRow.WarehouseId.ShouldBe(whId);
        secRow.CostCenterId.ShouldBe(ccId);
        secRow.ExpenseAccountId.ShouldBe(expAccId);
    }
}
