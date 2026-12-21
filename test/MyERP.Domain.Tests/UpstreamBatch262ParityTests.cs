using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Core.DomainServices;
using MyERP.CRM.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 262:
/// - PR #70323: Work Order stock reservation for Product Bundle Packed Items (proportional delivered qty,
///   SO/Packed Item pending qty, closed SO/row filtering, and FG warehouse validation).
/// - PR #72114 &amp; #72160: CRM Note authorship preservation on edit and source-lead-only copy validation.
/// - PR #72052 &amp; #72054: Regional Address Template canonical country matching and single-default invariant.
/// - PR #72104: Work Order alternate-item stock lookup and forced source-warehouse qty refresh.
/// - PR #71101: Plant Run machine holding label without null when stage has no output item.
/// - PR #71757: Stock Ageing FIFO simulation seeded from latest Stock Closing Balance queues.
/// </summary>
public class UpstreamBatch262ParityTests
{
    // ── PR #70323: Work Order reservation for Product Bundle Packed Items ──

    [Fact]
    public void StockReservation_ShouldComputePackedItemDeliveredAndPendingQtyProportionally()
    {
        var packedId1 = Guid.NewGuid();
        var packedId2 = Guid.NewGuid();

        // Bundle SO item: stock_qty = 10, delivered_qty = 4, conversion_factor = 1
        // Packed item 1: qty = 20 (2 per bundle) -> delivered = 4 * 1 * 20 / 10 = 8
        // Packed item 2: qty = 30 (3 per bundle) -> delivered = 4 * 1 * 30 / 10 = 12
        var delivered = StockReservationManager.GetDeliveredQtyOfPackedItems(new[]
        {
            new PackedItemDeliveryInput(packedId1, PackedItemQty: 20m, ParentSalesOrderItemStockQty: 10m, ParentDeliveredQty: 4m, ParentConversionFactor: 1m),
            new PackedItemDeliveryInput(packedId2, PackedItemQty: 30m, ParentSalesOrderItemStockQty: 10m, ParentDeliveredQty: 4m, ParentConversionFactor: 1m),
        });

        delivered[packedId1].ShouldBe(8m);
        delivered[packedId2].ShouldBe(12m);

        // Pending qty for packed item 1 with 5 already reserved = 20 - 8 - 5 = 7
        StockReservationManager.GetSalesOrderRowPendingQty(
            rowQty: 20m, deliveredQty: delivered[packedId1], conversionFactor: 1m, otherReservedQty: 5m, isPackedItem: true)
            .ShouldBe(7m);

        // Pending qty for regular SO item: stock_qty=10, delivered_qty=3, cf=2, otherReserved=1 -> 10 - 6 - 1 = 3
        StockReservationManager.GetSalesOrderRowPendingQty(
            rowQty: 10m, deliveredQty: 3m, conversionFactor: 2m, otherReservedQty: 1m, isPackedItem: false)
            .ShouldBe(3m);
    }

