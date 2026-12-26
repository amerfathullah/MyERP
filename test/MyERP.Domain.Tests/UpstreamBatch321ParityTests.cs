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
using MyERP.Core.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream Batch 321 parity tests covering ERPNext PRs:
/// #62471 (block Account Report Type change when subtree has non-cancelled GL entries + ledger merge subtype filter),
/// #62468 (exclude PeriodClosingVoucher JEs from PCV calculation + reverse GL entries with account-currency-only balances),
/// #62462 (cumulative rounding across all 6 GL amount fields in Cost Center Allocation split),
/// #62474 (Payment Request party validation, unconditional non-zero grand total, gateway status guard),
/// #63178 (refresh Blanket Orders of rows removed during Update Items).
/// </summary>
public class UpstreamBatch321ParityTests
{
    [Fact]
    public void PR62471_AccountValidateReportTypeChange_BlocksBalanceSheetToPlWhenSubtreeHasGlEntries()
    {
        Should.Throw<BusinessException>(() =>
            Account.ValidateReportTypeChange(
                "Current Assets",
                AccountType.Asset,
                AccountType.Expense,
                hasLedgerEntriesInSubtree: true));

        // Same report type (Asset -> Liability, both Balance Sheet) is allowed even with GL entries
        Should.NotThrow(() =>
            Account.ValidateReportTypeChange(
                "Current Assets",
                AccountType.Asset,
                AccountType.Liability,
                hasLedgerEntriesInSubtree: true));

        // Balance Sheet -> P&L is allowed when subtree has no GL entries
        Should.NotThrow(() =>
            Account.ValidateReportTypeChange(
                "Unused Account",
                AccountType.Asset,
                AccountType.Revenue,
                hasLedgerEntriesInSubtree: false));
    }

    [Fact]
    public async Task PR62471_AccountAppService_UpdateAsync_BlocksReportTypeChangeWhenDescendantHasPostedJe()
    {
        var companyId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var fyId = Guid.NewGuid();

        var groupAcc = new Account(groupId, companyId, "1000", "Assets Group", AccountType.Asset) { IsGroup = true };
        var childAcc = new Account(childId, companyId, "1100", "Cash Ledger", AccountType.Asset) { ParentAccountId = groupId };

        var je = new JournalEntry(Guid.NewGuid(), companyId, fyId, new DateTime(2026, 3, 1));
        je.AddLine(childId, 500m, isDebit: true);
        je.AddLine(Guid.NewGuid(), 500m, isDebit: false);
        je.Post();

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetAsync(groupId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(groupAcc);
        accountRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { groupAcc, childAcc }.AsQueryable()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { je }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        var svc = new AccountAppService(accountRepo, journalRepository: jeRepo)
        {
            LazyServiceProvider = lazy
        };

        var ex = await Should.ThrowAsync<BusinessException>(() =>
            svc.UpdateAsync(groupId, new CreateUpdateAccountDto
            {
                CompanyId = companyId,
                AccountCode = "1000",
                AccountName = "Assets Group",
                AccountType = AccountType.Expense,
                IsGroup = true,
                IsActive = true
            }));

        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("ledger entries");
    }

    [Fact]
    public async Task PR62468_PeriodClosingPostingService_ExcludesPriorPcvJournalsAndReversesAccountCurrencyOnlyEntries()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var expenseAccountId = Guid.NewGuid();
        var cashAccountId = Guid.NewGuid();

        var regularJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, new DateTime(2026, 6, 15))
        {
            ReferenceType = "SalesInvoice"
        };
        regularJe.AddLine(expenseAccountId, 200m, isDebit: true);
        regularJe.AddLine(cashAccountId, 200m, isDebit: false);
        regularJe.Post();

