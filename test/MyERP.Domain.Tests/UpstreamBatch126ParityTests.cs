using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.DomainServices;
using MyERP.Projects.Entities;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 126:
/// 1. ERPNext PR #69655 (38fbd75b57): Sales Invoice timesheet fetch and billing reject
///    timesheets belonging to another customer while allowing matching or unassigned timesheets.
/// 2. ERPNext PR #70785 (f29fa78bd3): Copying an unsaved Production Plan row resets the copy's
///    shared temporary name so sub-assemblies stay linked to the original row.
/// 3. ERPNext PR #70708 (85dafdb5ee): Subcontracting Receipt returns link only secondary items
///    received on the original receipt (and pair legacy rows by minimum scaled-qty error),
///    dropping unreceived BOM secondary items.
/// 4. ERPNext PR #70644 (9ced1803dd): POS Invoice batch reservations count legacy rows in
///    stock UOM (StockQty, not transaction Qty) and route bundled rows to bundle queries.
/// </summary>
public class UpstreamBatch126ParityTests
{
    // ── 1. Timesheet customer isolation (PR #69655) ──────────────────────────────────────────

    [Fact]
    public void TimesheetCustomerBilling_AllowsMatchingOrUnassignedAndRejectsOtherCustomer_PR69655()
    {
        var customerA = Guid.NewGuid();
        var customerB = Guid.NewGuid();

        Timesheet.IsBillableForCustomer(null, customerA).ShouldBeTrue();
        Timesheet.IsBillableForCustomer(Guid.Empty, customerA).ShouldBeTrue();
        Timesheet.IsBillableForCustomer(customerA, customerA).ShouldBeTrue();
        Timesheet.IsBillableForCustomer(customerB, customerA).ShouldBeFalse();

        Should.NotThrow(() => Timesheet.ValidateCustomerForBilling(null, customerA, "TS-0001", 1));
        Should.NotThrow(() => Timesheet.ValidateCustomerForBilling(customerA, customerA, "TS-0002", 2));

        var ex = Should.Throw<BusinessException>(() =>
            Timesheet.ValidateCustomerForBilling(customerB, customerA, "TS-0003", 3));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Row 3: Timesheet TS-0003 belongs to Customer");
    }

    // ── 2. Production Plan copied row resets shared temporary name (PR #70785) ───────────────

    [Fact]
    public void ResetSharedTemporaryNames_GivesCopiedRowFreshKeyKeepingOriginalIntact_PR70785()
    {
        var originalTemp = ProductionPlanMaterialPlanningService.EnsureProductionPlanRowLinkKey(null, null);
        var secondUnique = ProductionPlanMaterialPlanningService.EnsureProductionPlanRowLinkKey(null, null);

        var normalized = ProductionPlanMaterialPlanningService.ResetSharedTemporaryNames(new string?[]
        {
            originalTemp,
            originalTemp, // copied row before save
            secondUnique,
            null,
            originalTemp  // second copy
        });

        normalized.Count.ShouldBe(5);
        normalized[0].ShouldBe(originalTemp);
        normalized[1].ShouldNotBeNullOrWhiteSpace();
        normalized[1].ShouldNotBe(originalTemp);
        normalized[1]!.Length.ShouldBe(10);
        normalized[2].ShouldBe(secondUnique);
        normalized[3].ShouldBeNull();
        normalized[4].ShouldNotBe(originalTemp);
        normalized[4].ShouldNotBe(normalized[1]);
    }

    // ── 3. Subcontracting Receipt return only received secondary items (PR #70708) ───────────

