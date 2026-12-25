using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Assets;
using MyERP.Assets.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Core;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 288 upstream ERPNext fixes:
/// - PR #71724 (asset_value_adjustment.py): post due depreciation before asset value adjustment and deduct due rows from current value
/// - PR #71725 (deppreciation_schedule_controller.py): count booked days per schedule-date fiscal year for daily pro-rata reschedule
/// - PR #71726 (asset_value_adjustment.py): keep Asset.ValueAfterDepreciation synced to default finance book after value adjustment
/// - PR #71727 (asset_value_adjustment.py/.js): inherit missing Cost Center from Asset onto Value Adjustment and revaluation JE lines
/// - PR #71728 (asset_depreciation_schedule.py / asset_value_adjustment.py): reschedule only the adjusted finance book on value adjustment
/// - PR #71261 (process_deferred_accounting.py / deferred_revenue.py): validate full Fiscal Year coverage across period & isolate Income/Expense job failures
/// - PR #70281 (period_closing_voucher.py): build Period Closing Voucher closing row from rounded P&L account rows
/// - PR #71711 (sales_invoice/services/pos.py): include loyalty redemption amount in paid_amount and base_paid_amount on POS/Sales Invoices
/// </summary>
public class UpstreamBatch288ParityTests
{
    #region PR #71726 & PR #71728 — Default Book Value Sync & Single-Book Reschedule on Asset Value Adjustment

    [Fact]
    public void Asset_ApplyValueAdjustment_AdjustsAndReschedulesOnlyTargetFinanceBookAndKeepsHeaderSyncedToDefault_PR71726_PR71728()
    {
        var companyId = Guid.NewGuid();
        var defaultBookId = Guid.NewGuid();
        var taxBookId = Guid.NewGuid();

        var asset = new Asset(Guid.NewGuid(), companyId, "AST-FB-001", "Multi-Book Machine", new DateTime(2026, 1, 1), 12000m)
        {
            CalculateDepreciation = true,
            UsefulLifeMonths = 12,
            FrequencyMonths = 3,
            AvailableForUseDate = new DateTime(2026, 1, 1),
            ValueAfterDepreciation = 12000m,
        };
        asset.Submit();

        var defaultDetail = new AssetDepreciationDetail(
            Guid.NewGuid(), asset.Id, DepreciationMethod.StraightLine, 4, 3, 12000m)
        {
            FinanceBookId = defaultBookId,
            DepreciationStartDate = new DateTime(2026, 3, 31),
            ValueAfterDepreciation = 12000m,
        };
        var taxDetail = new AssetDepreciationDetail(
            Guid.NewGuid(), asset.Id, DepreciationMethod.StraightLine, 4, 3, 12000m)
        {
            FinanceBookId = taxBookId,
            DepreciationStartDate = new DateTime(2026, 3, 31),
            ValueAfterDepreciation = 12000m,
        };
        asset.DepreciationDetails.Add(defaultDetail);
        asset.DepreciationDetails.Add(taxDetail);

        // Seed initial schedules for both books
        var defaultRow1 = new DepreciationScheduleEntry(Guid.NewGuid(), asset.Id, new DateTime(2026, 3, 31), 3000m, 3000m) { FinanceBookId = defaultBookId };
        var defaultRow2 = new DepreciationScheduleEntry(Guid.NewGuid(), asset.Id, new DateTime(2026, 6, 30), 3000m, 6000m) { FinanceBookId = defaultBookId };
        var taxRow1 = new DepreciationScheduleEntry(Guid.NewGuid(), asset.Id, new DateTime(2026, 3, 31), 3000m, 3000m) { FinanceBookId = taxBookId };
        var taxRow2 = new DepreciationScheduleEntry(Guid.NewGuid(), asset.Id, new DateTime(2026, 6, 30), 3000m, 6000m) { FinanceBookId = taxBookId };
        asset.DepreciationSchedule.AddRange(new[] { defaultRow1, defaultRow2, taxRow1, taxRow2 });

        // Adjust ONLY the non-default Tax finance book from 12000 to 8000 (diff = -4000)
        asset.ApplyValueAdjustment(newValue: 8000m, financeBookId: taxBookId, differenceAmount: -4000m);

        // PR #71726: header ValueAfterDepreciation must stay synced to default book (12000), NOT mutated by tax book
        asset.ValueAfterDepreciation.ShouldBe(12000m);
        defaultDetail.ValueAfterDepreciation.ShouldBe(12000m);
        taxDetail.ValueAfterDepreciation.ShouldBe(8000m);
        taxDetail.ValueAdjustmentAmount.ShouldBe(-4000m);

        // PR #71728: default book schedule rows remain completely untouched; only tax book rows were rebuilt
        var remainingDefaultRows = asset.DepreciationSchedule.Where(r => r.FinanceBookId == defaultBookId).ToList();
        remainingDefaultRows.Count.ShouldBe(2);
        remainingDefaultRows.ShouldContain(r => r.Id == defaultRow1.Id && r.DepreciationAmount == 3000m);
        remainingDefaultRows.ShouldContain(r => r.Id == defaultRow2.Id && r.DepreciationAmount == 3000m);

        var rebuiltTaxRows = asset.DepreciationSchedule.Where(r => r.FinanceBookId == taxBookId).ToList();
        rebuiltTaxRows.Count.ShouldBe(4);
        rebuiltTaxRows.Sum(r => r.DepreciationAmount).ShouldBe(8000m);
        rebuiltTaxRows.ShouldAllBe(r => r.Id != taxRow1.Id && r.Id != taxRow2.Id);
    }

