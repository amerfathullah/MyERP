using System;
using MyERP.Accounting.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.DomainServices;
using MyERP.Purchasing.DomainServices;
using MyERP.Sales.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 282 upstream ERPNext fixes:
/// - PR #61889 (accounts/report/utils.py): convert Financial Statements at closing rate, reusing account currency only for General Ledger
/// - PR #62819 (selling_controller.py &amp; stock_ledger.py): ask for incoming rate on standalone POS returns and show voucher-table hint when fallbacks off
/// - PR #62724 (pos_closing_entry.py): scope POS Closing realtime notification to cashier with minimal creation payload
/// - PR #61487 (accounts_receivable.py): keep AR/AP outstanding strictly at posting_date &lt;= report_date regardless of Show Future Payments
/// - PR #61649 (bom/services/operations_cost.py): convert sub-assembly unit operating cost into company currency using BOM conversion rate
/// - PR #61611 (stock_entry.py): guard against divide-by-zero when no finished good is received
/// - PR #61591 (sales_order/services/status.py): exclude closed rows from drop-ship delivery progress while open rows remain
/// - PR #61600 (delivery_note.py): exempt Delivery Returns from Sales Order Required validation
/// - PR #61566 (buying_controller.py): round purchase stock qty for whole-number stock UOMs
/// </summary>
public class UpstreamBatch282ParityTests
{
    #region PR #61889 — Financial Statement Presentation Currency Closing Rate

    [Fact]
    public void FinancialReport_ShouldUseAccountCurrencyInPresentationConversion_OnlyWhenFlaggedForGl_PR61889()
    {
        // Financial Statement (useAccountCurrency=false) always converts at closing rate
        FinancialReportFormulaEngine.ShouldUseAccountCurrencyInPresentationConversion(
            useAccountCurrency: false,
            distinctAccountCurrencyCount: 1,
            accountCurrency: "USD",
            presentationCurrency: "USD",
            isExchangeGainOrLoss: false,
            showAmountInCompanyCurrency: false).ShouldBeFalse();

        // General Ledger (useAccountCurrency=true) reuses account currency when single matching currency
        FinancialReportFormulaEngine.ShouldUseAccountCurrencyInPresentationConversion(
            useAccountCurrency: true,
            distinctAccountCurrencyCount: 1,
            accountCurrency: "USD",
            presentationCurrency: "USD",
            isExchangeGainOrLoss: false,
            showAmountInCompanyCurrency: false).ShouldBeTrue();
    }

    #endregion

    #region PRs #62819 & #62724 — Standalone POS Return Incoming Rate & Scoped POS Closing Notice

    [Fact]
    public void PosConsolidation_HandlesStandaloneReturnIncomingRateAndScopedClosingNotice_PR62819_PR62724()
    {
        // Standalone POS return with update_stock=true evaluates incoming rate
        PosConsolidationService.ShouldEvaluateStandaloneReturnIncomingRate(
            "POS Invoice", isReturn: true, returnAgainstId: null, updateStock: true, isInternalTransfer: false)
            .ShouldBeTrue();

        // Linked POS return (has return_against) does not prompt standalone incoming rate
        PosConsolidationService.ShouldEvaluateStandaloneReturnIncomingRate(
            "POS Invoice", isReturn: true, returnAgainstId: Guid.NewGuid(), updateStock: true, isInternalTransfer: false)
            .ShouldBeFalse();

        PosConsolidationService.FormatMissingValuationRateHint("POS Invoice", allowValuationFallbacks: false)
            .ShouldContain("Enter the Incoming Rate (Costing) in the POS Invoice Item table.");
        PosConsolidationService.FormatMissingValuationRateHint("POS Invoice", allowValuationFallbacks: true)
            .ShouldContain("Item master");

        var poeId = Guid.NewGuid();
        var ts = new DateTime(2026, 10, 29, 10, 30, 0, DateTimeKind.Utc);
        var notice = PosConsolidationService.BuildPosClosingRealtimeNotice(poeId, "cashier@myerp.local", ts);
        notice.Channel.ShouldBe($"poe_{poeId}");
        notice.TargetUserId.ShouldBe("cashier@myerp.local");
        notice.Operation.ShouldBe("Closed");
        notice.Creation.ShouldBe(ts);
    }

    #endregion

    #region PR #61487 — Show Future Payments Leaves Outstanding Unchanged

