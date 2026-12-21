using System;
using System.Collections.Generic;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 277 upstream ERPNext fixes:
/// - PR #65436 (get_item_details.py): compute row stock qty fallback (qty * conversion_factor) when filtering batches for API rows without stock_qty
/// - PR #65376 (serial_batch_bundle_service.py): count batch_no of non-packed rows even without use_serial_batch_fields, skip packed rows without flag
/// - PR #65353 (serial_batch_bundle.py &amp; serial_batch_bundle_service.py): ignore own POS voucher when already_picked_batches present and avoid double-adding row batch_no
/// - PR #65309 (serial_batch_bundle.py): skip serial nos and batch qty held by draft Outward bundles on voucher rows at submit
/// - PR #65351 (pick_list/mapper.py): map only undelivered in-stock serial nos on subsequent deliveries from a partially delivered Pick List row
/// </summary>
public class UpstreamBatch277ParityTests
{
    #region PR #65436 — Count Batch Qty of Rows Without Stock Qty

    [Fact]
    public void SerialBatch_FilterAvailableBatchesByDocumentRows_ComputesFallbackStockQty_PR65436()
    {
        // Stock qty present -> uses stock qty
        SerialBatchBundleValidationService.ResolveRowStockQty(qty: 2m, stockQty: 20m, conversionFactor: 5m).ShouldBe(20m);

        // API row without stock_qty -> multiplies qty * conversion_factor
        SerialBatchBundleValidationService.ResolveRowStockQty(qty: 3m, stockQty: null, conversionFactor: 10m).ShouldBe(30m);

        // API row without stock_qty or conversion_factor -> uses UOM conversion factor
        SerialBatchBundleValidationService.ResolveRowStockQty(qty: 2m, stockQty: 0m, conversionFactor: null, uomConversionFactor: 12m).ShouldBe(24m);

        var batches = new Dictionary<string, decimal>
        {
            ["B-1"] = 30m,
            ["B-2"] = 10m,
        };

        SerialBatchBundleValidationService.FilterAvailableBatchesByDocumentRows(
            batches,
            new (string? BatchNo, decimal Qty, decimal? StockQty, decimal? ConversionFactor, decimal? UomConversionFactor)[]
            {
                ("B-1", 3m, null, 10m, null), // consumes all 30 -> removed
                ("B-2", 2m, null, null, 2m),  // consumes 4 -> 6 left
            });

        batches.ContainsKey("B-1").ShouldBeFalse();
        batches["B-2"].ShouldBe(6m);
    }

    #endregion

    #region PRs #65376 & #65353 — Auto-Pick Batch Pool Tracking & POS Own-Voucher Guard

    [Fact]
    public void SerialBatch_CollectBatchesUsedByEarlierRows_CountsMainBatchWithoutFlagAndSkipsUnflaggedPackedRow_PR65376_PR65353()
    {
        var wh = Guid.NewGuid();
        var bundleId = Guid.NewGuid();

        var used = SerialBatchBundleValidationService.CollectBatchesUsedByEarlierRows(
            new (bool IsPackedRow, Guid? SerialAndBatchBundleId, string? BatchNo, Guid WarehouseId, bool UseSerialBatchFields, decimal Qty, decimal StockQty)[]
            {
                // Non-packed row with batch_no even without UseSerialBatchFields -> counted using StockQty
                (false, null, "B-1", wh, false, 2m, 10m),
                // Packed row WITHOUT UseSerialBatchFields -> skipped (auto-picked bundle ignores batch_no)
                (true, null, "B-1", wh, false, 5m, 5m),
                // Packed row WITH UseSerialBatchFields -> counted using Qty
                (true, null, "B-2", wh, true, 4m, 4m),
                // Row already holding a bundle -> skipped (handled by bundle lookup)
                (false, bundleId, "B-2", wh, true, 9m, 9m),
            });

        used[("B-1", wh)].ShouldBe(-10m);
        used[("B-2", wh)].ShouldBe(-4m);

        // PR #65353 POS own-voucher ignore & double-add guards
        SerialBatchBundleValidationService.ShouldIgnoreOwnVoucherForPosAlreadyPickedBatches("POS Invoice", true).ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldIgnoreOwnVoucherForPosAlreadyPickedBatches("Delivery Note", true).ShouldBeFalse();
        SerialBatchBundleValidationService.ShouldIgnoreOwnVoucherForPosAlreadyPickedBatches("POS Invoice", false).ShouldBeFalse();

        SerialBatchBundleValidationService.ShouldAddAutoPickedBatchEntriesToPool(null).ShouldBeTrue();
        SerialBatchBundleValidationService.ShouldAddAutoPickedBatchEntriesToPool("B-1").ShouldBeFalse();
    }

