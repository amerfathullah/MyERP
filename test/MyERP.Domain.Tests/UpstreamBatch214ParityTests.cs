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
using MyERP.Inventory;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 214):
/// - RepostAccountingLedgerJob supports Submitted/Closed PurchaseReceipt and DeliveryNote vouchers
/// - RepostItemValuationJob scopes advisory lock and GL repost SLE query by CompanyId and excludes cancelled SLEs
/// - StockLedgerAuditJob loads Item.ValuationMethod and deserializes StockQueue so FIFO queue corruption is caught
/// </summary>
public class UpstreamBatch214ParityTests
{
    [Fact]
    public async Task RepostAccountingLedgerJob_RepostsSubmittedPurchaseReceiptAndDeliveryNote()
    {
        var companyId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);

        var pr = new PurchaseReceipt(Guid.NewGuid(), companyId, supplierId, warehouseId, "PR-214-001", postingDate);
        pr.AddItem(itemId, "Widget", 5m, 10m, 0m);
        pr.Submit();

        var dn = new DeliveryNote(Guid.NewGuid(), companyId, customerId, warehouseId, "DN-214-001", postingDate);
        dn.AddItem(itemId, "Widget", 2m, 15m, 0m);
        dn.Submit();

        var repost = new RepostAccountingLedger(Guid.NewGuid(), companyId);
        repost.SetVouchers(new[]
        {
            new RepostAccountingLedgerVoucher(Guid.NewGuid(), repost.Id, "PurchaseReceipt", pr.Id, pr.ReceiptNumber),
            new RepostAccountingLedgerVoucher(Guid.NewGuid(), repost.Id, "DeliveryNote", dn.Id, dn.DeliveryNumber),
        });
        repost.Submit();

        var repostRepo = Substitute.For<IRepository<RepostAccountingLedger, Guid>>();
        repostRepo.WithDetailsAsync(Arg.Any<Expression<Func<RepostAccountingLedger, object>>[]>())
            .Returns(Task.FromResult(new[] { repost }.AsQueryable()));

        var siRepo = Substitute.For<IRepository<SalesInvoice, Guid>>();
        var piRepo = Substitute.For<IRepository<PurchaseInvoice, Guid>>();
        var seRepo = Substitute.For<IRepository<StockEntry, Guid>>();

        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.FindAsync(pr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pr);

