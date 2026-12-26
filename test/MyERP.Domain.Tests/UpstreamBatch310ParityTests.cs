using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Inventory;
using MyERP.Inventory.BackgroundJobs;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.DomainServices;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 310):
/// - PR #64153 (46dc06eebf): JobCard.SetProcessLoss skips booking pending sub-operation qty as process loss
/// - PR #64089 (529d9e56dd): WorkOrderManager.ScaleBomSecondaryItemForWorkOrder scales secondary cost by workOrderQty / bomQty
/// - PR #63123 (8a9b335f3f): WorkOrderManager.CalculatePerMaterialTransferCoveragePendingQty tracks per-material consumption coverage
/// - PR #64152 (b7f50538cf): SubcontractingManager never values rejected Subcontracting Receipt FG qty and recognizes SCR as rejected-warehouse voucher
/// - PR #64038 (2cd0896341 / e91bae192d): RepostItemValuationJob rethrows TimeoutException / OperationCanceledException instead of swallowing
/// </summary>
public class UpstreamBatch310ParityTests
{
    [Fact]
    public void JobCard_SetProcessLoss_PreservesBookedLossWhenSubOperationsArePending()
    {
        var jc = new JobCard(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), forQuantity: 10m, sequenceId: 1);
        jc.Start();
        jc.AddTimeLog(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, completedQty: 4m);
        jc.ProcessLossQty = 1m;
        jc.PendingQty = 0m;

        // Pending sub-operations exist -> preserve existing ProcessLossQty (do not book remaining 6 as process loss)
        JobCard.HasPendingSubOperations(new[] { "Complete", "Pending" }).ShouldBeTrue();
        jc.SetProcessLoss(hasPendingSubOperations: true);
        jc.ProcessLossQty.ShouldBe(1m);

