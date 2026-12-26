using System;
using System.Collections.Generic;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 292 upstream ERPNext fixes:
/// - PR #72517 (stock_controller.py / inventory_dimension.py): skip POS Invoice without Update Stock, require accepted dimension only when qty &gt; 0, defer supplied_items check to submit
/// - PR #72514 (stock_ledger_entry.py / repost_item_valuation.py): validate inventory dimension balance on inward entry cancellation while skipping repost recreations
/// - PR #72516 (sales_invoice/mapper.py / delivery_note.py): map transit inventory dimensions (to_* -&gt; from_*) on internal transfer receipts
/// - PR #72801 (serial_and_batch_bundle/services/valuation.py): ignore leftover draft outward bundles when valuing the inward side of a transfer
/// - PR #72553 (stock_reservation_entry.py): merge duplicate batch entries across multiple reservations when building a packed item bundle
/// - PR #72377 (stock_ledger.py): clear stale outgoing rate on non-return outward Sales/Subcontracting/StockEntry rows during repost
/// - PR #72662 (stock_entry.py / get_item_details.py): resolve BOM finished good warehouse via explicit target, then accessible Item -&gt; Item Group -&gt; Brand defaults
/// </summary>
public class UpstreamBatch292ParityTests
{
    #region PR #72517 — Mandatory Inventory Dimension Checks for POS, Rejected Rows & Subcontracting

    [Fact]
    public void InventoryDimension_SkipsPosInvoiceWithoutUpdateStockAndAcceptedDimOnFullyRejectedRow_PR72517()
    {
        var dims = new[]
        {
            new InventoryDimensionDefinition("Shelf", "shelf", null, ApplyToAllDocumentTypes: true, IsRequired: true),
        };

        // POS Invoice without update_stock skips mandatory inventory dimensions
        InventoryDimensionValidationService.ShouldSkipMandatoryInventoryDimensionCheck(
            "POS Invoice", isCancelled: false, isDraft: false, ignoreMandatory: false, updateStock: false).ShouldBeTrue();
        InventoryDimensionValidationService.ShouldSkipMandatoryInventoryDimensionCheck(
            "POS Invoice", isCancelled: false, isDraft: false, ignoreMandatory: false, updateStock: true).ShouldBeFalse();

        // 100%-rejected Purchase Receipt row (AcceptedQty == 0, RejectedQty == 5):
        // requires rejected_shelf ONLY, NOT accepted shelf
        var fullyRejectedWithRejectedDim = new InventoryDimensionRowSnapshot(
            RowIndex: 1,
            IsStockItem: true,
            DimensionValues: new Dictionary<string, string?> { ["rejected_shelf"] = "REJ-01" },
            RejectedQty: 5m,
            AcceptedQty: 0m);
        Should.NotThrow(() => InventoryDimensionValidationService.ValidateMandatoryDimensions(
            "Purchase Receipt", "Purchase Receipt Item", isCancelled: false, isDraft: false,
            ignoreMandatory: false, updateStock: true, dims, new[] { fullyRejectedWithRejectedDim }));

        // Subcontracting Receipt Supplied Item skipped on draft save, enforced on submit
        var missingSuppliedRow = new InventoryDimensionRowSnapshot(
            RowIndex: 1,
            IsStockItem: true,
            DimensionValues: new Dictionary<string, string?>(),
            ReferenceName: "SCR-ROW-1");
        Should.NotThrow(() => InventoryDimensionValidationService.ValidateMandatoryDimensions(
            "Subcontracting Receipt", "Subcontracting Receipt Supplied Item", isCancelled: false, isDraft: true,
            ignoreMandatory: false, updateStock: true, dims, new[] { missingSuppliedRow }));
        Should.Throw<BusinessException>(() => InventoryDimensionValidationService.ValidateMandatoryDimensions(
            "Subcontracting Receipt", "Subcontracting Receipt Supplied Item", isCancelled: false, isDraft: false,
            ignoreMandatory: false, updateStock: true, dims, new[] { missingSuppliedRow }));
    }

