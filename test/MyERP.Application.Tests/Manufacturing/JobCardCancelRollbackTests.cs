using System;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Manufacturing;

public abstract class JobCardCancelRollbackTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task CancelAsync_CompletedJobCard_ReversesManufactureStockEntryGlAndWorkOrderProduction()
    {
        var (company, fgItem, rmItem, wo, jc, sourceWh, wipWh, fgWh) = await SeedAsync("CANCEL_ROLLBACK", forQty: 10m, requiredQty: 20m);
        var jobCardAppService = GetRequiredService<IJobCardAppService>();
        var stockEntryAppService = GetRequiredService<IStockEntryAppService>();
        var woRepo = GetRequiredService<IRepository<WorkOrder, Guid>>();
        var jcRepo = GetRequiredService<IRepository<JobCard, Guid>>();
        var seRepo = GetRequiredService<IRepository<StockEntry, Guid>>();
        var sleRepo = GetRequiredService<IRepository<StockLedgerEntry, Guid>>();
        var binRepo = GetRequiredService<IRepository<Bin, Guid>>();
        var jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();

        // Seed RM opening stock (50 units @ 10 = 500) via real MaterialReceipt
        var receipt = await stockEntryAppService.CreateAsync(new CreateStockEntryDto
        {
            CompanyId = company.Id,
            EntryType = StockEntryType.MaterialReceipt,
            PostingDate = DateTime.UtcNow.Date.AddDays(-1),
            Items =
            {
                new CreateStockEntryItemDto
                {
                    ItemId = rmItem.Id,
                    Quantity = 50m,
                    TargetWarehouseId = sourceWh,
                    ValuationRate = 10m,
                },
            },
        });
        await stockEntryAppService.SubmitAsync(receipt.Id);
        await stockEntryAppService.PostAsync(receipt.Id);

        // Start, log time for full qty, and complete Job Card -> triggers Manufacture StockEntry + GL + WO completion
        await jobCardAppService.StartAsync(jc.Id);
        await jobCardAppService.AddTimeLogAsync(jc.Id, new AddTimeLogDto
        {
            FromTime = DateTime.UtcNow.AddHours(-2),
            ToTime = DateTime.UtcNow.AddHours(-1),
            CompletedQty = 10m,
        });
        await jobCardAppService.CompleteAsync(jc.Id);

        var woAfterComplete = await woRepo.GetAsync(wo.Id);
        woAfterComplete.ProducedQuantity.ShouldBe(10m);
        woAfterComplete.Status.ShouldBe(WorkOrderStatus.Completed);

        var manufactureSe = (await seRepo.GetListAsync(s => s.JobCardId == jc.Id && s.EntryType == StockEntryType.Manufacture)).Single();
        manufactureSe.Status.ShouldBe(DocumentStatus.Posted);

        var fgBinAfterComplete = (await binRepo.GetListAsync(b => b.ItemId == fgItem.Id && b.WarehouseId == fgWh)).Single();
        fgBinAfterComplete.ActualQty.ShouldBe(10m);

        var rmBinAfterComplete = (await binRepo.GetListAsync(b => b.ItemId == rmItem.Id && b.WarehouseId == sourceWh)).Single();
        rmBinAfterComplete.ActualQty.ShouldBe(30m);

        var postedJeCountBefore = (await jeRepo.GetListAsync(j => j.ReferenceType == "StockEntry" && j.ReferenceId == manufactureSe.Id)).Count;
        postedJeCountBefore.ShouldBeGreaterThan(0);

        // Cancel Job Card -> must cancel linked Manufacture StockEntry, reverse SLE/Bin/GL, and roll back WO production
        await jobCardAppService.CancelAsync(jc.Id);

        var jcAfterCancel = await jcRepo.GetAsync(jc.Id);
        jcAfterCancel.Status.ShouldBe(JobCardStatus.Cancelled);

        var seAfterCancel = await seRepo.GetAsync(manufactureSe.Id);
        seAfterCancel.Status.ShouldBe(DocumentStatus.Cancelled);

        var slesAfterCancel = await sleRepo.GetListAsync(e => e.VoucherType == "StockEntry" && e.VoucherId == manufactureSe.Id);
        slesAfterCancel.ShouldNotBeEmpty();
        slesAfterCancel.All(e => e.IsCancelled).ShouldBeTrue();

        var fgBinAfterCancel = (await binRepo.GetListAsync(b => b.ItemId == fgItem.Id && b.WarehouseId == fgWh)).Single();
        fgBinAfterCancel.ActualQty.ShouldBe(0m);

        var rmBinAfterCancel = (await binRepo.GetListAsync(b => b.ItemId == rmItem.Id && b.WarehouseId == sourceWh)).Single();
        rmBinAfterCancel.ActualQty.ShouldBe(50m);

        var jesAfterCancel = await jeRepo.GetListAsync(j => j.ReferenceType == "StockEntry" && j.ReferenceId == manufactureSe.Id);
        jesAfterCancel.Any(j => j.VoucherType == JournalEntryVoucherType.Reversal && j.ReversalOfId.HasValue).ShouldBeTrue();

        var woAfterCancel = await woRepo.GetAsync(wo.Id);
        woAfterCancel.ProducedQuantity.ShouldBe(0m);
        woAfterCancel.Status.ShouldBe(WorkOrderStatus.InProcess);
    }

    [Fact]
    public async Task CreateStockEntryForSemiFgItemAsync_PostsStockEntryAndCancelReversesIt()
    {
        var (company, fgItem, rmItem, wo, jc, sourceWh, wipWh, fgWh) = await SeedAsync("SEMI_FG", forQty: 5m, requiredQty: 10m);
        var jobCardAppService = GetRequiredService<IJobCardAppService>();
        var itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        var jcRepo = GetRequiredService<IRepository<JobCard, Guid>>();
        var seRepo = GetRequiredService<IRepository<StockEntry, Guid>>();
        var binRepo = GetRequiredService<IRepository<Bin, Guid>>();

        var semiFgItem = await itemRepo.InsertAsync(
            new Item(Guid.NewGuid(), company.Id, "SFG-SEMI", "Semi Finished Good", ItemType.Goods), autoSave: true);

        jc.FinishedGoodItemId = semiFgItem.Id;
        jc.Start();
        jc.AddTimeLog(DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddHours(-1), 5m);
        jc.Complete();
        await jcRepo.UpdateAsync(jc, autoSave: true);

        var semiFgSeDto = await jobCardAppService.CreateStockEntryForSemiFgItemAsync(jc.Id);
        semiFgSeDto.Status.ShouldBe(nameof(DocumentStatus.Posted));

        var persistedSe = await seRepo.GetAsync(semiFgSeDto.Id);
        persistedSe.Status.ShouldBe(DocumentStatus.Posted);

        var semiBinBefore = (await binRepo.GetListAsync(b => b.ItemId == semiFgItem.Id && b.WarehouseId == wipWh)).Single();
        semiBinBefore.ActualQty.ShouldBe(5m);

        await jobCardAppService.CancelAsync(jc.Id);

        var cancelledSe = await seRepo.GetAsync(semiFgSeDto.Id);
        cancelledSe.Status.ShouldBe(DocumentStatus.Cancelled);

        var semiBinAfter = (await binRepo.GetListAsync(b => b.ItemId == semiFgItem.Id && b.WarehouseId == wipWh)).Single();
        semiBinAfter.ActualQty.ShouldBe(0m);
    }

    private async Task<(Company Company, Item FgItem, Item RmItem, WorkOrder Wo, JobCard Jc, Guid SourceWh, Guid WipWh, Guid FgWh)> SeedAsync(
        string suffix, decimal forQty, decimal requiredQty)
    {
        var companyRepository = GetRequiredService<IRepository<Company, Guid>>();
        var itemRepository = GetRequiredService<IRepository<Item, Guid>>();
        var warehouseRepository = GetRequiredService<IRepository<Warehouse, Guid>>();
        var accountRepository = GetRequiredService<IRepository<Account, Guid>>();
        var costCenterRepository = GetRequiredService<IRepository<CostCenter, Guid>>();
        var fiscalYearRepository = GetRequiredService<IRepository<FiscalYear, Guid>>();
        var seriesRepository = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var bomRepository = GetRequiredService<IRepository<BillOfMaterials, Guid>>();
        var woRepository = GetRequiredService<IRepository<WorkOrder, Guid>>();
        var jcRepository = GetRequiredService<IRepository<JobCard, Guid>>();

        var company = await companyRepository.InsertAsync(new Company(Guid.NewGuid(), $"JC Rollback Co {suffix}"), autoSave: true);
        var fgItem = await itemRepository.InsertAsync(
            new Item(Guid.NewGuid(), company.Id, $"FG-{suffix}", $"Finished Good {suffix}", ItemType.Goods), autoSave: true);
        var rmItem = await itemRepository.InsertAsync(
            new Item(Guid.NewGuid(), company.Id, $"RM-{suffix}", $"Raw Material {suffix}", ItemType.Goods), autoSave: true);

        var sourceWarehouse = await warehouseRepository.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"Source WH {suffix}"), autoSave: true);
        var wipWarehouse = await warehouseRepository.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"WIP WH {suffix}"), autoSave: true);
        var fgWarehouse = await warehouseRepository.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"FG WH {suffix}"), autoSave: true);

        var stockAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, $"11{suffix}", "Stock In Hand", AccountType.Asset), autoSave: true);
        var expenseAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, $"51{suffix}", "Cost of Goods Sold", AccountType.Expense), autoSave: true);
        var adjustmentAccount = await accountRepository.InsertAsync(
            new Account(Guid.NewGuid(), company.Id, $"12{suffix}", "Stock Adjustment", AccountType.Equity), autoSave: true);
        var costCenter = await costCenterRepository.InsertAsync(
            new CostCenter(Guid.NewGuid(), company.Id, $"CC {suffix}"), autoSave: true);

        company.DefaultInventoryAccountId = stockAccount.Id;
        company.DefaultExpenseAccountId = expenseAccount.Id;
        company.DefaultStockAdjustmentAccountId = adjustmentAccount.Id;
        company.DefaultCostCenterId = costCenter.Id;
        await companyRepository.UpdateAsync(company, autoSave: true);

        await fiscalYearRepository.InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{suffix}", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)),
            autoSave: true);

        await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"SE Series {suffix}", "StockEntry", $"SE{suffix}-"), autoSave: true);
        await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"SE Short {suffix}", "SE", $"SE{suffix}-"), autoSave: true);
        await seriesRepository.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"JE Series {suffix}", "JE", $"JE{suffix}-"), autoSave: true);

        var bom = await bomRepository.InsertAsync(
            new BillOfMaterials(Guid.NewGuid(), company.Id, $"BOM-{suffix}", fgItem.Id) { Quantity = 1, IsActive = true }, autoSave: true);

        var wo = new WorkOrder(Guid.NewGuid(), company.Id, $"WO-{suffix}", fgItem.Id, bom.Id, quantity: forQty)
        {
            SourceWarehouseId = sourceWarehouse.Id,
            WipWarehouseId = wipWarehouse.Id,
            FgWarehouseId = fgWarehouse.Id,
            SkipTransfer = true,
        };
        wo.RequiredItems.Add(new WorkOrderItem(Guid.NewGuid(), wo.Id, rmItem.Id, rmItem.ItemName, requiredQty)
        {
            SourceWarehouseId = sourceWarehouse.Id,
        });
        wo.Submit();
        wo.Start();
        await woRepository.InsertAsync(wo, autoSave: true);

        var jc = new JobCard(Guid.NewGuid(), company.Id, wo.Id, Guid.NewGuid(), forQuantity: forQty, sequenceId: 1)
        {
            WipWarehouseId = wipWarehouse.Id,
        };
        await jcRepository.InsertAsync(jc, autoSave: true);

        return (company, fgItem, rmItem, wo, jc, sourceWarehouse.Id, wipWarehouse.Id, fgWarehouse.Id);
    }
}