    [Fact]
    public void WorkOrderReservation_ShouldResolvePackedItemsSkipClosedAndValidateFgWarehouse()
    {
        var fgItem = Guid.NewGuid();
        var whA = Guid.NewGuid();
        var whB = Guid.NewGuid();
        var whWrong = Guid.NewGuid();
        var bundleRowOpen = Guid.NewGuid();
        var bundleRowClosed = Guid.NewGuid();
        var packedOpen = Guid.NewGuid();
        var packedClosed = Guid.NewGuid();

        var packedItems = new[]
        {
            new WorkOrderReservationSoRow(packedOpen, fgItem, whA, StockQty: 10m, DeliveredQty: 0m, ReservedQty: 0m,
                IsPackedItem: true, ParentDetailId: bundleRowOpen, IsClosed: false, IsParentRowClosed: false),
            new WorkOrderReservationSoRow(packedClosed, fgItem, whB, StockQty: 5m, DeliveredQty: 0m, ReservedQty: 0m,
                IsPackedItem: true, ParentDetailId: bundleRowClosed, IsClosed: false, IsParentRowClosed: true),
        };

        // Closed SO returns nothing
        WorkOrderManager.ResolveWorkOrderSalesOrderRowsForReservation(
            "Closed", fgItem, null, null, Array.Empty<WorkOrderReservationSoRow>(), packedItems)
            .ShouldBeEmpty();

        // Open SO excludes packed item whose parent bundle row is closed
        var openMatches = WorkOrderManager.ResolveWorkOrderSalesOrderRowsForReservation(
            "To Deliver and Bill", fgItem, null, null, Array.Empty<WorkOrderReservationSoRow>(), packedItems);
        openMatches.Count.ShouldBe(1);
        openMatches[0].RowId.ShouldBe(packedOpen);

        // ProductionPlanItem.SalesOrderPackedItem takes precedence over salesOrderItemId
        var selectedPacked = WorkOrderManager.ResolveWorkOrderSalesOrderRowsForReservation(
            "To Deliver and Bill", fgItem, salesOrderItemId: bundleRowOpen, productionPlanSalesOrderPackedItemId: packedClosed,
            Array.Empty<WorkOrderReservationSoRow>(), packedItems, keepClosedSelectedRow: true);
        selectedPacked.Count.ShouldBe(1);
        selectedPacked[0].RowId.ShouldBe(packedClosed);

        // FG warehouse validation allows matched packed item warehouse and rejects mismatch
        Should.NotThrow(() => WorkOrderManager.ValidateWorkOrderFgWarehouseAgainstSalesOrder(whA, openMatches));
        Should.Throw<BusinessException>(() => WorkOrderManager.ValidateWorkOrderFgWarehouseAgainstSalesOrder(whWrong, openMatches));
    }

    // ── PR #72114 & #72160: CRM Note author preservation & source-lead copy check ──

    [Fact]
    public void ResolveCrmNoteAuthors_ShouldPreserveSavedAuthorsAndOnlyTrustNotesCopiedFromSourceLeads()
    {
        var savedNoteId = Guid.NewGuid();
        var tOrig = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var tLead = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
        var tNow = new DateTime(2026, 12, 21, 15, 0, 0, DateTimeKind.Utc);

        var previous = new Dictionary<Guid, CrmNoteAuthorState>
        {
            [savedNoteId] = new(savedNoteId, "Original note", "alice@example.com", tOrig),
        };
        var sourceLeadKeys = new HashSet<CrmNoteKey>
        {
            new("Lead qualification note", "bob@example.com", tLead),
        };

        var current = new[]
        {
            // Attacker tries to forge author on saved note -> original author preserved
            new CrmNoteAuthorState(savedNoteId, "Edited note", "spoof@example.com", tNow.AddDays(-5)),
            // Genuine copied note from source Lead -> original lead author preserved
            new CrmNoteAuthorState(Guid.Empty, "Lead qualification note", "bob@example.com", tLead),
            // Spoofed new note claiming another author not on source lead -> overwritten with currentUser/now
            new CrmNoteAuthorState(Guid.Empty, "Fake copied note", "ceo@example.com", tLead),
        };

        var resolved = LeadManager.ResolveCrmNoteAuthors(current, previous, sourceLeadKeys, "charlie@example.com", tNow);

        resolved[0].AddedBy.ShouldBe("alice@example.com");
        resolved[0].AddedOn.ShouldBe(tOrig);

        resolved[1].AddedBy.ShouldBe("bob@example.com");
        resolved[1].AddedOn.ShouldBe(tLead);

        resolved[2].AddedBy.ShouldBe("charlie@example.com");
        resolved[2].AddedOn.ShouldBe(tNow);

        // Source leads extraction for Opportunity vs Prospect
        var lead1 = Guid.NewGuid();
        var lead2 = Guid.NewGuid();
        LeadManager.GetSourceLeadIdsForCrmNotes("Opportunity", opportunityFrom: "Lead", partyId: lead1)
            .ShouldBe(new[] { lead1 });
        LeadManager.GetSourceLeadIdsForCrmNotes("Opportunity", opportunityFrom: "Customer", partyId: lead1)
            .ShouldBeEmpty();
        LeadManager.GetSourceLeadIdsForCrmNotes("Prospect", prospectLeadIds: new[] { lead1, lead2, lead1 })
            .ShouldBe(new[] { lead1, lead2 });
    }

