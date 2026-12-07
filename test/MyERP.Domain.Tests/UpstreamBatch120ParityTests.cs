using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Core.DomainServices;
using MyERP.Inventory;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

public class UpstreamBatch120ParityTests
{
    [Fact]
    public void QualityInspection_ResolveBatchTargetRow_PrefersBatchThenBundleThenRejectedThenUnbatched_PR70735()
    {
        var rowOtherBatch = Guid.NewGuid();
        var rowUnbatched = Guid.NewGuid();
        var rowBundleBatch = Guid.NewGuid();
        var rowRejectedBatch = Guid.NewGuid();

        // Case 1: Bundle row matching BATCH-A wins over earlier unbatched row; row with BATCH-B is excluded.
        var rowsWithBundle = new[]
        {
            new QualityInspectionCandidateRow(rowOtherBatch, RowIdx: 1, RowBatchNo: "BATCH-B", AcceptedQty: 5m),
            new QualityInspectionCandidateRow(rowUnbatched, RowIdx: 2, RowBatchNo: null, AcceptedQty: 5m),
            new QualityInspectionCandidateRow(rowBundleBatch, RowIdx: 3, RowBatchNo: null, AcceptedQty: 5m, BundleBatchNumbers: new[] { "BATCH-A" }),
        };
        QualityInspectionEnforcementService.ResolveBatchQualityInspectionTargetRow("BATCH-A", rowsWithBundle)
            .ShouldBe(rowBundleBatch);

        // Case 2: No row carries BATCH-A -> links to unbatched row, never to BATCH-B row.
        var rowsUnbatchedOnly = new[]
        {
            new QualityInspectionCandidateRow(rowOtherBatch, RowIdx: 1, RowBatchNo: "BATCH-B", AcceptedQty: 5m),
            new QualityInspectionCandidateRow(rowUnbatched, RowIdx: 2, RowBatchNo: null, AcceptedQty: 5m),
        };
        QualityInspectionEnforcementService.ResolveBatchQualityInspectionTargetRow("BATCH-A", rowsUnbatchedOnly)
            .ShouldBe(rowUnbatched);

        // Case 3: Fully rejected row (AcceptedQty == 0) holding BATCH-A in its rejected bundle matches BATCH-A,
        // and is NOT treated as an unbatched row for BATCH-C.
        var rowsFullyRejected = new[]
        {
            new QualityInspectionCandidateRow(rowRejectedBatch, RowIdx: 1, RowBatchNo: null, AcceptedQty: 0m, RejectedBundleBatchNumbers: new[] { "BATCH-A" }),
        };
        QualityInspectionEnforcementService.ResolveBatchQualityInspectionTargetRow("BATCH-A", rowsFullyRejected)
            .ShouldBe(rowRejectedBatch);
        QualityInspectionEnforcementService.ResolveBatchQualityInspectionTargetRow("BATCH-C", rowsFullyRejected)
            .ShouldBeNull();
    }

    [Fact]
    public void PurchaseInvoice_ComputeDefaultPaidAmountInInvoiceCurrency_ConvertsFromPartyAccountCurrency_PR70449()
    {
        // Foreign invoice (USD) with company-currency (MYR) payable account, conversion rate 4.50 MYR/USD:
        // Outstanding 450 MYR -> PaidAmount 100 USD, BasePaidAmount 450 MYR, RemainingOutstanding 0 MYR.
        var fx = PurchaseInvoice.ComputeDefaultPaidAmountInInvoiceCurrency(
            outstandingAmount: 450m,
            partyAccountCurrency: "MYR",
            invoiceCurrency: "USD",
            conversionRate: 4.50m);

        fx.PaidAmount.ShouldBe(100m);
        fx.BasePaidAmount.ShouldBe(450m);
        fx.RemainingOutstanding.ShouldBe(0m);

        // Same-currency payable account (USD) and USD invoice:
        // Outstanding 100 USD -> PaidAmount 100 USD, BasePaidAmount 450 MYR, RemainingOutstanding 0 USD.
        var same = PurchaseInvoice.ComputeDefaultPaidAmountInInvoiceCurrency(
            outstandingAmount: 100m,
            partyAccountCurrency: "USD",
            invoiceCurrency: "USD",
            conversionRate: 4.50m);

        same.PaidAmount.ShouldBe(100m);
        same.BasePaidAmount.ShouldBe(450m);
        same.RemainingOutstanding.ShouldBe(0m);
    }

