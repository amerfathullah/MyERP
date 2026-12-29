using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.BackgroundWorkers;
using MyERP.Core.BackgroundJobs;
using MyERP.Core.Entities;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.BackgroundWorkers;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Settings;
using Volo.Abp.Threading;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 224:
/// - StockClosingService excludes cancelled SLEs and orders by (PostingDateTime, CreationTime).
/// - StockClosingJob calls UpdateAsync (not duplicate InsertAsync) after submitting a generated closing entry.
/// - AccountClosingBalanceService deletes stale closing rows even when rebuilding an empty period (all JEs cancelled)
///   and includes timestamped JEs on closingDate.
/// - NightlyProcessingWorker does not double-enqueue RecurringPurchaseInvoiceJob alongside RecurringInvoiceJob.
/// </summary>
public class UpstreamBatch224ParityTests
{
    private static IAbpLazyServiceProvider BuildLazy()
    {
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IGuidGenerator>().Returns(guidGen);
        lazy.LazyGetService<IGuidGenerator>(Arg.Any<IGuidGenerator>()).Returns(guidGen);
        return lazy;
    }

    [Fact]
    public async Task StockClosingService_ExcludesCancelledSlesAndOrdersByPostingDateTime()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var postingDay = new DateTime(2026, 5, 15, 0, 0, 0, DateTimeKind.Utc);
        var toDate = new DateTime(2026, 5, 31, 0, 0, 0, DateTimeKind.Utc);

