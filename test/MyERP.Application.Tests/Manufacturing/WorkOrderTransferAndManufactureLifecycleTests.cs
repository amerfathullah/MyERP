using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Manufacturing;

public abstract class WorkOrderTransferAndManufactureLifecycleTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private async Task<(Company Company, Item Fg, Item RmA, Item RmB, Warehouse Stores, Warehouse Wip, Warehouse FgWh, BillOfMaterials Bom)>
        SeedManufacturingFixtureAsync(string suffix)
    {
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
        var bomRepo = GetRequiredService<IRepository<BillOfMaterials, Guid>>();
        var seriesRepo = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var settingsRepo = GetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        var accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        var costCenterRepo = GetRequiredService<IRepository<CostCenter, Guid>>();
        var fiscalYearRepo = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var sleRepo = GetRequiredService<IRepository<StockLedgerEntry, Guid>>();

        var company = await companyRepo.InsertAsync(new Company(Guid.NewGuid(), $"WO Lifecycle Co {suffix}"), autoSave: true);
        var stockAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"91{suffix}", "Stock", AccountType.Asset), autoSave: true);
        var expenseAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"92{suffix}", "Expense", AccountType.Expense), autoSave: true);
        var adjustmentAccount = await accountRepo.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"93{suffix}", "Stock Adjustment", AccountType.Equity), autoSave: true);
        var costCenter = await costCenterRepo.InsertAsync(new CostCenter(Guid.NewGuid(), company.Id, $"CC {suffix}"), autoSave: true);

        company.DefaultInventoryAccountId = stockAccount.Id;
        company.DefaultExpenseAccountId = expenseAccount.Id;
        company.DefaultStockAdjustmentAccountId = adjustmentAccount.Id;
        company.DefaultCostCenterId = costCenter.Id;
        await companyRepo.UpdateAsync(company, autoSave: true);

        await fiscalYearRepo.InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{suffix}", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)),
            autoSave: true);
        await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"SE Series {suffix}", "SE", $"SE{suffix}-"), autoSave: true);
        await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"StockEntry Series {suffix}", "StockEntry", $"STE{suffix}-"), autoSave: true);
        await seriesRepo.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"JE Series {suffix}", "JournalEntry", $"JE{suffix}-"), autoSave: true);
        await settingsRepo.InsertAsync(new ManufacturingSettings(Guid.NewGuid(), company.Id)
        {
            OverproductionPercentage = 0m,
            TransferExtraMaterialsPercentage = 0m,
            BackflushRawMaterialsBasedOn = "BOM",
        }, autoSave: true);

        var fg = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, $"FG-{suffix}", $"FG {suffix}", ItemType.Goods) { MaintainStock = true }, autoSave: true);
        var rmA = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, $"RMA-{suffix}", $"RM A {suffix}", ItemType.Goods) { MaintainStock = true }, autoSave: true);
        var rmB = await itemRepo.InsertAsync(new Item(Guid.NewGuid(), company.Id, $"RMB-{suffix}", $"RM B {suffix}", ItemType.Goods) { MaintainStock = true }, autoSave: true);

        var stores = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"Stores {suffix}"), autoSave: true);
        var wip = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"WIP {suffix}"), autoSave: true);
        var fgWh = await warehouseRepo.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"FGWh {suffix}"), autoSave: true);

        var bom = new BillOfMaterials(Guid.NewGuid(), company.Id, $"BOM-{suffix}", fg.Id)
        {
            Quantity = 1m,
            SourceWarehouseId = stores.Id,
            TargetWarehouseId = fgWh.Id,
            IsActive = true,
        };
        bom.AddItem(new BomItem(Guid.NewGuid(), bom.Id, rmA.Id, "RM A", 2m, 10m));
        bom.AddItem(new BomItem(Guid.NewGuid(), bom.Id, rmB.Id, "RM B", 3m, 5m));
        await bomRepo.InsertAsync(bom, autoSave: true);

        await sleRepo.InsertAsync(new StockLedgerEntry(
            Guid.NewGuid(), company.Id, rmA.Id, stores.Id,
            DateTime.Today.AddDays(-1), quantityChange: 200m, valuationRate: 10m,
            balanceQuantity: 200m, balanceValue: 2000m)
        {
            StockQueue = "[[200,10]]",
        }, autoSave: true);
        await sleRepo.InsertAsync(new StockLedgerEntry(
            Guid.NewGuid(), company.Id, rmB.Id, stores.Id,
            DateTime.Today.AddDays(-1), quantityChange: 300m, valuationRate: 5m,
            balanceQuantity: 300m, balanceValue: 1500m)
        {
            StockQueue = "[[300,5]]",
        }, autoSave: true);

        return (company, fg, rmA, rmB, stores, wip, fgWh, bom);
    }

    [Fact]
    public async Task MaterialTransfer_MeasuresFgCoverage_MovesToInProcess_AndRevertsOnCancel()
    {
        var (company, fg, rmA, rmB, stores, wip, fgWh, bom) = await SeedManufacturingFixtureAsync("T1");
        var woRepo = GetRequiredService<IRepository<WorkOrder, Guid>>();
        var seRepo = GetRequiredService<IRepository<StockEntry, Guid>>();
        var stockEntryAppService = GetRequiredService<IStockEntryAppService>();

        var wo = new WorkOrder(Guid.NewGuid(), company.Id, "WO-LC-001", fg.Id, bom.Id, quantity: 10m)
        {
            SourceWarehouseId = stores.Id,
            WipWarehouseId = wip.Id,
            FgWarehouseId = fgWh.Id,
        };
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmA.Id, "RM A", requiredQuantity: 20m) { SourceWarehouseId = stores.Id });
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmB.Id, "RM B", requiredQuantity: 30m) { SourceWarehouseId = stores.Id });
        wo.Submit();
        await woRepo.InsertAsync(wo, autoSave: true);

        // Partial transfer without FgCompletedQty: 10 of 20 RM A (50%) and 30 of 30 RM B (100%) => covers 5 FG (NOT 40 RM units!)
        var partialTransfer = new StockEntry(Guid.NewGuid(), company.Id, StockEntryType.MaterialTransferForManufacture, DateTime.Today)
        {
            EntryNumber = "SE-T1-PARTIAL",
            WorkOrderId = wo.Id,
            FgCompletedQty = 0m,
        };
        partialTransfer.AddItem(rmA.Id, 10m, stores.Id, wip.Id, 10m);
        partialTransfer.AddItem(rmB.Id, 30m, stores.Id, wip.Id, 5m);
        await seRepo.InsertAsync(partialTransfer, autoSave: true);

        await stockEntryAppService.SubmitAsync(partialTransfer.Id);
        await stockEntryAppService.PostAsync(partialTransfer.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var updatedWo = await woRepo.GetAsync(wo.Id, includeDetails: true);
            updatedWo.MaterialTransferred.ShouldBe(5m);
            updatedWo.Status.ShouldBe(WorkOrderStatus.InProcess);
        });

        // Cancel transfer => MaterialTransferred returns to 0 and status reverts to NotStarted
        await stockEntryAppService.CancelAsync(partialTransfer.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var revertedWo = await woRepo.GetAsync(wo.Id, includeDetails: true);
            revertedWo.MaterialTransferred.ShouldBe(0m);
            revertedWo.Status.ShouldBe(WorkOrderStatus.NotStarted);
        });
    }

    [Fact]
    public async Task MaterialTransfer_BlocksExcessTransferInBomMode_AndAllowsInMaterialTransferredMode()
    {
        var (company, fg, rmA, rmB, stores, wip, fgWh, bom) = await SeedManufacturingFixtureAsync("T2");
        var woRepo = GetRequiredService<IRepository<WorkOrder, Guid>>();
        var seRepo = GetRequiredService<IRepository<StockEntry, Guid>>();
        var settingsRepo = GetRequiredService<IRepository<ManufacturingSettings, Guid>>();
        var stockEntryAppService = GetRequiredService<IStockEntryAppService>();

        var wo = new WorkOrder(Guid.NewGuid(), company.Id, "WO-LC-002", fg.Id, bom.Id, quantity: 10m)
        {
            SourceWarehouseId = stores.Id,
            WipWarehouseId = wip.Id,
            FgWarehouseId = fgWh.Id,
        };
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmA.Id, "RM A", requiredQuantity: 20m) { SourceWarehouseId = stores.Id });
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmB.Id, "RM B", requiredQuantity: 30m) { SourceWarehouseId = stores.Id });
        wo.Submit();
        await woRepo.InsertAsync(wo, autoSave: true);

        var excessTransfer = new StockEntry(Guid.NewGuid(), company.Id, StockEntryType.MaterialTransferForManufacture, DateTime.Today)
        {
            EntryNumber = "SE-T2-EXCESS",
            WorkOrderId = wo.Id,
        };
        excessTransfer.AddItem(rmA.Id, 25m, stores.Id, wip.Id, 10m); // required is 20, allowance 0%
        await seRepo.InsertAsync(excessTransfer, autoSave: true);

        var ex = await Should.ThrowAsync<BusinessException>(() => stockEntryAppService.SubmitAsync(excessTransfer.Id));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Maximum transferable quantity");

        // Switch company backflush setting to Material Transferred for Manufacture => excess transfer allowed
        await WithUnitOfWorkAsync(async () =>
        {
            var settings = await settingsRepo.GetAsync(s => s.CompanyId == company.Id);
            settings.BackflushRawMaterialsBasedOn = "Material Transferred for Manufacture";
            await settingsRepo.UpdateAsync(settings, autoSave: true);
        });

        await stockEntryAppService.SubmitAsync(excessTransfer.Id);
        await stockEntryAppService.PostAsync(excessTransfer.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var afterPost = await woRepo.GetAsync(wo.Id, includeDetails: true);
            afterPost.RequiredItems.Single(r => r.ItemId == rmA.Id).TransferredQuantity.ShouldBe(25m);
        });
    }

    [Fact]
    public async Task Manufacture_RejectsQtyExceedingTransferredMaterial()
    {
        var (company, fg, rmA, rmB, stores, wip, fgWh, bom) = await SeedManufacturingFixtureAsync("T3");
        var woRepo = GetRequiredService<IRepository<WorkOrder, Guid>>();
        var seRepo = GetRequiredService<IRepository<StockEntry, Guid>>();
        var stockEntryAppService = GetRequiredService<IStockEntryAppService>();

        var wo = new WorkOrder(Guid.NewGuid(), company.Id, "WO-LC-003", fg.Id, bom.Id, quantity: 10m)
        {
            SourceWarehouseId = stores.Id,
            WipWarehouseId = wip.Id,
            FgWarehouseId = fgWh.Id,
        };
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmA.Id, "RM A", requiredQuantity: 20m) { SourceWarehouseId = stores.Id });
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmB.Id, "RM B", requiredQuantity: 30m) { SourceWarehouseId = stores.Id });
        wo.Submit();
        await woRepo.InsertAsync(wo, autoSave: true);

        // Transfer enough for 4 FG
        var transfer = new StockEntry(Guid.NewGuid(), company.Id, StockEntryType.MaterialTransferForManufacture, DateTime.Today)
        {
            EntryNumber = "SE-T3-XFER",
            WorkOrderId = wo.Id,
            FgCompletedQty = 4m,
        };
        transfer.AddItem(rmA.Id, 8m, stores.Id, wip.Id, 10m);
        transfer.AddItem(rmB.Id, 12m, stores.Id, wip.Id, 5m);
        await seRepo.InsertAsync(transfer, autoSave: true);
        await stockEntryAppService.SubmitAsync(transfer.Id);
        await stockEntryAppService.PostAsync(transfer.Id);

        // Attempt to manufacture 6 FG (> 4 transferred)
        var mfgEntry = new StockEntry(Guid.NewGuid(), company.Id, StockEntryType.Manufacture, DateTime.Today)
        {
            EntryNumber = "SE-T3-MFG",
            WorkOrderId = wo.Id,
            FgCompletedQty = 6m,
        };
        mfgEntry.AddItem(rmA.Id, 12m, wip.Id, null, 10m);
        mfgEntry.AddItem(rmB.Id, 18m, wip.Id, null, 5m);
        mfgEntry.AddItem(fg.Id, 6m, null, fgWh.Id, 35m, isFinishedItem: true);
        await seRepo.InsertAsync(mfgEntry, autoSave: true);

        var ex = await Should.ThrowAsync<BusinessException>(() => stockEntryAppService.SubmitAsync(mfgEntry.Id));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be more than 4");
    }

    [Fact]
    public async Task SkipTransferWorkOrder_AutoStartsOnManufacture_AndRevertsToNotStartedOnCancel()
    {
        var (company, fg, rmA, rmB, stores, wip, fgWh, bom) = await SeedManufacturingFixtureAsync("T4");
        var woRepo = GetRequiredService<IRepository<WorkOrder, Guid>>();
        var seRepo = GetRequiredService<IRepository<StockEntry, Guid>>();
        var stockEntryAppService = GetRequiredService<IStockEntryAppService>();

        var wo = new WorkOrder(Guid.NewGuid(), company.Id, "WO-LC-004", fg.Id, bom.Id, quantity: 10m)
        {
            SourceWarehouseId = stores.Id,
            WipWarehouseId = wip.Id,
            FgWarehouseId = fgWh.Id,
            SkipTransfer = true,
        };
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmA.Id, "RM A", requiredQuantity: 20m) { SourceWarehouseId = stores.Id });
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmB.Id, "RM B", requiredQuantity: 30m) { SourceWarehouseId = stores.Id });
        wo.Submit();
        await woRepo.InsertAsync(wo, autoSave: true);

        wo.Status.ShouldBe(WorkOrderStatus.Submitted);

        // Manufacture 4 FG directly without calling Start() or transferring to WIP
        var mfgEntry = new StockEntry(Guid.NewGuid(), company.Id, StockEntryType.Manufacture, DateTime.Today)
        {
            EntryNumber = "SE-T4-MFG",
            WorkOrderId = wo.Id,
            FgCompletedQty = 4m,
        };
        mfgEntry.AddItem(rmA.Id, 8m, stores.Id, null, 10m);
        mfgEntry.AddItem(rmB.Id, 12m, stores.Id, null, 5m);
        mfgEntry.AddItem(fg.Id, 4m, null, fgWh.Id, 35m, isFinishedItem: true);
        await seRepo.InsertAsync(mfgEntry, autoSave: true);

        await stockEntryAppService.SubmitAsync(mfgEntry.Id);
        await stockEntryAppService.PostAsync(mfgEntry.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var inProcessWo = await woRepo.GetAsync(wo.Id, includeDetails: true);
            inProcessWo.Status.ShouldBe(WorkOrderStatus.InProcess);
            inProcessWo.ProducedQuantity.ShouldBe(4m);
        });

        // Cancel manufacture entry => reverts back to NotStarted
        await stockEntryAppService.CancelAsync(mfgEntry.Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var revertedWo = await woRepo.GetAsync(wo.Id, includeDetails: true);
            revertedWo.ProducedQuantity.ShouldBe(0m);
            revertedWo.Status.ShouldBe(WorkOrderStatus.NotStarted);
        });
    }

    [Fact]
    public async Task CreateMaterialTransfer_AllowsStockReservedWorkOrder()
    {
        var (company, fg, rmA, rmB, stores, wip, fgWh, bom) = await SeedManufacturingFixtureAsync("T5");
        var woRepo = GetRequiredService<IRepository<WorkOrder, Guid>>();
        var mfgAppService = GetRequiredService<IManufacturingAppService>();

        var wo = new WorkOrder(Guid.NewGuid(), company.Id, "WO-LC-005", fg.Id, bom.Id, quantity: 5m)
        {
            SourceWarehouseId = stores.Id,
            WipWarehouseId = wip.Id,
            FgWarehouseId = fgWh.Id,
            ReserveStock = true,
        };
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmA.Id, "RM A", requiredQuantity: 10m)
        {
            SourceWarehouseId = stores.Id,
            StockReservedQty = 10m,
        });
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmB.Id, "RM B", requiredQuantity: 15m)
        {
            SourceWarehouseId = stores.Id,
            StockReservedQty = 15m,
        });
        wo.Submit();
        wo.UpdateReservationStatus();
        wo.Status.ShouldBe(WorkOrderStatus.StockReserved);
        await woRepo.InsertAsync(wo, autoSave: true);

        var result = await mfgAppService.CreateMaterialTransferForManufactureAsync(wo.Id);
        result.ShouldNotBeNull();
        result.ItemCount.ShouldBe(2);
    }

    [Fact]
    public void CalculateMaterialTransferredForManufacturing_MapsAlternativeItemToOriginalRequiredItem()
    {
        var woId = Guid.NewGuid();
        var companyId = Guid.NewGuid();
        var fgId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var origRmId = Guid.NewGuid();
        var altRmId = Guid.NewGuid();
        var storesId = Guid.NewGuid();
        var wipId = Guid.NewGuid();

        var wo = new WorkOrder(woId, companyId, "WO-ALT-1", fgId, bomId, quantity: 10m);
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), woId, origRmId, "Original RM", requiredQuantity: 20m));

        var transfer = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.MaterialTransferForManufacture, DateTime.Today)
        {
            WorkOrderId = woId,
            FgCompletedQty = 0m,
        };
        transfer.AddItem(altRmId, 10m, storesId, wipId, 5m, originalItemId: origRmId, allowAlternativeItem: true);

        var coveredFg = WorkOrderManager.CalculateMaterialTransferredForManufacturing(wo, [transfer]);
        coveredFg.ShouldBe(5m);
    }
}
