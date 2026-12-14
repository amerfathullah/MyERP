using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Dtos;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 180):
/// - Reject group GL accounts (and foreign-company accounts where missing) in
///   JournalEntryAppService, PaymentEntryAppService, BudgetAppService,
///   BankAccountAppService, and ProcessDeferredAccountingAppService.
/// - PR #70639: PosAppService.SearchItemsAsync exposes IsStockItem and warehouse
///   AvailableQty so zero-stock stock items render "0" instead of "Non stock item".
/// </summary>
public class UpstreamBatch180ParityTests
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

    [Fact]
    public async Task JournalEntryCreate_RejectsGroupAccount()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var leafAccId = Guid.NewGuid();

        var company = new Company(companyId, "Acme Sdn Bhd") { CurrencyCode = "MYR" };
        var groupAccount = new Account(groupAccId, companyId, "1000", "Current Assets", AccountType.Asset) { IsGroup = true };
        var leafAccount = new Account(leafAccId, companyId, "1100", "Cash in Hand", AccountType.Asset) { IsGroup = false };

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { groupAccount, leafAccount }.AsQueryable());

        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        numberGen.GenerateAsync("JournalEntry", companyId).Returns("JE-0001");

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>()).Returns(guidGen);
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new JournalEntryAppService(
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            numberGen,
            companyRepo,
            Substitute.For<IRepository<AccountingPeriod, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateJournalEntryDto
        {
            CompanyId = companyId,
            FiscalYearId = fyId,
            PostingDate = new DateTime(2026, 6, 15),
            Lines =
            [
                new CreateJournalEntryLineDto { AccountId = groupAccId, Amount = 100m, IsDebit = true },
                new CreateJournalEntryLineDto { AccountId = leafAccId, Amount = 100m, IsDebit = false },
            ],
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task PaymentEntryCreate_RejectsGroupPaidAndTaxAccounts()
    {
        var companyId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var leafCashId = Guid.NewGuid();
        var leafArId = Guid.NewGuid();

        var groupAccount = new Account(groupAccId, companyId, "1000", "Current Assets", AccountType.Asset) { IsGroup = true };
        var leafCash = new Account(leafCashId, companyId, "1100", "Cash", AccountType.Asset);
        var leafAr = new Account(leafArId, companyId, "1200", "Debtors", AccountType.Asset);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAccount);
        accountRepo.FindAsync(leafCashId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafCash);
        accountRepo.FindAsync(leafArId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafAr);

        var companyRestriction = CreateEmptyCompanyRestriction();
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new PaymentEntryAppService(
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IRepository<PaymentLedgerEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            Substitute.For<IRepository<DocumentActivityLog, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exPaidTo = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePaymentEntryDto
        {
            CompanyId = companyId,
            PaymentType = PaymentType.Receive,
            PostingDate = new DateTime(2026, 6, 15),
            PaidAmount = 250m,
            PaidFromAccountId = leafArId,
            PaidToAccountId = groupAccId,
        }));
        exPaidTo.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exTax = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePaymentEntryDto
        {
            CompanyId = companyId,
            PaymentType = PaymentType.Receive,
            PostingDate = new DateTime(2026, 6, 15),
            PaidAmount = 250m,
            PaidFromAccountId = leafArId,
            PaidToAccountId = leafCashId,
            Taxes =
            [
                new PaymentEntryTaxDto
                {
                    AccountId = groupAccId,
                    ChargeType = PaymentTaxChargeType.Actual,
                    TaxAmount = 10m,
                },
            ],
        }));
        exTax.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task BudgetCreate_RejectsGroupAndForeignCompanyAccounts()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyA, "5000", "Expenses", AccountType.Expense) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "5100", "Foreign Rent", AccountType.Expense);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new BudgetAppService(Substitute.For<IRepository<Budget, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateBudgetDto
        {
            CompanyId = companyA,
            FiscalYearId = Guid.NewGuid(),
            BudgetAgainst = "CostCenter",
            BudgetAgainstId = Guid.NewGuid(),
            Accounts = [new CreateBudgetAccountDto { AccountId = groupAccId, BudgetAmount = 1000m }],
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateBudgetDto
        {
            CompanyId = companyA,
            FiscalYearId = Guid.NewGuid(),
            BudgetAgainst = "CostCenter",
            BudgetAgainstId = Guid.NewGuid(),
            Accounts = [new CreateBudgetAccountDto { AccountId = foreignAccId, BudgetAmount = 1000m }],
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task BankAccountCreateAndUpdate_RejectsGroupAndForeignCompanyAccounts()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var foreignAccId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();

        var groupAcc = new Account(groupAccId, companyA, "1100", "Bank Accounts", AccountType.Asset) { IsGroup = true };
        var foreignAcc = new Account(foreignAccId, companyB, "1101", "Maybank B", AccountType.Asset);
        var existingBank = new BankAccount(bankAccountId, companyA, "Main Bank", Guid.NewGuid(), "Maybank");

        var bankRepo = Substitute.For<IRepository<BankAccount, Guid>>();
        bankRepo.GetAsync(bankAccountId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(existingBank);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.FindAsync(foreignAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignAcc);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(accountRepo);

        var service = new BankAccountAppService(bankRepo)
        {
            LazyServiceProvider = lazy,
        };

        var exCreateGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateBankAccountDto
        {
            CompanyId = companyA,
            AccountName = "Ops Bank",
            AccountId = groupAccId,
            BankName = "Maybank",
        }));
        exCreateGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var exCreateForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateUpdateBankAccountDto
        {
            CompanyId = companyA,
            AccountName = "Ops Bank",
            AccountId = foreignAccId,
            BankName = "Maybank",
        }));
        exCreateForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var exUpdateGroup = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(bankAccountId, new CreateUpdateBankAccountDto
        {
            CompanyId = companyA,
            AccountName = "Main Bank",
            AccountId = groupAccId,
            BankName = "Maybank",
        }));
        exUpdateGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task ProcessDeferredAccountingCreate_RejectsGroupAccount()
    {
        var companyId = Guid.NewGuid();
        var groupAccId = Guid.NewGuid();
        var groupAcc = new Account(groupAccId, companyId, "2100", "Deferred Revenue Group", AccountType.Liability) { IsGroup = true };

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(groupAccId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);

        var service = new ProcessDeferredAccountingAppService(
            Substitute.For<IRepository<ProcessDeferredAccounting, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            accountRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            null!);

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateProcessDeferredAccountingDto
        {
            CompanyId = companyId,
            Type = DeferredAccountingType.Income,
            AccountId = groupAccId,
            PostingDate = new DateTime(2026, 6, 30),
            StartDate = new DateTime(2026, 6, 1),
            EndDate = new DateTime(2026, 6, 30),
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task PosSearchItems_ExposesIsStockItemAndAvailableQty_PR70639()
    {
        var companyId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var stockedItemId = Guid.NewGuid();
        var zeroStockItemId = Guid.NewGuid();
        var serviceItemId = Guid.NewGuid();

        var stockedItem = new Item(stockedItemId, companyId, "STK-1", "Bolt", ItemType.Goods)
        {
            MaintainStock = true,
            IsActive = true,
            StandardSellingPrice = 10m,
        };
        var zeroStockItem = new Item(zeroStockItemId, companyId, "STK-0", "Out-of-stock Widget", ItemType.Goods)
        {
            MaintainStock = true,
            IsActive = true,
            StandardSellingPrice = 25m,
        };
        var serviceItem = new Item(serviceItemId, companyId, "SRV-1", "Installation", ItemType.Service)
        {
            MaintainStock = false,
            IsActive = true,
            StandardSellingPrice = 100m,
        };

        var binStocked = new Bin(Guid.NewGuid(), stockedItemId, warehouseId) { ActualQty = 12m };
        var binZero = new Bin(Guid.NewGuid(), zeroStockItemId, warehouseId) { ActualQty = 0m };

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(new[] { stockedItem, zeroStockItem, serviceItem }.AsQueryable());

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(new[] { binStocked, binZero }.AsQueryable());

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Bin, Guid>>().Returns(binRepo);

        var service = new PosAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            itemRepo,
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var result = await service.SearchItemsAsync(new PosItemSearchDto
        {
            WarehouseId = warehouseId,
            MaxResultCount = 20,
        });

        result.Items.Count.ShouldBe(3);

        var stockedDto = result.Items.Single(x => x.Id == stockedItemId);
        stockedDto.IsStockItem.ShouldBeTrue();
        stockedDto.AvailableQty.ShouldBe(12m);

        var zeroDto = result.Items.Single(x => x.Id == zeroStockItemId);
        zeroDto.IsStockItem.ShouldBeTrue();
        zeroDto.AvailableQty.ShouldBe(0m);

        var serviceDto = result.Items.Single(x => x.Id == serviceItemId);
        serviceDto.IsStockItem.ShouldBeFalse();
        serviceDto.AvailableQty.ShouldBe(0m);
    }
}
