using System;
using MyERP.Accounting.DomainServices;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 273 upstream ERPNext fixes:
/// - PR #62755 (accounting_dimension_filter.py): reject group accounts on dimension filters, ignore disabled filters &amp; disabled dimensions
/// - PR #67340 (bom.js): compute BOM operation CostPerUnit and scale operating cost by BOM quantity when SetCostBasedOnBomQty is set
/// - PR #67341 (bom.js): recompute BOM secondary item costs (Valuation Rate/Manual keep own cost; % of Component Cost splits remaining RM cost)
/// - PR #67387 (stock_entry.js): keep duplicated Stock Entry row's own warehouses instead of overwriting from header defaults
/// - PR #64842 (selling_controller.py): ignore blank Sales Person rows during Sales Team validation so mandatory check runs cleanly
/// </summary>
public class UpstreamBatch273ParityTests
{
    #region PR #62755 — Accounting Dimension Filter: Group Accounts, Disabled Filters & Disabled Dimensions

    [Fact]
    public void AccountingDimensionFilter_RejectsGroupAccountAndIgnoresDisabledFiltersAndDimensions_PR62755()
    {
        var ex = Should.Throw<BusinessException>(() =>
            AccountingDimensionService.ValidateDimensionFilterLedgerAccounts(new[]
            {
                (1, "Expenses - ACME", IsGroup: true),
            }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("group account");

        Should.NotThrow(() => AccountingDimensionService.ValidateDimensionFilterLedgerAccounts(new[]
        {
            (1, "Travel Expenses - ACME", IsGroup: false),
        }));

        var currentId = Guid.NewGuid();
        var activeSiblingId = Guid.NewGuid();
        var disabledSiblingId = Guid.NewGuid();
        var acc1 = Guid.NewGuid();
        var acc2 = Guid.NewGuid();

        // Disabled current filter skips duplicate account check
        AccountingDimensionService.GetConflictingDimensionFilterAccounts(
            currentFilterDisabled: true,
            new[] { acc1, acc2 },
            new[] { (activeSiblingId, acc1, IsDisabled: false) },
            currentId).ShouldBeEmpty();

        // Active current filter flags only active sibling overlap (ignores disabled sibling)
        var conflicts = AccountingDimensionService.GetConflictingDimensionFilterAccounts(
            currentFilterDisabled: false,
            new[] { acc1, acc2 },
            new[]
            {
                (activeSiblingId, acc1, IsDisabled: false),
                (disabledSiblingId, acc2, IsDisabled: true),
            },
            currentId);
        conflicts.ShouldBe(new[] { acc1 });

        // FilterActiveDimensionFilters drops both disabled filters AND filters on disabled dimensions
        var active = AccountingDimensionService.FilterActiveDimensionFilters(
            new[]
            {
                (Name: "F1", FilterDisabled: false, DimDisabled: false),
                (Name: "F2", FilterDisabled: true, DimDisabled: false),
                (Name: "F3", FilterDisabled: false, DimDisabled: true),
            },
            f => f.FilterDisabled,
            f => f.DimDisabled);
        active.Count.ShouldBe(1);
        active[0].Name.ShouldBe("F1");
    }

    #endregion

    #region PRs #67340 & #67341 — BOM Operation Cost Scaling & Secondary Items Cost Split

    [Fact]
    public void BomCosting_ScalesOperationCostByBomQtyAndSplitsSecondaryItemCosts_PR67340_PR67341()
    {
        var op1 = Guid.NewGuid();
        var op2 = Guid.NewGuid();

        // op1: 120/hr * 30m = 60, batchSize=2 -> 30/unit * bomQty(5) = 150
        // op2: 60/hr * 60m = 60, SetCostBasedOnBomQty=false -> stays 60
        var (totalOp, totalBaseOp, opRows) = BomCostPropagationService.CalculateBomOperationCosts(
            withOperations: true,
            bomQuantity: 5m,
            conversionRate: 4m,
            operations: new[]
            {
                new BomOperationCostInput(op1, HourRate: 120m, TimeInMins: 30m, BatchSize: 2m, SetCostBasedOnBomQty: true),
                new BomOperationCostInput(op2, HourRate: 60m, TimeInMins: 60m, BatchSize: 1m, SetCostBasedOnBomQty: false),
            },
            precision: 2);

        opRows[0].CostPerUnit.ShouldBe(30m);
        totalOp.ShouldBe(210m);
        totalBaseOp.ShouldBe(840m);

        // Secondary items: RM=1000, Manual own cost=200 -> basis=800; 25% of Component Cost -> 200; total=400
        var rManual = Guid.NewGuid();
        var rPct = Guid.NewGuid();
        var (secTotal, secBaseTotal, secRows) = BomCostPropagationService.CalculateBomSecondaryItemsCost(
            rawMaterialCost: 1000m,
            conversionRate: 4m,
            secondaryItems: new[]
            {
                new BomSecondaryItemCostInput(rManual, "Manual", OwnCost: 200m, CostAllocationPercentage: 0m),
                new BomSecondaryItemCostInput(rPct, "% of Component Cost", OwnCost: 0m, CostAllocationPercentage: 25m),
            },
            precision: 2);

        secRows[0].Cost.ShouldBe(200m);
        secRows[1].Cost.ShouldBe(200m);
        secTotal.ShouldBe(400m);
        secBaseTotal.ShouldBe(1600m);
    }

    #endregion

    #region PR #67387 — Duplicated Stock Entry Row Keeps Its Own Warehouses

    [Fact]
    public void StockEntry_ResolveAddedRowWarehouses_PreservesDuplicatedRowWarehouses_PR67387()
    {
        var rowSrc = Guid.NewGuid();
        var hdrSrc = Guid.NewGuid();
        var hdrTgt = Guid.NewGuid();

        // Duplicated row already has source warehouse -> keeps its own (no target injected from header)
        StockEntryManager.ResolveAddedRowWarehouses(rowSrc, null, hdrSrc, hdrTgt)
            .ShouldBe((rowSrc, (Guid?)null));

        // Blank newly added row inherits header defaults
        StockEntryManager.ResolveAddedRowWarehouses(null, null, hdrSrc, hdrTgt)
            .ShouldBe((hdrSrc, hdrTgt));
    }

    #endregion

    #region PR #64842 — Ignore Blank Sales Person Rows During Sales Team Validation

    [Fact]
    public void TransactionValidation_FilterNonBlankSalesTeamMembers_SkipsBlankRows_PR64842()
    {
        TransactionValidationService.FilterNonBlankSalesTeamMembers(new[] { null, " ", "Alice", " Bob " })
            .ShouldBe(new[] { "Alice", "Bob" });
    }

    #endregion
}
