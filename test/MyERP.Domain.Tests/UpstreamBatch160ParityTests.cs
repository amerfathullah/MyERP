using System;
using MyERP.Core;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 160):
/// - PR #67365 (purchase_order/services/status.py): keep Subcontracting Orders closed when their Purchase Order is reopened
/// - PR #68170 (stock/doctype/packed_item/packed_item.py): set packed row incoming_rate from picked bundle unless serial-no-wise valuation is disabled
/// - PR #68435 (stock/doctype/stock_entry/stock_entry.js): apply header warehouses to new rows keyed on unset stock_uom while preserving duplicated rows
/// - PR #67898 (job_card.py &amp; work_order/services/operations.py): round Work Order corrective and total operating cost to currency precision
/// </summary>
public class UpstreamBatch160ParityTests
{
    #region PR #67365 — Reopening Purchase Order leaves Subcontracting Orders closed

    [Fact]
    public void ShouldCascadeCloseToSubcontractingOrders_TrueOnlyForClosedFalseForReopened()
    {
        PurchaseOrder.ShouldCascadeCloseToSubcontractingOrders(DocumentStatus.Closed).ShouldBeTrue();
        PurchaseOrder.ShouldCascadeCloseToSubcontractingOrders(DocumentStatus.ToDeliverAndBill).ShouldBeFalse();
        PurchaseOrder.ShouldCascadeCloseToSubcontractingOrders(DocumentStatus.ToBill).ShouldBeFalse();
        PurchaseOrder.ShouldCascadeCloseToSubcontractingOrders(DocumentStatus.Submitted).ShouldBeFalse();
    }

    #endregion

    #region PR #68170 — Packed item incoming rate from picked bundle

    [Fact]
    public void ResolvePackedItemIncomingRateFromBundle_UsesBundleRateUnlessSerialPoolValuation()
    {
        SerialBatchBundleValidationService.ResolvePackedItemIncomingRateFromBundle(
            bundleAvgRate: 42.12346m,
            serialNoWiseValuationDisabled: false,
            existingIncomingRate: 10m,
            precision: 4).ShouldBe(42.1235m);

        // Pooled serial numbers carry no rate of their own -> preserve existing rate
        SerialBatchBundleValidationService.ResolvePackedItemIncomingRateFromBundle(
            bundleAvgRate: 42.12346m,
            serialNoWiseValuationDisabled: true,
            existingIncomingRate: 10m,
            precision: 4).ShouldBe(10m);
    }

    #endregion

    #region PR #68435 — Stock Entry header warehouse propagation on new rows

    [Fact]
    public void ResolveNewStockEntryRowWarehouses_AppliesHeaderWhenStockUomMissingAndKeepsDuplicatedRowWarehouses()
    {
        var headerFrom = Guid.NewGuid();
        var headerTo = Guid.NewGuid();
        var rowFrom = Guid.NewGuid();
        var rowTo = Guid.NewGuid();

        // New row (stock_uom empty, even if a default filled one warehouse) -> apply header warehouses
        var newRow = StockEntryManager.ResolveNewStockEntryRowWarehouses(
            rowStockUom: null,
            existingSourceWarehouseId: rowFrom,
            existingTargetWarehouseId: null,
            headerFromWarehouseId: headerFrom,
            headerToWarehouseId: headerTo);
        newRow.SourceWarehouseId.ShouldBe(headerFrom);
        newRow.TargetWarehouseId.ShouldBe(headerTo);

        // Duplicated row (stock_uom already populated) -> preserve row's own warehouses
        var dupRow = StockEntryManager.ResolveNewStockEntryRowWarehouses(
            rowStockUom: "Nos",
            existingSourceWarehouseId: rowFrom,
            existingTargetWarehouseId: rowTo,
            headerFromWarehouseId: headerFrom,
            headerToWarehouseId: headerTo);
        dupRow.SourceWarehouseId.ShouldBe(rowFrom);
        dupRow.TargetWarehouseId.ShouldBe(rowTo);
    }

    #endregion

    #region PR #67898 — Work Order corrective and total operating cost rounding

    [Fact]
    public void CalculateCorrectiveAndTotalOperatingCost_RoundsCorrectiveAndTotalToCurrencyPrecision()
    {
        var jobCards = new[]
        {
            // 20 mins @ 100/hr = 33.3333...
            (TotalTimeInMins: 20m, HourRate: 100m, IsCorrective: true, IsSubmitted: true),
            // 10 mins @ 100/hr = 16.6666... -> sum = 50.00 exactly; add 10 mins @ 50/hr = 8.3333... -> 58.3333 -> 58.33
            (TotalTimeInMins: 10m, HourRate: 100m, IsCorrective: true, IsSubmitted: true),
            (TotalTimeInMins: 10m, HourRate: 50m, IsCorrective: true, IsSubmitted: true),
            // Draft corrective or regular job card ignored
            (TotalTimeInMins: 60m, HourRate: 999m, IsCorrective: true, IsSubmitted: false),
            (TotalTimeInMins: 60m, HourRate: 999m, IsCorrective: false, IsSubmitted: true),
        };

        var (corrective, total) = WorkOrder.CalculateCorrectiveAndTotalOperatingCost(
            jobCards,
            plannedOperatingCost: 120.005m,
            actualOperatingCost: 0m,
            additionalOperatingCost: 15.104m,
            currencyPrecision: 2);

        corrective.ShouldBe(58.33m);
        // 15.104 + 120.005 + 58.33 = 193.439 -> 193.44
        total.ShouldBe(193.44m);
    }

    #endregion
}
