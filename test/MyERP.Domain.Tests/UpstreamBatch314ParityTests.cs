using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 314):
/// - PR #63804 (8192a7ea4f): Preserve rounding remainder when reconciling advances without writing off over-allocations
/// - PR #63813 (3884d3de2d): Allow non-coupon Rate Pricing Rule removal without Item Price while keeping coupon Rate guard
/// - PR #63744 (f6f52fbb27): Customer disabled internal check, primary Contact/Address link validation, loyalty write permission, and active address fallback
/// - PR #62568 (f93f4ffd23): Explode non-phantom sub-assemblies per good unit after process loss
/// - PR #62336 (b17c2a4448): Validate UOM conversion factors (positive, distinct UOMs, bidirectional duplicates, missing stock item UOM factor)
/// </summary>
public class UpstreamBatch314ParityTests
{
    [Fact]
    public void PaymentEntry_CalculateUnallocatedAmountAndRounding_PreservesAdvanceRounding()
    {
        // Rounded-up advance fully allocated: baseAmount=100, exchangeRate=3.0 -> rounded payment balance = 33.33
        // Allocated 33.33 at rate 3.0003 -> baseTotalAllocated=100.01 -> baseUnallocated=-0.01 (negative rounding!)
        // totalAllocatedAmount (33.33) <= rounded balance (33.33), so rounding remainder (-0.01) is preserved (not zeroed)
        var (unallocated, roundingAdj) = PaymentEntry.CalculateUnallocatedAmountAndRounding(
            PaymentType.Receive,
            baseAmount: 100m,
            deductions: 0m,
            baseTotalAllocatedAmount: 100.01m,
            includedTaxes: 0m,
            totalAllocatedAmount: 33.33m,
            exchangeRate: 3m);

        unallocated.ShouldBe(0m);
        roundingAdj.ShouldBe(-0.01m);

        // Over-allocation exceeding rounded payment balance (33.34 > 33.33) -> must NOT write off as rounding (returns 0)
        var (overUnalloc, overRounding) = PaymentEntry.CalculateUnallocatedAmountAndRounding(
            PaymentType.Receive,
            baseAmount: 100m,
            deductions: 0m,
            baseTotalAllocatedAmount: 100.02m,
            includedTaxes: 0m,
            totalAllocatedAmount: 33.34m,
            exchangeRate: 3m);

        overUnalloc.ShouldBe(0m);
        overRounding.ShouldBe(0m);

        // Pay entry flips rounding sign
        var (_, payRounding) = PaymentEntry.CalculateUnallocatedAmountAndRounding(
            PaymentType.Pay,
            baseAmount: 100m,
            deductions: 0m,
            baseTotalAllocatedAmount: 100.01m,
            includedTaxes: 0m,
            totalAllocatedAmount: 33.33m,
            exchangeRate: 3m);

        payRounding.ShouldBe(0.01m);
    }

    [Fact]
    public void PricingRuleApplicationService_RateRuleRemovalWithoutItemPrice_FollowsPR63813()
    {
        // Non-coupon Rate rule removed without Item Price -> preserves row's existing price_list_rate
        PricingRuleApplicationService.ResolvePriceListRateAfterRateRuleRemoval(
            itemCode: "ITEM-A",
            existingRowPriceListRate: 75m,
            fetchedItemPriceListRate: null,
            anyRemovedRateRuleIsCouponBased: false).ShouldBe(75m);

        // Coupon-based Rate rule removed without Item Price -> throws requiring an Item Price
        var ex = Should.Throw<BusinessException>(() =>
            PricingRuleApplicationService.ResolvePriceListRateAfterRateRuleRemoval(
                itemCode: "ITEM-A",
                existingRowPriceListRate: 75m,
                fetchedItemPriceListRate: null,
                anyRemovedRateRuleIsCouponBased: true));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("ITEM-A");

        // Fresh Item Price overrides existing row rate regardless of coupon flag
        PricingRuleApplicationService.ResolvePriceListRateAfterRateRuleRemoval(
            itemCode: "ITEM-A",
            existingRowPriceListRate: 75m,
            fetchedItemPriceListRate: 90m,
            anyRemovedRateRuleIsCouponBased: true).ShouldBe(90m);
    }

