using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales.DomainServices;
using NSubstitute;
using Shouldly;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 127:
/// 1. ERPNext PR #70701 (0ec35a51d8): UomConversionService skips template item UOM conversions
///    when a variant has a different stock UOM than its template, falling back to global UOM conversions.
/// 2. ERPNext PR #70545 (aa775e77e3): Changing a header default warehouse copies it to saved child
///    rows (and packed rows only for SetWarehouse), skipping DeliveredBySupplier rows and leaving
///    all rows untouched when the same update also modified any saved row.
/// 3. ERPNext PR #70546 (ce47addf7e): Packed items follow a changed bundle row warehouse on save
///    when still on the old parent warehouse and not locked by Sales Order stock reservation.
/// </summary>
public class UpstreamBatch127ParityTests
{
    // ── 1. Variant UOM conversion skips template with different stock UOM (PR #70701) ────────

    [Fact]
    public async Task UomConversion_SkipsTemplateConversionWhenVariantHasDifferentStockUom_PR70701()
    {
        var templateId = Guid.NewGuid();
        var variantId = Guid.NewGuid();

        // Template stock UOM is "Gram"; it defines Box -> Gram = 500 and Box -> Kg = 2 (stale/different basis)
        // Global conversion defines Box -> Kg = 5
        var conversions = new List<UomConversion>
        {
            new(Guid.NewGuid(), "Box", "Kg", 2m, itemId: templateId),
            new(Guid.NewGuid(), "Box", "Kg", 5m, itemId: null)
        };

        var repo = Substitute.For<IRepository<UomConversion, Guid>>();
        repo.GetQueryableAsync().Returns(conversions.AsQueryable());
        var service = new UomConversionService(repo);

        // When template stock UOM ("Gram") != variant stock UOM ("Kg"), skip template's 2m and use global 5m
        var factorDiffStock = await service.GetConversionFactorAsync(
            variantId, "Box", "Kg", variantOfItemId: templateId, templateStockUom: "Gram");
        factorDiffStock.ShouldBe(5m);

        // When template stock UOM ("Kg") == variant stock UOM ("Kg"), inherit template's 2m
        var factorSameStock = await service.GetConversionFactorAsync(
            variantId, "Box", "Kg", variantOfItemId: templateId, templateStockUom: "Kg");
        factorSameStock.ShouldBe(2m);
    }

    // ── 2. Header default warehouse propagation on save (PR #70545) ──────────────────────────

    [Fact]
    public void PropagateChangedHeaderWarehouse_CopiesToSavedRowsSkipsDropShipAndAbortsIfRowEdited_PR70545()
    {
        var whOld = Guid.NewGuid();
        var whNew = Guid.NewGuid();
        var whCustom = Guid.NewGuid();

        var itemRowId = Guid.NewGuid();
        var dropShipRowId = Guid.NewGuid();
        var packedRowId = Guid.NewGuid();

        var savedBefore = new Dictionary<Guid, Guid?>
        {
            [itemRowId] = whOld,
            [dropShipRowId] = whOld,
            [packedRowId] = whOld
        };

        // 1) SetWarehouse changed whOld -> whNew with no row edits: updates normal + packed, skips drop-ship
        var currentUnedited = new List<HeaderWarehouseRowSnapshot>
        {
            new(itemRowId, whOld, IsPackedItem: false, DeliveredBySupplier: false),
            new(dropShipRowId, whOld, IsPackedItem: false, DeliveredBySupplier: true),
            new(packedRowId, whOld, IsPackedItem: true, DeliveredBySupplier: false)
        };
        var propagated = StockPostingService.PropagateChangedHeaderWarehouseToSavedRows(
            HeaderWarehouseFieldType.SetWarehouse, whOld, whNew, savedBefore, currentUnedited);

        propagated[0].WarehouseId.ShouldBe(whNew);
        propagated[1].WarehouseId.ShouldBe(whOld); // DeliveredBySupplier skipped
        propagated[2].WarehouseId.ShouldBe(whNew); // Packed row updated for SetWarehouse

        // 2) SetTargetWarehouse does NOT touch packed rows
        var targetPropagated = StockPostingService.PropagateChangedHeaderWarehouseToSavedRows(
            HeaderWarehouseFieldType.SetTargetWarehouse, whOld, whNew, savedBefore, currentUnedited);

        targetPropagated[0].WarehouseId.ShouldBe(whNew);
        targetPropagated[1].WarehouseId.ShouldBe(whNew);
        targetPropagated[2].WarehouseId.ShouldBe(whOld); // Packed row untouched for SetTargetWarehouse

        // 3) If caller edited any saved row in the same save, keep ALL rows as sent
        var currentEdited = new List<HeaderWarehouseRowSnapshot>
        {
            new(itemRowId, whCustom, IsPackedItem: false, DeliveredBySupplier: false),
            new(packedRowId, whOld, IsPackedItem: true, DeliveredBySupplier: false)
        };
        var preserved = StockPostingService.PropagateChangedHeaderWarehouseToSavedRows(
            HeaderWarehouseFieldType.SetWarehouse, whOld, whNew, savedBefore, currentEdited);

        preserved[0].WarehouseId.ShouldBe(whCustom);
        preserved[1].WarehouseId.ShouldBe(whOld);
    }

    // ── 3. Packed item warehouse follows changed bundle row warehouse (PR #70546) ────────────

    [Fact]
    public void ResolvePackedItemWarehouseOnSave_FollowsChangedParentUnlessOverriddenOrReserved_PR70546()
    {
        var whOld = Guid.NewGuid();
        var whNew = Guid.NewGuid();
        var whOverride = Guid.NewGuid();

        // Packed row still on old parent warehouse -> follows new parent warehouse
        ProductBundleDecompositionService.ResolvePackedItemWarehouseOnSave(
            savedParentWarehouseId: whOld,
            currentParentWarehouseId: whNew,
            currentPackedWarehouseId: whOld).ShouldBe(whNew);

        // Packed row explicitly overridden to another warehouse -> kept
        ProductBundleDecompositionService.ResolvePackedItemWarehouseOnSave(
            savedParentWarehouseId: whOld,
            currentParentWarehouseId: whNew,
            currentPackedWarehouseId: whOverride).ShouldBe(whOverride);

        // Reserved on Sales Order (non-return) -> stays on reserved SO warehouse
        ProductBundleDecompositionService.ResolvePackedItemWarehouseOnSave(
            savedParentWarehouseId: whOld,
            currentParentWarehouseId: whNew,
            currentPackedWarehouseId: whOld,
            soPackedWarehouseId: whOld,
            soReserveStock: true,
            isReturn: false).ShouldBe(whOld);

        // Return ignores SO reserve_stock lock -> follows changed parent warehouse
        ProductBundleDecompositionService.ResolvePackedItemWarehouseOnSave(
            savedParentWarehouseId: whOld,
            currentParentWarehouseId: whNew,
            currentPackedWarehouseId: whOld,
            soPackedWarehouseId: whOld,
            soReserveStock: true,
            isReturn: true).ShouldBe(whNew);
    }
}
