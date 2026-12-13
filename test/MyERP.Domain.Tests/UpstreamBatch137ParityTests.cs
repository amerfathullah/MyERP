using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using MyERP.Settings;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Settings;
using Xunit;

namespace MyERP;

public class UpstreamBatch137ParityTests
{
    [Fact]
    public async Task StockValuationService_BlocksPrecisionShortfallWithout0001Tolerance()
    {
        // Per ERPNext PR #71555: round balance to stock precision and block any negative result (< 0),
        // without the legacy 0.0001 tolerance band that silently allowed a one-unit shortfall.
        StockValuationService.IsNegativeWithPrecision(-0.0001m, precision: 4).ShouldBeTrue();
        StockValuationService.IsNegativeWithPrecision(-1m, precision: 0).ShouldBeTrue();
        StockValuationService.IsNegativeWithPrecision(-0.00004m, precision: 4).ShouldBeFalse();
        StockValuationService.IsNegativeWithPrecision(0m, precision: 4).ShouldBeFalse();

        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var item = new Item(itemId, companyId, "ITEM-PREC", "Precision Item", ItemType.Goods)
        {
            AllowNegativeStock = false,
            ValuationMethod = ValuationMethod.WeightedAverage,
        };

        var existingSle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, warehouseId,
            new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            quantityChange: 1.0000m,
            valuationRate: 10m,
            balanceQuantity: 1.0000m,
            balanceValue: 10m);

