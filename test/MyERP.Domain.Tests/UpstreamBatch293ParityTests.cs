using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyERP.Accounting.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Tax.Entities;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.Domain.Repositories;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 293 upstream ERPNext fixes:
/// - PR #72546 (putaway_rule.py / buying_controller.py / selling_controller.py / stock_entry.py / subcontracting_receipt.py):
///   check putaway capacity against net incoming stock movements across all receiving vouchers
/// - PR #72408 (putaway_rule.py / purchase_receipt.py / stock_entry.py):
///   refuse submit when putaway rules no longer fit saved qty, check remainder in both UOMs,
///   preserve pass-through row target warehouse &amp; rejected qty, refuse rounding shortfall splits
/// - PR #71518 (accounts/utils.py): round payment ledger amounts like GL Entries before subtraction
/// - PR #71714 (pricing_rule.py / accounts_controller.py / taxes_and_totals.py):
///   keep validate-only pricing rules from changing the row or clearing manual margins
/// - PR #71715 (party.py / buying.js / party.js): use supplier's master group and dispatch address for tax rules
/// - PR #71716 (party.py / taxes.py): reset tax template to POS/company fallback (or null) on party change without tax rule
/// - PR #71718 (payment_schedule.py): set due date after building the payment schedule
/// - PR #72572 (accounts_receivable.py): show draft payments in separate PDC (Draft) column and keep rest of credit after partial refund
/// </summary>
public class UpstreamBatch293ParityTests
{
    #region PR #72546 — Putaway Capacity Validation Across All Receiving Vouchers