    [Fact]
    public void JobCardManager_OrderShopFloorJobCards_PlacesUnscheduledCardsFirst_PR71053()
    {
        var companyId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var opId = Guid.NewGuid();

        var scheduledLate = new JobCard(Guid.NewGuid(), companyId, woId, opId, 10m, sequenceId: 10)
        {
            StartedAt = new DateTime(2026, 12, 10, 9, 0, 0),
        };
        var unscheduled = new JobCard(Guid.NewGuid(), companyId, woId, opId, 10m, sequenceId: 20)
        {
            StartedAt = null,
        };
        var scheduledEarly = new JobCard(Guid.NewGuid(), companyId, woId, opId, 10m, sequenceId: 30)
        {
            StartedAt = new DateTime(2026, 12, 8, 9, 0, 0),
        };

        // Workstation mode: unscheduled first, then earliest StartedAt
        var workstationOrdered = JobCardManager.OrderShopFloorJobCards(
            new[] { scheduledLate, scheduledEarly, unscheduled }, workOrderMode: false);
        workstationOrdered.Select(c => c.Id).ShouldBe(new[] { unscheduled.Id, scheduledEarly.Id, scheduledLate.Id });

        // Work Order mode: SequenceId ascending first, unscheduled first within same sequence
        var sameSeqScheduled = new JobCard(Guid.NewGuid(), companyId, woId, opId, 5m, sequenceId: 10)
        {
            StartedAt = new DateTime(2026, 12, 9, 8, 0, 0),
        };
        var sameSeqUnscheduled = new JobCard(Guid.NewGuid(), companyId, woId, opId, 5m, sequenceId: 10)
        {
            StartedAt = null,
        };
        var woOrdered = JobCardManager.OrderShopFloorJobCards(
            new[] { scheduledLate, sameSeqScheduled, unscheduled, sameSeqUnscheduled }, workOrderMode: true);
        woOrdered.Select(c => c.Id).ShouldBe(new[]
        {
            sameSeqUnscheduled.Id,
            sameSeqScheduled.Id,
            scheduledLate.Id,
            unscheduled.Id,
        });
    }

    [Fact]
    public async Task Manufacturing_GetProductionSchedule_ListsUndatedWorkOrdersFirst_PR71053()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var bomId = Guid.NewGuid();

        var datedLate = new WorkOrder(Guid.NewGuid(), companyId, "WO-LATE", itemId, bomId, 5m)
        {
            WipWarehouseId = Guid.NewGuid(),
            FgWarehouseId = Guid.NewGuid(),
        };
        datedLate.SetPlannedDates(new DateTime(2026, 12, 12), null);
        datedLate.Submit();

        var undated = new WorkOrder(Guid.NewGuid(), companyId, "WO-UNDATED", itemId, bomId, 5m)
        {
            WipWarehouseId = Guid.NewGuid(),
            FgWarehouseId = Guid.NewGuid(),
        };
        undated.Submit();

        var datedEarly = new WorkOrder(Guid.NewGuid(), companyId, "WO-EARLY", itemId, bomId, 5m)
        {
            WipWarehouseId = Guid.NewGuid(),
            FgWarehouseId = Guid.NewGuid(),
        };
        datedEarly.SetPlannedDates(new DateTime(2026, 12, 8), null);
        datedEarly.Submit();

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.GetQueryableAsync().Returns(Task.FromResult(new[] { datedLate, undated, datedEarly }.AsQueryable()));

        var itemRepo = Substitute.For<IRepository<Item, Guid>>();
        itemRepo.GetQueryableAsync().Returns(Task.FromResult(new[]
        {
            new Item(itemId, companyId, "FG-120", "Widget", ItemType.Goods)
        }.AsQueryable()));

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<IRepository<Item, Guid>>().Returns(itemRepo);

        var svc = new ManufacturingAppService(
            Substitute.For<IRepository<BillOfMaterials, Guid>>(),
            woRepo,
            Substitute.For<IRepository<MaterialRequest, Guid>>(),
            Substitute.For<IDocumentNumberGenerator>(),
            null!,
            null!)
        { LazyServiceProvider = lazy };

        var schedule = await svc.GetProductionScheduleAsync(companyId);
        schedule.Items.Select(i => i.WorkOrderNumber).ShouldBe(new[] { "WO-UNDATED", "WO-EARLY", "WO-LATE" });
    }
}
