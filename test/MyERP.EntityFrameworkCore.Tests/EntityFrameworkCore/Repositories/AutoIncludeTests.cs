using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Shared;
using MyERP.Tax;
using MyERP.Tax.Entities;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.EntityFrameworkCore;
using Xunit;

namespace MyERP.EntityFrameworkCore.Repositories;

/// <summary>
/// Tests that verify AutoInclude() is correctly configured on parent-child relationships.
/// These catch the silent runtime bug where GetAsync returns entities with empty Items collections.
/// </summary>
[Collection(MyERPTestConsts.CollectionDefinitionName)]
public class AutoIncludeTests : MyERPEntityFrameworkCoreTestBase
{
    private readonly IRepository<SalesOrder, Guid> _soRepo;
    private readonly IRepository<PurchaseOrder, Guid> _poRepo;
    private readonly IRepository<JournalEntry, Guid> _jeRepo;
    private readonly IRepository<Company, Guid> _companyRepo;
    private readonly IRepository<Customer, Guid> _customerRepo;
    private readonly IRepository<Supplier, Guid> _supplierRepo;
    private readonly IRepository<Account, Guid> _accountRepo;
    private readonly IRepository<Item, Guid> _itemRepo;
    private readonly IRepository<Warehouse, Guid> _warehouseRepo;

    public AutoIncludeTests()
    {
        _soRepo = GetRequiredService<IRepository<SalesOrder, Guid>>();
        _poRepo = GetRequiredService<IRepository<PurchaseOrder, Guid>>();
        _jeRepo = GetRequiredService<IRepository<JournalEntry, Guid>>();
        _companyRepo = GetRequiredService<IRepository<Company, Guid>>();
        _customerRepo = GetRequiredService<IRepository<Customer, Guid>>();
        _supplierRepo = GetRequiredService<IRepository<Supplier, Guid>>();
        _accountRepo = GetRequiredService<IRepository<Account, Guid>>();
        _itemRepo = GetRequiredService<IRepository<Item, Guid>>();
        _warehouseRepo = GetRequiredService<IRepository<Warehouse, Guid>>();
    }

    [Fact]
    public async Task SalesOrder_GetAsync_Should_Include_Items()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = new Company(Guid.NewGuid(), "Test");
            await _companyRepo.InsertAsync(company, autoSave: true);
            var customer = new Customer(Guid.NewGuid(), company.Id, "Cust");
            await _customerRepo.InsertAsync(customer, autoSave: true);

            var so = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-001", DateTime.Today);
            so.AddItem(Guid.NewGuid(), "Widget", 5, 100, 0);
            so.AddItem(Guid.NewGuid(), "Gadget", 2, 250, 0);
            await _soRepo.InsertAsync(so, autoSave: true);

