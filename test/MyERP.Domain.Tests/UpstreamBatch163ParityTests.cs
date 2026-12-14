using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 163):
/// - PR #62432 (commit 1a1d836258): JobCardAppService allows saving unstarted draft Job Cards before prior
///   operations begin, while enforcing sequence order on Update with time logs/process loss and AddTimeLog.
/// - PR #67692 (commit 10ac74bd18): SubcontractingReceipt marks receipts with process loss 100% returned
///   once their returnable quantity (ReceivedQty - ProcessLossQty) is returned.
/// - PR #67366 (commit 491d7b9761): SubcontractingOrder pairs FG item rows with service rows by
///   PurchaseOrderItemId instead of positional index for qty sync and row removal.
/// </summary>
public class UpstreamBatch163ParityTests
{
    private static IAbpLazyServiceProvider BuildLazyWithMapper<TEntity, TDto>(TDto mappedDto)
        where TEntity : class
        where TDto : class
    {
        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<TEntity, TDto>(Arg.Any<TEntity>()).Returns(mappedDto);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);
        return lazy;
    }

    // -------------------------------------------------------------------------
    // ERPNext PR #62432: unstarted draft Job Card save vs time log / process loss
    // -------------------------------------------------------------------------

    [Fact]
    public async Task JobCard_UpdateUnstartedDraftBeforePriorOperationBegins_Succeeds_PR62432()
    {
        var companyId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var op1Id = Guid.NewGuid();
        var op2Id = Guid.NewGuid();

        var wo = new WorkOrder(woId, companyId, "WO-62432-1", itemId, bomId, quantity: 5m);
        wo.Submit();

        var jc1 = new JobCard(Guid.NewGuid(), companyId, woId, op1Id, sequenceId: 1, forQuantity: 5m);
        var jc2 = new JobCard(Guid.NewGuid(), companyId, woId, op2Id, sequenceId: 2, forQuantity: 5m);

        var jcRepo = Substitute.For<IRepository<JobCard, Guid>>();
        jcRepo.GetAsync(jc2.Id).Returns(jc2);
        jcRepo.GetQueryableAsync().Returns(new[] { jc1, jc2 }.AsQueryable());
        jcRepo.UpdateAsync(jc2, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(jc2);

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.GetAsync(woId).Returns(wo);

        var settingsRepo = Substitute.For<IRepository<ManufacturingSettings, Guid>>();
        settingsRepo.GetQueryableAsync().Returns(Array.Empty<ManufacturingSettings>().AsQueryable());

        var jobCardManager = new JobCardManager(jcRepo, Substitute.For<IRepository<Workstation, Guid>>());

        var lazy = BuildLazyWithMapper<JobCard, JobCardDto>(new JobCardDto { Id = jc2.Id });
        lazy.LazyGetRequiredService<IRepository<WorkOrder, Guid>>().Returns(woRepo);
        lazy.LazyGetRequiredService<IRepository<ManufacturingSettings, Guid>>().Returns(settingsRepo);
        lazy.LazyGetService<JobCardManager>().Returns(jobCardManager);
        lazy.LazyGetRequiredService<JobCardManager>().Returns(jobCardManager);

        var service = new JobCardAppService(jcRepo) { LazyServiceProvider = lazy };

        // Unstarted draft Job Card at sequence 2 with no time logs or process loss must save freely
        var dto = await service.UpdateAsync(jc2.Id, new CreateJobCardDto
        {
            CompanyId = companyId,
            WorkOrderId = woId,
            OperationId = op2Id,
            SequenceId = 2,
            ForQuantity = 5m,
            PlannedTimeInMins = 45m,
        });

        dto.Id.ShouldBe(jc2.Id);
        jc2.PlannedTimeInMins.ShouldBe(45m);
    }

    [Fact]
    public async Task JobCard_UpdateWithProcessLossBeforePriorOperationCompletes_ThrowsSequenceError_PR62432()
    {
        var companyId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var op1Id = Guid.NewGuid();
        var op2Id = Guid.NewGuid();

        var wo = new WorkOrder(woId, companyId, "WO-62432-2", itemId, bomId, quantity: 5m);
        wo.Submit();

        var jc1 = new JobCard(Guid.NewGuid(), companyId, woId, op1Id, sequenceId: 1, forQuantity: 5m);
        var jc2 = new JobCard(Guid.NewGuid(), companyId, woId, op2Id, sequenceId: 2, forQuantity: 5m)
        {
            ProcessLossQty = 1m
        };

        var jcRepo = Substitute.For<IRepository<JobCard, Guid>>();
        jcRepo.GetAsync(jc2.Id).Returns(jc2);
        jcRepo.GetQueryableAsync().Returns(new[] { jc1, jc2 }.AsQueryable());

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.GetAsync(woId).Returns(wo);

        var jobCardManager = new JobCardManager(jcRepo, Substitute.For<IRepository<Workstation, Guid>>());

        var lazy = BuildLazyWithMapper<JobCard, JobCardDto>(new JobCardDto { Id = jc2.Id });
        lazy.LazyGetRequiredService<IRepository<WorkOrder, Guid>>().Returns(woRepo);
        lazy.LazyGetService<JobCardManager>().Returns(jobCardManager);
        lazy.LazyGetRequiredService<JobCardManager>().Returns(jobCardManager);

        var service = new JobCardAppService(jcRepo) { LazyServiceProvider = lazy };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.UpdateAsync(jc2.Id, new CreateJobCardDto
        {
            CompanyId = companyId,
            WorkOrderId = woId,
            OperationId = op2Id,
            SequenceId = 2,
            ForQuantity = 5m,
            PlannedTimeInMins = 45m,
        }));

        ex.Code.ShouldBe("MyERP:10020");
    }

    [Fact]
    public async Task JobCard_AddTimeLogBeforePriorOperationCompletes_ThrowsSequenceError_PR62432()
    {
        var companyId = Guid.NewGuid();
        var woId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var op1Id = Guid.NewGuid();
        var op2Id = Guid.NewGuid();

        var wo = new WorkOrder(woId, companyId, "WO-62432-3", itemId, bomId, quantity: 5m);
        wo.Submit();

        var jc1 = new JobCard(Guid.NewGuid(), companyId, woId, op1Id, sequenceId: 1, forQuantity: 5m);
        var jc2 = new JobCard(Guid.NewGuid(), companyId, woId, op2Id, sequenceId: 2, forQuantity: 5m);

        var jcRepo = Substitute.For<IRepository<JobCard, Guid>>();
        jcRepo.WithDetailsAsync().Returns(new[] { jc1, jc2 }.AsQueryable());
        jcRepo.GetQueryableAsync().Returns(new[] { jc1, jc2 }.AsQueryable());

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.GetAsync(woId).Returns(wo);

        var jobCardManager = new JobCardManager(jcRepo, Substitute.For<IRepository<Workstation, Guid>>());

        var lazy = BuildLazyWithMapper<JobCard, JobCardDto>(new JobCardDto { Id = jc2.Id });
        lazy.LazyGetRequiredService<IRepository<WorkOrder, Guid>>().Returns(woRepo);
        lazy.LazyGetRequiredService<JobCardManager>().Returns(jobCardManager);

        var service = new JobCardAppService(jcRepo) { LazyServiceProvider = lazy };

        var ex = await Should.ThrowAsync<BusinessException>(() => service.AddTimeLogAsync(jc2.Id, new AddTimeLogDto
        {
            FromTime = new DateTime(2026, 12, 10, 8, 0, 0),
            ToTime = new DateTime(2026, 12, 10, 9, 0, 0),
            CompletedQty = 2m,
        }));

        ex.Code.ShouldBe("MyERP:10020");
    }

    // -------------------------------------------------------------------------
    // ERPNext PR #67692: SubcontractingReceipt PerReturned & IsFullyReturned
    // -------------------------------------------------------------------------

    [Fact]
    public void SubcontractingReceipt_PerReturnedUsesReturnableQtyExcludingProcessLoss_PR67692()
    {
        var companyId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var scoId = Guid.NewGuid();
        var scr = new SubcontractingReceipt(Guid.NewGuid(), companyId, "SCR-67692", new DateTime(2026, 12, 10), supplierId, scoId);

        // Received 10 total (qty 10, process loss 2 -> returnable qty = 8).
        var fgRow = new SubcontractingReceiptItem(Guid.NewGuid(), scr.Id, Guid.NewGuid(), "FG-A", qty: 10m, rate: 50m)
        {
            ProcessLossQty = 2m,
            ReturnedQty = 4m,
        };
        // Secondary item row should not dilute FG return percentage
        var scrapRow = new SubcontractingReceiptItem(Guid.NewGuid(), scr.Id, Guid.NewGuid(), "Scrap-A", qty: 1m, rate: 5m)
        {
            SecondaryItemType = "Scrap",
            ReturnedQty = 0m,
        };
        scr.AddItem(fgRow);
        scr.AddItem(scrapRow);

        // 4 returned out of 8 returnable = 50%
        scr.CalculatePerReturned().ShouldBe(50m);
        scr.IsFullyReturned().ShouldBeFalse();

        // Once all 8 returnable units are returned, receipt reaches 100% and is marked fully returned
        fgRow.ReturnedQty = 8m;
        scr.CalculatePerReturned().ShouldBe(100m);
        scr.IsFullyReturned().ShouldBeTrue();
    }

    [Fact]
    public void SubcontractingReceipt_PerReturnedHandlesZeroReturnableQtySafely_PR67692()
    {
        var rows = new[]
        {
            (ReceivedQty: 5m, ProcessLossQty: 5m, ReturnedQty: 0m),
        };

        SubcontractingReceipt.CalculatePerReturned(rows).ShouldBe(0m);
        SubcontractingReceipt.IsFullyReturned(rows).ShouldBeFalse();
    }

    // -------------------------------------------------------------------------
    // ERPNext PR #67366: pair SCO item with service row by PurchaseOrderItemId
    // -------------------------------------------------------------------------

    [Fact]
    public void SubcontractingOrder_SyncsAndRemovesServiceRowByPurchaseOrderItemIdNotIndex_PR67366()
    {
        var poItem1 = Guid.NewGuid();
        var poItem2 = Guid.NewGuid();
        var poItem3 = Guid.NewGuid();

        // Service rows intentionally in different order than FG item rows
        var serviceRows = new List<SubcontractingServiceRowSpec>
        {
            new(Guid.NewGuid(), poItem2, Qty: 20m, ConversionFactor: 2m),
            new(Guid.NewGuid(), poItem1, Qty: 5m, ConversionFactor: 1.5m),
        };

        // Sync FG qty for poItem1 -> updates index 1 (matching poItem1), leaves index 0 untouched
        var synced = SubcontractingOrder.SyncServiceItemQuantityByPurchaseOrderItem(serviceRows, poItem1, finishedGoodQty: 8m);
        synced[0].PurchaseOrderItemId.ShouldBe(poItem2);
        synced[0].Qty.ShouldBe(20m);
        synced[1].PurchaseOrderItemId.ShouldBe(poItem1);
        synced[1].Qty.ShouldBe(12m);

        // Missing service row is a safe no-op
        var unchanged = SubcontractingOrder.SyncServiceItemQuantityByPurchaseOrderItem(synced, poItem3, finishedGoodQty: 4m);
        unchanged.ShouldBe(synced);

        // Removing poItem1 drops ONLY poItem1's service row (index 1), keeping poItem2
        var afterRemove = SubcontractingOrder.RemoveServiceItemByPurchaseOrderItem(synced, poItem1);
        afterRemove.Count.ShouldBe(1);
        afterRemove[0].PurchaseOrderItemId.ShouldBe(poItem2);

        // Removing an unmatched PO item row leaves remaining rows intact
        var afterMissingRemove = SubcontractingOrder.RemoveServiceItemByPurchaseOrderItem(afterRemove, poItem3);
        afterMissingRemove.Count.ShouldBe(1);
        afterMissingRemove[0].PurchaseOrderItemId.ShouldBe(poItem2);
    }
}
