using System;
using MyERP.Assets.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 131:
/// 1. ERPNext PR #70602 (15ced6507f):
///    - LandedCostVoucher claims remaining unclaimed vendor invoice amount when blank or stale after invoice change.
///    - StockEntry MaterialConsumptionForManufacture requires Manufacturing Settings material_consumption enabled.
///    - StockEntry locks BOM to Work Order's BOM when not a Job Card, FG conversion, or semi-FG-tracked WO.
/// 2. ERPNext PR #70607 (de60afc51f):
///    - Driver defaults address from newly assigned Transporter (Supplier) unless explicit address was sent.
/// </summary>
public class UpstreamBatch131ParityTests
{
    // ── 1a. LandedCostVoucher unclaimed vendor invoice amount on save (PR #70602) ────────────

    [Fact]
    public void LandedCostVoucher_ResolveVendorInvoiceAmountOnSave_ClaimsUnclaimedWhenBlankOrStale_PR70602()
    {
        var pi1 = Guid.NewGuid();
        var pi2 = Guid.NewGuid();
        decimal Unclaimed(Guid id) => id == pi1 ? 450m : 820m;

        // Blank/zero amount -> claims unclaimed remainder
        LandedCostVoucher.ResolveVendorInvoiceAmountOnSave(pi1, 0m, null, null, Unclaimed).ShouldBe(450m);

        // Invoice changed pi1 -> pi2 while amount stayed at pi1's saved 450 -> refreshes to pi2's 820
        LandedCostVoucher.ResolveVendorInvoiceAmountOnSave(pi2, 450m, pi1, 450m, Unclaimed).ShouldBe(820m);

        // Invoice changed pi1 -> pi2 AND user supplied explicit partial 300 -> preserves 300
        LandedCostVoucher.ResolveVendorInvoiceAmountOnSave(pi2, 300m, pi1, 450m, Unclaimed).ShouldBe(300m);

        // Same invoice with custom partial 200 -> preserves 200
        LandedCostVoucher.ResolveVendorInvoiceAmountOnSave(pi1, 200m, pi1, 450m, Unclaimed).ShouldBe(200m);
    }

    // ── 1b. StockEntry material consumption guard & WO BOM lock (PR #70602) ──────────────────

    [Fact]
    public void StockEntryManager_ValidatesMaterialConsumptionSettingAndLocksWorkOrderBom_PR70602()
    {
        var ex = Should.Throw<BusinessException>(() =>
            StockEntryManager.ValidateMaterialConsumptionForManufactureEnabled(false));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Material Consumption is not set");

        Should.NotThrow(() => StockEntryManager.ValidateMaterialConsumptionForManufactureEnabled(true));

        var woId = Guid.NewGuid();
        var woBomId = Guid.NewGuid();
        var otherBomId = Guid.NewGuid();
        var jobCardId = Guid.NewGuid();

        // Standard WO (no semi-FG tracking, no Job Card, not FG conversion) -> locked to WO BOM
        StockEntryManager.ResolveBomIdFromWorkOrder(otherBomId, woId, woBomId, trackSemiFinishedGoods: false)
            .ShouldBe(woBomId);

        // Semi-FG tracking enabled -> keeps entry BOM
        StockEntryManager.ResolveBomIdFromWorkOrder(otherBomId, woId, woBomId, trackSemiFinishedGoods: true)
            .ShouldBe(otherBomId);

        // Job Card entry -> keeps its own BOM
        StockEntryManager.ResolveBomIdFromWorkOrder(otherBomId, woId, woBomId, trackSemiFinishedGoods: false, jobCardId: jobCardId)
            .ShouldBe(otherBomId);

        // FG conversion entry -> keeps its own BOM
        StockEntryManager.ResolveBomIdFromWorkOrder(otherBomId, woId, woBomId, trackSemiFinishedGoods: false, isFgConversion: true)
            .ShouldBe(otherBomId);
    }

    // ── 2. Driver transporter default address on save (PR #70607) ────────────────────────────

    [Fact]
    public void Driver_ResolveTransporterAddressOnSave_DefaultsWhenUnsetAndPreservesExplicit_PR70607()
    {
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        string? DefaultAddress(Guid t) => t == t1 ? "Depot A" : "Depot B";

        // New driver with transporter and no address -> uses transporter default
        Driver.ResolveTransporterAddressOnSave(t1, null, null, null, isNew: true, DefaultAddress)
            .ShouldBe("Depot A");

        // New driver with explicit address -> preserves explicit address
        Driver.ResolveTransporterAddressOnSave(t1, "Custom Yard", null, null, isNew: true, DefaultAddress)
            .ShouldBe("Custom Yard");

        // Existing driver switches t1 -> t2 without editing address -> switches to Depot B
        Driver.ResolveTransporterAddressOnSave(t2, "Depot A", t1, "Depot A", isNew: false, DefaultAddress)
            .ShouldBe("Depot B");

        // Existing driver switches t1 -> t2 WITH explicit address -> keeps explicit address
        Driver.ResolveTransporterAddressOnSave(t2, "Yard C", t1, "Depot A", isNew: false, DefaultAddress)
            .ShouldBe("Yard C");
    }
}
