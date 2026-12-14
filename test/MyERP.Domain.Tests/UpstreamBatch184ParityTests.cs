using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.HumanResources;
using MyERP.HumanResources.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 184):
/// - StockEntryAppService: reject group Cost Center, group Expense Account, and group Warehouse (#70547).
/// - ItemAppService: reject group/foreign DefaultWarehouseId and group/foreign default GL accounts.
/// - BrandAppService: reject group DefaultWarehouseId and group default GL accounts.
/// - ExpenseClaimAppService: reject cross-company EmployeeId.
/// - PosClosingAppService: reject cross-company PosProfileId and PosOpeningEntryId.
/// </summary>
public class UpstreamBatch184ParityTests
{
    [DisableConventionalRegistration]
    private sealed class TestableItemAppService : ItemAppService
    {
        public TestableItemAppService(IRepository<Item, Guid> repository) : base(repository) { }
        protected override Task CheckPolicyAsync(string? policyName) => Task.CompletedTask;
    }

    private static IAbpLazyServiceProvider CreateBaseLazyProvider()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var tenant = Substitute.For<ICurrentTenant>();

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<ICurrentTenant>().Returns(tenant);
        lazy.LazyGetService<ICurrentTenant>(Arg.Any<Func<IServiceProvider, object>>()).Returns(tenant);
        return lazy;
    }

    [Fact]
    public async Task StockEntryCreate_RejectsGroupCostCenterGroupExpenseAccountAndGroupWarehouse()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();

        var stockItem = new Item(itemId, companyId, "ITEM-1", "Bolt", ItemType.Goods) { MaintainStock = true, IsActive = true };
        var groupCc = new CostCenter(groupCcId, companyId, "All Cost Centers", isGroup: true);
        var groupAcc = new Account(groupAccId, companyId, "5000", "Expenses Group", AccountType.Expense) { IsGroup = true };
        var groupWh = new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true };

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(new[] { stockItem }.AsQueryable());
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Item> { stockItem });

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetListAsync(Arg.Any<Expression<Func<CostCenter, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<CostCenter> { groupCc });

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Account> { groupAcc });

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(Arg.Any<Expression<Func<Warehouse, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Warehouse> { groupWh });

        var itemValidation = new ItemTransactionValidationService(itemRepo);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accRepo);
        lazy.LazyGetRequiredService<IRepository<Warehouse, Guid>>().Returns(whRepo);

        var service = new StockEntryAppService(
            Substitute.For<IRepository<StockEntry, Guid>>(),
            Substitute.For<IRepository<DocumentActivityLog, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = lazy,
        };

        var exCc = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateStockEntryDto
        {
            CompanyId = companyId,
            EntryType = StockEntryType.MaterialReceipt,
            PostingDate = new DateTime(2026, 6, 15),
            CostCenterId = groupCcId,
            Items = [new CreateStockEntryItemDto { ItemId = itemId, Quantity = 5m }],
        }));
        exCc.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var exAcc = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateStockEntryDto
        {
            CompanyId = companyId,
            EntryType = StockEntryType.MaterialReceipt,
            PostingDate = new DateTime(2026, 6, 15),
            Items = [new CreateStockEntryItemDto { ItemId = itemId, Quantity = 5m, ExpenseAccountId = groupAccId }],
        }));
        exAcc.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exWh = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateStockEntryDto
        {
            CompanyId = companyId,
            EntryType = StockEntryType.MaterialReceipt,
            PostingDate = new DateTime(2026, 6, 15),
            Items = [new CreateStockEntryItemDto { ItemId = itemId, Quantity = 5m, TargetWarehouseId = groupWhId }],
        }));
        exWh.Code.ShouldBe(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock);
    }

    [Fact]
    public async Task ItemCreate_RejectsGroupWarehouseAndGroupOrForeignAccounts()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();

        var groupWh = new Warehouse(groupWhId, companyA, "All Warehouses") { IsGroup = true };
        var groupAcc = new Account(groupAccId, companyA, "4000", "Sales Group", AccountType.Revenue) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "5001", "Foreign COGS", AccountType.Expense);

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accRepo);

        var service = new TestableItemAppService(Substitute.For<IRepository<Item, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exWh = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateItemDto
        {
            CompanyId = companyA,
            ItemCode = "ITM-1",
            ItemName = "Widget",
            Uom = "Nos",
            DefaultWarehouseId = groupWhId,
        }));
        exWh.Code.ShouldBe(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock);

        var exGroupAcc = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateItemDto
        {
            CompanyId = companyA,
            ItemCode = "ITM-2",
            ItemName = "Widget 2",
            Uom = "Nos",
            DefaultIncomeAccountId = groupAccId,
        }));
        exGroupAcc.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeignAcc = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateItemDto
        {
            CompanyId = companyA,
            ItemCode = "ITM-3",
            ItemName = "Widget 3",
            Uom = "Nos",
            DefaultExpenseAccountId = foreignAccId,
        }));
        exForeignAcc.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task BrandCreateAndUpdate_RejectsGroupWarehouseAndGroupAccounts()
    {
        var companyId = Guid.NewGuid();
        var groupWhId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();

        var groupWh = new Warehouse(groupWhId, companyId, "All Warehouses") { IsGroup = true };
        var groupAcc = new Account(groupAccId, companyId, "4000", "Revenue Group", AccountType.Revenue) { IsGroup = true };

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.FindAsync(groupWhId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupWh);

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        accRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Warehouse, Guid>>().Returns(whRepo);
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accRepo);

        var service = new BrandAppService(Substitute.For<IRepository<Brand, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exWh = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateBrandDto
        {
            Name = "Acme",
            DefaultWarehouseId = groupWhId,
        }));
        exWh.Code.ShouldBe(MyERPDomainErrorCodes.GroupWarehouseCannotReceiveStock);

        var exAcc = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(Guid.NewGuid(), new CreateUpdateBrandDto
        {
            Name = "Acme",
            DefaultIncomeAccountId = groupAccId,
        }));
        exAcc.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task ExpenseClaimCreate_RejectsForeignCompanyEmployee()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var empId = Guid.NewGuid();

        var foreignEmployee = new Employee(empId, companyB, "EMP-B-01", "Ali");
        var empRepo = Substitute.For<IRepository<Employee, Guid>>();
        empRepo.FindAsync(empId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignEmployee);

        var service = new ExpenseClaimAppService(
            Substitute.For<IRepository<ExpenseClaim, Guid>>(),
            empRepo);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateExpenseClaimDto
        {
            CompanyId = companyA,
            EmployeeId = empId,
            PostingDate = new DateTime(2026, 6, 15),
            Expenses = [new CreateExpenseDetailDto { ExpenseDate = new DateTime(2026, 6, 14), Description = "Travel", Amount = 120m }],
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task PosClosingCreate_RejectsForeignCompanyProfileAndOpening()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var foreignProfileId = Guid.NewGuid();
        var foreignOpeningId = Guid.NewGuid();

        var foreignProfile = new PosProfile(foreignProfileId, companyB, "Branch B POS", Guid.NewGuid());
        var foreignOpening = new PosOpeningEntry(foreignOpeningId, companyB, foreignProfileId, Guid.NewGuid());

        var profileRepo = Substitute.For<IRepository<PosProfile, Guid>>();
        profileRepo.FindAsync(foreignProfileId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignProfile);

        var openingRepo = Substitute.For<IRepository<PosOpeningEntry, Guid>>();
        openingRepo.FindAsync(foreignOpeningId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignOpening);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<PosProfile, Guid>>().Returns(profileRepo);
        lazy.LazyGetService<IRepository<PosOpeningEntry, Guid>>().Returns(openingRepo);

        var service = new PosClosingAppService(
            Substitute.For<IRepository<PosClosingEntry, Guid>>(),
            null!,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>())
        {
            LazyServiceProvider = lazy,
        };

        var exProfile = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePosClosingDto
        {
            CompanyId = companyA,
            PosProfileId = foreignProfileId,
            UserId = Guid.NewGuid(),
        }));
        exProfile.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var exOpening = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePosClosingDto
        {
            CompanyId = companyA,
            PosProfileId = Guid.NewGuid(),
            PosOpeningEntryId = foreignOpeningId,
            UserId = Guid.NewGuid(),
        }));
        exOpening.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
