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
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 187):
/// - Reject group Cost Centers (and foreign-company Cost Centers where missing) in
///   SalesInvoiceAppService, PurchaseInvoiceAppService, LandedCostVoucherAppService,
///   JournalEntryAppService, and PaymentEntryAppService.
/// </summary>
public class UpstreamBatch187ParityTests
{
    private static ItemTransactionValidationService CreateEmptyItemValidation()
    {
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Array.Empty<Item>().AsQueryable());
        itemRepo.GetListAsync(
                Arg.Any<Expression<Func<Item, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<Item>());
        return new ItemTransactionValidationService(itemRepo);
    }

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
    public async Task SalesInvoiceCreate_RejectsGroupCostCenter()
    {
        var companyId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();
        var groupCc = new CostCenter(groupCcId, companyId, "All Cost Centers", isGroup: true);

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupCc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new SalesInvoiceAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<PaymentTermsTemplate, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!, null!, null!, null!, null!, null!, null!, null!,
            CreateEmptyItemValidation(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateSalesInvoiceDto
        {
            CompanyId = companyId,
            CustomerId = Guid.NewGuid(),
            IssueDate = new DateTime(2026, 6, 1),
            DueDate = new DateTime(2026, 6, 30),
            CostCenterId = groupCcId,
            Items = [new CreateSalesInvoiceItemDto { ItemId = Guid.NewGuid(), Description = "Item", Quantity = 1m, UnitPrice = 10m }],
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task PurchaseInvoiceCreate_RejectsGroupCostCenter()
    {
        var companyId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();
        var groupCc = new CostCenter(groupCcId, companyId, "All Cost Centers", isGroup: true);

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupCc);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new PurchaseInvoiceAppService(
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!, null!, null!, null!, null!,
            CreateEmptyItemValidation(),
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePurchaseInvoiceDto
        {
            CompanyId = companyId,
            SupplierId = Guid.NewGuid(),
            IssueDate = new DateTime(2026, 6, 1),
            DueDate = new DateTime(2026, 6, 30),
            CostCenterId = groupCcId,
            Items = [new CreatePurchaseInvoiceItemDto { ItemId = Guid.NewGuid(), Description = "Item", Quantity = 1m, UnitPrice = 10m }],
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task LandedCostVoucherCreate_RejectsGroupCostCenter()
    {
        var companyId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var leafAccId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();

        var receipt = new PurchaseReceipt(receiptId, companyId, Guid.NewGuid(), Guid.NewGuid(), "PR-187", new DateTime(2026, 6, 10));
        receipt.AddItem(itemId, "Steel", 10m, 100m, 0m);
        receipt.Submit();

        var leafAcc = new Account(leafAccId, companyId, "5401", "Freight Expense", AccountType.Expense);
        var groupCc = new CostCenter(groupCcId, companyId, "All Cost Centers", isGroup: true);

        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.GetAsync(receiptId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(receipt);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { leafAcc }.AsQueryable());

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.GetQueryableAsync().Returns(new[] { groupCc }.AsQueryable());

        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        numberGen.GenerateAsync("LCV", companyId).Returns("LCV-187");

        var itemValidation = CreateEmptyItemValidation();
        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetRequiredService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new LandedCostVoucherAppService(
            Substitute.For<IRepository<LandedCostVoucher, Guid>>(),
            Substitute.For<IRepository<SerialNo, Guid>>(),
            prRepo,
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            null!, null!, null!,
            numberGen)
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateLandedCostVoucherDto
        {
            CompanyId = companyId,
            PostingDate = new DateTime(2026, 6, 15),
            Items = [new CreateLandedCostItemDto { ReceiptId = receiptId, ReceiptType = "PurchaseReceipt", ItemId = itemId, Quantity = 10m, Amount = 1000m }],
            Charges = [new CreateLandedCostChargeDto { Description = "Freight", ExpenseAccountId = leafAccId, Amount = 100m, CostCenterId = groupCcId }],
        }));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task JournalEntryCreate_RejectsGroupAndForeignCostCenter()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var leafAcc1Id = Guid.NewGuid();
        var leafAcc2Id = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();
        var foreignCcId = Guid.NewGuid();

        var company = new Company(companyA, "Acme") { CurrencyCode = "MYR" };
        var leafAcc1 = new Account(leafAcc1Id, companyA, "1100", "Cash", AccountType.Asset);
        var leafAcc2 = new Account(leafAcc2Id, companyA, "4100", "Sales", AccountType.Revenue);
        var groupCc = new CostCenter(groupCcId, companyA, "All CC", isGroup: true);
        var foreignCc = new CostCenter(foreignCcId, companyB, "Foreign CC", isGroup: false);

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyA, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetQueryableAsync().Returns(new[] { leafAcc1, leafAcc2 }.AsQueryable());

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupCc);
        ccRepo.FindAsync(foreignCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignCc);

        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        numberGen.GenerateAsync("JournalEntry", companyA).Returns("JE-187");

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

        var service = new JournalEntryAppService(
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            numberGen,
            companyRepo,
            Substitute.For<IRepository<AccountingPeriod, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>())
        {
            LazyServiceProvider = lazy,
        };

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateJournalEntryDto
        {
            CompanyId = companyA,
            FiscalYearId = Guid.NewGuid(),
            PostingDate = new DateTime(2026, 6, 15),
            Lines =
            [
                new CreateJournalEntryLineDto { AccountId = leafAcc1Id, Amount = 100m, IsDebit = true, CostCenterId = groupCcId },
                new CreateJournalEntryLineDto { AccountId = leafAcc2Id, Amount = 100m, IsDebit = false },
            ],
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreateJournalEntryDto
        {
            CompanyId = companyA,
            FiscalYearId = Guid.NewGuid(),
            PostingDate = new DateTime(2026, 6, 15),
            Lines =
            [
                new CreateJournalEntryLineDto { AccountId = leafAcc1Id, Amount = 100m, IsDebit = true, CostCenterId = foreignCcId },
                new CreateJournalEntryLineDto { AccountId = leafAcc2Id, Amount = 100m, IsDebit = false },
            ],
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task PaymentEntryCreate_RejectsGroupAndForeignCostCenter()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var leafFromId = Guid.NewGuid();
        var leafToId = Guid.NewGuid();
        var groupCcId = Guid.NewGuid();
        var foreignCcId = Guid.NewGuid();

        var leafFrom = new Account(leafFromId, companyA, "1200", "Debtors", AccountType.Asset);
        var leafTo = new Account(leafToId, companyA, "1100", "Cash", AccountType.Asset);
        var groupCc = new CostCenter(groupCcId, companyA, "All CC", isGroup: true);
        var foreignCc = new CostCenter(foreignCcId, companyB, "Foreign CC", isGroup: false);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.FindAsync(leafFromId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafFrom);
        accountRepo.FindAsync(leafToId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(leafTo);

        var ccRepo = Substitute.For<IRepository<CostCenter, Guid>>();
        ccRepo.FindAsync(groupCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupCc);
        ccRepo.FindAsync(foreignCcId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignCc);

        var companyRestriction = CreateEmptyCompanyRestriction();
        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);
        lazy.LazyGetService<IRepository<CostCenter, Guid>>().Returns(ccRepo);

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

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePaymentEntryDto
        {
            CompanyId = companyA,
            PaymentType = PaymentType.Receive,
            PostingDate = new DateTime(2026, 6, 15),
            PaidAmount = 100m,
            PaidFromAccountId = leafFromId,
            PaidToAccountId = leafToId,
            CostCenterId = groupCcId,
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.CreateAsync(new CreatePaymentEntryDto
        {
            CompanyId = companyA,
            PaymentType = PaymentType.Receive,
            PostingDate = new DateTime(2026, 6, 15),
            PaidAmount = 100m,
            PaidFromAccountId = leafFromId,
            PaidToAccountId = leafToId,
            CostCenterId = foreignCcId,
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }
}