            // Retrieve using standard GetAsync — AutoInclude should load Items
            var loaded = await _soRepo.GetAsync(so.Id);
            loaded.Items.ShouldNotBeNull();
            loaded.Items.Count.ShouldBe(2);
            loaded.Items.First().Description.ShouldBe("Widget");
        });
    }

    [Fact]
    public async Task PurchaseOrder_GetAsync_Should_Include_Items()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = new Company(Guid.NewGuid(), "Test");
            await _companyRepo.InsertAsync(company, autoSave: true);
            var supplier = new Supplier(Guid.NewGuid(), company.Id, "Vendor");
            await _supplierRepo.InsertAsync(supplier, autoSave: true);

            var po = new PurchaseOrder(Guid.NewGuid(), company.Id, supplier.Id, "PO-001", DateTime.Today);
            po.AddItem(Guid.NewGuid(), "Raw Material A", 100, 10, 0);
            await _poRepo.InsertAsync(po, autoSave: true);

            var loaded = await _poRepo.GetAsync(po.Id);
            loaded.Items.ShouldNotBeNull();
            loaded.Items.Count.ShouldBe(1);
            loaded.Items.First().Quantity.ShouldBe(100);
        });
    }

    [Fact]
    public async Task JournalEntry_GetAsync_Should_Include_Lines()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = new Company(Guid.NewGuid(), "Test");
            await _companyRepo.InsertAsync(company, autoSave: true);

            var fy = new FiscalYear(Guid.NewGuid(), company.Id, "FY2026",
                new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
            await GetRequiredService<IRepository<FiscalYear, Guid>>().InsertAsync(fy, autoSave: true);

            var receivableAcct = new Account(Guid.NewGuid(), company.Id, "1130", "AR", AccountType.Asset);
            var revenueAcct = new Account(Guid.NewGuid(), company.Id, "4100", "Revenue", AccountType.Revenue);
            await _accountRepo.InsertAsync(receivableAcct, autoSave: true);
            await _accountRepo.InsertAsync(revenueAcct, autoSave: true);

            var je = new JournalEntry(Guid.NewGuid(), company.Id, fy.Id, DateTime.Today);
            je.AddLine(receivableAcct.Id, 1000m, true, "AR - Invoice");
            je.AddLine(revenueAcct.Id, 1000m, false, "Revenue");
            await _jeRepo.InsertAsync(je, autoSave: true);

            var loaded = await _jeRepo.GetAsync(je.Id);
            loaded.Lines.ShouldNotBeNull();
            loaded.Lines.Count.ShouldBe(2);
            loaded.Lines.Sum(l => l.IsDebit ? l.Amount : -l.Amount).ShouldBe(0); // Balanced
        });
    }

    [Fact]
    public async Task SalesOrder_GetListAsync_Should_Include_Items()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = new Company(Guid.NewGuid(), "Test");
            await _companyRepo.InsertAsync(company, autoSave: true);
            var customer = new Customer(Guid.NewGuid(), company.Id, "Cust");
            await _customerRepo.InsertAsync(customer, autoSave: true);

            var so1 = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-A01", DateTime.Today);
            so1.AddItem(Guid.NewGuid(), "Item 1", 1, 100, 0);
            var so2 = new SalesOrder(Guid.NewGuid(), company.Id, customer.Id, "SO-A02", DateTime.Today);
            so2.AddItem(Guid.NewGuid(), "Item 2", 2, 200, 0);
            so2.AddItem(Guid.NewGuid(), "Item 3", 3, 300, 0);
            await _soRepo.InsertAsync(so1, autoSave: true);
            await _soRepo.InsertAsync(so2, autoSave: true);

            var list = await _soRepo.GetListAsync();
            list.ShouldNotBeNull();
            // AutoInclude ensures Items are loaded even in GetListAsync
            list.All(s => s.Items != null && s.Items.Count > 0).ShouldBeTrue();
        });
    }

    [Fact]
    public async Task Item_GetAsync_Should_Include_Suppliers_CustomerDetails_And_Reorders()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var company = new Company(Guid.NewGuid(), "Test");
            await _companyRepo.InsertAsync(company, autoSave: true);
            var supplier = new Supplier(Guid.NewGuid(), company.Id, "Vendor");
            await _supplierRepo.InsertAsync(supplier, autoSave: true);
            var customer = new Customer(Guid.NewGuid(), company.Id, "Cust");
            await _customerRepo.InsertAsync(customer, autoSave: true);
            var warehouse = new Warehouse(Guid.NewGuid(), company.Id, "Main Store");
            await _warehouseRepo.InsertAsync(warehouse, autoSave: true);

            var item = new Item(Guid.NewGuid(), company.Id, "ITEM-AI-01", "AutoInclude Item", Inventory.ItemType.Goods);
            item.Suppliers.Add(new ItemSupplier(Guid.NewGuid(), item.Id, supplier.Id, "SUP-PN-1"));
            item.CustomerDetails.Add(new ItemCustomerDetail(Guid.NewGuid(), item.Id, customer.Id, "CUST-REF-1"));
            item.Reorders.Add(new ItemReorder(
                Guid.NewGuid(), item.Id, warehouse.Id, 10, 50, MaterialRequestType.Purchase));
            await _itemRepo.InsertAsync(item, autoSave: true);

            var loaded = await _itemRepo.GetAsync(item.Id);
            loaded.Suppliers.ShouldNotBeNull();
            loaded.Suppliers.Count.ShouldBe(1);
            loaded.CustomerDetails.ShouldNotBeNull();
            loaded.CustomerDetails.Count.ShouldBe(1);
            loaded.Reorders.ShouldNotBeNull();
            loaded.Reorders.Count.ShouldBe(1);
            loaded.Reorders.First().WarehouseReorderLevel.ShouldBe(10);
        });
    }

    [Fact]
    public async Task All_MyERP_Collection_Navigations_Should_Be_AutoIncluded()
    {
        await WithUnitOfWorkAsync(async () =>
        {
            var dbContextProvider = GetRequiredService<IDbContextProvider<MyERPDbContext>>();
            var dbContext = await dbContextProvider.GetDbContextAsync();

            var missing = dbContext.Model.GetEntityTypes()
                .Where(et => et.ClrType.Namespace?.StartsWith("MyERP.", StringComparison.Ordinal) == true)
                .SelectMany(et => et.GetNavigations()
                    .Where(n => n.IsCollection && !n.IsEagerLoaded)
                    .Select(n => $"{et.ClrType.Name}.{n.Name}"))
                .OrderBy(x => x)
                .ToList();

            missing.ShouldBeEmpty($"Unconfigured AutoInclude collection navigations: {string.Join(", ", missing)}");
        });
    }

    [Fact]
    public async Task JournalEntryTemplate_GetAsync_InFreshUow_Should_Include_Lines()
    {
        Guid templateId = Guid.Empty;
        await WithUnitOfWorkAsync(async () =>
        {
            var company = new Company(Guid.NewGuid(), "JET Co");
            await _companyRepo.InsertAsync(company, autoSave: true);
            var account = new Account(Guid.NewGuid(), company.Id, "5100-JET", "Rent Expense", AccountType.Expense);
            await _accountRepo.InsertAsync(account, autoSave: true);

            var template = new JournalEntryTemplate(Guid.NewGuid(), company.Id, "Monthly Rent");
            template.AddLine(account.Id, true, 1500m, null, "Office rent");
            await GetRequiredService<IRepository<JournalEntryTemplate, Guid>>().InsertAsync(template, autoSave: true);
            templateId = template.Id;
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var repo = GetRequiredService<IRepository<JournalEntryTemplate, Guid>>();
            var loaded = await repo.GetAsync(templateId);
            loaded.Lines.Count.ShouldBe(1);
            loaded.Lines[0].DefaultAmount.ShouldBe(1500m);
        });
    }

    [Fact]
    public async Task TaxChargesTemplate_GetAsync_InFreshUow_Should_Include_Rows()
    {
        Guid templateId = Guid.Empty;
        await WithUnitOfWorkAsync(async () =>
        {
            var company = new Company(Guid.NewGuid(), "TCT Co");
            await _companyRepo.InsertAsync(company, autoSave: true);

            var template = new TaxChargesTemplate(Guid.NewGuid(), company.Id, "SST 6%", TaxTemplateType.Selling);
            template.AddRow(new TaxChargesTemplateRow(Guid.NewGuid(), template.Id, "On Net Total", 6m, null, "SST 6%"));
            await GetRequiredService<IRepository<TaxChargesTemplate, Guid>>().InsertAsync(template, autoSave: true);
            templateId = template.Id;
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var repo = GetRequiredService<IRepository<TaxChargesTemplate, Guid>>();
            var loaded = await repo.GetAsync(templateId);
            loaded.Rows.Count.ShouldBe(1);
            loaded.Rows[0].Rate.ShouldBe(6m);
        });
    }

    [Fact]
    public async Task Item_GetAsync_InFreshUow_Should_Include_VariantAttributes_And_Detect_Duplicate_Variant()
    {
        Guid templateId = Guid.Empty;
        Guid variantId = Guid.Empty;
        Guid attrId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var company = new Company(Guid.NewGuid(), "Variant Co");
            await _companyRepo.InsertAsync(company, autoSave: true);

            var attr = new ItemAttribute(Guid.NewGuid(), "Color-AI");
            attr.AddValue("Red", "RED");
            await GetRequiredService<IRepository<ItemAttribute, Guid>>().InsertAsync(attr, autoSave: true);
            attrId = attr.Id;

            var template = new Item(Guid.NewGuid(), company.Id, "SHIRT-TPL", "Shirt Template", Inventory.ItemType.Goods)
            {
                HasVariants = true,
            };
            await _itemRepo.InsertAsync(template, autoSave: true);
            templateId = template.Id;

            var variant = new Item(Guid.NewGuid(), company.Id, "SHIRT-RED", "Shirt Red", Inventory.ItemType.Goods)
            {
                VariantOfId = template.Id,
            };
            variant.VariantAttributes.Add(new ItemVariantAttribute(Guid.NewGuid(), variant.Id, attr.Id, "Red"));
            await _itemRepo.InsertAsync(variant, autoSave: true);
            variantId = variant.Id;
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var loaded = await _itemRepo.GetAsync(variantId);
            loaded.VariantAttributes.Count.ShouldBe(1);
            loaded.VariantAttributes.First().AttributeValue.ShouldBe("Red");

            var variantService = GetRequiredService<ItemVariantService>();
            var existing = await variantService.FindExistingVariantAsync(
                templateId,
                new List<VariantAttributeInput> { new() { AttributeId = attrId, Value = "Red" } });
            existing.ShouldNotBeNull();
            existing!.Id.ShouldBe(variantId);
        });
    }

    [Fact]
    public async Task AssetCategory_GetAsync_InFreshUow_Should_Include_Accounts_And_Resolve_Depreciation_Accounts()
    {
        Guid companyId = Guid.Empty;
        Guid categoryId = Guid.Empty;
        Guid expAcctId = Guid.Empty;
        Guid accumAcctId = Guid.Empty;

        await WithUnitOfWorkAsync(async () =>
        {
            var company = new Company(Guid.NewGuid(), "Cat AI Co");
            await _companyRepo.InsertAsync(company, autoSave: true);
            companyId = company.Id;

            var faAcct = new Account(Guid.NewGuid(), company.Id, "1500-AI", "Fixed Asset", AccountType.Asset);
            var expAcct = new Account(Guid.NewGuid(), company.Id, "5200-AI", "Dep Expense", AccountType.Expense);
            var accumAcct = new Account(Guid.NewGuid(), company.Id, "1590-AI", "Accum Dep", AccountType.Asset);
            await _accountRepo.InsertAsync(faAcct, autoSave: true);
            await _accountRepo.InsertAsync(expAcct, autoSave: true);
            await _accountRepo.InsertAsync(accumAcct, autoSave: true);
            expAcctId = expAcct.Id;
            accumAcctId = accumAcct.Id;

            var category = new AssetCategory(Guid.NewGuid(), "Vehicles-AI");
            category.AddAccount(Guid.NewGuid(), company.Id, faAcct.Id, accumAcct.Id, expAcct.Id);
            await GetRequiredService<IRepository<AssetCategory, Guid>>().InsertAsync(category, autoSave: true);
            categoryId = category.Id;
        });

        await WithUnitOfWorkAsync(async () =>
        {
            var catRepo = GetRequiredService<IRepository<AssetCategory, Guid>>();
            var loaded = await catRepo.GetAsync(categoryId);
            loaded.Accounts.Count.ShouldBe(1);

            var lifecycle = GetRequiredService<AssetLifecycleManager>();
            var (depExp, accumDep) = await lifecycle.ResolveDepreciationAccountsAsync(categoryId, companyId);
            depExp.ShouldBe(expAcctId);
            accumDep.ShouldBe(accumAcctId);
        });
    }
}
