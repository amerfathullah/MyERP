using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Modularity;
using Xunit;

namespace MyERP.Sales;

/// <summary>
/// Sells an asset of 1,200 (12 monthly rows of 100, first due 2026-02-01) through a Sales Invoice and
/// follows it through cancellation and return. Every service call runs in its own unit of work, and the
/// balance of each account is checked after each step.
/// </summary>
public abstract class SalesInvoiceAssetSaleTests<TStartupModule> : MyERPApplicationTestBase<TStartupModule>
    where TStartupModule : IAbpModule
{
    private static readonly DateTime SaleDate = new(2026, 3, 16);

    // Two rows of 100, then 15 of the 31 days up to 1 April.
    private const decimal RegularDepreciation = 200m;
    private const decimal DepreciationToSale = 248.39m;
    private const decimal BookValueOnSale = 1200m - DepreciationToSale;

    private readonly ISalesInvoiceAppService _invoices;
    private readonly IAssetAppService _assets;

    protected SalesInvoiceAssetSaleTests()
    {
        _invoices = GetRequiredService<ISalesInvoiceAppService>();
        _assets = GetRequiredService<IAssetAppService>();
    }

    private sealed record Fixture(
        Guid CompanyId, Guid CustomerId, Guid AssetItemId, Guid ServiceItemId, Guid AssetId, Guid CostCenterId,
        Guid Receivable, Guid Income, Guid FixedAsset, Guid Accumulated, Guid Expense, Guid Disposal);

    private async Task<Fixture> ArrangeAsync(string tag, int quantity = 1)
    {
        var companies = GetRequiredService<IRepository<Company, Guid>>();
        var accounts = GetRequiredService<IRepository<Account, Guid>>();
        var series = GetRequiredService<IRepository<DocumentSeries, Guid>>();
        var items = GetRequiredService<IRepository<Item, Guid>>();
        var rules = GetRequiredService<IRepository<AccountingRule, Guid>>();

        var company = await companies.InsertAsync(new Company(Guid.NewGuid(), $"Asset Sale Co {tag}"), autoSave: true);
        await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(
            new FiscalYear(Guid.NewGuid(), company.Id, $"FY-{tag}", new DateTime(2020, 1, 1), new DateTime(2030, 12, 31)),
            autoSave: true);
        foreach (var (type, prefix) in new[] { ("Asset", "AST"), ("JE", "JE"), ("SalesInvoice", "SI") })
        {
            await series.InsertAsync(
                new DocumentSeries(Guid.NewGuid(), company.Id, $"{type} {tag}", type, $"{prefix}S{tag}-"), autoSave: true);
        }

        async Task<Guid> Account(string code, AccountType type) =>
            (await accounts.InsertAsync(new Account(Guid.NewGuid(), company.Id, $"{code}S{tag}", $"{code} {tag}", type), autoSave: true)).Id;

        var receivable = await Account("1100", AccountType.Asset);
        var fixedAsset = await Account("1210", AccountType.Asset);
        var accumulated = await Account("1220", AccountType.Asset);
        var income = await Account("4000", AccountType.Revenue);
        var disposal = await Account("4910", AccountType.Revenue);
        var expense = await Account("5500", AccountType.Expense);
        var costCenter = await GetRequiredService<IRepository<CostCenter, Guid>>().InsertAsync(
            new CostCenter(Guid.NewGuid(), company.Id, $"Asset Sale CC {tag}"), autoSave: true);

        var companyCostCenter = await GetRequiredService<IRepository<CostCenter, Guid>>().InsertAsync(
            new CostCenter(Guid.NewGuid(), company.Id, $"Asset Sale Main CC {tag}"), autoSave: true);
        company.DefaultCostCenterId = companyCostCenter.Id;
        company.DefaultReceivableAccountId = receivable;
        company.DefaultIncomeAccountId = income;
        company.DisposalAccountId = disposal;
        await companies.UpdateAsync(company, autoSave: true);

        await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, "SI DR", "SalesInvoice", true,
            AccountSource.CustomerReceivable, AmountSource.GrandTotal) { SortOrder = 1 }, autoSave: true);
        await rules.InsertAsync(new AccountingRule(Guid.NewGuid(), company.Id, "SI CR", "SalesInvoice", false,
            AccountSource.ItemIncome, AmountSource.NetTotal) { SortOrder = 2 }, autoSave: true);

        var category = new AssetCategory(Guid.NewGuid(), $"Sold Machines {tag}");
        category.AddAccount(Guid.NewGuid(), company.Id, fixedAsset, accumulated, expense);
        await GetRequiredService<IRepository<AssetCategory, Guid>>().InsertAsync(category, autoSave: true);

        var customer = await GetRequiredService<IRepository<Customer, Guid>>().InsertAsync(
            new Customer(Guid.NewGuid(), company.Id, $"Asset Buyer {tag}"), autoSave: true);
        var assetItem = await items.InsertAsync(
            new Item(Guid.NewGuid(), company.Id, $"LATHE-{tag}", "Lathe", ItemType.FixedAsset), autoSave: true);
        var serviceItem = await items.InsertAsync(
            new Item(Guid.NewGuid(), company.Id, $"INSTALL-{tag}", "Installation", ItemType.Service), autoSave: true);

        var fixture = new Fixture(company.Id, customer.Id, assetItem.Id, serviceItem.Id, Guid.Empty, costCenter.Id,
            receivable, income, fixedAsset, accumulated, expense, disposal);
        return fixture with { AssetId = await CreateAssetAsync(fixture, category.Id, quantity) };
    }

    private async Task<Guid> CreateAssetAsync(Fixture f, Guid categoryId, int quantity = 1)
    {
        var asset = await _assets.CreateAsync(new CreateAssetDto
        {
            AssetName = "Lathe",
            CompanyId = f.CompanyId,
            AssetCategoryId = categoryId,
            ItemId = f.AssetItemId,
            CostCenterId = f.CostCenterId,
            PurchaseDate = new DateTime(2026, 1, 1),
            AvailableForUseDate = new DateTime(2026, 1, 1),
            PurchaseAmount = 1200m,
            AssetQuantity = quantity,
            CalculateDepreciation = true,
            UsefulLifeMonths = 12,
            FrequencyMonths = 1,
        });
        await _assets.SubmitAsync(asset.Id);
        return asset.Id;
    }

    private static CreateSalesInvoiceItemDto AssetRow(Fixture f, decimal price, decimal quantity = 1m) => new()
    {
        ItemId = f.AssetItemId, Description = "Used lathe", Quantity = quantity, UnitPrice = price, AssetId = f.AssetId,
    };

    private Task<SalesInvoiceDto> CreateAsync(Fixture f, params CreateSalesInvoiceItemDto[] rows) =>
        CreateAsync(f, _ => { }, rows);

    private Task<SalesInvoiceDto> CreateAsync(
        Fixture f, Action<CreateSalesInvoiceDto> configure, params CreateSalesInvoiceItemDto[] rows)
    {
        var input = new CreateSalesInvoiceDto
        {
            CompanyId = f.CompanyId, CustomerId = f.CustomerId, IssueDate = SaleDate,
            DueDate = SaleDate.AddDays(30), Items = rows.ToList(),
        };
        configure(input);
        return _invoices.CreateAsync(input);
    }

    private async Task<Guid> SubmitAndPostAsync(Guid invoiceId)
    {
        await _invoices.SubmitAsync(invoiceId);
        await _invoices.PostAsync(invoiceId);
        return invoiceId;
    }

    private async Task<Guid> ReturnAsync(Guid invoiceId)
    {
        var note = await GetRequiredService<IDocumentConversionAppService>().MakeSalesInvoiceReturnAsync(invoiceId);
        return await SubmitAndPostAsync(note.Id);
    }

    /// <summary>Debit less credit of an account over every posted journal of the company.</summary>
    private Task<decimal> BalanceAsync(Fixture f, Guid accountId) => WithUnitOfWorkAsync(async () =>
    {
        var query = await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines);
        var journals = query.Where(j => j.CompanyId == f.CompanyId && j.Status == DocumentStatus.Posted).ToList();
        journals.ShouldAllBe(j => j.Lines.Sum(l => l.IsDebit ? l.Amount : -l.Amount) == 0m);
        return journals.SelectMany(j => j.Lines).Where(l => l.AccountId == accountId)
            .Sum(l => l.IsDebit ? l.Amount : -l.Amount);
    });

    private async Task ShouldHaveBalancesAsync(
        Fixture f, decimal receivable, decimal income, decimal fixedAsset, decimal accumulated, decimal expense, decimal disposal)
    {
        var actual = new[]
        {
            await BalanceAsync(f, f.Receivable), await BalanceAsync(f, f.Income), await BalanceAsync(f, f.FixedAsset),
            await BalanceAsync(f, f.Accumulated), await BalanceAsync(f, f.Expense), await BalanceAsync(f, f.Disposal),
        };
        actual.ShouldBe(new[] { receivable, income, fixedAsset, accumulated, expense, disposal });
    }

    // The purchase was never posted here, so a sold asset leaves its cost on the credit side.
    private Task ShouldBeSoldAsync(Fixture f, decimal price) => ShouldHaveBalancesAsync(
        f, price, 0m, -1200m, 0m, DepreciationToSale, BookValueOnSale - price);

    private Task ShouldBeBackAsync(Fixture f) => ShouldHaveBalancesAsync(
        f, 0m, 0m, 0m, -RegularDepreciation, RegularDepreciation, 0m);

    private static async Task<string> RejectedAsync(Func<Task> action)
    {
        var ex = await Should.ThrowAsync<BusinessException>(action);
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        return ex.Data["detail"]?.ToString() ?? string.Empty;
    }

    [Fact]
    public async Task Sale_PostsDisposalInsteadOfIncome_AndCancelUndoesOnlyTheDisposal()
    {
        var f = await ArrangeAsync("A");
        var invoiceId = await SubmitAndPostAsync((await CreateAsync(f, AssetRow(f, 1000m))).Id);

        await ShouldBeSoldAsync(f, 1000m);
        var asset = await _assets.GetAsync(f.AssetId);
        asset.Status.ShouldBe(AssetStatus.Sold);
        asset.DisposalDate.ShouldBe(SaleDate);
        asset.ValueAfterDepreciation.ShouldBe(BookValueOnSale);
        var row = (await _invoices.GetAsync(invoiceId)).Items.Single();
        row.IsFixedAsset.ShouldBeTrue();
        row.AssetGrossValue.ShouldBe(1200m);
        row.AssetValueAfterDepreciation.ShouldBe(BookValueOnSale);
        row.AssetDisplayName.ShouldBe($"{asset.AssetNumber}: Lathe");
        await WithUnitOfWorkAsync(async () =>
        {
            var journal = (await GetRequiredService<IRepository<JournalEntry, Guid>>().WithDetailsAsync(j => j.Lines))
                .Single(j => j.ReferenceId == invoiceId);
            var disposalLines = journal.Lines.Where(l => l.AccountId != f.Receivable).ToList();
            disposalLines.Count.ShouldBe(3);
            disposalLines.ShouldAllBe(l => l.CostCenterId == f.CostCenterId && l.PartyId == null);
        });

        await _invoices.CancelAsync(invoiceId);

        await ShouldBeBackAsync(f);
        asset = await _assets.GetAsync(f.AssetId);
        asset.Status.ShouldBe(AssetStatus.PartiallyDepreciated);
        asset.DisposalDate.ShouldBeNull();
        asset.ValueAfterDepreciation.ShouldBe(1000m);
        asset.Schedule.ShouldNotContain(r => r.IsDisposalEntry);
        asset.Schedule.Count(r => r.IsBooked).ShouldBe(2);

        // An amended invoice keeps the asset and can sell it again.
        var amended = await _invoices.AmendAsync(invoiceId);
        amended.Items.Single().AssetId.ShouldBe(f.AssetId);
        await SubmitAndPostAsync((await CreateAsync(f, AssetRow(f, 900m))).Id);
        await ShouldBeSoldAsync(f, 900m);
    }

    [Fact]
    public async Task Return_TakesAssetBack_AndCancellingItSellsTheAssetAgain()
    {
        var f = await ArrangeAsync("B");
        var invoiceId = await SubmitAndPostAsync((await CreateAsync(f, AssetRow(f, 1000m))).Id);

        var returnId = await ReturnAsync(invoiceId);

        await ShouldBeBackAsync(f);
        var asset = await _assets.GetAsync(f.AssetId);
        asset.Status.ShouldBe(AssetStatus.PartiallyDepreciated);
        asset.ValueAfterDepreciation.ShouldBe(1000m);
        var returnRow = (await _invoices.GetAsync(returnId)).Items.Single();
        returnRow.AssetId.ShouldBe(f.AssetId);
        returnRow.AssetValueAfterDepreciation.ShouldBe(BookValueOnSale);
        // The returned invoice cannot be cancelled underneath its return.
        await Should.ThrowAsync<BusinessException>(() => _invoices.CancelAsync(invoiceId));

        await _invoices.CancelAsync(returnId);

        await ShouldBeSoldAsync(f, 1000m);
        asset = await _assets.GetAsync(f.AssetId);
        asset.Status.ShouldBe(AssetStatus.Sold);
        asset.DisposalDate.ShouldBe(SaleDate);
        asset.Schedule.Count(r => r.IsDisposalEntry).ShouldBe(1);

        await _invoices.CancelAsync(invoiceId);
        await ShouldBeBackAsync(f);
    }

    [Fact]
    public async Task CancelReturn_IsRejected_OnceDepreciationIsBookedAfterTheSale()
    {
        var f = await ArrangeAsync("C");
        var invoiceId = await SubmitAndPostAsync((await CreateAsync(f, AssetRow(f, 1000m))).Id);
        var returnId = await ReturnAsync(invoiceId);
        var adjustments = GetRequiredService<IAssetValueAdjustmentAppService>();
        var draft = await adjustments.CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = f.CompanyId, AssetId = f.AssetId, Date = new DateTime(2026, 5, 1),
            NewAssetValue = 500m, DifferenceAccountId = f.Expense,
        });
        await adjustments.SubmitAsync(draft.Id);

        (await RejectedAsync(() => _invoices.CancelAsync(returnId))).ShouldContain("after its sale date");

        (await _assets.GetAsync(f.AssetId)).Status.ShouldBe(AssetStatus.PartiallyDepreciated);
        (await BalanceAsync(f, f.Receivable)).ShouldBe(0m);
    }

    [Fact]
    public async Task MixedInvoice_KeepsIncomeForOtherRows_AndSharesTheDiscount()
    {
        var f = await ArrangeAsync("D");
        var created = await CreateAsync(f,
            i => { i.AdditionalDiscountPercentage = 10m; i.ApplyDiscountOn = "NetTotal"; },
            AssetRow(f, 600m),
            new CreateSalesInvoiceItemDto { ItemId = f.ServiceItemId, Description = "Installation", Quantity = 1, UnitPrice = 400m });
        var invoiceId = await SubmitAndPostAsync(created.Id);

        // The asset row nets 540, below its book value: a loss.
        await ShouldHaveBalancesAsync(f, 900m, -360m, -1200m, 0m, DepreciationToSale, BookValueOnSale - 540m);

        await ReturnAsync(invoiceId);
        await ShouldBeBackAsync(f);
    }

    [Fact]
    public async Task ForeignCurrencySale_ComparesCompanyCurrencyAmountWithBookValue()
    {
        var f = await ArrangeAsync("E");
        var created = await CreateAsync(f, AssetRow(f, 333.33m));
        await WithUnitOfWorkAsync(async () =>
        {
            var invoices = GetRequiredService<IRepository<SalesInvoice, Guid>>();
            var invoice = await invoices.GetAsync(created.Id);
            invoice.CurrencyCode = "USD";
            invoice.ExchangeRate = 4.4567m;
            await invoices.UpdateAsync(invoice, autoSave: true);
        });
        await SubmitAndPostAsync(created.Id);

        var receivable = await BalanceAsync(f, f.Receivable);
        receivable.ShouldBe(Math.Round(333.33m * 4.4567m, 4));
        await ShouldBeSoldAsync(f, receivable);
    }

    [Fact]
    public async Task Repost_UsesTheAssetValuesOfTheSale()
    {
        var f = await ArrangeAsync("F");
        var invoiceId = await SubmitAndPostAsync((await CreateAsync(f, AssetRow(f, 1000m))).Id);

        await WithUnitOfWorkAsync(async () =>
        {
            var assets = GetRequiredService<IRepository<Asset, Guid>>();
            var asset = await assets.GetAsync(f.AssetId);
            asset.AdditionalCost += 50m;
            await assets.UpdateAsync(asset, autoSave: true);
            var invoice = await GetRequiredService<IRepository<SalesInvoice, Guid>>().GetAsync(invoiceId);
            await GetRequiredService<GlRepostService>().RepostForVoucherAsync(f.CompanyId, "SalesInvoice", invoiceId, invoice);
        });

        await ShouldBeSoldAsync(f, 1000m);
    }

    [Fact]
    public async Task SellingPartOfTheQuantity_SplitsTheAsset()
    {
        var f = await ArrangeAsync("G", quantity: 4);
        await SubmitAndPostAsync((await CreateAsync(f, AssetRow(f, 400m))).Id);

        var sold = await _assets.GetAsync(f.AssetId);
        sold.Status.ShouldBe(AssetStatus.Sold);
        sold.AssetQuantity.ShouldBe(1);
        var kept = (await _assets.GetListAsync(new GetAssetListDto { CompanyId = f.CompanyId, OnlySellable = true })).Items.Single();
        kept.SplitFromAssetId.ShouldBe(f.AssetId);
        kept.AssetQuantity.ShouldBe(3);
        kept.ValueAfterDepreciation.ShouldBe(900m);
        // A quarter of the cost and of the depreciation: 50 regular and 12.10 up to the sale.
        await ShouldHaveBalancesAsync(f, 400m, 0m, -300m, 0m, 62.10m, 300m - 62.10m - 400m);
    }

    [Fact]
    public async Task Submit_IsRejected_WhenTheAssetCannotBeSold()
    {
        var f = await ArrangeAsync("H");
        Task Submit(Guid id) => _invoices.SubmitAsync(id);

        var noAsset = await CreateAsync(f,
            new CreateSalesInvoiceItemDto { ItemId = f.AssetItemId, Description = "Used lathe", Quantity = 1, UnitPrice = 1000m });
        (await RejectedAsync(() => Submit(noAsset.Id))).ShouldContain("must select an asset");

        var tooMany = await CreateAsync(f, AssetRow(f, 1000m, quantity: 2m));
        (await RejectedAsync(() => Submit(tooMany.Id))).ShouldContain("cannot exceed the asset quantity");

        var first = await CreateAsync(f, AssetRow(f, 1000m));
        var second = await CreateAsync(f, AssetRow(f, 1000m));
        await SubmitAndPostAsync(first.Id);
        (await RejectedAsync(() => Submit(second.Id))).ShouldContain("already Sold");

        await ReturnAsync(first.Id);
        var early = await CreateAsync(f, i => i.IssueDate = new DateTime(2026, 2, 10), AssetRow(f, 1000m));
        (await RejectedAsync(() => Submit(early.Id))).ShouldContain("last depreciation entry");

        // A credit note may only take back what its invoice sold.
        var otherSale = await SubmitAndPostAsync((await CreateAsync(f,
            new CreateSalesInvoiceItemDto { ItemId = f.ServiceItemId, Description = "Installation", Quantity = 1, UnitPrice = 50m })).Id);
        var wrongReturn = await CreateAsync(f,
            i => { i.IsReturn = true; i.ReturnAgainstId = otherSale; },
            new CreateSalesInvoiceItemDto { ItemId = f.ServiceItemId, Description = "Installation", Quantity = -1, UnitPrice = 50m, AssetId = null },
            AssetRow(f, 1000m, quantity: -1m));
        await Should.ThrowAsync<BusinessException>(() => Submit(wrongReturn.Id));

        await ShouldHaveBalancesAsync(f, 50m, -50m, 0m, -RegularDepreciation, RegularDepreciation, 0m);
    }

    [Fact]
    public async Task Submit_IsRejected_WithoutDisposalAccount_AndLeavesTheAssetUntouched()
    {
        var f = await ArrangeAsync("I");
        await WithUnitOfWorkAsync(async () =>
        {
            var companies = GetRequiredService<IRepository<Company, Guid>>();
            var company = await companies.GetAsync(f.CompanyId);
            company.DisposalAccountId = null;
            await companies.UpdateAsync(company, autoSave: true);
        });
        var invoice = await CreateAsync(f, AssetRow(f, BookValueOnSale));

        var ex = await Should.ThrowAsync<BusinessException>(() => _invoices.SubmitAsync(invoice.Id));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.AssetDisposalAccountMissing);
        (await _assets.GetAsync(f.AssetId)).Status.ShouldNotBe(AssetStatus.Sold);
        (await _invoices.GetAsync(invoice.Id)).Status.ShouldBe(nameof(DocumentStatus.Draft));
        (await BalanceAsync(f, f.Expense)).ShouldBe(0m);
    }

    [Fact]
    public async Task AssetPicker_ListsOnlySellableAssetsOfTheItem()
    {
        var f = await ArrangeAsync("J");
        async Task<long> CountAsync(Guid itemId) => (await _assets.GetListAsync(
            new GetAssetListDto { CompanyId = f.CompanyId, ItemId = itemId, OnlySellable = true })).TotalCount;

        (await CountAsync(f.AssetItemId)).ShouldBe(1);
        (await CountAsync(f.ServiceItemId)).ShouldBe(0);
        (await _assets.GetListAsync(new GetAssetListDto { CompanyId = f.CompanyId, Filter = "lATHE" })).TotalCount.ShouldBe(1);

        await SubmitAndPostAsync((await CreateAsync(f, AssetRow(f, 1000m))).Id);
        (await CountAsync(f.AssetItemId)).ShouldBe(0);
    }
}
