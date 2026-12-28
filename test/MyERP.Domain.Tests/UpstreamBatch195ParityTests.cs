using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.EInvoice;
using MyERP.EInvoice.Entities;
using MyERP.EInvoice.Services;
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
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext &amp; MyInvois parity tests (Batch 195):
/// - EInvoiceConsolidationService rejects duplicate IDs or cross-company invoice sets yielding &lt; 2 valid invoices
/// - EInvoiceService.CancelAsync rejects blank cancellation reasons before calling LHDN API
/// - PurchaseInvoiceAppService.UpdateAsync rejects group or foreign-company deferred expense accounts
/// - QuotationAppService.GetListAsync &amp; AssetAppService.GetListAsync reject inverted FromDate &gt; ToDate
/// </summary>
public class UpstreamBatch195ParityTests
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
    public async Task EInvoiceConsolidation_RejectsDuplicateIds_AndCrossCompanySingleMatch()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var custId = Guid.NewGuid();

        var invA = new SalesInvoice(Guid.NewGuid(), companyA, custId, "SINV-A-1", new DateTime(2026, 6, 10));
        invA.AddItem(Guid.NewGuid(), "Item A", 1m, 100m, 0m);
        var invB = new SalesInvoice(Guid.NewGuid(), companyB, custId, "SINV-B-1", new DateTime(2026, 6, 10));
        invB.AddItem(Guid.NewGuid(), "Item B", 1m, 100m, 0m);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.WithDetailsAsync(Arg.Any<Expression<Func<SalesInvoice, object>>[]>())
            .Returns(new[] { invA, invB }.AsQueryable());

        var service = new EInvoiceConsolidationService(
            siRepo,
            Substitute.For<IRepository<EInvoiceConsolidation, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IGuidGenerator>(), new MyERP.EInvoice.SequentialDocumentNumberGenerator());

        // Duplicate same ID must not consolidate 1 invoice
        var exDup = await Should.ThrowAsync<BusinessException>(() =>
            service.ConsolidateInvoicesAsync(new List<Guid> { invA.Id, invA.Id }, companyA));
        exDup.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceConsolidationAtLeastTwoInvoices);

        // One invoice from Company A + one from Company B leaves only 1 match -> rejected
        var exCross = await Should.ThrowAsync<BusinessException>(() =>
            service.ConsolidateInvoicesAsync(new List<Guid> { invA.Id, invB.Id }, companyA));
        exCross.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceConsolidationAtLeastTwoInvoices);
    }

    [Fact]
    public async Task EInvoiceService_CancelAsync_RejectsBlankReasonWithoutCallingLhdn()
    {
        var apiClient = Substitute.For<ILhdnApiClient>();
        var subRepo = Substitute.For<IRepository<EInvoiceSubmission, Guid>>();
        var service = new EInvoiceService(
            apiClient,
            subRepo,
            Substitute.For<IRepository<LhdnSuccessLog, Guid>>());

        var ex = await Should.ThrowAsync<BusinessException>(() =>
            service.CancelAsync(Guid.NewGuid(), "   ", "tok", LhdnEnvironment.Sandbox));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.EInvoiceCancellationFailed);

        await subRepo.DidNotReceive().GetAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await apiClient.DidNotReceive().CancelDocumentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<LhdnEnvironment>());
    }

    [Fact]
    public async Task PurchaseInvoice_UpdateAsync_RejectsGroupAndForeignDeferredExpenseAccount()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var piId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var groupAcctId = Guid.NewGuid();
        var foreignAcctId = Guid.NewGuid();

        var existingPi = new PurchaseInvoice(piId, companyA, supplierId, "PINV-001", new DateTime(2026, 6, 15));
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetAsync(piId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(existingPi);

        var companyRestriction = new CompanyRestrictionValidationService(
            Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var acctRepo = Substitute.For<IRepository<Account, Guid>>();
        var groupAcct = new Account(groupAcctId, companyA, "1400", "Prepaid Group", AccountType.Asset) { IsGroup = true };
        var foreignAcct = new Account(foreignAcctId, companyB, "1410", "Foreign Prepaid", AccountType.Asset);

        var lazy = CreateBaseLazyProvider();
        lazy.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazy.LazyGetService<IRepository<Account, Guid>>().Returns(acctRepo);

        var service = new PurchaseInvoiceAppService(
            piRepo,
            Substitute.For<IRepository<PurchaseOrder, Guid>>(),
            Substitute.For<IRepository<Supplier, Guid>>(),
            Substitute.For<IRepository<TransactionTaxRow, Guid>>(),
            Substitute.For<IRepository<PaymentScheduleEntry, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Item, Guid>>(),
            null!, null!, null!, null!, null!, null!, null!, null!)
        {
            LazyServiceProvider = lazy,
        };

        acctRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Account> { groupAcct });

        var exGroup = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(piId, new CreatePurchaseInvoiceDto
        {
            CompanyId = companyA,
            SupplierId = supplierId,
            IssueDate = new DateTime(2026, 6, 15),
            Items = new List<CreatePurchaseInvoiceItemDto>
            {
                new()
                {
                    ItemId = itemId,
                    Description = "Prepaid Rent",
                    Quantity = 1m,
                    UnitPrice = 1200m,
                    EnableDeferredExpense = true,
                    DeferredExpenseAccountId = groupAcctId,
                },
            },
        }));
        exGroup.Code.ShouldBe(MyERPDomainErrorCodes.AccountIsGroup);

        acctRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<Account> { foreignAcct });

        var exForeign = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(piId, new CreatePurchaseInvoiceDto
        {
            CompanyId = companyA,
            SupplierId = supplierId,
            IssueDate = new DateTime(2026, 6, 15),
            Items = new List<CreatePurchaseInvoiceItemDto>
            {
                new()
                {
                    ItemId = itemId,
                    Description = "Prepaid Rent",
                    Quantity = 1m,
                    UnitPrice = 1200m,
                    EnableDeferredExpense = true,
                    DeferredExpenseAccountId = foreignAcctId,
                },
            },
        }));
        exForeign.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    [Fact]
    public async Task QuotationAndAsset_GetList_RejectInvertedDateRange()
    {
        var from = new DateTime(2026, 10, 20);
        var to = new DateTime(2026, 10, 1);

        var quotationService = new QuotationAppService(null!, null!, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => quotationService.GetListAsync(
            new CompanyFilteredPagedRequestDto { FromDate = from, ToDate = to })))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);

        var assetService = new AssetAppService(null!, null!, null!, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => assetService.GetListAsync(
            new GetAssetListDto { FromDate = from, ToDate = to })))
            .Code.ShouldBe(MyERPDomainErrorCodes.DateRangeInvalid);
    }
}
