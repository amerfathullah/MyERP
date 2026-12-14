using System;
using System.Collections.Generic;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 159):
/// - PR #70548 (public/js/controllers/transaction.js): preserve per-row pricing rule margins without clobbering row 0
/// - PR #70157 (public/js/controllers/transaction.js): preserve standard field triggers when an accounting dimension reuses a standard field
/// - PR #70510 (production_plan_sub_assembly_item.json &amp; utils.js): fetch sub-assembly item_name from production_item only if empty, and gate fetched link titles
/// - PR #71196 (accounts/doctype/bank_transaction/bank_transaction.py): snapshot allocated vouchers before removing all on unreconcile
/// </summary>
public class UpstreamBatch159ParityTests
{
    #region PR #70548 — Per-row pricing rule margin isolation

    [Fact]
    public void BuildPricingRuleRequestItems_KeepsEachRowsOwnMarginWithoutClobberingFirstRow()
    {
        var item1 = Guid.NewGuid();
        var item2 = Guid.NewGuid();

        var requestRows = PricingRuleApplicationService.BuildPricingRuleRequestItems(new[]
        {
            new PricingRuleRequestRow(item1, 2m, 100m, MarginType: "Percentage", MarginRateOrAmount: 10m),
            new PricingRuleRequestRow(item2, 3m, 50m, MarginType: "Amount", MarginRateOrAmount: 25m),
        });

        requestRows.Count.ShouldBe(2);
        requestRows[0].MarginType.ShouldBe("Percentage");
        requestRows[0].MarginRateOrAmount.ShouldBe(10m);
        requestRows[1].MarginType.ShouldBe("Amount");
        requestRows[1].MarginRateOrAmount.ShouldBe(25m);
    }

    #endregion

    #region PR #70157 — Preserve standard field triggers for accounting dimensions

    [Fact]
    public void ShouldPreserveStandardFieldTriggerForDimension_TrueForStandardFieldFalseForCustomField()
    {
        AccountingDimensionService.ShouldPreserveStandardFieldTriggerForDimension("customer", isCustomField: false)
            .ShouldBeTrue();
        AccountingDimensionService.ShouldPreserveStandardFieldTriggerForDimension("custom_branch", isCustomField: true)
            .ShouldBeFalse();
        AccountingDimensionService.ShouldPreserveStandardFieldTriggerForDimension("   ", isCustomField: false)
            .ShouldBeFalse();
    }

    #endregion

    #region PR #70510 — Sub-assembly item_name fetch_if_empty & link title source guard

    [Fact]
    public void ResolveSubAssemblyItemName_PreservesExistingAndFallsBackToProductionItemName()
    {
        ProductionPlan.ResolveSubAssemblyItemName("Custom Assembly", "Parent Product")
            .ShouldBe("Custom Assembly");
        ProductionPlan.ResolveSubAssemblyItemName(null, "Parent Product")
            .ShouldBe("Parent Product");
        ProductionPlan.ResolveSubAssemblyItemName("   ", "Parent Product")
            .ShouldBe("Parent Product");
    }

    [Fact]
    public void ShouldDisplayFetchedLinkTitle_RejectsTitleFetchedFromDifferentLinkField()
    {
        // employee_name fetched from employee describes employee (values match), not reports_to (values differ)
        ProductionPlan.ShouldDisplayFetchedLinkTitle("EMP-001", "employee.employee_name", "EMP-001")
            .ShouldBeTrue();
        ProductionPlan.ShouldDisplayFetchedLinkTitle("EMP-MGR", "employee.employee_name", "EMP-001")
            .ShouldBeFalse();
        ProductionPlan.ShouldDisplayFetchedLinkTitle("EMP-MGR", fetchFromExpression: null, sourceLinkFieldValue: null)
            .ShouldBeTrue();
    }

    #endregion

    #region PR #71196 — Bank Transaction unreconcile removes all allocated vouchers

    [Fact]
    public void RemoveAllAllocatedVouchers_RemovesEveryEntryEvenWhenCollectionIsMutatedInPlace()
    {
        var allocated = new List<string> { "PE-001", "PE-002", "PE-003", "JE-001" };
        var removed = new List<string>();

        var count = BankTransaction.RemoveAllAllocatedVouchers(allocated, v =>
        {
            removed.Add(v);
            allocated.Remove(v);
        });

        count.ShouldBe(4);
        allocated.ShouldBeEmpty();
        removed.ShouldBe(new[] { "PE-001", "PE-002", "PE-003", "JE-001" });
    }

    #endregion
}
