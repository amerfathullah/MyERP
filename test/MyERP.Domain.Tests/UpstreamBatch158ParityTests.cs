using System;
using System.Collections.Generic;
using MyERP.Accounting.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 158):
/// - PR #67431 (controllers/buying_controller.py): value Previous Row charges by each item's own tax amount
/// - PR #70088 &amp; PR #71253 (bom.py &amp; bom_creator.js): skip semi-finished goods in process manufacturing
/// - PR #70248 (report/general_ledger/general_ledger.py): link GL dimension columns to their target DocType
/// - PR #71257 (report/stock_balance/stock_balance.py): preserve valuation rate precision when filtering zero-transaction rows
/// </summary>
public class UpstreamBatch158ParityTests
{
    #region PR #67431 — Previous Row valuation charges use item-wise tax amounts

    [Fact]
    public void ResolveAllocateByItemWiseTaxFlag_DefaultsTrueForPreviousRowAndPreservesReturnSplit()
    {
        var taxAcc = Guid.NewGuid();
        var freightAcc = Guid.NewGuid();

        PurchaseReceiptManager.ResolveAllocateByItemWiseTaxFlag(
            "On Previous Row Amount", taxAcc, isReturn: false).ShouldBeTrue();
        PurchaseReceiptManager.ResolveAllocateByItemWiseTaxFlag(
            "On Previous Row Total", taxAcc, isReturn: false).ShouldBeTrue();
        PurchaseReceiptManager.ResolveAllocateByItemWiseTaxFlag(
            "Actual", freightAcc, isReturn: false).ShouldBeFalse();

        // Return inherits original document's legacy false split for matching (ChargeType, AccountId)
        var originalSplits = new Dictionary<(string, Guid), bool>
        {
            [("On Previous Row Amount", taxAcc)] = false,
        };
        PurchaseReceiptManager.ResolveAllocateByItemWiseTaxFlag(
            "On Previous Row Amount", taxAcc, isReturn: true, originalSplits).ShouldBeFalse();
    }

    [Fact]
    public void AllocateValuationChargesWithItemWiseTax_UsesItemOwnTaxForPreviousRowAndNetSplitForLegacy()
    {
        var items = new List<(int RowIdx, decimal BaseNetAmount, decimal Qty, decimal RejectedQty)>
        {
            (1, 100m, 1m, 0m),
            (2, 100m, 1m, 0m),
        };

        // Row 1 had base tax 20 -> Previous Row 10% surcharge = 2; Row 2 had base tax 0 -> surcharge = 0.
        // A legacy Actual freight of 10 splits equally by BaseNetAmount (5 + 5).
        var taxes = new[]
        {
            new PurchaseValuationTaxCharge(
                "On Previous Row Amount",
                AllocateByItemWiseTax: true,
                BaseTaxAmountAfterDiscount: 2m,
                ItemWiseTaxAmounts: new Dictionary<int, decimal> { [1] = 2m, [2] = 0m }),
            new PurchaseValuationTaxCharge(
                "Actual",
                AllocateByItemWiseTax: false,
                BaseTaxAmountAfterDiscount: 10m),
            // Zero-total Previous Row charge spreads nothing
            new PurchaseValuationTaxCharge(
                "On Previous Row Total",
                AllocateByItemWiseTax: true,
                BaseTaxAmountAfterDiscount: 0m,
                ItemWiseTaxAmounts: new Dictionary<int, decimal> { [1] = 99m }),
        };

        var allocated = PurchaseReceiptManager.AllocateValuationChargesWithItemWiseTax(items, taxes);

        allocated[1].ShouldBe(7m);
        allocated[2].ShouldBe(5m);
    }

    #endregion

    #region PR #70088 & PR #71253 — Skip semi-finished goods in process manufacturing

