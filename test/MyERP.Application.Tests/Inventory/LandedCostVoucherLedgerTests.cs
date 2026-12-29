using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Inventory;

/// <summary>
/// Walks a Landed Cost Voucher through its life on the real database layer and checks that the stock
/// ledger, the bin and the stock account say the same thing after every step.
/// </summary>
public abstract class LandedCostVoucherLedgerTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime ReceiptDate = DateTime.Today.AddDays(-20);

    private sealed record Fixture(
        Company Company, Supplier Supplier, Customer Customer, Item Item, Warehouse Warehouse,
        Account Stock, Account Cogs, Account Srbnb, Account Freight);

    private async Task<Fixture> SeedAsync(ValuationMethod method = ValuationMethod.WeightedAverage)
    {
        var code = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        return await WithUnitOfWorkAsync(async () =>
        {
            var companies = GetRequiredService<IRepository<Company, Guid>>();
            var accounts = GetRequiredService<IRepository<Account, Guid>>();
            var rules = GetRequiredService<IRepository<AccountingRule, Guid>>();
            var series = GetRequiredService<IRepository<DocumentSeries, Guid>>();

            var company = await companies.InsertAsync(new Company(Guid.NewGuid(), $"LCV Co {code}"), autoSave: true);
            Task<Account> AddAccount(string number, string name, AccountType type) =>
                accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"{number}{code}", name, type), autoSave: true);

            var stock = await AddAccount("14", "Stock In Hand", AccountType.Asset);
            var cogs = await AddAccount("51", "Cost of Goods Sold", AccountType.Expense);
            var srbnb = await AddAccount("21", "Stock Received Not Billed", AccountType.Liability);
            var freight = await AddAccount("53", "Freight", AccountType.Expense);
            var adjustment = await AddAccount("54", "Stock Adjustment", AccountType.Expense);
            var costCenter = await GetRequiredService<IRepository<CostCenter, Guid>>()
                .InsertAsync(new CostCenter(Guid.NewGuid(), company.Id, $"Main {code}"), autoSave: true);

            company.DefaultInventoryAccountId = stock.Id;
            company.DefaultExpenseAccountId = cogs.Id;
            company.DefaultStockAdjustmentAccountId = adjustment.Id;
            company.DefaultCostCenterId = costCenter.Id;
            await companies.UpdateAsync(company, autoSave: true);

            await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(
                new FiscalYear(Guid.NewGuid(), company.Id, $"FY {code}", new DateTime(2020, 1, 1), new DateTime(2035, 12, 31)),
                autoSave: true);

            await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, $"PR DR {code}",
                "PurchaseReceipt", true, AccountSource.WarehouseStock, AmountSource.PurchaseExpenseTotal) { SortOrder = 1 }, autoSave: true);
            await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, $"PR CR {code}",
                "PurchaseReceipt", false, AccountSource.FixedAccount, AmountSource.PurchaseExpenseTotal) { SortOrder = 2, FixedAccountId = srbnb.Id }, autoSave: true);
            await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, $"DN DR {code}",
                "DeliveryNote", true, AccountSource.ItemExpense, AmountSource.StockCostTotal) { SortOrder = 1 }, autoSave: true);
            await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, $"DN CR {code}",
                "DeliveryNote", false, AccountSource.FixedAccount, AmountSource.StockCostTotal) { SortOrder = 2, FixedAccountId = stock.Id }, autoSave: true);

            foreach (var type in new[] { "JE", "LCV", "DeliveryNote", "PurchaseReceipt", "StockEntry" })
                await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), company.Id, $"{type} {code}", type, $"{type[..2]}{code}-"), autoSave: true);

            var supplier = await GetRequiredService<IRepository<Supplier, Guid>>()
                .InsertAsync(new Supplier(Guid.NewGuid(), company.Id, $"Supplier {code}"), autoSave: true);
            var customer = await GetRequiredService<IRepository<Customer, Guid>>()
                .InsertAsync(new Customer(Guid.NewGuid(), company.Id, $"Customer {code}"), autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), company.Id, $"LCV-{code}", $"Widget {code}", ItemType.Goods)
                { MaintainStock = true, ValuationMethod = method }, autoSave: true);
            var warehouse = await GetRequiredService<IRepository<Warehouse, Guid>>()
                .InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"Stores {code}"), autoSave: true);

            return new Fixture(company, supplier, customer, item, warehouse, stock, cogs, srbnb, freight);
        });
    }

    private async Task<PurchaseReceipt> ReceiveAsync(Fixture f, DateTime date, params (decimal Qty, decimal Rate, Guid? WarehouseId)[] rows)
    {
        var receipt = new PurchaseReceipt(Guid.NewGuid(), f.Company.Id, f.Supplier.Id, f.Warehouse.Id,
            $"PR-{Guid.NewGuid():N}"[..16], date);
        foreach (var row in rows)
        {
            receipt.AddItem(f.Item.Id, "Widget", row.Qty, row.Rate, 0m);
            receipt.Items[^1].WarehouseId = row.WarehouseId;
        }

        await WithUnitOfWorkAsync(() =>
            GetRequiredService<IRepository<PurchaseReceipt, Guid>>().InsertAsync(receipt, autoSave: true));
        await WithUnitOfWorkAsync(() => GetRequiredService<IPurchaseReceiptAppService>().SubmitAsync(receipt.Id));
        return receipt;
    }

    private async Task<Guid> DeliverAsync(Fixture f, DateTime date, decimal qty)
    {
        var note = new DeliveryNote(Guid.NewGuid(), f.Company.Id, f.Customer.Id, f.Warehouse.Id,
            $"DN-{Guid.NewGuid():N}"[..16], date);
        note.AddItem(f.Item.Id, "Widget", qty, 100m, 0m);
        await WithUnitOfWorkAsync(() =>
            GetRequiredService<IRepository<DeliveryNote, Guid>>().InsertAsync(note, autoSave: true));
        await WithUnitOfWorkAsync(() => GetRequiredService<IDeliveryNoteAppService>().SubmitAsync(note.Id));
        return note.Id;
    }

    private async Task<Guid> SubmitVoucherAsync(CreateLandedCostVoucherDto input)
    {
        var voucher = await WithUnitOfWorkAsync(() => GetRequiredService<ILandedCostVoucherAppService>().CreateAsync(input));
        await WithUnitOfWorkAsync(() => GetRequiredService<ILandedCostVoucherAppService>().SubmitAsync(voucher.Id));
        return voucher.Id;
    }

    private static CreateLandedCostVoucherDto FreightFor(Fixture f, PurchaseReceipt receipt, decimal charge, DateTime? date = null) => new()
    {
        CompanyId = f.Company.Id,
        PostingDate = date ?? ReceiptDate.AddDays(10),
        DistributionMethod = LandedCostDistributionMethod.BasedOnQuantity,
        Items = receipt.Items.Select(i => new CreateLandedCostItemDto
        {
            ReceiptId = receipt.Id,
            ReceiptType = "PurchaseReceipt",
            ItemId = i.ItemId,
            Quantity = i.Quantity,
            Amount = i.Quantity * i.UnitPrice,
        }).ToArray(),
        Charges = [new CreateLandedCostChargeDto { Description = "Freight", ExpenseAccountId = f.Freight.Id, Amount = charge }],
    };

    private Task<decimal> BalanceAsync(Guid accountId) => WithUnitOfWorkAsync(async () =>
    {
        var journals = await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines);
        return journals.Where(j => j.Status == Core.DocumentStatus.Posted)
            .SelectMany(j => j.Lines).Where(l => l.AccountId == accountId).ToList()
            .Sum(l => l.IsDebit ? l.Amount : -l.Amount);
    });

    private async Task ShouldAgreeAsync(Fixture f, decimal qty, decimal value, params Warehouse[] otherWarehouses)
    {
        await WithUnitOfWorkAsync(async () =>
        {
            decimal ledgerQty = 0m, ledgerValue = 0m, binQty = 0m, binValue = 0m, moved = 0m;
            foreach (var warehouse in otherWarehouses.Append(f.Warehouse))
            {
                var rows = (await GetRequiredService<IRepository<StockLedgerEntry, Guid>>().GetListAsync(
                        s => s.ItemId == f.Item.Id && s.WarehouseId == warehouse.Id && !s.IsCancelled))
                    .OrderBy(s => s.PostingDateTime).ThenBy(s => s.CreationTime).ToList();
                if (rows.Count == 0) continue;
                ledgerQty += rows[^1].BalanceQuantity;
                ledgerValue += rows[^1].BalanceValue;
                moved += rows.Sum(r => r.StockValueDifference);
                var bin = await GetRequiredService<IRepository<Bin, Guid>>().FirstOrDefaultAsync(
                    b => b.ItemId == f.Item.Id && b.WarehouseId == warehouse.Id);
                binQty += bin?.ActualQty ?? 0m;
                binValue += bin?.StockValue ?? 0m;
            }

            ledgerQty.ShouldBe(qty, "ledger qty");
            ledgerValue.ShouldBe(value, "ledger value");
            moved.ShouldBe(value, "sum of ledger movements");
            binQty.ShouldBe(qty, "bin qty");
            binValue.ShouldBe(value, 0.01m, "bin value");
        });
        (await BalanceAsync(f.Stock.Id)).ShouldBe(value, "stock account");
    }

    [Theory]
    [InlineData(ValuationMethod.WeightedAverage)]
    [InlineData(ValuationMethod.FIFO)]
    public async Task Submit_And_Cancel_Move_The_Charge_Through_Stock_And_Cost_Of_Sales(ValuationMethod method)
    {
        var f = await SeedAsync(method);
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        await DeliverAsync(f, ReceiptDate.AddDays(5), 4m);
        await ShouldAgreeAsync(f, 6m, 60m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(40m);

        var voucherId = await SubmitVoucherAsync(FreightFor(f, receipt, 50m));

        // 5.00 more per unit: six units still on hand, four already sold.
        await ShouldAgreeAsync(f, 6m, 90m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(60m);
        (await BalanceAsync(f.Freight.Id)).ShouldBe(-50m);

        await WithUnitOfWorkAsync(() => GetRequiredService<ILandedCostVoucherAppService>().CancelAsync(voucherId));

        await ShouldAgreeAsync(f, 6m, 60m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(40m);
        (await BalanceAsync(f.Freight.Id)).ShouldBe(0m);
    }

    private async Task<Warehouse> AddWarehouseAsync(Fixture f) => await WithUnitOfWorkAsync(() =>
        GetRequiredService<IRepository<Warehouse, Guid>>().InsertAsync(
            new Warehouse(Guid.NewGuid(), f.Company.Id, $"Second {Guid.NewGuid():N}"[..14]), autoSave: true));

    private Task CancelVoucherAsync(Guid id) =>
        WithUnitOfWorkAsync(() => GetRequiredService<ILandedCostVoucherAppService>().CancelAsync(id));

    [Fact]
    public async Task Replay_Keeps_Receipt_Rates_When_Stock_Was_Bought_At_Different_Prices()
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        await ReceiveAsync(f, ReceiptDate.AddDays(2), (10m, 20m, null));
        await ShouldAgreeAsync(f, 20m, 300m);

        // Backdated: replays both receipts above.
        await ReceiveAsync(f, ReceiptDate.AddDays(-2), (10m, 30m, null));

        await ShouldAgreeAsync(f, 30m, 600m);
    }

    [Fact]
    public async Task Charge_Goes_To_The_Receipts_Own_Units_Under_Mixed_Prices()
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, ReceiptDate.AddDays(-3), (10m, 30m, null));
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        await ReceiveAsync(f, ReceiptDate.AddDays(1), (10m, 0m, null)); // free goods
        await DeliverAsync(f, ReceiptDate.AddDays(5), 15m);
        await ShouldAgreeAsync(f, 15m, 200m);

        var voucherId = await SubmitVoucherAsync(FreightFor(f, receipt, 60m));
        await ShouldAgreeAsync(f, 15m, 230m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(230m);

        await CancelVoucherAsync(voucherId);
        await ShouldAgreeAsync(f, 15m, 200m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(200m);
    }

    [Fact]
    public async Task Each_Receipt_Row_Keeps_Its_Own_Charge_And_Warehouse()
    {
        var f = await SeedAsync();
        var second = await AddWarehouseAsync(f);
        var receipt = await ReceiveAsync(f, ReceiptDate, (8m, 10m, null), (2m, 10m, second.Id));

        var input = FreightFor(f, receipt, 50m);
        input.DistributionMethod = LandedCostDistributionMethod.Manual;
        input.Items[0].ApplicableCharges = 10m;
        input.Items[1].ApplicableCharges = 40m;
        var voucherId = await SubmitVoucherAsync(input);

        await ShouldAgreeAsync(f, 10m, 150m, second);
        await WithUnitOfWorkAsync(async () =>
        {
            var bins = await GetRequiredService<IRepository<Bin, Guid>>().GetListAsync(b => b.ItemId == f.Item.Id);
            bins.Single(b => b.WarehouseId == f.Warehouse.Id).StockValue.ShouldBe(90m);
            bins.Single(b => b.WarehouseId == second.Id).StockValue.ShouldBe(60m);
            var saved = await GetRequiredService<IRepository<PurchaseReceipt, Guid>>().GetAsync(receipt.Id);
            saved.Items.Select(i => i.LandedCostVoucherAmount).ShouldBe([10m, 40m]);
        });

        await CancelVoucherAsync(voucherId);
        await ShouldAgreeAsync(f, 10m, 100m, second);
    }

    [Fact]
    public async Task Manual_Split_That_Misses_The_Total_Is_Refused()
    {
        var f = await SeedAsync();
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        var input = FreightFor(f, receipt, 50m);
        input.DistributionMethod = LandedCostDistributionMethod.Manual;
        input.Items[0].ApplicableCharges = 45m;

        (await Should.ThrowAsync<BusinessException>(() => SubmitVoucherAsync(input)))
            .Code.ShouldBe(MyERPDomainErrorCodes.LandedCostDistributionMismatch);
        await ShouldAgreeAsync(f, 10m, 100m);
    }

    [Fact]
    public async Task Transferred_Goods_Take_Their_Share_To_The_Next_Warehouse()
    {
        var f = await SeedAsync();
        var second = await AddWarehouseAsync(f);
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        await PostStockEntryAsync(f, StockEntryType.MaterialTransfer, ReceiptDate.AddDays(3),
            e => e.AddItem(f.Item.Id, 4m, f.Warehouse.Id, second.Id));
        await ShouldAgreeAsync(f, 10m, 100m, second);

        var voucherId = await SubmitVoucherAsync(FreightFor(f, receipt, 50m));
        await ShouldAgreeAsync(f, 10m, 150m, second);
        await ShouldHoldAsync(f.Item, second, 60m);

        await CancelVoucherAsync(voucherId);
        await ShouldAgreeAsync(f, 10m, 100m, second);
        await ShouldHoldAsync(f.Item, second, 40m);
    }

    [Fact]
    public async Task Consumed_Material_Takes_Its_Share_Into_The_Finished_Good()
    {
        var f = await SeedAsync();
        var finished = await WithUnitOfWorkAsync(() => GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
            new Item(Guid.NewGuid(), f.Company.Id, $"FG-{Guid.NewGuid():N}"[..12], "Finished", ItemType.Goods)
            { MaintainStock = true, ValuationMethod = ValuationMethod.WeightedAverage }, autoSave: true));
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        await PostStockEntryAsync(f, StockEntryType.Repack, ReceiptDate.AddDays(3), e =>
        {
            e.AddItem(f.Item.Id, 4m, f.Warehouse.Id, null);
            e.AddItem(finished.Id, 1m, null, f.Warehouse.Id);
        });
        await ShouldHoldAsync(finished, f.Warehouse, 40m);

        var voucherId = await SubmitVoucherAsync(FreightFor(f, receipt, 50m));
        await ShouldHoldAsync(f.Item, f.Warehouse, 90m);
        await ShouldHoldAsync(finished, f.Warehouse, 60m);
        (await BalanceAsync(f.Stock.Id)).ShouldBe(150m);

        await CancelVoucherAsync(voucherId);
        await ShouldHoldAsync(finished, f.Warehouse, 40m);
        (await BalanceAsync(f.Stock.Id)).ShouldBe(100m);
    }

    [Fact]
    public async Task Cancelling_A_Delivery_After_The_Voucher_Brings_Goods_Back_At_Landed_Cost()
    {
        var f = await SeedAsync();
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        var deliveryId = await DeliverAsync(f, ReceiptDate.AddDays(5), 4m);
        var voucherId = await SubmitVoucherAsync(FreightFor(f, receipt, 50m));

        await WithUnitOfWorkAsync(() => GetRequiredService<IDeliveryNoteAppService>().CancelAsync(deliveryId));
        await ShouldAgreeAsync(f, 10m, 150m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(0m);

        await CancelVoucherAsync(voucherId);
        await ShouldAgreeAsync(f, 10m, 100m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(0m);
    }

    [Fact]
    public async Task Returned_Goods_Come_Back_At_Landed_Cost()
    {
        var f = await SeedAsync();
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        var deliveryId = await DeliverAsync(f, ReceiptDate.AddDays(5), 4m);
        var note = new DeliveryNote(Guid.NewGuid(), f.Company.Id, f.Customer.Id, f.Warehouse.Id,
            $"DR-{Guid.NewGuid():N}"[..16], ReceiptDate.AddDays(6)) { IsReturn = true, ReturnAgainstId = deliveryId };
        note.AddItem(f.Item.Id, "Widget", -1m, 100m, 0m);
        await WithUnitOfWorkAsync(() => GetRequiredService<IRepository<DeliveryNote, Guid>>().InsertAsync(note, autoSave: true));
        await WithUnitOfWorkAsync(() => GetRequiredService<IDeliveryNoteAppService>().SubmitAsync(note.Id));
        await ShouldAgreeAsync(f, 7m, 70m);

        var voucherId = await SubmitVoucherAsync(FreightFor(f, receipt, 50m));
        await ShouldAgreeAsync(f, 7m, 105m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(45m);

        await CancelVoucherAsync(voucherId);
        await ShouldAgreeAsync(f, 7m, 70m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(30m);
    }

    [Fact]
    public async Task Standard_Cost_Stock_Keeps_Its_Rate_And_The_Charge_Is_Expensed()
    {
        var f = await SeedAsync(ValuationMethod.StandardCost);
        await WithUnitOfWorkAsync(async () =>
        {
            var items = GetRequiredService<IRepository<Item, Guid>>();
            var item = await items.GetAsync(f.Item.Id);
            item.StandardBuyingPrice = 10m;
            await items.UpdateAsync(item, autoSave: true);
        });
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));

        await SubmitVoucherAsync(FreightFor(f, receipt, 50m));

        await ShouldAgreeAsync(f, 10m, 100m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(50m);
        (await BalanceAsync(f.Freight.Id)).ShouldBe(-50m);
    }

    [Fact]
    public async Task Rebuilding_The_Receipts_Entries_Leaves_The_Charge_In_Stock()
    {
        var f = await SeedAsync();
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        await SubmitVoucherAsync(FreightFor(f, receipt, 50m));

        await WithUnitOfWorkAsync(async () =>
        {
            var saved = await GetRequiredService<IRepository<PurchaseReceipt, Guid>>().GetAsync(receipt.Id);
            await GetRequiredService<Accounting.DomainServices.GlRepostService>()
                .RepostForVoucherAsync(f.Company.Id, "PurchaseReceipt", receipt.Id, saved);
        });

        await ShouldAgreeAsync(f, 10m, 150m);
        (await BalanceAsync(f.Srbnb.Id)).ShouldBe(-100m);
    }

    [Fact]
    public async Task Foreign_Charge_Is_Distributed_And_Posted_In_Company_Currency()
    {
        var f = await SeedAsync();
        await WithUnitOfWorkAsync(async () =>
        {
            var accounts = GetRequiredService<IRepository<Account, Guid>>();
            var freight = await accounts.GetAsync(f.Freight.Id);
            freight.Currency = "USD";
            await accounts.UpdateAsync(freight, autoSave: true);
        });
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        var input = FreightFor(f, receipt, 20m);
        input.Charges[0].ExchangeRate = 4.5m;

        var voucherId = await SubmitVoucherAsync(input);

        await ShouldAgreeAsync(f, 10m, 190m);
        (await BalanceAsync(f.Freight.Id)).ShouldBe(-90m);
        var dto = await WithUnitOfWorkAsync(() => GetRequiredService<ILandedCostVoucherAppService>().GetAsync(voucherId));
        dto.TotalCharges.ShouldBe(90m);
        dto.Charges[0].CurrencyCode.ShouldBe("USD");
        dto.Items[0].ReceiptNumber.ShouldBe(receipt.ReceiptNumber);
        dto.Items[0].WarehouseName.ShouldBe(f.Warehouse.Name);
    }

    [Fact]
    public async Task Draft_Can_Be_Edited_And_Deleted_But_Submitted_Voucher_Cannot()
    {
        var f = await SeedAsync();
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        Task<LandedCostVoucherDto> Service(Func<ILandedCostVoucherAppService, Task<LandedCostVoucherDto>> call) =>
            WithUnitOfWorkAsync(() => call(GetRequiredService<ILandedCostVoucherAppService>()));

        var draft = await Service(s => s.CreateAsync(FreightFor(f, receipt, 50m)));
        await Service(s => s.UpdateAsync(draft.Id, FreightFor(f, receipt, 80m)));
        var saved = await Service(s => s.GetAsync(draft.Id));
        saved.VoucherNumber.ShouldBe(draft.VoucherNumber);
        saved.Charges.Single().Amount.ShouldBe(80m);
        saved.Items.Single().ApplicableCharges.ShouldBe(80m);

        await Service(s => s.SubmitAsync(draft.Id));
        await Should.ThrowAsync<BusinessException>(() => Service(s => s.UpdateAsync(draft.Id, FreightFor(f, receipt, 10m))));
        await Should.ThrowAsync<BusinessException>(() =>
            WithUnitOfWorkAsync(() => GetRequiredService<ILandedCostVoucherAppService>().DeleteAsync(draft.Id)));

        var other = await Service(s => s.CreateAsync(FreightFor(f, receipt, 5m)));
        await WithUnitOfWorkAsync(() => GetRequiredService<ILandedCostVoucherAppService>().DeleteAsync(other.Id));
        await Should.ThrowAsync<Volo.Abp.Domain.Entities.EntityNotFoundException>(() => Service(s => s.GetAsync(other.Id)));
        await ShouldAgreeAsync(f, 10m, 180m);
    }

    [Theory]
    [InlineData(ValuationMethod.WeightedAverage)]
    [InlineData(ValuationMethod.FIFO)]
    public async Task Voucher_Posted_As_Its_Own_Ledger_Entry_Can_Still_Be_Cancelled(ValuationMethod method)
    {
        // How landed cost was booked before it went onto the receipt's rate.
        var f = await SeedAsync(method);
        var receipt = await ReceiveAsync(f, ReceiptDate, (10m, 10m, null));
        var date = ReceiptDate.AddDays(2);
        var voucher = new LandedCostVoucher(Guid.NewGuid(), f.Company.Id, date) { VoucherNumber = $"LCV-{Guid.NewGuid():N}"[..16] };
        voucher.AddItem(receipt.Id, "PurchaseReceipt", f.Item.Id, 10m, 100m);
        voucher.AddCharge("Freight", f.Freight.Id, 50m);
        voucher.Submit();
        await WithUnitOfWorkAsync(async () =>
        {
            await GetRequiredService<IRepository<LandedCostVoucher, Guid>>().InsertAsync(voucher);
            await GetRequiredService<StockValuationService>().CreateLedgerEntryAsync(
                f.Company.Id, f.Item.Id, f.Warehouse.Id, date, 0m, 50m, "LandedCostVoucher", voucher.Id);
            await GetRequiredService<BinService>().ApplyStockMovementAsync(f.Item.Id, f.Warehouse.Id, 0m, 50m);
            var year = (await GetRequiredService<IRepository<FiscalYear, Guid>>().GetListAsync(y => y.CompanyId == f.Company.Id)).First();
            var journal = new JournalEntry(Guid.NewGuid(), f.Company.Id, year.Id, date)
                { EntryNumber = $"JE-{Guid.NewGuid():N}"[..16], ReferenceType = "LandedCostVoucher", ReferenceId = voucher.Id };
            journal.AddLine(f.Stock.Id, 50m, isDebit: true);
            journal.AddLine(f.Freight.Id, 50m, isDebit: false);
            journal.Post();
            await GetRequiredService<IRepository<JournalEntry, Guid>>().InsertAsync(journal);
        });
        await DeliverAsync(f, date.AddDays(3), 4m);
        await ShouldAgreeAsync(f, 6m, 90m);

        await CancelVoucherAsync(voucher.Id);

        await ShouldAgreeAsync(f, 6m, 60m);
        (await BalanceAsync(f.Cogs.Id)).ShouldBe(40m);
        (await BalanceAsync(f.Freight.Id)).ShouldBe(0m);
    }

    private async Task PostStockEntryAsync(Fixture f, StockEntryType type, DateTime date, Action<StockEntry> addRows)
    {
        var entry = new StockEntry(Guid.NewGuid(), f.Company.Id, type, date) { EntryNumber = $"SE-{Guid.NewGuid():N}"[..16] };
        addRows(entry);
        await WithUnitOfWorkAsync(() => GetRequiredService<IRepository<StockEntry, Guid>>().InsertAsync(entry, autoSave: true));
        await WithUnitOfWorkAsync(() => GetRequiredService<IStockEntryAppService>().SubmitAsync(entry.Id));
        await WithUnitOfWorkAsync(() => GetRequiredService<IStockEntryAppService>().PostAsync(entry.Id));
    }

    private Task ShouldHoldAsync(Item item, Warehouse warehouse, decimal value) => WithUnitOfWorkAsync(async () =>
    {
        var bin = await GetRequiredService<IRepository<Bin, Guid>>().FirstOrDefaultAsync(
            b => b.ItemId == item.Id && b.WarehouseId == warehouse.Id);
        (bin?.StockValue ?? 0m).ShouldBe(value, 0.01m);
    });
}
