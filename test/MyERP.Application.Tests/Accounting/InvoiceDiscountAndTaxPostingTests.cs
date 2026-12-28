using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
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

namespace MyERP.Accounting;

/// <summary>
/// Creates, submits and posts invoices for a company provisioned the way the UI does it, so the
/// seeded accounting rules are the ones under test. Row tax and document discounts must both reach
/// a balanced journal.
/// </summary>
public abstract class InvoiceDiscountAndTaxPostingTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    [Fact]
    public async Task Taxed_Purchase_Invoice_Posts_Tax_To_The_Tax_Account()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("PITAX");
            var pi = await PostPurchaseAsync(f, 500m, 30m);

            pi.GrandTotal.ShouldBe(530m);
            await ShouldPostAsync("PurchaseInvoice", pi.Id,
                (f.Company.DefaultExpenseAccountId!.Value, 500m),
                (f.Company.DefaultTaxPayableAccountId!.Value, 30m),
                (f.Company.DefaultPayableAccountId!.Value, -530m));
        });
    }

    [Theory]
    [InlineData("GrandTotal", 106, 900, 54, 954)]
    [InlineData("NetTotal", 100, 900, 54, 954)]
    [InlineData(null, 106, 900, 54, 954)]
    public async Task Discounted_Sales_Invoice_Shrinks_Net_And_Tax_And_Posts(
        string? applyOn, decimal discount, decimal net, decimal tax, decimal grand)
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("SIDISC");
            var service = GetRequiredService<ISalesInvoiceAppService>();
            var draft = await service.CreateAsync(SalesDto(f, 1m, 1000m, 60m, d =>
            {
                d.DiscountAmount = discount;
                d.ApplyDiscountOn = applyOn;
            }));
            draft.GrandTotal.ShouldBe(grand);

            await service.SubmitAsync(draft.Id);
            var posted = await service.PostAsync(draft.Id);

            posted.NetTotal.ShouldBe(net);
            posted.TaxAmount.ShouldBe(tax);
            posted.GrandTotal.ShouldBe(grand);
            await ShouldPostAsync("SalesInvoice", posted.Id,
                (f.Company.DefaultReceivableAccountId!.Value, grand),
                (f.Company.DefaultIncomeAccountId!.Value, -net),
                (f.Company.DefaultTaxPayableAccountId!.Value, -tax));
        });
    }

    [Fact]
    public async Task Discounted_Purchase_Invoice_Values_Stock_And_Ledger_At_The_Net_Rate()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("PIDISC", ItemType.Goods);
            var warehouse = await GetRequiredService<IRepository<Warehouse, Guid>>()
                .FirstAsync(w => w.CompanyId == f.Company.Id && w.Name == "Stores");

            var pi = await PostPurchaseAsync(f, 1000m, 60m, d =>
            {
                d.UpdateStock = true;
                d.WarehouseId = warehouse.Id;
                d.AdditionalDiscountPercentage = 10m;
                d.ApplyDiscountOn = "NetTotal";
            });

            pi.DiscountAmount.ShouldBe(100m);
            pi.ApplyDiscountOn.ShouldBe("NetTotal");
            pi.GrandTotal.ShouldBe(954m);
            await ShouldPostAsync("PurchaseInvoice", pi.Id,
                (f.Company.DefaultInventoryAccountId!.Value, 900m),
                (f.Company.DefaultTaxPayableAccountId!.Value, 54m),
                (f.Company.DefaultPayableAccountId!.Value, -954m));

            var entries = await GetRequiredService<IRepository<StockLedgerEntry, Guid>>()
                .GetListAsync(e => e.VoucherId == pi.Id);
            entries.Sum(e => e.StockValueDifference).ShouldBe(900m);
        });
    }

    [Fact]
    public async Task Partial_Return_Credits_The_Discounted_Price()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("SIRET");
            var service = GetRequiredService<ISalesInvoiceAppService>();
            var original = await service.CreateAsync(SalesDto(f, 4m, 250m, 60m, d => d.DiscountAmount = 106m));
            await service.SubmitAsync(original.Id);
            await service.PostAsync(original.Id);

            var creditNote = await service.CreateAsync(SalesDto(f, -1m, 250m, 15m, d =>
            {
                d.IsReturn = true;
                d.ReturnAgainstId = original.Id;
            }));
            creditNote.DiscountAmount.ShouldBe(-26.5m);
            creditNote.GrandTotal.ShouldBe(-238.5m);

            await service.SubmitAsync(creditNote.Id);
            await service.PostAsync(creditNote.Id);
            await ShouldPostAsync("SalesInvoice", creditNote.Id,
                (f.Company.DefaultReceivableAccountId!.Value, -238.5m),
                (f.Company.DefaultIncomeAccountId!.Value, 225m),
                (f.Company.DefaultTaxPayableAccountId!.Value, 13.5m));
        });
    }

    [Fact]
    public async Task Discount_Above_The_Total_Is_Rejected()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var f = await ProvisionAsync("SIOVER");
            await Should.ThrowAsync<BusinessException>(() => GetRequiredService<ISalesInvoiceAppService>()
                .CreateAsync(SalesDto(f, 1m, 100m, 0m, d => d.DiscountAmount = 101m)));
        });
    }

    protected async Task ShouldPostAsync(string voucherType, Guid id, params (Guid AccountId, decimal Amount)[] expected)
    {
        var journals = await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines);
        var actual = journals.Where(j => j.ReferenceType == voucherType && j.ReferenceId == id).ToList()
            .SelectMany(j => j.Lines)
            .GroupBy(l => l.AccountId)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Debit - l.Credit));

        actual.Values.Sum().ShouldBe(0m);
        actual.Count.ShouldBe(expected.Length);
        foreach (var (accountId, amount) in expected)
            actual[accountId].ShouldBe(amount);
    }

    protected async Task<PurchaseInvoiceDto> PostPurchaseAsync(
        Fixture f, decimal rate, decimal tax, Action<CreatePurchaseInvoiceDto>? configure = null)
    {
        var dto = new CreatePurchaseInvoiceDto
        {
            CompanyId = f.Company.Id,
            SupplierId = f.Supplier.Id,
            IssueDate = DateTime.Today,
            Items = new List<CreatePurchaseInvoiceItemDto>
            {
                new() { ItemId = f.Item.Id, Description = "Row", Quantity = 1m, UnitPrice = rate, TaxAmount = tax },
            },
        };
        configure?.Invoke(dto);

        var service = GetRequiredService<IPurchaseInvoiceAppService>();
        var draft = await service.CreateAsync(dto);
        await service.SubmitAsync(draft.Id);
        return await service.PostAsync(draft.Id);
    }

    protected static CreateSalesInvoiceDto SalesDto(
        Fixture f, decimal qty, decimal rate, decimal tax, Action<CreateSalesInvoiceDto>? configure = null)
    {
        var dto = new CreateSalesInvoiceDto
        {
            CompanyId = f.Company.Id,
            CustomerId = f.Customer.Id,
            IssueDate = DateTime.Today,
            Items = new List<CreateSalesInvoiceItemDto>
            {
                new() { ItemId = f.Item.Id, Description = "Row", Quantity = qty, UnitPrice = rate, TaxAmount = tax },
            },
        };
        configure?.Invoke(dto);
        return dto;
    }

    protected async Task<Fixture> ProvisionAsync(string code, ItemType itemType = ItemType.Service)
    {
        var companyDto = await GetRequiredService<ICompanyAppService>().CreateAsync(
            new CreateUpdateCompanyDto { Name = $"{code} Co", CurrencyCode = "MYR" });
        var company = await GetRequiredService<IRepository<Company, Guid>>().GetAsync(companyDto.Id);

        var fiscalYears = GetRequiredService<IRepository<FiscalYear, Guid>>();
        if (!await fiscalYears.AnyAsync(y => y.CompanyId == company.Id))
        {
            await fiscalYears.InsertAsync(new FiscalYear(Guid.NewGuid(), company.Id, $"{code} FY",
                new DateTime(DateTime.Today.Year, 1, 1), new DateTime(DateTime.Today.Year, 12, 31)), autoSave: true);
        }

        var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(
            new Customer(Guid.NewGuid(), company.Id, $"{code} Customer"), autoSave: true);
        var supplier = await GetRequiredService<IRepository<Supplier, Guid>>().InsertAsync(
            new Supplier(Guid.NewGuid(), company.Id, $"{code} Supplier"), autoSave: true);
        var item = await GetRequiredService<IRepository<Item, Guid>>().InsertAsync(
            new Item(Guid.NewGuid(), company.Id, $"{code}-SVC", "Item", itemType), autoSave: true);

        return new Fixture(company, customer, supplier, item);
    }

    protected sealed record Fixture(Company Company, Customer Customer, Supplier Supplier, Item Item);
}