    [Fact]
    public void ValidateSemiFinishedOperations_WhenSkipped_DefaultsLastStepAndClearsIntermediateOutputs()
    {
        var companyId = Guid.NewGuid();
        var fgItemId = Guid.NewGuid();
        var semiFgId = Guid.NewGuid();

        var bom = new BillOfMaterials(Guid.NewGuid(), companyId, "BOM-70088-001", fgItemId)
        {
            WithOperations = true,
            TrackSemiFinishedGoods = true,
        };

        var op1 = new BomOperation(Guid.NewGuid(), bom.Id, Guid.NewGuid(), 1, 30m)
        {
            FinishedGoodItemId = semiFgId,
        };
        var op2 = new BomOperation(Guid.NewGuid(), bom.Id, Guid.NewGuid(), 2, 45m);
        bom.AddOperation(op1);
        bom.AddOperation(op2);

        bom.ValidateSemiFinishedOperations(skipSemiFinishedGoods: true);

        op1.IsFinalFinishedGood.ShouldBeFalse();
        op1.FinishedGoodItemId.ShouldBeNull();

        op2.IsFinalFinishedGood.ShouldBeTrue();
        op2.FinishedGoodItemId.ShouldBe(fgItemId);

        BillOfMaterials.ResolveDefaultSkipSemiFinishedGoods(trackSemiFinishedGoods: true).ShouldBeTrue();
        BillOfMaterials.ResolveDefaultSkipSemiFinishedGoods(trackSemiFinishedGoods: false).ShouldBeFalse();
    }

    #endregion

    #region PR #70248 — General Ledger dimension columns link to DocumentType

    [Fact]
    public void BuildGeneralLedgerDimensionColumns_LinksEachDimensionToDocumentTypeNotLabel()
    {
        var customDims = new[]
        {
            ("branch", "Branch Office", "Branch"),
            ("region", "Sales Region", "Territory"),
        };

        var cols = AccountingDimensionService.BuildGeneralLedgerDimensionColumns(customDims);

        cols.Count.ShouldBe(4);
        cols[0].ShouldBe(new GeneralLedgerDimensionColumn("project", "Project", "Link", "Project", 100));
        cols[1].ShouldBe(new GeneralLedgerDimensionColumn("branch", "Branch Office", "Link", "Branch", 100));
        cols[2].ShouldBe(new GeneralLedgerDimensionColumn("region", "Sales Region", "Link", "Territory", 100));
        cols[3].ShouldBe(new GeneralLedgerDimensionColumn("cost_center", "Cost Center", "Link", "Cost Center", 100));
    }

    #endregion

    #region PR #71257 — Stock Balance preserves valuation rate precision

    [Fact]
    public void FilterStockBalanceRowPreservingValuationRate_KeepsHighPrecisionRateAndIgnoresRateForZeroCheck()
    {
        var activeRow = new StockBalanceTransactionSnapshot(
            OpeningQty: 0m,
            OpeningValue: 0m,
            InQty: 10.126m,
            InValue: 12.3456m,
            OutQty: 0m,
            OutValue: 0m,
            BalanceQty: 10.126m,
            BalanceValue: 12.3456m,
            ValuationRate: 1.21923456m);

        var (hasTx, normalized) = BinService.FilterStockBalanceRowPreservingValuationRate(activeRow, floatPrecision: 2);
        hasTx.ShouldBeTrue();
        normalized.InQty.ShouldBe(10.13m);
        normalized.ValuationRate.ShouldBe(1.21923456m);

        // Zero-transaction row with non-zero ValuationRate still filters out as no transactions
        var emptyRow = new StockBalanceTransactionSnapshot(0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, ValuationRate: 42.123456m);
        var (emptyHasTx, emptyNormalized) = BinService.FilterStockBalanceRowPreservingValuationRate(emptyRow, floatPrecision: 2);
        emptyHasTx.ShouldBeFalse();
        emptyNormalized.ValuationRate.ShouldBe(42.123456m);
    }

    #endregion
}
