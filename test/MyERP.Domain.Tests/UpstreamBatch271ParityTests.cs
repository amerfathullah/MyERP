using System;
using MyERP.Inventory;
using MyERP.Manufacturing.DomainServices;
using MyERP.Purchasing.DomainServices;
using MyERP.Tax.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 271 upstream ERPNext fixes:
/// - PR #67363 (subcontracting_controller.py &amp; subcontracting_order.py): cost Subcontracting Order raw materials in company currency &amp; stock UOM
/// - PR #67349 (work_order.py): include Material Consumption for Manufacture entries when building BOM from Work Order
/// - PR #67157 (manufacturing/scheduling/loaders.py): free schedule block only once every Work Order's Job Cards cover its qty net of upstream loss
/// - PR #66913 (controllers/taxes_and_totals.py): trust only server-side merge-log consolidation flag in totals
/// </summary>
public class UpstreamBatch271ParityTests
{
    #region PR #67363 — Subcontracting Order Raw Material Costing in Company Currency & Stock UOM

    [Fact]
    public void Subcontracting_CostsRawMaterialsInCompanyCurrencyAndStockUom_PR67363()
    {
        // BOM Item base_rate = 44.00 MYR per Box (conversion_factor = 10 Nos/Box) -> 4.40 MYR per Nos
        SubcontractingManager.CalculateBomItemRateInCompanyCurrencyAndStockUom(
            bomItemBaseRate: 44m,
            conversionFactor: 10m,
            precision: 4).ShouldBe(4.4m);

        // RM cost per FG unit uses base_rate * qty in company currency divided by BOM quantity
        SubcontractingManager.CalculateSubcontractOrderRmCostPerQty(
            bomQuantity: 2m,
            bomItems: new[] { (BaseRate: 25m, Qty: 4m), (BaseRate: 10m, Qty: 5m) },
            precision: 4).ShouldBe(75m);

        SubcontractingManager.CalculateSubcontractOrderRmCostPerQty(
            bomQuantity: 0m,
            bomItems: new[] { (BaseRate: 25m, Qty: 4m) }).ShouldBe(0m);
    }

    #endregion

    #region PR #67349 — Include Material Consumption in BOM Built From Work Order

    [Fact]
    public void WorkOrder_IncludesMaterialConsumptionInBomFromWorkOrder_PR67349()
    {
        WorkOrderManager.IsConsumedMaterialStockEntryForBomFromWorkOrder(
            StockEntryType.Manufacture, isSubmitted: true, targetWarehouseId: null).ShouldBeTrue();
        WorkOrderManager.IsConsumedMaterialStockEntryForBomFromWorkOrder(
            StockEntryType.MaterialConsumptionForManufacture, isSubmitted: true, targetWarehouseId: null).ShouldBeTrue();

        // Finished good rows (with target warehouse), drafts, and Material Transfer rows are excluded
        WorkOrderManager.IsConsumedMaterialStockEntryForBomFromWorkOrder(
            StockEntryType.Manufacture, isSubmitted: true, targetWarehouseId: Guid.NewGuid()).ShouldBeFalse();
        WorkOrderManager.IsConsumedMaterialStockEntryForBomFromWorkOrder(
            StockEntryType.MaterialConsumptionForManufacture, isSubmitted: false, targetWarehouseId: null).ShouldBeFalse();
        WorkOrderManager.IsConsumedMaterialStockEntryForBomFromWorkOrder(
            StockEntryType.MaterialTransferForManufacture, isSubmitted: true, targetWarehouseId: null).ShouldBeFalse();
    }

    #endregion

    #region PR #67157 — Free Schedule Block Once Job Cards Cover Qty Net of Upstream Loss

    [Fact]
    public void WorkOrder_GetCoveredPlanRowOperations_NetsUpstreamLossPerWorkOrder_PR67157()
    {
        var planId = Guid.NewGuid();
        var planRow1 = Guid.NewGuid();
        var planRow2 = Guid.NewGuid();
        var opId = Guid.NewGuid();
        var wo1 = Guid.NewGuid();
        var wo2 = Guid.NewGuid();
        var wo3 = Guid.NewGuid();

        var covered = WorkOrderManager.GetCoveredPlanRowOperations(new[]
        {
            // Plan row 1: WO1 requires 10 - 2 upstream loss = 8, Job Card covers 8 -> covered!
            new PlanWorkOrderOperationCoverage(planId, planRow1, opId, wo1, OperationQty: 10m, UpstreamProcessLoss: 2m, CarriedJobCardQty: 8m),

            // Plan row 2 has two WOs: WO2 over-covered (12 vs 10), WO3 short (4 vs 6) -> NOT covered!
            new PlanWorkOrderOperationCoverage(planId, planRow2, opId, wo2, OperationQty: 10m, UpstreamProcessLoss: 0m, CarriedJobCardQty: 12m),
            new PlanWorkOrderOperationCoverage(planId, planRow2, opId, wo3, OperationQty: 8m, UpstreamProcessLoss: 2m, CarriedJobCardQty: 4m),
        });

        covered.ShouldContain((planId, planRow1, opId));
        covered.ShouldNotContain((planId, planRow2, opId));
    }

    #endregion

    #region PR #66913 — Trust Only Merge Log Consolidation Flag in Totals

    [Fact]
    public void TaxesAndTotals_ShouldTrustMergeLogConsolidationFlag_IgnoresClientField_PR66913()
    {
        // Spoofed doc.is_consolidated = true without server merge-log flag must NOT trigger consolidation shortcuts
        TaxesAndTotalsService.ShouldTrustMergeLogConsolidationFlag(
            docIsConsolidatedField: true,
            mergeLogConsolidationFlag: false).ShouldBeFalse();

        // Only server-set merge-log flag enables consolidation shortcuts
        TaxesAndTotalsService.ShouldTrustMergeLogConsolidationFlag(
            docIsConsolidatedField: false,
            mergeLogConsolidationFlag: true).ShouldBeTrue();
        TaxesAndTotalsService.ShouldTrustMergeLogConsolidationFlag(
            docIsConsolidatedField: true,
            mergeLogConsolidationFlag: true).ShouldBeTrue();
    }

    #endregion
}
