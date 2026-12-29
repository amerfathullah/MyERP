using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Projects;
using MyERP.Projects.Entities;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Tax.DomainServices;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for upstream ERPNext PRs #60438, #62747, #62750, #62752, #64854, #65443, #65793, #66229, #66569,
/// #67235, #67287, #67356, #67441, #67446, #67478, #67491, #67508, #67695, #67697, #67700, #67736, #67764,
/// #67901, #68461, #68871, #69096, #69154, #69155, #69178, #69197, #69226, #69228, #69237, #69241, #69242,
/// #69265, #69266, #69352, #69353, #69359, #69373, #69374, #69375, #69396, #69397, #69398, #69399, #69405, #69413,
/// #69442, #69481, #69494, #69497, #69502, #69503, #69506, #69515, #69531, #69546, #69567, #69568, #69576,
/// #69579, #69582, #69585, #69588, #69589, #69590, #69602, #69607, #69608, #69609, #69610, #69623, #69624,
/// #69625, #69632, #69641, #69643, #69646, #69661, #69662, #69663, #69681, #69682, #69686, #69690, #69694, #69815,
/// #69853, #69867, #69894, #69905, #69917, #69930, #69988, #69993, #69994, #69995, #69996, #69997, #69998, #70001,
/// #70003, #70004, #70007, #70035, #70037, #70050, #70072, #70096, #70097, #70098, #70099, #70103, #70104,
/// #70113, #70116, #70117, #70125, #70207, #70208, #70209, #70210, #70230, #70232.
/// </summary>
public class UpstreamBatch43ParityTests
{
    [Fact]
    public void Pr70209_DeferredAccounting_DoesNotBookServiceDaysAfterRunEndDate()
    {
        // Service spans Jan 1 – Mar 31 (90 days), total 900. Run ends mid-last-month on Mar 15.
        var schedule = DeferredAccountingService.ProjectSchedule(
            serviceStartDate: new DateTime(2026, 1, 1),
            serviceEndDate: new DateTime(2026, 3, 31),
            serviceStopDate: null,
            netAmount: 900m,
            baseNetAmount: 900m,
            basedOn: "Days",
            postingDate: new DateTime(2026, 3, 15));

        schedule.Count.ShouldBe(3);
        schedule[2].Start.ShouldBe(new DateTime(2026, 3, 1));
        schedule[2].End.ShouldBe(new DateTime(2026, 3, 15));
        // Because service continues until Mar 31, the Mar 15 cut must NOT close out the row as IsLast
        schedule[2].IsLast.ShouldBeFalse();
        schedule[2].Amount.ShouldBe(150m); // 15 of 90 days, not the remaining 310m
        schedule.Sum(p => p.Amount).ShouldBe(740m); // 310 + 280 + 150
    }

    [Fact]
    public void Pr70210_DeferredAccounting_CountsPartMonthsByExactInclusiveDaysWithoutRoundingFraction()
    {
        // Split March (31 days) across three runs: 1-10 (10d), 11-20 (10d), 21-31 (11d)
        var part1 = DeferredAccountingService.GetPartOfMonth(new DateTime(2026, 3, 1), new DateTime(2026, 3, 10));
        var part2 = DeferredAccountingService.GetPartOfMonth(new DateTime(2026, 3, 11), new DateTime(2026, 3, 20));
        var part3 = DeferredAccountingService.GetPartOfMonth(new DateTime(2026, 3, 21), new DateTime(2026, 3, 31));

        part1.ShouldBe(10m / 31m);
        part2.ShouldBe(10m / 31m);
        part3.ShouldBe(11m / 31m);
        (part1 + part2 + part3).ShouldBe(1m);

        // Single-day slice in 31-day month must not collapse to 0 (previously rounded to 0.0)
        var oneDay = DeferredAccountingService.GetPartOfMonth(new DateTime(2026, 1, 1), new DateTime(2026, 1, 1));
        oneDay.ShouldBe(1m / 31m);

        // Months-basis mid-month run uses exact fraction rounded at currency precision (2dp)
        var schedule = DeferredAccountingService.ProjectSchedule(
            serviceStartDate: new DateTime(2026, 1, 1),
            serviceEndDate: new DateTime(2026, 3, 31),
            serviceStopDate: null,
            netAmount: 3100m,
            baseNetAmount: 3100m,
            basedOn: "Months",
            postingDate: new DateTime(2026, 1, 1));

        schedule.Count.ShouldBe(1);
        schedule[0].Amount.ShouldBeGreaterThan(0m);
        schedule[0].Amount.ShouldBe(Math.Round((1m / 31m) * Math.Round(3100m / 3m, 2), 2));
    }

    [Fact]
    public async Task Pr70208_DeferredAccounting_BooksFirstOpenMonthAfterFrozenPeriod()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var deferredAccountId = Guid.NewGuid();
        var janProcessId = Guid.NewGuid();

        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-FROZEN-001", new DateTime(2026, 1, 1));
        si.AddItem(Guid.NewGuid(), "Annual SaaS", 1m, 300m, 0m);
        var item = si.Items.First();
        item.EnableDeferredRevenue = true;
        item.DeferredRevenueAccountId = deferredAccountId;
        item.ServiceStartDate = new DateTime(2026, 1, 1);
        item.ServiceEndDate = new DateTime(2026, 3, 31);
        si.Submit();
        si.Post();

