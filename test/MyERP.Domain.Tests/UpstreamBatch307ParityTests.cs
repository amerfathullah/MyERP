using System;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch307ParityTests
{
    #region PR #65114 — Count picked product bundle at rounded qty its order packed

    [Fact]
    public void GetWholeBundleCount_MatchesRoundedPackedRowQtyNotRawDivision()
    {
        // Bundle has 1 component at 0.33334 per bundle (rounded at precision 3 -> 0.333 for 1, 0.667 for 2, 1.000 for 3)
        // Picking 1.000 fits 3 full bundles because Round(3 * 0.33334, 3) = 1.000 <= 1.000,
        // whereas raw floor(1.000 / 0.33334) = 2!
        var count = PickListManager.GetWholeBundleCount(
            pickedQty: 1.000m,
            qtyPerBundleRows: new[] { 0.33334m },
            precision: 3);
        count.ShouldBe(3);

        // Conversely, if a bundle repeats a component across two rows each 0.3334 (precision 3):
        // 1 bundle needs 0.333 + 0.333 = 0.666; 2 bundles need 0.667 + 0.667 = 1.334.
        // Picking 1.333 fits only 1 bundle (not 2) because rounded packed rows require 1.334 > 1.333.
        var repeatedCount = PickListManager.GetWholeBundleCount(
            pickedQty: 1.333m,
            qtyPerBundleRows: new[] { 0.3334m, 0.3334m },
            precision: 3);
        repeatedCount.ShouldBe(1);
    }

    #endregion

    #region PR #66123 — Keep unsaved packed rows tied to Sales Order packed row on deletion

    [Fact]
    public void ResolvePackedRowLookupKey_PrefersSalesOrderPackedItemOnNewDocument()
    {
        var parentItem = Guid.NewGuid();
        var compItem = Guid.NewGuid();

        // Downstream Delivery Note inherits SO packed item reference; Sales Order itself and returns do not
        PickListManager.GetSalesOrderPackedItemReference("DeliveryNote", isReturn: false, "SO-PI-2")
            .ShouldBe("SO-PI-2");
        PickListManager.GetSalesOrderPackedItemReference("SalesOrder", isReturn: false, "SO-PI-2")
            .ShouldBeNull();
        PickListManager.GetSalesOrderPackedItemReference("DeliveryNote", isReturn: true, "SO-PI-2")
            .ShouldBeNull();

        // On an unsaved DN where row 1 was deleted (row 2 shifted from idx "2" -> "1"),
        // lookup key still resolves via "SO-PI-2" instead of colliding on idx "1"
        var unsavedKey = PickListManager.ResolvePackedRowLookupKey(
            isNewDocument: true,
            parentItemId: parentItem,
            componentItemId: compItem,
            parentRowKey: "1",
            salesOrderPackedItemId: "SO-PI-2");
        unsavedKey.RowKey.ShouldBe("SO-PI-2");

        // On an already-saved document, stable parentRowKey (row name/ID) is used
        var savedKey = PickListManager.ResolvePackedRowLookupKey(
            isNewDocument: false,
            parentItemId: parentItem,
            componentItemId: compItem,
            parentRowKey: "DN-ROW-2",
            salesOrderPackedItemId: "SO-PI-2");
        savedKey.RowKey.ShouldBe("DN-ROW-2");
    }

    #endregion

    #region PR #65429 — Auto-create packed item Serial and Batch Bundles only at submit

    [Fact]
    public void GetPackedRowsNeedingBundlesAtSubmit_SkipsDraftAndReturnAndAlreadyBundledRows()
    {
        var rowMissingBundle = Guid.NewGuid();
        var rowWithBundle = Guid.NewGuid();
        var rows = new (Guid PackedRowId, Guid? SerialAndBatchBundleId)[]
        {
            (rowMissingBundle, null),
            (rowWithBundle, Guid.NewGuid()),
        };

        // Draft save -> empty (never auto-create packed bundles on draft save)
        PickListManager.GetPackedRowsNeedingBundlesAtSubmit(isSubmitPhase: false, isReturn: false, rows)
            .ShouldBeEmpty();

        // Return submit -> empty
        PickListManager.GetPackedRowsNeedingBundlesAtSubmit(isSubmitPhase: true, isReturn: true, rows)
            .ShouldBeEmpty();

        // Normal submit -> only rows without an existing bundle
        var needed = PickListManager.GetPackedRowsNeedingBundlesAtSubmit(isSubmitPhase: true, isReturn: false, rows);
        needed.ShouldBe(new[] { rowMissingBundle });
    }

    #endregion
}
