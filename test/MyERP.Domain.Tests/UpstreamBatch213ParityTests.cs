using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.BackgroundJobs;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core;
using MyERP.Core.BackgroundJobs;
using MyERP.Core.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.BackgroundJobs;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.Guids;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 213):
/// - DunningManager charges interest only for days after the last paid dunning (ERPNext PR #71704 / commit 9327070cec)
/// - RecurringPurchaseInvoiceJob persists AutoRepeat disable and skips schedule advance when template is cancelled/missing
/// - StockValuationCorrectionJob matches "StockEntry" transfer legs (PR #62314) and zeroes BalanceValue on full outward depletion
/// - ProcessPaymentReconciliationJob filters outstanding PLE vouchers by ReceivablePayableAccountId and fails instead of looping on zero-progress errors
/// </summary>
public class UpstreamBatch213ParityTests
{
    [Fact]
    public async Task DunningManager_ChargesInterestOnlyAfterLastPaidDunning_Pr71704()
    {
        var companyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var today = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var dueDate = today.AddDays(-40);
        var paidDunningDate = today.AddDays(-20);

        // Paid earlier dunning posted 20 days ago (interest=2.00, fee=10.00 -> total 12.00 fully paid)
        var paidDunning = new Dunning(Guid.NewGuid(), companyId, customerId, paidDunningDate, 1)
        {
            DunningFee = 10m,
            InterestAmount = 2m,
            RateOfInterest = 36.5m,
        };
        paidDunning.AddOverduePayment(invoiceId, 100m, dueDate, 20);
        paidDunning.Submit();
        paidDunning.RecordDunningPayment(12m);

        // Unpaid newer dunning posted 5 days ago -> must NOT suppress interest since it was not paid
        var unpaidDunning = new Dunning(Guid.NewGuid(), companyId, customerId, today.AddDays(-5), 2)
        {
            DunningFee = 10m,
            InterestAmount = 1.5m,
            RateOfInterest = 36.5m,
        };
        unpaidDunning.AddOverduePayment(invoiceId, 50m, dueDate, 35);
        unpaidDunning.Submit();

        var dunningRepo = Substitute.For<IRepository<Dunning, Guid>>();
        dunningRepo.WithDetailsAsync(Arg.Any<Expression<Func<Dunning, object>>[]>())
            .Returns(Task.FromResult(new[] { paidDunning, unpaidDunning }.AsQueryable()));

        var manager = new DunningManager(dunningRepo);
        var paidDates = await manager.GetPaidDunningDatesAsync(new[] { invoiceId }, companyId);

        paidDates.ShouldContainKey((invoiceId, null));
        paidDates[(invoiceId, null)].ShouldBe(paidDunningDate);

        // 50 outstanding @ 36.5%/yr (0.1%/day) for 20 days since paidDunningDate = 1.00 (not 2.00 for all 40 overdue days)
        var interestDays = DunningManager.CalculateInterestDays(today, defaultOverdueDays: 40, paidDates[(invoiceId, null)]);
        interestDays.ShouldBe(20);
        var interest = Math.Round(DunningManager.CalculateInterest(36.5m, new[] { (50m, interestDays) }), 2);
        interest.ShouldBe(1.00m);
    }

    [Fact]
    public async Task RecurringPurchaseInvoiceJob_DisablesAndPersistsAutoRepeat_WhenTemplateCancelled()
    {
        var companyId = Guid.NewGuid();
        var asOf = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

        var cancelledPi = new PurchaseInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "PI-CANC-01", asOf.AddMonths(-1));
        cancelledPi.AddItem(Guid.NewGuid(), "Service", 1m, 200m, 0m);
        cancelledPi.Submit();
        cancelledPi.Post();
        cancelledPi.Cancel();

        var repeat = new AutoRepeat(Guid.NewGuid(), companyId, "PurchaseInvoice", cancelledPi.Id, RepeatFrequency.Monthly, asOf.AddMonths(-1))
        {
            NextScheduleDate = asOf,
        };

