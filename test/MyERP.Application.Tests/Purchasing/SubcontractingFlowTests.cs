using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Purchasing;

/// <summary>
/// Outward subcontracting from order to return: raw materials go to the supplier warehouse, the
/// receipt costs the finished good from what it consumed there plus the service charge, and the
/// ledger, Bin, order and GL agree after every step.
/// </summary>
public abstract class SubcontractingFlowTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime Today = DateTime.UtcNow.Date;

    private sealed record Setup(
        Guid CompanyId, Guid SupplierId, Guid FinishedItemId, Guid MaterialId, Guid BomId,
        Guid Stores, Guid Finished, Guid Rejected, Guid AtSupplier,
        Guid StoresAccount, Guid SupplierStockAccount, Guid ExpenseAccount);

    private ISubcontractingAppService Service => GetRequiredService<ISubcontractingAppService>();

    /// <summary>One finished good needs 2 raw materials; 100 of them lie in Stores at 10 each.</summary>
    private async Task<Setup> SeedAsync()
    {
        Setup setup = null!;
        await WithUnitOfWorkAsync(async () =>
        {
            var accounts = GetRequiredService<IRepository<Account, Guid>>();
            var warehouses = GetRequiredService<IRepository<Warehouse, Guid>>();
            var items = GetRequiredService<IRepository<Item, Guid>>();
            var series = GetRequiredService<IRepository<DocumentSeries, Guid>>();

            var company = await GetRequiredService<IRepository<Company, Guid>>().InsertAsync(
                new Company(Guid.NewGuid(), "Subcontracting Flow Co") { CurrencyCode = "MYR" }, autoSave: true);
            await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(
                new FiscalYear(Guid.NewGuid(), company.Id, "FY", new DateTime(2020, 1, 1), new DateTime(2035, 12, 31)), autoSave: true);
            foreach (var prefix in new[] { "SCO", "SCR", "SCR-RET", "SE" })
            {
                await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, prefix, prefix, $"{prefix}-FLOW-"), autoSave: true);
            }

            var stock = await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1400", "Stock In Hand", AccountType.Asset), autoSave: true);
            var supplierStock = await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, "1410", "Stock At Supplier", AccountType.Asset), autoSave: true);
            var expense = await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, "5100", "Subcontracting Expense", AccountType.Expense), autoSave: true);
            company.DefaultInventoryAccountId = stock.Id;
            company.DefaultExpenseAccountId = expense.Id;
            company.DefaultCostCenterId = (await GetRequiredService<IRepository<CostCenter, Guid>>().InsertAsync(
                new CostCenter(Guid.NewGuid(), company.Id, "Main"), autoSave: true)).Id;
            await GetRequiredService<IRepository<Company, Guid>>().UpdateAsync(company, autoSave: true);

            var stores = await warehouses.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Stores"), autoSave: true);
            var finished = await warehouses.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Finished"), autoSave: true);
            var rejected = await warehouses.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, "Rejected"), autoSave: true);
            var atSupplier = await warehouses.InsertAsync(
                new Warehouse(Guid.NewGuid(), company.Id, "At Supplier") { DefaultAccountId = supplierStock.Id }, autoSave: true);

            var supplier = await GetRequiredService<IRepository<Supplier, Guid>>().InsertAsync(
                new Supplier(Guid.NewGuid(), company.Id, "Subcontractor"), autoSave: true);
            var finishedItem = await items.InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "FLOW-FG", "Flow FG", ItemType.Goods) { MaintainStock = true }, autoSave: true);
            var material = await items.InsertAsync(
                new Item(Guid.NewGuid(), company.Id, "FLOW-RM", "Flow RM", ItemType.Goods) { MaintainStock = true }, autoSave: true);

            var bom = new BillOfMaterials(Guid.NewGuid(), company.Id, "BOM-FLOW", finishedItem.Id) { Quantity = 1m, IsActive = true, IsDefault = true };
            bom.Items.Add(new BomItem(Guid.NewGuid(), bom.Id, material.Id, material.ItemName, 2m, 10m));
            await GetRequiredService<IRepository<BillOfMaterials, Guid>>().InsertAsync(bom, autoSave: true);

            await GetRequiredService<StockValuationService>().CreateLedgerEntryAsync(
                company.Id, material.Id, stores.Id, Today.AddDays(-1), 100m, 10m, "StockEntry", Guid.NewGuid());
            await GetRequiredService<BinService>().ApplyStockMovementAsync(material.Id, stores.Id, 100m, 1000m, null);

            setup = new Setup(company.Id, supplier.Id, finishedItem.Id, material.Id, bom.Id,
                stores.Id, finished.Id, rejected.Id, atSupplier.Id, stock.Id, supplierStock.Id, expense.Id);
        });
        return setup;
    }

    private Task<SubcontractingOrderDto> CreateOrderAsync(Setup s, Guid? supplierWarehouse) =>
        Service.CreateOrderAsync(new CreateSubcontractingOrderDto
        {
            CompanyId = s.CompanyId,
            SupplierId = s.SupplierId,
            OrderDate = Today,
            SupplierWarehouseId = supplierWarehouse,
            ReserveWarehouseId = s.Stores,
            Items = new List<CreateScoItemDto>
            {
                new() { ItemId = s.FinishedItemId, ItemName = "Flow FG", Qty = 10m, Rate = 5m, BomId = s.BomId, WarehouseId = s.Finished }
            }
        });

    private Task<SubcontractingReceiptDto> CreateReceiptAsync(Setup s, Guid orderId, decimal accepted, decimal rejected) =>
        Service.CreateReceiptAsync(new CreateSubcontractingReceiptDto
        {
            CompanyId = s.CompanyId,
            SupplierId = s.SupplierId,
            SubcontractingOrderId = orderId,
            PostingDate = Today,
            WarehouseId = s.Finished,
            Items = new List<CreateScrItemDto>
            {
                new()
                {
                    ItemId = s.FinishedItemId, ItemName = "Flow FG", Qty = accepted, RejectedQty = rejected, Rate = 5m,
                    WarehouseId = s.Finished, RejectedWarehouseId = rejected > 0m ? s.Rejected : null,
                }
            }
        });

    private async Task<SubcontractingOrderDto> SubmitOrderAndSendMaterialsAsync(Setup s)
    {
        var order = await CreateOrderAsync(s, s.AtSupplier);
        await Service.SubmitOrderAsync(order.Id);
        var transfer = await Service.CreateRmTransferStockEntryAsync(order.Id);
        var stockEntries = GetRequiredService<IStockEntryAppService>();
        await stockEntries.SubmitAsync(transfer.StockEntryId);
        await stockEntries.PostAsync(transfer.StockEntryId);
        return order;
    }

    private async Task AssertBinAsync(Guid itemId, Guid warehouseId, decimal qty, decimal value)
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var bin = await GetRequiredService<IRepository<Bin, Guid>>()
                .FindAsync(b => b.ItemId == itemId && b.WarehouseId == warehouseId);
            (bin?.ActualQty ?? 0m).ShouldBe(qty);
            (bin?.StockValue ?? 0m).ShouldBe(value);
        });
    }

    private async Task<decimal> GetReservedQtyAsync(Setup s)
    {
        var reserved = 0m;
        await WithUnitOfWorkAsync(async () =>
        {
            var bin = await GetRequiredService<IRepository<Bin, Guid>>()
                .FindAsync(b => b.ItemId == s.MaterialId && b.WarehouseId == s.Stores);
            reserved = bin?.ReservedQtyForSubContract ?? 0m;
        });
        return reserved;
    }

    /// <summary>Net debit per account over every journal of the receipt.</summary>
    private async Task<Dictionary<Guid, decimal>> GetNetDebitsAsync(Guid receiptId)
    {
        var result = new Dictionary<Guid, decimal>();
        await WithUnitOfWorkAsync(async () =>
        {
            result = (await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines))
                .Where(j => j.ReferenceType == "SubcontractingReceipt" && j.ReferenceId == receiptId)
                .ToList()
                .SelectMany(j => j.Lines)
                .GroupBy(l => l.AccountId)
                .ToDictionary(g => g.Key, g => g.Sum(l => l.IsDebit ? l.Amount : -l.Amount));
        });
        return result;
    }

    [Fact]
    public async Task Receipt_CostsFinishedGoodFromConsumedMaterialAndService_AndCancelRestoresEverything()
    {
        var s = await SeedAsync();
        var order = await CreateOrderAsync(s, s.AtSupplier);
        order.MaterialTransferStatus.ShouldBe("Open");

        var submitted = await Service.SubmitOrderAsync(order.Id);
        submitted.SuppliedItems.Single().RequiredQty.ShouldBe(20m);
        (await GetReservedQtyAsync(s)).ShouldBe(20m);

        var transfer = await Service.CreateRmTransferStockEntryAsync(order.Id);
        var stockEntries = GetRequiredService<IStockEntryAppService>();
        await stockEntries.SubmitAsync(transfer.StockEntryId);
        await stockEntries.PostAsync(transfer.StockEntryId);

        (await GetReservedQtyAsync(s)).ShouldBe(0m);
        await AssertBinAsync(s.MaterialId, s.Stores, 80m, 800m);
        await AssertBinAsync(s.MaterialId, s.AtSupplier, 20m, 200m);
        var sent = await Service.GetOrderAsync(order.Id);
        sent.MaterialTransferStatus.ShouldBe("Material Transferred");
        sent.SupplierName.ShouldBe("Subcontractor");
        sent.SuppliedItems.Single().TransferredQty.ShouldBe(20m);

        // 10 units made from 20 materials at 10, plus service 5 each = 250, borne by the 8 accepted
        var receipt = await CreateReceiptAsync(s, order.Id, accepted: 8m, rejected: 2m);
        var posted = await Service.SubmitReceiptAsync(receipt.Id);
        var row = posted.Items.Single();
        row.Rate.ShouldBe(31.25m);
        row.RmCostPerQty.ShouldBe(20m);
        row.ServiceCostPerQty.ShouldBe(5m);
        posted.NetTotal.ShouldBe(250m);

        await AssertBinAsync(s.MaterialId, s.AtSupplier, 0m, 0m);
        await AssertBinAsync(s.FinishedItemId, s.Finished, 8m, 250m);
        await AssertBinAsync(s.FinishedItemId, s.Rejected, 2m, 0m);

        var debits = await GetNetDebitsAsync(receipt.Id);
        debits[s.StoresAccount].ShouldBe(250m);
        debits[s.SupplierStockAccount].ShouldBe(-200m);
        debits[s.ExpenseAccount].ShouldBe(-50m);

        await Service.CancelReceiptAsync(receipt.Id);

        await AssertBinAsync(s.MaterialId, s.AtSupplier, 20m, 200m);
        await AssertBinAsync(s.FinishedItemId, s.Finished, 0m, 0m);
        await AssertBinAsync(s.FinishedItemId, s.Rejected, 0m, 0m);
        (await GetNetDebitsAsync(receipt.Id)).Values.ShouldAllBe(v => v == 0m);
        var restored = await Service.GetOrderAsync(order.Id);
        restored.SuppliedItems.Single().ConsumedQty.ShouldBe(0m);
        restored.Items.Single().ReceivedQty.ShouldBe(0m);
    }

    [Fact]
    public async Task Return_GivesMaterialBackAtConsumedRate_AndMirrorsTheGl()
    {
        var s = await SeedAsync();
        var order = await SubmitOrderAndSendMaterialsAsync(s);
        var receipt = await CreateReceiptAsync(s, order.Id, accepted: 8m, rejected: 2m);
        await Service.SubmitReceiptAsync(receipt.Id);

        var returned = await Service.CreateReceiptReturnAsync(new CreateSubcontractingReceiptReturnDto
        {
            ReturnAgainstReceiptId = receipt.Id,
            PostingDate = Today,
            Items = new List<CreateScrReturnItemDto>
            {
                new() { ItemId = s.FinishedItemId, ItemName = "Flow FG", Qty = 4m, WarehouseId = s.Finished }
            }
        });
        await Service.SubmitReceiptAsync(returned.Id);

        // Half the accepted units go back: half the 20 materials, half the 250 value, half the 50 service
        await AssertBinAsync(s.MaterialId, s.AtSupplier, 10m, 100m);
        await AssertBinAsync(s.FinishedItemId, s.Finished, 4m, 125m);
        var debits = await GetNetDebitsAsync(returned.Id);
        debits[s.StoresAccount].ShouldBe(-125m);
        debits[s.SupplierStockAccount].ShouldBe(100m);
        debits[s.ExpenseAccount].ShouldBe(25m);
        (await Service.GetOrderAsync(order.Id)).SuppliedItems.Single().ConsumedQty.ShouldBe(10m);

        // The receipt a return points at cannot go first
        (await Should.ThrowAsync<BusinessException>(() => Service.CancelReceiptAsync(receipt.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents);

        await Service.CancelReceiptAsync(returned.Id);
        await AssertBinAsync(s.MaterialId, s.AtSupplier, 0m, 0m);
        await AssertBinAsync(s.FinishedItemId, s.Finished, 8m, 250m);
    }

    [Fact]
    public async Task PartialReceipts_EachConsumeTheirShare()
    {
        var s = await SeedAsync();
        var order = await SubmitOrderAndSendMaterialsAsync(s);

        foreach (var qty in new[] { 3m, 7m })
        {
            var receipt = await CreateReceiptAsync(s, order.Id, accepted: qty, rejected: 0m);
            (await Service.SubmitReceiptAsync(receipt.Id)).Items.Single().Rate.ShouldBe(25m);
        }

        await AssertBinAsync(s.MaterialId, s.AtSupplier, 0m, 0m);
        await AssertBinAsync(s.FinishedItemId, s.Finished, 10m, 250m);
        (await Service.GetOrderAsync(order.Id)).SuppliedItems.Single().ConsumedQty.ShouldBe(20m);
    }

    [Fact]
    public async Task CancellingDraftReceipt_LeavesOrderAndStockAlone()
    {
        var s = await SeedAsync();
        var order = await SubmitOrderAndSendMaterialsAsync(s);
        var posted = await CreateReceiptAsync(s, order.Id, accepted: 4m, rejected: 0m);
        await Service.SubmitReceiptAsync(posted.Id);
        var draft = await CreateReceiptAsync(s, order.Id, accepted: 2m, rejected: 0m);

        await Service.CancelReceiptAsync(draft.Id);

        var after = await Service.GetOrderAsync(order.Id);
        after.Items.Single().ReceivedQty.ShouldBe(4m);
        after.SuppliedItems.Single().ConsumedQty.ShouldBe(8m);
        await AssertBinAsync(s.FinishedItemId, s.Finished, 4m, 100m);
        await AssertBinAsync(s.MaterialId, s.AtSupplier, 12m, 120m);
    }

    [Fact]
    public async Task Order_NeedsSupplierWarehouseForRawMaterials_WhichADraftCanStillGet()
    {
        var s = await SeedAsync();
        var order = await CreateOrderAsync(s, supplierWarehouse: null);

        (await Should.ThrowAsync<BusinessException>(() => Service.SubmitOrderAsync(order.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.MissingWarehouse);
        (await GetReservedQtyAsync(s)).ShouldBe(0m);

        var updated = await Service.UpdateOrderWarehousesAsync(order.Id, new UpdateSubcontractingOrderWarehousesDto
        {
            SupplierWarehouseId = s.AtSupplier,
            ReserveWarehouseId = s.Stores,
        });
        updated.SupplierWarehouseId.ShouldBe(s.AtSupplier);
        await Service.SubmitOrderAsync(order.Id);
        (await GetReservedQtyAsync(s)).ShouldBe(20m);

        await Should.ThrowAsync<BusinessException>(() => Service.UpdateOrderWarehousesAsync(
            order.Id, new UpdateSubcontractingOrderWarehousesDto { SupplierWarehouseId = s.Rejected }));

        // Closing and reopening moves the reservation once each way
        await Service.CloseOrderAsync(order.Id);
        (await GetReservedQtyAsync(s)).ShouldBe(0m);
        await Service.ReopenOrderAsync(order.Id);
        (await GetReservedQtyAsync(s)).ShouldBe(20m);
        await Service.CancelOrderAsync(order.Id);
        (await GetReservedQtyAsync(s)).ShouldBe(0m);
    }

    [Fact]
    public async Task CancelOrderAsync_WithPostedRmTransferStockEntry_ThrowsUntilTransferCancelled()
    {
        var s = await SeedAsync();
        var order = await CreateOrderAsync(s, s.AtSupplier);
        await Service.SubmitOrderAsync(order.Id);
        var transfer = await Service.CreateRmTransferStockEntryAsync(order.Id);
        var stockEntries = GetRequiredService<IStockEntryAppService>();
        await stockEntries.SubmitAsync(transfer.StockEntryId);
        await stockEntries.PostAsync(transfer.StockEntryId);

        var ex = await Should.ThrowAsync<BusinessException>(() => Service.CancelOrderAsync(order.Id));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.CannotCancelWithSubmittedDependents);
        ex.Data["dependent"]!.ToString()!.ShouldBe("StockEntry");

        await stockEntries.CancelAsync(transfer.StockEntryId);
        await Service.CancelOrderAsync(order.Id);
        (await GetReservedQtyAsync(s)).ShouldBe(0m);
    }

    [Fact]
    public async Task SubmitAndCancelReceiptAsync_BlocksWhenStockOrAccountsPeriodIsFrozen()
    {
        var s = await SeedAsync();
        var order = await SubmitOrderAndSendMaterialsAsync(s);
        var receipt = await CreateReceiptAsync(s, order.Id, accepted: 5m, rejected: 0m);
        var companyRepo = GetRequiredService<IRepository<Company, Guid>>();

        // Freeze stock up to Today -> SubmitReceiptAsync blocked
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.GetAsync(s.CompanyId);
            company.StockFrozenUpto = Today;
            await companyRepo.UpdateAsync(company, autoSave: true);
        });

        var submitFrozenEx = await Should.ThrowAsync<BusinessException>(() => Service.SubmitReceiptAsync(receipt.Id));
        submitFrozenEx.Code.ShouldBe(MyERPDomainErrorCodes.StockFrozenPeriod);

        // Unfreeze stock, submit receipt
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.GetAsync(s.CompanyId);
            company.StockFrozenUpto = null;
            await companyRepo.UpdateAsync(company, autoSave: true);
        });
        await Service.SubmitReceiptAsync(receipt.Id);

        // Freeze stock up to Today -> CancelReceiptAsync blocked
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.GetAsync(s.CompanyId);
            company.StockFrozenUpto = Today;
            await companyRepo.UpdateAsync(company, autoSave: true);
        });
        var cancelStockFrozenEx = await Should.ThrowAsync<BusinessException>(() => Service.CancelReceiptAsync(receipt.Id));
        cancelStockFrozenEx.Code.ShouldBe(MyERPDomainErrorCodes.StockFrozenPeriod);

        // Unfreeze stock, close accounting period for SubcontractingReceipt -> CancelReceiptAsync blocked
        await WithUnitOfWorkAsync(async () =>
        {
            var company = await companyRepo.GetAsync(s.CompanyId);
            company.StockFrozenUpto = null;
            await companyRepo.UpdateAsync(company, autoSave: true);

            var period = new AccountingPeriod(Guid.NewGuid(), s.CompanyId, "Closed Period", Today.AddDays(-5), Today.AddDays(5));
            period.CloseDocumentType("SubcontractingReceipt");
            await GetRequiredService<IRepository<AccountingPeriod, Guid>>().InsertAsync(period, autoSave: true);
        });
        await Should.ThrowAsync<BusinessException>(() => Service.CancelReceiptAsync(receipt.Id));
    }
}