    [Fact]
    public async Task PutawayCapacity_RejectsOverCapacityAndNetsSameWarehouseMovements_PR72546()
    {
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var whA = Guid.NewGuid();
        var whB = Guid.NewGuid();

        var ruleA = new PutawayRule(Guid.NewGuid(), companyId, whA)
        {
            ItemId = itemId,
            StockCapacity = 10m,
            Priority = 1,
            IsEnabled = true,
        };
        var disabledRuleB = new PutawayRule(Guid.NewGuid(), companyId, whB)
        {
            ItemId = itemId,
            StockCapacity = 1m,
            Priority = 1,
            IsEnabled = false,
        };

        var binA = new Bin(Guid.NewGuid(), itemId, whA) { ActualQty = 6m }; // 4 free space

        var ruleRepo = Substitute.For<IRepository<PutawayRule, Guid>>();
        ruleRepo.GetQueryableAsync().Returns(new[] { ruleA, disabledRuleB }.AsQueryable());

        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(new[] { binA }.AsQueryable());

        var service = new PutawayService(ruleRepo, binRepo);

        // 1. Over-capacity incoming stock (e.g. Sales Return / Subcontracting Receipt bringing 5 into whA with only 4 free) throws
        var ex = await Should.ThrowAsync<BusinessException>(() =>
            service.ValidatePutawayCapacityAsync(companyId, new[]
            {
                new PutawayStockMovement(itemId, whA, 5m),
            }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.PutawayRuleCapacityBelowStock);
        ex.Data["qty"].ShouldBe(5m);
        ex.Data["freeSpace"].ShouldBe(4m);

        // 2. Same-warehouse out + in nets to 0 (no net space consumed) -> allowed
        await service.ValidatePutawayCapacityAsync(companyId, new[]
        {
            new PutawayStockMovement(itemId, whA, -5m),
            new PutawayStockMovement(itemId, whA, 5m),
        });

        // 3. Disabled rule on whB is skipped even when incoming qty exceeds disabled rule's capacity
        await service.ValidatePutawayCapacityAsync(companyId, new[]
        {
            new PutawayStockMovement(itemId, whB, 50m),
        });

        // 4. Netting multiple rows into whA sums them (2 + 3 = 5 > 4 free) -> throws
        await Should.ThrowAsync<BusinessException>(() =>
            service.ValidatePutawayCapacityAsync(companyId, new[]
            {
                new PutawayStockMovement(itemId, whA, 2m),
                new PutawayStockMovement(itemId, whA, 3m),
            }));
    }

    #endregion

    #region PR #72408 — Putaway Submit Refusal, Dual-UOM Remainder & Rounding Shortfall

    [Fact]
    public async Task PutawaySubmitAndRounding_EnforcesSubmitCapacityDualUomRemainderAndShortfall_PR72408()
    {
        // Float residue zero in both UOMs -> not pending
        PutawayService.IsPutawayPending(0.00001m, 0.00001m, qtyPrecision: 3, stockQtyPrecision: 3).ShouldBeFalse();

        // Shortfall below stock precision but visible in row UOM -> still pending
        PutawayService.IsPutawayPending(0.01m, 0.00001m, qtyPrecision: 2, stockQtyPrecision: 2).ShouldBeTrue();

        // Shortfall below row precision but visible in stock UOM (e.g. conversion factor 1000) -> still pending
        PutawayService.IsPutawayPending(0.0001m, 0.1m, qtyPrecision: 2, stockQtyPrecision: 2).ShouldBeTrue();

        // Purchase Receipt rounds row qty BEFORE multiplying by conversion factor; Stock Entry does not
        PutawayService.CalculatePutawayRowStockQty(1.004m, 100m, isStockEntry: false, qtyPrecision: 2, stockQtyPrecision: 2)
            .ShouldBe(100m);
        PutawayService.CalculatePutawayRowStockQty(1.004m, 100m, isStockEntry: true, qtyPrecision: 2, stockQtyPrecision: 2)
            .ShouldBe(100.4m);

        // Rounded split sum less than row stock qty -> throws
        var shortfallEx = Should.Throw<BusinessException>(() =>
            PutawayService.ValidatePutawayRoundingShortfall(
                rowIndex: 1,
                itemCode: "ITEM-01",
                expectedStockQty: 1.00m,
                allocatedStockQty: 0.99m,
                stockQtyPrecision: 2));
        shortfallEx.Code.ShouldBe(MyERPDomainErrorCodes.PutawayRuleCapacityBelowStock);
        shortfallEx.Data["detail"]!.ToString()!.ShouldContain("After rounding");

        // Exact match does not throw
        PutawayService.ValidatePutawayRoundingShortfall(1, "ITEM-01", 1.00m, 1.00m, stockQtyPrecision: 2);

        // Unassigned allocations: draft allows warning flow, submit refuses
        var allocationsWithUnassigned = new List<PutawayAllocation>
        {
            new() { ItemId = Guid.NewGuid(), WarehouseId = Guid.NewGuid(), Qty = 6m, IsUnallocated = false },
            new() { ItemId = Guid.NewGuid(), WarehouseId = Guid.Empty, Qty = 4m, IsUnallocated = true },
        };
        PutawayService.ValidatePutawayUnassignedOnSubmit(onSubmit: false, allocationsWithUnassigned);
        var submitEx = Should.Throw<BusinessException>(() =>
            PutawayService.ValidatePutawayUnassignedOnSubmit(onSubmit: true, allocationsWithUnassigned));
        submitEx.Code.ShouldBe(MyERPDomainErrorCodes.PutawayRuleCapacityBelowStock);

        // Pass-through row whose accepted qty rounds to zero preserves target warehouse & rejected qty
        var companyId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var targetWh = Guid.NewGuid();
        var rule = new PutawayRule(Guid.NewGuid(), companyId, Guid.NewGuid())
        {
            ItemId = itemId,
            StockCapacity = 100m,
            Priority = 1,
            IsEnabled = true,
        };
        var ruleRepo = Substitute.For<IRepository<PutawayRule, Guid>>();
        ruleRepo.GetQueryableAsync().Returns(new[] { rule }.AsQueryable());
        var binRepo = Substitute.For<IRepository<Bin, Guid>>();
        binRepo.GetQueryableAsync().Returns(Array.Empty<Bin>().AsQueryable());

        var putawayService = new PutawayService(ruleRepo, binRepo);
        var result = await putawayService.AllocateBatchAsync(companyId, new[]
        {
            new PutawayBatchItem
            {
                ItemId = itemId,
                Qty = 0.00001m, // rounds to 0 at precision 4
                RejectedQty = 3m,
                TargetWarehouseId = targetWh,
                ConversionFactor = 1m,
            },
        });
        result.Count.ShouldBe(1);
        result[0].WarehouseId.ShouldBe(targetWh);
        result[0].RejectedQty.ShouldBe(3m);
        result[0].IsUnallocated.ShouldBeFalse();
    }

    #endregion

    #region PR #71518 — PLE Rounding Matches GL Entries

    [Fact]
    public void PaymentLedger_RoundsDebitAndCreditBeforeSubtractionLikeGlEntries_PR71518()
    {
        // Unrounded diff: 100.004 - 50.004 = 50.000; vs 100.006 - 50.004 = 50.002 -> rounded individually: 100.01 - 50.00 = 50.01
        PaymentLedgerService.CalculatePaymentLedgerAmountFromGl(100.006m, 50.004m, isPayable: false, isCancel: false, currencyPrecision: 2)
            .ShouldBe(50.01m);

        // Payable direction: credit - debit
        PaymentLedgerService.CalculatePaymentLedgerAmountFromGl(50.004m, 100.006m, isPayable: true, isCancel: false, currencyPrecision: 2)
            .ShouldBe(50.01m);

        // Cancel negates rounded result
        PaymentLedgerService.CalculatePaymentLedgerAmountFromGl(100.006m, 50.004m, isPayable: false, isCancel: true, currencyPrecision: 2)
            .ShouldBe(-50.01m);
    }

    #endregion

    #region PR #71714 — Validate-Only Pricing Rules Leave Row Unchanged

    [Fact]
    public void PricingRule_ValidateOnlyRulesDoNotMutateRowOrClearManualMargin_PR71714()
    {
        var rules = new[]
        {
            (Name: "ValidateOnlyRule", ValidateOnly: true),
            (Name: "ActiveDiscountRule", ValidateOnly: false),
        };

        var applicable = PricingRuleApplicationService.FilterApplicablePricingRules(
            ignorePricingRule: false, rules, r => r.ValidateOnly);
        applicable.Count.ShouldBe(1);
        applicable[0].Name.ShouldBe("ActiveDiscountRule");

        // ignore_pricing_rule returns empty
        PricingRuleApplicationService.FilterApplicablePricingRules(
            ignorePricingRule: true, rules, r => r.ValidateOnly).ShouldBeEmpty();

        // Validate-only rule leaves manual margin untouched (hasRuleToApply == false)
        PricingRuleApplicationService.ShouldResetManualMarginOnPricingRules(hasRuleToApply: false, hasRuleMargin: false)
            .ShouldBeFalse();
        // Active rule without margin clears manual margin
        PricingRuleApplicationService.ShouldResetManualMarginOnPricingRules(hasRuleToApply: true, hasRuleMargin: false)
            .ShouldBeTrue();
        // Active rule with its own margin keeps rule margin
        PricingRuleApplicationService.ShouldResetManualMarginOnPricingRules(hasRuleToApply: true, hasRuleMargin: true)
            .ShouldBeFalse();

        // Calculate rule rate: 100 + 10% margin = 110; then 10% discount = 99
        var ruleRate = PricingRuleApplicationService.CalculatePricingRuleRate(
            priceListRate: 100m,
            rateOrDiscount: "Discount Percentage",
            ruleRate: 0m,
            ruleDiscountPercentage: 10m,
            ruleDiscountAmount: 0m,
            marginType: "Percentage",
            marginRateOrAmount: 10m);
        ruleRate.ShouldBe(99m);

        // Lower or equal rate satisfies validate-only rule; strictly higher rate misses it
        PricingRuleApplicationService.IsValidateOnlyPricingRuleSatisfied(95m, ruleRate).ShouldBeTrue();
        PricingRuleApplicationService.IsValidateOnlyPricingRuleSatisfied(99m, ruleRate).ShouldBeTrue();
        PricingRuleApplicationService.IsValidateOnlyPricingRuleSatisfied(100m, ruleRate).ShouldBeFalse();

        // Zero price list rate yields null rule rate -> satisfied (nothing to evaluate)
        var zeroRate = PricingRuleApplicationService.CalculatePricingRuleRate(0m, "Discount Percentage", 0m, 10m, 0m);
        zeroRate.ShouldBeNull();
        PricingRuleApplicationService.IsValidateOnlyPricingRuleSatisfied(50m, zeroRate).ShouldBeTrue();
    }

    #endregion

    #region PR #71715 & PR #71716 — Supplier Group/Dispatch Address & Fallback Tax Template on Party Change

    [Fact]
    public void TaxRule_UsesSupplierDispatchAddressAndMasterGroupAndResetsFallbackTemplate_PR71715_PR71716()
    {
        // PR #71715: Supplier shipping address -> dispatchAddress (or supplierAddress when no dispatch_address field)
        TaxRule.ResolveTaxRuleShippingAddress("Supplier", "CUST-SHIP", "SUP-DISPATCH", hasDispatchAddressField: true, supplierAddress: "SUP-BILL")
            .ShouldBe("SUP-DISPATCH");
        TaxRule.ResolveTaxRuleShippingAddress("Supplier", "CUST-SHIP", null, hasDispatchAddressField: false, supplierAddress: "SUP-BILL")
            .ShouldBe("SUP-BILL");
        TaxRule.ResolveTaxRuleShippingAddress("Customer", "CUST-SHIP", "SUP-DISPATCH")
            .ShouldBe("CUST-SHIP");

        // PR #71715: Supplier group falls back to Supplier master group on Purchase Receipt / Supplier Quotation
        TaxRule.ResolveTaxRuleSupplierGroup("Supplier", explicitSupplierGroup: null, supplierMasterGroup: "Hardware")
            .ShouldBe("Hardware");
        TaxRule.ResolveTaxRuleSupplierGroup("Supplier", explicitSupplierGroup: "Local", supplierMasterGroup: "Hardware")
            .ShouldBe("Local");
        TaxRule.ResolveTaxRuleSupplierGroup("Customer", explicitSupplierGroup: null, supplierMasterGroup: "Hardware")
            .ShouldBeNull();

        // PR #71716: Party change without matching Tax Rule resets template to POS > Company Default > null
        var posFallback = TaxRule.ResolveFallbackTaxTemplateOnPartyChange(
            fallbackTaxTemplate: true,
            hasMatchedTaxRuleTemplate: false,
            matchedTaxRuleTemplate: null,
            posProfileTaxTemplate: "POS-SST-6",
            companyDefaultTaxTemplate: "COMP-SST-8");
        posFallback.ShouldBe((true, "POS-SST-6"));

        var compFallback = TaxRule.ResolveFallbackTaxTemplateOnPartyChange(
            fallbackTaxTemplate: true,
            hasMatchedTaxRuleTemplate: false,
            matchedTaxRuleTemplate: null,
            posProfileTaxTemplate: null,
            companyDefaultTaxTemplate: "COMP-SST-8");
        compFallback.ShouldBe((true, "COMP-SST-8"));

        var clearStale = TaxRule.ResolveFallbackTaxTemplateOnPartyChange(
            fallbackTaxTemplate: true,
            hasMatchedTaxRuleTemplate: false,
            matchedTaxRuleTemplate: null,
            posProfileTaxTemplate: null,
            companyDefaultTaxTemplate: null);
        clearStale.ShouldBe((true, (string?)null));

        // Non-party-change call without matched rule does NOT overwrite existing template
        var noOverwrite = TaxRule.ResolveFallbackTaxTemplateOnPartyChange(
            fallbackTaxTemplate: false,
            hasMatchedTaxRuleTemplate: false,
            matchedTaxRuleTemplate: null,
            posProfileTaxTemplate: "POS-SST-6",
            companyDefaultTaxTemplate: "COMP-SST-8");
        noOverwrite.ShouldBe((false, (string?)null));
    }

    #endregion

    #region PR #71718 — Set Due Date After Building Payment Schedule

    [Fact]
    public void PaymentSchedule_BuildsScheduleBeforeResolvingDueDate_PR71718()
    {
        var service = new PaymentScheduleValidationService();
        var postingDate = new DateTime(2026, 12, 1);
        var entries = new[]
        {
            new PaymentScheduleInput { DueDate = new DateTime(2026, 12, 15), InvoicePortion = 40m, PaymentAmount = 0m },
            new PaymentScheduleInput { DueDate = new DateTime(2027, 1, 15), InvoicePortion = 60m, PaymentAmount = 0m },
        };

        var (schedule, dueDate) = service.BuildScheduleAndResolveDueDate(entries, grandTotal: 1000m, postingDate: postingDate);

        schedule.Count.ShouldBe(2);
        schedule[0].PaymentAmount.ShouldBe(400m);
        schedule[1].PaymentAmount.ShouldBe(600m);
        dueDate.ShouldBe(new DateTime(2027, 1, 15));
    }

    #endregion

    #region PR #72572 — AR/AP Draft PDC Column & Partial Refund Credit Allocation

    [Fact]
    public void AgingReport_SeparatesFutureAndDraftPdcPaymentsAndKeepsCreditAfterPartialRefund_PR72572()
    {
        // Positive invoice outstanding: 1000; submitted future payment 400 + draft PDC 350 -> remaining 250
        var positivePayments = new[]
        {
            new AgingPendingPayment { IsDraft = false, Amount = 400m, BaseAmount = 400m, Reference = "PE-FUT-1", PostingDate = new DateTime(2027, 1, 10) },
            new AgingPendingPayment { IsDraft = true, Amount = 350m, BaseAmount = 350m, Reference = "PDC-DRAFT-1", PostingDate = new DateTime(2027, 1, 20) },
        };
        var posResult = AgingBucketService.AllocateFutureAndDraftPayments(1000m, positivePayments);
        posResult.FutureAmount.ShouldBe(400m);
        posResult.FutureRef.ShouldBe("PE-FUT-1/2027-01-10");
        posResult.DraftPaymentAmount.ShouldBe(350m);
        posResult.DraftPaymentRef.ShouldBe("PDC-DRAFT-1/2027-01-20");
        posResult.RemainingBalance.ShouldBe(250m);

        // Negative credit outstanding (-500) with partial draft refund (-200) -> keeps remaining credit (-300)
        var creditRefundPayments = new[]
        {
            new AgingPendingPayment { IsDraft = true, Amount = -200m, BaseAmount = -200m, Reference = "REFUND-1", PostingDate = new DateTime(2027, 1, 25) },
        };
        var creditResult = AgingBucketService.AllocateFutureAndDraftPayments(-500m, creditRefundPayments);
        creditResult.FutureAmount.ShouldBe(0m);
        creditResult.DraftPaymentAmount.ShouldBe(-200m);
        creditResult.RemainingBalance.ShouldBe(-300m);
    }

    #endregion
}