        var arRepo = Substitute.For<IRepository<AutoRepeat, Guid>>();
        arRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { repeat }.AsQueryable()));
        arRepo.GetListAsync(Arg.Any<Expression<Func<AutoRepeat, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<AutoRepeat> { repeat }));
        arRepo.FindAsync(repeat.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<AutoRepeat?>(repeat));

        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        piRepo.FindAsync(cancelledPi.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PurchaseInvoice?>(cancelledPi));

        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var fxService = new CurrencyExchangeService(
            Substitute.For<IRepository<CurrencyExchange, Guid>>(),
            Substitute.For<ICurrencyExchangeProvider>(),
            NullLogger<CurrencyExchangeService>.Instance);
        var numberGen = Substitute.For<IDocumentNumberGenerator>();
        var guidGen = Substitute.For<IGuidGenerator>();
        guidGen.Create().Returns(_ => Guid.NewGuid());
        var arService = new AutoRepeatService(arRepo);

        var job = new RecurringPurchaseInvoiceJob(
            arRepo, piRepo, companyRepo, fxService, numberGen, guidGen,
            NullLogger<RecurringPurchaseInvoiceJob>.Instance, arService);

        await job.ExecuteAsync(new RecurringPurchaseInvoiceJobArgs { CompanyId = companyId, AsOfDate = asOf });

        repeat.IsEnabled.ShouldBeFalse();
        repeat.NextScheduleDate.ShouldBe(asOf); // Not advanced
        await arRepo.Received(1).UpdateAsync(repeat, Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await piRepo.DidNotReceive().InsertAsync(Arg.Any<PurchaseInvoice>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StockValuationCorrectionJob_ZeroesBalanceValueOnFullDepletion_AndPropagatesStockEntryTransferRate()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var srcWh = Guid.NewGuid();
        var dstWh = Guid.NewGuid();
        var transferVoucherId = Guid.NewGuid();
        var day1 = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var day2 = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);

        // Source warehouse: +10 @ 50, then full outward transfer -10 (runningQty == 0) via "StockEntry"
        var receiptSle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, srcWh, day1, TimeSpan.FromHours(9), 10m, 50m, 10m, 500m, "PurchaseReceipt", Guid.NewGuid());
        var outwardSle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, srcWh, day2, TimeSpan.FromHours(10), -10m, 20m, 0m, 999m, "StockEntry", transferVoucherId);
        // Destination warehouse: +10 inward leg of same "StockEntry" with stale rate 20 -> must pick up 50 from outward leg
        var inwardSle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, dstWh, day2, TimeSpan.FromHours(10), 10m, 20m, 10m, 200m, "StockEntry", transferVoucherId);

        var repost = new RepostItemValuation(Guid.NewGuid(), companyId, RepostMethod.ItemAndWarehouse, day1, itemId, null);

        var repostRepo = Substitute.For<IRepository<RepostItemValuation, Guid>>();
        repostRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { repost }.AsQueryable()));
        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { receiptSle, outwardSle, inwardSle }.AsQueryable()));
        var glRepost = new GlRepostService(null!, null!, null!, null!, null!, null!);
        var sp = Substitute.For<IServiceProvider>();

        var job = new StockValuationCorrectionJob(repostRepo, sleRepo, glRepost, sp, NullLogger<StockValuationCorrectionJob>.Instance);
        await job.ExecuteAsync(new StockValuationCorrectionJobArgs { CompanyId = companyId });

        // Full depletion on source warehouse must set BalanceValue == 0 and update ValuationRate == 50
        outwardSle.BalanceQuantity.ShouldBe(0m);
        outwardSle.BalanceValue.ShouldBe(0m);
        outwardSle.StockValue.ShouldBe(0m);
        outwardSle.ValuationRate.ShouldBe(50m);

        // Inward leg on destination warehouse must inherit outward rate 50 (not stale 20)
        inwardSle.ValuationRate.ShouldBe(50m);
        inwardSle.BalanceValue.ShouldBe(500m);
        repost.Status.ShouldBe(RepostStatus.Completed);
    }

    [Fact]
    public async Task ProcessPaymentReconciliationJob_FiltersOutstandingByAccountId()
    {
        var companyId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var targetAccountId = Guid.NewGuid();
        var otherAccountId = Guid.NewGuid();
        var foreignInvoiceId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();

        var request = new ProcessPaymentReconciliation(Guid.NewGuid(), companyId, "Customer", partyId, targetAccountId);

        // Only invoice exists on otherAccountId (not targetAccountId) -> target account has 0 outstanding invoices
        var foreignPle = new PaymentLedgerEntry(
            Guid.NewGuid(), companyId, DateTime.UtcNow.Date, otherAccountId,
            "Customer", partyId, "SalesInvoice", foreignInvoiceId, "SalesInvoice", foreignInvoiceId,
            500m, 500m, "MYR");
        var unallocatedPePle = new PaymentLedgerEntry(
            Guid.NewGuid(), companyId, DateTime.UtcNow.Date, targetAccountId,
            "Customer", partyId, "PaymentEntry", paymentId, "PaymentEntry", paymentId,
            -500m, -500m, "MYR");

        var reqRepo = Substitute.For<IRepository<ProcessPaymentReconciliation, Guid>>();
        reqRepo.FindAsync(request.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ProcessPaymentReconciliation?>(request));
        var pleRepo = Substitute.For<IRepository<PaymentLedgerEntry, Guid>>();
        pleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { foreignPle, unallocatedPePle }.AsQueryable()));

        var pleService = new PaymentLedgerService(pleRepo);
        var engine = new PaymentReconciliationEngine(
            pleService, pleRepo,
            Substitute.For<IRepository<SalesInvoice, Guid>>(),
            Substitute.For<IRepository<PurchaseInvoice, Guid>>(),
            Substitute.For<IRepository<PaymentEntry, Guid>>(),
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            Substitute.For<IRepository<FiscalYear, Guid>>(),
            Substitute.For<IRepository<Company, Guid>>());
        var companyRepo = Substitute.For<IRepository<Company, Guid>>();
        var jobManager = Substitute.For<IBackgroundJobManager>();

        var job = new ProcessPaymentReconciliationJob(
            reqRepo, engine, pleService, companyRepo, jobManager, NullLogger<ProcessPaymentReconciliationJob>.Instance);

        await job.ExecuteAsync(new ProcessPaymentReconciliationJobArgs { RequestId = request.Id });

        // Because foreignPle belongs to otherAccountId, targetAccountId has no outstanding invoices -> completes cleanly without reconciling foreign account
        request.Status.ShouldBe(ProcessPaymentReconciliationStatus.Completed);
        await jobManager.DidNotReceive().EnqueueAsync(Arg.Any<ProcessPaymentReconciliationJobArgs>(), Arg.Any<BackgroundJobPriority>(), Arg.Any<TimeSpan?>());
    }
}