        var dnRepo = Substitute.For<IRepository<DeliveryNote, Guid>>();
        dnRepo.FindAsync(dn.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(dn);

        var glService = Substitute.ForPartsOf<GlRepostService>(
            null!, null!, null!, null!, null!, null!);
        var fakeJe = new JournalEntry(Guid.NewGuid(), companyId, Guid.NewGuid(), postingDate);
        glService.RepostForVoucherAsync(
                companyId,
                Arg.Any<string>(),
                Arg.Any<Guid>(),
                Arg.Any<IAccountableDocument>())
            .Returns(Task.FromResult<JournalEntry?>(fakeJe));

        var job = new RepostAccountingLedgerJob(
            repostRepo,
            siRepo,
            piRepo,
            seRepo,
            prRepo,
            dnRepo,
            glService,
            NullLogger<RepostAccountingLedgerJob>.Instance);

        await job.ExecuteAsync(new RepostAccountingLedgerJobArgs { RepostId = repost.Id });

        repost.Status.ShouldBe(RepostAccountingLedgerStatus.Completed);
        repost.Vouchers.All(v => v.Status == RepostVoucherStatus.Reposted).ShouldBeTrue();
        await prRepo.Received(1).UpdateAsync(pr, autoSave: true, Arg.Any<CancellationToken>());
        await dnRepo.Received(1).UpdateAsync(dn, autoSave: true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RepostItemValuationJob_ScopesAdvisoryLockAndGlRepostByCompanyAndExcludesCancelledSles()
    {
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var fromDate = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var postingDate = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

        // Active InProgress repost in Company B must NOT block Company A's repost
        var foreignActiveRepost = new RepostItemValuation(
            Guid.NewGuid(), companyB, RepostMethod.ItemAndWarehouse, fromDate, itemId, warehouseId);
        foreignActiveRepost.StartProcessing();

        var targetRepost = new RepostItemValuation(
            Guid.NewGuid(), companyA, RepostMethod.ItemAndWarehouse, fromDate, itemId, warehouseId)
        {
            RepostOnlyAccountingLedgers = true,
        };

        var repostRepo = Substitute.For<IRepository<RepostItemValuation, Guid>>();
        repostRepo.GetQueryableAsync()
            .Returns(Task.FromResult(new[] { foreignActiveRepost, targetRepost }.AsQueryable()));
        repostRepo.FindAsync(targetRepost.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(targetRepost);

        var activePr = new PurchaseReceipt(Guid.NewGuid(), companyA, Guid.NewGuid(), warehouseId, "PR-A-001", postingDate);
        var cancelledPr = new PurchaseReceipt(Guid.NewGuid(), companyA, Guid.NewGuid(), warehouseId, "PR-A-CANC", postingDate);
        var foreignPr = new PurchaseReceipt(Guid.NewGuid(), companyB, Guid.NewGuid(), warehouseId, "PR-B-001", postingDate);

        var allSles = new List<StockLedgerEntry>
        {
            new StockLedgerEntry(Guid.NewGuid(), companyA, itemId, warehouseId, postingDate, TimeSpan.Zero, 5m, 10m, 5m, 50m, "PurchaseReceipt", activePr.Id),
            new StockLedgerEntry(Guid.NewGuid(), companyA, itemId, warehouseId, postingDate, TimeSpan.FromMinutes(1), 3m, 10m, 8m, 80m, "PurchaseReceipt", cancelledPr.Id)
            {
                IsCancelled = true,
            },
            new StockLedgerEntry(Guid.NewGuid(), companyB, itemId, warehouseId, postingDate, TimeSpan.FromMinutes(2), 4m, 10m, 4m, 40m, "PurchaseReceipt", foreignPr.Id),
        };

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetListAsync(Arg.Any<Expression<Func<StockLedgerEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var predicate = ci.ArgAt<Expression<Func<StockLedgerEntry, bool>>>(0).Compile();
                return Task.FromResult(allSles.Where(predicate).ToList());
            });

        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.FindAsync(activePr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(activePr);
        prRepo.FindAsync(cancelledPr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cancelledPr);
        prRepo.FindAsync(foreignPr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(foreignPr);

        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IRepository<RepostItemValuation, Guid>)).Returns(repostRepo);
        serviceProvider.GetService(typeof(IRepository<PurchaseReceipt, Guid>)).Returns(prRepo);

        var glRepostService = Substitute.ForPartsOf<GlRepostService>(
            null!, null!, null!, null!, null!, null!);
        var fakeJe = new JournalEntry(Guid.NewGuid(), companyA, Guid.NewGuid(), postingDate);
        glRepostService.RepostForVoucherAsync(
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<IAccountableDocument>())
            .Returns(Task.FromResult<JournalEntry?>(fakeJe));

        var job = new RepostItemValuationJob(
            null!,
            null!,
            glRepostService,
            sleRepo,
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            serviceProvider,
            NullLogger<RepostItemValuationJob>.Instance);

        await job.ExecuteAsync(new RepostItemValuationArgs
        {
            CompanyId = companyA,
            ItemId = itemId,
            WarehouseId = warehouseId,
            FromDate = fromDate,
            RepostId = targetRepost.Id,
        });

        targetRepost.Status.ShouldBe(RepostStatus.Completed);
        await glRepostService.Received(1).RepostForVoucherAsync(companyA, "PurchaseReceipt", activePr.Id, activePr);
        await glRepostService.DidNotReceive().RepostForVoucherAsync(Arg.Any<Guid>(), "PurchaseReceipt", cancelledPr.Id, Arg.Any<IAccountableDocument>());
        await glRepostService.DidNotReceive().RepostForVoucherAsync(Arg.Any<Guid>(), "PurchaseReceipt", foreignPr.Id, Arg.Any<IAccountableDocument>());
    }

    [Fact]
    public async Task StockLedgerAuditJob_AuditsFifoQueueWhenItemUsesFifoValuation()
    {
        var companyId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var fifoItemId = Guid.NewGuid();
        var maItemId = Guid.NewGuid();
        var fyStart = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var fyEnd = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var postingDate = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        var fy = new FiscalYear(Guid.NewGuid(), companyId, "FY 2026", fyStart, fyEnd);

        var fifoItem = new Item(fifoItemId, companyId, "FIFO-ITEM", "FIFO Item", ItemType.Goods)
        {
            ValuationMethod = ValuationMethod.FIFO,
        };
        var maItem = new Item(maItemId, companyId, "MA-ITEM", "MA Item", ItemType.Goods)
        {
            ValuationMethod = ValuationMethod.WeightedAverage,
        };

        // Both SLEs have internally consistent qty/value/rate (5 * 10 = 50),
        // but StockQueue is corrupted ([[5, 12]] => value 60 != 50).
        // Only the FIFO item should be flagged and queued for reposting.
        var fifoSle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, fifoItemId, warehouseId,
            postingDate, TimeSpan.FromHours(9), 5m, 10m, 5m, 50m, "PurchaseReceipt", Guid.NewGuid())
        {
            StockQueue = "[[5, 12]]",
        };
        var maSle = new StockLedgerEntry(
            Guid.NewGuid(), companyId, maItemId, warehouseId,
            postingDate, TimeSpan.FromHours(9), 5m, 10m, 5m, 50m, "PurchaseReceipt", Guid.NewGuid())
        {
            StockQueue = "[[5, 12]]",
        };

        var fyRepo = Substitute.For<IRepository<FiscalYear, Guid>>();
        fyRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fy }.AsQueryable()));

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fifoSle, maSle }.AsQueryable()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { fifoItem, maItem }.AsQueryable()));

        var insertedReposts = new List<RepostItemValuation>();
        var repostRepo = Substitute.For<IRepository<RepostItemValuation, Guid>>();
        repostRepo.GetQueryableAsync().Returns(Task.FromResult(Array.Empty<RepostItemValuation>().AsQueryable()));
        repostRepo.InsertAsync(Arg.Any<RepostItemValuation>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var entity = ci.ArgAt<RepostItemValuation>(0);
                insertedReposts.Add(entity);
                return Task.FromResult(entity);
            });

        var job = new StockLedgerAuditJob(
            sleRepo,
            repostRepo,
            fyRepo,
            itemRepo,
            NullLogger<StockLedgerAuditJob>.Instance);

        await job.ExecuteAsync(new StockLedgerAuditJobArgs
        {
            CompanyId = companyId,
            AsOfDate = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
        });

        insertedReposts.Count.ShouldBe(1);
        insertedReposts[0].ItemId.ShouldBe(fifoItemId);
        insertedReposts[0].WarehouseId.ShouldBe(warehouseId);
    }
}
