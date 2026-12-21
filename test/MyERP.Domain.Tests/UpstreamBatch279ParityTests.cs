using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.DomainServices;
using MyERP.Sales.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 279 upstream ERPNext fixes:
/// - PR #62631 &amp; #62638 (cheque_print_template.py): print bank_account_no (HTML-escaped) and cheque amount in bank account currency
/// - PR #62694 (pricing_rule/utils.py): preserve manual transaction discounts when coupon pricing rules do not match
/// - PR #62740 (pricing_rule/utils.py &amp; get_item_details.py): enforce buying/selling transaction type and keep normalized context across price list rows
/// - PR #61942 (asset/mapper.py): avoid double-scaling purchase_amount during asset split
/// - PR #62842 (serial_no_batch_selector.js): determine Stock Entry inward batch selection by missing source warehouse
/// - PR #62599 (quotation/mapper.py &amp; child_item_update.py): block cross-party/currency/company Get Items From Quotation and refresh ordered_qty on SO Update Items
/// - PR #62780 (production_plan/services/sub_assembly_queries.py): consume remaining sub-assembly stock across multiple Production Plan rows
/// </summary>
public class UpstreamBatch279ParityTests
{
    #region PRs #62631 & #62638 — Cheque Print Bank Account No & Bank Account Currency

    [Fact]
    public void ChequePrintTemplate_UsesBankAccountNoEscapedAndBankAccountCurrency_PR62631_PR62638()
    {
        var template = new ChequePrintTemplate(Guid.NewGuid(), "Maybank", ChequeSize.Regular, 20m, 9m);
        var html = template.GenerateHtmlTemplate();
        html.ShouldContain("{{ bank_account_no }}");
        html.ShouldNotContain("{{ account_no }}");

        ChequePrintTemplate.FormatEscapedBankAccountNo("ACC<123>&\"4\"").ShouldBe("ACC&lt;123&gt;&amp;&quot;4&quot;");

        var pay = ChequePrintTemplate.ResolveChequePrintAmountAndCurrency(
            "Pay", paidAmount: 500m, receivedAmount: 2200m, paidFromAccountCurrency: "USD", paidToAccountCurrency: "MYR");
        pay.ShouldBe((500m, "USD"));

        var receive = ChequePrintTemplate.ResolveChequePrintAmountAndCurrency(
            "Receive", paidAmount: 500m, receivedAmount: 2200m, paidFromAccountCurrency: "USD", paidToAccountCurrency: "MYR");
        receive.ShouldBe((2200m, "MYR"));
    }

    #endregion

    #region PRs #62694 & #62740 — Preserve Manual Discounts Without Coupon & Normalized Transaction Type

