using System;
using System.Collections.Generic;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 276 upstream ERPNext fixes:
/// - PR #65312 (pick_list.py): validate selected serial/batch qty matches picked qty on submit and create bundle with picked qty
/// - PR #65222 (pick_list.py): count whole picked product bundles across all stock components (unpicked component yields 0, non-stock ignored)
/// - PR #65430 (packed_item.py): keep partial-delivery serial nos on packed rows and fall back to pending in-stock Pick List serial nos
/// - PR #65352 (serial_batch_bundle_service.py): skip stale packed rows of removed bundle items when collecting in-use serial nos
/// - PR #65310 (supplier_quotation/mapper.py): reset target tax rows when mapping Supplier Quotation to PO/PI
/// - PR #65349 (accounts/party.py): require non-share read permission for party dashboard totals and skip Account read check for party currency
/// </summary>
public class UpstreamBatch276ParityTests
{
    #region PR #65312 — Pick List Serial/Batch Qty Matches Picked Qty

    [Fact]
    public void StockReservation_ValidatePickedSerialAndBatchMatchesPickedQty_EnforcesExactMatch_PR65312()
    {
        // Bundle total matches picked qty -> passes
        Should.NotThrow(() => StockReservationManager.ValidatePickedSerialAndBatchMatchesPickedQty(
            rowIdx: 1, bundleTotalQty: -3m, serialNos: null, pickedQty: 3m));

        // Legacy serial list count matches picked qty -> passes
        Should.NotThrow(() => StockReservationManager.ValidatePickedSerialAndBatchMatchesPickedQty(
            rowIdx: 1, bundleTotalQty: null, serialNos: new[] { "SN-1", "SN-2" }, pickedQty: 2m));

        // Unselected serial/batch -> passes
        Should.NotThrow(() => StockReservationManager.ValidatePickedSerialAndBatchMatchesPickedQty(
            rowIdx: 1, bundleTotalQty: null, serialNos: Array.Empty<string>(), pickedQty: 5m));

        // Bundle total exceeds picked qty -> throws
        var ex = Should.Throw<BusinessException>(() => StockReservationManager.ValidatePickedSerialAndBatchMatchesPickedQty(
            rowIdx: 2, bundleTotalQty: -5m, serialNos: null, pickedQty: 3m));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Row #2");
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("5");
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("3");

        // Submit bundle creation uses pickedQty instead of stockQty
        StockReservationManager.ResolvePickListSubmitBundleQty(pickedQty: 3m, stockQty: 10m).ShouldBe(3m);
    }

    #endregion

    #region PR #65222 — Whole Picked Bundle Count Across All Stock Components

    [Fact]
    public void StockReservation_ComputePickedWholeBundleCount_RequiresAllStockComponentsAndIgnoresNonStock_PR65222()
    {
        var stockA = Guid.NewGuid();
        var stockB = Guid.NewGuid();
        var serviceC = Guid.NewGuid();

        var components = new (Guid ItemId, decimal RequiredQtyPerBundle, bool IsStockItem)[]
        {
            (stockA, 2m, true),
            (stockB, 1m, true),
            (serviceC, 1m, false),
        };

        // Only stockA picked, stockB completely unpicked -> 0 whole bundles
        StockReservationManager.ComputePickedWholeBundleCount(
            components,
            new (Guid ItemId, decimal PickedQty, decimal DeliveredQty)[]
            {
                (stockA, 6m, 0m),
            }).ShouldBe(0);

        // Both stock components picked (non-stock serviceC absent) -> min(6/2, 2/1) = 2 whole bundles
        StockReservationManager.ComputePickedWholeBundleCount(
            components,
            new (Guid ItemId, decimal PickedQty, decimal DeliveredQty)[]
            {
                (stockA, 6m, 2m),
                (stockB, 2m, 1m),
            }).ShouldBe(2);

        // Pending-only mode subtracts delivered qty -> min((6-2)/2, (2-1)/1) = 1 whole bundle
        StockReservationManager.ComputePickedWholeBundleCount(
            components,
            new (Guid ItemId, decimal PickedQty, decimal DeliveredQty)[]
            {
                (stockA, 6m, 2m),
                (stockB, 2m, 1m),
            },
            pendingOnly: true).ShouldBe(1);
    }

