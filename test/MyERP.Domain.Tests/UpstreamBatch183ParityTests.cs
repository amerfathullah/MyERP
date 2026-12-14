using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.HumanResources;
using MyERP.HumanResources.Entities;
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
using Volo.Abp.Linq;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 183):
/// - Reject group GL accounts (and foreign-company accounts where missing) in
///   AssetValueAdjustmentAppService, SalaryComponentAppService,
///   LoyaltyProgramAppService, DunningAppService, and LandedCostVoucherAppService.
/// </summary>
public class UpstreamBatch183ParityTests
{
    private static CompanyRestrictionValidationService CreateEmptyCompanyRestriction()
    {
        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        var warehouseRepo = Substitute.For<IRepository<Warehouse, Guid>>();

        restrictionRepo.GetQueryableAsync().Returns(Array.Empty<CompanyRestrictionEntry>().AsQueryable());
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());
        customerRepo.GetQueryableAsync().Returns(Array.Empty<Customer>().AsQueryable());
        supplierRepo.GetQueryableAsync().Returns(Array.Empty<Supplier>().AsQueryable());
        accountRepo.GetQueryableAsync().Returns(Array.Empty<Account>().AsQueryable());
        warehouseRepo.GetQueryableAsync().Returns(Array.Empty<Warehouse>().AsQueryable());

        return new CompanyRestrictionValidationService(
            restrictionRepo, itemRepo, customerRepo, supplierRepo, accountRepo, warehouseRepo);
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
    public async Task AssetValueAdjustmentCreate_RejectsGroupAndForeignDifferenceAccount()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();

        var asset = new Asset(assetId, companyA, "AS-183", "CNC Lathe", new DateTime(2026, 1, 1), 50000m)
        {
            CalculateDepreciation = false,
        };
        asset.Submit();

