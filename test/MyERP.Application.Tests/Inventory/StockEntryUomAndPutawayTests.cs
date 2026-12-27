using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Inventory;

/// <summary>
/// A Stock Entry row carries a quantity in its own UOM. Ledger, Bin and value must follow the stock
/// UOM (ERPNext transfer_qty), and stock may not land past the capacity of a Putaway Rule.
/// </summary>
public abstract class StockEntryUomAndPutawayTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task Receipt_In_Box_Posts_Stock_Units_And_Cancel_Takes_Them_Back()
    {
        var s = await SeedAsync("UB");
        var service = GetRequiredService<IStockEntryAppService>();

        var created = await service.CreateAsync(Receipt(s, new CreateStockEntryItemDto
        {
            ItemId = s.Item.Id, Quantity = 2m, Uom = "Box", TargetWarehouseId = s.Main, ValuationRate = 5m,
        }));

        created.Items[0].Uom.ShouldBe("Box");
        created.Items[0].StockUom.ShouldBe("Unit");
        created.Items[0].ConversionFactor.ShouldBe(12m);
        created.Items[0].StockQty.ShouldBe(24m);
        created.Items[0].BasicAmount.ShouldBe(120m);

        await service.SubmitAsync(created.Id);
        await service.PostAsync(created.Id);

        (await BinQtyAsync(s.Item.Id, s.Main)).ShouldBe(24m);
        var ledger = (await LedgerAsync(s.Item.Id)).Single();
        ledger.QuantityChange.ShouldBe(24m);
        ledger.BalanceValue.ShouldBe(120m);

        await service.CancelAsync(created.Id);
        (await BinQtyAsync(s.Item.Id, s.Main)).ShouldBe(0m);
    }

    [Fact]
    public async Task Uom_Without_Conversion_Is_Refused()
    {
        var s = await SeedAsync("UN");
        var service = GetRequiredService<IStockEntryAppService>();

        var refused = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(Receipt(s, new CreateStockEntryItemDto
        {
            ItemId = s.Item.Id, Quantity = 2m, Uom = "Barrel", TargetWarehouseId = s.Main, ValuationRate = 5m,
        })));
        refused.Code.ShouldBe(MyERPDomainErrorCodes.UomNotConfiguredForItem);
        refused.Data["item"].ShouldBe(s.Item.ItemName);
    }

    [Fact]
    public async Task Empty_Uom_Means_Stock_Uom()
    {
        var s = await SeedAsync("UE");
        var created = await GetRequiredService<IStockEntryAppService>().CreateAsync(Receipt(s, new CreateStockEntryItemDto
        {
            ItemId = s.Item.Id, Quantity = 3m, TargetWarehouseId = s.Main, ValuationRate = 5m,
        }));

        created.Items[0].Uom.ShouldBe("Unit");
        created.Items[0].StockQty.ShouldBe(3m);
    }

    [Fact]
    public async Task Submit_Past_Putaway_Capacity_Is_Refused_In_Stock_Uom()
    {
        var s = await SeedAsync("PC");
        await AddRuleAsync(s, s.Main, 20m, 1);
        var service = GetRequiredService<IStockEntryAppService>();

        // 2 boxes read as 2 would fit; as 24 units they do not.
        var tooMuch = await service.CreateAsync(Receipt(s, new CreateStockEntryItemDto
        {
            ItemId = s.Item.Id, Quantity = 2m, Uom = "Box", TargetWarehouseId = s.Main, ValuationRate = 5m,
        }));
        var refused = await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(tooMuch.Id));
        refused.Code.ShouldBe(MyERPDomainErrorCodes.PutawayCapacityExceeded);

        var fits = await service.CreateAsync(Receipt(s, new CreateStockEntryItemDto
        {
            ItemId = s.Item.Id, Quantity = 20m, TargetWarehouseId = s.Main, ValuationRate = 5m,
        }));
        await service.SubmitAsync(fits.Id);
    }

    [Fact]
    public async Task Putaway_Splits_Boxes_By_Free_Units_And_Keeps_The_Row_Index()
    {
        var s = await SeedAsync("PS");
        await AddRuleAsync(s, s.Main, 24m, 1);
        await AddRuleAsync(s, s.Overflow, 600m, 2);

        var allocations = await GetRequiredService<IStockEntryAppService>().SuggestPutawayAllocationsAsync(
            s.Company.Id, StockEntryType.MaterialReceipt, new List<PutawayItemInput>
            {
                new() { ItemId = s.Item.Id, Qty = 1m, Uom = "Box" },
                new() { ItemId = s.Item.Id, Qty = 3m, Uom = "Box" },
            });

        allocations.Select(a => (a.RowIndex, a.WarehouseId, a.Qty)).ShouldBe(new[]
        {
            (0, s.Main, 1m),
            (1, s.Main, 1m),
            (1, s.Overflow, 2m),
        });
    }

    [Fact]
    public async Task Putaway_Never_Suggests_The_Source_And_Only_Serves_Receipt_And_Transfer()
    {
        var s = await SeedAsync("PT");
        await AddRuleAsync(s, s.Main, 100m, 1);
        await AddRuleAsync(s, s.Overflow, 100m, 2);
        var service = GetRequiredService<IStockEntryAppService>();
        var rows = new List<PutawayItemInput> { new() { ItemId = s.Item.Id, Qty = 5m, SourceWarehouseId = s.Main } };

        var allocations = await service.SuggestPutawayAllocationsAsync(s.Company.Id, StockEntryType.MaterialTransfer, rows);
        allocations.Single().WarehouseId.ShouldBe(s.Overflow);

        var refused = await Should.ThrowAsync<BusinessException>(
            () => service.SuggestPutawayAllocationsAsync(s.Company.Id, StockEntryType.MaterialIssue, rows));
        refused.Code.ShouldBe(MyERPDomainErrorCodes.PutawayNotApplicableToPurpose);
    }

    [Fact]
    public async Task Update_Keeps_Uom_And_Warehouses_Of_Each_Row()
    {
        var s = await SeedAsync("UK");
        var service = GetRequiredService<IStockEntryAppService>();
        var input = Receipt(s,
            new CreateStockEntryItemDto { ItemId = s.Item.Id, Quantity = 1m, Uom = "Box", TargetWarehouseId = s.Main, ValuationRate = 5m },
            new CreateStockEntryItemDto { ItemId = s.Item.Id, Quantity = 4m, TargetWarehouseId = s.Overflow, ValuationRate = 5m });
        var created = await service.CreateAsync(input);

        input.Items[0].Quantity = 3m;
        var updated = await service.UpdateAsync(created.Id, input);

        updated.Items.Select(i => (i.Uom, i.StockQty, i.TargetWarehouseId)).ShouldBe(new[]
        {
            ((string?)"Box", 36m, (Guid?)s.Main),
            ("Unit", 4m, s.Overflow),
        }, ignoreOrder: true);
    }

    [Fact]
    public async Task Request_In_Box_Counts_Units_Moved_As_Boxes()
    {
        var s = await SeedAsync("MQ");
        var requests = GetRequiredService<IRepository<MaterialRequest, Guid>>();
        var service = GetRequiredService<IStockEntryAppService>();
        var request = new MaterialRequest(Guid.NewGuid(), s.Company.Id, "MR-SEU", MaterialRequestType.MaterialTransfer, DateTime.Today);
        request.AddItem(s.Item.Id, s.Item.ItemName, 2m, "Box", warehouseId: s.Overflow, conversionFactor: 12m);
        request.Submit();
        await requests.InsertAsync(request, autoSave: true);
        await GetRequiredService<IRepository<StockLedgerEntry, Guid>>().InsertAsync(new StockLedgerEntry(
            Guid.NewGuid(), s.Company.Id, s.Item.Id, s.Main, DateTime.Today.AddDays(-1),
            quantityChange: 50m, valuationRate: 5m, balanceQuantity: 50m, balanceValue: 250m)
        {
            StockQueue = "[[50,5]]",
        }, autoSave: true);

        var created = await service.CreateAsync(new CreateStockEntryDto
        {
            CompanyId = s.Company.Id,
            EntryType = StockEntryType.MaterialTransfer,
            PostingDate = DateTime.Today,
            Items =
            {
                new CreateStockEntryItemDto
                {
                    ItemId = s.Item.Id, Quantity = 12m, Uom = "Unit", SourceWarehouseId = s.Main,
                    TargetWarehouseId = s.Overflow, MaterialRequestItemId = request.Items[0].Id,
                },
            },
        });
        (await service.GetItemsFromMaterialRequestAsync(request.Id)).Items.Single().Quantity.ShouldBe(1m);

        await service.SubmitAsync(created.Id);
        (await requests.GetAsync(request.Id)).Items[0].OrderedQuantity.ShouldBe(1m);

        await service.PostAsync(created.Id);
        await service.CancelAsync(created.Id);
        (await requests.GetAsync(request.Id)).Items[0].OrderedQuantity.ShouldBe(0m);
    }

    [Fact]
    public async Task Receiving_From_Transit_Keeps_The_Uom_Sent()
    {
        var s = await SeedAsync("TR");
        var destination = await GetRequiredService<IRepository<Warehouse, Guid>>().InsertAsync(
            new Warehouse(Guid.NewGuid(), s.Company.Id, "SEU Destination"), autoSave: true);
        var sent = new StockEntry(Guid.NewGuid(), s.Company.Id, StockEntryType.SendToWarehouse, DateTime.Today);
        sent.AddItem(s.Item.Id, 2m, s.Main, s.Overflow, 5m, conversionFactor: 12m, stockUom: "Unit");
        sent.Items[0].Uom = "Box";
        sent.Submit();
        sent.Post();
        await GetRequiredService<IRepository<StockEntry, Guid>>().InsertAsync(sent, autoSave: true);

        var received = await WithUnitOfWorkAsync(() => GetRequiredService<TransitTransferService>()
            .CreateReceiveAtWarehouseAsync(sent.Id, destination.Id, DateTime.Today));

        received.Items.Single().Uom.ShouldBe("Box");
        received.Items.Single().Quantity.ShouldBe(2m);
        received.Items.Single().StockQty.ShouldBe(24m);
    }

    private sealed record Seed(Company Company, Item Item, Guid Main, Guid Overflow);

    private static CreateStockEntryDto Receipt(Seed s, params CreateStockEntryItemDto[] rows) => new()
    {
        CompanyId = s.Company.Id,
        EntryType = StockEntryType.MaterialReceipt,
        PostingDate = DateTime.Today,
        Items = rows.ToList(),
    };

    private async Task AddRuleAsync(Seed s, Guid warehouseId, decimal capacity, int priority) =>
        await GetRequiredService<IRepository<PutawayRule, Guid>>().InsertAsync(
            new PutawayRule(Guid.NewGuid(), s.Company.Id, warehouseId)
            {
                ItemId = s.Item.Id, StockCapacity = capacity, Priority = priority, Uom = "Unit",
            }, autoSave: true);

    private async Task<decimal> BinQtyAsync(Guid itemId, Guid warehouseId) =>
        (await GetRequiredService<IRepository<Bin, Guid>>()
            .GetListAsync(b => b.ItemId == itemId && b.WarehouseId == warehouseId)).Sum(b => b.ActualQty);

    private Task<List<StockLedgerEntry>> LedgerAsync(Guid itemId) =>
        GetRequiredService<IRepository<StockLedgerEntry, Guid>>().GetListAsync(e => e.ItemId == itemId);

    private async Task<Seed> SeedAsync(string suffix)
    {
        var companies = GetRequiredService<IRepository<Company, Guid>>();
        var warehouses = GetRequiredService<IRepository<Warehouse, Guid>>();
        var accounts = GetRequiredService<IRepository<Account, Guid>>();

        var company = await companies.InsertAsync(new Company(Guid.NewGuid(), $"SE UOM Co {suffix}"), autoSave: true);
        var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
            new Item(Guid.NewGuid(), company.Id, $"SEU-{suffix}", $"UOM Item {suffix}", ItemType.Goods), autoSave: true);
        var main = await warehouses.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"SEU Main {suffix}"), autoSave: true);
        var overflow = await warehouses.InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"SEU Overflow {suffix}"), autoSave: true);
        await GetRequiredService<IRepository<UomConversion, Guid>>().InsertAsync(
            new UomConversion(Guid.NewGuid(), "Box", "Unit", 12m, item.Id), autoSave: true);

        var stock = await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"81{suffix}", "Stock", AccountType.Asset), autoSave: true);
        var expense = await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"82{suffix}", "Expense", AccountType.Expense), autoSave: true);
        var adjustment = await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"83{suffix}", "Adjustment", AccountType.Equity), autoSave: true);
        var costCenter = await GetRequiredService<IRepository<CostCenter, Guid>>().InsertAsync(
            new CostCenter(Guid.NewGuid(), company.Id, $"SEU CC {suffix}"), autoSave: true);
        company.DefaultInventoryAccountId = stock.Id;
        company.DefaultExpenseAccountId = expense.Id;
        company.DefaultStockAdjustmentAccountId = adjustment.Id;
        company.DefaultCostCenterId = costCenter.Id;
        await companies.UpdateAsync(company, autoSave: true);

        await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{suffix}", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)), autoSave: true);
        await GetRequiredService<IRepository<DocumentSeries, Guid>>().InsertAsync(
            new DocumentSeries(Guid.NewGuid(), company.Id, $"SEU {suffix}", "StockEntry", $"SEU{suffix}-"), autoSave: true);

        return new Seed(company, item, main.Id, overflow.Id);
    }
}
