using System;
using System.Collections.Generic;
using MyERP.Accounting.Entities;
using MyERP.Inventory;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Sales.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream Batch 325 parity tests covering ERPNext PRs:
/// #63079 (post perpetual stock GL for zero-price Standard Cost Purchase Receipts and Purchase Invoices),
/// #63143 (set enable_deferred_revenue from Item master when mapping Sales Order -> Sales Invoice),
/// #62983 (compute booked weighted exchange rate from multi-currency Journal Entry party rows on Payment Entry),
/// #63117 (enforce Item.MaxDiscount ceiling on both percentage AND amount-based discounts),
/// #63163 (accept template item's default BOM for variant finished goods in subcontracting).
/// </summary>
public class UpstreamBatch325ParityTests
{
    [Fact]
    public void PR63079_ZeroPriceStandardCostPurchases_PostGlWhenStockValueDifferenceIsNonZero()
    {
        // Purchase Receipt: qty=5, valuation_rate=0 (zero-price PO), standard cost SLE diff=250 -> MUST post GL!
        PurchaseReceipt.ShouldPostPerpetualStockGlEntry(
            qty: 5m,
            valuationRate: 0m,
            stockValueDifference: 250m,
            isReturn: false,
            isPerpetualInventory: true,
            isStockItem: true,
            isFixedAsset: false,
            hasPurchaseInvoice: false).ShouldBeTrue();

        // Zero price AND zero stock value difference -> no GL
        PurchaseReceipt.ShouldPostPerpetualStockGlEntry(
            qty: 5m,
            valuationRate: 0m,
            stockValueDifference: 0m,
            isReturn: false,
            isPerpetualInventory: true,
            isStockItem: true,
            isFixedAsset: false,
            hasPurchaseInvoice: false).ShouldBeFalse();

        // Purchase Invoice with update_stock=true: baseNetAmount=0, valuationRate=0, voucherWiseStockValue=250 -> MUST post GL!
        PurchaseInvoice.ShouldPostItemGlEntry(
            baseNetAmount: 0m,
            updateStock: true,
            valuationRate: 0m,
            voucherWiseStockValue: 250m).ShouldBeTrue();

        // Purchase Invoice without update_stock: baseNetAmount=0 -> no GL
        PurchaseInvoice.ShouldPostItemGlEntry(
            baseNetAmount: 0m,
            updateStock: false,
            valuationRate: 0m,
            voucherWiseStockValue: 250m).ShouldBeFalse();
    }

    [Fact]
    public void PR63143_SalesOrder_PropagatesDeferredRevenueFromItemMasterToMappedSalesInvoiceItem()
    {
        var deferredAccountId = Guid.NewGuid();
        var enabled = SalesOrder.ResolveMappedInvoiceItemDeferredRevenue(true, deferredAccountId);
        enabled.EnableDeferredRevenue.ShouldBeTrue();
        enabled.DeferredRevenueAccountId.ShouldBe(deferredAccountId);

        var disabled = SalesOrder.ResolveMappedInvoiceItemDeferredRevenue(false, deferredAccountId);
        disabled.EnableDeferredRevenue.ShouldBeFalse();
        disabled.DeferredRevenueAccountId.ShouldBeNull();
    }

    [Fact]
    public void PR62983_PaymentEntry_ComputesBookedWeightedExchangeRateFromMultiCurrencyJournalEntry()
    {
        var advanceDocTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Sales Order", "Purchase Order" };

        // Two unallocated/advance party rows with different booked rates:
        // Row 1: 100 USD @ 4.50 = 450 MYR (unreferenced)
        // Row 2: 100 USD @ 4.70 = 470 MYR (advance against Sales Order)
        // Row 3: 50 USD @ 5.00 = 250 MYR (already referencing Sales Invoice -> excluded!)
        // Weighted booked rate = (450 + 470) / (100 + 100) = 4.60
        var rows = new[]
        {
            new JournalEntryPartyExchangeRow(Debit: 450m, Credit: 0m, DebitInAccountCurrency: 100m, CreditInAccountCurrency: 0m, ReferenceType: null),
            new JournalEntryPartyExchangeRow(Debit: 470m, Credit: 0m, DebitInAccountCurrency: 100m, CreditInAccountCurrency: 0m, ReferenceType: "Sales Order"),
            new JournalEntryPartyExchangeRow(Debit: 250m, Credit: 0m, DebitInAccountCurrency: 50m, CreditInAccountCurrency: 0m, ReferenceType: "Sales Invoice")
        };

        PaymentEntry.CalculateJournalEntryPaymentExchangeRate(rows, advanceDocTypes).ShouldBe(4.60m);

        // Zero net account currency falls back to 1
        PaymentEntry.CalculateJournalEntryPaymentExchangeRate(Array.Empty<JournalEntryPartyExchangeRow>(), advanceDocTypes)
            .ShouldBe(1m);
    }

    [Fact]
    public void PR63117_DiscountCeilingValidationService_EnforcesMaxDiscountOnAmountDiscountsToo()
    {
        var svc = new DiscountCeilingValidationService(Substitute.For<IRepository<Item, Guid>>());
        var item = new Item(Guid.NewGuid(), Guid.NewGuid(), "ITEM-MAX", "Discounted Item", ItemType.Goods)
        {
            MaxDiscount = 10m
        };

        // 10% of 200 = 20 max discount amount -> 20 passes, 20.01 throws even when discountPercentage is 0!
        Should.NotThrow(() => svc.ValidateItemDiscount(item, discountPercentage: 0m, discountAmount: 20m, rateWithMargin: 200m));

        var ex = Should.Throw<BusinessException>(() =>
            svc.ValidateItemDiscount(item, discountPercentage: 0m, discountAmount: 20.01m, rateWithMargin: 200m));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.MaxDiscountExceeded);
    }

    [Fact]
    public void PR63163_SubcontractingBom_FallsBackToTemplateDefaultBomForVariantFinishedGoods()
    {
        var scBomId = Guid.NewGuid();
        var variantBomId = Guid.NewGuid();
        var templateBomId = Guid.NewGuid();

        SubcontractingBom.ResolveSubcontractedFgBom(scBomId, variantBomId, templateBomId).ShouldBe(scBomId);
        SubcontractingBom.ResolveSubcontractedFgBom(null, variantBomId, templateBomId).ShouldBe(variantBomId);
        SubcontractingBom.ResolveSubcontractedFgBom(null, null, templateBomId).ShouldBe(templateBomId);
        SubcontractingBom.ResolveSubcontractedFgBom(null, null, null).ShouldBeNull();
    }
}
