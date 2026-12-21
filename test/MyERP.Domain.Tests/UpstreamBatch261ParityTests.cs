using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Tax.DomainServices;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 261:
/// - PR #71359: Paginate, deterministically order (name asc), and stably deduplicate get_filtered_dimensions results.
/// - PR #71362: Keep POS consolidated invoice taxes from merge log (skip POS profile taxes_and_charges / set_taxes).
/// - PR #71365: Rebuild NestedSet Lft/Rgt only for the new company's accounts, leaving other companies untouched.
/// - PR #71414: Inherit merge log ignore_permissions on consolidated SI create and verified cancel only.
/// - PR #71415: Skip accounting dimension filter checks for Period Closing Voucher GL entries.
/// - PR #71417: Read Balance Sheet account balances outside configured fiscal years without FiscalYearError.
/// - PR #71422: Clear IsLocal flag on bulk-inserted Item Wise Tax Detail rows and reset update flag.
/// - PR #71448: Scope Journal Entry outstanding and total PLE lookups by party_account.
/// </summary>
public class UpstreamBatch261ParityTests
{
    // ── PR #71359: get_filtered_dimensions pagination & deterministic ordering ──

    [Fact]
    public void PaginateAndOrderFilteredDimensions_ShouldOrderAscPaginateAndKeepStableDedup()
    {
        var input = new[] { "CC-Delta", "CC-Alpha", "CC-Charlie", "CC-Bravo", "CC-Alpha" };

        var page1 = AccountingDimensionService.PaginateAndOrderFilteredDimensions(input, s => s, start: 0, pageLen: 2);
        // Sorted: CC-Alpha, CC-Alpha, CC-Bravo, CC-Charlie, CC-Delta -> slice(0,2) = [CC-Alpha, CC-Alpha] -> dedup = [CC-Alpha]
        page1.ShouldBe(new[] { "CC-Alpha" });

        var distinctInput = new[] { "CC-Delta", "CC-Alpha", "CC-Charlie", "CC-Bravo" };
        var slice1 = AccountingDimensionService.PaginateAndOrderFilteredDimensions(distinctInput, s => s, start: 0, pageLen: 2);
        var slice2 = AccountingDimensionService.PaginateAndOrderFilteredDimensions(distinctInput, s => s, start: 2, pageLen: 2);

        slice1.ShouldBe(new[] { "CC-Alpha", "CC-Bravo" });
        slice2.ShouldBe(new[] { "CC-Charlie", "CC-Delta" });

        // Negative start clamps to 0; zero pageLen returns empty
        AccountingDimensionService.PaginateAndOrderFilteredDimensions(distinctInput, s => s, start: -5, pageLen: 1)
            .ShouldBe(new[] { "CC-Alpha" });
        AccountingDimensionService.PaginateAndOrderFilteredDimensions(distinctInput, s => s, start: 0, pageLen: 0)
            .ShouldBeEmpty();
    }

    // ── PR #71362: Keep POS consolidated invoice taxes from merge log ──

    [Fact]
    public void PosConsolidation_ShouldNotOverwriteTaxesFromPosProfile_WhenConsolidated()
    {
        PosConsolidationService.ShouldCopyPosProfileField("taxes_and_charges", isConsolidated: true, forValidate: false, hasExistingValue: false)
            .ShouldBeFalse();
        PosConsolidationService.ShouldCopyPosProfileField("TaxTemplateId", isConsolidated: true, forValidate: true, hasExistingValue: false)
            .ShouldBeFalse();
        // Other POS profile fields still copy normally on consolidated invoices
        PosConsolidationService.ShouldCopyPosProfileField("cost_center", isConsolidated: true, forValidate: true, hasExistingValue: false)
            .ShouldBeTrue();
        PosConsolidationService.ShouldCopyPosProfileField("cost_center", isConsolidated: true, forValidate: true, hasExistingValue: true)
            .ShouldBeFalse();
        // Non-consolidated POS invoices still copy taxes_and_charges
        PosConsolidationService.ShouldCopyPosProfileField("taxes_and_charges", isConsolidated: false, forValidate: false, hasExistingValue: false)
            .ShouldBeTrue();

        // TaxService.set_taxes() skipped for consolidated invoices even when taxes list is empty
        PosConsolidationService.ShouldPopulateTaxesFromPosProfile(isConsolidated: true, taxesAndCharges: "MY SST 6%", existingTaxRowCount: 0)
            .ShouldBeFalse();
        PosConsolidationService.ShouldPopulateTaxesFromPosProfile(isConsolidated: false, taxesAndCharges: "MY SST 6%", existingTaxRowCount: 0)
            .ShouldBeTrue();
        PosConsolidationService.ShouldPopulateTaxesFromPosProfile(isConsolidated: false, taxesAndCharges: "MY SST 6%", existingTaxRowCount: 1)
            .ShouldBeFalse();
    }

