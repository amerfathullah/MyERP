using System;
using System.Collections.Generic;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch150ParityTests
{
    [Fact]
    public void Batch_DashboardActions_AndExpiredSerialAutoPick_PR70969()
    {
        var siteToday = new DateTime(2026, 12, 13);

        // Active, non-expired batch: uses regular POS-aware stock query, can move & split
        var active = Batch.ResolveDashboardActions(isDisabled: false, expiryDate: siteToday, siteToday);
        active.IsExpired.ShouldBeFalse();
        active.ForStockLevels.ShouldBeFalse();
        active.CanMove.ShouldBeTrue();
        active.CanSplit.ShouldBeTrue();

        // Expired (strictly before siteToday): uses stock levels, can move, cannot split
        var expired = Batch.ResolveDashboardActions(isDisabled: false, expiryDate: siteToday.AddDays(-1), siteToday);
        expired.IsExpired.ShouldBeTrue();
        expired.ForStockLevels.ShouldBeTrue();
        expired.CanMove.ShouldBeTrue();
        expired.CanSplit.ShouldBeFalse();

        // Disabled: uses stock levels, cannot move or split
        var disabled = Batch.ResolveDashboardActions(isDisabled: true, expiryDate: siteToday.AddDays(30), siteToday);
        disabled.IsExpired.ShouldBeFalse();
        disabled.ForStockLevels.ShouldBeTrue();
        disabled.CanMove.ShouldBeFalse();
        disabled.CanSplit.ShouldBeFalse();

        // Serial auto-pick includes expired batches only for Stock Entry
        SerialAndBatchBundle.ShouldIncludeExpiredBatchesForSerialAutoPick("Stock Entry").ShouldBeTrue();
        SerialAndBatchBundle.ShouldIncludeExpiredBatchesForSerialAutoPick("StockEntry").ShouldBeTrue();
        SerialAndBatchBundle.ShouldIncludeExpiredBatchesForSerialAutoPick("Delivery Note").ShouldBeFalse();
        SerialAndBatchBundle.ShouldIncludeExpiredBatchesForSerialAutoPick(null).ShouldBeFalse();
    }

    [Fact]
    public void SerialAndBatchBundle_SubtractPriorInternalReceiptBatchQuantities_PR71139()
    {
        var batchA = Guid.NewGuid();
        var batchB = Guid.NewGuid();
        var batchC = Guid.NewGuid();

        var delivered = new Dictionary<Guid, decimal>
        {
            [batchA] = 10m,
            [batchB] = 5m,
            [batchC] = 8m,
        };
        var priorReceived = new Dictionary<Guid, decimal>
        {
            [batchA] = 10m, // fully received in earlier receipt
            [batchB] = 2m,  // partly received
        };

        var remaining = SerialAndBatchBundle.SubtractPriorInternalReceiptBatchQuantities(delivered, priorReceived);
        remaining.ContainsKey(batchA).ShouldBeFalse();
        remaining[batchB].ShouldBe(3m);
        remaining[batchC].ShouldBe(8m);
    }

    [Fact]
    public void JobCard_ComputeRoundedCompletionQuantities_EliminatesPrecisionNoise_PR71079()
    {
        var (remaining, maxCompleted, derivedLoss) = JobCard.ComputeRoundedCompletionQuantities(
            forQuantity: 10.3m,
            completedQty: 5.1m,
            pendingQty: 5.2m,
            processLossQty: 0m,
            precision: 3);

        remaining.ShouldBe(5.2m);
        maxCompleted.ShouldBe(10.3m);
        derivedLoss.ShouldBe(0m);
    }

    [Fact]
    public void MaterialRequest_OldSubcontractingOrderWithoutFgItem_UsesStockQtyNotDefaultFgQty_PR71132()
    {
        var fgId = Guid.NewGuid();

        // New subcontracting flow with fgItemId uses fgItemQty
        MaterialRequest.ResolvePurchaseOrderRowOrderedQtyForMaterialRequest(
            isSubcontracted: true,
            fgItemId: fgId,
            fgItemQty: 3m,
            stockQty: 15m,
            qty: 15m,
            conversionFactor: 1m,
            isStockQtyEditable: false).ShouldBe(3m);

        // Old subcontracting flow (isSubcontracted=true, fgItemId=null, default fgItemQty=1) uses stockQty (15), NOT 1
        MaterialRequest.ResolvePurchaseOrderRowOrderedQtyForMaterialRequest(
            isSubcontracted: true,
            fgItemId: null,
            fgItemQty: 1m,
            stockQty: 15m,
            qty: 15m,
            conversionFactor: 1m,
            isStockQtyEditable: false).ShouldBe(15m);

        // Editable stock qty uses rounded qty * conversionFactor
        MaterialRequest.ResolvePurchaseOrderRowOrderedQtyForMaterialRequest(
            isSubcontracted: false,
            fgItemId: null,
            fgItemQty: 0m,
            stockQty: 99m,
            qty: 2.5m,
            conversionFactor: 12m,
            isStockQtyEditable: true,
            precision: 2).ShouldBe(30m);
    }
}