    #endregion

    #region PR #65309 — Skip Serials & Batches Held by Draft Voucher Bundles at Submit

    [Fact]
    public void SerialBatch_CollectEntriesHeldByVoucherDraftBundles_FiltersToOutwardDraftVoucherBundles_PR65309()
    {
        var itemId = Guid.NewGuid();
        var otherItemId = Guid.NewGuid();
        var wh = Guid.NewGuid();
        var draftBundleId = Guid.NewGuid();
        var submittedBundleId = Guid.NewGuid();
        var otherVoucherBundleId = Guid.NewGuid();

        var entries = new (Guid BundleId, Guid ItemId, string TypeOfTransaction, bool IsDraft, Guid WarehouseId, string? SerialNo, string? BatchNo, decimal Qty)[]
        {
            (draftBundleId, itemId, "Outward", true, wh, "SN-1", "B-1", -2m),
            (draftBundleId, itemId, "Outward", true, wh, "SN-2", "B-1", -3m),
            (submittedBundleId, itemId, "Outward", false, wh, "SN-SUBMITTED", "B-1", -5m),
            (draftBundleId, itemId, "Inward", true, wh, "SN-INWARD", "B-1", 4m),
            (draftBundleId, otherItemId, "Outward", true, wh, "SN-OTHER-ITEM", "B-1", -1m),
            (otherVoucherBundleId, itemId, "Outward", true, wh, "SN-OTHER-VOUCHER", "B-2", -7m),
        };

        var voucherBundleIds = new HashSet<Guid> { draftBundleId, submittedBundleId };

        // Outward SLE -> collects only draft Outward entries on this voucher for this item
        var (ignoreSerials, heldBatches) = SerialBatchBundleValidationService.CollectEntriesHeldByVoucherDraftBundles(
            sleActualQty: -5m, itemId, entries, voucherBundleIds);

        ignoreSerials.ShouldBe(new[] { "SN-1", "SN-2" });
        heldBatches.Count.ShouldBe(1);
        heldBatches[("B-1", wh)].ShouldBe(-5m);

        // Inward SLE -> returns empty
        var (inwardSerials, inwardBatches) = SerialBatchBundleValidationService.CollectEntriesHeldByVoucherDraftBundles(
            sleActualQty: 5m, itemId, entries, voucherBundleIds);

        inwardSerials.ShouldBeEmpty();
        inwardBatches.ShouldBeEmpty();
    }

    #endregion

    #region PR #65351 — Undelivered Serial Nos for Next Delivery From Pick List

    [Fact]
    public void StockReservation_FilterUndeliveredPickListSerialNos_FiltersCaseInsensitivelyWhenPartiallyDelivered_PR65351()
    {
        var itemId = Guid.NewGuid();
        var wh = Guid.NewGuid();
        var inStock = new HashSet<(Guid, string, Guid)>
        {
            (itemId, "sn-002", wh),
            (itemId, "sn-003", wh),
        };

        // First delivery (deliveredQty == 0) -> returns all row serials untouched
        var first = StockReservationManager.FilterUndeliveredPickListSerialNos(
            deliveredQty: 0m,
            itemId,
            wh,
            new[] { "SN-001", "SN-002", "SN-003" },
            inStock);
        first.ShouldBe(new[] { "SN-001", "SN-002", "SN-003" });

        // Subsequent delivery (deliveredQty > 0) -> drops already delivered SN-001, matches case-insensitively
        var next = StockReservationManager.FilterUndeliveredPickListSerialNos(
            deliveredQty: 1m,
            itemId,
            wh,
            new[] { "SN-001", "SN-002", "SN-003" },
            inStock);
        next.ShouldBe(new[] { "SN-002", "SN-003" });
    }

    #endregion
}