        var groupAcc = new Account(groupAccId, companyA, "5200", "Depreciation Group", AccountType.Expense) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "5201", "Foreign Adj", AccountType.Expense);

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        assetRepo.WithDetailsAsync(Arg.Any<Expression<Func<Asset, object>>[]>())
            .Returns(new[] { asset }.AsQueryable());

        var executer = Substitute.For<IAsyncQueryableExecuter>();
        executer.FirstOrDefaultAsync(
                Arg.Any<IQueryable<Asset>>(),
                Arg.Any<Expression<Func<Asset, bool>>>(),
                Arg.Any<CancellationToken>())
            .Returns(asset);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IAsyncQueryableExecuter>().Returns(executer);
        lazy.LazyGetService<IAsyncQueryableExecuter>(Arg.Any<Func<IServiceProvider, object>>()).Returns(executer);
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new AssetValueAdjustmentAppService(
            Substitute.For<IRepository<AssetValueAdjustment, Guid>>(),
            assetRepo,
            Substitute.For<IRepository<AssetActivity, Guid>>(),
            new AssetValueAdjustmentMapper(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = companyA,
            AssetId = assetId,
            Date = new DateTime(2026, 6, 15),
            CurrentAssetValue = 50000m,
            NewAssetValue = 45000m,
            DifferenceAccountId = groupAccId,
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateAssetValueAdjustmentDto
        {
            CompanyId = companyA,
            AssetId = assetId,
            Date = new DateTime(2026, 6, 15),
            CurrentAssetValue = 50000m,
            NewAssetValue = 45000m,
            DifferenceAccountId = foreignAccId,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task SalaryComponentCreateAndUpdate_RejectsGroupDefaultAccount()
    {
        var companyId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var componentId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyId, "5100", "Payroll Expenses Group", AccountType.Expense) { IsGroup = true };
        var existing = new SalaryComponent(componentId, "Basic", SalaryComponentType.Earning);

        var repo = Substitute.For<IRepository<SalaryComponent, Guid>>();
        repo.GetAsync(componentId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(existing);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new SalaryComponentAppService(repo)
        {
            LazyServiceProvider = lazy,
        };

        var exCreate = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateSalaryComponentDto
        {
            Name = "Basic Pay",
            Abbreviation = "B",
            ComponentType = (int)SalaryComponentType.Earning,
            DefaultAccountId = groupAccId,
        }));
        exCreate.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exUpdate = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(componentId, new CreateUpdateSalaryComponentDto
        {
            Name = "Basic Pay",
            Abbreviation = "B",
            ComponentType = (int)SalaryComponentType.Earning,
            DefaultAccountId = groupAccId,
        }));
        exUpdate.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task LoyaltyProgramCreate_RejectsGroupAndForeignExpenseAccount()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyA, "5300", "Marketing Group", AccountType.Expense) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "5301", "Foreign Loyalty Exp", AccountType.Expense);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new LoyaltyProgramAppService(
            Substitute.For<IRepository<LoyaltyProgram, Guid>>(),
            Substitute.For<IRepository<LoyaltyPointEntry, Guid>>(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = companyA,
            Name = "Gold Club",
            ConversionFactor = 0.01m,
            ExpiryDurationDays = 365,
            ExpenseAccountId = groupAccId,
            Tiers = [new LoyaltyProgramTierDto { TierName = "Silver", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 1m }],
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateLoyaltyProgramDto
        {
            CompanyId = companyA,
            Name = "Gold Club",
            ConversionFactor = 0.01m,
            ExpiryDurationDays = 365,
            ExpenseAccountId = foreignAccId,
            Tiers = [new LoyaltyProgramTierDto { TierName = "Silver", MinSpent = 0m, CollectionFactor = 1m, RedemptionFactor = 1m }],
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task DunningCreate_RejectsGroupAndForeignIncomeAccount()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyA, "4200", "Indirect Income Group", AccountType.Revenue) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "4201", "Foreign Dunning Fee", AccountType.Revenue);

        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        dunningRepo.GetQueryableAsync().Returns(Array.Empty<Dunning>().AsQueryable());

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);

        var companyRestriction = CreateEmptyCompanyRestriction();
        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new DunningAppService(dunningRepo, new DunningManager(dunningRepo))
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateDunningDto
        {
            CompanyId = companyA,
            CustomerId = Guid.NewGuid(),
            PostingDate = new DateTime(2026, 6, 15),
            DunningFee = 50m,
            IncomeAccountId = groupAccId,
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateDunningDto
        {
            CompanyId = companyA,
            CustomerId = Guid.NewGuid(),
            PostingDate = new DateTime(2026, 6, 15),
            DunningFee = 50m,
            IncomeAccountId = foreignAccId,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task LandedCostVoucherCreate_RejectsGroupExpenseAccount()
    {
        var companyId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();

        var receipt = new PurchaseReceipt(receiptId, companyId, Guid.NewGuid(), Guid.NewGuid(), "PR-183", new DateTime(2026, 6, 10));
        receipt.AddItem(itemId, "Steel Coil", 10m, 100m, 0m);
        receipt.Submit();

        var groupAcc = new Account(groupAccId, companyId, "5400", "Direct Expenses Group", AccountType.Expense) { IsGroup = true };

        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetAsync(receiptId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(receipt);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { groupAcc }.AsQueryable());

        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        numberGen.GenerateAsync("LCV", companyId).Returns("LCV-0001");

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());
        itemRepo.GetListAsync(
                Arg.Any<Expression<Func<Item, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<Item>());
        var itemValidation = new ItemTransactionValidationService(itemRepo);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new LandedCostVoucherAppService(
            Substitute.For<IRepository<LandedCostVoucher, Guid>>(),
            Substitute.For<IRepository<SerialNo, Guid>>(),
            prRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            null!,
            null!,
            null!,
            numberGen)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateLandedCostVoucherDto
        {
            CompanyId = companyId,
            PostingDate = new DateTime(2026, 6, 15),
            Items =
            [
                new CreateLandedCostItemDto
                {
                    ReceiptId = receiptId,
                    ReceiptType = "PurchaseReceipt",
                    ItemId = itemId,
                    Quantity = 10m,
                    Amount = 1000m,
                },
            ],
            Charges =
            [
                new CreateLandedCostChargeDto
                {
                    Description = "Freight",
                    ExpenseAccountId = groupAccId,
                    Amount = 200m,
                },
            ],
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }
}