    #endregion

    #region PR #72514 — Inventory Dimension Balance Check on Inward Entry Cancellation

    [Fact]
    public void InventoryDimension_ValidateBalanceOnCancel_BlocksNegativeOnCancelAndSkipsRepost_PR72514()
    {
        // Cancelling inward entry when remaining dimension balance drops below 0 -> throws InsufficientStock
        var ex = Should.Throw<BusinessException>(() =>
            InventoryDimensionValidationService.ValidateInventoryDimensionBalanceOnCancel(
                actualQty: -10m,
                availableQtyAfterPrevTransaction: -2m,
                futureDimensionQtys: Array.Empty<decimal>(),
                isCancelled: true,
                isRepostEntry: false,
                dimensionLabel: "Shelf=A1"));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.InsufficientStock);

        // Cancelling inward entry when future outward entry drives cumulative balance negative -> throws
        Should.Throw<BusinessException>(() =>
            InventoryDimensionValidationService.ValidateInventoryDimensionBalanceOnCancel(
                actualQty: -10m,
                availableQtyAfterPrevTransaction: 5m,
                futureDimensionQtys: new[] { -8m },
                isCancelled: true,
                isRepostEntry: false,
                dimensionLabel: "Shelf=A1"));

        // Repost entry (recreating stock ledger / LCV) skips cancel negative check because entry is re-posted
        Should.NotThrow(() =>
            InventoryDimensionValidationService.ValidateInventoryDimensionBalanceOnCancel(
                actualQty: -10m,
                availableQtyAfterPrevTransaction: -2m,
                futureDimensionQtys: new[] { -8m },
                isCancelled: true,
                isRepostEntry: true,
                dimensionLabel: "Shelf=A1"));
    }

    #endregion

    #region PR #72516 — Map Transit Inventory Dimensions on Internal Transfer Receipts

    [Fact]
    public void InventoryDimension_MapInternalTransferTransitDimensions_MapsToFieldIntoFromField_PR72516()
    {
        var sourceDims = new Dictionary<string, string?>
        {
            ["to_store"] = "TRANSIT-STORE-1",
            ["to_rack"] = "R-09",
            ["to_empty"] = "  ",
        };

        var mapped = InventoryDimensionValidationService.MapInternalTransferTransitDimensions(
            sourceDims, new[] { "store", "rack", "empty", "missing" });

        mapped.Count.ShouldBe(2);
        mapped["from_store"].ShouldBe("TRANSIT-STORE-1");
        mapped["from_rack"].ShouldBe("R-09");
    }

    #endregion

    #region PR #72801 — Ignore Leftover Draft Outward Bundles on Transfer Valuation

    [Fact]
    public void SerialBatch_SelectOutwardBundlesForTransferValuation_PrefersSubmittedOverDrafts_PR72801()
    {
        var selected = SerialBatchBundleValidationService.SelectOutwardBundlesForTransferValuation(
            new (string, bool)[]
            {
                ("SBB-DRAFT-OLD", false),
                ("SBB-SUB-1", true),
                ("SBB-DRAFT-NEW", false),
            });
        selected.ShouldBe(new[] { "SBB-SUB-1" });

        // When no bundle is submitted yet (draft preview), falls back to draft bundles
        var draftOnly = SerialBatchBundleValidationService.SelectOutwardBundlesForTransferValuation(
            new (string, bool)[] { ("SBB-DRAFT-1", false) });
        draftOnly.ShouldBe(new[] { "SBB-DRAFT-1" });
    }

    #endregion

    #region PR #72553 — Merge Reservation Batch Entries When Delivering Packed Items

    [Fact]
    public void SerialBatch_MergeReservationBundleEntries_CombinesSameBatchEntriesPreservingOrder_PR72553()
    {
        var merged = SerialBatchBundleValidationService.MergeReservationBundleEntries(
            new (string?, string?, decimal)[]
            {
                (null, "BATCH-A", 2.5m),
                (null, "BATCH-B", 1.0m),
                (null, "BATCH-A", 3.5m),
                ("SN-01", "BATCH-A", 1.0m),
            });

        merged.Count.ShouldBe(3);
        merged[0].ShouldBe((null, "BATCH-A", 6.0m));
        merged[1].ShouldBe((null, "BATCH-B", 1.0m));
        merged[2].ShouldBe(("SN-01", "BATCH-A", 1.0m));
    }

    #endregion

    #region PR #72377 — Clear Stale Outgoing Rate of Sales & Subcontracting Outward Rows on Repost

    [Fact]
    public void SerialBatch_HasStaleOutgoingRateOnRepost_ClearsNonReturnOutwardAndPreservesReturnsAndSerialWise_PR72377()
    {
        // Stock Entry outward -> always clears stale outgoing rate
        SerialBatchBundleValidationService.HasStaleOutgoingRateOnRepost("Stock Entry", -5m, 100m, isReturn: false).ShouldBeTrue();
        // Delivery Note / Sales Invoice / Subcontracting Receipt non-return outward with stored outgoing_rate -> clears
        SerialBatchBundleValidationService.HasStaleOutgoingRateOnRepost("Delivery Note", -5m, 100m, isReturn: false).ShouldBeTrue();
        SerialBatchBundleValidationService.HasStaleOutgoingRateOnRepost("Sales Invoice", -5m, 100m, isReturn: false).ShouldBeTrue();
        SerialBatchBundleValidationService.HasStaleOutgoingRateOnRepost("Subcontracting Receipt", -5m, 100m, isReturn: false).ShouldBeTrue();
        // Return voucher keeps its outgoing rate
        SerialBatchBundleValidationService.HasStaleOutgoingRateOnRepost("Delivery Note", -5m, 100m, isReturn: true).ShouldBeFalse();
        // Serial-no-wise repost rate is preserved
        SerialBatchBundleValidationService.HasStaleOutgoingRateOnRepost("Sales Invoice", -5m, 100m, isReturn: false, hasStaleSerialNoWiseOutgoingRate: true).ShouldBeFalse();
        // Inward row never treated as stale outward
        SerialBatchBundleValidationService.HasStaleOutgoingRateOnRepost("Delivery Note", 5m, 100m, isReturn: false).ShouldBeFalse();
    }

    #endregion

    #region PR #72662 — Use Accessible Item Default Warehouse for Finished Good Fetched from BOM

    [Fact]
    public void StockEntryManager_ResolveFinishedGoodWarehouseFromBom_UsesTargetThenAccessibleItemGroupBrandPriority_PR72662()
    {
        var explicitTarget = Guid.NewGuid();
        var itemWh = Guid.NewGuid();
        var groupWh = Guid.NewGuid();
        var brandWh = Guid.NewGuid();

        // Explicit target warehouse always wins
        StockEntryManager.ResolveFinishedGoodWarehouseFromBom(explicitTarget, itemWh, groupWh, brandWh)
            .ShouldBe(explicitTarget);

        // Item default warehouse wins when target is unset and accessible
        StockEntryManager.ResolveFinishedGoodWarehouseFromBom(null, itemWh, groupWh, brandWh, id => id == itemWh || id == groupWh)
            .ShouldBe(itemWh);

        // Falls back to Item Group default when Item default is restricted/inaccessible
        StockEntryManager.ResolveFinishedGoodWarehouseFromBom(null, itemWh, groupWh, brandWh, id => id == groupWh || id == brandWh)
            .ShouldBe(groupWh);

        // Falls back to Brand default when Item and Item Group defaults are inaccessible
        StockEntryManager.ResolveFinishedGoodWarehouseFromBom(null, itemWh, groupWh, brandWh, id => id == brandWh)
            .ShouldBe(brandWh);
    }

    #endregion
}
