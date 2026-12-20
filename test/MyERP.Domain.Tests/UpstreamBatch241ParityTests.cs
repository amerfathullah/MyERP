using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Tax.DomainServices;
using NSubstitute;
using Shouldly;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Repositories;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch241ParityTests
{
    [Fact]
    public void StockReconciliation_SpecificSerialBatchCount_MovesStockAndZeroesOutOfStockCurrentQty_Commits0a1ef04d_784d4d50_3da80421()
    {
        var bundleId = Guid.NewGuid();

        // Specific serial/batch count: bundle present and reconcile_all_serial_batch = false
        StockReconciliation.IsSpecificSerialBatchCount(bundleId, reconcileAllSerialBatch: false).ShouldBeTrue();
        StockReconciliation.IsSpecificSerialBatchCount(bundleId, reconcileAllSerialBatch: true).ShouldBeFalse();
        StockReconciliation.IsSpecificSerialBatchCount(null, reconcileAllSerialBatch: false).ShouldBeFalse();

        // Commit 0a1ef04d18: item without serial-no-wise valuation (skipSerialBatchValuation=true)
        // must post a specific serial/batch count as a movement (false), NOT a full-warehouse balance snapshot
        StockReconciliation.ShouldPostAsBalanceSnapshot(
            hasBatchNo: false,
            batchId: null,
            serialNoId: null,
            hasInventoryDimensions: false,
            hasSerialNo: true,
            skipSerialBatchValuation: true,
            serialAndBatchBundleId: bundleId,
            reconcileAllSerialBatch: false).ShouldBeFalse();

        // Reconciling all serial nos without serial-no-wise valuation still posts as balance snapshot
        StockReconciliation.ShouldPostAsBalanceSnapshot(
            hasBatchNo: false,
            batchId: null,
            serialNoId: null,
            hasInventoryDimensions: false,
            hasSerialNo: true,
            skipSerialBatchValuation: true,
            serialAndBatchBundleId: bundleId,
            reconcileAllSerialBatch: true).ShouldBeTrue();

        // Non-serial, non-batch, non-dimension item posts as balance snapshot
        StockReconciliation.ShouldPostAsBalanceSnapshot(
            hasBatchNo: false,
            batchId: null,
            serialNoId: null,
            hasInventoryDimensions: false,
            hasSerialNo: false,
            skipSerialBatchValuation: false,
            serialAndBatchBundleId: null,
            reconcileAllSerialBatch: false).ShouldBeTrue();

        // Commit 784d4d50ea: selected serial/batch not in stock -> current qty & valuation rate are 0
        var outOfStock = StockReconciliation.ResolveSpecificSerialBatchCurrentStock(
            serialAndBatchBundleId: bundleId,
            reconcileAllSerialBatch: false,
            hasMatchingInStockSle: false,
            previousSleQty: 15m,
            previousSleRate: 42m);
        outOfStock.ShouldBe((0m, 0m));

        // When reconciling all serial/batch (or no specific bundle), falls back to previous SLE
        var fallback = StockReconciliation.ResolveSpecificSerialBatchCurrentStock(
            serialAndBatchBundleId: bundleId,
            reconcileAllSerialBatch: true,
            hasMatchingInStockSle: false,
            previousSleQty: 15m,
            previousSleRate: 42m);
        fallback.ShouldBe((15m, 42m));

        // Commit 3da8042164: pooled item replaying Stock Reconciliation uses reconciled row rate
        StockReconciliation.ResolveExpectedValuationIncomingRate(
            valuesEverythingInPool: true,
            isStockReconciliation: true,
            sleIncomingRate: 10m,
            reconciledRowValuationRate: 18.5m).ShouldBe(18.5m);
        StockReconciliation.ResolveExpectedValuationIncomingRate(
            valuesEverythingInPool: false,
            isStockReconciliation: true,
            sleIncomingRate: 10m,
            reconciledRowValuationRate: 18.5m).ShouldBe(10m);
    }

    [Fact]
    public void TaxesAndTotalsService_ClearsStaleCashDiscountAndAllocatesAdvancesBeforeTotals_Commits82721335_6457ef26()
    {
        // Commit 82721335e0: cash/non-trade discount flag only survives when discount is on Grand Total
        TaxesAndTotalsService.ResolveEffectiveCashOrNonTradeDiscount("Grand Total", true).ShouldBeTrue();
        TaxesAndTotalsService.ResolveEffectiveCashOrNonTradeDiscount("Net Total", true).ShouldBeFalse();
        TaxesAndTotalsService.ResolveEffectiveCashOrNonTradeDiscount(null, true).ShouldBeFalse();
        TaxesAndTotalsService.ResolveEffectiveCashOrNonTradeDiscount("Grand Total", false).ShouldBeFalse();

        // Commit 6457ef26a3: should_allocate_advances gate
        TaxesAndTotalsService.ShouldAutoAllocateAdvances("SalesInvoice", true, isPos: false, isPaid: false).ShouldBeTrue();
        TaxesAndTotalsService.ShouldAutoAllocateAdvances("SalesInvoice", true, isPos: true, isPaid: false).ShouldBeFalse();
        TaxesAndTotalsService.ShouldAutoAllocateAdvances("PurchaseInvoice", true, isPos: false, isPaid: false).ShouldBeTrue();
        TaxesAndTotalsService.ShouldAutoAllocateAdvances("PurchaseInvoice", true, isPos: false, isPaid: true).ShouldBeFalse();
        TaxesAndTotalsService.ShouldAutoAllocateAdvances("SalesOrder", true, isPos: false, isPaid: false).ShouldBeFalse();

        // Commit 6457ef26a3: clear -> calculate -> allocate -> recalculate when advances allocated
        var steps = new List<string>();
        TaxesAndTotalsService.CalculateTotalsWithAdvances(
            shouldAllocateAdvances: true,
            clearAdvances: () => steps.Add("clear"),
            calculateTotals: () => steps.Add("calc"),
            allocateAdvances: () =>
            {
                steps.Add("allocate");
                return true;
            });
        steps.ShouldBe(new[] { "clear", "calc", "allocate", "calc" });

        // When no advances were allocated, do not run redundant second calculation
        var noAdvanceSteps = new List<string>();
        TaxesAndTotalsService.CalculateTotalsWithAdvances(
            shouldAllocateAdvances: true,
            clearAdvances: () => noAdvanceSteps.Add("clear"),
            calculateTotals: () => noAdvanceSteps.Add("calc"),
            allocateAdvances: () =>
            {
                noAdvanceSteps.Add("allocate");
                return false;
            });
        noAdvanceSteps.ShouldBe(new[] { "clear", "calc", "allocate" });
    }

    [Fact]
    public async Task JobCardAppService_GetAsync_PopulatesProductionItemIdFromWorkOrder_Commit5929c470()
    {
        var companyId = Guid.NewGuid();
        var workOrderId = Guid.NewGuid();
        var productionItemId = Guid.NewGuid();
        var semiFgItemId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var jcId = Guid.NewGuid();

        var wo = new WorkOrder(workOrderId, companyId, "WO-241", productionItemId, Guid.NewGuid(), 10m);
        var jc = new JobCard(jcId, companyId, workOrderId, operationId, 10m, 1)
        {
            FinishedGoodItemId = semiFgItemId,
        };

        var jcRepo = Substitute.For<IRepository<JobCard, Guid>>();
        jcRepo.WithDetailsAsync().Returns(_ => Task.FromResult(new[] { jc }.AsQueryable()));
        jcRepo.GetQueryableAsync().Returns(_ => Task.FromResult(new[] { jc }.AsQueryable()));

        var woRepo = Substitute.For<IRepository<WorkOrder, Guid>>();
        woRepo.FindAsync(workOrderId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(wo);

        var wsRepo = Substitute.For<IRepository<Workstation, Guid>>();
        var manager = new JobCardManager(jcRepo, wsRepo);

        var mapper = Substitute.For<IObjectMapper>();
        mapper.Map<JobCard, JobCardDto>(jc).Returns(new JobCardDto
        {
            Id = jc.Id,
            WorkOrderId = jc.WorkOrderId,
            FinishedGoodItemId = jc.FinishedGoodItemId,
        });

        var lazy = Substitute.For<IAbpLazyServiceProvider>();
        lazy.LazyGetRequiredService<JobCardManager>().Returns(manager);
        lazy.LazyGetService<IRepository<WorkOrder, Guid>>().Returns(woRepo);
        lazy.LazyGetRequiredService<IObjectMapper>().Returns(mapper);
        lazy.LazyGetService<IObjectMapper>(Arg.Any<Func<IServiceProvider, object>>()).Returns(mapper);

        var svc = new JobCardAppService(jcRepo) { LazyServiceProvider = lazy };

        var dto = await svc.GetAsync(jcId);

        dto.ProductionItemId.ShouldBe(productionItemId);
        dto.FinishedGoodItemId.ShouldBe(semiFgItemId);
        jc.ResolveProducedItemId(dto.ProductionItemId!.Value).ShouldBe(semiFgItemId);
    }
}