    #endregion

    #region PR #65430 — Packed Item Partial Delivery Serial Preservation

    [Fact]
    public void StockReservation_ResolvePackedItemSerialNosFromPickList_PreservesExistingAndFallsBackToPending_PR65430()
    {
        var inStock = new HashSet<string>(StringComparer.Ordinal) { "SN-2", "SN-3" };

        // Existing serial nos on packed row are preserved for partial delivery
        var kept = StockReservationManager.ResolvePackedItemSerialNosFromPickList(
            existingPackedRowSerialNos: new[] { "SN-2" },
            pickListRowSerialNos: new[] { "SN-1", "SN-2", "SN-3" },
            serialNosInStock: inStock,
            pickListPendingStockQty: 2m);
        kept.ShouldBe(new[] { "SN-2" });

        // Empty packed row falls back to pending in-stock Pick List serials
        var filled = StockReservationManager.ResolvePackedItemSerialNosFromPickList(
            existingPackedRowSerialNos: Array.Empty<string>(),
            pickListRowSerialNos: new[] { "SN-1", "SN-2", "SN-3" },
            serialNosInStock: inStock,
            pickListPendingStockQty: 2m);
        filled.ShouldBe(new[] { "SN-2", "SN-3" });
    }

    #endregion

    #region PR #65352 — Skip Stale Packed Rows for In-Use Serials

    [Fact]
    public void SerialBatch_CollectInUseSerialsExcludingRemovedPackedItems_IgnoresRemovedParents_PR65352()
    {
        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();
        var activeParentId = Guid.NewGuid();
        var removedParentId = Guid.NewGuid();

        var inUse = SerialBatchBundleValidationService.CollectInUseSerialsExcludingRemovedPackedItems(
            itemRows: new (Guid ItemId, IEnumerable<string>? SerialNos)[]
            {
                (itemA, new[] { "SN-1" }),
            },
            packedRows: new (Guid ParentDetailId, Guid ItemId, IEnumerable<string>? SerialNos)[]
            {
                (activeParentId, itemB, new[] { "SN-2" }),
                (removedParentId, itemB, new[] { "SN-STALE" }),
            },
            activeParentDetailIds: new HashSet<Guid> { activeParentId });

        inUse[itemA].ShouldContain("SN-1");
        inUse[itemB].ShouldContain("SN-2");
        inUse[itemB].ShouldNotContain("SN-STALE");
    }

    #endregion

    #region PR #65310 — Reset Target Taxes on Supplier Quotation Mapping

    [Fact]
    public void PurchaseOrder_ReplaceMappedTaxesFromSupplierQuotation_ResetsExistingTaxes_PR65310()
    {
        var existingTargetTaxes = new[] { "SST-OLD-1", "SST-OLD-2" };
        var quotationTaxes = new[] { "SST-QUOT-1" };

        var mapped = PurchaseOrderManager.ReplaceMappedTaxesFromSupplierQuotation(
            existingTargetTaxes, quotationTaxes);

        mapped.ShouldBe(new[] { "SST-QUOT-1" });
    }

    #endregion

    #region PR #65349 — Party Dashboard & Account Currency Permissions

    [Fact]
    public void PartyDefaults_EnforcesNonShareReadForDashboardAndSkipsAccountReadForCurrency_PR65349()
    {
        PartyDefaultsService.CanViewPartyDashboardInvoiceTotals(hasDoctypeReadPermissionWithoutShare: false)
            .ShouldBeFalse();
        PartyDefaultsService.CanViewPartyDashboardInvoiceTotals(hasDoctypeReadPermissionWithoutShare: true)
            .ShouldBeTrue();

        PartyDefaultsService.ShouldCheckAccountReadPermissionForPartyCurrency()
            .ShouldBeFalse();
    }

    #endregion
}
