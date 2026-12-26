using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream Batch 322 parity tests covering ERPNext PRs:
/// #62561 (reject negative/zero loyalty redemption points + safe consolidated POS Invoice cancel guard),
/// #62493 (Customer Group merge validation, summed change/write-off consolidation, keep_change_amount),
/// #62492 (Promotional Scheme overlapping slab conflict detection + deleted slab Pricing Rule cleanup),
/// #63189 (Pick List Work Order reserved serial lookup + preserve use_serial_batch_fields on mapping),
/// #63172 (allow reserving returned serial number from a partly delivered Stock Reservation Entry).
/// </summary>
public class UpstreamBatch322ParityTests
{
    [Fact]
    public async Task PR62561_LoyaltyPointService_RejectsNegativeOrZeroRedemptionAndPosCancelGuardFallsBackToSi()
    {
        var programRepo = Substitute.For<IRepository<LoyaltyProgram, Guid>>();
        var entryRepo = Substitute.For<IRepository<LoyaltyPointEntry, Guid>>();
        var svc = new LoyaltyPointService(programRepo, entryRepo);

        var negEx = await Should.ThrowAsync<BusinessException>(() =>
            svc.RedeemPointsAsync(Guid.NewGuid(), Guid.NewGuid(), pointsToRedeem: -10, DateTime.UtcNow, Guid.NewGuid()));
        (negEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("greater than 0");

        await Should.ThrowAsync<BusinessException>(() =>
            svc.RedeemPointsAsync(Guid.NewGuid(), Guid.NewGuid(), pointsToRedeem: 0, DateTime.UtcNow, Guid.NewGuid()));

        // Never hits DB when points <= 0
        await programRepo.DidNotReceive().GetAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

        // Consolidated POS cancel guard: falls back to Sales Invoice when no POS Closing Entry exists
        var noClosingEx = Should.Throw<BusinessException>(() =>
            SalesInvoice.ValidateCanCancelConsolidatedPosInvoice("SINV-0001", posClosingEntryNumber: null));
        (noClosingEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Sales Invoice SINV-0001");

        var withClosingEx = Should.Throw<BusinessException>(() =>
            SalesInvoice.ValidateCanCancelConsolidatedPosInvoice("SINV-0001", posClosingEntryNumber: "POS-CLO-0001"));
        (withClosingEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("POS Closing Entry POS-CLO-0001");

        Should.NotThrow(() => SalesInvoice.ValidateCanCancelConsolidatedPosInvoice(null, null));
    }

    [Fact]
    public void PR62493_PosConsolidation_ValidatesCustomerGroupAndPreservesSummedChangeAmount()
    {
        var allowedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Retail", "Retail VIP" };

        // Missing Customer Group rejected
        Should.Throw<BusinessException>(() =>
            PosConsolidationService.ValidateCustomerGroupForMerge(null, allowedGroups, Array.Empty<(int, string, string, string?)>()));

        // Customer outside allowed group hierarchy rejected
        var outsideEx = Should.Throw<BusinessException>(() =>
            PosConsolidationService.ValidateCustomerGroupForMerge(
                "Retail",
                allowedGroups,
                new[]
                {
                    (1, "POS-001", "Alice", (string?)"Retail VIP"),
                    (2, "POS-002", "Wholesale Corp", (string?)"Wholesale")
                }));
        (outsideEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Row #2");
        (outsideEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Wholesale Corp");

        // All customers inside allowed hierarchy pass
        Should.NotThrow(() =>
            PosConsolidationService.ValidateCustomerGroupForMerge(
                "Retail",
                allowedGroups,
                new[] { (1, "POS-001", "Alice", (string?)"Retail VIP") }));

        // Summed consolidation amounts include change & write-off and set KeepChangeAmount = true
        var summed = PosConsolidationService.SumConsolidatedPosInvoiceAmounts(new[]
        {
            new ConsolidatedPosSourceAmounts(0.02m, 0.02m, 100m, 100m, 5m, 5m, 0.50m, 0.50m),
            new ConsolidatedPosSourceAmounts(-0.01m, -0.01m, 50m, 50m, 2m, 2m, 0.25m, 0.25m)
        });
        summed.RoundingAdjustment.ShouldBe(0.01m);
        summed.RoundedTotal.ShouldBe(150m);
        summed.ChangeAmount.ShouldBe(7m);
        summed.WriteOffAmount.ShouldBe(0.75m);
        summed.KeepChangeAmount.ShouldBeTrue();

        // SalesInvoice.CalculateChangeAmount preserves consolidated ChangeAmount when keepChangeAmount=true with cash
        var si = new SalesInvoice(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "SINV-CONSOL", DateTime.UtcNow)
        {
            IsPos = true,
            ChangeAmount = summed.ChangeAmount,
            BaseChangeAmount = summed.BaseChangeAmount
        };
        si.CalculateChangeAmount(hasCashPayment: true, precision: 2, keepChangeAmount: true).ShouldBe(7m);
        si.ChangeAmount.ShouldBe(7m);
        // Without cash payment, change resets to 0 even when keepChangeAmount is true
        si.CalculateChangeAmount(hasCashPayment: false, precision: 2, keepChangeAmount: true).ShouldBe(0m);
    }

    [Fact]
    public void PR62492_PromotionalScheme_DetectsOverlappingSlabsAndPartitionsDeletedSlabRules()
    {
        var whA = Guid.NewGuid();
        var whB = Guid.NewGuid();

        // Overlapping qty/amount slabs with same priority conflict
        var slab1 = new PromotionalSlabWindow(1, MinQty: 1m, MaxQty: 10m, MinAmount: 0m, MaxAmount: 0m, Priority: 1);
        var slab2 = new PromotionalSlabWindow(2, MinQty: 5m, MaxQty: 20m, MinAmount: 0m, MaxAmount: 0m, Priority: 1);
        Should.Throw<BusinessException>(() =>
            PromotionalScheme.ValidateNoOverlappingSlabs(false, false, new[] { slab1, slab2 }));

        // Distinct non-overlapping warehouses do not conflict
        var whSlab1 = slab1 with { WarehouseId = whA, WarehouseLft = 2, WarehouseRgt = 3 };
        var whSlab2 = slab2 with { WarehouseId = whB, WarehouseLft = 4, WarehouseRgt = 5 };
        PromotionalScheme.AreSlabsConflicting(whSlab1, whSlab2).ShouldBeFalse();

        // Blank price list vs specific price list is distinct when both use Discount Percentage
        var plBlank = slab1 with { ForPriceList = null, RateOrDiscount = "Discount Percentage" };
        var plSpecific = slab2 with { ForPriceList = "Standard Selling", RateOrDiscount = "Discount Percentage" };
        PromotionalScheme.AreSlabsConflicting(plBlank, plSpecific).ShouldBeFalse();

        // Blank vs specific conflicts when Rate is used
        var plRate = slab2 with { ForPriceList = "Standard Selling", RateOrDiscount = "Rate" };
        PromotionalScheme.AreSlabsConflicting(plBlank, plRate).ShouldBeTrue();

        // Both enabling ApplyMultiplePricingRules avoids conflict
        PromotionalScheme.AreSlabsConflicting(
            slab1 with { ApplyMultiplePricingRules = true },
            slab2 with { ApplyMultiplePricingRules = true }).ShouldBeFalse();

        // Deleted slab rule partitioning: unlinked deleted, linked disabled, kept untouched
        var keptSlab = Guid.NewGuid();
        var deletedSlab1 = Guid.NewGuid();
        var deletedSlab2 = Guid.NewGuid();
        var keptRule = Guid.NewGuid();
        var unlinkedRule = Guid.NewGuid();
        var linkedActiveRule = Guid.NewGuid();
        var linkedAlreadyDisabledRule = Guid.NewGuid();

        var (toDelete, toDisable) = PromotionalScheme.PartitionDeletedSlabPricingRules(
            existingRules: new[]
            {
                (keptRule, (Guid?)keptSlab, false),
                (unlinkedRule, (Guid?)deletedSlab1, false),
                (linkedActiveRule, (Guid?)deletedSlab2, false),
                (linkedAlreadyDisabledRule, (Guid?)deletedSlab2, true)
            },
            currentSlabIds: new HashSet<Guid> { keptSlab },
            linkedPricingRuleIds: new HashSet<Guid> { linkedActiveRule, linkedAlreadyDisabledRule });

        toDelete.ShouldBe(new[] { unlinkedRule });
        toDisable.ShouldBe(new[] { linkedActiveRule });
    }

    [Fact]
    public void PR63189_PickList_PreservesUseSerialBatchFieldsAndResolvesWorkOrderReservation()
    {
        var workOrderId = Guid.NewGuid();
        var (useFields, reservedWo) = PickListItem.ResolveMappedItemSerialBatchSettings(
            locationUseSerialBatchFields: true,
            pickListWorkOrderId: workOrderId);

        useFields.ShouldBeTrue();
        reservedWo.ShouldBe(workOrderId);

        // Also verify SerialAndBatchBundle recognizes Pick List -> work_order mapping
        var resolved = SerialAndBatchBundle.ResolveReservedSourceVoucherIdsForSerialLookup(
            "Pick List",
            againstSalesOrderId: null,
            voucherRowLinkedSourceId: workOrderId);
        resolved.ShouldBe(new[] { workOrderId });
    }

    [Fact]
    public void PR63172_FilterAvailableSerialNosToReserve_AllowsReReservingReturnedSerialFromPartlyDeliveredSre()
    {
        // SRE reserved 2 serials (SN-001, SN-002):
        // SN-001 was delivered (EntryDeliveredQty=1 == EntryQty=1) and later returned to warehouse -> AVAILABLE!
        // SN-002 is still undelivered (EntryDeliveredQty=0 < EntryQty=1) -> STILL RESERVED!
        var warehouseSerials = new[] { "SN-001", "SN-002", "SN-003" };
        var existingReservations = new[]
        {
            new ReservedSerialAllocationRow("SN-001", SreReservedQty: 2m, SreDeliveredQty: 1m, EntryQty: 1m, EntryDeliveredQty: 1m),
            new ReservedSerialAllocationRow("SN-002", SreReservedQty: 2m, SreDeliveredQty: 1m, EntryQty: 1m, EntryDeliveredQty: 0m)
        };

        var available = StockReservationManager.FilterAvailableSerialNosToReserve(warehouseSerials, existingReservations);

        available.ShouldBe(new[] { "SN-001", "SN-003" });
    }
}
