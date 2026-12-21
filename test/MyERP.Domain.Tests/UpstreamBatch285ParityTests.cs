using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.CRM.DomainServices;
using MyERP.Purchasing.DomainServices;
using MyERP.Sales.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 285 upstream ERPNext fixes:
/// - PR #61097 (accounting_dimension.py): warn on dimension fieldname conflicts only when fieldname actually changes
/// - PR #60891 (financial_ratios.py): combine balances across all sibling outermost groups sharing an account type
/// - PR #60590 (accounts/utils.py): ignore cancelled GL entries when comparing voucher entries during repost
/// - PR #60591 (pos_profile.py): validate POS Profile write-off account/cost center company, non-group, and P&amp;L report type
/// - PR #60522 (pricing_rule.py): apply price rules in Rate -> Margin -> Discount order and preserve flat Discount Amount
/// - PR #60177 (opportunity.py): enforce Contact and Address belong to the Opportunity party when links or party change
/// - PR #60809 (templates/utils.py): strip HTML tags from Contact Us form subject
/// - PR #61043 (import_supplier_invoice.py): store imported supplier invoice XML as private file
/// </summary>
public class UpstreamBatch285ParityTests
{
    #region PR #61097 — Dimension Fieldname Conflict Check Only On Fieldname Change

    [Fact]
    public void AccountingDimension_ShouldValidateDimensionFieldnameConflict_OnlyWhenFieldnameChanges_PR61097()
    {
        AccountingDimensionService.ShouldValidateDimensionFieldnameConflict("branch", "branch").ShouldBeFalse();
        AccountingDimensionService.ShouldValidateDimensionFieldnameConflict("branch", "region").ShouldBeTrue();
        AccountingDimensionService.ShouldValidateDimensionFieldnameConflict(null, "branch").ShouldBeTrue();
    }

    #endregion

    #region PR #60891 — Financial Ratios Sum All Sibling Outermost Groups Sharing Account Type

    [Fact]
    public void FinancialReport_SumOutermostAccountTypeGroupBalances_CombinesSiblingsAndSkipsNestedChildren_PR60891()
    {
        var rootAsset = Guid.NewGuid();
        var currentAssetsA = Guid.NewGuid();
        var nestedCurrentSub = Guid.NewGuid();
        var currentAssetsB = Guid.NewGuid();

        var accounts = new (Guid AccountId, Guid? ParentAccountId, bool IsGroup, string? AccountTypeLabel, decimal Balance)[]
        {
            (rootAsset, null, true, "Asset", 1000m),
            (currentAssetsA, rootAsset, true, "Current Asset", 600m),
            (nestedCurrentSub, currentAssetsA, true, "Current Asset", 200m), // nested under same type -> skipped
            (currentAssetsB, rootAsset, true, "Current Asset", 350m),       // sibling outermost group -> summed!
        };

        FinancialReportFormulaEngine.SumOutermostAccountTypeGroupBalances(accounts, "Current Asset")
            .ShouldBe(950m);
    }

    #endregion

    #region PR #60590 — Ignore Cancelled GL Entries During Repost Comparison

    [Fact]
    public void GlRepost_FilterActiveVoucherGlEntriesForRepostComparison_SkipsCancelledAndOlderEntries_PR60590()
    {
        var cutoff = new DateTime(2026, 10, 10);
        var entries = new (string Id, bool IsCancelled, DateTime PostingDate)[]
        {
            ("GL-ACTIVE", false, new DateTime(2026, 10, 12)),
            ("GL-CANCELLED", true, new DateTime(2026, 10, 12)),
            ("GL-OLDER", false, new DateTime(2026, 10, 1)),
        };

        var filtered = GlRepostService.FilterActiveVoucherGlEntriesForRepostComparison(
            entries, cutoff, e => e.IsCancelled, e => e.PostingDate);

        filtered.Count.ShouldBe(1);
        filtered[0].Id.ShouldBe("GL-ACTIVE");
    }

    #endregion

    #region PR #60591 — POS Profile Write-Off Account & Cost Center Validation