    [Fact]
    public void LinkReturnedSecondaryItems_DropsUnreceivedBomSecondariesAndPairsLegacyByBestQtyFit_PR70708()
    {
        var bomId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var scrapItemId = Guid.NewGuid();
        var byproductItemId = Guid.NewGuid();

        var origFgRowId = Guid.NewGuid();
        var origScrapRowId = Guid.NewGuid();
        var bomScrapSmallId = Guid.NewGuid();
        var bomScrapLargeId = Guid.NewGuid();
        var bomByproductId = Guid.NewGuid();

        // Original receipt received 10 FG + 1 legacy scrap row of qty 50 (matching bomScrapLarge = 5/unit, NOT bomScrapSmall = 1/unit)
        // and did NOT receive the byproduct row at all.
        var originalRows = new Dictionary<Guid, OriginalReceiptRowSpec>
        {
            [origFgRowId] = new(origFgRowId, fgItemId, 10m, null, null),
            [origScrapRowId] = new(origScrapRowId, scrapItemId, 50m, origFgRowId, null)
        };

        var retFgRowId = Guid.NewGuid();
        var retScrapSmallRowId = Guid.NewGuid();
        var retScrapLargeRowId = Guid.NewGuid();
        var retByproductRowId = Guid.NewGuid();

        var returnRows = new List<ReturnReceiptRowSpec>
        {
            new(retFgRowId, fgItemId, bomId, origFgRowId, null, null),
            new(retScrapSmallRowId, scrapItemId, null, null, retFgRowId, bomScrapSmallId),
            new(retScrapLargeRowId, scrapItemId, null, null, retFgRowId, bomScrapLargeId),
            new(retByproductRowId, byproductItemId, null, null, retFgRowId, bomByproductId)
        };

        var linked = SubcontractingReceipt.LinkReturnedSecondaryItems(
            returnRows,
            originalRows,
            _ => (1m, new List<BomSecondaryRowSpec>
            {
                new(bomScrapSmallId, scrapItemId, 1m),
                new(bomScrapLargeId, scrapItemId, 5m),
                new(bomByproductId, byproductItemId, 2m)
            }));

        // Only the received scrap row (50 qty -> bomScrapLargeId) is linked; unreceived small scrap & byproduct are dropped
        linked.Count.ShouldBe(1);
        linked[0].ReturnRowId.ShouldBe(retScrapLargeRowId);
        linked[0].BomSecondaryItemId.ShouldBe(bomScrapLargeId);
        linked[0].OriginalReceiptRowId.ShouldBe(origScrapRowId);
    }

    // ── 4. POS Invoice batch reservations in stock UOM (PR #70644) ───────────────────────────

    [Fact]
    public void AggregatePosReservedBatchesInStockUom_UsesStockQtyAndSplitsBundledRows_PR70644()
    {
        var whId = Guid.NewGuid();
        var bundleId = Guid.NewGuid();

        var (bundleIds, reserved) = SerialBatchBundleValidationService.AggregatePosReservedBatchesInStockUom(new[]
        {
            // Legacy row without bundle: 2 Boxes * 12 = 24 StockQty -> reserves -24 (not -2)
            new PosBatchReservationRow("BATCH-A", Qty: 2m, StockQty: 24m, WarehouseId: whId, SerialAndBatchBundleId: null),
            // Legacy return row without bundle: -1 Box * 12 = -12 StockQty -> restores +12 (net -12)
            new PosBatchReservationRow("BATCH-A", Qty: -1m, StockQty: -12m, WarehouseId: whId, SerialAndBatchBundleId: null, IsReturn: true),
            // Row with SerialAndBatchBundle -> routed to bundle query, NOT double-counted in legacy map
            new PosBatchReservationRow("BATCH-A", Qty: 3m, StockQty: 36m, WarehouseId: whId, SerialAndBatchBundleId: bundleId),
            // Filtered-out batch
            new PosBatchReservationRow("BATCH-OTHER", Qty: 5m, StockQty: 50m, WarehouseId: whId, SerialAndBatchBundleId: null)
        }, new HashSet<string>(StringComparer.Ordinal) { "BATCH-A" });

        bundleIds.ShouldBe(new[] { bundleId });
        reserved.Count.ShouldBe(1);
        reserved[("BATCH-A", whId)].ShouldBe(-12m);
    }
}
