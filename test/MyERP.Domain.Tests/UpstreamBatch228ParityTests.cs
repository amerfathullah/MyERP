using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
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
using Volo.Abp.Settings;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Batch 228 parity tests covering:
/// - ERPNext PR #72042 &amp; #71701: Subscription cancellation invoice posting date and service end date match cutoff
/// - ERPNext PR #71703: Dunning live auto-resolution honors unallocated invoice payments oldest-due-first
/// - DunningAppService.CancelAsync: blocks cancellation when a Posted PaymentEntry is linked
/// - ERPNext PR #71634 + FY parity: AssetCapitalization shared queue serial FIFO rule and open/date-only FY check
/// - ERPNext PR #71710 &amp; #71709: Invoice advance allocation leaves room for write-off; partial POS return refunds return total
/// </summary>
public class UpstreamBatch228ParityTests
{
    [Fact]
    public void SubscriptionBillingEngine_CancelPostingDateAndServiceDates_MatchCutoff_PR72042_PR71701()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var periodStart = new DateTime(2026, 1, 1);
        var periodEnd = new DateTime(2026, 1, 31);
        var cancelDate = new DateTime(2026, 1, 12);

        var sub = new Subscription(Guid.NewGuid(), companyId, customerId, "Customer", periodStart, "Monthly")
        {
            SubscriptionNumber = "SUB-228",
            IsPrepaid = false,
            CurrentInvoiceStart = periodStart,
            CurrentInvoiceEnd = periodEnd,
        };
        sub.AddPlan(itemId, 1m, 310m, "SaaS Plan");

        var engine = new SubscriptionBillingEngine(Substitute.For<IRepository<Subscription, Guid>>());

        // PR #72042: cancellation invoice posts on cancellation cutoff (toDate), regular posts on period start
        engine.ResolveInvoicePostingDate(sub, toDate: cancelDate).ShouldBe(cancelDate);
        engine.ResolveInvoicePostingDate(sub).ShouldBe(periodStart);

        // PR #71701: regular items span full period; cancellation items cap ServiceEndDate at cutoff
        var regularItems = engine.BuildInvoiceItems(sub, periodStart);
        regularItems.ShouldHaveSingleItem();
        regularItems[0].ServiceStartDate.ShouldBe(periodStart);
        regularItems[0].ServiceEndDate.ShouldBe(periodEnd);

        var factor = engine.CalculateProrationFactor(sub, periodStart, periodEnd, cancellationDate: cancelDate);
        var cancelItems = engine.BuildInvoiceItems(sub, cancelDate, factor, toDate: cancelDate);
        cancelItems.ShouldHaveSingleItem();
        cancelItems[0].ServiceStartDate.ShouldBe(periodStart);
        cancelItems[0].ServiceEndDate.ShouldBe(cancelDate);
        cancelItems[0].Rate.ShouldBe(120m);