    // ── PR #72052 & #72054: Regional Address Template exact country & single default ──

    [Fact]
    public void AddressTemplate_ShouldResolveExactCountryNameAndMaintainSingleDefault()
    {
        var countries = new[] { "Bosnia and Herzegovina", "United States", "Malaysia", "Isle of Man" };

        PartyDefaultsService.ResolveAddressTemplateCountryName("bosnia_and_herzegovina.html", countries)
            .ShouldBe("Bosnia and Herzegovina");
        PartyDefaultsService.ResolveAddressTemplateCountryName("isle_of_man.html", countries)
            .ShouldBe("Isle of Man");
        PartyDefaultsService.ResolveAddressTemplateCountryName("unknown_territory.html", countries)
            .ShouldBe("unknown_territory");

        var initial = new[]
        {
            new AddressTemplateEntry("United States", "<div>US</div>", IsDefault: true),
            new AddressTemplateEntry("Malaysia", "<div>MY v1</div>", IsDefault: false),
        };

        var updated = PartyDefaultsService.UpsertAddressTemplateWithSingleDefault(
            initial, "Malaysia", "<div>MY v2</div>", isDefault: true);

        updated.Count(t => t.IsDefault).ShouldBe(1);
        updated.Single(t => t.Country == "Malaysia").IsDefault.ShouldBeTrue();
        updated.Single(t => t.Country == "Malaysia").TemplateHtml.ShouldBe("<div>MY v2</div>");
        updated.Single(t => t.Country == "United States").IsDefault.ShouldBeFalse();
    }

    // ── PR #72104 & #71101: Work Order alternate item lookup & Plant Run holding label ──

    [Fact]
    public void WorkOrder_AlternateItemLookupAndPlantHoldingLabel_ShouldMatchUpstream()
    {
        var origItem = Guid.NewGuid();
        var altItem = Guid.NewGuid();
        var wh = Guid.NewGuid();

        var withAlt = WorkOrderManager.ResolveAlternateItemStockLookup(
            origItem, altItem, wh, availableQtyAtSourceWarehouse: 14m, actualQty: 99m, useAvailableQtyAtSourceWarehouseField: true);
        withAlt.EffectiveItemId.ShouldBe(altItem);
        withAlt.CanQueryStock.ShouldBeTrue();
        withAlt.InitialDisplayedQty.ShouldBe(14m);
        withAlt.ShouldTriggerSourceWarehouseRefresh.ShouldBeTrue();

        var withoutAlt = WorkOrderManager.ResolveAlternateItemStockLookup(
            origItem, null, wh, availableQtyAtSourceWarehouse: 14m, actualQty: 99m, useAvailableQtyAtSourceWarehouseField: false);
        withoutAlt.EffectiveItemId.ShouldBe(origItem);
        withoutAlt.InitialDisplayedQty.ShouldBe(99m);

        // PR #71101: Stage without output item shows weight only (never "null · 50 Kg")
        WorkOrderManager.FormatPlantStageHoldingLabel(
            weight: 50.4m, isBusy: false, machineVerb: "Mixing", plannedOutputQty: 100m, outputUom: "Kg", outputItemName: null, weightUom: "Kg")
            .ShouldBe("50 Kg");
        WorkOrderManager.FormatPlantStageHoldingLabel(
            weight: 50.4m, isBusy: false, machineVerb: "Mixing", plannedOutputQty: 100m, outputUom: "Kg", outputItemName: "Syrup", weightUom: "Kg")
            .ShouldBe("Syrup · 50 Kg");
        WorkOrderManager.FormatPlantStageHoldingLabel(
            weight: 0.2m, isBusy: true, machineVerb: "Mixing", plannedOutputQty: 100m, outputUom: "Kg", outputItemName: null, weightUom: "Kg")
            .ShouldBe("Mixing · 100 Kg");
        WorkOrderManager.FormatPlantStageHoldingLabel(
            weight: 0m, isBusy: false, machineVerb: "Mixing", plannedOutputQty: 100m, outputUom: "Kg", outputItemName: null, weightUom: "Kg")
            .ShouldBe("Empty");
    }

