using System;
using System.Collections.Generic;
using MyERP.Assets.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Tax.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 318):
/// - PR #61833 (ed6532f391): SalesPartner commission rate resolution on partner change/clear and route uniqueness
/// - PR #63249 (d65cbf84de): Block Update Items on Ordered, Stopped, and Expired Supplier Quotations
/// - PR #63296 (8576b37c0b): Allow billing remaining unbilled PO amount after full qty is billed with 0 mapped qty
/// - PR #62629 (02c88c5217): Derive Asset PurchaseAmount from linked purchase row net/valuation amount
/// - PR #62478 (17ab211b05): Reject Deduct tax rows with category Valuation unless grandfathered from submitted source
/// </summary>
public class UpstreamBatch318ParityTests
{
    [Fact]
    public void SalesPartner_CommissionResolutionAndUniqueRoute_FollowPR61833()
    {
        var partnerId = Guid.NewGuid();

        // Cleared sales partner -> commission rate becomes 0
        SalesPartner.ResolveDocumentCommissionRate(null, 5m, 10m).ShouldBe(0m);

        // Partner changed without editing commission_rate -> refreshes to new partner's default rate (12%)
        SalesPartner.ResolveDocumentCommissionRate(partnerId, 5m, 12m, salesPartnerChanged: true, commissionRateChanged: false)
            .ShouldBe(12m);

        // Partner changed WITH explicit commission_rate edit -> honors user's rate (7.5%)
        SalesPartner.ResolveDocumentCommissionRate(partnerId, 7.5m, 12m, salesPartnerChanged: true, commissionRateChanged: true)
            .ShouldBe(7.5m);

        // Out-of-range commission rate rejected
        Should.Throw<BusinessException>(() =>
            SalesPartner.ResolveDocumentCommissionRate(partnerId, 120m, 10m))
            .Code.ShouldBe(MyERPDomainErrorCodes.InvalidCommissionRate);

        // Duplicate route across another Sales Partner rejected
        var ex = Should.Throw<BusinessException>(() =>
            SalesPartner.ValidateUniqueRoute("partners/acme", new[] { "partners/acme", "partners/beta" }));
        ex.Data["detail"]!.ToString()!.ShouldContain("partners/acme");
        Should.NotThrow(() =>
            SalesPartner.ValidateUniqueRoute("partners/gamma", new[] { "partners/acme", "partners/beta" }));
    }

    [Fact]
    public void SupplierQuotation_ValidateCanUpdateItems_BlocksOrderedStoppedExpired()
    {
        foreach (var blocked in new[] { "Ordered", "Stopped", "Expired" })
        {
            var ex = Should.Throw<BusinessException>(() =>
                SupplierQuotation.ValidateCanUpdateItems("SQ-318", blocked));
            ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
            ex.Data["detail"]!.ToString()!.ShouldContain(blocked);
        }

        Should.NotThrow(() => SupplierQuotation.ValidateCanUpdateItems("SQ-318", "Submitted"));
    }

    [Fact]
    public void PurchaseOrder_RemainingAmountBillingAfterFullQtyBilled_FollowsPR63296()
    {
        // Full qty already billed (10/10), but billedAmt (800) < amount (1000) -> still eligible with mapped qty 0
        PurchaseOrder.IsRowEligibleForPurchaseInvoiceMapping(
            qty: 10m, billedAndMappedQty: 10m, amount: 1000m, billedAmt: 800m, isAlreadyMappedInTarget: false)
            .ShouldBeTrue();
        PurchaseOrder.CalculateMappedPurchaseInvoiceQty(10m, 10m).ShouldBe(0m);

        // Already mapped in current target invoice -> NOT eligible again
        PurchaseOrder.IsRowEligibleForPurchaseInvoiceMapping(
            qty: 10m, billedAndMappedQty: 10m, amount: 1000m, billedAmt: 800m, isAlreadyMappedInTarget: true)
            .ShouldBeFalse();

        // Both qty and full amount billed -> NOT eligible
        PurchaseOrder.IsRowEligibleForPurchaseInvoiceMapping(
            qty: 10m, billedAndMappedQty: 10m, amount: 1000m, billedAmt: 1000m, isAlreadyMappedInTarget: false)
            .ShouldBeFalse();

        // Closed row -> never eligible
        PurchaseOrder.IsRowEligibleForPurchaseInvoiceMapping(
            qty: 10m, billedAndMappedQty: 0m, amount: 1000m, billedAmt: 0m, isAlreadyMappedInTarget: false, isClosed: true)
            .ShouldBeFalse();
    }

    [Fact]
    public void Asset_DerivePurchaseAmountFromPurchaseRow_FollowsPR62629()
    {
        // Net purchase amount matches base_net_rate * qty (500 * 2 = 1000) -> preserves 1000
        Asset.DerivePurchaseAmountFromPurchaseRow(
            netPurchaseAmount: 1000m, assetQuantity: 2m, rowBaseNetRate: 500m, rowValuationRate: 550m, rowConversionFactor: 1m)
            .ShouldBe(1000m);

        // Net purchase amount differs from both net and valuation -> derives valuationRate * cf * qty (600 * 1 * 2 = 1200)
        Asset.DerivePurchaseAmountFromPurchaseRow(
            netPurchaseAmount: 950m, assetQuantity: 2m, rowBaseNetRate: 500m, rowValuationRate: 600m, rowConversionFactor: 1m)
            .ShouldBe(1200m);
    }

    [Fact]
    public void TaxesAndTotalsService_ValidateNoDeductWithValuationTaxes_FollowsPR62478()
    {
        var taxAcct = Guid.NewGuid();
        var grandfatheredAcct = Guid.NewGuid();

        TaxesAndTotalsService.IsDeductWithValuationCategory("Valuation", "Deduct").ShouldBeTrue();
        TaxesAndTotalsService.IsDeductWithValuationCategory("Valuation", "Add").ShouldBeFalse();
        TaxesAndTotalsService.IsDeductWithValuationCategory("Total", "Deduct").ShouldBeFalse();

        // New Deduct + Valuation tax row is rejected
        var ex = Should.Throw<BusinessException>(() =>
            TaxesAndTotalsService.ValidateNoDeductWithValuationTaxes(
                new[] { (RowIndex: 1, AccountId: taxAcct, TaxCategory: (string?)"Valuation", AddDeductTax: (string?)"Deduct") }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("Row 1");

        // Same account grandfathered from a submitted source document is allowed
        Should.NotThrow(() =>
            TaxesAndTotalsService.ValidateNoDeductWithValuationTaxes(
                new[] { (RowIndex: 1, AccountId: grandfatheredAcct, TaxCategory: (string?)"Valuation", AddDeductTax: (string?)"Deduct") },
                new HashSet<Guid> { grandfatheredAcct }));
    }
}