    [Fact]
    public void Customer_ValidationLoyaltyAndMappingGuards_FollowPR63744()
    {
        // Disabled internal customer does not trigger uniqueness conflict
        Customer.ShouldEnforceUniqueInternalCustomer(isInternalCustomer: true, isDisabled: false).ShouldBeTrue();
        Customer.ShouldEnforceUniqueInternalCustomer(isInternalCustomer: true, isDisabled: true).ShouldBeFalse();

        // Primary Contact/Address link validation allows Customer link or Lead/Opportunity/Prospect on new customer
        var leadLinks = new HashSet<(string, string)> { ("Lead", "LEAD-001") };
        Should.NotThrow(() => Customer.ValidatePrimaryEntityLink(
            "Acme Corp", "Contact", "CONT-001", isNewCustomer: true, leadLinks, leadName: "LEAD-001"));

        var ex = Should.Throw<BusinessException>(() => Customer.ValidatePrimaryEntityLink(
            "Acme Corp", "Address", "ADDR-OTHER", isNewCustomer: false, leadLinks));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("ADDR-OTHER");

        // Loyalty auto-assignment requires Customer write permission
        Customer.ShouldAutoAssignSingleLoyaltyProgram(hasCustomerWritePermission: true, matchingProgramCount: 1).ShouldBeTrue();
        Customer.ShouldAutoAssignSingleLoyaltyProgram(hasCustomerWritePermission: false, matchingProgramCount: 1).ShouldBeFalse();
        Customer.ShouldAutoAssignSingleLoyaltyProgram(hasCustomerWritePermission: true, matchingProgramCount: 2).ShouldBeFalse();

        // Disabled primary address falls back to default active address
        var primaryAddr = Guid.NewGuid();
        var defaultAddr = Guid.NewGuid();
        Customer.ResolveMappedCustomerAddress(primaryAddr, primaryAddressDisabled: false, defaultAddr).ShouldBe(primaryAddr);
        Customer.ResolveMappedCustomerAddress(primaryAddr, primaryAddressDisabled: true, defaultAddr).ShouldBe(defaultAddr);
    }

    [Fact]
    public void BomCostPropagationService_ExplodedQtyConsumedPerUnit_AccountsForProcessLoss()
    {
        // BOM qty = 10, process_loss_qty = 2 -> good_qty = 8; raw material stock_qty = 16 -> 16 / 8 = 2 per good unit
        BomCostPropagationService.CalculateExplodedQtyConsumedPerUnit(
            itemStockQty: 16m,
            bomQuantity: 10m,
            bomProcessLossQty: 2m,
            isPhantomBom: false).ShouldBe(2m);

        // Phantom BOM ignores process_loss_qty and divides by gross bomQuantity (16 / 10 = 1.6)
        BomCostPropagationService.CalculateExplodedQtyConsumedPerUnit(
            itemStockQty: 16m,
            bomQuantity: 10m,
            bomProcessLossQty: 2m,
            isPhantomBom: true).ShouldBe(1.6m);
    }

    [Fact]
    public void UomConversion_ValidationAndMissingStockFactorGuard_FollowPR62336()
    {
        // Same FromUom and ToUom rejected by Validate()
        var sameUom = new UomConversion(Guid.NewGuid(), "Kg", "Kg", 1m);
        var sameEx = Should.Throw<BusinessException>(() => sameUom.Validate());
        sameEx.Data["detail"]!.ToString()!.ShouldContain("different");

        // Reverse-direction duplicate (Gram -> Kg when Kg -> Gram exists) rejected
        var reverseDup = new UomConversion(Guid.NewGuid(), "Gram", "Kg", 0.001m);
        var existing = new[] { (Guid.NewGuid(), "Kg", "Gram") };
        var dupEx = Should.Throw<BusinessException>(() => reverseDup.Validate(existing));
        dupEx.Data["detail"]!.ToString()!.ShouldContain("already exists");

        // Distinct pair passes
        var valid = new UomConversion(Guid.NewGuid(), "Box", "Nos", 12m);
        Should.NotThrow(() => valid.Validate(existing));

        // Missing UOM conversion factor throws for stock items when throwIfMissing=true, returns 1 for non-stock
        var missingEx = Should.Throw<BusinessException>(() =>
            UomConversionService.ResolveConversionFactorOrThrow("ITEM-STOCK", "Box", "Nos", resolvedFactor: null, isStockItem: true, throwIfMissing: true));
        missingEx.Data["detail"]!.ToString()!.ShouldContain("Box");

        UomConversionService.ResolveConversionFactorOrThrow("ITEM-SVC", "Box", "Nos", resolvedFactor: null, isStockItem: false, throwIfMissing: true)
            .ShouldBe(1m);
        UomConversionService.ResolveConversionFactorOrThrow("ITEM-STOCK", "Nos", "Nos", resolvedFactor: null, isStockItem: true, throwIfMissing: true)
            .ShouldBe(1m);
    }
}