        // Cancellation date before period start clamps proration to 0 instead of negative
        engine.CalculateProrationFactor(sub, periodStart, periodEnd, cancellationDate: periodStart.AddDays(-5))
            .ShouldBe(0m);
    }

    [Fact]
    public void DunningManager_ShouldAutoResolveFromLiveInvoices_HonorsUnallocatedPaymentOldestFirst_PR71703()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var invId = Guid.NewGuid();
        var sched1Id = Guid.NewGuid();
        var sched2Id = Guid.NewGuid();

        // 100 MYR invoice with 50/50 installments; 50 MYR paid without payment term -> settles sched1 first
        var invoice = new SalesInvoice(invId, companyId, customerId, "SI-DUN-228", new DateTime(2026, 1, 1))
        {
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
            AmountPaid = 50m,
        };
        invoice.AddItem(itemId, "Item", 1m, 100m, 0m);
        invoice.Submit();
        invoice.Post();

        var sched1 = new PaymentScheduleEntry(sched1Id, "SalesInvoice", invId, new DateTime(2026, 1, 15), 50m, 50m);
        var sched2 = new PaymentScheduleEntry(sched2Id, "SalesInvoice", invId, new DateTime(2026, 2, 15), 50m, 50m);

        var invoices = new Dictionary<Guid, SalesInvoice> { [invId] = invoice };
        var schedules = new Dictionary<Guid, IReadOnlyList<PaymentScheduleEntry>>
        {
            [invId] = new List<PaymentScheduleEntry> { sched1, sched2 },
        };

        // Dunning for installment 1 (oldest): unallocated 50 MYR settled it -> should auto-resolve
        var dunning1 = new Dunning(Guid.NewGuid(), companyId, customerId, new DateTime(2026, 1, 20), 1);
        dunning1.AddOverduePayment(invId, 50m, sched1.DueDate, 5, sched1Id);
        dunning1.Submit();

        DunningManager.ShouldAutoResolveFromLiveInvoices(dunning1, invoices, schedules, "MYR")
            .ShouldBeTrue();

        // Dunning for installment 2 (still unpaid 50 MYR) -> must stay unresolved
        var dunning2 = new Dunning(Guid.NewGuid(), companyId, customerId, new DateTime(2026, 2, 20), 2);
        dunning2.AddOverduePayment(invId, 50m, sched2.DueDate, 5, sched2Id);
        dunning2.Submit();

        DunningManager.ShouldAutoResolveFromLiveInvoices(dunning2, invoices, schedules, "MYR")
            .ShouldBeFalse();
    }

    [Fact]
    public async Task DunningAppService_CancelAsync_RejectsPostedLinkedPaymentEntry()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var dunningId = Guid.NewGuid();
        var peId = Guid.NewGuid();

        var dunning = new Dunning(dunningId, companyId, customerId, DateTime.UtcNow.Date, 1);
        dunning.AddOverduePayment(Guid.NewGuid(), 100m, DateTime.UtcNow.Date.AddDays(-10), 10);
        dunning.Submit();

        var pe = new PaymentEntry(
            peId, companyId, PaymentType.Receive, DateTime.UtcNow.Date,
            100m, Guid.NewGuid(), Guid.NewGuid())
        {
            PaymentNumber = "PE-DUN-01",
            PartyType = "Customer",
            PartyId = customerId,
            ReceivedAmount = 100m,
        };
        pe.Submit();
        pe.Post();

        var peTax = new PaymentEntryTax(Guid.NewGuid(), peId, Guid.NewGuid())
        {
            DunningId = dunningId,
            TaxAmount = 10m,
            Description = "Dunning Fee",
        };

        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        dunningRepo.GetAsync(dunningId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(dunning);

        var peRepo = Substitute.For<IRepository<PaymentEntry, Guid>>();
        peRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { pe }.AsQueryable()));

        var peTaxRepo = Substitute.For<IRepository<PaymentEntryTax, Guid>>();
        peTaxRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { peTax }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<PaymentEntry, Guid>>().Returns(peRepo);
        lazy.LazyGetRequiredService<IRepository<PaymentEntryTax, Guid>>().Returns(peTaxRepo);

        var svc = new DunningAppService(
            dunningRepo,
            new DunningManager(dunningRepo))
        {
            LazyServiceProvider = lazy,
        };

        var ex = await Should.ThrowAsync<BusinessException>(() => svc.CancelAsync(dunningId));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("PE-DUN-01");
    }

    [Fact]
    public async Task AssetCapitalization_SharedQueueRule_And_OpenDateOnlyFiscalYear_PR71634()
    {
        // PR #71634: non-tracked rows and serial-only rows without serial-no-wise valuation use shared queue
        AssetCapitalization.IsValuedFromSharedQueue(false, false, false).ShouldBeTrue();
        AssetCapitalization.IsValuedFromSharedQueue(true, false, false, serialNo: "SN-001").ShouldBeTrue();
        AssetCapitalization.IsValuedFromSharedQueue(true, false, true, serialNo: "SN-001").ShouldBeFalse();
        AssetCapitalization.IsValuedFromSharedQueue(true, true, false, serialNo: "SN-001", batchNo: "B-001").ShouldBeFalse();
        AssetCapitalization.IsValuedFromSharedQueue(false, true, false, batchNo: "B-001").ShouldBeFalse();

        // AssetCapitalizationPostingService rejects closed fiscal year on PostingDate
        var companyId = Guid.NewGuid();
        var catId = Guid.NewGuid();
        var fixedAssetAcctId = Guid.NewGuid();
        var deprAcctId = Guid.NewGuid();
        var accumDeprAcctId = Guid.NewGuid();

        var company = new Company(companyId, "Asset Co");
        var category = new AssetCategory(catId, "Machinery");
        category.AddAccount(Guid.NewGuid(), companyId, fixedAssetAcctId, accumDeprAcctId, deprAcctId);

        var targetAsset = new Asset(Guid.NewGuid(), companyId, "AST-228", "New Machine", DateTime.UtcNow.Date, 1000m)
        {
            AssetCategoryId = catId,
        };

        var postingDate = new DateTime(2026, 12, 31, 15, 0, 0);
        var cap = new AssetCapitalization(
            Guid.NewGuid(), companyId, "ACAP-228", postingDate, targetAsset.Id);

        var closedFy = new FiscalYear(Guid.NewGuid(), companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))
        {
            IsClosed = true,
        };

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var catRepo = Substitute.For<IRepository<AssetCategory, Guid>>();
        catRepo.WithDetailsAsync(Arg.Any<System.Linq.Expressions.Expression<Func<AssetCategory, object>>[]>())
            .Returns(Task.FromResult(new[] { category }.AsQueryable()));

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { closedFy }.AsQueryable()));

        var postingService = new AssetCapitalizationPostingService(
            Substitute.For<IRepository<Asset, Guid>>(),
            catRepo,
            companyRepo,
            fyRepo,
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            new StockValuationService(
                Substitute.For<IRepository<StockLedgerEntry, Guid>>(),
                Substitute.For<IRepository<Item, Guid>>(),
                Substitute.For<ISettingProvider>()),
            new WarehouseAccountService(
                Substitute.For<IRepository<WarehouseAccount, Guid>>(),
                Substitute.For<IRepository<Warehouse, Guid>>(),
                companyRepo,
                Substitute.For<IRepository<Account, Guid>>()),
            Substitute.For<IDocumentNumberGenerator>());

        var ex = await Should.ThrowAsync<BusinessException>(() => postingService.PostAsync(cap, targetAsset));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);
    }

    [Fact]
    public void Invoice_AdvanceWriteOffRoom_PR71710_And_PosPartialReturnRefund_PR71709()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        // PR #71710: PurchaseInvoice & SalesInvoice subtract write-off from max allocatable advance
        var pi = new PurchaseInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "PI-ADV-228", DateTime.UtcNow.Date)
        {
            CurrencyCode = "USD",
            ExchangeRate = 4.5m,
            DisableRoundedTotal = true,
        };
        pi.AddItem(itemId, "Goods", 1m, 100m, 0m); // GrandTotal = 100 USD, BaseGrandTotal = 450 MYR
        pi.SetWriteOff(10m); // 10 USD write-off -> 45 MYR base write-off
        pi.GetMaxAllocatableAdvanceAmount(partyCurrencyMatchesCompanyCurrency: false).ShouldBe(90m);
        pi.GetMaxAllocatableAdvanceAmount(partyCurrencyMatchesCompanyCurrency: true).ShouldBe(405m);

        var si = new SalesInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "SI-ADV-228", DateTime.UtcNow.Date)
        {
            CurrencyCode = "MYR",
            ExchangeRate = 1m,
            DisableRoundedTotal = true,
        };
        si.AddItem(itemId, "Goods", 1m, 200m, 0m);
        si.SetWriteOff(25m);
        si.GetMaxAllocatableAdvanceAmount(partyCurrencyMatchesCompanyCurrency: true).ShouldBe(175m);

        // PR #71709: partial POS return against single-MOP invoice adjusts that single row to return total
        var singleMopRefund = SalesInvoice.ResolvePosReturnPaymentRefund(
            effectiveReturnTotal: -40m,
            totalAdvanceInInvoiceCurrency: 0m,
            writeOffAmount: 0m,
            payments: new List<(string, decimal)> { ("Card", -100m) },
            hasReturnAgainst: true,
            defaultModeOfPayment: "Cash");

        singleMopRefund.ShouldHaveSingleItem();
        singleMopRefund[0].ModeOfPayment.ShouldBe("Card");
        singleMopRefund[0].Amount.ShouldBe(-40m);

        // Multi-MOP partial POS return resets default MOP row to return total (not positive gap)
        var multiMopRefund = SalesInvoice.ResolvePosReturnPaymentRefund(
            effectiveReturnTotal: -40m,
            totalAdvanceInInvoiceCurrency: 0m,
            writeOffAmount: 0m,
            payments: new List<(string, decimal)> { ("Cash", -60m), ("Card", -40m) },
            hasReturnAgainst: true,
            defaultModeOfPayment: "Cash");

        multiMopRefund[0].ModeOfPayment.ShouldBe("Cash");
        multiMopRefund[0].Amount.ShouldBe(-40m);
    }
}