        var ledgerRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        ledgerRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { existingSle }.AsQueryable()));
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetAsync(itemId).Returns(Task.FromResult(item));
        var settingProvider = Substitute.For<ISettingProvider>();
        settingProvider.GetOrNullAsync(MyERPSettings.Stock.AllowNegativeStock).Returns(Task.FromResult<string?>("false"));

        var svc = new StockValuationService(ledgerRepo, itemRepo, settingProvider);

        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.CreateLedgerEntryAsync(
                companyId, itemId, warehouseId,
                new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc),
                quantityChange: -1.0001m,
                incomingRate: 0m));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.InsufficientStock);
    }

    [Fact]
    public void ExpectedValuationReplayEngine_GroupsValueDeltaBeforeAddingCarriedValue()
    {
        // Per ERPNext PR #71549: accumulate FIFO layers sequentially and group (stock.Value - valueBefore)
        // before adding stock.CarriedValue so large carried balances do not lose small delta precision.
        var t1 = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc);

        var entries = new[]
        {
            new ExpectedValuationReplayEngine.LedgerEntryInput(
                Guid.NewGuid(), t1.Date, t1, t1, "PurchaseReceipt", Guid.NewGuid(), Guid.NewGuid(),
                QuantityChange: 3m, IncomingRate: 10.005m, OutgoingRate: 0m,
                BalanceQuantity: 3m, ValuationRate: 10.005m, BalanceValue: 30.02m, StockValueDifference: 30.02m,
                BatchId: null, SerialNoId: null, SerialNoNumber: null, SerialAndBatchBundleId: null,
                IsAdjustmentEntry: false),
            new ExpectedValuationReplayEngine.LedgerEntryInput(
                Guid.NewGuid(), t2.Date, t2, t2, "DeliveryNote", Guid.NewGuid(), Guid.NewGuid(),
                QuantityChange: -2m, IncomingRate: 0m, OutgoingRate: 10.005m,
                BalanceQuantity: 1m, ValuationRate: 10.005m, BalanceValue: 10.01m, StockValueDifference: -20.01m,
                BatchId: null, SerialNoId: null, SerialNoNumber: null, SerialAndBatchBundleId: null,
                IsAdjustmentEntry: false),
            new ExpectedValuationReplayEngine.LedgerEntryInput(
                Guid.NewGuid(), t3.Date, t3, t3, "DeliveryNote", Guid.NewGuid(), Guid.NewGuid(),
                QuantityChange: -1m, IncomingRate: 0m, OutgoingRate: 10.005m,
                BalanceQuantity: 0m, ValuationRate: 0m, BalanceValue: 0m, StockValueDifference: -10.01m,
                BatchId: null, SerialNoId: null, SerialNoNumber: null, SerialAndBatchBundleId: null,
                IsAdjustmentEntry: false),
        };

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

        var results = ExpectedValuationReplayEngine.ReplayLedger(entries, context);

        results.Count.ShouldBe(3);
        results[0].Expected.StockValue.ShouldBe(30.02m);
        results[1].Expected.StockValue.ShouldBe(10.01m);
        results[2].Expected.QtyAfterTransaction.ShouldBe(0m);
        results[2].Expected.StockValue.ShouldBe(0m);
        results[2].Expected.Basis.ShouldBe(ExpectedValuationReplayEngine.BasisFifo);
    }

    [Fact]
    public async Task ChartOfAccountsImport_CreatesRoundOffAccountUnderExpenseRootWhenMissing()
    {
        // Per ERPNext PR #71467: when an imported chart has an Expense root but no Round Off account,
        // automatically create a Round Off leaf account under the Expense root and assign company default.
        var companyId = Guid.NewGuid();
        var company = new Company(companyId, "No RoundOff Co");
        var inserted = new List<Account>();

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.InsertAsync(Arg.Do<Account>(a => inserted.Add(a)))
            .Returns(ci => Task.FromResult(ci.Arg<Account>()));
        var journalRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        journalRepo.AnyAsync(Arg.Any<Expression<Func<JournalEntry, bool>>>()).Returns(Task.FromResult(false));
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId).Returns(Task.FromResult<Company?>(company));

        var importService = new ChartOfAccountsImportService(accountRepo, journalRepo, companyRepo);
        var rows = new List<CoaTemplateRow>
        {
            new("5000", "Expenses", AccountType.Expense, isGroup: true),
            new("5800", "Misc Expense", AccountType.Expense, parentCode: "5000"),
        };

        var count = await importService.ImportAsync(companyId, rows);

        count.ShouldBe(3);
        var roundOff = inserted.SingleOrDefault(a => a.AccountName == "Round Off");
        roundOff.ShouldNotBeNull();
        roundOff!.IsGroup.ShouldBeFalse();
        roundOff.AccountType.ShouldBe(AccountType.Expense);
        roundOff.ParentAccountId.ShouldBe(inserted.Single(a => a.AccountCode == "5000").Id);
        roundOff.AccountCode.ShouldBe("5800-1"); // collision-free when 5800 is already taken
        company.RoundOffAccountId.ShouldBe(roundOff.Id);
    }

    [Fact]
    public async Task PricingRule_RateRule_PreservesManualDiscountButClearsLastPurchaseDiscount()
    {
        // Per ERPNext PR #71334: Rate pricing rules clear discount_percentage, keep user-entered
        // manual discount_amount, and only drop discount_amount carried from last purchase details.
        var ruleRepo = Substitute.For<IRepository<PricingRule, Guid>>();
        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        var ceilingService = new DiscountCeilingValidationService(itemRepo);
        var itemId = Guid.NewGuid();

        var rateRule = new PricingRule(Guid.NewGuid(), "Promo Rate 40", PricingRuleApplyOn.ItemCode, PricingRuleType.Rate)
        {
            ApplyOnId = itemId,
            ApplicableFor = "Selling",
            Rate = 40m,
            Priority = 1,
        };
        ruleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { rateRule }.AsQueryable()));
        var service = new PricingRuleApplicationService(ruleRepo, ceilingService);

        var manualDiscountItem = new PricingRuleContext
        {
            ItemId = itemId,
            Qty = 1m,
            Rate = 50m,
            DiscountPercentage = 25m,
            DiscountAmount = 10m,
            HasLastPurchaseDiscount = false,
            Doctype = "Sales Order",
        };
        var lastPurchaseDiscountItem = new PricingRuleContext
        {
            ItemId = itemId,
            Qty = 1m,
            Rate = 50m,
            DiscountPercentage = 25m,
            DiscountAmount = 10m,
            HasLastPurchaseDiscount = true,
            Doctype = "Sales Order",
        };

        var applied = await service.ApplyToItemsAsync(
            new List<PricingRuleContext> { manualDiscountItem, lastPurchaseDiscountItem },
            DateTime.Today);

        applied.Count.ShouldBe(2);

        manualDiscountItem.DiscountPercentage.ShouldBe(0m);
        manualDiscountItem.DiscountAmount.ShouldBe(10m);
        manualDiscountItem.DiscountedRate.ShouldBe(30m);

        lastPurchaseDiscountItem.DiscountPercentage.ShouldBe(0m);
        lastPurchaseDiscountItem.DiscountAmount.ShouldBe(0m);
        lastPurchaseDiscountItem.DiscountedRate.ShouldBe(40m);
    }
}
