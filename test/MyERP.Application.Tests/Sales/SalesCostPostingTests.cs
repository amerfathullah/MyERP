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
    private static readonly DateTime Day = DateTime.Today;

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
            if (!await years.AnyAsync(y => y.CompanyId == company.Id))
            {
                await years.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, $"FY {code}",
                    new DateTime(Day.Year, 1, 1), new DateTime(Day.Year, 12, 31)), autoSave: true);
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

    private async Task ReceiveAsync(Fixture f, decimal qty, decimal rate)
    {
        var receipt = new PurchaseReceipt(Guid.NewGuid(), f.Company.Id, f.Supplier.Id, f.Warehouse.Id,
            $"PR-{Guid.NewGuid():N}"[..16], Day);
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

    [Fact]
    public async Task Invoice_Credits_The_Stock_Account_Of_Its_Warehouse()
    {
        var f = await SeedAsync();
        var account = await WithUnitOfWorkAsync(async () =>
        {
            var created = await GetRequiredService<IRepository<Account, Guid>>().InsertAsync(
                new Account(Guid.NewGuid(), f.Company.Id, "1140-SHOP", "Stock in Shop", AccountType.Asset), autoSave: true);
            var warehouses = GetRequiredService<IRepository<Warehouse, Guid>>();
            var warehouse = await warehouses.GetAsync(f.Warehouse.Id);
            warehouse.DefaultAccountId = created.Id;
            await warehouses.UpdateAsync(warehouse, autoSave: true);
            return created.Id;
        });
        await ReceiveAsync(f, 10m, 10m);

        var sale = await SellAsync(SalesCostDocument.SalesInvoice, f, 4m);
        await ShouldHoldAsync(f, 60m, 40m, account);
        (await BalanceAsync(f, f.Stock)).ShouldBe(0m);

        await CancelAsync(SalesCostDocument.SalesInvoice, sale);
        await ShouldHoldAsync(f, 100m, 0m, account);
    }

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

        await WithUnitOfWorkAsync(async () =>
        {
            IAccountableDocument saved = type == SalesCostDocument.DeliveryNote
                ? await GetRequiredService<IRepository<DeliveryNote, Guid>>().GetAsync(sale)
                : await GetRequiredService<IRepository<SalesInvoice, Guid>>().GetAsync(sale);
            await GetRequiredService<GlRepostService>().RepostForVoucherAsync(f.Company.Id, type.ToString(), sale, saved);
        });
        await ShouldHoldAsync(f, 60m, 40m);

        await CancelAsync(type, sale);
        await ShouldHoldAsync(f, 100m, 0m);
        (await BalanceAsync(f, f.Company.DefaultIncomeAccountId!.Value)).ShouldBe(0m);
    }
}