        // Once all sub-operations are Complete -> compute remaining loss normally (10 - 4 - 0 = 6)
        JobCard.HasPendingSubOperations(new[] { "Complete", "Completed" }).ShouldBeFalse();
        jc.SetProcessLoss(hasPendingSubOperations: false);
        jc.ProcessLossQty.ShouldBe(6m);
    }

    [Fact]
    public void WorkOrderManager_ScaleBomSecondaryItemForWorkOrder_ScalesAmountByWorkOrderToBomRatio()
    {
        // BOM qty = 1, secondary item qty = 2 with base_amount = 40; WO qty = 3
        // Expected: qty = 6, amount = 40 * (3 / 1) = 120 (NOT 40 * 6 = 240)
        var (qty, amount) = WorkOrderManager.ScaleBomSecondaryItemForWorkOrder(
            bomSecondaryQty: 2m,
            bomSecondaryBaseAmount: 40m,
            bomQty: 1m,
            workOrderQty: 3m);

        qty.ShouldBe(6m);
        amount.ShouldBe(120m);

        // Fractional BOM scaling: BOM qty = 4, secondary qty = 2, base_amount = 100, WO qty = 3 -> qty = 1.5, amount = 75
        var (fracQty, fracAmount) = WorkOrderManager.ScaleBomSecondaryItemForWorkOrder(2m, 100m, 4m, 3m);
        fracQty.ShouldBe(1.5m);
        fracAmount.ShouldBe(75m);

        // Non-positive BOM or WO qty returns (0, 0)
        WorkOrderManager.ScaleBomSecondaryItemForWorkOrder(2m, 100m, 0m, 3m).ShouldBe((0m, 0m));
        WorkOrderManager.ScaleBomSecondaryItemForWorkOrder(2m, 100m, 4m, 0m).ShouldBe((0m, 0m));
    }

    [Fact]
    public void WorkOrderManager_CalculatePerMaterialTransferCoveragePendingQty_HandlesPartialAndFinalEntries()
    {
        // WO transferred 10, produced 4 (using RM-A only), processLoss 0, next entry fg_completed_qty = 3
        // RM-A consumed_for sum = 4 -> pendingQty = 10 - 4 = 6; min(6, 6) - 3 = 3 > 0 -> denominator = 6
        WorkOrderManager.CalculatePerMaterialTransferCoveragePendingQty(
            transferredQty: 10m,
            producedQty: 4m,
            processLossQty: 0m,
            fgCompletedQty: 3m,
            materialConsumedForSum: 4m).ShouldBe(6m);

        // RM-B was NOT consumed in earlier entry (consumed_for sum = 0) -> pendingQty = 10 - 0 = 10
        // min(6, 10) - 3 = 3 > 0 -> denominator = 10 (proportional to full 10 transferred, not remaining 6)
        WorkOrderManager.CalculatePerMaterialTransferCoveragePendingQty(
            transferredQty: 10m,
            producedQty: 4m,
            processLossQty: 0m,
            fgCompletedQty: 3m,
            materialConsumedForSum: 0m).ShouldBe(10m);

        // Final entry covering all remaining pending qty (fg_completed_qty = 6):
        // min(6, 10) - 6 = 0 <= 0 -> clamps to fgCompletedQty = 6 so all remaining RM-B is consumed
        WorkOrderManager.CalculatePerMaterialTransferCoveragePendingQty(
            transferredQty: 10m,
            producedQty: 4m,
            processLossQty: 0m,
            fgCompletedQty: 6m,
            materialConsumedForSum: 0m).ShouldBe(6m);

        // Process loss deducts from pendingQtyToMfg (10 - 4 - 6 = 0) -> returns null (skip) for non-return
        WorkOrderManager.CalculatePerMaterialTransferCoveragePendingQty(
            transferredQty: 10m,
            producedQty: 4m,
            processLossQty: 6m,
            fgCompletedQty: 2m,
            materialConsumedForSum: 0m).ShouldBeNull();

        // Zero fg_completed_qty skips on non-return
        WorkOrderManager.CalculatePerMaterialTransferCoveragePendingQty(
            transferredQty: 10m,
            producedQty: 4m,
            processLossQty: 0m,
            fgCompletedQty: 0m,
            materialConsumedForSum: 0m).ShouldBeNull();
    }

    [Fact]
    public void SubcontractingManager_RejectedMaterialValuationAndVoucherType_FollowsPR64152()
    {
        // Even when Buying Settings enables valuing rejected material, Subcontracting Receipt is never valued
        SubcontractingManager.IsRejectedMaterialValued("Subcontracting Receipt", false, true).ShouldBeFalse();
        SubcontractingManager.IsRejectedMaterialValued("SubcontractingReceipt", false, true).ShouldBeFalse();

        // In-transit warehouse transfers are never valued as rejected
        SubcontractingManager.IsRejectedMaterialValued("Purchase Receipt", true, true).ShouldBeFalse();

        // Normal Purchase Receipt respects Buying Settings
        SubcontractingManager.IsRejectedMaterialValued("Purchase Receipt", false, true).ShouldBeTrue();
        SubcontractingManager.IsRejectedMaterialValued("Purchase Receipt", false, false).ShouldBeFalse();

        // Rejected-warehouse bundle voucher types include Purchase Receipt, Purchase Invoice, and Subcontracting Receipt
        SubcontractingManager.IsRejectedWarehouseVoucherType("Subcontracting Receipt").ShouldBeTrue();
        SubcontractingManager.IsRejectedWarehouseVoucherType("SubcontractingReceipt").ShouldBeTrue();
        SubcontractingManager.IsRejectedWarehouseVoucherType("Purchase Receipt").ShouldBeTrue();
        SubcontractingManager.IsRejectedWarehouseVoucherType("Purchase Invoice").ShouldBeTrue();
        SubcontractingManager.IsRejectedWarehouseVoucherType("Stock Entry").ShouldBeFalse();
    }

    [Fact]
    public async Task RepostItemValuationJob_RethrowsTimeoutAndKeepsEntryInProgress()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);

        var repost = new RepostItemValuation(
            Guid.NewGuid(), companyId, RepostMethod.ItemAndWarehouse, postingDate, itemId, warehouseId)
        {
            RepostOnlyAccountingLedgers = true,
        };

        var repostRepo = Substitute.For<IRepository<RepostItemValuation, Guid>>();
        repostRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { repost }.AsQueryable()));
        repostRepo.FindAsync(repost.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(repost);

        var pr = new PurchaseReceipt(Guid.NewGuid(), companyId, Guid.NewGuid(), warehouseId, "PR-310-TO", postingDate);
        var sle = new StockLedgerEntry(Guid.NewGuid(), companyId, itemId, warehouseId, postingDate, TimeSpan.Zero, 5m, 10m, 5m, 50m, "PurchaseReceipt", pr.Id);

        var sleRepo = Substitute.For<IRepository<StockLedgerEntry, Guid>>();
        sleRepo.GetListAsync(Arg.Any<Expression<Func<StockLedgerEntry, bool>>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<StockLedgerEntry> { sle }));

        var prRepo = Substitute.For<IRepository<PurchaseReceipt, Guid>>();
        prRepo.FindAsync(pr.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(pr);

        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IRepository<RepostItemValuation, Guid>)).Returns(repostRepo);
        serviceProvider.GetService(typeof(IRepository<PurchaseReceipt, Guid>)).Returns(prRepo);

        var glRepostService = Substitute.ForPartsOf<GlRepostService>(null!, null!, null!, null!, null!, null!);
        glRepostService.RepostForVoucherAsync(
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<IAccountableDocument>())
            .Returns<Task<JournalEntry?>>(_ => Task.FromException<JournalEntry?>(new TimeoutException("Job timed out")));

        var job = new RepostItemValuationJob(
            null!,
            null!,
            glRepostService,
            sleRepo,
            Substitute.For<IRepository<JournalEntry, Guid>>(),
            serviceProvider,
            NullLogger<RepostItemValuationJob>.Instance);

        await Should.ThrowAsync<TimeoutException>(() => job.ExecuteAsync(new RepostItemValuationArgs
        {
            CompanyId = companyId,
            ItemId = itemId,
            WarehouseId = warehouseId,
            FromDate = postingDate,
            RepostId = repost.Id,
        }));

        // Entry stays InProgress (not Failed) so caller stops and worker can resume later
        repost.Status.ShouldBe(RepostStatus.InProgress);
    }
}
