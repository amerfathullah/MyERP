using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Tax.DomainServices;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests.Accounting;

/// <summary>
/// Regression tests for:
/// - BudgetValidationService dimension scoping (CostCenter / Project) and multi-line aggregation
/// - CreditLimitService unbilled Sales Order exposure (normal vs BypassCreditLimitCheckAtSalesOrder)
/// - PackingSlipAppService submit overlap/over-pack re-validation and submitted-DN cancel guard
/// - PurchaseInvoiceManager 3-way matching prior billed qty + split-line aggregation, and TaxWithholdingService cancel cascade
/// </summary>
public class BudgetCreditPackingAndPiMatchingParityTests
{
    [Fact]
    public async Task BudgetValidation_ScopesByCostCenter_AndAggregatesMultipleLines()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var expenseAccId = Guid.NewGuid();
        var cashAccId = Guid.NewGuid();
        var ccA = Guid.NewGuid();
        var ccB = Guid.NewGuid();

        var fy = new FiscalYear(fyId, companyId, "FY2026",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        // Budget of 1000 ONLY on CostCenter A
        var budgetA = new Budget(Guid.NewGuid(), companyId, fyId, "CostCenter", ccA)
        {
            ActionIfAnnualBudgetExceeded = BudgetAction.Stop,
            ActionIfAccumulatedMonthlyBudgetExceeded = BudgetAction.Ignore,
        };
        budgetA.AddAccount(expenseAccId, 1000m, "Office Expense");
        budgetA.Submit();

        // Historical posted JE spent 900 on CostCenter B — MUST NOT count against CostCenter A's budget
        var jeB = new JournalEntry(Guid.NewGuid(), companyId, fyId, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        jeB.AddLine(expenseAccId, 900m, isDebit: true, costCenterId: ccB);
        jeB.AddLine(cashAccId, 900m, isDebit: false);
        jeB.Post();

        var budgetRepo = Substitute.For<IRepository<Budget, Guid>>();
        budgetRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { budgetA }.AsQueryable()));
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { jeB }.AsQueryable()));
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.FindAsync(fyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(fy);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<Volo.Abp.Users.ICurrentUser>().Returns((Volo.Abp.Users.ICurrentUser?)null);

        var svc = new BudgetValidationService(budgetRepo, jeRepo, fyRepo)
        {
            LazyServiceProvider = lazy,
        };

        // 1. Posting 5000 to CostCenter B must NOT be blocked by CostCenter A's 1000 budget
        await svc.ValidateForActualExpenseAsync(
            companyId, fyId, new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
            new[] { new BudgetCheckItem(expenseAccId, 5000m, ccB) },
            tenantId: null);

        // 2. Posting 800 to CostCenter A passes (CC B's 900 historical spend did NOT bleed into CC A)
        await svc.ValidateForActualExpenseAsync(
            companyId, fyId, new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
            new[] { new BudgetCheckItem(expenseAccId, 800m, ccA) },
            tenantId: null);

        // 3. Multi-line split (600 + 600 = 1200 > 1000) on CostCenter A MUST aggregate and throw BudgetExceeded
        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.ValidateForActualExpenseAsync(
                companyId, fyId, new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
                new[]
                {
                    new BudgetCheckItem(expenseAccId, 600m, ccA),
                    new BudgetCheckItem(expenseAccId, 600m, ccA),
                },
                tenantId: null));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.BudgetExceeded);
    }

    [Fact]
    public async Task CreditLimit_CountsUnbilledSalesOrders_AndAvoidsDoubleCountingLinkedDocs()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var customer = new Customer(customerId, companyId, "Acme Buyer")
        {
            CreditLimit = 10000m,
            BypassCreditLimitCheckAtSalesOrder = false,
        };

        // Submitted unbilled SO-1 for 8000
        var so1 = new SalesOrder(Guid.NewGuid(), companyId, customerId, "SO-001", new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        so1.AddItem(itemId, "Widget", 8m, 1000m, 0m);
        so1.Submit();
        var so1Item = so1.Items.Single();

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);
        custRepo.FindAsync(customerId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(customer);

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(Enumerable.Empty<SalesInvoice>().AsQueryable()));

        var soRepo = Substitute.For<IRepository<SalesOrder, Guid>>();
        soRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { so1 }.AsQueryable()));

        var limitRepo = Substitute.For<IRepository<CustomerCreditLimit, Guid>>();
        limitRepo.GetQueryableAsync().Returns(Task.FromResult(Enumerable.Empty<CustomerCreditLimit>().AsQueryable()));

        var svc = new CreditLimitService(custRepo, siRepo, soRepo, limitRepo, Substitute.For<ISettingProvider>());

        // Outstanding includes SO-1's 8000 unbilled exposure
        var outstanding = await svc.GetCustomerOutstandingAsync(customerId, companyId);
        outstanding.ShouldBe(8000m);

        // Submitting a second SO for 3000 -> 8000 + 3000 = 11000 > 10000 -> BLOCKED
        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.ValidateCreditLimitAsync(customerId, 3000m, companyId, isAtSalesOrder: true));
        ex.Code.ShouldBe("MyERP:03002");

        // Submitting DN or SI linked to SO-1 for 8000 must NOT double-count SO-1 (8000 + 0 <= 10000 -> PASS)
        await svc.ValidateCreditLimitAsync(
            customerId, 8000m, companyId, currentUserRoles: null, isAtSalesOrder: false,
            linkedSalesOrderIds: new[] { so1.Id }, linkedSalesOrderItemIds: new[] { so1Item.Id }, isDeliveryNote: true);

        await svc.ValidateCreditLimitAsync(
            customerId, 8000m, companyId, currentUserRoles: null, isAtSalesOrder: false,
            linkedSalesOrderIds: null, linkedSalesOrderItemIds: new[] { so1Item.Id }, isDeliveryNote: false);

        // Now enable BypassCreditLimitCheckAtSalesOrder: undelivered SO-1 should NOT count; delivered-unbilled SO-1 DOES count
        customer.BypassCreditLimitCheckAtSalesOrder = true;
        (await svc.GetCustomerOutstandingAsync(customerId, companyId)).ShouldBe(0m);

        so1Item.DeliveredQty = 6m; // 6000 delivered, 0 billed
        (await svc.GetCustomerOutstandingAsync(customerId, companyId)).ShouldBe(6000m);

        // A new DN for 5000 against SO-1 pushes exposure to 6000 + 5000 = 11000 > 10000 -> BLOCKED
        await Should.ThrowAsync<BusinessException>(() =>
            svc.ValidateCreditLimitAsync(
                customerId, 5000m, companyId, currentUserRoles: null, isAtSalesOrder: false,
                linkedSalesOrderIds: new[] { so1.Id }, linkedSalesOrderItemIds: new[] { so1Item.Id }, isDeliveryNote: true));
    }

    [Fact]
    public async Task PackingSlip_SubmitRevalidatesOverlapAndOverpack_CancelBlockedWhenDnSubmitted()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var dn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, whId, "DN-001", DateTime.UtcNow);
        dn.AddItem(itemId, "Boxed Item", 10m, 50m, 0m);
        var dnItem = dn.Items.Single();

        // Slip 1 already submitted covering cases 1..3 and qty 6
        var slip1 = new PackingSlip(Guid.NewGuid(), companyId, dn.Id, 1, 3);
        slip1.AddItem(itemId, 6m, 1m);
        slip1.Items.Single().DeliveryNoteItemId = dnItem.Id;
        slip1.Submit();
        dnItem.PackedQty = 6m;

        // Slip 2 created earlier as Draft with overlapping case 3..5
        var slip2Overlap = new PackingSlip(Guid.NewGuid(), companyId, dn.Id, 3, 5);
        slip2Overlap.AddItem(itemId, 2m, 1m);
        slip2Overlap.Items.Single().DeliveryNoteItemId = dnItem.Id;

        // Slip 3 created earlier as Draft with non-overlapping case 4..5 but qty 5 (6 + 5 = 11 > 10)
        var slip3Overpack = new PackingSlip(Guid.NewGuid(), companyId, dn.Id, 4, 5);
        slip3Overpack.AddItem(itemId, 5m, 1m);
        slip3Overpack.Items.Single().DeliveryNoteItemId = dnItem.Id;

        var psRepo = Substitute.For<IRepository<PackingSlip, Guid>>();
        psRepo.GetAsync(slip1.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(slip1);
        psRepo.GetAsync(slip2Overlap.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(slip2Overlap);
        psRepo.GetAsync(slip3Overpack.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(slip3Overpack);
        psRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { slip1, slip2Overlap, slip3Overpack }.AsQueryable()));

        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.GetAsync(dn.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(dn);
        dnRepo.FindAsync(dn.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(dn);

        var appService = new PackingSlipAppService(
            psRepo,
            dnRepo,
            Substitute.For<IRepository<Item, Guid>>())
        {
            LazyServiceProvider = Substitute.For<IAbpLazyServiceProvider>(),
        };

        // Submit overlapping draft slip -> CaseNumberRangeOverlap
        var overlapEx = await Should.ThrowAsync<BusinessException>(() => appService.SubmitAsync(slip2Overlap.Id));
        overlapEx.Code.ShouldBe(MyERPDomainErrorCodes.CaseNumberRangeOverlap);

        // Submit over-packing draft slip -> ValidationFailed
        var overpackEx = await Should.ThrowAsync<BusinessException>(() => appService.SubmitAsync(slip3Overpack.Id));
        overpackEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Submit DN, then try to cancel slip1 -> InvalidStatusTransition
        dn.Submit();
        var cancelEx = await Should.ThrowAsync<BusinessException>(() => appService.CancelAsync(slip1.Id));
        cancelEx.Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }

    [Fact]
    public async Task ThreeWayMatching_AccountsForPriorBilledAndSplitLines_AndTdsCancelCancelsEntries()
    {
        var poItemId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        // Received 10, already billed 6 => remaining billable = 4
        Func<Guid, decimal> getReceived = id => id == poItemId ? 10m : 0m;
        Func<Guid, decimal> getAlreadyBilled = id => id == poItemId ? 6m : 0m;

        // Single line of 4 passes
        var piOk = new PurchaseInvoice(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "PI-OK", DateTime.UtcNow);
        piOk.AddItem(itemId, "Part", 4m, 10m, 0m);
        piOk.Items.Single().PurchaseOrderItemId = poItemId;
        PurchaseInvoiceManager.ValidateThreeWayMatching(piOk, getReceived, prRequired: true, getAlreadyBilled);

        // Split into 2 lines of 3 + 3 = 6 > 4 MUST throw ThreeWayMatchingFailed
        var piSplit = new PurchaseInvoice(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "PI-SPLIT", DateTime.UtcNow);
        piSplit.AddItem(itemId, "Part", 3m, 10m, 0m);
        piSplit.Items.Last().PurchaseOrderItemId = poItemId;
        piSplit.AddItem(itemId, "Part", 3m, 10m, 0m);
        piSplit.Items.Last().PurchaseOrderItemId = poItemId;

        var ex = Should.Throw<BusinessException>(() =>
            PurchaseInvoiceManager.ValidateThreeWayMatching(piSplit, getReceived, prRequired: true, getAlreadyBilled));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ThreeWayMatchingFailed);

        // TaxWithholdingService.CancelEntriesForVoucherAsync cancels submitted entries for the cancelled PI
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var piId = Guid.NewGuid();
        var entry = new TaxWithholdingEntry(
            Guid.NewGuid(), companyId, supplierId, "PurchaseInvoice", piId,
            Guid.NewGuid(), 10m, 5000m, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        entry.Submit();

        var entryRepo = Substitute.For<IRepository<TaxWithholdingEntry, Guid>>();
        entryRepo.GetListAsync(
                Arg.Any<Expression<Func<TaxWithholdingEntry, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<TaxWithholdingEntry> { entry }));

        var tdsService = new TaxWithholdingService(
            entryRepo,
            Substitute.For<IRepository<LowerDeductionCertificate, Guid>>());

        await tdsService.CancelEntriesForVoucherAsync("PurchaseInvoice", piId);

        entry.Status.ShouldBe(DocumentStatus.Cancelled);
        await entryRepo.Received(1).UpdateAsync(entry, true, Arg.Any<CancellationToken>());
    }
}
