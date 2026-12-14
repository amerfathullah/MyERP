using System;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 161):
/// - PR #67893 (bom/services/costing.py): round BOM base amounts/rates to precision and propagate on base_total_cost change
/// - PR #67897 (production_plan/services/sales_order_planning.py): count reserved Work Order output once in Sales Order pending qty
/// - PR #67887 (cost_of_poor_quality_report.py): clip time logs to date range and union overlapping intervals for parallel operators
/// - PR #67877 (pick_list/mapper.py): resolve currency from Customer or Company (not global default) for Pick List deliveries without Sales Order
/// </summary>
public class UpstreamBatch161ParityTests
{
    #region PR #67893 — Rounded BOM base costs and parent BOM propagation

    [Fact]
    public void CalculateRoundedBomBaseCosts_RoundsBaseFieldsAndPropagatesWhenBaseTotalChanges()
    {
        // Same foreign currency total_cost (100), but FX rate changed from 4.00 -> 4.1234 -> base_total_cost changed
        var summary = BillOfMaterials.CalculateRoundedBomBaseCosts(
            operatingCost: 20m,
            rawMaterialCost: 90m,
            secondaryItemsCost: 10m,
            conversionRate: 4.1234m,
            previousTotalCost: 100m,
            previousBaseTotalCost: 400.00m,
            currencyPrecision: 2);

        summary.TotalCost.ShouldBe(100m);
        summary.BaseOperatingCost.ShouldBe(82.47m);
        summary.BaseRawMaterialCost.ShouldBe(371.11m);
        summary.BaseSecondaryItemsCost.ShouldBe(41.23m);
        summary.BaseTotalCost.ShouldBe(412.35m);
        summary.ShouldUpdateParentBoms.ShouldBeTrue();

        // When neither total_cost nor base_total_cost changed, no parent BOM propagation needed
        var unchanged = BillOfMaterials.CalculateRoundedBomBaseCosts(
            operatingCost: 20m,
            rawMaterialCost: 90m,
            secondaryItemsCost: 10m,
            conversionRate: 4.1234m,
            previousTotalCost: 100m,
            previousBaseTotalCost: 412.35m,
            currencyPrecision: 2);
        unchanged.ShouldUpdateParentBoms.ShouldBeFalse();
    }

    #endregion

    #region PR #67897 — Count reserved Work Order output once in Production Plan pending qty

    [Fact]
    public void CalculateSalesOrderPendingQtyForProductionPlan_DoesNotDoubleSubtractReservedWorkOrderOutput()
    {
        // SO needs 10, WO made 4 and reserved those 4 against SO (so stockReservedQty = 4, reservedWorkOrderOutputQty = 4, workOrderQty = 4).
        // Old bug subtracted both stockReservedQty (4) and workOrderQty (4), leaving only 2 instead of 6!
        var pending = ProductionPlan.CalculateSalesOrderPendingQtyForProductionPlan(
            stockQty: 10m,
            stockReservedQty: 4m,
            reservedWorkOrderOutputQty: 4m,
            workOrderQty: 4m,
            deliveredQty: 0m,
            conversionFactor: 1m,
            productionPlanQty: 0m);

        pending.ShouldBe(6m);

        // If 2 units were already delivered separately on top of the 4 reserved WO output (total 6 > workOrderQty 4):
        var pendingAfterPartialDelivery = ProductionPlan.CalculateSalesOrderPendingQtyForProductionPlan(
            stockQty: 10m,
            stockReservedQty: 4m,
            reservedWorkOrderOutputQty: 4m,
            workOrderQty: 4m,
            deliveredQty: 2m,
            conversionFactor: 1m,
            productionPlanQty: 0m);

        pendingAfterPartialDelivery.ShouldBe(4m);
    }

    #endregion

    #region PR #67887 — Parallel operators counted once in clipped COPQ date range

    [Fact]
    public void ClipTimeLogsAndCalculateWorkstationCost_ClipsToRangeAndMergesOverlappingParallelOperators()
    {
        var dayStart = new DateTime(2026, 12, 13, 9, 0, 0);
        var dayEnd = new DateTime(2026, 12, 13, 11, 0, 0);

        var logs = new[]
        {
            // Operator 1: 08:30 -> 10:00 (clipped to 09:00 -> 10:00 = 60 mins)
            (new DateTime(2026, 12, 13, 8, 30, 0), new DateTime(2026, 12, 13, 10, 0, 0)),
            // Operator 2 in parallel: 09:30 -> 10:30 (union with Op1 = 09:00 -> 10:30 = 90 mins, NOT 120!)
            (new DateTime(2026, 12, 13, 9, 30, 0), new DateTime(2026, 12, 13, 10, 30, 0)),
            // Outside window completely -> ignored
            (new DateTime(2026, 12, 13, 11, 30, 0), new DateTime(2026, 12, 13, 12, 0, 0)),
        };

        var (minutes, cost) = JobCard.ClipTimeLogsAndCalculateWorkstationCost(
            logs,
            hourRate: 120m,
            rangeStart: dayStart,
            rangeEnd: dayEnd);

        minutes.ShouldBe(90m);
        cost.ShouldBe(180m);
    }

    #endregion

    #region PR #67877 — Pick List delivery without Sales Order currency resolution

    [Fact]
    public void ResolveCurrencyForPickListDeliveryWithoutSalesOrder_PrefersCustomerThenCompany()
    {
        PickListManager.ResolveCurrencyForPickListDeliveryWithoutSalesOrder("USD", "MYR")
            .ShouldBe("USD");
        PickListManager.ResolveCurrencyForPickListDeliveryWithoutSalesOrder(null, "MYR")
            .ShouldBe("MYR");
        PickListManager.ResolveCurrencyForPickListDeliveryWithoutSalesOrder("  ", "SGD")
            .ShouldBe("SGD");
    }

    #endregion
}
