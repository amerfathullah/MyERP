using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 281 upstream ERPNext fixes:
/// - PR #62147 (bisect_accounting_statements.py): preserve cached P&amp;L and Balance Sheet summaries without swapping
/// - PR #61955 (shop_floor.py): require all Work Order operations completed before moving open Work Order to Shop Floor Completed
/// - PR #62020 (stock_entry/services/manufacturing.py): skip WO serial/batch branch for finished goods without serial or batch tracking
/// - PR #61867 (item.py): exclude cancelled Stock Ledger Entries from item activity heatmap
/// - PR #61869 (get_item_details.py): respect Warehouse User Permissions when picking default warehouses and reading stock details
/// - PR #61885 (cash_flow.py): include unclassified leaf Balance Sheet accounts in Other Balance Sheet Accounts bucket
/// - PR #62053 (internal_transfer.py): enforce internal transfer same-rate Stop/Warn action properly with override role downgrade
/// </summary>
public class UpstreamBatch281ParityTests
{
    #region PR #62147 — Preserve Cached Bisect Statement Summaries

    [Fact]
    public void LedgerHealthCheck_ResolveCachedBisectSummary_DoesNotSwapPlAndBs_PR62147()
    {
        var (pl, bs, diff) = LedgerHealthCheckService.ResolveCachedBisectSummary(
            cachedProfitLossSummary: 1200m,
            cachedBalanceSheetSummary: 1000m);

        pl.ShouldBe(1200m);
        bs.ShouldBe(1000m);
        diff.ShouldBe(200m);
    }

    #endregion

    #region PR #61955 — Keep Pending Work Orders Open on Shop Floor

    [Fact]
    public void WorkOrder_IsWorkOrderShopFloorCompleted_RequiresZeroIncompleteOperations_PR61955()
    {
        // Submitted Job Card exists, no draft cards, but an operation is still incomplete -> NOT completed
        WorkOrderManager.IsWorkOrderShopFloorCompleted(
            WorkOrderStatus.InProcess,
            hasSubmittedJobCard: true,
            hasDraftJobCard: false,
            hasIncompleteOperation: true).ShouldBeFalse();

        // All operations completed and all job cards submitted -> Completed bucket
        WorkOrderManager.IsWorkOrderShopFloorCompleted(
            WorkOrderStatus.InProcess,
            hasSubmittedJobCard: true,
            hasDraftJobCard: false,
            hasIncompleteOperation: false).ShouldBeTrue();

        // Explicitly Completed status -> always Completed bucket
        WorkOrderManager.IsWorkOrderShopFloorCompleted(
            WorkOrderStatus.Completed,
            hasSubmittedJobCard: false,
            hasDraftJobCard: false,
            hasIncompleteOperation: true).ShouldBeTrue();
    }

    #endregion

    #region PR #62020 — Non-Serialized/Non-Batched Finished Good Row

    [Fact]
    public void StockEntry_ShouldAutoAttachWorkOrderSerialOrBatchOnFinishedGood_SkipsUntrackedItems_PR62020()
    {
        StockEntryManager.ShouldAutoAttachWorkOrderSerialOrBatchOnFinishedGood(
            hasWorkOrder: true, workOrderHasSerialNo: false, workOrderHasBatchNo: false, makeSerialNoBatchFromWorkOrder: true)
            .ShouldBeFalse();

        StockEntryManager.ShouldAutoAttachWorkOrderSerialOrBatchOnFinishedGood(
            hasWorkOrder: true, workOrderHasSerialNo: true, workOrderHasBatchNo: false, makeSerialNoBatchFromWorkOrder: true)
            .ShouldBeTrue();

        StockEntryManager.ShouldAutoAttachWorkOrderSerialOrBatchOnFinishedGood(
            hasWorkOrder: true, workOrderHasSerialNo: false, workOrderHasBatchNo: true, makeSerialNoBatchFromWorkOrder: true)
            .ShouldBeTrue();
    }

    #endregion

    #region PR #61867 — Exclude Cancelled SLEs From Item Heatmap