    // ── PR #71365: Company-scoped Chart of Accounts NestedSet rebuild ──

    [Fact]
    public void RebuildCompanyAccountsTree_ShouldOnlyRebuildTargetCompanyAfterExistingMaxRgt()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();

        var aRoot = Guid.NewGuid();
        var aChild = Guid.NewGuid();
        var bRoot1 = Guid.NewGuid();
        var bRoot2 = Guid.NewGuid();
        var bChild1 = Guid.NewGuid();

        var accounts = new List<AccountNestedSetNode>
        {
            // Existing Company A accounts already have NestedSet bounds [1..4]
            new(aRoot, companyA, "Assets - A", null, Lft: 1, Rgt: 4),
            new(aChild, companyA, "Bank - A", aRoot, Lft: 2, Rgt: 3),
            // Newly inserted Company B accounts start with unset (0, 0)
            new(bRoot2, companyB, "Expenses - B", null, Lft: 0, Rgt: 0),
            new(bRoot1, companyB, "Assets - B", null, Lft: 0, Rgt: 0),
            new(bChild1, companyB, "Cash - B", bRoot1, Lft: 0, Rgt: 0),
        };

        var rebuilt = ChartOfAccountsImportService.RebuildCompanyAccountsTree(companyB, accounts)
            .ToDictionary(n => n.Id);

        // Company A untouched
        rebuilt[aRoot].Lft.ShouldBe(1);
        rebuilt[aRoot].Rgt.ShouldBe(4);
        rebuilt[aChild].Lft.ShouldBe(2);
        rebuilt[aChild].Rgt.ShouldBe(3);

