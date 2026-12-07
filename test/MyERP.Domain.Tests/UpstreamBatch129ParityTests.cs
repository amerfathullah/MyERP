using System;
using System.Collections.Generic;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 129:
/// 1. ERPNext PR #70565 (f08d20b3fb): RFQ supplier rows populate default contact and email on save,
///    and clear stale contact/email left behind when the row's supplier changes.
/// 2. ERPNext PR #70619 (0370f8f535): Buying transaction rows update manufacturer_part_no to follow
///    a changed manufacturer when the part number was left untouched and not valid for the new manufacturer.
/// 3. ERPNext PR #70550 (af5d60dea4): BOM Creator part rows changing item reset stale conversion factor
///    and BOM, snapping to the new item's stock UOM when no conversion exists.
/// </summary>
public class UpstreamBatch129ParityTests
{
    // ── 1. RFQ supplier default contact & email + supplier change clear (PR #70565) ──────────

    [Fact]
    public void RfqSupplierContactAndEmail_PopulatesDefaultAndClearsPreviousSupplierOnChange_PR70565()
    {
        var sup1 = Guid.NewGuid();
        var sup2 = Guid.NewGuid();
        var contact1 = Guid.NewGuid();
        var contact2 = Guid.NewGuid();

        var defaultContacts = new Dictionary<Guid, Guid?> { [sup1] = contact1, [sup2] = contact2 };
        var contactEmails = new Dictionary<Guid, string?> { [contact1] = "s1@example.com", [contact2] = "s2@example.com" };

        // New row without contact/email -> fetches default contact and email
        var (c1, e1) = RequestForQuotation.ResolveSupplierContactAndEmail(
            supplierId: sup1,
            currentContactId: null,
            currentEmail: null,
            savedSupplierId: null,
            savedContactId: null,
            savedEmail: null,
            s => defaultContacts.GetValueOrDefault(s),
            c => contactEmails.GetValueOrDefault(c));
        c1.ShouldBe(contact1);
        e1.ShouldBe("s1@example.com");

        // Supplier changes sup1 -> sup2 while contact/email left from sup1 -> clears old & fetches sup2 default
        var (c2, e2) = RequestForQuotation.ResolveSupplierContactAndEmail(
            supplierId: sup2,
            currentContactId: contact1,
            currentEmail: "s1@example.com",
            savedSupplierId: sup1,
            savedContactId: contact1,
            savedEmail: "s1@example.com",
            s => defaultContacts.GetValueOrDefault(s),
            c => contactEmails.GetValueOrDefault(c));
        c2.ShouldBe(contact2);
        e2.ShouldBe("s2@example.com");

        // Supplier changes sup1 -> sup2 with explicit new email sent -> keeps explicit email
        var (_, eExplicit) = RequestForQuotation.ResolveSupplierContactAndEmail(
            supplierId: sup2,
            currentContactId: null,
            currentEmail: "custom@sup2.com",
            savedSupplierId: sup1,
            savedContactId: contact1,
            savedEmail: "s1@example.com",
            s => defaultContacts.GetValueOrDefault(s),
            c => contactEmails.GetValueOrDefault(c));
        eExplicit.ShouldBe("custom@sup2.com");
    }

    // ── 2. Buying row manufacturer part number follows changed manufacturer (PR #70619) ──────

    [Fact]
    public void ItemManufacturer_ResolveBuyingRowPartNoOnSave_FollowsChangedManufacturerUnlessEditedOrValid_PR70619()
    {
        var itemId = Guid.NewGuid();
        var mfrA = Guid.NewGuid();
        var mfrB = Guid.NewGuid();
        var mfrC = Guid.NewGuid();

        bool MappingExists(Guid item, Guid mfr, string? partNo) =>
            item == itemId && ((mfr == mfrA && partNo == "PN-A") || (mfr == mfrC && partNo == "PN-A"));

        string? DefaultPartNo(Guid item, Guid mfr) =>
            item == itemId && mfr == mfrB ? "PN-B" : null;

        // Manufacturer changed A -> B, partNo still PN-A (not valid for B) -> updates to PN-B
        ItemManufacturer.ResolveBuyingRowPartNoOnSave(
            itemId, mfrB, "PN-A", mfrA, "PN-A", MappingExists, DefaultPartNo).ShouldBe("PN-B");

        // Manufacturer changed A -> B, user explicitly edited partNo to CUSTOM -> preserves CUSTOM
        ItemManufacturer.ResolveBuyingRowPartNoOnSave(
            itemId, mfrB, "CUSTOM", mfrA, "PN-A", MappingExists, DefaultPartNo).ShouldBe("CUSTOM");

        // Manufacturer changed A -> C, where PN-A is ALSO valid for C -> preserves PN-A
        ItemManufacturer.ResolveBuyingRowPartNoOnSave(
            itemId, mfrC, "PN-A", mfrA, "PN-A", MappingExists, DefaultPartNo).ShouldBe("PN-A");
    }

    // ── 3. BOM Creator part takes new item's stock UOM when item changes (PR #70550) ─────────

    [Fact]
    public void BomCreator_ResolvePartUomAndBomOnSave_SnapsToNewItemStockUomAndClearsStaleBom_PR70550()
    {
        var oldItemId = Guid.NewGuid();
        var newItemId = Guid.NewGuid();
        var oldBomId = Guid.NewGuid();
        var newBomId = Guid.NewGuid();

        var saved = new BomCreatorSavedPartSnapshot(oldItemId, Uom: "Box", ConversionFactor: 12m, BomId: oldBomId);

        // Item changed with stale UOM "Box" (no conversion for new item) and stale BOM -> snaps to "Kg", factor 1, BomId null
        var resSnapped = BomCreator.ResolvePartUomAndBomOnSave(
            currentItemId: newItemId,
            newItemStockUom: "Kg",
            currentUom: "Box",
            currentConversionFactor: 12m,
            currentBomId: oldBomId,
            qty: 5m,
            lookedUpUomConversionFactor: null,
            savedPart: saved);

        resSnapped.Uom.ShouldBe("Kg");
        resSnapped.StockUom.ShouldBe("Kg");
        resSnapped.ConversionFactor.ShouldBe(1m);
        resSnapped.StockQty.ShouldBe(5m);
        resSnapped.BomId.ShouldBeNull();

        // Item changed AND new BOM explicitly provided with valid UOM conversion (1000 g = 1 Kg) -> keeps new BOM & conversion
        var resConverted = BomCreator.ResolvePartUomAndBomOnSave(
            currentItemId: newItemId,
            newItemStockUom: "Kg",
            currentUom: "Gram",
            currentConversionFactor: 0m,
            currentBomId: newBomId,
            qty: 250m,
            lookedUpUomConversionFactor: 0.001m,
            savedPart: saved);

        resConverted.Uom.ShouldBe("Gram");
        resConverted.ConversionFactor.ShouldBe(0.001m);
        resConverted.StockQty.ShouldBe(0.25m);
        resConverted.BomId.ShouldBe(newBomId);
    }
}