        var pcvJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, new DateTime(2026, 6, 30))
        {
            ReferenceType = "PeriodClosingVoucher"
        };
        pcvJe.AddLine(expenseAccountId, 200m, isDebit: false);
        pcvJe.AddLine(cashAccountId, 200m, isDebit: true);
        pcvJe.Post();

        var allJournals = new List<JournalEntry> { regularJe, pcvJe };
        var allLines = regularJe.Lines.Concat(pcvJe.Lines).ToList();

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetListAsync(
                Arg.Any<Expression<Func<JournalEntry, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(allJournals.Where(ci.ArgAt<Expression<Func<JournalEntry, bool>>>(0).Compile()).ToList()));

        var lineRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();
        lineRepo.GetListAsync(
                Arg.Any<Expression<Func<JournalEntryLine, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(allLines.Where(ci.ArgAt<Expression<Func<JournalEntryLine, bool>>>(0).Compile()).ToList()));

        var accRepo = Substitute.For<IRepository<Account, Guid>>();
        var expAcc = new Account(expenseAccountId, companyId, "5000", "Operating Expense", AccountType.Expense);
        var cashAcc = new Account(cashAccountId, companyId, "1100", "Cash", AccountType.Asset);
        accRepo.GetListAsync(
                Arg.Any<Expression<Func<Account, bool>>>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Account> { expAcc, cashAcc }));

        var svc = new PeriodClosingPostingService(
            jeRepo,
            lineRepo,
            accRepo,
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>(),
            null!);

        var result = await svc.CalculateClosingEntriesAsync(companyId, new DateTime(2026, 12, 31));
        result.Balances.Count.ShouldBe(1);
        result.Balances[0].NetBalance.ShouldBe(200m);

        // PR #62468 general_ledger.py: reverse when account-currency amount is non-zero even if company-currency is 0
        PeriodClosingPostingService.ShouldReverseGlEntry(0m, 0m, 12.50m, 0m).ShouldBeTrue();
        PeriodClosingPostingService.ShouldReverseGlEntry(0m, 0m, 0m, 5.25m).ShouldBeTrue();
        PeriodClosingPostingService.ShouldReverseGlEntry(0m, 0m, 0m, 0m).ShouldBeFalse();
    }

    [Fact]
    public void PR62462_SplitGlEntryByCostCenterAllocation_CumulativeRoundsAllSixFieldsExactly()
    {
        var cc1 = Guid.NewGuid();
        var cc2 = Guid.NewGuid();
        var cc3 = Guid.NewGuid();

        // 3 equal 33.3333..% / 100% split on 100 MYR company + 100 JPY transaction currency (0 decimals!)
        var entry = new CostCenterGlAllocationInput(
            Debit: 100m,
            Credit: 0m,
            DebitInAccountCurrency: 100m,
            CreditInAccountCurrency: 0m,
            DebitInTransactionCurrency: 100m,
            CreditInTransactionCurrency: 0m,
            TransactionCurrency: "JPY");

        var slices = CostCenterAllocationService.SplitGlEntryByCostCenterAllocation(
            entry,
            new[]
            {
                (cc1, 33.33m),
                (cc2, 33.33m),
                (cc3, 33.34m)
            },
            companyPrecision: 2);

        slices.Count.ShouldBe(3);
        slices.Sum(s => s.Debit).ShouldBe(100m);
        slices.Sum(s => s.DebitInAccountCurrency).ShouldBe(100m);
        // JPY has 0 decimal places -> slices must be whole integers summing to 100 (33 + 34 + 33)
        slices.ShouldAllBe(s => s.DebitInTransactionCurrency == Math.Truncate(s.DebitInTransactionCurrency));
        slices.Sum(s => s.DebitInTransactionCurrency).ShouldBe(100m);
    }

    [Fact]
    public void PR62474_PaymentRequest_ValidatesPartyNonZeroGrandTotalAndGatewayCallbackStatus()
    {
        var customerId = Guid.NewGuid();
        var wrongCustomerId = Guid.NewGuid();

        // Invalid party type for Sales Order
        Should.Throw<BusinessException>(() =>
            PaymentRequest.ValidatePartyMatchesReference("Supplier", customerId, "Sales Order", "Customer", customerId));

        // Mismatched party ID
        Should.Throw<BusinessException>(() =>
            PaymentRequest.ValidatePartyMatchesReference("Customer", wrongCustomerId, "Sales Order", "Customer", customerId));

        // Matching party passes
        Should.NotThrow(() =>
            PaymentRequest.ValidatePartyMatchesReference("Customer", customerId, "Sales Order", "Customer", customerId));

        // Zero grand total rejected unconditionally
        Should.Throw<BusinessException>(() => PaymentRequest.ValidateGrandTotalNonZero(0m));
        Should.NotThrow(() => PaymentRequest.ValidateGrandTotalNonZero(50m));

        // Gateway authorization callback only marks Paid on Authorized/Completed when not already Paid
        PaymentRequest.ShouldMarkPaidOnGatewayCallback("Authorized", PaymentRequestStatus.Initiated).ShouldBeTrue();
        PaymentRequest.ShouldMarkPaidOnGatewayCallback("Completed", PaymentRequestStatus.Initiated).ShouldBeTrue();
        PaymentRequest.ShouldMarkPaidOnGatewayCallback("Pending", PaymentRequestStatus.Initiated).ShouldBeFalse();
        PaymentRequest.ShouldMarkPaidOnGatewayCallback("Authorized", PaymentRequestStatus.Paid).ShouldBeFalse();
    }

    [Fact]
    public void PR63178_BlanketOrder_CollectBlanketOrderIdsToRefresh_IncludesRemovedRowBlanketOrders()
    {
        var remainingBo = Guid.NewGuid();
        var removedBo = Guid.NewGuid();

        var toRefresh = BlanketOrder.CollectBlanketOrderIdsToRefresh(
            currentItemBlanketOrderIds: new Guid?[] { remainingBo, null, remainingBo },
            extraBlanketOrderIds: new Guid?[] { removedBo, Guid.Empty });

        toRefresh.Count.ShouldBe(2);
        toRefresh.ShouldContain(remainingBo);
        toRefresh.ShouldContain(removedBo);
    }
}
