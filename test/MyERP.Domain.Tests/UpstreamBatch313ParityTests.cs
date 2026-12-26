using System;
using System.Collections.Generic;
using MyERP.Assets;
using MyERP.Assets.Entities;
using MyERP.CRM.Entities;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 313):
/// - PR #63185 (35a71243ff): Product Bundle stock reservation pairing, new-component reservation, reserved warehouse delivery, and Pick List reservation guard
/// - PR #63884 (6fd504207c): Asset maintenance lifecycle preserves FullyDepreciated/OutOfOrder, InMaintenance continues depreciating, and Lead phone sync falls back to first number
/// - PR #63582 (66d02077f8): Item-wise inventory account lookup includes Asset Capitalization stock_items table
/// </summary>
public class UpstreamBatch313ParityTests
{
    [Fact]
    public void StockReservationManager_ProductBundleReservationGaps_FollowsPR63185()
    {
        var dnItemId = Guid.NewGuid();
        var soItemId = Guid.NewGuid();
        var bundleItemId = Guid.NewGuid();
        var compItemId = Guid.NewGuid();
        var reservedWhId = Guid.NewGuid();
        var alternateWhId = Guid.NewGuid();

        var soPacked1 = Guid.NewGuid();
        var soPacked2 = Guid.NewGuid();
        var dnPacked1 = Guid.NewGuid();
        var dnPacked2 = Guid.NewGuid();

        // Repeated component in same bundle pairs 1-to-1 in order even if DN ships from alternate warehouse
        var pairs = StockReservationManager.PairDocumentPackedItemsWithOrderPackedItems(
            new[] { new DocumentRowLink(dnItemId, soItemId) },
            new[]
            {
                new DocumentPackedItemRow(dnPacked1, dnItemId, bundleItemId, compItemId, alternateWhId),
                new DocumentPackedItemRow(dnPacked2, dnItemId, bundleItemId, compItemId, alternateWhId),
            },
            new[]
            {
                new OrderPackedItemRow(soPacked1, soItemId, bundleItemId, compItemId, reservedWhId, ReserveStock: true),
                new OrderPackedItemRow(soPacked2, soItemId, bundleItemId, compItemId, reservedWhId, ReserveStock: true),
            });

        pairs.Count.ShouldBe(2);
        pairs[0].DocumentPackedRow.PackedItemRowId.ShouldBe(dnPacked1);
        pairs[0].OrderPackedRow.OrderPackedRowId.ShouldBe(soPacked1);
        pairs[1].DocumentPackedRow.PackedItemRowId.ShouldBe(dnPacked2);
        pairs[1].OrderPackedRow.OrderPackedRowId.ShouldBe(soPacked2);

        // Component added on saved order (Update Items) inherits reservation; non-stock never reserves
        StockReservationManager.ShouldReserveNewPackedItemRow(true, isNewDocument: false, packedRowAlreadyExists: false, isStockItem: true).ShouldBeTrue();
        StockReservationManager.ShouldReserveNewPackedItemRow(true, isNewDocument: false, packedRowAlreadyExists: true, isStockItem: true).ShouldBeFalse();
        StockReservationManager.ShouldReserveNewPackedItemRow(true, isNewDocument: true, packedRowAlreadyExists: false, isStockItem: false).ShouldBeFalse();

        // Reserved component must ship from reserved warehouse; unreserved keeps explicit warehouse edit
        StockReservationManager.ResolvePackedItemDeliveryWarehouse(reservedWhId, orderPackedReserveStock: true, alternateWhId).ShouldBe(reservedWhId);
        StockReservationManager.ResolvePackedItemDeliveryWarehouse(reservedWhId, orderPackedReserveStock: false, alternateWhId).ShouldBe(alternateWhId);

        // Pick List guard throws whenever ANY SRE exists on the Sales Order (including bundle components)
        var ex = Should.Throw<BusinessException>(() =>
            StockReservationManager.ValidateNoReservedStockForPickList("SO-313", hasAnySalesOrderReservationEntry: true));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("SO-313");
        Should.NotThrow(() => StockReservationManager.ValidateNoReservedStockForPickList("SO-313", hasAnySalesOrderReservationEntry: false));
    }

    [Fact]
    public void AssetMaintenanceStatusAndDepreciation_FollowsPR63884()
    {
        // Pending repair -> OutOfOrder; due maintenance -> InMaintenance unless FullyDepreciated
        Asset.ResolveMaintenanceLifecycleStatus(AssetStatus.Submitted, hasPendingRepair: true, hasDueMaintenance: true)
            .ShouldBe(AssetStatus.OutOfOrder);
        Asset.ResolveMaintenanceLifecycleStatus(AssetStatus.PartiallyDepreciated, hasPendingRepair: false, hasDueMaintenance: true)
            .ShouldBe(AssetStatus.InMaintenance);
        Asset.ResolveMaintenanceLifecycleStatus(AssetStatus.FullyDepreciated, hasPendingRepair: false, hasDueMaintenance: true)
            .ShouldBe(AssetStatus.FullyDepreciated);

        // InMaintenance assets continue depreciating alongside Submitted and PartiallyDepreciated
        Asset.IsDepreciableStatus(AssetStatus.Submitted).ShouldBeTrue();
        Asset.IsDepreciableStatus(AssetStatus.PartiallyDepreciated).ShouldBeTrue();
        Asset.IsDepreciableStatus(AssetStatus.InMaintenance).ShouldBeTrue();
        Asset.IsDepreciableStatus(AssetStatus.OutOfOrder).ShouldBeFalse();
        Asset.IsDepreciableStatus(AssetStatus.Draft).ShouldBeFalse();
    }

    [Fact]
    public void Lead_ResolveLeadPhoneNumbers_FallsBackToFirstNumberWhenNonePrimary()
    {
        // Primary phone / mobile present -> preserve as-is
        Lead.ResolveLeadPhoneNumbers("+60123456789", null, new[] { "+60199999999" })
            .ShouldBe(("+60123456789", string.Empty));

        // Neither marked primary -> copy first phone number to both phone and mobile_no
        Lead.ResolveLeadPhoneNumbers(null, null, new[] { "+60199999999", "+60188888888" })
            .ShouldBe(("+60199999999", "+60199999999"));

        // Cleared phone list -> empty strings
        Lead.ResolveLeadPhoneNumbers(null, null, Array.Empty<string>())
            .ShouldBe((string.Empty, string.Empty));
    }

    [Fact]
    public void WarehouseAccountService_InventoryAccountChildTables_IncludesStockItems()
    {
        WarehouseAccountService.InventoryAccountChildTables.ShouldContain("items");
        WarehouseAccountService.InventoryAccountChildTables.ShouldContain("packed_items");
        WarehouseAccountService.InventoryAccountChildTables.ShouldContain("supplied_items");
        WarehouseAccountService.InventoryAccountChildTables.ShouldContain("stock_items");
    }
}