        // Invoice's own GL parked 300 in deferred revenue
        var invoiceJe = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), si.IssueDate)
        {
            ReferenceType = "SalesInvoice",
            ReferenceId = si.Id,
        };
        invoiceJe.AddLine(Guid.NewGuid(), 300m, true);
        invoiceJe.AddLine(new JournalEntryLine(Guid.NewGuid(), invoiceJe.Id, deferredAccountId, 300m, false)
        {
            ReferenceDetailId = item.Id,
        });
        invoiceJe.Post();

        // January run (EndDate = Jan 31) had to post on Feb 28 because books were frozen till Jan 31
        var janRecognitionJe = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 2, 28))
        {
            ReferenceType = DeferredAccountingService.RevenueReferenceType,
            ReferenceId = si.Id,
            VoucherType = JournalEntryVoucherType.DeferredRevenue,
        };
        janRecognitionJe.AddLine(new JournalEntryLine(Guid.NewGuid(), janRecognitionJe.Id, deferredAccountId, 103.33m, true)
        {
            ReferenceDetailId = item.Id,
            AgainstVoucherType = DeferredAccountingService.ProcessVoucherType,
            AgainstVoucherId = janProcessId,
        });
        janRecognitionJe.AddLine(Guid.NewGuid(), 103.33m, false);
        janRecognitionJe.Post();

        var janProcess = new ProcessDeferredAccounting(
            janProcessId, "PDA-JAN", companyId, DeferredAccountingType.Income,
            postingDate: new DateTime(2026, 2, 28),
            startDate: new DateTime(2026, 1, 1),
            endDate: new DateTime(2026, 1, 31));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var pdaRepo = Substitute.For<IRepository<ProcessDeferredAccounting, Guid>>();

        siRepo.GetQueryableAsync().Returns(Task.FromResult(new List<SalesInvoice> { si }.AsQueryable()));
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new List<JournalEntry> { invoiceJe, janRecognitionJe }.AsQueryable()));
        companyRepo.GetAsync(companyId).Returns(Task.FromResult(new Company(companyId, "Frozen Co")));
        pdaRepo.GetQueryableAsync().Returns(Task.FromResult(new List<ProcessDeferredAccounting> { janProcess }.AsQueryable()));

        var service = new DeferredAccountingService(jeRepo, siRepo, piRepo, fyRepo, companyRepo, null, pdaRepo);

        // Next run for February (Feb 1 – Feb 28) must recognize February instead of skipping it!
        var plan = await service.PlanDeferredRevenueAsync(
            companyId,
            asOfDate: new DateTime(2026, 2, 28),
            accountId: deferredAccountId,
            startDate: new DateTime(2026, 2, 1));

        plan.Count.ShouldBe(1);
        plan[0].PeriodStart.ShouldBe(new DateTime(2026, 2, 1));
        plan[0].PeriodEnd.ShouldBe(new DateTime(2026, 2, 28));
    }

    [Fact]
    public async Task Pr70207_DeferredAccounting_PicksLateUnbookedInvoicesSubmittedAfterServicePeriod()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var deferredAccountId = Guid.NewGuid();

        // Invoice dated in Jan (service Jan 1 – Jan 31), submitted late after January's run already completed
        var lateInvoice = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-LATE-001", new DateTime(2026, 1, 15));
        lateInvoice.AddItem(Guid.NewGuid(), "January Retainer", 1m, 500m, 0m);
        var item = lateInvoice.Items.First();
        item.EnableDeferredRevenue = true;
        item.DeferredRevenueAccountId = deferredAccountId;
        item.ServiceStartDate = new DateTime(2026, 1, 1);
        item.ServiceEndDate = new DateTime(2026, 1, 31);
        lateInvoice.Submit();
        lateInvoice.Post();

        var invoiceJe = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), lateInvoice.IssueDate)
        {
            ReferenceType = "SalesInvoice",
            ReferenceId = lateInvoice.Id,
        };
        invoiceJe.AddLine(Guid.NewGuid(), 500m, true);
        invoiceJe.AddLine(new JournalEntryLine(Guid.NewGuid(), invoiceJe.Id, deferredAccountId, 500m, false)
        {
            ReferenceDetailId = item.Id,
        });
        invoiceJe.Post();

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();

        siRepo.GetQueryableAsync().Returns(Task.FromResult(new List<SalesInvoice> { lateInvoice }.AsQueryable()));
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new List<JournalEntry> { invoiceJe }.AsQueryable()));
        companyRepo.GetAsync(companyId).Returns(Task.FromResult(new Company(companyId, "Late Invoice Co")));

        var service = new DeferredAccountingService(jeRepo, siRepo, piRepo, fyRepo, companyRepo);

        // Run window is Feb 1 – Feb 28; Jan service ended before startDate but has zero booked recognition
        var plan = await service.PlanDeferredRevenueAsync(
            companyId,
            asOfDate: new DateTime(2026, 2, 28),
            accountId: deferredAccountId,
            startDate: new DateTime(2026, 2, 1));

        plan.Count.ShouldBe(1);
        plan[0].PeriodStart.ShouldBe(new DateTime(2026, 1, 1));
        plan[0].PeriodEnd.ShouldBe(new DateTime(2026, 1, 31));
        plan[0].Amount.ShouldBe(500m);
        plan[0].IsLast.ShouldBeTrue();
    }

    [Fact]
    public void Pr69993_AccountingPeriodOverlap_IgnoresDisabledPeriods()
    {
        var companyId = Guid.NewGuid();
        var disabledPeriod = new AccountingPeriod(
            Guid.NewGuid(), companyId, "Q1-Disabled", new DateTime(2026, 1, 1), new DateTime(2026, 3, 31));
        disabledPeriod.Disable();

        var activePeriod = new AccountingPeriod(
            Guid.NewGuid(), companyId, "Q1-Active", new DateTime(2026, 1, 1), new DateTime(2026, 3, 31));

        // Active period overlapping only a disabled period is allowed
        Should.NotThrow(() => activePeriod.ValidateNoOverlap(new[] { disabledPeriod }));

        // Disabled period overlapping an active period is also allowed
        Should.NotThrow(() => disabledPeriod.ValidateNoOverlap(new[] { activePeriod }));

        // Two active overlapping periods for same company must throw
        var conflicting = new AccountingPeriod(
            Guid.NewGuid(), companyId, "Feb-Conflict", new DateTime(2026, 2, 1), new DateTime(2026, 2, 28));
        Should.Throw<BusinessException>(() => conflicting.ValidateNoOverlap(new[] { activePeriod }));
    }

    [Fact]
    public void Pr69994_CalculateServiceEndDate_IsInclusiveOneDayBeforeStartPlusMonths()
    {
        // 12 months from 1 Apr 2026 ends on 31 Mar 2027 (not 1 Apr 2027)
        ItemDetailsResolverService.CalculateServiceEndDate(new DateTime(2026, 4, 1), 12)
            .ShouldBe(new DateTime(2027, 3, 31));

        // 1 month from 1 Jan 2026 ends on 31 Jan 2026
        ItemDetailsResolverService.CalculateServiceEndDate(new DateTime(2026, 1, 1), 1)
            .ShouldBe(new DateTime(2026, 1, 31));

        // 0 months returns start date unchanged
        ItemDetailsResolverService.CalculateServiceEndDate(new DateTime(2026, 4, 1), 0)
            .ShouldBe(new DateTime(2026, 4, 1));
    }

    [Fact]
    public void Pr69995_ResolveExchangeRateSide_UsesForSellingOnSalesDoctypes()
    {
        ItemDetailsResolverService.ResolveExchangeRateSide("Sales Invoice").ShouldBe("for_selling");
        ItemDetailsResolverService.ResolveExchangeRateSide("SalesOrder").ShouldBe("for_selling");
        ItemDetailsResolverService.ResolveExchangeRateSide("Quotation").ShouldBe("for_selling");
        ItemDetailsResolverService.ResolveExchangeRateSide("Sales Invoice Item", parentType: "Sales Invoice").ShouldBe("for_selling");

        ItemDetailsResolverService.ResolveExchangeRateSide("Purchase Invoice").ShouldBe("for_buying");
        ItemDetailsResolverService.ResolveExchangeRateSide("PurchaseOrder").ShouldBe("for_buying");
        ItemDetailsResolverService.ResolveExchangeRateSide("Stock Entry").ShouldBe("for_buying");
    }

    [Fact]
    public async Task Pr69996_DebitNote_SkipsSellingPriceValidation()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var item = new Item(itemId, companyId, "ITEM-DN", "Freight Item", ItemType.Service);
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new List<Item> { item }.AsQueryable()));

        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        var pr = new PurchaseReceipt(Guid.NewGuid(), companyId, Guid.NewGuid(), Guid.NewGuid(), "PR-001", new DateTime(2026, 1, 1));
        pr.AddItem(itemId, "Freight Item", 1m, 500m, 0m);
        pr.Submit();
        var prQueryable = new List<PurchaseReceipt> { pr }.AsQueryable();
        prRepo.GetQueryableAsync().Returns(Task.FromResult(prQueryable));
        prRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<PurchaseReceipt, object>>[]>())
            .Returns(Task.FromResult(prQueryable));

        var lines = new[] { new SalesInvoiceManager.SellingPriceLineCheck(itemId, 50m, "Extra charge", 1m, null) };
        var valuation = new StockValuationService(
            Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
            itemRepo,
            Substitute.For<ISettingProvider>());

        // Regular invoice below last purchase rate throws
        await Should.ThrowAsync<BusinessException>(() =>
            SalesInvoiceManager.ValidateDocumentSellingPriceAsync(
                companyId, isReturn: false, isInternalTransfer: false, isInternalCustomer: false,
                exchangeRate: 1m, lines, valuation, itemRepo, prRepo, null, isDebitNote: false));

        // Debit note skips selling price validation even when extra charge rate < last purchase rate
        await Should.NotThrowAsync(() =>
            SalesInvoiceManager.ValidateDocumentSellingPriceAsync(
                companyId, isReturn: false, isInternalTransfer: false, isInternalCustomer: false,
                exchangeRate: 1m, lines, valuation, itemRepo, prRepo, null, isDebitNote: true));
    }

    [Fact]
    public void Pr69998_ZeroCreditDaysDueDate_BlocksNonCreditControllerAndFloorsToBaseDate()
    {
        var postingDate = new DateTime(2026, 4, 1);
        var defaultDueDate = postingDate; // 0 credit days

        // Non-credit controller cannot push due date beyond 0-credit-day template due date
        var ex = Should.Throw<BusinessException>(() =>
            PaymentScheduleValidationService.ValidateDueDateAgainstTemplate(
                dueDate: new DateTime(2026, 4, 15),
                defaultDueDate: defaultDueDate,
                isCreditController: false,
                doctype: "Sales Invoice"));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("customer");

        // Credit controller is allowed
        Should.NotThrow(() =>
            PaymentScheduleValidationService.ValidateDueDateAgainstTemplate(
                dueDate: new DateTime(2026, 4, 15),
                defaultDueDate: defaultDueDate,
                isCreditController: true,
                doctype: "Sales Invoice"));

        // FloorTermDueDate clamps against base date (e.g. bill date), not a later posting date
        var billDate = new DateTime(2026, 3, 20);
        PaymentScheduleValidationService.FloorTermDueDate(new DateTime(2026, 3, 15), billDate)
            .ShouldBe(billDate);
        PaymentScheduleValidationService.FloorTermDueDate(new DateTime(2026, 3, 25), billDate)
            .ShouldBe(new DateTime(2026, 3, 25));
    }

    [Fact]
    public void Pr69265AndPr69266_PricingRule_RemovesSameItemFreeRowAndClearsRuleMarginOnItemChange()
    {
        var rowItemId = Guid.NewGuid();
        var otherFreeItemId = Guid.NewGuid();

        // PR #69265: Same Item rule (freeItemId == null, isSameItem == true) resolves rowItemId for removal
        PricingRuleApplicationService.ResolveFreeItemToRemoveOnRuleReset(
            isSameItem: true, freeItemId: null, rowItemId: rowItemId)
            .ShouldBe(rowItemId);

        // Explicit free item rule resolves freeItemId
        PricingRuleApplicationService.ResolveFreeItemToRemoveOnRuleReset(
            isSameItem: false, freeItemId: otherFreeItemId, rowItemId: rowItemId)
            .ShouldBe(otherFreeItemId);

        // dontEnforceFreeItemQty disables removal
        PricingRuleApplicationService.ResolveFreeItemToRemoveOnRuleReset(
            isSameItem: true, freeItemId: null, rowItemId: rowItemId, dontEnforceFreeItemQty: true)
            .ShouldBeNull();

        // PR #69266: clears margin set by previous item's pricing rule when row's item changes
        var cleared = PricingRuleApplicationService.ResetPricingRuleMarginOnItemChange(
            hasAppliedPricingRules: true, currentMarginType: "Percentage", currentMarginRateOrAmount: 15m);
        cleared.MarginType.ShouldBeNull();
        cleared.MarginRateOrAmount.ShouldBe(0m);

        // Keeps manual margin untouched when no pricing rules were applied
        var kept = PricingRuleApplicationService.ResetPricingRuleMarginOnItemChange(
            hasAppliedPricingRules: false, currentMarginType: "Amount", currentMarginRateOrAmount: 25m);
        kept.MarginType.ShouldBe("Amount");
        kept.MarginRateOrAmount.ShouldBe(25m);
    }

    [Fact]
    public void Pr70230_ItemValidateSeriesFormat_ChecksCharactersSeparatorsFieldsAndPrefix()
    {
        var batchFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "item", "batch_id", "expiry_date" };

        // Valid series passes and trims whitespace
        Item.ValidateSeriesFormat("  BATCH-.YYYY.-.#####  ", "Batch Number Series", "Batch", batchFields)
            .ShouldBe("BATCH-.YYYY.-.#####");
        Item.ValidateSeriesFormat("{item}.-.####", "Batch Number Series", "Batch", batchFields)
            .ShouldBe("{item}.-.####");

        // Running number joined to text without dot fails with suggestion
        var joinedEx = Should.Throw<BusinessException>(() =>
            Item.ValidateSeriesFormat("SN-####", "Serial Number Series", "Serial No"));
        (joinedEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("SN-.####");

        // Multiple running numbers fail
        var multiEx = Should.Throw<BusinessException>(() =>
            Item.ValidateSeriesFormat("SN-.##.-.###", "Serial Number Series", "Serial No"));
        (multiEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("more than one running number");

        // Disallowed character fails
        var charEx = Should.Throw<BusinessException>(() =>
            Item.ValidateSeriesFormat("SN@-.####", "Serial Number Series", "Serial No"));
        (charEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("@");

        // Wrong field name suggests alias {item} for {item_code} on Batch
        var fieldEx = Should.Throw<BusinessException>(() =>
            Item.ValidateSeriesFormat("{item_code}.-.####", "Batch Number Series", "Batch", batchFields));
        (fieldEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("{item}");

        // Missing meaningful prefix before running number fails
        var prefixEx = Should.Throw<BusinessException>(() =>
            Item.ValidateSeriesFormat("---.####", "Serial Number Series", "Serial No"));
        (prefixEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("SN-.####");
    }

    [Fact]
    public async Task Pr67736_ProcessDeferredAccounting_RejectsAccountFromDifferentCompany()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var accountInB = new Account(Guid.NewGuid(), companyB, "2100", "Deferred Rev B", AccountType.Liability);

        var pdaRepo = Substitute.For<IRepository<ProcessDeferredAccounting, Guid>>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();

        accountRepo.FindAsync(accountInB.Id).Returns(Task.FromResult<Account?>(accountInB));

        var deferredService = new DeferredAccountingService(jeRepo, siRepo, piRepo, fyRepo, companyRepo);
        var appService = new ProcessDeferredAccountingAppService(
            pdaRepo, companyRepo, accountRepo, siRepo, piRepo, jeRepo, deferredService);

        var ex = await Should.ThrowAsync<BusinessException>(() => appService.CreateAsync(new CreateProcessDeferredAccountingDto
        {
            CompanyId = companyA,
            AccountId = accountInB.Id,
            Type = DeferredAccountingType.Income,
            PostingDate = new DateTime(2026, 3, 31),
            StartDate = new DateTime(2026, 3, 1),
            EndDate = new DateTime(2026, 3, 31),
        }));

        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("does not belong");
    }

    [Fact]
    public void Pr69590_AssetReturnCancel_RefusesWhenDepreciationBookedAfterSaleDate()
    {
        var saleDate = new DateTime(2026, 3, 15);

        // Depreciation booked after sale date blocks cancelling the return
        var ex = Should.Throw<BusinessException>(() =>
            AssetLifecycleManager.ValidateAssetReturnCancellation(
                isReturn: true,
                isInternalTransfer: false,
                saleDate: saleDate,
                items: new[] { (1, "ASS-001", true, (DateTime?)new DateTime(2026, 3, 31)) }));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("ASS-001");

        // Depreciation on or before sale date is allowed
        Should.NotThrow(() =>
            AssetLifecycleManager.ValidateAssetReturnCancellation(
                isReturn: true,
                isInternalTransfer: false,
                saleDate: saleDate,
                items: new[] { (1, "ASS-001", true, (DateTime?)new DateTime(2026, 3, 15)) }));

        // Internal transfer skips check
        Should.NotThrow(() =>
            AssetLifecycleManager.ValidateAssetReturnCancellation(
                isReturn: true,
                isInternalTransfer: true,
                saleDate: saleDate,
                items: new[] { (1, "ASS-001", true, (DateTime?)new DateTime(2026, 4, 30)) }));
    }

    [Fact]
    public void Pr69815_PickList_ClosedSalesOrderReleasesHoldAndBundleReservedStockBlocksRowClose()
    {
        // Closed Sales Order or closed row is treated as settled so Pick List releases held stock
        PickListManager.IsSalesOrderRowSettledForPickList(10m, 2m, isRowClosed: false, DocumentStatus.Closed).ShouldBeTrue();
        PickListManager.IsSalesOrderRowSettledForPickList(10m, 2m, isRowClosed: true, DocumentStatus.Submitted).ShouldBeTrue();
        PickListManager.IsSalesOrderRowSettledForPickList(10m, 10m, isRowClosed: false, DocumentStatus.Submitted).ShouldBeTrue();
        PickListManager.IsSalesOrderRowSettledForPickList(10m, 2m, isRowClosed: false, DocumentStatus.Submitted).ShouldBeFalse();

        // Product Bundle row with reserved stock on one of its packed child rows cannot be closed
        var parentRowId = Guid.NewGuid();
        var packedRow1 = Guid.NewGuid();
        var packedRow2 = Guid.NewGuid();

        var ex = Should.Throw<BusinessException>(() =>
            PickListManager.ValidateSalesOrderRowCloseNoReservedStock(
                rowIdx: 1,
                itemCode: "BUNDLE-01",
                rowId: parentRowId,
                packedRowIds: new[] { packedRow1, packedRow2 },
                hasReservedStock: id => id == packedRow2));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("reserved stock");

        Should.NotThrow(() =>
            PickListManager.ValidateSalesOrderRowCloseNoReservedStock(
                rowIdx: 1,
                itemCode: "BUNDLE-01",
                rowId: parentRowId,
                packedRowIds: new[] { packedRow1, packedRow2 },
                hasReservedStock: _ => false));
    }

    [Fact]
    public void Pr69579_Subcontracting_SuppliesOnlyJobCardOperationMaterials()
    {
        var woBomId = Guid.NewGuid();
        var opRowA = Guid.NewGuid();
        var opRowB = Guid.NewGuid();

        var bomMaterials = new[]
        {
            (ItemId: Guid.NewGuid(), Op: (string?)"Cutting", OpRowId: (Guid?)opRowA),
            (ItemId: Guid.NewGuid(), Op: (string?)"Painting", OpRowId: (Guid?)opRowB),
        };

        var filtered = SubcontractingManager.FilterBomMaterialsForJobCard(
            bomMaterials, woBomId, woBomId, "Painting", opRowB,
            m => m.Op, m => m.OpRowId);

        filtered.Count.ShouldBe(1);
        filtered[0].Op.ShouldBe("Painting");

        // Different BOM returns all materials untouched
        var otherBom = SubcontractingManager.FilterBomMaterialsForJobCard(
            bomMaterials, Guid.NewGuid(), woBomId, "Painting", opRowB,
            m => m.Op, m => m.OpRowId);
        otherBom.Count.ShouldBe(2);
    }

    [Fact]
    public void Pr70116AndPr70117_Taxes_ValidatesRateBandsOnExclusiveRateAndResolvesOrderDate()
    {
        // PR #70117: Item rate 110 with 10% inclusive tax -> exclusive rate is 100.
        // Low-band template applies up to 100; high-band applies above 100.
        IReadOnlyList<string> BandResolver(decimal netRate) =>
            netRate <= 100m ? new[] { "GST-5" } : new[] { "GST-12" };

        var changed = TaxesAndTotalsService.ValidateItemTaxTemplateOnExclusiveRate(
            itemRate: 110m,
            inclusiveTaxRatePercent: 10m,
            currentTemplate: "GST-12",
            getValidTemplatesForRate: BandResolver);

        changed.ExclusiveRate.ShouldBe(100m);
        changed.TemplateChanged.ShouldBeTrue();
        changed.ResolvedTemplate.ShouldBe("GST-5");

        // Already matching band returns TemplateChanged = false
        var unchanged = TaxesAndTotalsService.ValidateItemTaxTemplateOnExclusiveRate(
            itemRate: 110m,
            inclusiveTaxRatePercent: 10m,
            currentTemplate: "GST-5",
            getValidTemplatesForRate: BandResolver);
        unchanged.TemplateChanged.ShouldBeFalse();

        // PR #70116: Order without posting_date falls back to transaction_date for dated Tax Rules
        var txDate = new DateTime(2026, 6, 15, 14, 30, 0);
        TaxesAndTotalsService.ResolveTaxRuleEffectiveDate(null, txDate).ShouldBe(new DateTime(2026, 6, 15));
        TaxesAndTotalsService.ResolveTaxRuleEffectiveDate(new DateTime(2026, 6, 20), txDate).ShouldBe(new DateTime(2026, 6, 20));
    }

    [Fact]
    public void Pr66229_GetAdvances_RequiresBothPaymentEntryAndJournalEntryReadPermissions()
    {
        var compA = Guid.NewGuid();
        var compB = Guid.NewGuid();

        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateGetAdvancesAccess(
                ignorePermissions: false, hasPaymentEntryReadPermission: true, hasJournalEntryReadPermission: false));

        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateGetAdvancesAccess(
                ignorePermissions: false, hasPaymentEntryReadPermission: false, hasJournalEntryReadPermission: true));

        // Disallowed company rejected
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateGetAdvancesAccess(
                ignorePermissions: false, hasPaymentEntryReadPermission: true, hasJournalEntryReadPermission: true,
                companyId: compB, allowedCompanyIds: new HashSet<Guid> { compA }));

        // Permitted caller succeeds; ignorePermissions bypasses check
        Should.NotThrow(() =>
            TransactionValidationService.ValidateGetAdvancesAccess(
                ignorePermissions: false, hasPaymentEntryReadPermission: true, hasJournalEntryReadPermission: true,
                companyId: compA, allowedCompanyIds: new HashSet<Guid> { compA }));

        Should.NotThrow(() =>
            TransactionValidationService.ValidateGetAdvancesAccess(
                ignorePermissions: true, hasPaymentEntryReadPermission: false, hasJournalEntryReadPermission: false));
    }

    [Fact]
    public void Pr69632_ProjectTask_CompleteFromTimesheetUsesLastCompletedLogDateCappedAtToday()
    {
        var task = new ProjectTask(Guid.NewGuid(), Guid.NewGuid(), "TASK-001", "Build Migration");
        task.Start();

        // Last completed log ended 3 days ago; submitting timesheet today records 3 days ago
        var logDate = new DateTime(2026, 5, 10, 17, 30, 0);
        var today = new DateTime(2026, 5, 13);
        task.CompleteFromTimesheet(logDate, today);

        task.Status.ShouldBe(ProjectTaskStatus.Completed);
        task.Progress.ShouldBe(100);
        task.ActualEndDate.ShouldBe(new DateTime(2026, 5, 10));

        // Future log date is capped at today
        var task2 = new ProjectTask(Guid.NewGuid(), Guid.NewGuid(), "TASK-002", "Future Log Task");
        task2.CompleteFromTimesheet(new DateTime(2026, 5, 20), today);
        task2.ActualEndDate.ShouldBe(today);
    }

    [Fact]
    public void Pr69398AndPr69399_Timesheet_ResolvesStartDateRateAndBlocksSubmitWhenMissing()
    {
        var startDate = new DateTime(2026, 4, 1);
        DateTime? queriedDate = null;

        // Fetches rate on timesheet start_date (not today)
        var resolved = Timesheet.ResolveExchangeRateForStartDate(
            "USD", "MYR", currentExchangeRate: 0m, startDate: startDate,
            getExchangeRate: (_, _, d) => { queriedDate = d; return 4.45m; });
        resolved.ShouldBe(4.45m);
        queriedDate.ShouldBe(startDate);

        // Foreign draft with fallback rate 1 and no Currency Exchange record resolves to 0 -> blocked on submit
        var missing = Timesheet.ResolveExchangeRateForStartDate(
            "USD", "MYR", currentExchangeRate: 1m, startDate: startDate,
            getExchangeRate: (_, _, _) => 0m);
        missing.ShouldBe(0m);

        var ex = Should.Throw<BusinessException>(() =>
            Timesheet.ValidateExchangeRateForSubmit("USD", "MYR", missing, startDate));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("2026-04-01");

        // Company currency always returns 1 and passes validation
        Timesheet.ResolveExchangeRateForStartDate("MYR", "MYR", 0m, startDate).ShouldBe(1m);
        Should.NotThrow(() => Timesheet.ValidateExchangeRateForSubmit("MYR", "MYR", 1m, startDate));
    }

    [Fact]
    public void Pr70001AndPr70004_SubcontractingInward_CancelGuardAndPostDeliveryReservation()
    {
        // PR #70001: Manufacturing Stock Entry with delivered FG reservation cannot cancel
        var ex = Should.Throw<BusinessException>(() =>
            SubcontractingInwardOrder.ValidateManufactureCancelNotDelivered(
                hasSubcontractingInwardOrder: true,
                stockEntryPurpose: "Manufacture",
                hasDeliveredFinishedGoodReservation: true,
                inwardOrderNumber: "SCIO-001"));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("SCIO-001");

        // Allowed once delivery is cancelled (no delivered qty)
        Should.NotThrow(() =>
            SubcontractingInwardOrder.ValidateManufactureCancelNotDelivered(
                hasSubcontractingInwardOrder: true,
                stockEntryPurpose: "Manufacture",
                hasDeliveredFinishedGoodReservation: false,
                inwardOrderNumber: "SCIO-001"));

        // PR #70004: producedQty already counts delivered qty -> remaining 4 of 10 reserved (not 10 - 6 - 4 = 0)
        WorkOrderManager.CalculateInwardFinishedGoodQtyToReserve(
            stockQty: 10m, producedQty: 6m, availableQtyToReserve: 4m)
            .ShouldBe(4m);

        // Precision comparison avoids float drift rejecting exact availability
        WorkOrderManager.CalculateInwardFinishedGoodQtyToReserve(
            stockQty: 10m, producedQty: 7m, availableQtyToReserve: 2.99999m, precision: 4)
            .ShouldBe(3m);
    }

    [Fact]
    public void Pr70003Pr69226Pr69905AndPr69867_SubcontractingCostingRowOrderAndHtmlEscaping()
    {
        // PR #70003: Service cost includes Purchase Invoice amount difference
        SubcontractingManager.CalculateServiceCostWithInvoiceDifference(
            serviceCostPerQty: 10m, serviceQty: 5m, amountDifferenceWithPurchaseInvoice: 12.50m)
            .ShouldBe(62.50m);

        SubcontractingManager.ShouldRevalueSubcontractingReceiptOnPrCancel(Guid.NewGuid(), new[] { 0m, 12.50m })
            .ShouldBeTrue();
        SubcontractingManager.ShouldRevalueSubcontractingReceiptOnPrCancel(Guid.NewGuid(), new[] { 0m, 0m })
            .ShouldBeFalse();

        // PR #69226: Secondary item valuation qty nets out process loss before cost distribution
        SubcontractingManager.ComputeSecondaryValuationNetQty(receivedQty: 10m, processLossQty: 2m)
            .ShouldBe(8m);

        // PR #69905: Deterministic transfer row ordering includes child row idx
        var ts = new DateTime(2026, 4, 1, 10, 0, 0);
        var rows = new[]
        {
            (Name: "Row3", Post: ts, Created: ts, Idx: 3),
            (Name: "Row1", Post: ts, Created: ts, Idx: 1),
            (Name: "Row2", Post: ts, Created: ts, Idx: 2),
        };
        var ordered = SubcontractingManager.OrderTransferRowsForComponentConsumption(
            rows, r => r.Post, r => r.Created, r => r.Idx);
        ordered.Select(r => r.Name).ShouldBe(new[] { "Row1", "Row2", "Row3" });

        // PR #69867: Serial and batch labels HTML-escaped for server report PDFs
        StockEntryManager.EscapeSerialBatchReportLabel("<script>SN&1</script>")
            .ShouldBe("&lt;script&gt;SN&amp;1&lt;/script&gt;");
    }

    [Fact]
    public void Pr69694_ImmutableLedgerReversal_BooksAndValidatesOnCancellationDate()
    {
        var originalDate = new DateTime(2026, 1, 15);
        var cancelDate = new DateTime(2026, 4, 1);

        // Immutable ledger enabled -> reversal booked & validated on cancellation date with IsCancelled=false
        var immutable = DocumentPostingOrchestrator.ResolveReversalDates(
            immutableLedgerEnabled: true, originalPostingDate: originalDate, explicitPostingDate: null, cancellationDate: cancelDate);
        immutable.ReversalPostingDate.ShouldBe(cancelDate);
        immutable.ValidationDate.ShouldBe(cancelDate);
        immutable.MarkCancelled.ShouldBeFalse();

        // Standard ledger -> reversal uses original posting date with IsCancelled=true
        var standard = DocumentPostingOrchestrator.ResolveReversalDates(
            immutableLedgerEnabled: false, originalPostingDate: originalDate, explicitPostingDate: null, cancellationDate: cancelDate);
        standard.ReversalPostingDate.ShouldBe(originalDate);
        standard.ValidationDate.ShouldBe(originalDate);
        standard.MarkCancelled.ShouldBeTrue();
    }

    [Fact]
    public void Pr69546_UnreconcilePayment_ValidatesVoucherPermsAndPopulatesAllocationsFromLedger()
    {
        // Missing voucher write permission rejected
        Should.Throw<BusinessException>(() =>
            PaymentReconciliationEngine.ValidateUnreconcilePaymentPermissions(
                ignorePermissions: false, "Payment Entry", "PE-001", hasVoucherWritePermission: false,
                allocations: new[] { ("Sales Invoice", "SI-001", true) }));

        // Missing user permission on reference doc rejected
        Should.Throw<BusinessException>(() =>
            PaymentReconciliationEngine.ValidateUnreconcilePaymentPermissions(
                ignorePermissions: false, "Payment Entry", "PE-001", hasVoucherWritePermission: true,
                allocations: new[] { ("Sales Invoice", "SI-001", false) }));

        // Ledger allocation lookup overwrites client fields & blocks unlinked references
        var accountId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var ledger = new[]
        {
            new UnreconcileLedgerAllocation("Sales Invoice", "SI-001", accountId, "Customer", partyId, 250m, "MYR"),
        };

        var resolved = PaymentReconciliationEngine.ResolveUnreconcileAllocationsFromLedger(
            "Payment Entry", "PE-001",
            requestedAllocations: new[] { (1, "Sales Invoice", "SI-001") },
            ledgerAllocations: ledger);
        resolved.Count.ShouldBe(1);
        resolved[0].AllocatedAmount.ShouldBe(250m);
        resolved[0].AccountId.ShouldBe(accountId);

        var ex = Should.Throw<BusinessException>(() =>
            PaymentReconciliationEngine.ResolveUnreconcileAllocationsFromLedger(
                "Payment Entry", "PE-001",
                requestedAllocations: new[] { (1, "Sales Invoice", "SI-FORGED") },
                ledgerAllocations: ledger));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("SI-FORGED");
    }

    [Fact]
    public void Pr69481Pr69155Pr69178AndPr69641_GuardsOutstandingLookupClosedSourcePackedBatchAndSalesPersonUrl()
    {
        // PR #69481: JE get_outstanding only allows JE/SI/PI and enforces doc read permission
        TransactionValidationService.ValidateJournalEntryOutstandingLookup("Customer", "CUST-1", true).ShouldBeFalse();
        TransactionValidationService.ValidateJournalEntryOutstandingLookup("Sales Invoice", "SI-1", true).ShouldBeTrue();
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateJournalEntryOutstandingLookup("Purchase Invoice", "PI-1", false));

        // PR #69155: Closed source row blocks regular submit, allows returns, and allows excluded receipt link
        var closedPoRow = Guid.NewGuid();
        var closedSet = new HashSet<Guid> { closedPoRow };

        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateClosedSourceRows(
                isSubmitted: true, isReturn: false,
                rows: new[] { (1, (Guid?)closedPoRow, false) },
                closedSourceRowIds: closedSet));

        Should.NotThrow(() =>
            TransactionValidationService.ValidateClosedSourceRows(
                isSubmitted: true, isReturn: true,
                rows: new[] { (1, (Guid?)closedPoRow, false) },
                closedSourceRowIds: closedSet));

        Should.NotThrow(() =>
            TransactionValidationService.ValidateClosedSourceRows(
                isSubmitted: true, isReturn: false,
                rows: new[] { (1, (Guid?)closedPoRow, true) },
                closedSourceRowIds: closedSet));

        // PR #69178: Packed bundle rows included alongside item rows for batch field validation
        var combined = SerialBatchBundleValidationService.CollectRowsForBatchFieldValidation(
            new[] { "MAIN-1" }, new[] { "PACKED-1", "PACKED-2" });
        combined.ShouldBe(new[] { "MAIN-1", "PACKED-1", "PACKED-2" });

        // PR #69641: Sales Person name properly URL-encoded in linked Customers list URL
        TransactionValidationService.BuildLinkedCustomersUrlForSalesPerson("/app/customer", "Ali & Co / #1")
            .ShouldBe("/app/customer?sales_person=Ali%20%26%20Co%20%2F%20%231");
    }

    [Fact]
    public void Pr69352AndPr69353_TaxWithholding_KeepsChargeableInJournalBaseAndExcludesValuationFromGrossTotal()
    {
        var partyAcc = Guid.NewGuid();
        var freightAcc = Guid.NewGuid();
        var gstAcc = Guid.NewGuid();
        var tdsAcc = Guid.NewGuid();

        // PR #69352: Chargeable expense (Freight 1000) stays in base; Tax (GST 60), Party, and TDS rows excluded
        var rows = new[]
        {
            (freightAcc, (string?)"Chargeable", 1000m, 0m, false),
            (gstAcc, (string?)"Tax", 60m, 0m, false),
            (partyAcc, (string?)"Payable", 0m, 960m, false),
            (tdsAcc, (string?)"Tax", 0m, 100m, true),
        };
        TaxWithholdingService.CalculateJournalTdsBase(rows, partyAcc).ShouldBe(1000m);

        // PR #69353: Valuation charges excluded from Gross Total base; Total & Valuation and Total kept
        var taxRows = new[]
        {
            (60m, (string?)"Total", false),
            (150m, (string?)"Valuation", false),
            (40m, (string?)"Valuation and Total", false),
            (25m, (string?)"Total", true),
        };
        TaxWithholdingService.CalculateGrossTotalTaxAddition(taxRows).ShouldBe(100m);
    }

    [Fact]
    public void Pr67764_EarlyPaymentDiscountLoss_BooksNegativeRoundingAndRequiresRoundOffAccount()
    {
        var roundOffAcc = Guid.NewGuid();
        var costCenter = Guid.NewGuid();

        // Negative rounding difference (-0.02) must still produce a deduction row
        var row = PaymentEntryManager.ResolvePendingEarlyPaymentDiscountLoss(
            discountAmount: 100.00m,
            baseTotalDiscountLoss: 100.02m,
            isPay: false,
            bookTaxDiscountLoss: true,
            roundOffAccountId: roundOffAcc,
            defaultDiscountAccountId: null,
            costCenterId: costCenter);

        row.ShouldNotBeNull();
        row.AccountId.ShouldBe(roundOffAcc);
        row.Amount.ShouldBe(-0.02m);

        // Missing Round Off Account when bookTaxDiscountLoss=true throws
        Should.Throw<BusinessException>(() =>
            PaymentEntryManager.ResolvePendingEarlyPaymentDiscountLoss(
                discountAmount: 100.00m,
                baseTotalDiscountLoss: 99.98m,
                isPay: true,
                bookTaxDiscountLoss: true,
                roundOffAccountId: null,
                defaultDiscountAccountId: Guid.NewGuid(),
                costCenterId: costCenter));
    }

    [Fact]
    public void Pr69643Pr69568Pr69682Pr69662Pr69661AndPr69497_StockPostingDivisionalLossBomVarianceAndBundles()
    {
        var sourceTime = new DateTime(2026, 4, 10, 12, 0, 0);

        // PR #69643 / #69568 / #69567: Disassemble / End-Transit before source posting datetime throws
        Should.Throw<BusinessException>(() =>
            StockEntryManager.ValidateLinkedStockEntryPostingDateTime(
                new DateTime(2026, 4, 10, 11, 59, 0), sourceTime, "STE-OUT-001"));
        Should.NotThrow(() =>
            StockEntryManager.ValidateLinkedStockEntryPostingDateTime(
                sourceTime, sourceTime, "STE-OUT-001"));

        // PR #69682: Divisional loss booked DR lossAccount, CR expenseAccount
        var lossAcc = Guid.NewGuid();
        var expAcc = Guid.NewGuid();
        var glDir = SubcontractingManager.ResolveDivisionalLossGlDirection(25m, lossAcc, expAcc);
        glDir.DebitAccountId.ShouldBe(lossAcc);
        glDir.CreditAccountId.ShouldBe(expAcc);
        glDir.Amount.ShouldBe(25m);

        // PR #69662: BOM Variance consumed qty counts only consumption Stock Entries (excludes returns)
        var woId = Guid.NewGuid();
        var rmId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var consumed = WorkOrderManager.CalculateBomVarianceConsumedQtyByItem(new[]
        {
            (woId, "Manufacture", true, (Guid?)whId, rmId, (Guid?)null, 10m),
            (woId, "Material Transfer for Manufacture", true, (Guid?)whId, rmId, (Guid?)null, 4m),
            (woId, "Manufacture", true, (Guid?)null, rmId, (Guid?)null, 10m), // target FG row ignored
        }, woId);
        consumed[rmId].ShouldBe(10m);

        // PR #69661: Packed item requested qty uses stock_qty
        MaterialRequestManager.ResolvePackedItemRequestedQtyContribution(qty: 2m, stockQty: 24m, isPackedItem: true)
            .ShouldBe(24m);
        MaterialRequestManager.ResolvePackedItemRequestedQtyContribution(qty: 2m, stockQty: 24m, isPackedItem: false)
            .ShouldBe(2m);

        // PR #69497: Rejected-only internal return promotes rejected bundle to primary package
        var rejBundle = Guid.NewGuid();
        var accBundle = Guid.NewGuid();
        var rejOnly = SerialBatchBundleValidationService.ResolveReturnedSourceBundles(null, rejBundle);
        rejOnly.PrimaryBundleId.ShouldBe(rejBundle);
        rejOnly.IncludeBundleId.ShouldBeNull();

        var both = SerialBatchBundleValidationService.ResolveReturnedSourceBundles(accBundle, rejBundle);
        both.PrimaryBundleId.ShouldBe(accBundle);
        both.IncludeBundleId.ShouldBe(rejBundle);
    }

    [Fact]
    public void Pr69397Pr69396AndPr69413_MaterialRequestPendingPickBatchSplitSerialsAndPickListOverTransfer()
    {
        // PR #69397: Pending pick qty subtracts ordered_qty plus only untransferred qty from open Pick Lists
        MaterialRequestManager.CalculatePendingPickQty(
            stockQty: 100m,
            orderedQty: 40m,
            openSubmittedPickListRows: new[] { (PickedQty: 50m, TransferredQty: 40m), (PickedQty: 20m, TransferredQty: 0m) })
            .ShouldBe(30m); // 100 - 40 - (10 + 20)

        // PR #69396: Serialized batch split preserves exact picked serial nos in the new batch
        var newBatchId = Guid.NewGuid();
        var serialEntries = BatchSplitManager.BuildSplitInwardEntries(
            hasSerialNo: true, newBatchId: newBatchId, splitQty: 2m, outwardSerialNos: new[] { "SN-01", "SN-02" });
        serialEntries.Count.ShouldBe(2);
        serialEntries.Select(e => e.SerialNo).ShouldBe(new[] { "SN-01", "SN-02" });
        serialEntries.ShouldAllBe(e => e.BatchId == newBatchId && e.Qty == 1m);

        var nonSerialEntries = BatchSplitManager.BuildSplitInwardEntries(
            hasSerialNo: false, newBatchId: newBatchId, splitQty: 5m, outwardSerialNos: null);
        nonSerialEntries.Count.ShouldBe(1);
        nonSerialEntries[0].SerialNo.ShouldBeNull();
        nonSerialEntries[0].Qty.ShouldBe(5m);

        // PR #69413: Over-transfer on row 1 must NOT mark Pick List Completed while row 2 is untransferred
        PickListManager.ResolvePickListTransferStatus(new[]
        {
            (PickedQty: 10m, TransferredQty: 12m),
            (PickedQty: 5m, TransferredQty: 3m),
        }).ShouldBe("Partially Transferred");

        PickListManager.ResolvePickListTransferStatus(new[]
        {
            (PickedQty: 10m, TransferredQty: 12m),
            (PickedQty: 5m, TransferredQty: 5m),
        }).ShouldBe("Completed");

        // Holding qty floors at 0 when over-transferred
        PickListManager.ComputePickListRowHoldingQty(
            isSubmitted: true, stockQty: 10m, pickedQty: 10m, deliveredQty: 0m, transferredQty: 12m)
            .ShouldBe(0m);
        PickListManager.ComputePickListRowHoldingQty(
            isSubmitted: true, stockQty: 10m, pickedQty: 10m, deliveredQty: 2m, transferredQty: 3m)
            .ShouldBe(5m);
    }

    [Fact]
    public void Pr68461Pr69228Pr62752AndPr65793_SubAssemblyWoQtyClonedBundleAndBankClearancePerms()
    {
        var soId = Guid.NewGuid();
        var currentWoId = Guid.NewGuid();

        // PR #68461: Sub-assembly Work Orders excluded from ordered qty against Sales Order
        WorkOrderManager.CalculateOrderedQtyAgainstSalesOrder(soId, currentWoId, new[]
        {
            (Guid.NewGuid(), (Guid?)soId, true, (Guid?)null, 5m),
            (Guid.NewGuid(), (Guid?)soId, true, (Guid?)Guid.NewGuid(), 10m), // sub-assembly excluded
            (currentWoId, (Guid?)soId, true, (Guid?)null, 3m), // self excluded
        }).ShouldBe(5m);

        // PR #69228: Cloned transfer bundle clears VoucherDetailId when voucher type changes
        var detailId = Guid.NewGuid();
        SerialBatchBundleValidationService.ResolveClonedTransferVoucherDetailId("Delivery Note", "Purchase Receipt", detailId)
            .ShouldBeNull();
        SerialBatchBundleValidationService.ResolveClonedTransferVoucherDetailId("Stock Entry", "Stock Entry", detailId)
            .ShouldBe(detailId);

        // PR #62752: Bank Clearance requires Account + Bank Account read permissions
        var accId = Guid.NewGuid();
        var bankAccId = Guid.NewGuid();
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateBankClearanceAccess(accId, hasAccountReadPermission: false));
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateBankClearanceAccess(accId, hasAccountReadPermission: true, bankAccountId: bankAccId, hasBankAccountReadPermission: false));
        Should.NotThrow(() =>
            TransactionValidationService.ValidateBankClearanceAccess(accId, hasAccountReadPermission: true, bankAccountId: bankAccId, hasBankAccountReadPermission: true));

        // PR #65793: Process Payment Reconciliation count lookup requires document read permission
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateProcessPaymentReconciliationReadAccess("PPR-001", hasDocumentReadPermission: false));
        Should.NotThrow(() =>
            TransactionValidationService.ValidateProcessPaymentReconciliationReadAccess("PPR-001", hasDocumentReadPermission: true));
    }

    [Fact]
    public void Pr69663Pr69582Pr65443Pr69646Pr70098AndPr70096_ItemPricesTaxCategoryBlanketOrderAndPermissions()
    {
        // PR #69663: BOM rate in company currency and purchase returns excluded from Last Purchase Rate
        ItemDetailsResolverService.CalculateItemBomRateInCompanyCurrency(baseTotalCost: 4500m, bomQuantity: 10m)
            .ShouldBe(450m);
        ItemDetailsResolverService.IsEligibleForItemPricesLastPurchaseRate("Purchase Receipt", isReturn: true).ShouldBeFalse();
        ItemDetailsResolverService.IsEligibleForItemPricesLastPurchaseRate("Purchase Invoice", isReturn: false, updateStock: false).ShouldBeFalse();
        ItemDetailsResolverService.IsEligibleForItemPricesLastPurchaseRate("Purchase Invoice", isReturn: false, updateStock: true).ShouldBeTrue();
        ItemDetailsResolverService.IsEligibleForItemPricesLastPurchaseRate("Purchase Order", isReturn: true).ShouldBeTrue();

        // PR #69582: Address without tax category falls back to party tax category (or POS profile), requiring select perm
        TaxesAndTotalsService.ResolveAddressTaxCategory(
            explicitTaxCategory: null, addressTaxCategory: null, partyType: "Customer",
            partyTaxCategory: "SST-Standard", hasPartySelectPermission: true)
            .ShouldBe("SST-Standard");

        TaxesAndTotalsService.ResolveAddressTaxCategory(
            explicitTaxCategory: null, addressTaxCategory: null, partyType: "Customer",
            partyTaxCategory: null, hasPartySelectPermission: true, posProfileTaxCategory: "POS-Tax")
            .ShouldBe("POS-Tax");

        Should.Throw<BusinessException>(() =>
            TaxesAndTotalsService.ResolveAddressTaxCategory(
                explicitTaxCategory: null, addressTaxCategory: null, partyType: "Supplier",
                partyTaxCategory: "Import", hasPartySelectPermission: false));

        // PR #65443: Blanket order rate retained on qty change when no pricing rules apply
        TaxesAndTotalsService.ResolveEffectiveBaseRateWithBlanketOrder(
            priceListRate: 100m, blanketOrderRate: 85m, conversionFactor: 2m, hasAppliedPricingRules: false)
            .ShouldBe(170m);
        TaxesAndTotalsService.ResolveEffectiveBaseRateWithBlanketOrder(
            priceListRate: 100m, blanketOrderRate: 85m, conversionFactor: 2m, hasAppliedPricingRules: true)
            .ShouldBe(100m);

        // PR #69646: Non-company billing address requires Address read permission; company's own address allowed
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateBillingAddressRenderAccess(
                ignorePermissions: false, isLinkedToCompany: false, hasAddressReadPermission: false, "ADDR-OTHER"));
        Should.NotThrow(() =>
            TransactionValidationService.ValidateBillingAddressRenderAccess(
                ignorePermissions: false, isLinkedToCompany: true, hasAddressReadPermission: false, "ADDR-CO"));

        // PR #70098: Pick List search filters by Pick List, Sales Order, and Customer user permissions
        var pl1 = Guid.NewGuid();
        var pl2 = Guid.NewGuid();
        var so1 = Guid.NewGuid();
        var so2 = Guid.NewGuid();
        var custA = Guid.NewGuid();
        var custB = Guid.NewGuid();

        var searchRows = new[]
        {
            (Pl: pl1, So: (Guid?)so1, Cust: (Guid?)custA),
            (Pl: pl2, So: (Guid?)so2, Cust: (Guid?)custB),
        };
        var permitted = PickListManager.FilterPickListSearchRowsByUserPermissions(
            searchRows, r => r.Pl, r => r.So, r => r.Cust,
            allowedCustomerIds: new HashSet<Guid> { custA });
        permitted.Count.ShouldBe(1);
        permitted[0].Pl.ShouldBe(pl1);

        // PR #70096: make_production_plan requires both SO read and Production Plan create permissions
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateMakeProductionPlanAccess(false, true, "SO-001"));
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateMakeProductionPlanAccess(true, false, "SO-001"));
        Should.NotThrow(() =>
            TransactionValidationService.ValidateMakeProductionPlanAccess(true, true, "SO-001"));
    }

    [Fact]
    public void Pr69988_70035_70037_70050_70097_70103_ManufacturingQiItemMergePickListAndOrderUpdateParity()
    {
        // PR #70037: Job-card manufacture entry subtracts processLossQty before clamping to remainingQty
        var withJobCard = JobCardManager.CalculateOperationCostForManufactureEntry(
            remainingCost: 500m,
            remainingQty: 10m,
            entryQty: 8m,
            hasJobCard: true,
            processLossQty: 2m);
        withJobCard.EffectiveQty.ShouldBe(6m);
        withJobCard.OperatingCost.ShouldBe(300m);

        var withoutJobCard = JobCardManager.CalculateOperationCostForManufactureEntry(
            remainingCost: 500m,
            remainingQty: 10m,
            entryQty: 8m,
            hasJobCard: false,
            processLossQty: 2m);
        withoutJobCard.EffectiveQty.ShouldBe(8m);
        withoutJobCard.OperatingCost.ShouldBe(400m);

        // PR #70050: Semi-FG completed qty takes max(manufacturedQty, totalCompletedQty) on submitted non-corrective Job Cards
        var semiFgCompleted = JobCardManager.CalculateSemiFgCompletedQty(new[]
        {
            (IsSubmitted: true, IsCorrectiveJobCard: false, ManufacturedQty: 12m, TotalCompletedQty: 8m),
            (IsSubmitted: true, IsCorrectiveJobCard: false, ManufacturedQty: 4m, TotalCompletedQty: 9m),
            (IsSubmitted: true, IsCorrectiveJobCard: true, ManufacturedQty: 50m, TotalCompletedQty: 50m),
            (IsSubmitted: false, IsCorrectiveJobCard: false, ManufacturedQty: 30m, TotalCompletedQty: 30m),
        });
        semiFgCompleted.ShouldBe(21m);

        // PR #70097: Only Stock Entry (Manufacture/Repack/Disassemble) and Subcontracting Receipt are secondary-row exempt
        QualityInspectionEnforcementService.IsInspectionExemptSecondaryRow("Stock Entry", "Manufacture").ShouldBeTrue();
        QualityInspectionEnforcementService.IsInspectionExemptSecondaryRow("Stock Entry", "Repack").ShouldBeTrue();
        QualityInspectionEnforcementService.IsInspectionExemptSecondaryRow("Stock Entry", "Disassemble").ShouldBeTrue();
        QualityInspectionEnforcementService.IsInspectionExemptSecondaryRow("Stock Entry", "Material Receipt").ShouldBeFalse();
        QualityInspectionEnforcementService.IsInspectionExemptSecondaryRow("Subcontracting Receipt").ShouldBeTrue();
        QualityInspectionEnforcementService.IsInspectionExemptSecondaryRow("Purchase Receipt").ShouldBeFalse();

        // PR #70097: Optional QI skips row via continue (not return), so later row's foreign QI link still throws
        Should.Throw<BusinessException>(() =>
            QualityInspectionEnforcementService.ValidateQualityInspectionLinksAcrossAllRows(
                allowQiAfterPurchaseOrDelivery: true,
                new (int, string?, bool)[]
                {
                    (1, null, false),
                    (2, "QI-FOREIGN-001", true),
                }));

        Should.NotThrow(() =>
            QualityInspectionEnforcementService.ValidateQualityInspectionLinksAcrossAllRows(
                allowQiAfterPurchaseOrDelivery: true,
                new (int, string?, bool)[]
                {
                    (1, null, false),
                    (2, "QI-OWN-001", false),
                }));

        // PR #70103: Update Items enforces max discount on SO/Quotation and maintain-same-rate on SO/PO
        var soFlags = TransactionValidationService.GetUpdateItemsValidationFlags("Sales Order");
        soFlags.ValidateMaxDiscount.ShouldBeTrue();
        soFlags.ValidateMaintainSameRate.ShouldBeTrue();

        var qtFlags = TransactionValidationService.GetUpdateItemsValidationFlags("Quotation");
        qtFlags.ValidateMaxDiscount.ShouldBeTrue();
        qtFlags.ValidateMaintainSameRate.ShouldBeFalse();

        var poFlags = TransactionValidationService.GetUpdateItemsValidationFlags("Purchase Order");
        poFlags.ValidateMaxDiscount.ShouldBeFalse();
        poFlags.ValidateMaintainSameRate.ShouldBeTrue();

        // PR #69988: Item merge allows standalone <-> variant when stock/serial/batch flags match; rejects flag mismatch
        var companyId = Guid.NewGuid();
        var standalone = new Item(Guid.NewGuid(), companyId, "ITEM-STD", "Standalone Item", ItemType.Goods)
        {
            HasSerialNo = false,
            HasBatchNo = true,
        };
        var variant = new Item(Guid.NewGuid(), companyId, "ITEM-VAR-RED", "Variant Red", ItemType.Goods)
        {
            VariantOfId = Guid.NewGuid(),
            HasSerialNo = false,
            HasBatchNo = true,
        };
        Should.NotThrow(() => standalone.ValidateCanMergeInto(variant));

        var serialized = new Item(Guid.NewGuid(), companyId, "ITEM-SER", "Serialized Item", ItemType.Goods)
        {
            HasSerialNo = true,
            HasBatchNo = true,
        };
        Should.Throw<BusinessException>(() => standalone.ValidateCanMergeInto(serialized));

        // PR #70035: Pick List without Sales Order is deliverable when picked > delivered
        PickListManager.HasDeliverableRowsWithoutSalesOrder(new (Guid?, decimal, decimal)[]
        {
            (Guid.NewGuid(), 10m, 0m),
            (null, 5m, 2m),
        }).ShouldBeTrue();

        PickListManager.HasDeliverableRowsWithoutSalesOrder(new (Guid?, decimal, decimal)[]
        {
            (Guid.NewGuid(), 10m, 0m),
            (null, 5m, 5m),
        }).ShouldBeFalse();
    }

    [Fact]
    public void Pr60438_69588_69589_69930_69997_70099_70104_70232_AssetsTdsScheduleBundleRfqDashboardAndUpdateItemsParity()
    {
        // PR #70232: Block changing item code on an existing row during Update Items
        var existingRowId = Guid.NewGuid();
        var existingRows = new Dictionary<Guid, (int RowIdx, string ItemCode)>
        {
            [existingRowId] = (1, "ITEM-A"),
        };
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateUpdateItemsCodesUnchanged(
                existingRows,
                new (Guid?, string?)[] { (existingRowId, "ITEM-B") }));
        Should.NotThrow(() =>
            TransactionValidationService.ValidateUpdateItemsCodesUnchanged(
                existingRows,
                new (Guid?, string?)[] { (existingRowId, "ITEM-A"), (null, "ITEM-NEW") }));

        // PR #60438: Recalculate TDS withholding amount respecting category round_off_tax_amount
        TaxWithholdingService.CalculateEditedWithholdingAmount(1234.56m, 10m, roundOffTaxAmount: false, currencyPrecision: 2)
            .ShouldBe(123.46m);
        TaxWithholdingService.CalculateEditedWithholdingAmount(1234.56m, 10m, roundOffTaxAmount: true, currencyPrecision: 2)
            .ShouldBe(123m);

        // PR #69588: Asset sold on exact schedule date books full row (not pro-rated), except final pro-rata row
        var schedDate = new DateTime(2026, 6, 30);
        AssetLifecycleManager.IsDisposedOnScheduleDate(schedDate, schedDate).ShouldBeTrue();
        AssetLifecycleManager.IsDisposedWithinPeriod(schedDate, schedDate, hasProRata: false, rowIndex: 2, finalNumberOfDepreciations: 3)
            .ShouldBeFalse();
        AssetLifecycleManager.IsDisposedWithinPeriod(schedDate, schedDate, hasProRata: true, rowIndex: 2, finalNumberOfDepreciations: 3)
            .ShouldBeTrue();
        AssetLifecycleManager.IsDisposedWithinPeriod(schedDate, new DateTime(2026, 6, 15), hasProRata: false, rowIndex: 1, finalNumberOfDepreciations: 3)
            .ShouldBeTrue();

        // PR #69589: Disposal net book value starts from gross asset value (including revaluations/capitalized costs)
        var availDate = new DateTime(2026, 1, 1);
        AssetLifecycleManager.CalculateValueAfterDepreciationOnDisposalDate(
            grossAssetValue: 15000m,
            availableForUseDate: availDate,
            disposalDate: availDate,
            calculateDepreciation: true,
            currentValueAfterDepreciation: 14000m,
            openingAccumulatedDepreciation: 1000m,
            accumulatedDepreciationOnDisposal: 0m)
            .ShouldBe(14000m);
        AssetLifecycleManager.CalculateValueAfterDepreciationOnDisposalDate(
            grossAssetValue: 15000m,
            availableForUseDate: availDate,
            disposalDate: new DateTime(2026, 6, 30),
            calculateDepreciation: true,
            currentValueAfterDepreciation: 12000m,
            openingAccumulatedDepreciation: 0m,
            accumulatedDepreciationOnDisposal: 3500m)
            .ShouldBe(11500m);

        // PR #69997: Mapping order payment schedule to invoice never copies order's PaidAmount
        var psService = new PaymentScheduleValidationService();
        var orderSchedule = new PaymentScheduleEntry(
            Guid.NewGuid(), "SalesOrder", Guid.NewGuid(), new DateTime(2026, 12, 31), 100m, 1000m, "Full")
        {
            PaidAmount = 400m,
        };
        var mapped = psService.MapScheduleEntries(
            new[] { orderSchedule }, "SalesInvoice", Guid.NewGuid(), targetGrandTotal: 1000m);
        mapped.Count.ShouldBe(1);
        mapped[0].PaidAmount.ShouldBe(0m);

        // PR #70099: Submitted Serial and Batch Bundle blocks rate/qty/total edits
        var bundle = new SerialAndBatchBundle(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            BundleTransactionType.Inward, "Purchase Receipt", Guid.NewGuid(), new DateTime(2026, 11, 30));
        Should.NotThrow(() => bundle.ValidateRateAndValueEditAllowed());
        bundle.Submit();
        Should.Throw<BusinessException>(() => bundle.ValidateRateAndValueEditAllowed());

        // PR #70104: RFQ portal user linking allows only Website User not linked to another party
        var supplierA = Guid.NewGuid();
        var supplierB = Guid.NewGuid();
        RequestForQuotation.CanLinkSupplierPortalUser("System User", supplierA, Array.Empty<(string, Guid)>())
            .ShouldBeFalse();
        RequestForQuotation.CanLinkSupplierPortalUser("Website User", supplierA, new[] { ("Supplier", supplierB) })
            .ShouldBeFalse();
        RequestForQuotation.CanLinkSupplierPortalUser("Website User", supplierA, new[] { ("Customer", supplierA) })
            .ShouldBeFalse();
        RequestForQuotation.CanLinkSupplierPortalUser("Website User", supplierA, new[] { ("Supplier", supplierA) })
            .ShouldBeTrue();
        RequestForQuotation.CanLinkSupplierPortalUser("Website User", supplierA, Array.Empty<(string, Guid)>())
            .ShouldBeTrue();

        // PR #69930: Dashboard overdue nets credits and counts due-today; upcoming 30d strictly excludes today
        var today = new DateTime(2026, 12, 1);
        var entries = new[]
        {
            (Outstanding: 1000m, DueDate: today.AddDays(-5)), // overdue
            (Outstanding: 500m, DueDate: today),              // due today -> overdue (0-30 Days), NOT upcoming
            (Outstanding: -200m, DueDate: today.AddDays(-2)), // credit note -> netted in overdue
            (Outstanding: 750m, DueDate: today.AddDays(10)),  // upcoming within 30d
            (Outstanding: 300m, DueDate: today.AddDays(30)),  // upcoming on day 30 boundary
            (Outstanding: 900m, DueDate: today.AddDays(31)),  // outside 30d window
        };
        AgingBucketService.CalculateDashboardOverdueNetAmount(entries, today).ShouldBe(1300m);
        AgingBucketService.CalculateDashboardUpcomingDue30Days(entries, today).ShouldBe(1050m);
    }

    [Fact]
    public void Pr67478_67491_67695_67697_67700_67901_ReservationsReturnUomProductionPlanAndBlanketOrderParity()
    {
        // PR #67700: Serial and Batch reservations match before Qty reservations; already-delivered serials skipped
        var t1 = new DateTime(2026, 11, 1);
        var t2 = new DateTime(2026, 11, 2);
        var ordered = StockReservationManager.OrderReservationsForDelivery(
            new[]
            {
                (Id: "QTY-1", BasedOn: "Qty", Created: t1),
                (Id: "SB-1", BasedOn: "Serial and Batch", Created: t2),
            },
            r => r.BasedOn,
            r => r.Created);
        ordered[0].Id.ShouldBe("SB-1");
        ordered[1].Id.ShouldBe("QTY-1");

        var matchedSerials = StockReservationManager.MatchUndeliveredSerialsForReservation(
            new[]
            {
                ("SN-001", 1m), // already delivered -> must fall through to Qty reservation
                ("SN-002", 0m), // undelivered -> matches
            },
            new HashSet<string> { "SN-001", "SN-002" });
        matchedSerials.Count.ShouldBe(1);
        matchedSerials[0].ShouldBe("SN-002");

        // PR #67697: Return UOM check factor uses finer of row/stock UOM (min(cf, 1)), except bills-in-row-uom or unlinked DN total
        DeliveryNoteManager.GetReturnCheckUomFactor("Sales Invoice", false, billsInRowUom: true, conversionFactor: 10m)
            .ShouldBe(10m);
        DeliveryNoteManager.GetReturnCheckUomFactor("Delivery Note", isUnlinkedDeliveryNoteTotal: true, billsInRowUom: false, conversionFactor: 0.5m)
            .ShouldBe(1m);
        DeliveryNoteManager.GetReturnCheckUomFactor("Purchase Receipt", false, billsInRowUom: false, conversionFactor: 0.5m)
            .ShouldBe(0.5m);
        DeliveryNoteManager.GetReturnCheckUomFactor("Purchase Receipt", false, billsInRowUom: false, conversionFactor: 12m)
            .ShouldBe(1m);

        // PR #67695: Whole-number UOM of factor 1 (different from stock UOM) rejects fractional qty
        DeliveryNoteManager.FitsInReturnUom("Nos", "Kg", conversionFactor: 1m, stockQty: 1.5m, mustBeWholeNumber: true)
            .ShouldBeFalse();
        DeliveryNoteManager.FitsInReturnUom("Kg", "Kg", conversionFactor: 1m, stockQty: 1.5m, mustBeWholeNumber: true)
            .ShouldBeTrue();
        DeliveryNoteManager.FitsInReturnUom("Nos", "Kg", conversionFactor: 1m, stockQty: 2m, mustBeWholeNumber: true)
            .ShouldBeTrue();

        // PR #67901: Consolidated Production Plan rows checked against Sales Order unplanned qty on submit
        var soId = Guid.NewGuid();
        var soItemId = Guid.NewGuid();
        Should.Throw<BusinessException>(() =>
            ProductionPlanMaterialPlanningService.ValidateSalesOrderPlannedQtyOnSubmit(
                new[] { (soId, soItemId, "SO-001", "FG-1", "Nos", 10m, 2m, 5m, 4m) }, // only 3 left
                overProductionAllowancePct: 0m));
        Should.NotThrow(() =>
            ProductionPlanMaterialPlanningService.ValidateSalesOrderPlannedQtyOnSubmit(
                new[] { (soId, soItemId, "SO-001", "FG-1", "Nos", 10m, 2m, 5m, 3m) },
                overProductionAllowancePct: 0m));

        // PR #67478: Product Bundle component planned qty aggregated and checked against Sales Order limits
        var compId = Guid.NewGuid();
        var bundleId = Guid.NewGuid();
        var limits = new Dictionary<(Guid, Guid, Guid), (string, string, string, decimal, decimal, decimal)>
        {
            [(soId, soItemId, compId)] = ("SO-001", "COMP-1", "Nos", 20m, 0m, 15m), // 5 left
        };
        Should.Throw<BusinessException>(() =>
            ProductionPlanMaterialPlanningService.ValidateBundleComponentPlannedQtyOnSubmit(
                new[]
                {
                    (soId, soItemId, compId, bundleId, 3m),
                    (soId, soItemId, compId, bundleId, 3m), // total 6 > 5
                },
                limits));
        Should.NotThrow(() =>
            ProductionPlanMaterialPlanningService.ValidateBundleComponentPlannedQtyOnSubmit(
                new[]
                {
                    (soId, soItemId, compId, bundleId, 2m),
                    (soId, soItemId, compId, bundleId, 3m), // total 5 <= 5
                },
                limits));

        // PR #67491: Blanket Order preserves typed rate on qty/FX change; resets only on item/currency change
        BlanketOrder.ResolveEffectiveItemRateOnPricingRefresh(currentRate: 125m, fetchedPriceListRate: 100m, resetRate: false)
            .ShouldBe(125m);
        BlanketOrder.ResolveEffectiveItemRateOnPricingRefresh(currentRate: 125m, fetchedPriceListRate: 100m, resetRate: true)
            .ShouldBe(100m);
        BlanketOrder.ResolveEffectiveItemRateOnPricingRefresh(currentRate: 125m, fetchedPriceListRate: null, resetRate: true)
            .ShouldBe(0m);
    }

    [Fact]
    public void Pr67441_67446_67508_68871_69442_69531_ValuationQueueBatchReservationInwardQtyReturnRateAndJobCardCostParity()
    {
        // PR #69442: FIFO/LIFO queue valuation rate comes from unrounded queue value, not rounded carried balance
        var dt = new DateTime(2026, 11, 27, 10, 0, 0);
        var context = new ExpectedValuationReplayEngine.ItemReplayContext(
            ValuationMethod: ValuationMethod.FIFO,
            HasSerialNo: false,
            HasBatchNo: false,
            UseSerialNoWiseValuation: false,
            DoNotUseBatchwiseValuation: false,
            CurrencyPrecision: 2,
            QtyTolerance: 0.0001m,
            ValueTolerance: 0.01m,
            BatchwiseValuedBatchIds: new HashSet<Guid>());
        var entry = new ExpectedValuationReplayEngine.LedgerEntryInput(
            SleId: Guid.NewGuid(),
            PostingDate: dt.Date,
            PostingDateTime: dt,
            CreationTime: dt,
            VoucherType: "Purchase Receipt",
            VoucherId: Guid.NewGuid(),
            VoucherDetailNo: Guid.NewGuid(),
            QuantityChange: 3m,
            IncomingRate: 10.004m,
            OutgoingRate: 0m,
            BalanceQuantity: 3m,
            ValuationRate: 10.004m,
            BalanceValue: 30.01m,
            StockValueDifference: 30.01m,
            BatchId: null,
            SerialNoId: null,
            SerialNoNumber: null,
            SerialAndBatchBundleId: null,
            IsAdjustmentEntry: false);
        var replayed = ExpectedValuationReplayEngine.ReplayLedger(new[] { entry }, context);
        replayed[0].Expected.StockValue.ShouldBe(30.01m);
        replayed[0].Expected.ValuationRate.ShouldBe(10.004m);

        // PR #67446: Shared batch delivery pool prevents double-counting across reservations of the same row
        var batchId = Guid.NewGuid();
        var sre1 = Guid.NewGuid();
        var sre2 = Guid.NewGuid();
        var allocated = StockReservationManager.AllocateDeliveredBatchQtyAcrossReservations(
            new Dictionary<Guid, decimal> { [batchId] = 5m },
            new[]
            {
                (sre1, batchId, 4m),
                (sre2, batchId, 4m),
            });
        allocated[sre1].ShouldBe(4m);
        allocated[sre2].ShouldBe(1m); // total 5, not 4+4

        // PR #67508: Subcontracting Inward Order service qty scales in Sales Order UOM
        SubcontractingManager.CalculateInwardServiceQtyInSalesOrderUom(
            fgQty: 6m, salesOrderQty: 2m, salesOrderFgItemQty: 12m).ShouldBe(1m);

        // PR #67441: Return rate compared per stock UOM scaled by return conversion factor (non-Moving Average)
        Should.NotThrow(() =>
            DeliveryNoteManager.ValidateReturnRatePerStockUom(
                returnRowRate: 100m, originalStockUomRate: 10m, returnConversionFactor: 10m, valuationMethod: "FIFO"));
        Should.Throw<BusinessException>(() =>
            DeliveryNoteManager.ValidateReturnRatePerStockUom(
                returnRowRate: 105m, originalStockUomRate: 10m, returnConversionFactor: 10m, valuationMethod: "FIFO"));
        Should.NotThrow(() =>
            DeliveryNoteManager.ValidateReturnRatePerStockUom(
                returnRowRate: 150m, originalStockUomRate: 10m, returnConversionFactor: 10m, valuationMethod: "Moving Average"));

        // PR #69531: Legacy Job Card without stored hour rate uses operation rate on same workstation, else workstation rate
        var wsOp = Guid.NewGuid();
        var wsOther = Guid.NewGuid();
        JobCardManager.ResolveEffectiveJobCardHourRate(75m, wsOp, wsOp, 50m, 40m).ShouldBe(75m);
        JobCardManager.ResolveEffectiveJobCardHourRate(0m, wsOp, wsOp, 50m, 40m).ShouldBe(50m);
        JobCardManager.ResolveEffectiveJobCardHourRate(0m, wsOther, wsOp, 50m, 40m).ShouldBe(40m);

        // PR #68871: Utilised corrective cost sums both Manufacture Stock Entries and submitted Subcontracting Receipts
        var corrective = JobCardManager.CalculateUtilisedCorrectiveCost(new[]
        {
            (HasCorrectiveCost: true, IsSubmitted: true, IsManufactureStockEntryForWorkOrder: true, IsSubcontractingReceiptForWorkOrder: false, Amount: 120m),
            (HasCorrectiveCost: true, IsSubmitted: true, IsManufactureStockEntryForWorkOrder: false, IsSubcontractingReceiptForWorkOrder: true, Amount: 80m),
            (HasCorrectiveCost: true, IsSubmitted: false, IsManufactureStockEntryForWorkOrder: false, IsSubcontractingReceiptForWorkOrder: true, Amount: 50m),
            (HasCorrectiveCost: false, IsSubmitted: true, IsManufactureStockEntryForWorkOrder: true, IsSubcontractingReceiptForWorkOrder: false, Amount: 30m),
        });
        corrective.ShouldBe(200m);
    }

    [Fact]
    public void Pr69242_69374_69607_69608_69623_69624_69625_CurrencyRateDiscountDropShipSchedulePosAndDebitNoteParity()
    {
        // PR #69623: Convert typed rate on currency change when item has no price_list_rate
        var typedOnly = TaxesAndTotalsService.ConvertRowRateOnCurrencyChange(0m, 100m, factor: 4.5m);
        typedOnly.PriceListRate.ShouldBe(0m);
        typedOnly.Rate.ShouldBe(450m);

        var withPlr = TaxesAndTotalsService.ConvertRowRateOnCurrencyChange(100m, 95m, factor: 4.5m);
        withPlr.PriceListRate.ShouldBe(450m);
        withPlr.Rate.ShouldBe(95m);

        // PR #69625: Reset stale distributed discount on items when additional discount is cleared
        var distributed = new List<decimal> { 25m, 15m };
        TaxesAndTotalsService.ResetDistributedDiscountsIfNoAdditionalDiscount(0m, distributed);
        distributed.ShouldAllBe(d => d == 0m);

        var kept = new List<decimal> { 25m, 15m };
        TaxesAndTotalsService.ResetDistributedDiscountsIfNoAdditionalDiscount(40m, kept);
        kept[0].ShouldBe(25m);

        // PR #69624: Drop-ship Purchase Order looks up Tax Rule by Supplier, ignoring Customer
        TaxesAndTotalsService.ResolvePartyTypeForTaxRuleLookup("Purchase Order", hasLead: false, hasCustomer: true, hasSupplier: true)
            .ShouldBe("Supplier");
        TaxesAndTotalsService.ResolvePartyTypeForTaxRuleLookup("Sales Order", hasLead: false, hasCustomer: true, hasSupplier: false)
            .ShouldBe("Customer");

        // PR #69608: Manual payment schedule dates shift with parent document date movement
        var shifted = PaymentScheduleValidationService.ShiftManualScheduleDates(
            new[] { new DateTime(2026, 12, 15), new DateTime(2027, 1, 15) },
            previousBaseDate: new DateTime(2026, 12, 1),
            newBaseDate: new DateTime(2026, 12, 6));
        shifted[0].ShouldBe(new DateTime(2026, 12, 20));
        shifted[1].ShouldBe(new DateTime(2027, 1, 20));

        // PR #69607: POS return default payment amount is computed in invoice currency (converts party-currency advance)
        TaxesAndTotalsService.CalculateDefaultPaymentAmountInInvoiceCurrency(
            grandTotal: -100m,
            totalAdvance: -90m, // MYR
            writeOffAmount: 0m,
            partyAccountCurrency: "MYR",
            invoiceCurrency: "USD",
            conversionRate: 4.5m)
            .ShouldBe(-80m); // -100 - (-90 / 4.5) = -80 USD

        // PR #69374: Zero-qty credit note evaluates at -1 (except Purchase Receipt); zero-qty debit note at +1
        TaxesAndTotalsService.GetQtyForRowAmount(0m, 0m, isReturn: true, isDebitNote: false, "Sales Invoice").ShouldBe(-1m);
        TaxesAndTotalsService.GetQtyForRowAmount(0m, 0m, isReturn: true, isDebitNote: false, "Purchase Receipt").ShouldBe(0m);
        TaxesAndTotalsService.GetQtyForRowAmount(0m, 0m, isReturn: false, isDebitNote: true, "Sales Invoice").ShouldBe(1m);
        TaxesAndTotalsService.GetQtyForRowAmount(3m, 1m, isReturn: false, isDebitNote: false, "Purchase Receipt").ShouldBe(4m);

        // PR #69242: Standalone debit note rate converts to row UOM and invoice currency; throws if positive rate rounds to 0
        PurchaseInvoiceManager.CalculateStandaloneDebitNoteRate(
            rowIdx: 1, itemCode: "ITEM-A", valuationRate: 45m, conversionFactor: 10m, exchangeRate: 4.5m)
            .ShouldBe(100m);
        Should.Throw<BusinessException>(() =>
            PurchaseInvoiceManager.CalculateStandaloneDebitNoteRate(
                rowIdx: 1, itemCode: "ITEM-TINY", valuationRate: 0.01m, conversionFactor: 1m, exchangeRate: 10m, ratePrecision: 2));
    }

    [Fact]
    public void Pr66569_69096_69373_69375_69502_69503_69690_AssetRepairScheduleStockEntryBankJobAndPosFxParity()
    {
        // PR #69503 / #69502 / #69375: Asset Repair prices consumed items at completion date and clears bundle on item/warehouse change
        var completion = new DateTime(2026, 11, 25, 14, 30, 0);
        var now = new DateTime(2026, 12, 1, 9, 0, 0);
        AssetRepair.ResolveConsumedItemStockPostingDateTime(completion, now).ShouldBe(completion);
        AssetRepair.ResolveConsumedItemStockPostingDateTime(null, now).ShouldBe(now);

        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();
        var wh1 = Guid.NewGuid();
        var wh2 = Guid.NewGuid();
        AssetRepair.ShouldClearConsumedItemBundleOnChange(itemA, itemB, wh1, wh1).ShouldBeTrue();
        AssetRepair.ShouldClearConsumedItemBundleOnChange(itemA, itemA, wh1, wh2).ShouldBeTrue();
        AssetRepair.ShouldClearConsumedItemBundleOnChange(itemA, itemA, wh1, wh1).ShouldBeFalse();
        AssetRepair.ShouldRefreshConsumedItemRate(itemA, wh1).ShouldBeTrue();
        AssetRepair.ShouldRefreshConsumedItemRate(itemA, null).ShouldBeFalse();

        // PR #69373: Clear previous party's payment schedule when switching to a party without payment terms
        PaymentScheduleValidationService.ShouldClearScheduleOnPartyChange(null, isUpdatingPartyDetails: true, existingScheduleCount: 2)
            .ShouldBeTrue();
        PaymentScheduleValidationService.ShouldClearScheduleOnPartyChange(Guid.NewGuid(), isUpdatingPartyDetails: true, existingScheduleCount: 2)
            .ShouldBeFalse();
        PaymentScheduleValidationService.ShouldClearScheduleOnPartyChange(null, isUpdatingPartyDetails: false, existingScheduleCount: 2)
            .ShouldBeFalse();

        // PR #69096: Material Request Item links validated on Stock Entries of every purpose
        var mrId = Guid.NewGuid();
        var mrItemId = Guid.NewGuid();
        Should.Throw<BusinessException>(() =>
            StockEntryManager.ValidateMaterialRequestItemLinksForAnyPurpose(
                new (int, Guid?, Guid?, bool)[] { (1, mrId, mrItemId, false) }));
        Should.NotThrow(() =>
            StockEntryManager.ValidateMaterialRequestItemLinksForAnyPurpose(
                new (int, Guid?, Guid?, bool)[] { (1, mrId, mrItemId, true), (2, null, null, false) }));

        // PR #69690: Deduplicated background job IDs per mode for bank transaction rule evaluation
        BankTransactionRuleService.GetDeduplicatedRuleEvaluationJobId(forceEvaluate: false)
            .ShouldBe("bank_transaction_rule_evaluation");
        BankTransactionRuleService.GetDeduplicatedRuleEvaluationJobId(forceEvaluate: true)
            .ShouldBe("bank_transaction_rule_evaluation_forced");

        // PR #66569: Reset conversion rate to 0 when POS Profile changes invoice currency
        SalesInvoiceManager.ResolveConversionRateAfterPosProfileCopy("MYR", "USD", 1m).ShouldBe(0m);
        SalesInvoiceManager.ResolveConversionRateAfterPosProfileCopy("USD", "USD", 4.5m).ShouldBe(4.5m);
    }

    [Fact]
    public void Pr62747_69197_69359_69609_69610_70125_PortalDoctypeSanitizeFxBilledQtyDiscountAndPricingRuleParity()
    {
        // PR #70125: Portal order page restricts lookups to permitted transaction doctypes
        Should.NotThrow(() => TransactionValidationService.ValidatePortalOrderDoctype("Sales Order"));
        Should.NotThrow(() => TransactionValidationService.ValidatePortalOrderDoctype("Purchase Invoice"));
        Should.Throw<BusinessException>(() => TransactionValidationService.ValidatePortalOrderDoctype("User"));
        Should.Throw<BusinessException>(() => TransactionValidationService.ValidatePortalOrderDoctype("Company"));

        // PR #62747: Sanitize HTML/script/event handlers from Update Items descriptions and hold comments
        var cleaned = TransactionValidationService.SanitizeRichTextInput(
            "<p onclick=\"alert(1)\">Hold</p><script>evil()</script><a href=\"javascript:void(0)\">x</a>");
        cleaned.ShouldNotContain("<script");
        cleaned.ShouldNotContain("onclick=");
        cleaned.ShouldNotContain("javascript:");
        cleaned.ShouldContain("Hold");

        // PR #69359: Earliest item schedule date normalizes DateTime values to date-only without type mismatch
        var earliest = TransactionValidationService.ResolveEarliestItemScheduleDate(new DateTime?[]
        {
            null,
            new DateTime(2026, 12, 15, 18, 30, 0),
            new DateTime(2026, 12, 10, 9, 0, 0),
        });
        earliest.ShouldBe(new DateTime(2026, 12, 10));

        // PR #69609: Convert margins/charges/discounts ONLY when currency itself changed (not on rate refresh)
        TaxesAndTotalsService.ConvertAmountOnCurrencyChange(100m, "USD", "USD", 4.4m, 4.5m).ShouldBe(100m);
        TaxesAndTotalsService.ConvertAmountOnCurrencyChange(100m, "USD", "MYR", 4.5m, 1m).ShouldBe(450m);

        // PR #69610: Net rate divides by billed qty (qty + rejectedQty); distributed discount adjusts by rounding diff
        var row = TaxesAndTotalsService.CalculateBilledQtyNetRateAndDistributedDiscount(
            originalNetAmount: 100m,
            adjustedUnroundedNetAmount: 89.994m,
            roundingDifference: 0.01m,
            billedQty: 5m);
        row.NetAmount.ShouldBe(90m);
        row.DistributedDiscountAmount.ShouldBe(10m);
        row.NetRate.ShouldBe(18m);

        // PR #69197: Pricing rule recalc triggers on coupon_code, sales_partner, and utm_campaign (not legacy campaign)
        TaxesAndTotalsService.ShouldTriggerSellingPricingRuleRecalc("coupon_code").ShouldBeTrue();
        TaxesAndTotalsService.ShouldTriggerSellingPricingRuleRecalc("sales_partner").ShouldBeTrue();
        TaxesAndTotalsService.ShouldTriggerSellingPricingRuleRecalc("utm_campaign").ShouldBeTrue();
        TaxesAndTotalsService.ShouldTriggerSellingPricingRuleRecalc("campaign").ShouldBeFalse();
    }

    [Fact]
    public void Pr67287_69154_69515_69602_69681_70007_ReportApiAllowlistScorecardTermsEmployeePermsDimensionAndRepostParity()
    {
        // PR #67287: Validate all Custom API methods in Financial Report Template against allowlist before running any
        var allowlist = new HashSet<string>(StringComparer.Ordinal) { "myerp.reports.get_cashflow" };
        Should.NotThrow(() =>
            FinancialReportFormulaEngine.ValidateCustomApiMethodsBeforeExecution(
                new (int, string?, string?)[]
                {
                    (1, "Account", "1100"),
                    (2, "Custom API", "myerp.reports.get_cashflow"),
                },
                allowlist));
        Should.Throw<BusinessException>(() =>
            FinancialReportFormulaEngine.ValidateCustomApiMethodsBeforeExecution(
                new (int, string?, string?)[]
                {
                    (1, "Custom API", "myerp.reports.get_cashflow"),
                    (2, "Custom API", "frappe.client.get_list"),
                },
                allowlist));

        // PR #69154: On-time shipments count rejected qty as received and count unit-price (0 qty) lines
        SupplierScorecardEvaluationService.CountOnTimeShipments(new[]
        {
            (OrderedStockQty: 10m, ReceivedOnTimeStockQty: 10m), // 8 accepted + 2 rejected = 10 received
            (OrderedStockQty: 10m, ReceivedOnTimeStockQty: 8m),  // partial -> not on time
            (OrderedStockQty: 0m, ReceivedOnTimeStockQty: 1m),   // unit-price line -> counted
        }).ShouldBe(2);

        // PR #69515: Portal order terms are always sanitized unconditionally
        var terms = TransactionValidationService.SanitizePortalOrderTerms("<b>Net 30</b><script>xss()</script>");
        terms.ShouldContain("Net 30");
        terms.ShouldNotContain("<script");

        // PR #70007: Employee query always enforces user permissions without ignore_user_permissions bypass
        var emp1 = Guid.NewGuid();
        var emp2 = Guid.NewGuid();
        var filtered = TransactionValidationService.EnforceEmployeeQueryUserPermissions(
            new[] { emp1, emp2 },
            new HashSet<Guid> { emp1 });
        filtered.Count.ShouldBe(1);
        filtered[0].ShouldBe(emp1);

        // PR #69681: Accounts User has read access to Accounting Dimension metadata/filter options
        AccountingDimensionService.HasAccountingDimensionReadAccess("Accounts User").ShouldBeTrue();
        AccountingDimensionService.HasAccountingDimensionReadAccess("Accounts Manager").ShouldBeTrue();
        AccountingDimensionService.HasAccountingDimensionReadAccess("Customer").ShouldBeFalse();

        // PR #69602: Repost Payment Ledger manual vouchers grid writable only on Draft with addManually checked
        PaymentLedgerRepostService.ShouldAllowManualRepostVouchersEdit(isDraft: true, addManually: true).ShouldBeTrue();
        PaymentLedgerRepostService.ShouldAllowManualRepostVouchersEdit(isDraft: true, addManually: false).ShouldBeFalse();
        PaymentLedgerRepostService.ShouldAllowManualRepostVouchersEdit(isDraft: false, addManually: true).ShouldBeFalse();
    }

    [Fact]
    public void Pr64854_67235_69506_69894_69917_70072_IssueGuestTerritoryPosResendSubconCostDunningSandboxAndRecordPaymentParity()
    {
        // PR #70072: Issue website permission returns false immediately for Guest users
        TransactionValidationService.HasIssueWebsitePermission("Guest", "Guest", hasContactPermission: true).ShouldBeFalse();
        TransactionValidationService.HasIssueWebsitePermission("alice@example.com", "alice@example.com", hasContactPermission: false).ShouldBeTrue();
        TransactionValidationService.HasIssueWebsitePermission("bob@example.com", "alice@example.com", hasContactPermission: false).ShouldBeFalse();

        // PR #67235: Customer role on Territory has select-only permission
        TransactionValidationService.HasCustomerTerritoryActionPermission("select").ShouldBeTrue();
        TransactionValidationService.HasCustomerTerritoryActionPermission("read").ShouldBeFalse();
        TransactionValidationService.HasCustomerTerritoryActionPermission("export").ShouldBeFalse();
        TransactionValidationService.HasCustomerTerritoryActionPermission("report").ShouldBeFalse();

        // PR #64854: Resending an existing POS phone payment request requires email permission
        Should.Throw<BusinessException>(() =>
            SalesInvoiceManager.ValidateResendPosPhonePaymentRequestPermission(hasPaymentRequestEmailPermission: false));
        Should.NotThrow(() =>
            SalesInvoiceManager.ValidateResendPosPhonePaymentRequestPermission(hasPaymentRequestEmailPermission: true));

        // PR #69506: Subcontracting Receipt recomputes proportional share of order additional cost; final receipt absorbs remainder
        var firstShare = SubcontractingManager.CalculateReceiptShareOfOrderAdditionalCost(
            orderAdditionalCostAmount: 100m, receiptFgQty: 1m, orderTotalFgQty: 3m, alreadyBookedAmount: 0m, isFinalReceipt: false);
        firstShare.ShouldBe(33.33m);
        var finalShare = SubcontractingManager.CalculateReceiptShareOfOrderAdditionalCost(
            orderAdditionalCostAmount: 100m, receiptFgQty: 1m, orderTotalFgQty: 3m, alreadyBookedAmount: 66.66m, isFinalReceipt: true);
        finalShare.ShouldBe(33.34m);

        // PR #69917: Dunning letter templates reject sandbox-escape expressions
        Should.NotThrow(() => DunningManager.ValidateDunningLetterTemplateSafe("Dear {{ customer_name }}, balance is {{ grand_total }}."));
        Should.Throw<BusinessException>(() => DunningManager.ValidateDunningLetterTemplateSafe("{{ ''.__class__.__mro__ }}"));
        Should.Throw<BusinessException>(() => DunningManager.ValidateDunningLetterTemplateSafe("{{ frappe.db.sql('select 1') }}"));

        // PR #69894: Quick record_payment accepts only Sales/Purchase Invoice & Order doctypes
        PaymentEntryManager.IsPayableRecordPaymentDoctype("Sales Invoice").ShouldBeTrue();
        PaymentEntryManager.IsPayableRecordPaymentDoctype("Purchase Order").ShouldBeTrue();
        PaymentEntryManager.IsPayableRecordPaymentDoctype("Journal Entry").ShouldBeFalse();
    }

    [Fact]
    public void Pr67356_69237_69241_69494_69576_69585_70113_SubconTransferCancelWholeNumRmInterCoTaxRefreshAndEscapeParity()
    {
        // PR #69241 & #69237: Allocate RM consumption to own transfer first, then sibling transfers; track unsupplied batch
        var fg1 = Guid.NewGuid();
        var fg2 = Guid.NewGuid();
        var rm = Guid.NewGuid();
        var batch = Guid.NewGuid();
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();

        var (consumedByTransfer, unsupplied) = SubcontractingManager.AllocateSubcontractingConsumptionAcrossTransfers(
            new[]
            {
                (t1, fg1, rm, (Guid?)batch, 6m),
                (t2, fg2, rm, (Guid?)batch, 4m),
            },
            new[]
            {
                (fg1, rm, (Guid?)batch, 8m),
            });
        consumedByTransfer[t1].ShouldBe(6m);
        consumedByTransfer[t2].ShouldBe(2m);
        unsupplied.Count.ShouldBe(0);
        SubcontractingManager.CanCancelSubcontractingTransferEntry(10m, 8m, unsupplied).ShouldBeTrue();

        var (_, unsuppliedShort) = SubcontractingManager.AllocateSubcontractingConsumptionAcrossTransfers(
            new[] { (t1, fg1, rm, (Guid?)batch, 6m) },
            new[] { (fg1, rm, (Guid?)batch, 8m) });
        unsuppliedShort[(rm, batch)].ShouldBe(2m);
        SubcontractingManager.CanCancelSubcontractingTransferEntry(6m, 8m, unsuppliedShort).ShouldBeFalse();

        // PR #67356: Whole-number RM rounds on running cumulative FG total (0.4 + 0.4 -> 1st consumes 1, 2nd consumes 0)
        var first = WorkOrderManager.CalculateWholeNumberRunningTotalRmQty(1m, 0.4m, alreadyConsumedRmQty: 0m);
        first.ShouldBe(1m);
        var second = WorkOrderManager.CalculateWholeNumberRunningTotalRmQty(2m, 0.4m, alreadyConsumedRmQty: first);
        second.ShouldBe(0m);
        var third = WorkOrderManager.CalculateWholeNumberRunningTotalRmQty(3m, 0.4m, alreadyConsumedRmQty: first + second);
        third.ShouldBe(1m); // ceil(1.2) = 2 -> 2 - 1 = 1

        // PR #69494: Inter-company Purchase Invoice button hidden when made from PI or no pending stock qty
        var siRow1 = Guid.NewGuid();
        SalesInvoiceManager.ShouldShowInterCompanyPurchaseInvoiceButton(
            isSubmitted: true, isInternalCustomer: true, hasInterCompanyInvoiceReference: true,
            receivedQtyBySiItemId: new Dictionary<Guid, decimal>(),
            items: new[] { (siRow1, 5m) }).ShouldBeFalse();
        SalesInvoiceManager.ShouldShowInterCompanyPurchaseInvoiceButton(
            isSubmitted: true, isInternalCustomer: true, hasInterCompanyInvoiceReference: false,
            receivedQtyBySiItemId: new Dictionary<Guid, decimal> { [siRow1] = 3m },
            items: new[] { (siRow1, 5m) }).ShouldBeTrue();
        SalesInvoiceManager.ShouldShowInterCompanyPurchaseInvoiceButton(
            isSubmitted: true, isInternalCustomer: true, hasInterCompanyInvoiceReference: false,
            receivedQtyBySiItemId: new Dictionary<Guid, decimal> { [siRow1] = 5m },
            items: new[] { (siRow1, 5m) }).ShouldBeFalse();

        // PR #70113 & #69585: Refresh item tax templates on tax category change & rebuild map on tax rate change
        TaxesAndTotalsService.ShouldRefreshItemTaxTemplatesAfterPartyDetails("SST-6%", "SST-Exempt").ShouldBeTrue();
        TaxesAndTotalsService.ShouldRefreshItemTaxTemplatesAfterPartyDetails("SST-6%", "SST-6%").ShouldBeFalse();
        TaxesAndTotalsService.ShouldRebuildItemTaxMapOnTaxRateChange(itemCount: 2).ShouldBeTrue();
        TaxesAndTotalsService.ShouldRebuildItemTaxMapOnTaxRateChange(itemCount: 0).ShouldBeFalse();

        // PR #69576: HTML-escape Bank Reconciliation Tool grid cells
        TransactionValidationService.EscapeHtmlForGridCell("<img src=x onerror=alert(1)>")
            .ShouldBe("&lt;img src=x onerror=alert(1)&gt;");
    }

    [Fact]
    public void Pr62747_62750_69405_69686_69853_HoldSanitizeRowColorBomOpsRateLimitAndStockLookupParity()
    {
        // PR #62747 (live entity hook): PurchaseInvoice.SetHold sanitizes XSS payloads in HoldComment
        var invoice = new PurchaseInvoice(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "PI-HOLD-001", DateTime.UtcNow);
        invoice.SetHold(true, "<script>alert(1)</script>Disputed price", DateTime.UtcNow.AddDays(5));
        invoice.HoldComment.ShouldNotBeNull();
        invoice.HoldComment!.ShouldNotContain("<script>");
        invoice.HoldComment!.ShouldContain("Disputed price");
        invoice.SetHold(false, "ignored", null);
        invoice.HoldComment.ShouldBeNull();

        // PR #62750: Financial report row color validation accepts #RGB/#RRGGBB or standard named colors only
        FinancialReportFormulaEngine.IsValidReportRowColor("#1F2937").ShouldBeTrue();
        FinancialReportFormulaEngine.IsValidReportRowColor("#f0a").ShouldBeTrue();
        FinancialReportFormulaEngine.IsValidReportRowColor("red").ShouldBeTrue();
        FinancialReportFormulaEngine.IsValidReportRowColor("#12345").ShouldBeFalse();
        FinancialReportFormulaEngine.IsValidReportRowColor("red; background:url(javascript:alert(1))").ShouldBeFalse();
        Should.NotThrow(() => FinancialReportFormulaEngine.ValidateReportRowColors(new (int, string?)[] { (1, "#1F2937"), (2, null), (3, "green") }));
        Should.Throw<BusinessException>(() => FinancialReportFormulaEngine.ValidateReportRowColors(new (int, string?)[] { (1, "#12345") }));

        // PR #69405: Enable Operations & Job Cards setting gate on BOM and Manufacturing Settings
        Should.NotThrow(() => BomValidationService.ValidateOperationsEnabledForBom(withOperations: false, enableOperationsAndJobCards: false));
        Should.NotThrow(() => BomValidationService.ValidateOperationsEnabledForBom(withOperations: true, enableOperationsAndJobCards: true));
        Should.NotThrow(() => BomValidationService.ValidateOperationsEnabledForBom(withOperations: true, enableOperationsAndJobCards: false, wasPreviouslyWithOperations: true));
        Should.Throw<BusinessException>(() => BomValidationService.ValidateOperationsEnabledForBom(withOperations: true, enableOperationsAndJobCards: false));
        Should.Throw<BusinessException>(() => BomValidationService.ValidateCanDisableOperationsAndJobCards(enableOperationsAndJobCards: false, hasValueChanged: true, hasNonCancelledBomsWithOperations: true));
        Should.NotThrow(() => BomValidationService.ValidateCanDisableOperationsAndJobCards(enableOperationsAndJobCards: false, hasValueChanged: true, hasNonCancelledBomsWithOperations: false));

        // PR #69686: Guest endpoint rate limit rejects requests above window limit (default 30/min)
        Should.NotThrow(() => TransactionValidationService.ValidateGuestEndpointRateLimit(30, 30));
        Should.Throw<BusinessException>(() => TransactionValidationService.ValidateGuestEndpointRateLimit(31, 30));

        // PR #69853: Skip company_total_stock lookup when child doctype does not define the field
        ItemDetailsResolverService.NeedsCompanyTotalStockLookup(null, childHasCompanyTotalStockField: false).ShouldBeTrue();
        ItemDetailsResolverService.NeedsCompanyTotalStockLookup("Sales Order Item", childHasCompanyTotalStockField: true).ShouldBeTrue();
        ItemDetailsResolverService.NeedsCompanyTotalStockLookup("Purchase Order Item", childHasCompanyTotalStockField: false).ShouldBeFalse();
    }

    [Fact]
    public async Task LiveHooks_TermsAndEmailPreviewXss_FinancialReportAllowlist_AndMyInvois7552df2Formatting()
    {
        // PR #69154 (live entity hook): TermsAndConditions.Terms sanitizes XSS payloads on assignment
        var terms = new TermsAndConditions(Guid.NewGuid(), Guid.NewGuid(), "Net 30")
        {
            Terms = "<p>Pay within 30 days</p><script>alert(1)</script><img src=x onerror=evil()>"
        };
        terms.Terms.ShouldNotBeNull();
        terms.Terms!.ShouldContain("Pay within 30 days");
        terms.Terms!.ShouldNotContain("<script>");
        terms.Terms!.ShouldNotContain("onerror");
        terms.Terms = null;
        terms.Terms.ShouldBeNull();

        // PR #62747/#69154 (live AppService hook): EmailTemplateAppService.PreviewAsync sanitizes rendered HTML
        var tplId = Guid.NewGuid();
        var tpl = new EmailTemplate(tplId, "Invoice Reminder", "Invoice {{no}}", "<p>Hello {{name}}</p><script>steal()</script>");
        var tplRepo = Substitute.For<IRepository<EmailTemplate, Guid>>();
        tplRepo.GetAsync(tplId).Returns(Task.FromResult(tpl));
        var emailSvc = new EmailTemplateAppService(tplRepo);
        var rendered = await emailSvc.PreviewAsync(tplId, new Dictionary<string, string> { ["no"] = "SI-001", ["name"] = "Acme" });
        rendered.Subject.ShouldBe("Invoice SI-001");
        rendered.Body.ShouldContain("Hello Acme");
        rendered.Body.ShouldNotContain("<script>");

        // PR #67287 (live entity hook): FinancialReportTemplate.ValidateFormulas enforces Custom API allowlist when provided
        var reportTpl = new FinancialReportTemplate(Guid.NewGuid(), "Custom BS", FinancialReportType.BalanceSheet);
        reportTpl.AddRow("Safe API", FinancialReportDataSource.CustomApi, 10, customApiPath: "MyERP.Accounting.Reports.GetCash");
        reportTpl.AddRow("Evil API", FinancialReportDataSource.CustomApi, 20, customApiPath: "MyERP.Admin.DropAll");
        var allowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "MyERP.Accounting.Reports.GetCash" };
        var allowlistErrors = reportTpl.ValidateFormulas(allowlist);
        allowlistErrors.Count.ShouldBe(1);
        allowlistErrors[0].ShouldContain("unregistered Custom API method");
        reportTpl.ValidateFormulas().ShouldBeEmpty();

        // MyInvois commit 7552df2 (live service hook): TaxpayerValidationService formats HTTP 4xx/5xx error messages cleanly
        var lhdnClient = Substitute.For<MyERP.EInvoice.Services.ILhdnApiClient>();
        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync("EInvoice.AccessToken").Returns(Task.FromResult<string?>("tok"));
        settings.GetOrNullAsync("EInvoice.Environment").Returns(Task.FromResult<string?>("Sandbox"));
        lhdnClient.SearchTaxpayerAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<MyERP.EInvoice.LhdnEnvironment>(), Arg.Any<string?>())
            .Returns(Task.FromResult(new MyERP.EInvoice.Services.LhdnTaxpayerSearchResponse
            {
                IsFound = false,
                StatusCode = 400,
                ErrorMessage = null
            }));
        var taxpayerSvc = new MyERP.EInvoice.Services.TaxpayerValidationService(lhdnClient, settings);
        var ex = await Should.ThrowAsync<UserFriendlyException>(() => taxpayerSvc.ValidateTaxpayerAsync("BRN", "202001012345"));
        ex.Message.ShouldContain("Status code: 400 As per LHDN,either type or value or taxpayer data is wrong");
    }

    [Fact]
    public async Task LiveHooks_DunningLetterSsti_EmailBodyXss_AndDunningCreditNoteRejection()
    {
        // PR #69917 (live entity hook): DunningType.SetLetterText / DunningLetterText blocks unsafe SSTI expressions
        var dunningType = new DunningType(Guid.NewGuid(), Guid.NewGuid(), "First Notice");
        Should.Throw<BusinessException>(() => dunningType.SetLetterText(new[]
        {
            ((string?)"en", true, (string?)"{{ ''.__class__.__mro__ }}", (string?)"Regards")
        }));
        Should.Throw<BusinessException>(() => dunningType.SetLetterText(new[]
        {
            ((string?)"en", true, (string?)"Safe body", (string?)"{{ frappe.db.sql('DROP TABLE x') }}")
        }));
        Should.NotThrow(() => dunningType.SetLetterText(new[]
        {
            ((string?)"en", true, (string?)"Please remit payment for invoice {{ invoice_no }}.", (string?)"Thank you.")
        }));
        dunningType.LetterText.Count.ShouldBe(1);

        // PR #62747/#69154 (live entity hook): EmailTemplate.Body sanitizes XSS payloads directly on write
        var emailTpl = new EmailTemplate(Guid.NewGuid(), "Welcome", "Hello", "<p>Hi</p><script>xss()</script><iframe src=evil></iframe>");
        emailTpl.Body.ShouldContain("Hi");
        emailTpl.Body.ShouldNotContain("<script>");
        emailTpl.Body.ShouldNotContain("<iframe");

        // Live AppService hook: DunningAppService.CreateFromSalesInvoiceAsync rejects Credit Notes (IsReturn=true)
        var siId = Guid.NewGuid();
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var creditNote = new SalesInvoice(siId, companyId, customerId, "CN-0001", DateTime.UtcNow.AddDays(-20))
        {
            IsReturn = true,
            DueDate = DateTime.UtcNow.AddDays(-10)
        };
        creditNote.AddItem(Guid.NewGuid(), "Return Item", -1m, 100m, 0m);
        creditNote.Submit();

        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        var dunningMgr = new DunningManager(dunningRepo);
        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetAsync(siId, includeDetails: true).Returns(Task.FromResult(creditNote));

        var lazyProvider = Substitute.For<Volo.Abp.DependencyInjection.IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);

        var dunningAppService = new MyERP.Sales.DunningAppService(dunningRepo, dunningMgr)
        {
            LazyServiceProvider = lazyProvider
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => dunningAppService.CreateFromSalesInvoiceAsync(siId));
        ex.Data["detail"]!.ToString()!.ShouldContain("Credit Note");
    }

    [Fact]
    public async Task LiveHooks_IssueXssSanitization_AndQualityInspectionCancelledAndPostedReferenceGuards()
    {
        // PR #62747/#69154 (live entity hook): Issue.Description and Resolution sanitize XSS on write
        var issue = new MyERP.Support.Entities.Issue(Guid.NewGuid(), Guid.NewGuid(), "Login broken")
        {
            Description = "<p>Steps</p><script>steal()</script><img src=x onerror=alert(1)>",
            Resolution = "<b>Fixed</b><iframe src=evil></iframe>"
        };
        issue.Description.ShouldNotBeNull();
        issue.Description!.ShouldContain("Steps");
        issue.Description!.ShouldNotContain("<script>");
        issue.Description!.ShouldNotContain("onerror");
        issue.Resolution.ShouldNotBeNull();
        issue.Resolution!.ShouldContain("Fixed");
        issue.Resolution!.ShouldNotContain("<iframe");
        issue.Description = null;
        issue.Description.ShouldBeNull();

        // Live AppService hook: QualityInspectionAppService rejects Cancelled reference documents and treats Posted invoices as submitted
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var item = new Item(itemId, companyId, "ITEM-QI", "QI Item", ItemType.Goods);
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { item }.AsQueryable()));
        itemRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Item, bool>>>(), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(Task.FromResult(new List<Item> { item }));

        var restrictionRepo = Substitute.For<IRepository<CompanyRestrictionEntry, Guid>>();
        restrictionRepo.GetQueryableAsync().Returns(Task.FromResult(Enumerable.Empty<CompanyRestrictionEntry>().AsQueryable()));
        restrictionRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<CompanyRestrictionEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(Task.FromResult(new List<CompanyRestrictionEntry>()));

        var itemValidation = new ItemTransactionValidationService(itemRepo);
        var companyRestriction = new CompanyRestrictionValidationService(
            restrictionRepo,
            itemRepo,
            Substitute.For<IRepository<Customer, Guid>>(),
            Substitute.For<IRepository<MyERP.Purchasing.Entities.Supplier, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Warehouse, Guid>>());

        var cancelledSiId = Guid.NewGuid();
        var cancelledSi = new SalesInvoice(cancelledSiId, companyId, customerId, "SI-CANC-01", DateTime.UtcNow);
        cancelledSi.AddItem(itemId, "QI Item", 1m, 100m, 0m);
        cancelledSi.Submit();
        cancelledSi.Post();
        cancelledSi.Cancel();

        var postedSiId = Guid.NewGuid();
        var postedSi = new SalesInvoice(postedSiId, companyId, customerId, "SI-POST-01", DateTime.UtcNow);
        postedSi.AddItem(itemId, "QI Item", 1m, 100m, 0m);
        postedSi.Submit();
        postedSi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(cancelledSiId).Returns(Task.FromResult<SalesInvoice?>(cancelledSi));
        siRepo.FindAsync(postedSiId).Returns(Task.FromResult<SalesInvoice?>(postedSi));

        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync(MyERP.Settings.MyERPSettings.Stock.AllowToMakeQualityInspectionAfterPurchaseOrDelivery)
            .Returns(Task.FromResult<string?>("false"));

        var lazyProvider = Substitute.For<Volo.Abp.DependencyInjection.IAbpLazyServiceProvider>();
        lazyProvider.LazyGetRequiredService<ItemTransactionValidationService>().Returns(itemValidation);
        lazyProvider.LazyGetRequiredService<CompanyRestrictionValidationService>().Returns(companyRestriction);
        lazyProvider.LazyGetRequiredService<IRepository<SalesInvoice, Guid>>().Returns(siRepo);
        lazyProvider.LazyGetRequiredService<ISettingProvider>().Returns(settings);

        var qiRepo = Substitute.For<IRepository<QualityInspection, Guid>>();
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        var qiAppService = new MyERP.Inventory.QualityInspectionAppService(qiRepo, numGen)
        {
            LazyServiceProvider = lazyProvider
        };

        var cancelledEx = await Should.ThrowAsync<BusinessException>(() => qiAppService.CreateAsync(new MyERP.Dtos.CreateQualityInspectionDto
        {
            CompanyId = companyId,
            ItemId = itemId,
            InspectionType = InspectionType.Outgoing,
            InspectionDate = DateTime.UtcNow,
            ReferenceType = "SalesInvoice",
            ReferenceId = cancelledSiId
        }));
        cancelledEx.Data["detail"]!.ToString()!.ShouldContain("cancelled");

        await Should.ThrowAsync<BusinessException>(() => qiAppService.CreateAsync(new MyERP.Dtos.CreateQualityInspectionDto
        {
            CompanyId = companyId,
            ItemId = itemId,
            InspectionType = InspectionType.Outgoing,
            InspectionDate = DateTime.UtcNow,
            ReferenceType = "SalesInvoice",
            ReferenceId = postedSiId
        }));
    }

    [Fact]
    public void LiveHooks_AllTransactionTermsContractAndWarrantyClaimSanitizeXssOnWrite()
    {
        var cid = Guid.NewGuid();
        var pid = Guid.NewGuid();
        var iid = Guid.NewGuid();
        var now = DateTime.UtcNow;
        const string payload = "<p>Net 30</p><script>steal()</script><iframe src=evil></iframe><img src=x onerror=alert(1)>";

        var qtn = new Quotation(Guid.NewGuid(), cid, pid, "QTN-01", now) { Terms = payload };
        var so = new SalesOrder(Guid.NewGuid(), cid, pid, "SO-01", now) { Terms = payload };
        var si = new SalesInvoice(Guid.NewGuid(), cid, pid, "SI-01", now) { Terms = payload };
        var po = new PurchaseOrder(Guid.NewGuid(), cid, pid, "PO-01", now) { Terms = payload };
        var pi = new PurchaseInvoice(Guid.NewGuid(), cid, pid, "PI-01", now) { Terms = payload };
        var contract = new MyERP.CRM.Entities.Contract(Guid.NewGuid(), cid, "CON-01", "Customer", pid, now) { ContractTerms = payload };
        var claim = new MyERP.Maintenance.Entities.WarrantyClaim(Guid.NewGuid(), cid, pid, iid, now)
        {
            Complaint = payload,
            Resolution = payload
        };

        foreach (var sanitized in new[] { qtn.Terms, so.Terms, si.Terms, po.Terms, pi.Terms, contract.ContractTerms, claim.Complaint, claim.Resolution })
        {
            sanitized.ShouldNotBeNull();
            sanitized!.ShouldContain("Net 30");
            sanitized!.ShouldNotContain("<script>");
            sanitized!.ShouldNotContain("<iframe");
            sanitized!.ShouldNotContain("onerror");
        }

        qtn.Terms = null;
        qtn.Terms.ShouldBeNull();
        contract.ContractTerms = null;
        contract.ContractTerms.ShouldBeNull();
    }

    [Fact]
    public void PR70058_BankReconciliation_MatchesFinanceBookIncludesBlankAndSelectedBookOnly()
    {
        // Without a finance book filter: blank/null entries match, booked entries do not
        BankReconciliationAppService.MatchesFinanceBook(null, null).ShouldBeTrue();
        BankReconciliationAppService.MatchesFinanceBook("", null).ShouldBeTrue();
        BankReconciliationAppService.MatchesFinanceBook("   ", "").ShouldBeTrue();
        BankReconciliationAppService.MatchesFinanceBook("IFRS", null).ShouldBeFalse();
        BankReconciliationAppService.MatchesFinanceBook("IFRS", "").ShouldBeFalse();

        // With a selected finance book: blank/null entries AND matching book match; other books excluded
        BankReconciliationAppService.MatchesFinanceBook(null, "IFRS").ShouldBeTrue();
        BankReconciliationAppService.MatchesFinanceBook("", "IFRS").ShouldBeTrue();
        BankReconciliationAppService.MatchesFinanceBook("IFRS", "IFRS").ShouldBeTrue();
        BankReconciliationAppService.MatchesFinanceBook("ifrs", " IFRS ").ShouldBeTrue();
        BankReconciliationAppService.MatchesFinanceBook("Tax Book", "IFRS").ShouldBeFalse();
    }

    [Fact]
    public void PR69814_EndTransit_AggregatesReceivedAndFiltersRemainingSerialAndBatchEntries()
    {
        var received = SerialBatchBundleValidationService.AggregateReceivedFromTransit(new (string?, string?, decimal)[]
        {
            ("SN-001", "B-SERIAL", -1m),
            (null, "BATCH-A", -4m),
            (null, "BATCH-A", -2m),
            (null, "BATCH-B", -5m),
        });

        received.SerialNos.ShouldContain("SN-001");
        received.BatchQty.ContainsKey("B-SERIAL").ShouldBeFalse();
        received.BatchQty["BATCH-A"].ShouldBe(6m);
        received.BatchQty["BATCH-B"].ShouldBe(5m);

        var sourceEntries = new[]
        {
            new TransitBundleEntry(1, "SN-001", "B-SERIAL", 1m),
            new TransitBundleEntry(2, "SN-002", "B-SERIAL", 1m),
            new TransitBundleEntry(3, null, "BATCH-A", 4m),
            new TransitBundleEntry(4, null, "BATCH-A", 5m),
            new TransitBundleEntry(5, null, "BATCH-B", 5m),
            new TransitBundleEntry(6, null, "BATCH-C", 3m),
        };

        var remaining = SerialBatchBundleValidationService.FilterRemainingTransitBundleEntries(
            sourceEntries,
            received.SerialNos,
            received.BatchQty);

        remaining.Count.ShouldBe(3);
        remaining[0].ShouldBe(new TransitBundleEntry(1, "SN-002", "B-SERIAL", 1m));
        remaining[1].ShouldBe(new TransitBundleEntry(2, null, "BATCH-A", 3m));
        remaining[2].ShouldBe(new TransitBundleEntry(3, null, "BATCH-C", 3m));
    }

    [Fact]
    public async Task PR69814_TransitTransferService_CreateReceiveAtWarehouseDeductsEarlierPartialReceiptsAndBlocksFullyReceived()
    {
        var companyId = Guid.NewGuid();
        var srcWh = Guid.NewGuid();
        var transitWh = Guid.NewGuid();
        var dstWh = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var batchA = Guid.NewGuid();
        var batchB = Guid.NewGuid();

        var outgoing = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.SendToWarehouse, new DateTime(2026, 11, 1))
        {
            EntryNumber = "SE-TRANSIT-001"
        };
        var rowA = outgoing.AddItem(itemId, 10m, srcWh, transitWh, 25m, batchId: batchA);
        var rowB = outgoing.AddItem(itemId, 5m, srcWh, transitWh, 25m, batchId: batchB);
        outgoing.Submit();
        outgoing.Post();

        // First partial End Transit receipt: took 6 of batchA and all 5 of batchB
        var firstReceipt = new StockEntry(Guid.NewGuid(), companyId, StockEntryType.ReceiveAtWarehouse, new DateTime(2026, 11, 2))
        {
            EntryNumber = "SE-RCV-001",
            ReferenceType = "StockEntry",
            ReferenceId = outgoing.Id
        };
        var rcvA = firstReceipt.AddItem(itemId, 6m, transitWh, dstWh, 25m, batchId: batchA);
        rcvA.SourceStockEntryDetailId = rowA.Id;
        var rcvB = firstReceipt.AddItem(itemId, 5m, transitWh, dstWh, 25m, batchId: batchB);
        rcvB.SourceStockEntryDetailId = rowB.Id;
        firstReceipt.Submit();
        firstReceipt.Post();

        var entries = new List<StockEntry> { outgoing, firstReceipt };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var warehouseRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        var stockEntryRepo = Substitute.For<IRepository<StockEntry, Guid>>();
        stockEntryRepo.GetAsync(outgoing.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(outgoing);
        stockEntryRepo.GetQueryableAsync().Returns(_ => Task.FromResult(entries.AsQueryable()));

        var svc = new TransitTransferService(companyRepo, warehouseRepo, stockEntryRepo);

        var secondReceipt = await svc.CreateReceiveAtWarehouseAsync(outgoing.Id, dstWh, new DateTime(2026, 11, 3));
        secondReceipt.Items.Count.ShouldBe(1);
        secondReceipt.Items[0].BatchId.ShouldBe(batchA);
        secondReceipt.Items[0].Quantity.ShouldBe(4m);
        secondReceipt.Items[0].SourceStockEntryDetailId.ShouldBe(rowA.Id);

        // Once the second receipt is posted, all transit stock is received -> third receipt must fail
        secondReceipt.Submit();
        secondReceipt.Post();
        entries.Add(secondReceipt);

        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.CreateReceiveAtWarehouseAsync(outgoing.Id, dstWh, new DateTime(2026, 11, 4)));
        ex.Data["detail"]!.ToString()!.ShouldContain("already been received");
    }

    [Fact]
    public void PR69626_PaymentEntry_ComputesTotalOutstandingAndRemovesZeroAllocatedReferencesOnSubmit()
    {
        var companyId = Guid.NewGuid();
        var arId = Guid.NewGuid();
        var bankId = Guid.NewGuid();
        var pe = new PaymentEntry(Guid.NewGuid(), companyId, PaymentType.Receive, new DateTime(2026, 12, 1), 300m, arId, bankId);
        pe.References.Add(new PaymentEntryReference(Guid.NewGuid(), pe.Id, "SalesInvoice", Guid.NewGuid(), 500m, 500m, 300m, "SI-001"));
        pe.References.Add(new PaymentEntryReference(Guid.NewGuid(), pe.Id, "SalesInvoice", Guid.NewGuid(), 250m, 250m, 0m, "SI-002"));

        pe.TotalOutstandingAmount.ShouldBe(750m);
        pe.TotalAllocatedAmount.ShouldBe(300m);

        pe.Submit();

        // Zero-allocated row SI-002 is pruned on Submit per ERPNext PR #69626
        pe.References.Count.ShouldBe(1);
        pe.References.Single().ReferenceNumber.ShouldBe("SI-001");
        pe.TotalOutstandingAmount.ShouldBe(500m);
    }

    [Fact]
    public async Task PR70061_GrossProfitReportAppService_QueriesPurchaseInvoicesOnlyOncePerReportRun()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var serviceItemId = Guid.NewGuid();

        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SI-GP-001", new DateTime(2026, 11, 15));
        si.AddItem(serviceItemId, "Consulting", 2m, 500m, 0m);
        si.Submit();
        si.Post();

        var serviceItem = new Item(serviceItemId, companyId, "SRV-001", "Consulting", ItemType.Service);

        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "PI-GP-001", new DateTime(2026, 11, 10));
        pi.AddItem(serviceItemId, "Subcon Consulting", 2m, 300m, 0m);
        pi.Submit();
        pi.Post();

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { si }.AsQueryable()));

        var custRepo = Substitute.For<IRepository<Customer, Guid>>();
        custRepo.GetListAsync(
            Arg.Any<System.Linq.Expressions.Expression<Func<Customer, bool>>>(),
            Arg.Any<bool>(),
            Arg.Any<System.Threading.CancellationToken>())
            .Returns(new List<Customer> { new(customerId, companyId, "Acme") });

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetListAsync(
            Arg.Any<System.Linq.Expressions.Expression<Func<Item, bool>>>(),
            Arg.Any<bool>(),
            Arg.Any<System.Threading.CancellationToken>())
            .Returns(new List<Item> { serviceItem });

        var whRepo = Substitute.For<IRepository<Warehouse, Guid>>();
        whRepo.GetListAsync(
            Arg.Any<System.Linq.Expressions.Expression<Func<Warehouse, bool>>>(),
            Arg.Any<bool>(),
            Arg.Any<System.Threading.CancellationToken>())
            .Returns(new List<Warehouse>());

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.GetListAsync(
            Arg.Any<System.Linq.Expressions.Expression<Func<PurchaseInvoice, bool>>>(),
            Arg.Any<bool>(),
            Arg.Any<System.Threading.CancellationToken>())
            .Returns(new List<PurchaseInvoice> { pi });

        var appService = new MyERP.Sales.GrossProfitReportAppService(
            siRepo,
            new MyERP.Sales.DomainServices.GrossProfitService(null!),
            custRepo,
            itemRepo,
            whRepo,
            purchaseInvoiceRepository: piRepo);

        var report = await appService.GetReportAsync(new MyERP.Sales.GrossProfitRequestDto
        {
            CompanyId = companyId,
            FromDate = new DateTime(2026, 11, 1),
            ToDate = new DateTime(2026, 11, 30),
        });

        report.Items.Count.ShouldBe(1);
        report.Items[0].Cost.ShouldBe(600m);

        // PurchaseInvoice table must be fetched only ONCE (shared by drop-ship and non-stock rate lookups)
        await piRepo.Received(1).GetListAsync(
            Arg.Any<System.Linq.Expressions.Expression<Func<PurchaseInvoice, bool>>>(),
            Arg.Any<bool>(),
            Arg.Any<System.Threading.CancellationToken>());
    }

    [Fact]
    public void MyInvois_ForeignSupplierSelfBilledResolution_DefaultsTinAndStateCode17()
    {
        var (tin, state, country) = MyERP.EInvoice.Services.InvoiceDocumentBuilder.ResolveSupplierTinAndStateForCountry(
            supplierTin: null,
            state: "California",
            countryCode: "United States");

        tin.ShouldBe("EI00000000030");
        state.ShouldBe("17");
        country.ShouldBe("USA");
    }

    [Fact]
    public void PR69376_AssetCapitalization_RepricesSameItemFifoRowsTogetherAndRecalculatesOnRemoval()
    {
        var companyId = Guid.NewGuid();
        var targetAssetId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();

        var cap = new MyERP.Assets.Entities.AssetCapitalization(
            Guid.NewGuid(), companyId, "AS-CAP-001", new DateTime(2026, 12, 1), targetAssetId);

        // Two rows of the same item in the same warehouse: FIFO layers are 2 units @ 100, then 2 units @ 200
        cap.AddStockItem(itemId, "Steel Plate", 2m, 100m, whId);
        cap.AddStockItem(itemId, "Steel Plate", 2m, 100m, whId);
        cap.AddServiceItem(Guid.NewGuid(), "Welding", 50m);
        cap.AddConsumedAsset(Guid.NewGuid(), "Old Frame", 300m);

        decimal FifoRate(Guid _, Guid? __, decimal qty, decimal earlierQty)
        {
            // First 2 units cost 100 each; units beyond 2 cost 200 each
            var firstLayerTake = Math.Max(0m, Math.Min(qty, 2m - earlierQty));
            var secondLayerTake = qty - firstLayerTake;
            return ((firstLayerTake * 100m) + (secondLayerTake * 200m)) / qty;
        }

        cap.RepriceStockItems(FifoRate);
        cap.StockItems[0].Rate.ShouldBe(100m);
        cap.StockItems[0].Amount.ShouldBe(200m);
        cap.StockItems[1].Rate.ShouldBe(200m);
        cap.StockItems[1].Amount.ShouldBe(400m);
        cap.TotalCapitalizedAmount.ShouldBe(950m); // 200 + 400 + 50 + 300

        // Removing the first stock row shifts the second row onto the cheaper first FIFO layer (100)
        cap.RemoveStockItem(cap.StockItems[0].Id, FifoRate).ShouldBeTrue();
        cap.StockItems.Count.ShouldBe(1);
        cap.StockItems[0].Rate.ShouldBe(100m);
        cap.StockItems[0].Amount.ShouldBe(200m);
        cap.TotalCapitalizedAmount.ShouldBe(550m); // 200 + 50 + 300

        // Removing service and consumed asset rows recalculates totals immediately
        cap.RemoveServiceItem(cap.ServiceItems[0].Id).ShouldBeTrue();
        cap.TotalCapitalizedAmount.ShouldBe(500m);

        cap.RemoveConsumedAsset(cap.ConsumedAssets[0].Id).ShouldBeTrue();
        cap.TotalCapitalizedAmount.ShouldBe(200m);
    }

    [Fact]
    public async Task AssetCapitalizationAppService_UpdateAsync_BlocksCrossCompanyTargetAndDraftConsumedAsset()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var validTargetId = Guid.NewGuid();
        var foreignTargetId = Guid.NewGuid();
        var draftConsumedId = Guid.NewGuid();

        var cap = new MyERP.Assets.Entities.AssetCapitalization(
            Guid.NewGuid(), companyA, "AS-CAP-002", new DateTime(2026, 12, 1), validTargetId);

        var capRepo = Substitute.For<IRepository<MyERP.Assets.Entities.AssetCapitalization, Guid>>();
        capRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<MyERP.Assets.Entities.AssetCapitalization, object>>[]>())
            .Returns(Task.FromResult(new[] { cap }.AsQueryable()));

        var validTarget = new MyERP.Assets.Entities.Asset(validTargetId, companyA, "AST-001", "Lathe", DateTime.UtcNow, 1000m);
        var foreignTarget = new MyERP.Assets.Entities.Asset(foreignTargetId, companyB, "AST-002", "Other Co Lathe", DateTime.UtcNow, 1000m);
        var draftConsumed = new MyERP.Assets.Entities.Asset(draftConsumedId, companyA, "AST-003", "Draft Part", DateTime.UtcNow, 200m);

        var assetRepo = Substitute.For<IRepository<MyERP.Assets.Entities.Asset, Guid>>();
        assetRepo.GetAsync(validTargetId, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(validTarget);
        assetRepo.GetAsync(foreignTargetId, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(foreignTarget);
        assetRepo.GetAsync(draftConsumedId, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(draftConsumed);

        var svc = new MyERP.Assets.AssetCapitalizationAppService(
            capRepo,
            assetRepo,
            Substitute.For<IRepository<MyERP.Assets.Entities.AssetActivity, Guid>>(),
            new MyERP.AssetCapitalizationMapper(),
            null!,
            null!);

        var mismatchEx = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(cap.Id, new MyERP.Assets.CreateUpdateAssetCapitalizationDto
        {
            CompanyId = companyA,
            PostingDate = new DateTime(2026, 12, 1),
            TargetAssetId = foreignTargetId,
        }));
        mismatchEx.Code.ShouldBe(MyERPDomainErrorCodes.AssetCompanyMismatch);

        var draftEx = await Should.ThrowAsync<BusinessException>(() => svc.UpdateAsync(cap.Id, new MyERP.Assets.CreateUpdateAssetCapitalizationDto
        {
            CompanyId = companyA,
            PostingDate = new DateTime(2026, 12, 1),
            TargetAssetId = validTargetId,
            ConsumedAssets = new List<MyERP.Assets.CreateUpdateAssetCapitalizationAssetItemDto>
            {
                new() { AssetId = draftConsumedId, AssetName = "Draft Part", CurrentValue = 200m }
            }
        }));
        draftEx.Code.ShouldBe(MyERPDomainErrorCodes.AssetCannotBeMoved);
    }

    [Fact]
    public async Task SubmittableAppServices_BlockDeletingOrUpdatingNonDraftDocuments()
    {
        var cid = Guid.NewGuid();
        var now = DateTime.UtcNow;

        // 1. BankGuarantee: submitted blocks Update and Delete; draft allows Delete
        var bgSub = new BankGuarantee(Guid.NewGuid(), cid, BankGuaranteeType.Receiving, 5000m, now, 180, customerId: Guid.NewGuid())
        {
            BankGuaranteeNumber = "BG-001",
            NameOfBeneficiary = "Acme Sdn Bhd",
            Bank = "Maybank"
        };
        bgSub.Submit();
        var bgDraft = new BankGuarantee(Guid.NewGuid(), cid, BankGuaranteeType.Receiving, 1000m, now, 180, customerId: Guid.NewGuid());
        var bgRepo = Substitute.For<IRepository<BankGuarantee, Guid>>();
        bgRepo.GetAsync(bgSub.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(bgSub);
        bgRepo.GetAsync(bgDraft.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(bgDraft);
        var bgSvc = new BankGuaranteeAppService(bgRepo);

        (await Should.ThrowAsync<BusinessException>(() => bgSvc.UpdateAsync(bgSub.Id, new CreateUpdateBankGuaranteeDto
        {
            CompanyId = cid,
            Amount = 6000m,
            StartDate = now,
            ValidityDays = 180
        }))).Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        (await Should.ThrowAsync<BusinessException>(() => bgSvc.DeleteAsync(bgSub.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        await bgSvc.DeleteAsync(bgDraft.Id);
        await bgRepo.Received(1).DeleteAsync(bgDraft, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>());

        // 2. PaymentOrder (GL-posting financial doc): submitted blocks Delete
        var poSub = new PaymentOrder(Guid.NewGuid(), cid, PaymentOrderType.PaymentRequest, now, Guid.NewGuid());
        poSub.AddReference("PaymentRequest", Guid.NewGuid(), 250m, Guid.NewGuid(), "Bank Transfer", Guid.NewGuid(), "PR-001");
        poSub.Submit();
        var poRepo = Substitute.For<IRepository<PaymentOrder, Guid>>();
        poRepo.GetAsync(poSub.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(poSub);
        var poSvc = new PaymentOrderAppService(poRepo, null!, null!, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => poSvc.DeleteAsync(poSub.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // 3. MaintenanceSchedule: submitted blocks Update and Delete
        var msSub = new MyERP.Maintenance.Entities.MaintenanceSchedule(Guid.NewGuid(), cid, now, now.AddMonths(12), "Monthly");
        msSub.AddDetail(new MyERP.Maintenance.Entities.MaintenanceScheduleDetail(Guid.NewGuid(), msSub.Id, now.AddMonths(1)));
        msSub.Submit();
        var msRepo = Substitute.For<IRepository<MyERP.Maintenance.Entities.MaintenanceSchedule, Guid>>();
        msRepo.GetAsync(msSub.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(msSub);
        var msSvc = new MyERP.Maintenance.MaintenanceScheduleAppService(msRepo);
        (await Should.ThrowAsync<BusinessException>(() => msSvc.UpdateAsync(msSub.Id, new MyERP.Maintenance.CreateMaintenanceScheduleDto())))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        (await Should.ThrowAsync<BusinessException>(() => msSvc.DeleteAsync(msSub.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // 4. MaintenanceVisit: completed blocks Update and Delete
        var mvDone = new MyERP.Maintenance.Entities.MaintenanceVisit(Guid.NewGuid(), cid, now, "Scheduled");
        mvDone.Complete();
        var mvRepo = Substitute.For<IRepository<MyERP.Maintenance.Entities.MaintenanceVisit, Guid>>();
        mvRepo.GetAsync(mvDone.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(mvDone);
        var mvSvc = new MyERP.Maintenance.MaintenanceVisitAppService(mvRepo, null!);
        (await Should.ThrowAsync<BusinessException>(() => mvSvc.UpdateAsync(mvDone.Id, new MyERP.Maintenance.CreateMaintenanceVisitDto())))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        (await Should.ThrowAsync<BusinessException>(() => mvSvc.DeleteAsync(mvDone.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // 5. ProductionPlan: submitted blocks Delete
        var ppSub = new MyERP.Manufacturing.Entities.ProductionPlan(Guid.NewGuid(), cid, "PP-001", now);
        ppSub.AddPlannedItem(new MyERP.Manufacturing.Entities.ProductionPlanItem(Guid.NewGuid(), ppSub.Id, Guid.NewGuid(), "Widget", Guid.NewGuid(), 10m));
        ppSub.Submit();
        var ppRepo = Substitute.For<IRepository<MyERP.Manufacturing.Entities.ProductionPlan, Guid>>();
        ppRepo.GetAsync(ppSub.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(ppSub);
        var ppSvc = new MyERP.Manufacturing.ProductionPlanAppService(ppRepo, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => ppSvc.DeleteAsync(ppSub.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        // 6. MaterialRequest: submitted blocks Delete
        var mrSub = new MaterialRequest(Guid.NewGuid(), cid, "MR-001", MyERP.Purchasing.MaterialRequestType.Purchase, now);
        mrSub.AddItem(Guid.NewGuid(), "Bolt", 5m, "Unit");
        mrSub.Submit();
        var mrRepo = Substitute.For<IRepository<MaterialRequest, Guid>>();
        mrRepo.GetAsync(mrSub.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(mrSub);
        var mrSvc = new MyERP.Purchasing.MaterialRequestAppService(mrRepo, null!, null!, null!, null!, null!);
        (await Should.ThrowAsync<BusinessException>(() => mrSvc.DeleteAsync(mrSub.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
    }

    [Fact]
    public async Task Security_And_Workflow_Guards_Protect_StockSerialSync_Contract_And_Shipment()
    {
        // 1. StockQtyVsSerialNoCountAppService must enforce authorization on class & mutating sync method
        var syncType = typeof(MyERP.Inventory.StockQtyVsSerialNoCountAppService);
        var classAuth = syncType.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .FirstOrDefault();
        classAuth.ShouldNotBeNull();
        classAuth.Policy.ShouldBe(MyERP.Permissions.MyERPPermissions.Items.Default);

        var syncMethodAuth = syncType.GetMethod(nameof(MyERP.Inventory.StockQtyVsSerialNoCountAppService.SyncSerialNoStatusAsync))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .FirstOrDefault();
        syncMethodAuth.ShouldNotBeNull();
        syncMethodAuth.Policy.ShouldBe(MyERP.Permissions.MyERPPermissions.Items.Edit);

        // 2. Prospect/Contract/Shipment state transitions enforce granular authorization
        typeof(MyERP.CRM.ProspectAppService)
            .GetMethod(nameof(MyERP.CRM.ProspectAppService.ConvertToCustomerAsync))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ShouldContain(MyERP.Permissions.MyERPPermissions.Leads.Convert);

        typeof(MyERP.CRM.ProspectAppService)
            .GetMethod(nameof(MyERP.CRM.ProspectAppService.DeleteAsync))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ShouldContain(MyERP.Permissions.MyERPPermissions.Leads.Delete);

        foreach (var methodName in new[]
        {
            nameof(MyERP.CRM.ContractAppService.SignAsync),
            nameof(MyERP.CRM.ContractAppService.RenewAsync),
            nameof(MyERP.CRM.ContractAppService.CancelAsync),
        })
        {
            typeof(MyERP.CRM.ContractAppService)
                .GetMethod(methodName)!
                .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
                .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
                .Select(a => a.Policy)
                .ShouldContain(MyERP.Permissions.MyERPPermissions.Leads.Edit);
        }

        typeof(MyERP.CRM.ShipmentAppService)
            .GetMethod(nameof(MyERP.CRM.ShipmentAppService.SubmitAsync))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ShouldContain(MyERP.Permissions.MyERPPermissions.SalesOrders.Submit);

        typeof(MyERP.CRM.ShipmentAppService)
            .GetMethod(nameof(MyERP.CRM.ShipmentAppService.CancelAsync))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ShouldContain(MyERP.Permissions.MyERPPermissions.SalesOrders.Cancel);

        var cid = Guid.NewGuid();
        var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        // 3. ContractAppService.UpdateAsync: blocks Signed/Active & Cancelled contracts, allows Unsigned
        var signedContract = new MyERP.CRM.Entities.Contract(Guid.NewGuid(), cid, "CON-001", "Customer", Guid.NewGuid(), now);
        signedContract.Sign(now);
        var unsignedContract = new MyERP.CRM.Entities.Contract(Guid.NewGuid(), cid, "CON-002", "Customer", Guid.NewGuid(), now);

        var contractRepo = Substitute.For<IRepository<MyERP.CRM.Entities.Contract, Guid>>();
        contractRepo.GetAsync(signedContract.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(signedContract);
        contractRepo.GetAsync(unsignedContract.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(unsignedContract);
        var contractSvc = new MyERP.CRM.ContractAppService(contractRepo, null!, null!);

        (await Should.ThrowAsync<BusinessException>(() =>
            contractSvc.UpdateAsync(signedContract.Id, new MyERP.CRM.CreateContractDto { ContractName = "Tampered" })))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        var updated = await contractSvc.UpdateAsync(unsignedContract.Id, new MyERP.CRM.CreateContractDto
        {
            ContractName = "Updated Draft",
            ContractValue = 1500m,
        });
        updated.ContractName.ShouldBe("Updated Draft");
        updated.ContractValue.ShouldBe(1500m);

        // 4. ShipmentAppService.DeleteAsync: blocks Booked/Submitted shipments, allows Draft delete
        var bookedShipment = new MyERP.Sales.Entities.Shipment(Guid.NewGuid(), cid, "SHIP-001");
        bookedShipment.Submit();
        var draftShipment = new MyERP.Sales.Entities.Shipment(Guid.NewGuid(), cid, "SHIP-002");

        var shipmentRepo = Substitute.For<IRepository<MyERP.Sales.Entities.Shipment, Guid>>();
        shipmentRepo.GetAsync(bookedShipment.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(bookedShipment);
        shipmentRepo.GetAsync(draftShipment.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(draftShipment);
        var shipmentSvc = new MyERP.CRM.ShipmentAppService(shipmentRepo, null!);

        (await Should.ThrowAsync<BusinessException>(() => shipmentSvc.DeleteAsync(bookedShipment.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);

        await shipmentSvc.DeleteAsync(draftShipment.Id);
        await shipmentRepo.Received(1).DeleteAsync(draftShipment, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>());
    }

    [Fact]
    public async Task Batch8_Workflow_Guards_And_Granular_Authorization_Protect_Share_Forecast_Trip_Maintenance_QI_Ldc()
    {
        // 1. Granular [Authorize] on QualityInspectionTemplateAppService and LowerDeductionCertificateAppService
        typeof(MyERP.Inventory.QualityInspectionTemplateAppService)
            .GetMethod(nameof(MyERP.Inventory.QualityInspectionTemplateAppService.ToggleAsync))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ShouldContain(MyERP.Permissions.MyERPPermissions.QualityInspections.Edit);

        typeof(MyERP.Inventory.QualityInspectionTemplateAppService)
            .GetMethod(nameof(MyERP.Inventory.QualityInspectionTemplateAppService.DeleteAsync))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ShouldContain(MyERP.Permissions.MyERPPermissions.QualityInspections.Delete);

        typeof(MyERP.Tax.LowerDeductionCertificateAppService)
            .GetMethod(nameof(MyERP.Tax.LowerDeductionCertificateAppService.CreateAsync))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ShouldContain(MyERP.Permissions.MyERPPermissions.TaxCategories.Create);

        typeof(MyERP.Tax.LowerDeductionCertificateAppService)
            .GetMethod(nameof(MyERP.Tax.LowerDeductionCertificateAppService.UpdateAsync))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ShouldContain(MyERP.Permissions.MyERPPermissions.TaxCategories.Edit);

        typeof(MyERP.Tax.LowerDeductionCertificateAppService)
            .GetMethod(nameof(MyERP.Tax.LowerDeductionCertificateAppService.DeleteAsync))!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ShouldContain(MyERP.Permissions.MyERPPermissions.TaxCategories.Delete);

        var cid = Guid.NewGuid();
        var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        // 2. ShareTransferAppService: submitted blocks Update and Delete; draft delete succeeds
        var subTransfer = new MyERP.Accounting.Entities.ShareTransfer(
            Guid.NewGuid(), cid, MyERP.Accounting.ShareTransferType.Issue, now, Guid.NewGuid(), 1, 10, 5m);
        subTransfer.MarkSubmitted();
        var draftTransfer = new MyERP.Accounting.Entities.ShareTransfer(
            Guid.NewGuid(), cid, MyERP.Accounting.ShareTransferType.Issue, now, Guid.NewGuid(), 11, 20, 5m);
        var stRepo = Substitute.For<IRepository<MyERP.Accounting.Entities.ShareTransfer, Guid>>();
        stRepo.GetAsync(subTransfer.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(subTransfer);
        stRepo.GetAsync(draftTransfer.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(draftTransfer);
        var stSvc = new MyERP.Accounting.ShareTransferAppService(stRepo, null!, null!);

        (await Should.ThrowAsync<BusinessException>(() =>
            stSvc.UpdateAsync(subTransfer.Id, new MyERP.Accounting.CreateUpdateShareTransferDto())))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        (await Should.ThrowAsync<BusinessException>(() => stSvc.DeleteAsync(subTransfer.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        await stSvc.DeleteAsync(draftTransfer.Id);
        await stRepo.Received(1).DeleteAsync(draftTransfer, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>());

        // 3. SalesForecastAppService: submitted blocks Delete; draft delete succeeds
        var sfItemId = Guid.NewGuid();
        var subForecast = new MyERP.Manufacturing.Entities.SalesForecast(Guid.NewGuid(), cid, "SF-001", now, Guid.NewGuid());
        subForecast.SetSelectedItems(new[] { sfItemId });
        subForecast.GenerateDemand(new Dictionary<Guid, (string Name, string Uom)> { [sfItemId] = ("Widget", "Unit") });
        subForecast.Submit();
        var draftForecast = new MyERP.Manufacturing.Entities.SalesForecast(Guid.NewGuid(), cid, "SF-002", now, Guid.NewGuid());
        var sfRepo = Substitute.For<IRepository<MyERP.Manufacturing.Entities.SalesForecast, Guid>>();
        sfRepo.GetAsync(subForecast.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(subForecast);
        sfRepo.GetAsync(draftForecast.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(draftForecast);
        var sfSvc = new MyERP.Manufacturing.SalesForecastAppService(sfRepo, null!, null!, null!, null!);

        (await Should.ThrowAsync<BusinessException>(() => sfSvc.DeleteAsync(subForecast.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        await sfSvc.DeleteAsync(draftForecast.Id);
        await sfRepo.Received(1).DeleteAsync(draftForecast, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>());

        // 4. DeliveryTripAppService: scheduled blocks Delete; draft delete succeeds
        var schedTrip = new MyERP.Inventory.Entities.DeliveryTrip(Guid.NewGuid(), cid, "DT-001", "DRV-1", "VEH-1", now);
        schedTrip.AddStop("123 Main St");
        schedTrip.Schedule();
        var draftTrip = new MyERP.Inventory.Entities.DeliveryTrip(Guid.NewGuid(), cid, "DT-002", "DRV-1", "VEH-1", now);
        var dtRepo = Substitute.For<IRepository<MyERP.Inventory.Entities.DeliveryTrip, Guid>>();
        dtRepo.GetAsync(schedTrip.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(schedTrip);
        dtRepo.GetAsync(draftTrip.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(draftTrip);
        var dtSvc = new MyERP.Inventory.DeliveryTripAppService(dtRepo, null!, null!, null!);

        (await Should.ThrowAsync<BusinessException>(() => dtSvc.DeleteAsync(schedTrip.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        await dtSvc.DeleteAsync(draftTrip.Id);
        await dtRepo.Received(1).DeleteAsync(draftTrip, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>());

        // 5. AssetMaintenanceLogAppService: completed blocks Update and Delete; planned delete succeeds
        var doneLog = new MyERP.Maintenance.Entities.AssetMaintenanceLog(
            Guid.NewGuid(), cid, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Oil Change", now);
        doneLog.Complete(now, "Changed oil");
        var plannedLog = new MyERP.Maintenance.Entities.AssetMaintenanceLog(
            Guid.NewGuid(), cid, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Belt Check", now);
        var amlRepo = Substitute.For<IRepository<MyERP.Maintenance.Entities.AssetMaintenanceLog, Guid>>();
        amlRepo.GetAsync(doneLog.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(doneLog);
        amlRepo.GetAsync(plannedLog.Id, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(plannedLog);
        var amlSvc = new MyERP.Assets.AssetMaintenanceLogAppService(amlRepo, null!, null!);

        (await Should.ThrowAsync<BusinessException>(() =>
            amlSvc.UpdateAsync(doneLog.Id, new MyERP.Assets.CreateUpdateAssetMaintenanceLogDto())))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        (await Should.ThrowAsync<BusinessException>(() => amlSvc.DeleteAsync(doneLog.Id)))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidStatusTransition);
        await amlSvc.DeleteAsync(plannedLog.Id);
        await amlRepo.Received(1).DeleteAsync(plannedLog, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>());
    }

    [Fact]
    public void Batch9_WorkOrder_StockReservation_Matches_SoRow_ProductionPlanFallback_And_AlternativeItems()
    {
        var soId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var soRow1 = Guid.NewGuid();
        var soRow2 = Guid.NewGuid();

        var soRows = new[]
        {
            (soId, soRow1, itemId, true, 5m),
            (soId, soRow2, itemId, true, 8m),
            (soId, Guid.NewGuid(), itemId, false, 3m),
        };

        // 1. ac74ad73f4: when Work Order targets specific SalesOrderItemId, reserve only for that row
        var targeted = MyERP.Manufacturing.DomainServices.WorkOrderManager.FilterSalesOrderItemsForFinishedGoodReservation(
            soId, itemId, soRow2, soRows);
        targeted.Count.ShouldBe(1);
        targeted[0].SalesOrderItemId.ShouldBe(soRow2);
        targeted[0].StockQty.ShouldBe(8m);

        // Without specific SalesOrderItemId, falls back to all submitted rows of that item
        var allSubmitted = MyERP.Manufacturing.DomainServices.WorkOrderManager.FilterSalesOrderItemsForFinishedGoodReservation(
            soId, itemId, null, soRows);
        allSubmitted.Count.ShouldBe(2);

        // 2. b7ea9e1ef9: only hand off Production Plan reservations when Production Plan actually holds reserved stock
        var planId = Guid.NewGuid();
        MyERP.Manufacturing.DomainServices.WorkOrderManager.ShouldHandOffProductionPlanReservations(planId, true, true).ShouldBeTrue();
        MyERP.Manufacturing.DomainServices.WorkOrderManager.ShouldHandOffProductionPlanReservations(planId, true, false).ShouldBeFalse();
        MyERP.Manufacturing.DomainServices.WorkOrderManager.ShouldHandOffProductionPlanReservations(null, true, true).ShouldBeFalse();
        MyERP.Manufacturing.DomainServices.WorkOrderManager.ShouldHandOffProductionPlanReservations(planId, false, true).ShouldBeFalse();

        // 3. 466128df15: alternative item resolves voucher_detail_no via OriginalItemId and matches consumption without item filter
        var origItemId = Guid.NewGuid();
        var altItemId = Guid.NewGuid();
        var woRowId = Guid.NewGuid();
        var map = new Dictionary<Guid, Guid> { [origItemId] = woRowId };

        MyERP.Manufacturing.DomainServices.WorkOrderManager.ResolveReservationVoucherDetailIdForTransfer(altItemId, origItemId, map)
            .ShouldBe(woRowId);
        MyERP.Manufacturing.DomainServices.WorkOrderManager.ResolveReservationVoucherDetailIdForTransfer(origItemId, null, map)
            .ShouldBe(woRowId);

        var woId = Guid.NewGuid();
        var wipWhId = Guid.NewGuid();
        var altResId = Guid.NewGuid();
        var reservations = new[]
        {
            (altResId, woId, woRowId, wipWhId, altItemId, 4m, 0m),
            (Guid.NewGuid(), woId, Guid.NewGuid(), wipWhId, origItemId, 2m, 0m),
        };
        var matched = MyERP.Manufacturing.DomainServices.WorkOrderManager.MatchConsumedReservationEntries(
            woId, woRowId, wipWhId, reservations);
        matched.Count.ShouldBe(1);
        matched[0].ReservationId.ShouldBe(altResId);
        matched[0].ReservedItemId.ShouldBe(altItemId);
    }

    [Fact]
    public void Batch10_LetterHead_And_PrintFormat_Mutators_Enforce_SettingsEdit_Permission()
    {
        foreach (var methodName in new[]
        {
            nameof(MyERP.Core.LetterHeadAppService.CreateAsync),
            nameof(MyERP.Core.LetterHeadAppService.UpdateAsync),
            nameof(MyERP.Core.LetterHeadAppService.SetDefaultAsync),
            nameof(MyERP.Core.LetterHeadAppService.DeleteAsync),
        })
        {
            typeof(MyERP.Core.LetterHeadAppService)
                .GetMethod(methodName)!
                .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
                .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
                .Select(a => a.Policy)
                .ShouldContain(MyERP.Permissions.MyERPPermissions.Settings.Edit);
        }

        foreach (var methodName in new[]
        {
            nameof(MyERP.Settings.PrintFormatAppService.CreateAsync),
            nameof(MyERP.Settings.PrintFormatAppService.UpdateAsync),
            nameof(MyERP.Settings.PrintFormatAppService.DeleteAsync),
        })
        {
            typeof(MyERP.Settings.PrintFormatAppService)
                .GetMethod(methodName)!
                .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
                .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
                .Select(a => a.Policy)
                .ShouldContain(MyERP.Permissions.MyERPPermissions.Settings.Edit);
        }
    }

    [Fact]
    public void Batch11_ContractTemplate_And_LetterHead_Sanitize_RichText_Against_Xss()
    {
        var tpl = new MyERP.CRM.Entities.ContractTemplate(Guid.NewGuid(), "MSA Template")
        {
            ContractTerms = "<p>Agreement for {{party}}</p><script>alert(1)</script><iframe src=\"javascript:evil()\"></iframe>",
        };
        tpl.ContractTerms.ShouldNotBeNull();
        tpl.ContractTerms!.ShouldNotContain("<script");
        tpl.ContractTerms.ShouldNotContain("<iframe");
        tpl.ContractTerms.ShouldContain("Agreement for {{party}}");

        // Render also sanitizes substituted placeholder values (ERPNext 36028315f5)
        var rendered = tpl.Render(new Dictionary<string, string>
        {
            ["party"] = "Acme <img src=x onerror=alert(2)>",
        });
        rendered.ShouldNotContain("onerror=");
        rendered.ShouldContain("Acme");

        var lh = new MyERP.Core.Entities.LetterHead(Guid.NewGuid(), Guid.NewGuid(), "Corp LH")
        {
            HeaderContent = "<div><b>Corp</b><script>steal()</script></div>",
            FooterContent = "<p onclick=\"evil()\">Footer</p>",
        };
        lh.HeaderContent!.ShouldNotContain("<script");
        lh.HeaderContent.ShouldContain("<b>Corp</b>");
        lh.FooterContent!.ShouldNotContain("onclick=");
        lh.FooterContent.ShouldContain("Footer");
    }

    [Fact]
    public void Batch12_Payment_And_Bank_Reconciliation_Mutators_Enforce_PaymentEntriesEdit_Permission()
    {
        foreach (var methodName in new[]
        {
            nameof(MyERP.Accounting.PaymentReconciliationAppService.ReconcileAsync),
            nameof(MyERP.Accounting.PaymentReconciliationAppService.UnreconcileAsync),
            nameof(MyERP.Accounting.PaymentReconciliationAppService.UnreconcileAllocationsAsync),
        })
        {
            typeof(MyERP.Accounting.PaymentReconciliationAppService)
                .GetMethod(methodName)!
                .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
                .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
                .Select(a => a.Policy)
                .ShouldContain(MyERP.Permissions.MyERPPermissions.PaymentEntries.Edit);
        }

        foreach (var methodName in new[]
        {
            nameof(MyERP.Accounting.BankReconciliationAppService.ReconcileAsync),
            nameof(MyERP.Accounting.BankReconciliationAppService.UnreconcileAsync),
            nameof(MyERP.Accounting.BankReconciliationAppService.ImportTransactionAsync),
            nameof(MyERP.Accounting.BankReconciliationAppService.AutoMatchAsync),
        })
        {
            typeof(MyERP.Accounting.BankReconciliationAppService)
                .GetMethod(methodName)!
                .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
                .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
                .Select(a => a.Policy)
                .ShouldContain(MyERP.Permissions.MyERPPermissions.PaymentEntries.Edit);
        }
    }

    [Fact]
    public void Batch13_Remaining_AppService_Mutators_Enforce_Granular_Permissions()
    {
        static void AssertPolicy(Type type, string method, string expectedPolicy)
        {
            type.GetMethod(method)!
                .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
                .OfType<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
                .Select(a => a.Policy)
                .ShouldContain(expectedPolicy);
        }

        AssertPolicy(typeof(MyERP.Purchasing.PurchaseOrderAppService), nameof(MyERP.Purchasing.PurchaseOrderAppService.CreateAsync), MyERP.Permissions.MyERPPermissions.PurchaseOrders.Create);
        AssertPolicy(typeof(MyERP.Accounting.BankStatementImportAppService), nameof(MyERP.Accounting.BankStatementImportAppService.ImportFromCsvAsync), MyERP.Permissions.MyERPPermissions.PaymentEntries.Create);
        AssertPolicy(typeof(MyERP.Accounting.BankStatementImportAppService), nameof(MyERP.Accounting.BankStatementImportAppService.ImportFromMt940Async), MyERP.Permissions.MyERPPermissions.PaymentEntries.Create);
        AssertPolicy(typeof(MyERP.Inventory.PriceListAppService), nameof(MyERP.Inventory.PriceListAppService.CreateAsync), MyERP.Permissions.MyERPPermissions.Items.Create);
        AssertPolicy(typeof(MyERP.Inventory.PriceListAppService), nameof(MyERP.Inventory.PriceListAppService.UpdateAsync), MyERP.Permissions.MyERPPermissions.Items.Edit);
        AssertPolicy(typeof(MyERP.Inventory.StockBalanceAppService), nameof(MyERP.Inventory.StockBalanceAppService.RecalculateBinQtyAsync), MyERP.Permissions.MyERPPermissions.StockEntries.Edit);
        AssertPolicy(typeof(MyERP.Maintenance.MaintenanceScheduleAppService), nameof(MyERP.Maintenance.MaintenanceScheduleAppService.CreateFromSalesOrderAsync), MyERP.Permissions.MyERPPermissions.MaintenanceSchedules.Create);
        AssertPolicy(typeof(MyERP.Manufacturing.ManufacturingAppService), nameof(MyERP.Manufacturing.ManufacturingAppService.UpdateBomCostAsync), MyERP.Permissions.MyERPPermissions.Manufacturing.Edit);
        AssertPolicy(typeof(MyERP.Sales.CouponCodeAppService), nameof(MyERP.Sales.CouponCodeAppService.ValidateAndApplyAsync), MyERP.Permissions.MyERPPermissions.SalesInvoices.Edit);
        AssertPolicy(typeof(MyERP.Sales.CouponCodeAppService), nameof(MyERP.Sales.CouponCodeAppService.ReverseUsageAsync), MyERP.Permissions.MyERPPermissions.SalesInvoices.Edit);
        AssertPolicy(typeof(MyERP.Assets.AssetActivityAppService), nameof(MyERP.Assets.AssetActivityAppService.CreateAsync), MyERP.Permissions.MyERPPermissions.Assets.Edit);
    }

    [Fact]
    public async Task Batch14_PaymentLedgerRepost_Enforces_Mandatory_Company_VoucherType_And_VoucherId()
    {
        var svc = new MyERP.Accounting.PaymentLedgerRepostAppService(null!);
        var cid = Guid.NewGuid();
        var vid = Guid.NewGuid();

        (await Should.ThrowAsync<BusinessException>(() => svc.RepostAsync(new MyERP.Accounting.RepostPaymentLedgerDto
        {
            CompanyId = Guid.Empty,
            VoucherType = "SalesInvoice",
            VoucherId = vid,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => svc.RepostAsync(new MyERP.Accounting.RepostPaymentLedgerDto
        {
            CompanyId = cid,
            VoucherType = "",
            VoucherId = vid,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => svc.RepostAsync(new MyERP.Accounting.RepostPaymentLedgerDto
        {
            CompanyId = cid,
            VoucherType = "InvalidDocType",
            VoucherId = vid,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => svc.RepostAsync(new MyERP.Accounting.RepostPaymentLedgerDto
        {
            CompanyId = cid,
            VoucherType = "SalesInvoice",
            VoucherId = Guid.Empty,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => svc.RepostForCompanyAsync(new MyERP.Accounting.RepostPaymentLedgerForCompanyDto
        {
            CompanyId = Guid.Empty,
            FromDate = new DateTime(2026, 1, 1),
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task Batch15_GlRepost_And_RepostAccountingLedger_Enforce_Input_Company_And_Details_Loading()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var invId = Guid.NewGuid();
        var foreignInv = new SalesInvoice(invId, companyB, Guid.NewGuid(), "SINV-B", new DateTime(2026, 6, 1));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.FindAsync(invId, Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>()).Returns(foreignInv);

        var glSvc = new MyERP.Accounting.GlRepostAppService(null!, siRepo, null!, null!, null!, null!, null!, null!);

        // GlRepost rejects empty CompanyId, invalid VoucherType, empty VoucherId, and cross-company documents
        (await Should.ThrowAsync<BusinessException>(() => glSvc.RepostAsync(new MyERP.Accounting.RepostGlDto
        {
            CompanyId = Guid.Empty,
            VoucherType = "SalesInvoice",
            VoucherId = invId,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => glSvc.RepostAsync(new MyERP.Accounting.RepostGlDto
        {
            CompanyId = companyA,
            VoucherType = "UnknownDoc",
            VoucherId = invId,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.RepostVoucherTypeNotAllowed);

        (await Should.ThrowAsync<BusinessException>(() => glSvc.RepostAsync(new MyERP.Accounting.RepostGlDto
        {
            CompanyId = companyA,
            VoucherType = "SalesInvoice",
            VoucherId = Guid.Empty,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => glSvc.RepostAsync(new MyERP.Accounting.RepostGlDto
        {
            CompanyId = companyA,
            VoucherType = "SalesInvoice",
            VoucherId = invId,
        }))).Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        (await Should.ThrowAsync<BusinessException>(() => glSvc.RepostBatchAsync(new MyERP.Accounting.RepostBatchGlDto
        {
            CompanyId = companyA,
            Vouchers = [],
        }))).Code.ShouldBe(MyERPDomainErrorCodes.RepostNoVouchersSelected);

        // RepostAccountingLedgerAppService: CreateAsync rejects empty voucher list, and CancelAsync loads via WithDetailsAsync
        var ralRepo = Substitute.For<IRepository<MyERP.Accounting.Entities.RepostAccountingLedger, Guid>>();
        var ral = new MyERP.Accounting.Entities.RepostAccountingLedger(Guid.NewGuid(), companyA);
        ral.SetVouchers(new[]
        {
            new MyERP.Accounting.Entities.RepostAccountingLedgerVoucher(Guid.NewGuid(), ral.Id, "SalesInvoice", invId, "SINV-A"),
        });
        ralRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<MyERP.Accounting.Entities.RepostAccountingLedger, object>>[]>())
            .Returns(new[] { ral }.AsQueryable());

        var ralSvc = new MyERP.Accounting.RepostAccountingLedgerAppService(ralRepo, siRepo, null!, null!, null!, null!);

        (await Should.ThrowAsync<BusinessException>(() => ralSvc.CreateAsync(new MyERP.Accounting.CreateRepostAccountingLedgerDto
        {
            CompanyId = companyA,
            Vouchers = new List<MyERP.Accounting.RepostAccountingLedgerVoucherInputDto>(),
        }))).Code.ShouldBe(MyERPDomainErrorCodes.RepostNoVouchersSelected);

        var cancelled = await ralSvc.CancelAsync(ral.Id);
        cancelled.Status.ShouldBe((int)MyERP.Accounting.Entities.RepostAccountingLedgerStatus.Cancelled);
        cancelled.Vouchers.Count.ShouldBe(1);
    }
}