    [Fact]
    public void PricingRule_PreservesManualDiscountWhenCouponUnmatchedAndValidatesTransactionType_PR62694_PR62740()
    {
        var ruleId = Guid.NewGuid();

        // Coupon rule with no coupon selected -> preserves manual ApplyDiscountOn and 10% discount
        var preserved = PricingRuleApplicationService.ApplyTransactionDiscountRulePreservingManual(
            currentApplyDiscountOn: "Net Total",
            currentAdditionalDiscountPercentage: 10m,
            currentDiscountAmount: 0m,
            isCouponCodeBased: true,
            ruleId: ruleId,
            selectedCouponLinkedRuleId: null,
            ruleApplyDiscountOn: "Grand Total",
            ruleDiscountPercentage: 25m,
            ruleDiscountAmount: null);

        preserved.RuleApplied.ShouldBeFalse();
        preserved.ApplyDiscountOn.ShouldBe("Net Total");
        preserved.AdditionalDiscountPercentage.ShouldBe(10m);

        // Matching coupon rule -> applies rule ApplyDiscountOn and discount, clears conflicting field
        var applied = PricingRuleApplicationService.ApplyTransactionDiscountRulePreservingManual(
            currentApplyDiscountOn: "Net Total",
            currentAdditionalDiscountPercentage: 10m,
            currentDiscountAmount: 0m,
            isCouponCodeBased: true,
            ruleId: ruleId,
            selectedCouponLinkedRuleId: ruleId,
            ruleApplyDiscountOn: "Grand Total",
            ruleDiscountPercentage: null,
            ruleDiscountAmount: 50m);

        applied.RuleApplied.ShouldBeTrue();
        applied.ApplyDiscountOn.ShouldBe("Grand Total");
        applied.AdditionalDiscountPercentage.ShouldBe(0m);
        applied.DiscountAmount.ShouldBe(50m);

        // PR #62740 transaction type validation and row context normalization
        PricingRuleApplicationService.NormalizePriceListRowTransactionType("selling", "injected_col").ShouldBe("selling");
        var ex = Should.Throw<BusinessException>(() =>
            PricingRuleApplicationService.ValidatePricingRuleTransactionType("1=1; DROP TABLE"));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    #endregion

    #region PR #61942 — Avoid Double-Scaling Asset Purchase Amount on Split

    [Fact]
    public void AssetLifecycle_CalculateSplitAssetAmounts_DoesNotDoubleScalePurchaseAmount_PR61942()
    {
        var split = AssetLifecycleManager.CalculateSplitAssetAmounts(
            existingNetPurchaseAmount: 1000m,
            existingAdditionalAssetCost: 200m,
            scalingFactor: 0.4m);

        split.NetPurchaseAmount.ShouldBe(400m);
        split.PurchaseAmount.ShouldBe(400m); // NOT 160m (0.4 * 400)
        split.AdditionalAssetCost.ShouldBe(80m);
        split.TotalAssetCost.ShouldBe(480m);
    }

    #endregion

    #region PR #62842 — Stock Entry Row Direction for Batch Filter

    [Fact]
    public void SerialBatch_IsInwardBatchSelectionRow_UsesMissingSourceWarehouseForStockEntry_PR62842()
    {
        var wh = Guid.NewGuid();

        // Stock Entry row without source warehouse (e.g. Repack output, Disassemble output, Material Receipt) -> Inward
        SerialBatchBundleValidationService.IsInwardBatchSelectionRow("Stock Entry", isReturn: false, sourceWarehouseId: null).ShouldBeTrue();
        // Stock Entry row with source warehouse -> Outward
        SerialBatchBundleValidationService.IsInwardBatchSelectionRow("Stock Entry", isReturn: false, sourceWarehouseId: wh).ShouldBeFalse();
        // Purchase Receipt (non-return vs return)
        SerialBatchBundleValidationService.IsInwardBatchSelectionRow("Purchase Receipt", isReturn: false, sourceWarehouseId: null).ShouldBeTrue();
        SerialBatchBundleValidationService.IsInwardBatchSelectionRow("Purchase Receipt", isReturn: true, sourceWarehouseId: null).ShouldBeFalse();
    }

    #endregion

    #region PR #62599 — Quotation Header Guard & Ordered Qty Refresh on SO Update Items

    [Fact]
    public void SalesOrder_ValidateQuotationMergeIntoTargetHeader_BlocksMismatchedHeaderWhenTargetHasItems_PR62599()
    {
        var compA = Guid.NewGuid();
        var compB = Guid.NewGuid();
        var custA = Guid.NewGuid();
        var custB = Guid.NewGuid();

        // Empty target allows any quotation
        Should.NotThrow(() => SalesOrderManager.ValidateQuotationMergeIntoTargetHeader(
            "QTN-001", targetHasItems: false, compA, compB, "MYR", "USD", custA, custB));

        // Non-empty target with matching header passes
        Should.NotThrow(() => SalesOrderManager.ValidateQuotationMergeIntoTargetHeader(
            "QTN-001", targetHasItems: true, compA, compA, "MYR", "MYR", custA, custA));

        // Mismatched customer throws
        var ex = Should.Throw<BusinessException>(() => SalesOrderManager.ValidateQuotationMergeIntoTargetHeader(
            "QTN-001", targetHasItems: true, compA, compA, "MYR", "MYR", custA, custB));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Customer");

        SalesOrderManager.ShouldRecomputeQuotationOrderedQtyOnSalesOrderUpdateItems(true, false).ShouldBeTrue();
        SalesOrderManager.ShouldRecomputeQuotationOrderedQtyOnSalesOrderUpdateItems(false, true).ShouldBeTrue();
        SalesOrderManager.ShouldRecomputeQuotationOrderedQtyOnSalesOrderUpdateItems(false, false).ShouldBeFalse();
    }

    #endregion

    #region PR #62780 — Consume Remaining Sub-Assembly Stock Across Production Plan Rows

    [Fact]
    public void WorkOrder_ConsumeAvailableSubAssemblyStockForPlanRow_ConsumesAcrossMultipleRows_PR62780()
    {
        var subAsm = Guid.NewGuid();
        var stock = new Dictionary<Guid, decimal> { [subAsm] = 10m };

        // Row 1 requires 4 -> fully covered, 6 remaining
        WorkOrderManager.ConsumeAvailableSubAssemblyStockForPlanRow(subAsm, 4m, true, stock).ShouldBe(0m);
        stock[subAsm].ShouldBe(6m);

        // Row 2 requires 8 -> consumes remaining 6 (not ignored!), shortfall = 2, stock = 0
        WorkOrderManager.ConsumeAvailableSubAssemblyStockForPlanRow(subAsm, 8m, true, stock).ShouldBe(2m);
        stock[subAsm].ShouldBe(0m);

        // Row 3 requires 5 -> stock depleted, shortfall = 5
        WorkOrderManager.ConsumeAvailableSubAssemblyStockForPlanRow(subAsm, 5m, true, stock).ShouldBe(5m);
    }

    #endregion
}