    // ── PR #71757: Stock Ageing from Stock Closing Balance FIFO queues ──

    [Fact]
    public void FifoSlotsSimulator_SimulateFromClosingBalance_ShouldMatchFullHistorySimulation()
    {
        var itemId = Guid.NewGuid();
        var whId = Guid.NewGuid();
        var d1 = new DateTime(2026, 10, 1);
        var d2 = new DateTime(2026, 11, 1);
        var closingDate = new DateTime(2026, 11, 30);
        var d3 = new DateTime(2026, 12, 10);
        var toDate = new DateTime(2026, 12, 21);

        FifoSlotsSimulator.CanUseClosingBalanceFifoQueue(hasInventoryDimensionKey: false, hasBatchNo: false).ShouldBeTrue();
        FifoSlotsSimulator.CanUseClosingBalanceFifoQueue(hasInventoryDimensionKey: true, hasBatchNo: false).ShouldBeFalse();
        FifoSlotsSimulator.CanUseClosingBalanceFifoQueue(hasInventoryDimensionKey: false, hasBatchNo: true).ShouldBeFalse();

        // Full history: +10 on Oct 1 (@10), +20 on Nov 1 (@12), -5 on Dec 10 -> leaves 5 from Oct 1 + 20 from Nov 1
        var fullEntries = new[]
        {
            new FifoSlotsSimulator.SimulationEntry { ItemId = itemId, WarehouseId = whId, PostingDate = d1, CreationTime = d1, ActualQty = 10m, StockValueDifference = 100m, ValuationRate = 10m },
            new FifoSlotsSimulator.SimulationEntry { ItemId = itemId, WarehouseId = whId, PostingDate = d2, CreationTime = d2, ActualQty = 20m, StockValueDifference = 240m, ValuationRate = 12m },
            new FifoSlotsSimulator.SimulationEntry { ItemId = itemId, WarehouseId = whId, PostingDate = d3, CreationTime = d3, ActualQty = -5m, StockValueDifference = -50m, ValuationRate = 10m },
        };

        var fullResult = FifoSlotsSimulator.Simulate(fullEntries, toDate, showWarehouseWise: true).Single();

        // Seeded from Nov 30 closing balance FIFO queue + only post-closing entry on Dec 10
        var seeds = new[]
        {
            new FifoSlotsSimulator.ClosingBalanceFifoSeed(
                ItemId: itemId,
                WarehouseId: whId,
                ActualQty: 30m,
                StockValue: 340m,
                ValuationRate: 340m / 30m,
                FifoQueue: new[]
                {
                    new FifoSlotsSimulator.StockSlot { Qty = 10m, Date = d1, StockValue = 100m },
                    new FifoSlotsSimulator.StockSlot { Qty = 20m, Date = d2, StockValue = 240m },
                }),
        };

        var seededResult = FifoSlotsSimulator.SimulateFromClosingBalance(
            seeds, closingDate, fullEntries, toDate, showWarehouseWise: true).Single();

        seededResult.TotalQty.ShouldBe(fullResult.TotalQty);
        seededResult.TotalStockValue.ShouldBe(fullResult.TotalStockValue);
        seededResult.AverageAgeDays.ShouldBe(fullResult.AverageAgeDays);
        seededResult.OldestDays.ShouldBe(fullResult.OldestDays);
        seededResult.NewestDays.ShouldBe(fullResult.NewestDays);
    }
}
