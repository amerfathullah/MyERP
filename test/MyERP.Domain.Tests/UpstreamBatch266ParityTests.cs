using System;
using System.Collections.Generic;
using MyERP.Accounting.DomainServices;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Sales.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 266:
/// - PR #70765: Fast-path gate skipping Pricing Rule evaluation when no rule is enabled for transaction type.
/// - PR #70698: Stock Ageing transfer-pairing cache pruning whenever posting date advances.
/// - PR #71028: Customer Ledger Summary exact (VoucherType, VoucherNo) post-filter avoiding Postgres tuple-IN stack depth.
/// - PR #72016: Delivery Note earlier-credits UNION deduplication across row-linked and parent-linked branches.
/// - PR #71250: Portal order item description HTML-to-text conversion, 140-char truncation, and HTML escaping.
/// </summary>
public class UpstreamBatch266ParityTests
{
    [Fact]
    public void PricingRule_ShouldShortCircuitWhenNoEnabledRuleMatchesTransactionType()
    {
        var buyingOnlyRules = new (bool IsDisabled, bool IsBuying, bool IsSelling)[]
        {
            (IsDisabled: false, IsBuying: true, IsSelling: false),
            (IsDisabled: true, IsBuying: false, IsSelling: true),
        };

        PricingRuleApplicationService.HasEnabledPricingRulesForTransactionType("buying", buyingOnlyRules).ShouldBeTrue();
        PricingRuleApplicationService.HasEnabledPricingRulesForTransactionType("selling", buyingOnlyRules).ShouldBeFalse();
        PricingRuleApplicationService.HasEnabledPricingRulesForTransactionType(null, buyingOnlyRules).ShouldBeTrue();
        PricingRuleApplicationService.HasEnabledPricingRulesForTransactionType("buying", Array.Empty<(bool, bool, bool)>()).ShouldBeFalse();
    }

    [Fact]
    public void FifoSlotsSimulator_ShouldPruneTransferCacheOnlyWhenPostingDateChanges()
    {
        var cache = new Dictionary<string, int> { ["SE-001"] = 10 };
        DateTime? lastDate = null;

        // First date initializes tracker and clears stale state
        FifoSlotsSimulator.PruneTransferCacheIfDateChanged(cache, ref lastDate, new DateTime(2026, 12, 1, 9, 0, 0))
            .ShouldBeTrue();
        cache.ShouldBeEmpty();
        lastDate.ShouldBe(new DateTime(2026, 12, 1));

        // Same day keeps cached transfer pair
        cache["SE-002"] = 5;
        FifoSlotsSimulator.PruneTransferCacheIfDateChanged(cache, ref lastDate, new DateTime(2026, 12, 1, 18, 30, 0))
            .ShouldBeFalse();
        cache.ShouldContainKey("SE-002");

        // Next day prunes cache so memory stays bounded on large ledgers
        FifoSlotsSimulator.PruneTransferCacheIfDateChanged(cache, ref lastDate, new DateTime(2026, 12, 2, 8, 0, 0))
            .ShouldBeTrue();
        cache.ShouldBeEmpty();
        lastDate.ShouldBe(new DateTime(2026, 12, 2));
    }

    [Fact]
    public void AccountBalanceService_ShouldFilterAdjustmentGlByExactVoucherTypeAndNo()
    {
        var currentVouchers = new HashSet<(string VoucherType, string VoucherNo)>
        {
            ("Sales Invoice", "DOC-001"),
            ("Journal Entry", "DOC-002"),
        };

        // Scalar voucher_no IN ('DOC-001','DOC-002') returns cross-doctype collision ("Purchase Invoice", "DOC-001")
        var candidates = new[]
        {
            (Type: "Sales Invoice", No: "DOC-001", Amt: 100m),
            (Type: "Purchase Invoice", No: "DOC-001", Amt: 999m),
            (Type: "Journal Entry", No: "DOC-002", Amt: 50m),
        };

        var filtered = AccountBalanceService.FilterAdjustmentGlEntriesByCurrentPeriodVouchers(
            candidates, e => e.Type, e => e.No, currentVouchers);

        filtered.Count.ShouldBe(2);
        filtered[0].Type.ShouldBe("Sales Invoice");
        filtered[1].Type.ShouldBe("Journal Entry");
    }

    [Fact]
    public void DeliveryNoteBillingStatus_ShouldUnionAndDeduplicateEarlierCreditBranches()
    {
        var retRow1 = Guid.NewGuid();
        var retRow2 = Guid.NewGuid();
        var origDn = Guid.NewGuid();
        var origRow = Guid.NewGuid();
        var itemId = Guid.NewGuid();

        var shared = new EarlierDeliveryCreditRow(retRow1, origDn, origRow, itemId, 4m);
        var branch2Only = new EarlierDeliveryCreditRow(retRow2, origDn, null, itemId, 2m);

        var unioned = DeliveryNoteBillingStatusService.UnionEarlierCreditBranches(
            linkedToOriginalRows: new[] { shared },
            againstDeliveries: new[] { shared, branch2Only });

        unioned.Count.ShouldBe(2);
        unioned[0].ReturnDnItemId.ShouldBe(retRow1);
        unioned[1].ReturnDnItemId.ShouldBe(retRow2);
    }

    [Fact]
    public void TransactionValidation_ShouldConvertTruncateAndEscapePortalOrderItemDescription()
    {
        var xss = "<p>Widget <b>Pro</b> &lt;script&gt;alert('x')&lt;/script&gt;</p>";
        var formatted = TransactionValidationService.FormatPortalOrderItemDescription(xss);

        formatted.ShouldNotContain("<script>");
        formatted.ShouldContain("&lt;script&gt;");
        formatted.ShouldContain("Widget Pro");

        var longText = "<p>" + new string('A', 200) + "</p>";
        TransactionValidationService.FormatPortalOrderItemDescription(longText, maxLength: 140)
            .Length.ShouldBe(140);
    }
}