        // Two same-day SLEs: earlier morning receipt, later afternoon receipt with updated FIFO queue, plus a cancelled SLE
        var sleMorning = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, whId,
            postingDay, TimeSpan.FromHours(9), 10m, 50m, 10m, 500m)
        {
            StockQueue = "[[10, 50]]",
        };
        var sleAfternoon = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, whId,
            postingDay, TimeSpan.FromHours(15), 5m, 60m, 15m, 800m)
        {
            StockQueue = "[[10, 50], [5, 60]]",
        };
        var sleCancelled = new StockLedgerEntry(
            Guid.NewGuid(), companyId, itemId, whId,
            postingDay, TimeSpan.FromHours(16), 100m, 99m, 115m, 10700m)
        {
            IsCancelled = true,
            StockQueue = "[[999, 999]]",
        };

        var closingRepo = Substitute.For<IRepository<StockClosingEntry, Guid>>();
        closingRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<StockClosingEntry>().AsQueryable()));
        closingRepo.InsertAsync(Arg.Any<StockClosingEntry>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<StockClosingEntry>()));

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        // Intentionally supply afternoon before morning to verify PostingDateTime ordering
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sleAfternoon, sleMorning, sleCancelled }.AsQueryable()));

        var service = new StockClosingService(closingRepo, sleRepo) { LazyServiceProvider = BuildLazy() };
        var closing = await service.GenerateClosingAsync(companyId, toDate);

        closing.Balances.ShouldHaveSingleItem();
        var bal = closing.Balances.Single();
        bal.Qty.ShouldBe(15m);
        bal.StockValue.ShouldBe(800m);
        bal.FifoQueue.ShouldBe("[[10, 50], [5, 60]]");
    }

    [Fact]
    public async Task StockClosingJob_PersistsSubmittedClosingViaUpdateAsyncWithoutDuplicateInsert()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var asOf = new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc);
        var prevMonthDate = new DateTime(2026, 5, 20, 0, 0, 0, DateTimeKind.Utc);

        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, whId, prevMonthDate, 4m, 25m, 4m, 100m);

        var inserted = new List<StockClosingEntry>();
        var updated = new List<StockClosingEntry>();
        var closingRepo = Substitute.For<IRepository<StockClosingEntry, Guid>>();
        closingRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<StockClosingEntry>().AsQueryable()));
        closingRepo.InsertAsync(Arg.Do<StockClosingEntry>(c => inserted.Add(c)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<StockClosingEntry>()));
        closingRepo.UpdateAsync(Arg.Do<StockClosingEntry>(c => updated.Add(c)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<StockClosingEntry>()));

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { sle }.AsQueryable()));

        var closingService = new StockClosingService(closingRepo, sleRepo) { LazyServiceProvider = BuildLazy() };
        var job = new StockClosingJob(closingService, closingRepo, NullLogger<StockClosingJob>.Instance);

        await job.ExecuteAsync(new StockClosingJobArgs { CompanyId = companyId, AsOfDate = asOf });

        inserted.ShouldHaveSingleItem(); // Only inserted once (inside GenerateClosingAsync)
        updated.ShouldHaveSingleItem();  // Submitted state persisted via UpdateAsync
        updated[0].Id.ShouldBe(inserted[0].Id);
        updated[0].Status.ShouldBe(StockClosingStatus.Submitted);
    }

    [Fact]
    public async Task AccountClosingBalanceService_ClearsStaleRowsOnEmptyRebuildAndIncludesTimestampedClosingDateJes()
    {
        var companyId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var fyId = Guid.NewGuid();
        var closingDate = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);

        var staleRow = new AccountClosingBalance(
            Guid.NewGuid(), companyId, accountId, closingDate, "2026-06", 1000m, 0m);
        var deleted = new List<AccountClosingBalance>();
        var inserted = new List<AccountClosingBalance>();

        var cbRepo = Substitute.For<IRepository<AccountClosingBalance, Guid>>();
        cbRepo.GetListAsync(Arg.Any<Expression<Func<AccountClosingBalance, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<AccountClosingBalance> { staleRow }));
        cbRepo.DeleteAsync(Arg.Do<AccountClosingBalance>(c => deleted.Add(c)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        cbRepo.InsertAsync(Arg.Do<AccountClosingBalance>(c => inserted.Add(c)), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<AccountClosingBalance>()));

        var jeRepo = Substitute.For<IRepository<JournalEntry, Guid>>();
        jeRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<JournalEntry>()));

        var lineRepo = Substitute.For<IRepository<JournalEntryLine, Guid>>();

        var service = new AccountClosingBalanceService(cbRepo, jeRepo, lineRepo) { LazyServiceProvider = BuildLazy() };

        // 1) Empty period (all JEs cancelled) must delete stale rows
        var countEmpty = await service.BuildForPeriodAsync(companyId, closingDate, "2026-06");
        countEmpty.ShouldBe(0);
        deleted.ShouldHaveSingleItem();
        deleted[0].Id.ShouldBe(staleRow.Id);

        // 2) Timestamped JE posted at 16:30 on closingDate must be included
        var timestampedJe = new JournalEntry(Guid.NewGuid(), companyId, fyId, closingDate.AddHours(16.5));
        timestampedJe.AddLine(accountId, 300m, true, "Cash");
        timestampedJe.AddLine(Guid.NewGuid(), 300m, false, "Income");
        timestampedJe.Post();

        jeRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var pred = ci.Arg<Expression<Func<JournalEntry, bool>>>().Compile();
                return Task.FromResult(new[] { timestampedJe }.Where(pred).ToList());
            });
        lineRepo.GetListAsync(Arg.Any<Expression<Func<JournalEntryLine, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(timestampedJe.Lines.ToList()));

        var countWithTimestamp = await service.BuildForPeriodAsync(companyId, closingDate, "2026-06");
        countWithTimestamp.ShouldBe(2);
        inserted.ShouldContain(b => b.AccountId == accountId && b.Debit == 300m);
    }

    [Fact]
    public async Task NightlyProcessingWorker_DoesNotDoubleEnqueueRecurringPurchaseInvoiceJob()
    {
        var company = new Company(Guid.NewGuid(), "Single PI Corp") { IsActive = true };
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        companyRepo.GetListAsync(Arg.Any<Expression<Func<Company, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<Company> { company }));

        var jobManager = Substitute.For<IBackgroundJobManager>();
        var sp = Substitute.For<IServiceProvider>();
        sp.GetService(typeof(Microsoft.Extensions.Logging.ILogger<NightlyProcessingWorker>))
            .Returns(NullLogger<NightlyProcessingWorker>.Instance);
        sp.GetService(typeof(IBackgroundJobManager)).Returns(jobManager);
        sp.GetService(typeof(IRepository<Company, Guid>)).Returns(companyRepo);
        sp.GetService(typeof(ICurrentTenant)).Returns(Substitute.For<ICurrentTenant>());
        sp.GetService(typeof(ITenantStore)).Returns(Substitute.For<ITenantStore>());
        var settings = Substitute.For<ISettingProvider>();
        settings.GetOrNullAsync(Arg.Any<string>()).Returns("true");
        sp.GetService(typeof(ISettingProvider)).Returns(settings);

        var worker = new TestableNightlyProcessingWorker();
        await worker.InvokeDoWorkAsync(new PeriodicBackgroundWorkerContext(sp));

        await jobManager.Received(1).EnqueueAsync(
            Arg.Any<RecurringInvoiceJobArgs>(), Arg.Any<BackgroundJobPriority>(), Arg.Any<TimeSpan?>());
        await jobManager.DidNotReceive().EnqueueAsync(
            Arg.Any<RecurringPurchaseInvoiceJobArgs>(), Arg.Any<BackgroundJobPriority>(), Arg.Any<TimeSpan?>());
    }

    private sealed class TestableNightlyProcessingWorker : NightlyProcessingWorker
    {
        public TestableNightlyProcessingWorker()
            : base(new AbpAsyncTimer(), Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())
        {
        }

        public Task InvokeDoWorkAsync(PeriodicBackgroundWorkerContext context) => DoWorkAsync(context);
    }
}
