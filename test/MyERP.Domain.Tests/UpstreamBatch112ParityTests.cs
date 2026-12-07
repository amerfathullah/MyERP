using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.ObjectMapping;
using Volo.Abp.Settings;
using Volo.Abp.Users;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch112ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns((Guid?)null);
        var user = Substitute.For<ICurrentUser>();
        user.Id.Returns((Guid?)null);
        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync(Arg.Any<string>()).Returns((string?)null);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        lazy.LazyGetRequiredService<ICurrentUser>().Returns(user);
        lazy.LazyGetRequiredService<ISettingProvider>().Returns(settings);
        return lazy;
    }

    private static void RegisterMapper<TEntity, TDto>(IAbpLazyServiceProvider lazy, TDto dto)
    {
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<TEntity, TDto>(Arg.Any<TEntity>()).Returns(dto);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
    }

    [Fact]
    public async Task Account_UpdateAndDelete_RejectsCompanyDefaultAccount_Commit0cb85fdb61()
    {
        var companyId = Guid.NewGuid();
        var acctId = Guid.NewGuid();
        var account = new Account(acctId, companyId, "1200", "Debtors", AccountType.Asset) { IsActive = true, IsGroup = false };
        var company = new Company(companyId, "Acme Sdn Bhd") { DefaultReceivableAccountId = acctId };

        var acctRepo = Substitute.For<IRepository<Account, Guid>>();
        acctRepo.GetAsync(acctId).Returns(account);
        acctRepo.FindAsync(acctId).Returns(account);
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId).Returns(company);

        var svc = new AccountAppService(acctRepo, companyRepository: compRepo);

        // 1. Disabling company default account blocked
        var disableEx = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(acctId, new CreateUpdateAccountDto
        {
            CompanyId = companyId,
            AccountCode = "1200",
            AccountName = "Debtors",
            AccountType = AccountType.Asset,
            IsActive = false,
            IsGroup = false,
        }));
        disableEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (disableEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Default Receivable Account");

        // 2. Converting company default account to group blocked
        var groupEx = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(acctId, new CreateUpdateAccountDto
        {
            CompanyId = companyId,
            AccountCode = "1200",
            AccountName = "Debtors",
            AccountType = AccountType.Asset,
            IsActive = true,
            IsGroup = true,
        }));
        groupEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (groupEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("convert to group");

        // 3. Deleting company default account blocked
        var deleteEx = await Should.ThrowAsync<BusinessException>(() => svc.DeleteAsync(acctId));
        deleteEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (deleteEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("delete");
    }

    [Fact]
    public async Task Account_Update_RejectsConvertingAccountWithGlEntriesToGroup_Commit0cb85fdb61()
    {
        var companyId = Guid.NewGuid();
        var acctId = Guid.NewGuid();
        var account = new Account(acctId, companyId, "5100", "Office Supplies", AccountType.Expense) { IsActive = true, IsGroup = false };
        var company = new Company(companyId, "Acme Sdn Bhd");

        var je = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 12, 1));
        je.AddLine(acctId, 100m, isDebit: true, description: "Supplies");

        var acctRepo = Substitute.For<IRepository<Account, Guid>>();
        acctRepo.GetAsync(acctId).Returns(account);
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId).Returns(company);
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { je }.AsQueryable()));

        var svc = new AccountAppService(acctRepo, journalRepository: jeRepo, companyRepository: compRepo);

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(acctId, new CreateUpdateAccountDto
        {
            CompanyId = companyId,
            AccountCode = "5100",
            AccountName = "Office Supplies",
            AccountType = AccountType.Expense,
            IsActive = true,
            IsGroup = true,
        }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("General Ledger entries");
    }

    [Fact]
    public async Task CogsByItemGroup_GetReport_RunsWithoutCompanyFilter_Commitf0df0f94d0()
    {
        var comp1 = Guid.NewGuid();
        var comp2 = Guid.NewGuid();
        var wh1 = Guid.NewGuid();
        var wh2 = Guid.NewGuid();
        var igId = Guid.NewGuid();
        var item1Id = Guid.NewGuid();
        var item2Id = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 5);

        var ig = new ItemGroup(igId, "Components", isGroup: false);
        var item1 = new Item(item1Id, comp1, "CMP-1", "Resistor", ItemType.Goods) { ItemGroupId = igId };
        var item2 = new Item(item2Id, comp2, "CMP-2", "Capacitor", ItemType.Goods) { ItemGroupId = igId };
        var sle1 = new StockLedgerEntry(Guid.NewGuid(), comp1, item1Id, wh1, postingDate, -2m, 50m, 8m, 400m) { StockValueDifference = -100m };
        var sle2 = new StockLedgerEntry(Guid.NewGuid(), comp2, item2Id, wh2, postingDate, -4m, 25m, 6m, 150m) { StockValueDifference = -100m };

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle1, sle2 }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item1, item2 }.AsQueryable()));
        var igRepo = Substitute.For<IRepository<ItemGroup, Guid>>();
        igRepo.GetListAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<ItemGroup> { ig }));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();

        var svc = new CogsByItemGroupAppService(sleRepo, itemRepo, igRepo, compRepo);

        var report = await svc.GetReportAsync(new CogsByItemGroupFilterDto
        {
            CompanyId = Guid.Empty,
            FromDate = new DateTime(2026, 12, 1),
            ToDate = new DateTime(2026, 12, 31),
        });

        report.TotalCogsDebit.ShouldBe(200m);
        report.Rows.ShouldContain(r => r.ItemGroupId == igId && r.CogsDebit == 200m);
        await compRepo.DidNotReceive().FindAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SalesOrder_Update_RefreshesAddressesWhenCustomerChanges_Commita5cc569789()
    {
        var companyId = Guid.NewGuid();
        var cust1Id = Guid.NewGuid();
        var cust2Id = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var oldBillingId = Guid.NewGuid();
        var newBillingId = Guid.NewGuid();
        var newShippingId = Guid.NewGuid();
        var soId = Guid.NewGuid();

        var so = new SalesOrder(soId, companyId, cust1Id, "SO-112-1", new DateTime(2026, 12, 1))
        {
            BillingAddressId = oldBillingId,
            ShippingAddressId = oldBillingId,
        };
        so.AddItem(itemId, "Motor", 1m, 200m, 0m);

        var cust2 = new Customer(cust2Id, companyId, "Beta Corp") { IsActive = true };
        var item = new Item(itemId, companyId, "MTR-112", "Motor", ItemType.Goods) { IsActive = true };
        var newBillingAddr = new Address(newBillingId, "Beta HQ", "Customer", cust2Id, "1 Jalan Beta", "Kuala Lumpur") { IsPrimaryAddress = true, IsDisabled = false };
        var newShippingAddr = new Address(newShippingId, "Beta Warehouse", "Customer", cust2Id, "2 Jalan Gudang", "Shah Alam") { IsShippingAddress = true, IsDisabled = false };

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetAsync(soId).Returns(so);
        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetAsync(cust2Id).Returns(cust2);
        custRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Customer, bool>>>()).Returns(new List<Customer> { cust2 });
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Item, bool>>>()).Returns(new List<Item> { item });
        var addrRepo = Substitute.For<IRepository<Address, Guid>>();
        addrRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { newBillingAddr, newShippingAddr }.AsQueryable()));
        var termsRepo = Substitute.For<IRepository<TermsAndConditions, Guid>>();
        var compRepo = Substitute.For<IRepository<Company, Guid>>();

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<CompanyRestrictionEntry>().AsQueryable()));
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo, itemRepo, custRepo,
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var partyDefaults = new PartyDefaultsService(addrRepo);
        var lazy = BuildLazy();
        RegisterMapper<SalesOrder, SalesOrderDto>(lazy, new SalesOrderDto());
        lazy.LazyGetRequiredService<PartyValidationService>().Returns(new PartyValidationService());
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<TermsResolutionService>().Returns(new TermsResolutionService(termsRepo, compRepo));
        lazy.LazyGetRequiredService<TransactionValidationService>().Returns(new TransactionValidationService(null!, null!));
        lazy.LazyGetService<PartyDefaultsService>().Returns(partyDefaults);

        var svc = new SalesOrderAppService(
            soRepo,
            custRepo,
            Substitute.For<IDocumentNumberGenerator>(),
            null!, null!, null!,
            new ItemTransactionValidationService(itemRepo),
            null!, null!)
        { LazyServiceProvider = lazy };

        await svc.UpdateAsync(soId, new CreateSalesOrderDto
        {
            CompanyId = companyId,
            CustomerId = cust2Id,
            OrderDate = new DateTime(2026, 12, 1),
            CurrencyCode = "MYR",
            Items = new List<CreateSalesOrderItemDto>
            {
                new() { ItemId = itemId, Description = "Motor", Quantity = 1m, UnitPrice = 200m, TaxAmount = 0m, Uom = "Unit" },
            },
        });

        so.CustomerId.ShouldBe(cust2Id);
        so.BillingAddressId.ShouldBe(newBillingId);
        so.ShippingAddressId.ShouldBe(newShippingId);
    }
}
