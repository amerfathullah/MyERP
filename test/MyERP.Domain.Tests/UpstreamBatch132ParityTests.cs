using System;
using System.Collections.Generic;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 132:
/// 1. ERPNext PR #70517 (bbd1039222): Refetch BOM item/secondary-item conversion factor when item
///    or UOM changes without a conversion-factor edit, and refetch Work Order operation hour rate
///    when workstation changes without an hour-rate edit.
/// 2. ERPNext PR #70603 (001d572260): Refresh BOM operations from changed routing only when
///    caller-set operation values (excluding computed OperatingCost) are untouched, and default
///    Workstation HolidayList on insert when unset.
/// 3. ERPNext PR #70518 (3cadb99458): Populate default ScrapWarehouseId alongside WIP and FG
///    warehouses from Company defaults on Work Order.
/// </summary>
public class UpstreamBatch132ParityTests
{
    // ── 1. BOM conversion factor & WO operation hour rate refetch on change (PR #70517) ──────

    [Fact]
    public void BomAndWorkOrder_RefetchStaleConversionFactorAndWorkstationHourRate_PR70517()
    {
        var item1 = Guid.NewGuid();
        var item2 = Guid.NewGuid();

        // UOM changed Nos -> Box with factor left at 1 -> refetches 12
        BillOfMaterials.ResolveConversionFactorOnSave(
            currentItemId: item1,
            currentUom: "Box",
            currentConversionFactor: 1m,
            savedItemId: item1,
            savedUom: "Nos",
            savedConversionFactor: 1m,
            fetchConversionFactor: (_, uom) => uom == "Box" ? 12m : 1m).ShouldBe(12m);

        // Item changed item1 -> item2 AND user explicitly set custom factor 24 -> preserves 24
        BillOfMaterials.ResolveConversionFactorOnSave(
            currentItemId: item2,
            currentUom: "Box",
            currentConversionFactor: 24m,
            savedItemId: item1,
            savedUom: "Box",
            savedConversionFactor: 12m,
            fetchConversionFactor: (_, _) => 10m).ShouldBe(24m);

        var ws1 = Guid.NewGuid();
        var ws2 = Guid.NewGuid();
        decimal Rate(Guid ws) => ws == ws1 ? 50m : 85m;

        // Workstation changed ws1 -> ws2 while hour rate left at 50 -> refetches 85
        WorkOrderManager.ResolveOperationHourRateOnSave(ws2, 50m, ws1, 50m, Rate).ShouldBe(85m);

        // Workstation changed ws1 -> ws2 AND user supplied custom 95 -> preserves 95
        WorkOrderManager.ResolveOperationHourRateOnSave(ws2, 95m, ws1, 50m, Rate).ShouldBe(95m);

        // New row with zero hour rate -> fetches ws1 rate 50
        WorkOrderManager.ResolveOperationHourRateOnSave(ws1, 0m, null, null, Rate).ShouldBe(50m);
    }

    // ── 2. BOM routing-change-alone refresh & Workstation default holiday list (PR #70603) ───

    [Fact]
    public void BomRoutingChangeAlone_AndWorkstationDefaultHolidayList_PR70603()
    {
        var r1 = Guid.NewGuid();
        var r2 = Guid.NewGuid();
        var opRowId = Guid.NewGuid();
        var opId = Guid.NewGuid();
        var wsId = Guid.NewGuid();

        var savedOps = new List<BomRoutingOperationSnapshot>
        {
            new(opRowId, opId, wsId, SequenceId: 1, TimeInMins: 30m, BatchSize: 10m)
        };
        var unchangedOps = new List<BomRoutingOperationSnapshot>
        {
            new(opRowId, opId, wsId, SequenceId: 1, TimeInMins: 30m, BatchSize: 10m)
        };
        var editedOps = new List<BomRoutingOperationSnapshot>
        {
            new(opRowId, opId, wsId, SequenceId: 1, TimeInMins: 45m, BatchSize: 10m)
        };

        // Routing changed alone (operations identical) -> refresh operations from new routing
        BillOfMaterials.ShouldRefreshOperationsFromRouting(true, r1, r2, savedOps, unchangedOps).ShouldBeTrue();

        // Routing changed AND user edited operation time -> do NOT overwrite user's operations
        BillOfMaterials.ShouldRefreshOperationsFromRouting(true, r1, r2, savedOps, editedOps).ShouldBeFalse();

        // Routing unchanged -> no refresh when operations already present
        BillOfMaterials.ShouldRefreshOperationsFromRouting(true, r1, r1, savedOps, unchangedOps).ShouldBeFalse();

        // Empty operations with routing -> populate from routing
        BillOfMaterials.ShouldRefreshOperationsFromRouting(true, null, r1, null, Array.Empty<BomRoutingOperationSnapshot>()).ShouldBeTrue();

        // Workstation holiday list defaults only when unset
        var defaultHl = Guid.NewGuid();
        var explicitHl = Guid.NewGuid();
        Workstation.ResolveDefaultHolidayListOnInsert(null, () => defaultHl).ShouldBe(defaultHl);
        Workstation.ResolveDefaultHolidayListOnInsert(explicitHl, () => defaultHl).ShouldBe(explicitHl);
    }

    // ── 3. Work Order default scrap warehouse fallback (PR #70518) ───────────────────────────

    [Fact]
    public void WorkOrderManager_ResolveDefaultWorkOrderWarehouses_PopulatesScrapFromCompany_PR70518()
    {
        var coWip = Guid.NewGuid();
        var coFg = Guid.NewGuid();
        var coScrap = Guid.NewGuid();
        var bomFg = Guid.NewGuid();
        var customScrap = Guid.NewGuid();

        var (wip, fg, scrap) = WorkOrderManager.ResolveDefaultWorkOrderWarehouses(
            currentWipWarehouseId: null,
            currentFgWarehouseId: null,
            currentScrapWarehouseId: null,
            companyDefaultWipWarehouseId: coWip,
            bomOrItemDefaultFgWarehouseId: bomFg,
            companyDefaultFgWarehouseId: coFg,
            companyDefaultScrapWarehouseId: coScrap);

        wip.ShouldBe(coWip);
        fg.ShouldBe(bomFg);
        scrap.ShouldBe(coScrap);

        var (_, _, explicitScrap) = WorkOrderManager.ResolveDefaultWorkOrderWarehouses(
            coWip, coFg, customScrap, coWip, bomFg, coFg, coScrap);
        explicitScrap.ShouldBe(customScrap);
    }
}