    [Fact]
    public void AgingBucket_ShouldIncludePleRowInReceivableOutstanding_AlwaysEnforcesReportDateCutoff_PR61487()
    {
        var reportDate = new DateTime(2026, 10, 20);
        AgingBucketService.ShouldIncludePleRowInReceivableOutstanding(
            new DateTime(2026, 10, 20), reportDate, showFuturePayments: true).ShouldBeTrue();
        AgingBucketService.ShouldIncludePleRowInReceivableOutstanding(
            new DateTime(2026, 10, 25), reportDate, showFuturePayments: true).ShouldBeFalse();
        AgingBucketService.ShouldIncludePleRowInReceivableOutstanding(
            new DateTime(2026, 10, 25), reportDate, showFuturePayments: false).ShouldBeFalse();
    }

    #endregion

    #region PR #61649 — Sub-Assembly Operating Cost in Company Currency

    [Fact]
    public void BomCostPropagation_AddSubAssemblyOperatingCostInCompanyCurrency_ScalesByConversionRate_PR61649()
    {
        BomCostPropagationService.AddSubAssemblyOperatingCostInCompanyCurrency(
            existingOperatingCost: 100m,
            subAssemblyUnitOperatingCost: 20m,
            bomConversionRate: 4.5m).ShouldBe(190m);
    }

    #endregion

    #region PR #61611 — Avoid Divide-by-Zero When No Finished Good Received

    [Fact]
    public void StockEntry_CalculateManufactureUnitCostSafely_ReturnsZeroWhenFinishedQtyZero_PR61611()
    {
        StockEntryManager.CalculateManufactureUnitCostSafely(costLeft: 500m, finishedItemQty: 0m).ShouldBe(0m);
        StockEntryManager.CalculateManufactureUnitCostSafely(costLeft: 500m, finishedItemQty: 4m).ShouldBe(125m);
    }

    #endregion

    #region PR #61591 — Drop-Ship Delivery Progress Excludes Closed Rows

    [Fact]
    public void SalesOrder_CalculateDropShipDeliveryProgressPercentage_ExcludesClosedWhileOpenRemain_PR61591()
    {
        // Open row fully delivered (10/10), closed row undelivered (0/10) -> 100% progress
        SalesOrderManager.CalculateDropShipDeliveryProgressPercentage(
            new (bool SkipDelivery, bool IsClosed, decimal Qty, decimal DeliveredQty)[]
            {
                (false, false, 10m, 10m),
                (false, true, 10m, 0m),
            }).ShouldBe(100m);

        // All rows closed -> falls back to all deliverable rows (5/10 = 50%)
        SalesOrderManager.CalculateDropShipDeliveryProgressPercentage(
            new (bool SkipDelivery, bool IsClosed, decimal Qty, decimal DeliveredQty)[]
            {
                (false, true, 10m, 5m),
            }).ShouldBe(50m);
    }

    #endregion

    #region PR #61600 — Delivery Return Exempt From Sales Order Required

    [Fact]
    public void DeliveryNote_ValidateSalesOrderRequiredOnDeliveryNote_ExemptsReturns_PR61600()
    {
        // Delivery Return without Sales Order passes even when so_required is enabled
        Should.NotThrow(() => DeliveryNoteManager.ValidateSalesOrderRequiredOnDeliveryNote(
            isReturn: true,
            salesOrderRequiredSetting: true,
            items: new (int, Guid?)[] { (1, null) }));

        // Regular Delivery Note without Sales Order throws when so_required is enabled
        var ex = Should.Throw<BusinessException>(() => DeliveryNoteManager.ValidateSalesOrderRequiredOnDeliveryNote(
            isReturn: false,
            salesOrderRequiredSetting: true,
            items: new (int, Guid?)[] { (1, null) }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    #endregion

    #region PR #61566 — Round Purchase Stock Qty for Whole-Number Stock UOM

    [Fact]
    public void PurchaseOrder_RoundPurchaseStockQtyForWholeNumberUom_RoundsWholeNumberStockUom_PR61566()
    {
        // Whole-number stock UOM rounds even when allowEditStockQty is false
        PurchaseOrderManager.RoundPurchaseStockQtyForWholeNumberUom(
            rawStockQty: 9.9999m, allowEditStockQty: false, stockUomMustBeWholeNumber: true).ShouldBe(10m);

        // Non-whole UOM without allowEditStockQty keeps raw precision
        PurchaseOrderManager.RoundPurchaseStockQtyForWholeNumberUom(
            rawStockQty: 9.123456m, allowEditStockQty: false, stockUomMustBeWholeNumber: false).ShouldBe(9.123456m);
    }

    #endregion
}
