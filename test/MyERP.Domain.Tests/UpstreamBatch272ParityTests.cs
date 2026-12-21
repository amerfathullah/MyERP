using System;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 272 upstream ERPNext fixes:
/// - PR #67347 (work_order.js): aggregate TransferredQty - ConsumedQty per item so Return Components stays available after partial return
/// - PR #67436 (sales_common.js): refuse negative commission rates as well as rates above 100%
/// - PR #67622 (packed_item.py): keep one stale packed row per Pick List location when auto-setting batch/serial on bundle components
/// - PRs #67793 &amp; #67708 (stock_entry.js &amp; delivery_note.js): compare stock qty (qty * conversion_factor) against warehouse stock for availability indicator
/// </summary>
public class UpstreamBatch272ParityTests
{
    #region PR #67347 — Keep Return Components After Partial Return

    [Fact]
    public void WorkOrder_HasPendingComponentsToReturn_AggregatesPerItemAcrossWarehouseRows_PR67347()
    {
        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();

        // Item A transferred 10 across 2 rows, consumed+returned = 7 -> 3 pending -> Return Components visible
        WorkOrderManager.HasPendingComponentsToReturn(
            isSubmitted: true,
            status: WorkOrderStatus.Completed,
            requiredItems: new[]
            {
                (itemA, TransferredQty: 6m, ConsumedQty: 7m),
                (itemA, TransferredQty: 4m, ConsumedQty: 0m),
            }).ShouldBeTrue();

        // Item B fully consumed+returned across split rows -> no pending return
        WorkOrderManager.HasPendingComponentsToReturn(
            isSubmitted: true,
            status: WorkOrderStatus.Closed,
            requiredItems: new[]
            {
                (itemB, TransferredQty: 6m, ConsumedQty: 7m),
                (itemB, TransferredQty: 4m, ConsumedQty: 3m),
            }).ShouldBeFalse();

        // InProcess Work Order does not show Return Components button
        WorkOrderManager.HasPendingComponentsToReturn(
            isSubmitted: true,
            status: WorkOrderStatus.InProcess,
            requiredItems: new[] { (itemA, 10m, 0m) }).ShouldBeFalse();
    }

    #endregion

    #region PR #67436 — Refuse Negative Commission Rate

    [Fact]
    public void TransactionValidation_ValidateCommissionRateRange_RejectsNegativeAndOver100_PR67436()
    {
        Should.NotThrow(() => TransactionValidationService.ValidateCommissionRateRange(0m));
        Should.NotThrow(() => TransactionValidationService.ValidateCommissionRateRange(12.5m));
        Should.NotThrow(() => TransactionValidationService.ValidateCommissionRateRange(100m));

        var negEx = Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateCommissionRateRange(-1m));
        negEx.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (negEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("between 0 and 100");

        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateCommissionRateRange(100.01m))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    #endregion

    #region PR #67622 — Keep One Packed Row Per Pick List Location for Bundle Component

    [Fact]
    public void StockReservation_MatchKeptPackedComponentRows_KeepsOneRowPerPickListLocation_PR67622()
    {
        var stale1 = Guid.NewGuid();
        var stale2 = Guid.NewGuid();

        var kept = StockReservationManager.MatchKeptPackedComponentRows(
            qtyPerUnit: 2m,
            bundleStockQty: 5m,
            staleRowIds: new[] { stale1, stale2 },
            pickListLocations: new (Guid?, decimal)[]
            {
                (stale2, 4m),
                (stale1, 6m),
            });

        kept.Count.ShouldBe(2);
        kept[0].ShouldBe((stale2, 4m));
        kept[1].ShouldBe((stale1, 6m));

        // Without Pick List locations, keeps a single row with full bundle component stock qty
        var single = StockReservationManager.MatchKeptPackedComponentRows(
            qtyPerUnit: 2m,
            bundleStockQty: 5m,
            staleRowIds: new[] { stale1, stale2 },
            pickListLocations: Array.Empty<(Guid?, decimal)>());
        single.Count.ShouldBe(1);
        single[0].ShouldBe((stale1, 10m));
    }

    #endregion

    #region PRs #67793 & #67708 — Compare Stock Qty Against Warehouse Stock

    [Fact]
    public void StockEntry_HasSufficientWarehouseStockForItemIndicator_UsesStockQtyNotTransactionQty_PR67793_PR67708()
    {
        // 2 Boxes * 12 Nos/Box = 24 Nos required; warehouse only has 10 Nos -> insufficient (even though 10 >= 2!)
        StockEntryManager.HasSufficientWarehouseStockForItemIndicator(
            qty: 2m,
            conversionFactor: 12m,
            actualWarehouseQty: 10m).ShouldBeFalse();

        // Warehouse has 24 Nos -> sufficient
        StockEntryManager.HasSufficientWarehouseStockForItemIndicator(
            qty: 2m,
            conversionFactor: 12m,
            actualWarehouseQty: 24m).ShouldBeTrue();
    }

    #endregion
}