        // Company B starts at lastOtherRgt + 1 = 5, roots sorted ascending: Assets - B, Expenses - B
        rebuilt[bRoot1].Lft.ShouldBe(5);
        rebuilt[bChild1].Lft.ShouldBe(6);
        rebuilt[bChild1].Rgt.ShouldBe(7);
        rebuilt[bRoot1].Rgt.ShouldBe(8);
        rebuilt[bRoot2].Lft.ShouldBe(9);
        rebuilt[bRoot2].Rgt.ShouldBe(10);
    }

    // ── PR #71414: POS merge log permission inheritance on create & verified cancel ──

    [Fact]
    public void PosConsolidation_ShouldInheritIgnorePermissionsOnCreateAndVerifiedCancelOnly()
    {
        var pos1 = Guid.NewGuid();
        var pos2 = Guid.NewGuid();
        var unrelatedPos = Guid.NewGuid();
        var mergeLogPosIds = new HashSet<Guid> { pos1, pos2 };

        // On create: inherits merge log flag directly
        PosConsolidationService.ShouldInheritMergeLogIgnorePermissions(mergeLogIgnorePermissions: true, isCancel: false)
            .ShouldBeTrue();
        PosConsolidationService.ShouldInheritMergeLogIgnorePermissions(mergeLogIgnorePermissions: false, isCancel: false)
            .ShouldBeFalse();

        // On cancel: only inherits when invoice is consolidated AND linked to this merge log's POS invoices
        PosConsolidationService.ShouldInheritMergeLogIgnorePermissions(
            mergeLogIgnorePermissions: true,
            isCancel: true,
            isConsolidated: true,
            linkedSourcePosInvoiceIds: new[] { pos2 },
            mergeLogPosInvoiceIds: mergeLogPosIds).ShouldBeTrue();

        // Non-consolidated SI cannot inherit ignore_permissions on cancel
        PosConsolidationService.ShouldInheritMergeLogIgnorePermissions(
            mergeLogIgnorePermissions: true,
            isCancel: true,
            isConsolidated: false,
            linkedSourcePosInvoiceIds: new[] { pos1 },
            mergeLogPosInvoiceIds: mergeLogPosIds).ShouldBeFalse();

        // Consolidated SI from a different merge log cannot inherit ignore_permissions on cancel
        PosConsolidationService.ShouldInheritMergeLogIgnorePermissions(
            mergeLogIgnorePermissions: true,
            isCancel: true,
            isConsolidated: true,
            linkedSourcePosInvoiceIds: new[] { unrelatedPos },
            mergeLogPosInvoiceIds: mergeLogPosIds).ShouldBeFalse();
    }

    // ── PR #71415: Skip dimension filters for Period Closing Voucher ──

    [Fact]
    public async Task ValidateDimensionFiltersAsync_ShouldSkipFiltersForPeriodClosingVoucher()
    {
        var companyId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var dimId = Guid.NewGuid();
        var restrictedValId = Guid.NewGuid();
        var allowedValId = Guid.NewGuid();

        var filter = new AccountingDimensionFilter(Guid.NewGuid(), dimId, accountId, companyId, isAllowList: true)
        {
            DimensionValueIds = allowedValId.ToString()
        };

        var filterRepo = Substitute.For<IRepository<AccountingDimensionFilter, Guid>>();
        filterRepo.GetListAsync(Arg.Any<System.Linq.Expressions.Expression<Func<AccountingDimensionFilter, bool>>>(), Arg.Any<bool>(), Arg.Any<System.Threading.CancellationToken>())
            .Returns(Task.FromResult(new List<AccountingDimensionFilter> { filter }));

        var service = new AccountingDimensionService(
            Substitute.For<IRepository<AccountingDimension, Guid>>(),
            filterRepo,
            Substitute.For<IRepository<GlDimensionValue, Guid>>(),
            Substitute.For<IRepository<Account, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());

        var je = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), new DateTime(2026, 12, 31));
        je.AddLine(accountId, 100m, isDebit: true);
        var line = je.Lines[0];
        var dimValues = new List<GlDimensionValue>
        {
            new(Guid.NewGuid(), line.Id, dimId, "branch", restrictedValId)
        };

        // Standard voucher throws DimensionValueRestricted
        await Should.ThrowAsync<BusinessException>(() =>
            service.ValidateDimensionFiltersAsync(companyId, je.Lines, dimValues, voucherType: "Journal Entry"));

        // Period Closing Voucher skips dimension filters completely (both display and normalized names)
        await Should.NotThrowAsync(() =>
            service.ValidateDimensionFiltersAsync(companyId, je.Lines, dimValues, voucherType: "Period Closing Voucher"));
        await Should.NotThrowAsync(() =>
            service.ValidateDimensionFiltersAsync(companyId, je.Lines, dimValues, voucherType: "PeriodClosingVoucher"));
    }

    // ── PR #71417: Read Balance Sheet balances outside fiscal years ──

    [Fact]
    public void ResolveFiscalYearDecisionForBalanceOn_ShouldAllowBalanceSheetOutsideFiscalYears()
    {
        var today = new DateTime(2026, 12, 21);
        var pastOutsideFy = new DateTime(2020, 6, 15);
        var futureOutsideFy = new DateTime(2028, 3, 1);

        // Balance Sheet accounts proceed even with no FY for date or today
        AccountBalanceService.ResolveFiscalYearDecisionForBalanceOn(
            AccountType.Asset, pastOutsideFy, today, hasFiscalYearForDate: false, hasFiscalYearForToday: false)
            .ShouldBe(BalanceOnFiscalYearDecision.Proceed);
        AccountBalanceService.ResolveFiscalYearDecisionForBalanceOn(
            AccountType.Liability, futureOutsideFy, today, hasFiscalYearForDate: false, hasFiscalYearForToday: false)
            .ShouldBe(BalanceOnFiscalYearDecision.Proceed);
        AccountBalanceService.ResolveFiscalYearDecisionForBalanceOn(
            AccountType.Equity, pastOutsideFy, today, hasFiscalYearForDate: false, hasFiscalYearForToday: false)
            .ShouldBe(BalanceOnFiscalYearDecision.Proceed);

        // P&L account older than any FY returns zero
        AccountBalanceService.ResolveFiscalYearDecisionForBalanceOn(
            AccountType.Expense, pastOutsideFy, today, hasFiscalYearForDate: false, hasFiscalYearForToday: true)
            .ShouldBe(BalanceOnFiscalYearDecision.ReturnZero);

        // P&L account in future falls back to today's FY if present, else throws
        AccountBalanceService.ResolveFiscalYearDecisionForBalanceOn(
            AccountType.Revenue, futureOutsideFy, today, hasFiscalYearForDate: false, hasFiscalYearForToday: true)
            .ShouldBe(BalanceOnFiscalYearDecision.Proceed);

        Should.Throw<BusinessException>(() =>
            AccountBalanceService.ResolveFiscalYearDecisionForBalanceOn(
                AccountType.Revenue, futureOutsideFy, today, hasFiscalYearForDate: false, hasFiscalYearForToday: false));
    }

    // ── PR #71422: Clear __islocal flag on bulk-inserted Item Wise Tax Details ──

    [Fact]
    public void FinalizeBulkInsertedItemWiseTaxDetails_ShouldClearIsLocalAndResetUpdateFlag()
    {
        var rows = new List<ItemWiseTaxDetailState>
        {
            new() { ItemCode = "ITEM-1", Rate = 6m, TaxAmount = 6m, IsLocal = true },
            new() { ItemCode = "ITEM-2", Rate = 10m, TaxAmount = 20m, IsLocal = true },
        };

        TaxesAndTotalsService.FinalizeBulkInsertedItemWiseTaxDetails(rows, out var updateFlag);

        updateFlag.ShouldBeFalse();
        rows.ShouldAllBe(r => !r.IsLocal);
    }

    // ── PR #71448: Filter Journal Entry outstanding & total by party_account ──

    [Fact]
    public async Task GetJournalEntryOutstandingAsync_ShouldFilterByPartyAccountWhenSpecified()
    {
        var companyId = Guid.NewGuid();
        var jeId = Guid.NewGuid();
        var peId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var arAccountId = Guid.NewGuid();
        var advanceAccountId = Guid.NewGuid();

        var pleEntries = new List<PaymentLedgerEntry>
        {
            // Original JE hits Receivable (+1000) and Advance (+400) for same customer
            new(Guid.NewGuid(), companyId, new DateTime(2026, 12, 1), arAccountId, "Customer", partyId,
                "JournalEntry", jeId, "JournalEntry", jeId, 1000m, 1000m, "MYR"),
            new(Guid.NewGuid(), companyId, new DateTime(2026, 12, 1), advanceAccountId, "Customer", partyId,
                "JournalEntry", jeId, "JournalEntry", jeId, 400m, 400m, "MYR"),
            // Partial payment (-300) against Receivable account only
            new(Guid.NewGuid(), companyId, new DateTime(2026, 12, 5), arAccountId, "Customer", partyId,
                "PaymentEntry", peId, "JournalEntry", jeId, -300m, -300m, "MYR"),
        };

        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.GetQueryableAsync().Returns(Task.FromResult(pleEntries.AsQueryable()));

        var service = new PaymentLedgerService(pleRepo);

        // Filtered by Receivable account: outstanding = 700, total = 1000
        var (arOutstanding, arTotal) = await service.GetJournalEntryOutstandingAsync(jeId, "Customer", partyId, arAccountId);
        arOutstanding.ShouldBe(700m);
        arTotal.ShouldBe(1000m);

        // Filtered by Advance account: outstanding = 400, total = 400
        var (advOutstanding, advTotal) = await service.GetJournalEntryOutstandingAsync(jeId, "Customer", partyId, advanceAccountId);
        advOutstanding.ShouldBe(400m);
        advTotal.ShouldBe(400m);

        // Unfiltered sums across all party accounts: outstanding = 1100, total = 1400
        var (allOutstanding, allTotal) = await service.GetJournalEntryOutstandingAsync(jeId, "Customer", partyId, partyAccountId: null);
        allOutstanding.ShouldBe(1100m);
        allTotal.ShouldBe(1400m);
    }
}