    [Fact]
    public void PosConsolidation_ValidatePosProfileWriteOffSettings_EnforcesCompanyLeafAndPlType_PR60591()
    {
        var compA = Guid.NewGuid();
        var compB = Guid.NewGuid();

        // Valid P&L leaf account + leaf cost center in same company -> passes
        Should.NotThrow(() => PosConsolidationService.ValidatePosProfileWriteOffSettings(
            compA,
            (Guid.NewGuid(), compA, false, AccountType.Expense),
            (Guid.NewGuid(), compA, false)));

        // Balance Sheet write-off account -> throws
        var bsEx = Should.Throw<BusinessException>(() => PosConsolidationService.ValidatePosProfileWriteOffSettings(
            compA,
            (Guid.NewGuid(), compA, false, AccountType.Asset),
            null));
        (bsEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Profit and Loss");

        // Group cost center -> throws
        Should.Throw<BusinessException>(() => PosConsolidationService.ValidatePosProfileWriteOffSettings(
            compA, null, (Guid.NewGuid(), compA, true)));

        // Foreign company account -> throws CompanyMismatch
        var coEx = Should.Throw<BusinessException>(() => PosConsolidationService.ValidatePosProfileWriteOffSettings(
            compA, (Guid.NewGuid(), compB, false, AccountType.Expense), null));
        coEx.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
    }

    #endregion

    #region PR #60522 — Deterministic Price Rule Ordering & Flat Discount Preservation

    [Fact]
    public void PricingRule_EvaluateOrderedItemPriceRulesPreservingFlatDiscount_OrdersAndPreservesFlatDiscount_PR60522()
    {
        var result = PricingRuleApplicationService.EvaluateOrderedItemPriceRulesPreservingFlatDiscount(
            new (string RuleName, string RateOrDiscount, bool HasMargin, decimal DiscountPercentage, decimal DiscountAmount)[]
            {
                ("DISC-AMT", "Discount Amount", false, 0m, 15m),
                ("DISC-PCT", "Discount Percentage", true, 5m, 0m),
                ("BASE-RATE", "Rate", false, 0m, 0m),
            });

        // Rate -> Margin -> Discount execution order
        result.ExecutionOrder.ShouldBe(new[]
        {
            "Rate:BASE-RATE",
            "Margin:DISC-PCT",
            "Discount:DISC-AMT",
            "Discount:DISC-PCT",
        });

        // Flat Discount Amount preserved and DiscountPercentage zeroed so qty changes don't drift
        result.DiscountAmount.ShouldBe(15m);
        result.DiscountPercentage.ShouldBe(0m);
        result.PricingRuleFor.ShouldBe("Discount Amount");
    }

    #endregion

    #region PRs #60177, #60809 & #61043 — Opportunity Party Links, Contact Subject Sanitization & Private XML

    [Fact]
    public void LeadManagerAndPurchaseOrder_ValidatesOpportunityPartyLinksSanitizesSubjectAndPrivateXml_PR60177_PR60809_PR61043()
    {
        // Linked contact & address pass
        Should.NotThrow(() => LeadManager.ValidateOpportunityContactAndAddressLinkedToParty(
            "Customer", "CUST-1", partyChanged: true,
            contact: ("CONT-1", false, true),
            address: ("ADDR-1", false, true)));

        // Unlinked contact when party changed throws
        var ex = Should.Throw<BusinessException>(() => LeadManager.ValidateOpportunityContactAndAddressLinkedToParty(
            "Customer", "CUST-1", partyChanged: true,
            contact: ("CONT-OTHER", false, false),
            address: (null, false, false)));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Contact CONT-OTHER is not linked to Customer CUST-1");

        // PR #60809: strips HTML tags from Contact Us subject
        LeadManager.SanitizeContactFormSubject("<b>Urgent</b> <script>alert(1)</script>Inquiry")
            .ShouldBe("Urgent alert(1)Inquiry");
        LeadManager.SanitizeContactFormSubject("<b></b>").ShouldBe("Website Query");

        // PR #61043: imported supplier invoice XML is always stored private
        PurchaseOrderManager.ShouldStoreImportedSupplierInvoiceXmlAsPrivate().ShouldBeTrue();
    }

    #endregion
}
