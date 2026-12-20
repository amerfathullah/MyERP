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
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch226ParityTests
{
    [Fact]
    public async Task PeriodClosingPostingService_ExcludesCancelledSlesAndIncludesTimestampedClosingDayActivity()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var stockAcctId = Guid.NewGuid();
        var revenueAcctId = Guid.NewGuid();
        var cashAcctId = Guid.NewGuid();
        var closingDate = new DateTime(2026, 12, 31);

        var company = new Company(companyId, "Inventory Co") { EnablePerpetualInventory = true };
        var stockAcct = new Account(stockAcctId, companyId, "1400", "Stock In Hand", AccountType.Asset)
        {
            AccountSubType = AccountSubType.Stock,
        };
        var revenueAcct = new Account(revenueAcctId, companyId, "4000", "Sales Revenue", AccountType.Revenue);

        var cancelledSle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, whId,
            new DateTime(2026, 12, 15), TimeSpan.Zero,
            10m, 50m, 10m, 500m, "PurchaseReceipt", Guid.NewGuid())
        {
            StockValueDifference = 500m,
            IsCancelled = true,
        };
        var timestampedClosingDaySle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, whId,
            new DateTime(2026, 12, 31, 17, 15, 0), new TimeSpan(17, 15, 0),
            5m, 60m, 5m, 300m, "PurchaseReceipt", Guid.NewGuid())
        {
            StockValueDifference = 300m,
        };

        var timestampedJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, new DateTime(2026, 12, 31, 18, 30, 0));
        timestampedJe.AddLine(stockAcctId, 300m, isDebit: true);
        timestampedJe.AddLine(revenueAcctId, 300m, isDebit: false);
        timestampedJe.Post();

        var allJournals = new List<JournalEntry> { timestampedJe };
        var allLines = timestampedJe.Lines.ToList();
        var allAccounts = new List<Account> { stockAcct, revenueAcct };

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => allJournals.Where(ci.Arg<Expression<Func<JournalEntry, bool>>>().Compile()).ToList());

        var lineRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();
        lineRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntryLine, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => allLines.Where(ci.Arg<Expression<Func<JournalEntryLine, bool>>>().Compile()).ToList());

        var accountRepo = Substitute.For<IRepository<Account, Guid>>();
        accountRepo.GetListAsync(Arg.Any<Expression<Func<Account, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => allAccounts.Where(ci.Arg<Expression<Func<Account, bool>>>().Compile()).ToList());

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.FindAsync(companyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(company);

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        var acbService = new AccountClosingBalanceService(
            Substitute.For<IRepository<AccountClosingBalance, Guid>>(), jeRepo, lineRepo);

        var service = new PeriodClosingPostingService(
            jeRepo, lineRepo, accountRepo, fyRepo, companyRepo, acbService, sleRepo);

        // Only cancelled SLE -> HasStockTransactionsAsync must be false and stock value 0
        sleRepo.GetQueryableAsync().Returns(new[] { cancelledSle }.AsQueryable());
        (await service.HasStockTransactionsAsync(companyId, closingDate)).ShouldBeFalse();
        (await service.GetStockValueOnAsync(companyId, closingDate)).ShouldBe(0m);

        // Adding timestamped closing-day active SLE -> detected and valued at 300 (cancelled 500 excluded)
        sleRepo.GetQueryableAsync().Returns(new[] { cancelledSle, timestampedClosingDaySle }.AsQueryable());
        (await service.HasStockTransactionsAsync(companyId, closingDate)).ShouldBeTrue();
        (await service.GetStockValueOnAsync(companyId, closingDate)).ShouldBe(300m);

        // Timestamped closing-day JE included in both stock account balance and P&L closing entries
        (await service.GetStockAccountsBalanceAsync(companyId, closingDate)).ShouldBe(300m);
        var pcvResult = await service.CalculateClosingEntriesAsync(companyId, closingDate);
        pcvResult.Balances.Count.ShouldBe(1);
        pcvResult.Balances[0].AccountId.ShouldBe(revenueAcctId);
        pcvResult.TotalNetPL.ShouldBe(-300m);

        _ = cashAcctId;
    }

    [Fact]
    public async Task DeferredAccountingService_RejectsClosedFiscalYearAndBooksWhenOpen()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var deferredAcctId = Guid.NewGuid();
        var incomeAcctId = Guid.NewGuid();
        var arAcctId = Guid.NewGuid();

        var company = new Company(companyId, "SaaS Co") { DefaultIncomeAccountId = incomeAcctId };
        var si = new SalesInvoice(Guid.NewGuid(), companyId, customerId, "SINV-2026-01", new DateTime(2026, 1, 1));
        si.AddItem(Guid.NewGuid(), "Monthly Plan", 1m, 1000m, 0m);
        var row = si.Items.First();
        row.EnableDeferredRevenue = true;
        row.DeferredRevenueAccountId = deferredAcctId;
        row.ServiceStartDate = new DateTime(2026, 1, 1);
        row.ServiceEndDate = new DateTime(2026, 1, 31);
        si.Submit();
        si.Post();

        var invoiceJe = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), si.IssueDate)
        {
            ReferenceType = "SalesInvoice",
            ReferenceId = si.Id,
        };
        invoiceJe.AddLine(arAcctId, 1000m, isDebit: true);
        invoiceJe.AddLine(new JournalEntryLine(Guid.NewGuid(), invoiceJe.Id, deferredAcctId, 1000m, isDebit: false)
        {
            ReferenceDetailId = row.Id,
        });
        invoiceJe.Post();

        var closedFy = new FiscalYear(
            Guid.NewGuid(), companyId, "FY2026-Closed",
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31))
        {
            IsClosed = true,
        };

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(new[] { invoiceJe }.AsQueryable());

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        siRepo.GetQueryableAsync().Returns(new[] { si }.AsQueryable());

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(new[] { closedFy }.AsQueryable());

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId).Returns(company);

        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);

        var service = new DeferredAccountingService(jeRepo, siRepo, piRepo, fyRepo, companyRepo)
        {
            LazyServiceProvider = lazy,
        };

        // Closed FY covering recognition posting date must throw FiscalYearClosed
        var ex = await Should.ThrowAsync<BusinessException>(() =>
            service.ProcessDeferredRevenueAsync(companyId, new DateTime(2026, 1, 31)));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.FiscalYearClosed);
        (ex.Data["reason"]?.ToString() ?? string.Empty).ShouldContain("is closed");

        // Adding an open FY allows booking to succeed
        var openFy = new FiscalYear(
            Guid.NewGuid(), companyId, "FY2026-Open",
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        fyRepo.GetQueryableAsync().Returns(new[] { closedFy, openFy }.AsQueryable());

        var booked = await service.ProcessDeferredRevenueAsync(companyId, new DateTime(2026, 1, 31));
        booked.ShouldBe(1);
        await jeRepo.Received(1).InsertAsync(Arg.Is<JournalEntry>(j => j.FiscalYearId == openFy.Id), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MonthEndCloseService_UsesDateNormalizedChecksAndCatchesTimestampedDraftJes()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var periodEnd = new DateTime(2026, 6, 30);

        var draftJeOnClosingEvening = new JournalEntry(
            Guid.NewGuid(), companyId, fyId, new DateTime(2026, 6, 30, 17, 30, 0));

        var pcvJeOnClosingEvening = new JournalEntry(
            Guid.NewGuid(), companyId, fyId, new DateTime(2026, 6, 30, 18, 45, 0))
        {
            ReferenceType = "PeriodClosingVoucher",
        };
        pcvJeOnClosingEvening.AddLine(Guid.NewGuid(), 100m, isDebit: true);
        pcvJeOnClosingEvening.AddLine(Guid.NewGuid(), 100m, isDebit: false);
        pcvJeOnClosingEvening.Post();

        var allJes = new List<JournalEntry> { draftJeOnClosingEvening, pcvJeOnClosingEvening };
        var openFy = new FiscalYear(fyId, companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var company = new Company(companyId, "Close Co")
        {
            AccountsFrozenTillDate = new DateTime(2026, 6, 30),
        };

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(allJes.AsQueryable());
        jeRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => allJes.Where(ci.Arg<Expression<Func<JournalEntry, bool>>>().Compile()).ToList());

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetListAsync(Arg.Any<Expression<Func<FiscalYear, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => new[] { openFy }.Where(ci.Arg<Expression<Func<FiscalYear, bool>>>().Compile()).ToList());

        var periodRepo = Substitute.For<IRepository<AccountingPeriod, Guid>>();
        periodRepo.GetListAsync(Arg.Any<Expression<Func<AccountingPeriod, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<AccountingPeriod>());

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetAsync(companyId).Returns(company);

        var tbValidator = new TrialBalanceValidationService(jeRepo, fyRepo);
        var service = new MonthEndCloseService(jeRepo, fyRepo, periodRepo, companyRepo, tbValidator);

        // Even when periodEndDate carries time-of-day (15:00), frozen date == 2026-06-30 must fail check,
        // and draft JE at 17:30 on 2026-06-30 must be detected.
        var readiness = await service.ValidateReadinessAsync(companyId, new DateTime(2026, 6, 30, 15, 0, 0));
        readiness.IsReady.ShouldBeFalse();
        readiness.Checks.Single(c => c.Name == "No Draft Journal Entries").Passed.ShouldBeFalse();
        readiness.Checks.Single(c => c.Name == "Period Not Frozen").Passed.ShouldBeFalse();

        // GetCloseStatusAsync must detect the timestamped PCV posted at 18:45 on periodEnd
        var status = await service.GetCloseStatusAsync(companyId, periodEnd);
        status.HasPeriodClosingVoucher.ShouldBeTrue();
        status.IsTrialBalanceBalanced.ShouldBeTrue();
    }

    [Fact]
    public async Task BudgetValidationService_IncludesTimestampedFyEndTransactionsAndNetsCreditReversals()
    {
        var companyId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var costCenterId = Guid.NewGuid();
        var expenseAcctId = Guid.NewGuid();
        var cashAcctId = Guid.NewGuid();

        var fy = new FiscalYear(fyId, companyId, "FY2026", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
        var budget = new Budget(Guid.NewGuid(), companyId, fyId, "CostCenter", costCenterId)
        {
            ActionIfAnnualBudgetExceeded = BudgetAction.Stop,
        };
        budget.AddAccount(expenseAcctId, 1000m);
        budget.Submit();

        // Expense JE posted on last day of FY at 16:00 (DR Expense 800, CR Cash 800)
        var expenseJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, new DateTime(2026, 12, 31, 16, 0, 0));
        expenseJe.AddLine(expenseAcctId, 800m, isDebit: true, costCenterId: costCenterId);
        expenseJe.AddLine(cashAcctId, 800m, isDebit: false);
        expenseJe.Post();

        // Credit note / expense reversal posted on same day at 17:00 (DR Cash 300, CR Expense 300)
        // Net actual spend = 800 - 300 = 500
        var reversalJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, new DateTime(2026, 12, 31, 17, 0, 0));
        reversalJe.AddLine(cashAcctId, 300m, isDebit: true);
        reversalJe.AddLine(expenseAcctId, 300m, isDebit: false, costCenterId: costCenterId);
        reversalJe.Post();

        var budgetRepo = Substitute.For<IRepository<Budget, Guid>>();
        budgetRepo.GetQueryableAsync().Returns(new[] { budget }.AsQueryable());

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetQueryableAsync().Returns(new[] { expenseJe, reversalJe }.AsQueryable());

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.FindAsync(fyId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(fy);

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetService<Volo.Abp.Users.ICurrentUser>().Returns((Volo.Abp.Users.ICurrentUser?)null);

        var service = new BudgetValidationService(budgetRepo, jeRepo, fyRepo)
        {
            LazyServiceProvider = lazy,
        };

        // Net spend is 500; adding 400 = 900 <= 1000 must pass (debit-only 800+400=1200 would have falsely failed)
        await service.ValidateForActualExpenseAsync(
            companyId, fyId, new DateTime(2026, 12, 31),
            new[] { new BudgetCheckItem(expenseAcctId, 400m) },
            tenantId: null);

        // Adding 600 => 500 + 600 = 1100 > 1000 must throw (proves timestamped 2026-12-31 16:00 JE was included)
        await Should.ThrowAsync<BusinessException>(() =>
            service.ValidateForActualExpenseAsync(
                companyId, fyId, new DateTime(2026, 12, 31),
                new[] { new BudgetCheckItem(expenseAcctId, 600m) },
                tenantId: null));
    }
}
