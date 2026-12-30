using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

public enum SalesCostDocument { DeliveryNote, SalesInvoice }

/// <summary>
/// Sells above cost in a company created the way users create one, and checks after every step that
/// the inventory accounts hold what the stock ledger says and that the rest went to cost of sales.
/// </summary>
public abstract class SalesCostPostingTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private const decimal SellingPrice = 100m;
    private static readonly DateTime Day = MalaysiaTime.Today;

    private sealed record Fixture(Company Company, Supplier Supplier, Customer Customer, Item Item, Warehouse Warehouse)
    {
        public Guid Stock => Company.DefaultInventoryAccountId!.Value;
        public Guid Cogs => Company.DefaultExpenseAccountId!.Value;
    }

    private async Task<Fixture> SeedAsync(
        ValuationMethod method = ValuationMethod.WeightedAverage, Action<Company>? configure = null)
    {
        var code = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        return await WithUnitOfWorkAsync(async () =>
        {
            var companies = GetRequiredService<IRepository<Company, Guid>>();
            var dto = await GetRequiredService<ICompanyAppService>().CreateAsync(
                new CreateUpdateCompanyDto { Name = $"Cost {code}", CurrencyCode = "MYR" });
            var company = await companies.GetAsync(dto.Id);
            configure?.Invoke(company);
            await companies.UpdateAsync(company, autoSave: true);

            var years = GetRequiredService<IRepository<FiscalYear, Guid>>();
            // Backdated receipts are dated the day before, which on 1 January is last year
            foreach (var year in new[] { Day.Year, Day.AddDays(-1).Year }.Distinct())
            {
                var start = new DateTime(year, 1, 1);
                if (!await years.AnyAsync(y => y.CompanyId == company.Id && y.StartDate == start))
                {
                    await years.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, $"FY {year} {code}",
                        start, new DateTime(year, 12, 31)), autoSave: true);
                }
            }

            var supplier = await GetRequiredService<IRepository<Supplier, Guid>>()
                .InsertAsync(new Supplier(Guid.NewGuid(), company.Id, $"Supplier {code}"), autoSave: true);
            var customer = await GetRequiredService<IRepository<Customer, Guid>>()
                .InsertAsync(new Customer(Guid.NewGuid(), company.Id, $"Customer {code}"), autoSave: true);
            var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), company.Id, $"CST-{code}", $"Widget {code}", ItemType.Goods)
                { MaintainStock = true, ValuationMethod = method }, autoSave: true);
            var warehouse = await GetRequiredService<IRepository<Warehouse, Guid>>()
                .InsertAsync(new Warehouse(Guid.NewGuid(), company.Id, $"Shop {code}"), autoSave: true);

            return new Fixture(company, supplier, customer, item, warehouse);
        });
    }

    private async Task ReceiveAsync(Fixture f, decimal qty, decimal rate, DateTime? date = null)
    {
        var receipt = new PurchaseReceipt(Guid.NewGuid(), f.Company.Id, f.Supplier.Id, f.Warehouse.Id,
            $"PR-{Guid.NewGuid():N}"[..16], date ?? Day);
        receipt.AddItem(f.Item.Id, "Widget", qty, rate, 0m);
        await WithUnitOfWorkAsync(() =>
            GetRequiredService<IRepository<PurchaseReceipt, Guid>>().InsertAsync(receipt, autoSave: true));
        await WithUnitOfWorkAsync(() => GetRequiredService<IPurchaseReceiptAppService>().SubmitAsync(receipt.Id));
    }

    private async Task<Guid> SellAsync(
        SalesCostDocument type, Fixture f, decimal qty, Guid? returnAgainst = null, decimal exchangeRate = 1m, Guid? itemId = null)
    {
        var id = Guid.NewGuid();
        var number = $"S-{id:N}"[..16];
        var isReturn = returnAgainst.HasValue;
        if (type == SalesCostDocument.DeliveryNote)
        {
            var note = new DeliveryNote(id, f.Company.Id, f.Customer.Id, f.Warehouse.Id, number, Day)
            {
                IsReturn = isReturn, ReturnAgainstId = returnAgainst,
                ExchangeRate = exchangeRate, CurrencyCode = exchangeRate == 1m ? "MYR" : "USD",
            };
            note.AddItem(itemId ?? f.Item.Id, "Widget", isReturn ? -qty : qty, SellingPrice, 0m);
            await WithUnitOfWorkAsync(() =>
                GetRequiredService<IRepository<DeliveryNote, Guid>>().InsertAsync(note, autoSave: true));
            await WithUnitOfWorkAsync(() => GetRequiredService<IDeliveryNoteAppService>().SubmitAsync(id));
        }
        else
        {
            var invoice = new SalesInvoice(id, f.Company.Id, f.Customer.Id, number, Day)
            {
                IsReturn = isReturn, ReturnAgainstId = returnAgainst,
                UpdateStock = true, WarehouseId = f.Warehouse.Id,
                ExchangeRate = exchangeRate, CurrencyCode = exchangeRate == 1m ? "MYR" : "USD",
            };
            invoice.AddItem(itemId ?? f.Item.Id, "Widget", isReturn ? -qty : qty, SellingPrice, 0m);
            await WithUnitOfWorkAsync(() =>
                GetRequiredService<IRepository<SalesInvoice, Guid>>().InsertAsync(invoice, autoSave: true));
            await WithUnitOfWorkAsync(() => GetRequiredService<ISalesInvoiceAppService>().SubmitAsync(id));
        }

        return id;
    }

    private async Task CancelAsync(SalesCostDocument type, Guid id)
    {
        if (type == SalesCostDocument.DeliveryNote)
        {
            await WithUnitOfWorkAsync(() => GetRequiredService<IDeliveryNoteAppService>().CancelAsync(id));
            return;
        }

        // An invoice has to be posted before it can be cancelled.
        var status = await WithUnitOfWorkAsync(async () =>
            (await GetRequiredService<IRepository<SalesInvoice, Guid>>().GetAsync(id)).Status);
        if (status == DocumentStatus.Submitted) await PostInvoiceAsync(id);
        await WithUnitOfWorkAsync(() => GetRequiredService<ISalesInvoiceAppService>().CancelAsync(id));
    }

    private Task PostInvoiceAsync(Guid id) =>
        WithUnitOfWorkAsync(() => GetRequiredService<ISalesInvoiceAppService>().PostAsync(id));

    private Task<List<JournalEntry>> JournalsAsync(Fixture f) => WithUnitOfWorkAsync(async () =>
        (await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines))
            .Where(j => j.CompanyId == f.Company.Id && j.Status == DocumentStatus.Posted).ToList());

    private async Task<decimal> BalanceAsync(Fixture f, Guid accountId) =>
        (await JournalsAsync(f)).SelectMany(j => j.Lines).Where(l => l.AccountId == accountId)
            .Sum(l => l.IsDebit ? l.Amount : -l.Amount);

    /// <summary>Ledger, bin and inventory account agree on the value; the other side is cost of sales.</summary>
    private async Task ShouldHoldAsync(Fixture f, decimal value, decimal costOfSales, Guid? stockAccount = null)
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var rows = await GetRequiredService<IRepository<StockLedgerEntry, Guid>>().GetListAsync(
                s => s.CompanyId == f.Company.Id && !s.IsCancelled);
            rows.Sum(r => r.StockValueDifference).ShouldBe(value, "stock ledger");
            var bins = await GetRequiredService<IRepository<Bin, Guid>>().GetListAsync(b => b.WarehouseId == f.Warehouse.Id);
            bins.Sum(b => b.StockValue).ShouldBe(value, 0.01m, "bin");
        });
        (await BalanceAsync(f, stockAccount ?? f.Stock)).ShouldBe(value, "inventory account");
        (await BalanceAsync(f, f.Cogs)).ShouldBe(costOfSales, "cost of sales");
        foreach (var journal in await JournalsAsync(f))
            journal.TotalDebit.ShouldBe(journal.TotalCredit);
    }

    [Theory]
    [InlineData(SalesCostDocument.DeliveryNote, ValuationMethod.WeightedAverage, 60, 15)]
    [InlineData(SalesCostDocument.SalesInvoice, ValuationMethod.WeightedAverage, 60, 15)]
    [InlineData(SalesCostDocument.DeliveryNote, ValuationMethod.FIFO, 40, 10)]
    [InlineData(SalesCostDocument.SalesInvoice, ValuationMethod.FIFO, 40, 10)]
    public async Task Sale_Return_And_Cancellation_Keep_Inventory_On_The_Ledger(
        SalesCostDocument type, ValuationMethod method, int cost, int unitCost)
    {
        var f = await SeedAsync(method);
        await ReceiveAsync(f, 10m, 10m);
        await ReceiveAsync(f, 10m, 20m);
        await ShouldHoldAsync(f, 300m, 0m);

        var sale = await SellAsync(type, f, 4m);
        await ShouldHoldAsync(f, 300m - cost, cost);
        if (type == SalesCostDocument.SalesInvoice)
        {
            // Posting the invoice books revenue; the cost was booked when the goods left.
            await PostInvoiceAsync(sale);
            await ShouldHoldAsync(f, 300m - cost, cost);
        }

        var goodsReturn = await SellAsync(type, f, 1m, returnAgainst: sale);
        await ShouldHoldAsync(f, 300m - cost + unitCost, cost - unitCost);

        await CancelAsync(type, goodsReturn);
        var (stock, cogs) = (await BalanceAsync(f, f.Stock), await BalanceAsync(f, f.Cogs));
        (stock + cogs).ShouldBe(300m);
        await ShouldHoldAsync(f, stock, cogs);

        await CancelAsync(type, sale);
        await ShouldHoldAsync(f, stock + cost, cogs - cost);
    }

    [Theory]
    [InlineData(SalesCostDocument.DeliveryNote)]
    [InlineData(SalesCostDocument.SalesInvoice)]
    public async Task Cancelling_A_Sale_Puts_Back_Exactly_What_It_Took(SalesCostDocument type)
    {
        // 100 / 3 has no exact rate, so a rounded one would be a cent out.
        var f = await SeedAsync();
        await ReceiveAsync(f, 1m, 10m);
        await ReceiveAsync(f, 2m, 45m);
        var sale = await SellAsync(type, f, 2m);
        await ShouldHoldAsync(f, 33.33m, 66.67m);

        await ReceiveAsync(f, 5m, 80m);
        await CancelAsync(type, sale);

        await ShouldHoldAsync(f, 500m, 0m);
    }

    [Theory]
    [InlineData(SalesCostDocument.DeliveryNote)]
    [InlineData(SalesCostDocument.SalesInvoice)]
    public async Task Cancelled_Return_After_The_Average_Moved_Still_Matches_The_Ledger(SalesCostDocument type)
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var sale = await SellAsync(type, f, 4m);
        await ReceiveAsync(f, 10m, 30m);
        var goodsReturn = await SellAsync(type, f, 1m, returnAgainst: sale);
        await ShouldHoldAsync(f, 370m, 30m);

        await CancelAsync(type, goodsReturn);

        // The unit goes out at the average of 370 / 17, not at the 10.00 it came back for.
        await ShouldHoldAsync(f, 348.24m, 51.76m);
    }

    [Theory]
    [InlineData(SalesCostDocument.DeliveryNote)]
    [InlineData(SalesCostDocument.SalesInvoice)]
    public async Task Goods_That_Cost_Nothing_Can_Be_Sold(SalesCostDocument type)
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 0m);

        var sale = await SellAsync(type, f, 4m);
        await ShouldHoldAsync(f, 0m, 0m);
        (await JournalsAsync(f)).ShouldNotContain(j => j.ReferenceId == sale);

        await CancelAsync(type, sale);
        await ShouldHoldAsync(f, 0m, 0m);
    }

    [Theory]
    [InlineData(SalesCostDocument.DeliveryNote)]
    [InlineData(SalesCostDocument.SalesInvoice)]
    public async Task Foreign_Currency_Sale_Posts_Cost_In_Company_Currency(SalesCostDocument type)
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);

        var sale = await SellAsync(type, f, 4m, exchangeRate: 4.5m);
        await ShouldHoldAsync(f, 60m, 40m);

        await CancelAsync(type, sale);
        await ShouldHoldAsync(f, 100m, 0m);
    }

    [Theory]
    [InlineData(SalesCostDocument.DeliveryNote)]
    [InlineData(SalesCostDocument.SalesInvoice)]
    public async Task Bundle_Sale_And_Return_Post_The_Components_Cost(SalesCostDocument type)
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var bundleItem = await WithUnitOfWorkAsync(async () =>
        {
            var parent = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
                new Item(Guid.NewGuid(), f.Company.Id, $"BND-{Guid.NewGuid():N}"[..12], "Pair", ItemType.Goods)
                { MaintainStock = false }, autoSave: true);
            var bundle = new ProductBundle(Guid.NewGuid(), parent.Id) { IsActive = true };
            bundle.AddItem(f.Item.Id, 2m, "Widget", "Unit");
            await GetRequiredService<IRepository<ProductBundle, Guid>>().InsertAsync(bundle, autoSave: true);
            return parent;
        });

        var sale = await SellAsync(type, f, 3m, itemId: bundleItem.Id);
        await ShouldHoldAsync(f, 40m, 60m);
        var goodsReturn = await SellAsync(type, f, 1m, returnAgainst: sale, itemId: bundleItem.Id);
        await ShouldHoldAsync(f, 60m, 40m);

        await CancelAsync(type, goodsReturn);
        await ShouldHoldAsync(f, 40m, 60m);
        await ReceiveAsync(f, 10m, 30m);
        await CancelAsync(type, sale);
        await ShouldHoldAsync(f, 400m, 0m);
    }

    private Task<Guid> GiveOwnStockAccountAsync(Fixture f, Guid warehouseId) => WithUnitOfWorkAsync(async () =>
    {
        var created = await GetRequiredService<IRepository<Account, Guid>>().InsertAsync(
            new Account(Guid.NewGuid(), f.Company.Id, "1140-SHOP", "Stock in Shop", AccountType.Asset), autoSave: true);
        var warehouses = GetRequiredService<IRepository<Warehouse, Guid>>();
        var warehouse = await warehouses.GetAsync(warehouseId);
        warehouse.DefaultAccountId = created.Id;
        await warehouses.UpdateAsync(warehouse, autoSave: true);
        return created.Id;
    });

    private Task RepostAsync(SalesCostDocument type, Fixture f, Guid id) => WithUnitOfWorkAsync(async () =>
    {
        IAccountableDocument saved = type == SalesCostDocument.DeliveryNote
            ? await GetRequiredService<IRepository<DeliveryNote, Guid>>().GetAsync(id)
            : await GetRequiredService<IRepository<SalesInvoice, Guid>>().GetAsync(id);
        await GetRequiredService<GlRepostService>().RepostForVoucherAsync(f.Company.Id, type.ToString(), id, saved);
    });

    [Theory]
    [InlineData(SalesCostDocument.DeliveryNote)]
    [InlineData(SalesCostDocument.SalesInvoice)]
    public async Task Sale_Credits_The_Stock_Account_Of_Its_Warehouse(SalesCostDocument type)
    {
        var f = await SeedAsync();
        var account = await GiveOwnStockAccountAsync(f, f.Warehouse.Id);
        await ReceiveAsync(f, 10m, 10m);

        var sale = await SellAsync(type, f, 4m);
        await ShouldHoldAsync(f, 60m, 40m, account);
        if (type == SalesCostDocument.SalesInvoice) await PostInvoiceAsync(sale);
        await RepostAsync(type, f, sale);
        await ShouldHoldAsync(f, 60m, 40m, account);

        var goodsReturn = await SellAsync(type, f, 1m, returnAgainst: sale);
        await ShouldHoldAsync(f, 70m, 30m, account);

        await CancelAsync(type, goodsReturn);
        await CancelAsync(type, sale);
        await ShouldHoldAsync(f, 100m, 0m, account);
        (await BalanceAsync(f, f.Stock)).ShouldBe(0m);
    }

    [Fact]
    public async Task Delivery_From_Two_Warehouses_Credits_Each_Ones_Account()
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var store = await WithUnitOfWorkAsync(() => GetRequiredService<IRepository<Warehouse, Guid>>()
            .InsertAsync(new Warehouse(Guid.NewGuid(), f.Company.Id, "Store"), autoSave: true));
        var storeAccount = await GiveOwnStockAccountAsync(f, store.Id);
        await ReceiveAsync(f with { Warehouse = store }, 10m, 25m);

        var note = new DeliveryNote(Guid.NewGuid(), f.Company.Id, f.Customer.Id, f.Warehouse.Id, $"S-{Guid.NewGuid():N}"[..16], Day);
        note.AddItem(f.Item.Id, "Widget", 3m, SellingPrice, 0m);
        note.AddItem(f.Item.Id, "Widget", 2m, SellingPrice, 0m);
        note.Items[1].WarehouseId = store.Id;
        await WithUnitOfWorkAsync(() => GetRequiredService<IRepository<DeliveryNote, Guid>>().InsertAsync(note, autoSave: true));
        await WithUnitOfWorkAsync(() => GetRequiredService<IDeliveryNoteAppService>().SubmitAsync(note.Id));

        (await BalanceAsync(f, f.Stock)).ShouldBe(70m);
        (await BalanceAsync(f, storeAccount)).ShouldBe(200m);
        (await BalanceAsync(f, f.Cogs)).ShouldBe(80m);

        await CancelAsync(SalesCostDocument.DeliveryNote, note.Id);
        (await BalanceAsync(f, f.Stock)).ShouldBe(100m);
        (await BalanceAsync(f, storeAccount)).ShouldBe(250m);
        (await BalanceAsync(f, f.Cogs)).ShouldBe(0m);
    }

    [Fact]
    public async Task Delivery_Rule_Set_To_Another_Account_Is_Followed()
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var chosen = await WithUnitOfWorkAsync(async () =>
        {
            var account = await GetRequiredService<IRepository<Account, Guid>>().InsertAsync(
                new Account(Guid.NewGuid(), f.Company.Id, "1149", "Goods in Transit", AccountType.Asset), autoSave: true);
            var rules = GetRequiredService<IRepository<AccountingRule, Guid>>();
            var rule = await rules.GetAsync(r => r.CompanyId == f.Company.Id && r.DocumentType == "DeliveryNote" && !r.IsDebit);
            rule.AccountSource = AccountSource.FixedAccount;
            rule.FixedAccountId = account.Id;
            await rules.UpdateAsync(rule, autoSave: true);
            return account.Id;
        });

        var sale = await SellAsync(SalesCostDocument.DeliveryNote, f, 4m);

        (await BalanceAsync(f, chosen)).ShouldBe(-40m);
        (await BalanceAsync(f, f.Cogs)).ShouldBe(40m);
        (await BalanceAsync(f, f.Stock)).ShouldBe(100m);

        await RepostAsync(SalesCostDocument.DeliveryNote, f, sale);
        (await BalanceAsync(f, chosen)).ShouldBe(-40m);

        await CancelAsync(SalesCostDocument.DeliveryNote, sale);
        (await BalanceAsync(f, chosen)).ShouldBe(0m);
        (await BalanceAsync(f, f.Cogs)).ShouldBe(0m);
        (await BalanceAsync(f, f.Stock)).ShouldBe(100m);
    }

    [Theory]
    [InlineData(SalesCostDocument.DeliveryNote)]
    [InlineData(SalesCostDocument.SalesInvoice)]
    public async Task Backdated_Receipt_Moves_The_Cost_Of_A_Sale(SalesCostDocument type)
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var sale = await SellAsync(type, f, 4m);
        if (type == SalesCostDocument.SalesInvoice) await PostInvoiceAsync(sale);

        await ReceiveAsync(f, 10m, 30m, Day.AddDays(-1));
        await RepostValuationAsync(f);

        await ShouldHoldAsync(f, 320m, 80m);
        await CancelAsync(type, sale);
        (await BalanceAsync(f, f.Cogs)).ShouldBe(400m - await BalanceAsync(f, f.Stock));
    }

    [Fact]
    public async Task Reposting_A_Delivery_Without_Perpetual_Inventory_Leaves_Its_Entries()
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var sale = await SellAsync(SalesCostDocument.DeliveryNote, f, 4m);
        await WithUnitOfWorkAsync(async () =>
        {
            var companies = GetRequiredService<IRepository<Company, Guid>>();
            var company = await companies.GetAsync(f.Company.Id);
            company.EnablePerpetualInventory = false;
            await companies.UpdateAsync(company, autoSave: true);
        });

        await RepostAsync(SalesCostDocument.DeliveryNote, f, sale);

        await ShouldHoldAsync(f, 60m, 40m);
    }

    private Task RepostValuationAsync(Fixture f) => WithUnitOfWorkAsync(() =>
        GetRequiredService<RepostItemValuationJob>().ExecuteAsync(new RepostItemValuationArgs
        {
            CompanyId = f.Company.Id, ItemId = f.Item.Id, WarehouseId = f.Warehouse.Id, FromDate = Day.AddDays(-1),
        }));

    [Fact]
    public async Task Invoice_Posts_No_Cost_Without_Perpetual_Inventory()
    {
        var f = await SeedAsync(configure: c => c.EnablePerpetualInventory = false);
        await ReceiveAsync(f, 10m, 10m);

        var sale = await SellAsync(SalesCostDocument.SalesInvoice, f, 4m);
        (await JournalsAsync(f)).ShouldNotContain(j => j.ReferenceId == sale);

        await CancelAsync(SalesCostDocument.SalesInvoice, sale);
        (await BalanceAsync(f, f.Cogs)).ShouldBe(0m);
    }

    [Theory]
    [InlineData(SalesCostDocument.DeliveryNote)]
    [InlineData(SalesCostDocument.SalesInvoice)]
    public async Task Rebuilding_The_Entries_Keeps_The_Cost(SalesCostDocument type)
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var sale = await SellAsync(type, f, 4m);
        if (type == SalesCostDocument.SalesInvoice) await PostInvoiceAsync(sale);

        await RepostAsync(type, f, sale);
        await ShouldHoldAsync(f, 60m, 40m);

        await CancelAsync(type, sale);
        await ShouldHoldAsync(f, 100m, 0m);
        (await BalanceAsync(f, f.Company.DefaultIncomeAccountId!.Value)).ShouldBe(0m);
    }

    private sealed record Shift(Guid ProfileId, Guid OpeningId, Guid CashierId, Guid CashAccount);

    private Task<Shift> OpenShiftAsync(Fixture f, string invoiceType = "POS Invoice") => WithUnitOfWorkAsync(async () =>
    {
        var cash = await GetRequiredService<IRepository<Account, Guid>>().InsertAsync(
            new Account(Guid.NewGuid(), f.Company.Id, "1110-TILL", "Till", AccountType.Asset), autoSave: true);
        var modes = GetRequiredService<IRepository<ModeOfPayment, Guid>>();
        var mode = await modes.FindAsync(m => m.Name == "Cash")
            ?? await modes.InsertAsync(new ModeOfPayment(Guid.NewGuid(), "Cash", "Cash"), autoSave: true);
        var series = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        foreach (var type in new[] { "POS", "SalesInvoice" })
        {
            if (!await series.AnyAsync(d => d.CompanyId == f.Company.Id && d.DocumentType == type))
                await series.InsertAsync(new DocumentSeries(Guid.NewGuid(), f.Company.Id, type, type, $"{type}-"), autoSave: true);
        }

        var profile = new PosProfile(Guid.NewGuid(), f.Company.Id, "Till 1", f.Warehouse.Id) { InvoiceType = invoiceType };
        profile.AddPaymentMethod(new PosProfilePaymentMethod(Guid.NewGuid(), profile.Id, mode.Id, cash.Id));
        await GetRequiredService<IRepository<PosProfile, Guid>>().InsertAsync(profile, autoSave: true);
        var opening = new PosOpeningEntry(Guid.NewGuid(), f.Company.Id, profile.Id, Guid.NewGuid(), openingTime: Day);
        opening.AddOpeningBalance(mode.Id, "Cash", 0m);
        await GetRequiredService<IRepository<PosOpeningEntry, Guid>>().InsertAsync(opening, autoSave: true);
        return new Shift(profile.Id, opening.Id, opening.UserId, cash.Id);
    });

    private async Task<Guid> SellAtTillAsync(Fixture f, Shift shift, decimal qty, Guid? customerId = null) =>
        (await WithUnitOfWorkAsync(() => GetRequiredService<IPosAppService>().CompleteSaleAsync(new CreatePosInvoiceDto
        {
            CompanyId = f.Company.Id,
            CustomerId = customerId ?? f.Customer.Id,
            PosProfileId = shift.ProfileId,
            Items = { new PosLineItemDto { ItemId = f.Item.Id, Description = "Widget", Quantity = qty, UnitPrice = SellingPrice } },
            Payments = { new PosTenderDto { ModeName = "Cash", Amount = qty * SellingPrice } },
        }))).Id;

    private async Task<PosClosingDto> CloseShiftAsync(Fixture f, Shift shift)
    {
        var closings = GetRequiredService<IPosClosingAppService>();
        var draft = await WithUnitOfWorkAsync(async () => await closings.CreateAsync(new CreatePosClosingDto
        {
            CompanyId = f.Company.Id,
            PosProfileId = shift.ProfileId,
            PosOpeningEntryId = shift.OpeningId,
            UserId = shift.CashierId,
            Invoices = (await closings.GetUnconsolidatedInvoicesAsync(shift.OpeningId)).Select(i => new CreatePosClosingInvoiceDto
            {
                PosInvoiceId = i.PosInvoiceId, InvoiceNumber = i.InvoiceNumber, GrandTotal = i.GrandTotal,
            }).ToList(),
        }));
        return await WithUnitOfWorkAsync(() => closings.SubmitAsync(draft.Id));
    }

    private Task<decimal> RevenueAsync(Fixture f) => BalanceAsync(f, f.Company.DefaultIncomeAccountId!.Value);

    [Theory]
    [InlineData(ValuationMethod.WeightedAverage, 60)]
    [InlineData(ValuationMethod.FIFO, 40)]
    public async Task Closing_A_Shift_Books_The_Cost_Of_Its_Sales(ValuationMethod method, int cost)
    {
        var f = await SeedAsync(method);
        await ReceiveAsync(f, 10m, 10m);
        await ReceiveAsync(f, 10m, 20m);
        var member = await WithUnitOfWorkAsync(() => GetRequiredService<IRepository<Customer, Guid>>()
            .InsertAsync(new Customer(Guid.NewGuid(), f.Company.Id, "Member"), autoSave: true));
        var shift = await OpenShiftAsync(f);
        await SellAtTillAsync(f, shift, 1m);
        await SellAtTillAsync(f, shift, 2m);
        await SellAtTillAsync(f, shift, 1m, member.Id);

        var closing = await CloseShiftAsync(f, shift);

        closing.Status.ShouldBe("Submitted", closing.ErrorMessage);
        await ShouldHoldAsync(f, 300m - cost, cost);
        (await RevenueAsync(f)).ShouldBe(-400m);
        // One consolidated invoice per customer, each with the cost of its own sales.
        (await JournalsAsync(f)).Where(j => j.Lines.Any(l => l.AccountId == f.Cogs)).Select(j => j.TotalDebit)
            .ShouldBe(new[] { cost * 0.75m, cost * 0.25m }, ignoreOrder: true);

        await WithUnitOfWorkAsync(() => GetRequiredService<IPosClosingAppService>().CancelAsync(closing.Id));
        (await BalanceAsync(f, f.Cogs)).ShouldBe(0m);
        (await BalanceAsync(f, f.Stock)).ShouldBe(300m);

        (await CloseShiftAsync(f, shift)).Status.ShouldBe("Submitted");
        await ShouldHoldAsync(f, 300m - cost, cost);
        (await RevenueAsync(f)).ShouldBe(-400m);
    }

    [Fact]
    public async Task Goods_Returned_After_The_Shift_Closed_Take_Their_Cost_Back()
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var shift = await OpenShiftAsync(f);
        var sale = await SellAtTillAsync(f, shift, 4m);
        await CloseShiftAsync(f, shift);

        var goodsReturn = await SellAsync(SalesCostDocument.SalesInvoice, f, 1m, returnAgainst: sale);
        await ShouldHoldAsync(f, 70m, 30m);

        await CancelAsync(SalesCostDocument.SalesInvoice, goodsReturn);
        await ShouldHoldAsync(f, 60m, 40m);
    }

    [Fact]
    public async Task Sale_Posted_At_The_Till_Is_Not_Costed_Again_When_The_Shift_Closes()
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var shift = await OpenShiftAsync(f, "Sales Invoice");
        await SellAtTillAsync(f, shift, 4m);
        await ShouldHoldAsync(f, 60m, 40m);

        (await CloseShiftAsync(f, shift)).Status.ShouldBe("Submitted");

        await ShouldHoldAsync(f, 60m, 40m);
        (await RevenueAsync(f)).ShouldBe(-400m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rebuilding_A_Closed_Shift_Keeps_Revenue_And_Cost_Once(bool fromSale)
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var shift = await OpenShiftAsync(f);
        var sale = await SellAtTillAsync(f, shift, 3m);
        await SellAtTillAsync(f, shift, 1m);
        var closing = await CloseShiftAsync(f, shift);

        await WithUnitOfWorkAsync(async () =>
        {
            var id = fromSale ? sale : closing.ConsolidatedSalesInvoiceId!.Value;
            var invoice = await GetRequiredService<IRepository<SalesInvoice, Guid>>().GetAsync(id);
            await GetRequiredService<GlRepostService>().RepostForVoucherAsync(f.Company.Id, "SalesInvoice", id, invoice);
        });

        await ShouldHoldAsync(f, 60m, 40m);
        (await RevenueAsync(f)).ShouldBe(-400m);
        (await BalanceAsync(f, f.Company.DefaultReceivableAccountId!.Value)).ShouldBe(0m);
        (await BalanceAsync(f, shift.CashAccount)).ShouldBe(400m);
        await WithUnitOfWorkAsync(async () => (await GetRequiredService<PaymentLedgerService>()
            .GetOutstandingAsync("SalesInvoice", closing.ConsolidatedSalesInvoiceId!.Value)).ShouldBe(0m));
    }

    [Fact]
    public async Task Backdated_Receipt_After_The_Shift_Closed_Moves_Its_Cost()
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var shift = await OpenShiftAsync(f);
        await SellAtTillAsync(f, shift, 4m);
        await CloseShiftAsync(f, shift);
        await ShouldHoldAsync(f, 60m, 40m);

        await ReceiveAsync(f, 10m, 30m, Day.AddDays(-1));
        await RepostValuationAsync(f);

        // 20 units worth 400 were there when the 4 were sold.
        await ShouldHoldAsync(f, 320m, 80m);
        (await RevenueAsync(f)).ShouldBe(-400m);
    }

    [Fact]
    public async Task Shift_Without_A_Cost_Account_Stays_Open_And_Closes_Once_It_Is_Set()
    {
        var f = await SeedAsync();
        await ReceiveAsync(f, 10m, 10m);
        var shift = await OpenShiftAsync(f);
        await SellAtTillAsync(f, shift, 4m);
        Task SetCostAccountAsync(Guid? id) => WithUnitOfWorkAsync(async () =>
        {
            var companies = GetRequiredService<IRepository<Company, Guid>>();
            var company = await companies.GetAsync(f.Company.Id);
            company.DefaultExpenseAccountId = id;
            await companies.UpdateAsync(company, autoSave: true);
        });
        await SetCostAccountAsync(null);

        var closing = await CloseShiftAsync(f, shift);

        closing.Status.ShouldBe("Failed");
        closing.ErrorMessage.ShouldNotBeNull().ShouldContain("Default Expense Account");
        (await RevenueAsync(f)).ShouldBe(0m);

        await SetCostAccountAsync(f.Cogs);
        (await WithUnitOfWorkAsync(() => GetRequiredService<IPosClosingAppService>().RetryAsync(closing.Id))).Status.ShouldBe("Submitted");
        await ShouldHoldAsync(f, 60m, 40m);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 10)]
    public async Task Shift_Books_No_Cost_For_Free_Goods_Or_Without_Perpetual_Inventory(bool perpetual, int rate)
    {
        var f = await SeedAsync(configure: c => c.EnablePerpetualInventory = perpetual);
        await ReceiveAsync(f, 10m, rate);
        var shift = await OpenShiftAsync(f);
        await SellAtTillAsync(f, shift, 4m);

        (await CloseShiftAsync(f, shift)).Status.ShouldBe("Submitted");

        (await BalanceAsync(f, f.Cogs)).ShouldBe(0m);
        (await RevenueAsync(f)).ShouldBe(-400m);
    }
}
