using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.Entities;
using MyERP.Shared;
using MyERP.Tax.Entities;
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
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 194):
/// - EInvoiceAppService SubmitAsync, BatchSubmitAsync, and SubmitConsolidatedAsync reject cross-company invoices
/// - SalesInvoiceAppService &amp; PurchaseInvoiceAppService reject group deferred revenue/expense accounts
/// - Core transaction GetListAsync endpoints reject inverted FromDate &gt; ToDate
/// </summary>
public class UpstreamBatch194ParityTests
{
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
    public async Task EInvoiceAppService_RejectsCrossCompanyInvoices_InSubmitBatchAndConsolidated()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var siId = Guid.NewGuid();
        var piId = Guid.NewGuid();

        var compA = new Company(companyA, "Company A") { EnableLhdnInvoice = true };
        var foreignSi = new SalesInvoice(siId, companyB, Guid.NewGuid(), "SINV-B-001", new DateTime(2026, 6, 15));
        var foreignPi = new PurchaseInvoice(piId, companyB, Guid.NewGuid(), "PINV-B-001", new DateTime(2026, 6, 15));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyA, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(compA);
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(siId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignSi);
        siRepo.FindAsync(siId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignSi);
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetAsync(piId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignPi);
        piRepo.FindAsync(piId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignPi);

        var service = new EInvoiceAppService(
            null!, null!, null!, null!, null!, null!,
            Substitute.For<IRepository<EInvoiceSubmission, Guid>>(),
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>(),
            siRepo,
            piRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            companyRepo,
            Substitute.For<ISettingProvider>())
        {
            LazyServiceProvider = CreateBaseLazyProvider(),
        };

        var exSi = await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(new SubmitEInvoiceDto
        {
            CompanyId = companyA,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = siId,
        }));
        exSi.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var exPi = await Should.ThrowAsync<BusinessException>(() => service.SubmitAsync(new SubmitEInvoiceDto
        {
            CompanyId = companyA,
            SourceDocumentType = "PurchaseInvoice",
            SourceDocumentId = piId,
        }));
        exPi.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var exConsol = await Should.ThrowAsync<BusinessException>(() => service.SubmitConsolidatedAsync(new SubmitEInvoiceDto
        {
            CompanyId = companyA,
            SourceDocumentType = "SalesInvoice",
            SourceDocumentId = siId,
        }));
        exConsol.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);

        var batchResult = await service.BatchSubmitAsync(new BatchSubmitEInvoiceDto
        {
            CompanyId = companyA,
            SourceDocumentType = "SalesInvoice",
            DocumentIds = new List<Guid> { siId },
        });
        batchResult.FailedCount.ShouldBe(1);
        batchResult.SucceededCount.ShouldBe(0);
    }

    [Fact]
    public async Task SalesAndPurchaseInvoice_Create_RejectsGroupDeferredAccounts()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var groupDeferredRevId = Guid.NewGuid();
        var groupDeferredExpId = Guid.NewGuid();

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(Arg.Any<Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Item> { new Item(itemId, companyId, "ITEM-1", "Consulting", ItemType.Service) { IsActive = true } });
        var itemValidation = new ItemTransactionValidationService(itemRepo);

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Account>
            {
                new Account(groupDeferredRevId, companyId, "2200", "Deferred Revenue Group", AccountType.Liability) { IsGroup = true },
                new Account(groupDeferredExpId, companyId, "1400", "Deferred Expense Group", AccountType.Asset) { IsGroup = true },
            });

        var customerRepo = Substitute.For<IRepository<Customer, Guid>>();
        customerRepo.FindAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Customer(customerId, companyId, "Acme"));

        var supplierRepo = Substitute.For<IRepository<Supplier, Guid>>();
        supplierRepo.FindAsync(supplierId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new Supplier(supplierId, companyId, "Vendor"));

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<IRepository<Account, Guid>>().Returns(accountRepo);

        var siService = new SalesInvoiceAppService(
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            customerRepo,
            Substitute.For<IRepository<SalesOrder, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<PaymentTermsTemplate, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            null!, null!, null!, null!, null!, null!, null!, null!, null!,
            itemValidation,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exSi = await Should.ThrowAsync<BusinessException>(() => siService.CreateAsync(new CreateSalesInvoiceDto
        {
            CompanyId = companyId,
            CustomerId = customerId,
            IssueDate = new DateTime(2026, 6, 15),
            Items = new List<CreateSalesInvoiceItemDto>
            {
                new()
                {
                    ItemId = itemId,
                    Description = "Retainer",
                    Quantity = 1m,
                    UnitPrice = 1000m,
                    EnableDeferredRevenue = true,
                    DeferredRevenueAccountId = groupDeferredRevId,
                },
            },
        }));
        exSi.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        var piService = new PurchaseInvoiceAppService(
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            supplierRepo,
            Substitute.For<IRepository<TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            itemRepo,
            null!, null!, null!, null!, null!, null!,
            itemValidation,
            null!)
        {
            LazyServiceProvider = lazy,
        };

        var exPi = await Should.ThrowAsync<BusinessException>(() => piService.CreateAsync(new CreatePurchaseInvoiceDto
        {
            CompanyId = companyId,
            SupplierId = supplierId,
            IssueDate = new DateTime(2026, 6, 15),
            Items = new List<CreatePurchaseInvoiceItemDto>
            {
                new()
                {
                    ItemId = itemId,
                    Description = "Annual Hosting",
                    Quantity = 1m,
                    UnitPrice = 1000m,
                    EnableDeferredExpense = true,
                    DeferredExpenseAccountId = groupDeferredExpId,
                },
            },
        }));
        exPi.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);
    }

    [Fact]
    public async Task CoreTransactionGetListEndpoints_RejectInvertedDateRange()
    {
        var filter = new CompanyFilteredPagedRequestDto
        {
            FromDate = new DateTime(2026, 9, 20),
            ToDate = new DateTime(2026, 9, 1),
        };

        var si = new SalesInvoiceAppService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => si.GetListAsync(filter))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var pi = new PurchaseInvoiceAppService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => pi.GetListAsync(filter))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var je = new JournalEntryAppService(null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => je.GetListAsync(filter))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var pe = new PaymentEntryAppService(null!, null!, null!, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => pe.GetListAsync(filter))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var so = new SalesOrderAppService(null!, null!, null!, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => so.GetListAsync(filter))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var dn = new DeliveryNoteAppService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => dn.GetListAsync(filter))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var po = new PurchaseOrderAppService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => po.GetListAsync(filter))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var pr = new PurchaseReceiptAppService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => pr.GetListAsync(filter))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var se = new StockEntryAppService(null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => se.GetListAsync(filter))).Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }
}