    #endregion

    #region PR #71724 & PR #71727 — Due Depreciation Before Value Adjustment & Cost Center Inheritance

    [Fact]
    public async Task AssetLifecycleManager_PostDueDepreciationBeforeAdjustment_PostsOnlyDueRowsAndUpdatesBookValue_PR71724()
    {
        var companyId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var fixedAssetAcctId = Guid.NewGuid();
        var depExpenseAcctId = Guid.NewGuid();
        var accumDepAcctId = Guid.NewGuid();
        var costCenterId = Guid.NewGuid();
        var fiscalYearId = Guid.NewGuid();

        var asset = new Asset(Guid.NewGuid(), companyId, "AST-DUE-001", "Server Rack", new DateTime(2026, 1, 1), 10000m)
        {
            AssetCategoryId = categoryId,
            CostCenterId = costCenterId,
            CalculateDepreciation = true,
            ValueAfterDepreciation = 10000m,
        };
        asset.Submit();

        var dueRow = new DepreciationScheduleEntry(Guid.NewGuid(), asset.Id, new DateTime(2026, 2, 28), 1000m, 1000m);
        var futureRow = new DepreciationScheduleEntry(Guid.NewGuid(), asset.Id, new DateTime(2026, 3, 31), 1000m, 2000m);
        asset.DepreciationSchedule.Add(dueRow);
        asset.DepreciationSchedule.Add(futureRow);

        var category = new AssetCategory(categoryId, "IT Equipment")
        {
            DepreciationAccountId = depExpenseAcctId,
            AccumulatedDepreciationAccountId = accumDepAcctId,
        };
        category.AddAccount(Guid.NewGuid(), companyId, fixedAssetAcctId, depExpenseAcctId, accumDepAcctId);

        var company = new Company(companyId, "Asset Test Co");
        var fy = new FiscalYear(fiscalYearId, companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        var assetRepo = Substitute.For<IRepository<Asset, Guid>>();
        var catRepo = Substitute.For<IRepository<AssetCategory, Guid>>();
        catRepo.WithDetailsAsync(Arg.Any<Expression<Func<AssetCategory, object>>[]>())
            .Returns(Task.FromResult(new[] { category }.AsQueryable()));
        var compRepo = Substitute.For<IRepository<Company, Guid>>();
        compRepo.FindAsync(companyId).Returns(company);
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fy }.AsQueryable()));
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var insertedJes = new List<JournalEntry>();
        jeRepo.InsertAsync(Arg.Any<JournalEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var je = ci.Arg<JournalEntry>();
                insertedJes.Add(je);
                return Task.FromResult(je);
            });
        var numGen = Substitute.For<IDocumentNumberGenerator>();
        numGen.GenerateAsync("JE", companyId).Returns("JE-2026-0001", "JE-2026-0002");

        var manager = new AssetLifecycleManager(assetRepo, catRepo, compRepo, fyRepo, jeRepo, numGen)
        {
            LazyServiceProvider = CreateLazyServiceProviderWithGuidGenerator()
        };

        // Post due depreciation up to 2026-03-01
        var posted = await manager.PostDueDepreciationBeforeAdjustmentAsync(asset, new DateTime(2026, 3, 1), financeBookId: null);

        posted.ShouldBe(1);
        dueRow.IsBooked.ShouldBeTrue();
        dueRow.JournalEntryId.ShouldNotBeNull();
        futureRow.IsBooked.ShouldBeFalse();
        asset.ValueAfterDepreciation.ShouldBe(9000m);
        insertedJes.Count.ShouldBe(1);
        insertedJes[0].Lines.Sum(l => l.IsDebit ? l.Amount : 0m).ShouldBe(1000m);
        insertedJes[0].Lines.Sum(l => !l.IsDebit ? l.Amount : 0m).ShouldBe(1000m);
        insertedJes[0].Lines.ShouldAllBe(l => l.CostCenterId == costCenterId);

        // PR #71727: Value adjustment JE inherits asset CostCenterId when adjustment CostCenterId is null
        var diffAcctId = Guid.NewGuid();
        var adj = new AssetValueAdjustment(
            Guid.NewGuid(), "AS-ADJ-001", companyId, asset.Id, new DateTime(2026, 3, 1),
            currentAssetValue: 9000m, newAssetValue: 7500m, differenceAccountId: diffAcctId,
            financeBookId: null, costCenterId: null);

        var adjJeId = await manager.PostValueAdjustmentJournalEntryAsync(adj, asset);
        adjJeId.ShouldNotBeNull();
        insertedJes.Count.ShouldBe(2);
        insertedJes[1].Lines.ShouldAllBe(l => l.CostCenterId == costCenterId);
    }

    #endregion

    #region PR #71725 — Daily Pro-Rata Booked Days Counting for Reschedule

    [Fact]
    public void AssetLifecycleManager_DailyProRataReschedule_CountsBookedDaysAgainstFiscalYearLength_PR71725()
    {
        AssetLifecycleManager.CountsBookedDays(dailyProRataBased: true, shiftBased: false).ShouldBeTrue();
        AssetLifecycleManager.CountsBookedDays(dailyProRataBased: true, shiftBased: true).ShouldBeFalse();
        AssetLifecycleManager.CountsBookedDays(dailyProRataBased: false, shiftBased: false).ShouldBeFalse();

        // Non-leap FY 2025 (365 days): Jan 1 .. Jan 31 = 31 days => 31 / 365 * 12 months
        static (DateTime Start, DateTime End) GetCalendarFy(DateTime dt) =>
            (new DateTime(dt.Year, 1, 1), new DateTime(dt.Year, 12, 31));

        var janMonths = AssetLifecycleManager.GetMonthsCoveredForReschedule(
            previousDate: new DateTime(2024, 12, 31),
            scheduleDate: new DateTime(2025, 1, 31),
            depreciationStartDate: new DateTime(2025, 1, 31),
            frequencyMonths: 1,
            dailyProRataBased: true,
            shiftBased: false,
            getFiscalYear: GetCalendarFy);
        janMonths.ShouldBe(31d / 365d * 12d, tolerance: 1e-9);

        // Leap FY 2024 (366 days): Feb 1 .. Feb 29 = 29 days => 29 / 366 * 12 months
        var leapFebMonths = AssetLifecycleManager.GetMonthsCoveredForReschedule(
            previousDate: new DateTime(2024, 1, 31),
            scheduleDate: new DateTime(2024, 2, 29),
            depreciationStartDate: new DateTime(2024, 1, 31),
            frequencyMonths: 1,
            dailyProRataBased: true,
            shiftBased: false,
            getFiscalYear: GetCalendarFy);
        leapFebMonths.ShouldBe(29d / 366d * 12d, tolerance: 1e-9);
    }

    #endregion

    #region PR #71261 — Deferred Accounting Fiscal Year Coverage & Job Fault Isolation

    [Fact]
    public void DeferredAccounting_ValidateFiscalYearCoverage_AcceptsContiguousYearsAndRejectsGap_PR71261()
    {
        var companyId = Guid.NewGuid();
        var fy2025 = new FiscalYear(Guid.NewGuid(), companyId, "FY 2025", new DateTime(2025, 1, 1), new DateTime(2025, 12, 31));
        var fy2026 = new FiscalYear(Guid.NewGuid(), companyId, "FY 2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));

        // Contiguous multi-year span succeeds
        Should.NotThrow(() => DeferredAccountingService.ValidateFiscalYearCoverage(
            new[] { fy2025, fy2026 },
            companyId,
            new DateTime(2025, 11, 1),
            new DateTime(2026, 2, 28)));

        // Missing FY 2027 in span throws FiscalYearClosed with missing date
        var ex = Should.Throw<BusinessException>(() => DeferredAccountingService.ValidateFiscalYearCoverage(
            new[] { fy2025, fy2026 },
            companyId,
            new DateTime(2026, 11, 1),
            new DateTime(2027, 1, 31)));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);
        (ex.Data["postingDate"]?.ToString() ?? string.Empty).ShouldBe("2027-01-01");
    }

    [Fact]
    public async Task DeferredRevenueJob_WhenRevenueFails_StillProcessesExpense_PR71261()
    {
        var companyId = Guid.NewGuid();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var salesRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var purchaseRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var settingsRepo = Substitute.For<IRepository<AccountsSettings, Guid>>();

        // Make Income fail on SalesInvoice query, while Expense succeeds cleanly with empty list
        salesRepo.GetQueryableAsync().Returns<Task<IQueryable<SalesInvoice>>>(_ =>
            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed).WithData("detail", "Disabled income account"));
        purchaseRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<PurchaseInvoice>().AsQueryable()));
        settingsRepo.GetQueryableAsync().Returns(Task.FromResult(new[]
        {
            new AccountsSettings(Guid.NewGuid()) { AutomaticallyProcessDeferredAccountingEntry = true }
        }.AsQueryable()));

        var deferredService = new DeferredAccountingService(jeRepo, salesRepo, purchaseRepo, fyRepo, companyRepo, settingsRepo);
        var logger = Substitute.For<ILogger<DeferredRevenueJob>>();
        var job = new DeferredRevenueJob(deferredService, settingsRepo, logger);

        // Should NOT abort before running Expense, and should not throw when Expense succeeded
        await Should.NotThrowAsync(() => job.ExecuteAsync(new DeferredRevenueJobArgs
        {
            CompanyId = companyId,
            AsOfDate = new DateTime(2026, 2, 1),
        }));

        await purchaseRepo.Received(1).GetQueryableAsync();
    }

    #endregion

    #region PR #70281 — Period Closing Voucher Rounded P&L Summation

    [Fact]
    public async Task PeriodClosingPostingService_CalculateClosingEntries_RoundsPlRowsBeforeSummingClosingTotal_PR70281()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var rev1Id = Guid.NewGuid();
        var rev2Id = Guid.NewGuid();
        var exp1Id = Guid.NewGuid();
        var closingAcctId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);

        var je = new JournalEntry(Guid.NewGuid(), companyId, fyId, postingDate);
        je.AddLine(exp1Id, 100m, isDebit: true);
        je.AddLine(rev1Id, 100m, isDebit: false);
        je.Post();

        // Three P&L rows whose unrounded values would round differently from their unrounded sum:
        // rev1 credit = 33.334 -> rounds to 33.33
        // rev2 credit = 33.334 -> rounds to 33.33
        // exp1 debit  = 10.004 -> rounds to 10.00
        // Unrounded net = 10.004 - 66.668 = -56.664 -> -56.66, vs sum of rounded = 10.00 - 33.33 - 33.33 = -56.66
        // Now test fractional half-cent case:
        // rev1 credit = 10.004 -> 10.00
        // rev2 credit = 10.004 -> 10.00
        // rev3 (exp1) credit = 10.004 -> 10.00
        // Unrounded sum = -30.012 -> rounds to -30.01; sum of rounded rows = -30.00!
        var lines = new List<JournalEntryLine>
        {
            new(Guid.NewGuid(), je.Id, rev1Id, 10.004m, isDebit: false),
            new(Guid.NewGuid(), je.Id, rev2Id, 10.004m, isDebit: false),
            new(Guid.NewGuid(), je.Id, exp1Id, 10.004m, isDebit: false),
        };

        var accounts = new List<Account>
        {
            new(rev1Id, companyId, "Sales A", "4001", AccountType.Revenue),
            new(rev2Id, companyId, "Sales B", "4002", AccountType.Revenue),
            new(exp1Id, companyId, "Rebate", "5001", AccountType.Expense),
        };

        var journalRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        journalRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntry, bool>>>()).Returns(new List<JournalEntry> { je });
        var lineRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();
        lineRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntryLine, bool>>>()).Returns(lines);
        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>()).Returns(accounts);

        var service = new PeriodClosingPostingService(
            journalRepo,
            lineRepo,
            accountRepo,
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            new AccountClosingBalanceService(
                Substitute.For<IRepository<AccountClosingBalance, Guid>>(),
                journalRepo,
                lineRepo))
        {
            LazyServiceProvider = CreateLazyServiceProviderWithGuidGenerator()
        };

        var result = await service.CalculateClosingEntriesAsync(companyId, postingDate);

        result.Balances.Count.ShouldBe(3);
        result.Balances.ShouldAllBe(b => b.NetBalance == -10.00m);
        // Must equal exact sum of rounded P&L rows (-30.00m), NOT rounded unrounded sum (-30.01m)
        result.TotalNetPL.ShouldBe(-30.00m);

        var pcv = new PeriodClosingVoucher(Guid.NewGuid(), companyId, fyId, postingDate, postingDate, closingAcctId);
        var closingJe = await service.CreateClosingJournalEntryAsync(pcv, result);
        var totalDr = closingJe.Lines.Where(l => l.IsDebit).Sum(l => l.Amount);
        var totalCr = closingJe.Lines.Where(l => !l.IsDebit).Sum(l => l.Amount);
        totalDr.ShouldBe(30.00m);
        totalCr.ShouldBe(30.00m);
    }

    #endregion

    #region PR #71711 — Include Loyalty Redemption Amount in POS/Sales Invoice Paid Amount

    [Fact]
    public void SalesInvoice_CalculatePosPaidAmountsWithLoyalty_IncludesLoyaltyInBothPaidAndBasePaid_PR71711()
    {
        // Foreign currency USD invoice (conversion rate 4.50 MYR/USD):
        // Cash payment = 20 USD (90 MYR), Loyalty redemption = 45 MYR (10 USD)
        var (paid, basePaid) = SalesInvoice.CalculatePosPaidAmountsWithLoyalty(
            paymentAmounts: new[] { 20m },
            redeemLoyaltyPoints: true,
            baseLoyaltyAmount: 45m,
            conversionRate: 4.50m);

        paid.ShouldBe(30.00m);
        basePaid.ShouldBe(135.00m);

        // When redeemLoyaltyPoints is false, loyalty amount is ignored
        var (paidNoRedeem, basePaidNoRedeem) = SalesInvoice.CalculatePosPaidAmountsWithLoyalty(
            paymentAmounts: new[] { 20m },
            redeemLoyaltyPoints: false,
            baseLoyaltyAmount: 45m,
            conversionRate: 4.50m);

        paidNoRedeem.ShouldBe(20.00m);
        basePaidNoRedeem.ShouldBe(90.00m);
    }

    #endregion

    private static IAbpLazyServiceProvider CreateLazyServiceProviderWithGuidGenerator()
    {
        var sp = Substitute.For<IAbpLazyServiceProvider>();
        sp.LazyGetService<IGuidGenerator>(Arg.Any<Func<IServiceProvider, object>>())
            .Returns(SimpleGuidGenerator.Instance);
        sp.LazyGetService<IGuidGenerator>()
            .Returns(SimpleGuidGenerator.Instance);
        sp.LazyGetRequiredService<IGuidGenerator>()
            .Returns(SimpleGuidGenerator.Instance);
        return sp;
    }
}
