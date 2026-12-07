using System;
using MyERP.Manufacturing.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 128:
/// 1. ERPNext PR #70583 (7b32df879a): Subcontracting BOM keeps service qty and finished-good qty
///    in step on save — whichever changed drives the other, while editing both keeps both.
/// 2. ERPNext PR #70551 (e3fb3bebed): Rows with AgainstBlanketOrder unticked clear BlanketOrderId
///    and BlanketOrderRate on save.
/// 3. ERPNext PR #70946 (a7ed47b4d0): Plant builder skip-transfer stages take from source when
///    not backflushing from WIP, count consumed qty as passed, and still require input or a
///    submitted pending lot before starting.
/// </summary>
public class UpstreamBatch128ParityTests
{
    // ── 1. Subcontracting BOM service/FG qty sync on save (PR #70583) ────────────────────────

    [Fact]
    public void SubcontractingBom_SyncOrderRowQuantities_DrivesUnchangedSideAndPreservesDualEdit_PR70583()
    {
        var fgId = Guid.NewGuid();
        var bomId = Guid.NewGuid();
        var svcId = Guid.NewGuid();

        // Ratio: 2 FG = 6 Service hours (3 service hrs per FG)
        var sbom = new SubcontractingBom(Guid.NewGuid(), fgId, 2m, bomId, svcId, 6m)
        {
            ServiceItemUom = "Hour",
            FinishedGoodUom = "Nos"
        };

        // Insert with only FG qty (service qty omitted & UOM empty): defaults UOM and computes service qty = 15
        var (svc1, fg1, uom1) = sbom.SyncOrderRowQuantities(svcId, fgId, rowServiceQty: null, rowFinishedGoodQty: 5m, rowUom: null);
        svc1.ShouldBe(15m);
        fg1.ShouldBe(5m);
        uom1.ShouldBe("Hour");

        var saved = new SubcontractingOrderRowQtySnapshot(fgId, ServiceQty: 15m, FinishedGoodQty: 5m);

        // Update where only FG qty changed (5 -> 8): service qty follows (8 * 6 / 2 = 24)
        var (svc2, fg2, _) = sbom.SyncOrderRowQuantities(svcId, fgId, rowServiceQty: 15m, rowFinishedGoodQty: 8m, rowUom: "Hour", savedRow: saved);
        svc2.ShouldBe(24m);
        fg2.ShouldBe(8m);

        // Update where only service qty changed (15 -> 9): FG qty follows (9 * 2 / 6 = 3)
        var (svc3, fg3, _) = sbom.SyncOrderRowQuantities(svcId, fgId, rowServiceQty: 9m, rowFinishedGoodQty: 5m, rowUom: "Hour", savedRow: saved);
        svc3.ShouldBe(9m);
        fg3.ShouldBe(3m);

        // Update where BOTH changed (15 -> 20, 5 -> 7): both kept as sent
        var (svc4, fg4, _) = sbom.SyncOrderRowQuantities(svcId, fgId, rowServiceQty: 20m, rowFinishedGoodQty: 7m, rowUom: "Hour", savedRow: saved);
        svc4.ShouldBe(20m);
        fg4.ShouldBe(7m);
    }

    // ── 2. Clear unticked blanket orders on save (PR #70551) ─────────────────────────────────

    [Fact]
    public void ClearUntickedBlanketOrders_ClearsLinkAndRateOnlyWhenUnticked_PR70551()
    {
        var boId = Guid.NewGuid();
        var rows = new[]
        {
            new BlanketOrderRowLink(Guid.NewGuid(), AgainstBlanketOrder: true, BlanketOrderId: boId, BlanketOrderRate: 120m),
            new BlanketOrderRowLink(Guid.NewGuid(), AgainstBlanketOrder: false, BlanketOrderId: boId, BlanketOrderRate: 120m)
        };

        var cleaned = BlanketOrderRateService.ClearUntickedBlanketOrders(rows);

        cleaned[0].BlanketOrderId.ShouldBe(boId);
        cleaned[0].BlanketOrderRate.ShouldBe(120m);
        cleaned[1].BlanketOrderId.ShouldBeNull();
        cleaned[1].BlanketOrderRate.ShouldBe(0m);
    }

    // ── 3. Plant Builder skip-transfer stage ordering (PR #70946) ────────────────────────────

    [Fact]
    public void PlantStageFlow_SkipTransferCountsConsumedFromSourceAndEnforcesStageInput_PR70946()
    {
        WorkOrderManager.TakesMaterialFromSourceWarehouse(skipMaterialTransfer: true, backflushFromWipWarehouse: false).ShouldBeTrue();
        WorkOrderManager.TakesMaterialFromSourceWarehouse(skipMaterialTransfer: true, backflushFromWipWarehouse: true).ShouldBeFalse();
        WorkOrderManager.TakesMaterialFromSourceWarehouse(skipMaterialTransfer: false, backflushFromWipWarehouse: false).ShouldBeFalse();

        // Direct-from-source card counts consumedQty as passed; WIP-backflush card counts only transferredQty
        WorkOrderManager.ComputePlantStagePassedQty(transferredQty: 2m, consumedQty: 8m, skipMaterialTransfer: true, backflushFromWipWarehouse: false)
            .ShouldBe(10m);
        WorkOrderManager.ComputePlantStagePassedQty(transferredQty: 2m, consumedQty: 8m, skipMaterialTransfer: true, backflushFromWipWarehouse: true)
            .ShouldBe(2m);

        // Stage without input and without a submitted pending lot (> 0.001) cannot start even when skip_transfer is on
        WorkOrderManager.CanStartPlantStage(hasOpenCard: true, hasStageInput: false, maxSubmittedPendingQty: 0m).ShouldBeFalse();
        WorkOrderManager.CanStartPlantStage(hasOpenCard: true, hasStageInput: false, maxSubmittedPendingQty: 0.0005m).ShouldBeFalse();
        WorkOrderManager.CanStartPlantStage(hasOpenCard: true, hasStageInput: false, maxSubmittedPendingQty: 2m).ShouldBeTrue();
        WorkOrderManager.CanStartPlantStage(hasOpenCard: true, hasStageInput: true, maxSubmittedPendingQty: 0m).ShouldBeTrue();
        WorkOrderManager.CanStartPlantStage(hasOpenCard: false, hasStageInput: true, maxSubmittedPendingQty: 5m).ShouldBeFalse();
    }
}