    [Fact]
    public void Item_BuildItemHeatmapActivityCounts_ExcludesCancelledAndStaleEntries_PR61867()
    {
        var today = new DateTime(2026, 10, 22);
        var activeDay = new DateTime(2026, 10, 10);
        var staleDay = new DateTime(2025, 10, 1);

        var counts = Item.BuildItemHeatmapActivityCounts(
            new (DateTime PostingDate, bool IsCancelled)[]
            {
                (activeDay, false),
                (activeDay, false),
                (activeDay, true), // cancelled -> ignored
                (staleDay, false), // > 1 year old -> ignored
            },
            today);

        counts.Count.ShouldBe(1);
        counts[activeDay].ShouldBe(2);
    }

    #endregion

    #region PR #61869 — Warehouse User Permissions in Stock Read Methods

    [Fact]
    public void StockEntry_EnforcesWarehouseUserPermissionsAndSelectsFirstAccessible_PR61869()
    {
        var restrictedWh = Guid.NewGuid();
        var allowedWh = Guid.NewGuid();
        var permitted = new HashSet<Guid> { allowedWh };

        // Skips restricted default warehouse and picks next allowed candidate
        StockEntryManager.SelectFirstAccessibleWarehouse(
            new Guid?[] { restrictedWh, allowedWh }, permitted).ShouldBe(allowedWh);

        // No restrictions -> picks first candidate
        StockEntryManager.SelectFirstAccessibleWarehouse(
            new Guid?[] { restrictedWh, allowedWh }, permittedWarehouseIds: null).ShouldBe(restrictedWh);

        // Validation passes for allowed warehouse and throws for restricted warehouse
        Should.NotThrow(() => StockEntryManager.ValidateWarehouseUserPermissions(new Guid?[] { allowedWh }, permitted));
        var ex = Should.Throw<BusinessException>(() =>
            StockEntryManager.ValidateWarehouseUserPermissions(new Guid?[] { allowedWh, restrictedWh }, permitted));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    #endregion

    #region PR #61885 — Cash Flow Other Balance Sheet Accounts

    [Fact]
    public void FinancialReport_IsOtherBalanceSheetCashFlowAccount_CapturesUnclassifiedBsLeaves_PR61885()
    {
        // Generic leaf Liability (e.g., Accrued Expenses / Deferred Revenue) -> Other Balance Sheet Accounts
        FinancialReportFormulaEngine.IsOtherBalanceSheetCashFlowAccount(
            AccountType.Liability, AccountSubType.CurrentLiability, isGroup: false).ShouldBeTrue();

        // Unclassified leaf Asset (null subtype) -> Other Balance Sheet Accounts
        FinancialReportFormulaEngine.IsOtherBalanceSheetCashFlowAccount(
            AccountType.Asset, null, isGroup: false).ShouldBeTrue();

        // Cash, Bank, Receivable, Payable, Stock, Group, and P&L accounts are excluded
        FinancialReportFormulaEngine.IsOtherBalanceSheetCashFlowAccount(AccountType.Asset, AccountSubType.CashAccount, false).ShouldBeFalse();
        FinancialReportFormulaEngine.IsOtherBalanceSheetCashFlowAccount(AccountType.Asset, AccountSubType.AccountsReceivable, false).ShouldBeFalse();
        FinancialReportFormulaEngine.IsOtherBalanceSheetCashFlowAccount(AccountType.Liability, AccountSubType.CurrentLiability, true).ShouldBeFalse();
        FinancialReportFormulaEngine.IsOtherBalanceSheetCashFlowAccount(AccountType.Expense, null, false).ShouldBeFalse();
    }

    #endregion

    #region PR #62053 — Internal Transfer Same-Rate Enforcement

    [Fact]
    public void InterCompany_ResolveInternalTransferSameRateEnforcement_RespectsStopAndOverrideRole_PR62053()
    {
        InterCompanyTransactionService.ResolveInternalTransferSameRateEnforcement("Stop", userHasOverrideRole: false)
            .ShouldBe("Stop");
        InterCompanyTransactionService.ResolveInternalTransferSameRateEnforcement("Stop", userHasOverrideRole: true)
            .ShouldBe("Warn");
        InterCompanyTransactionService.ResolveInternalTransferSameRateEnforcement("Warn", userHasOverrideRole: false)
            .ShouldBe("Warn");
    }

    #endregion
}
