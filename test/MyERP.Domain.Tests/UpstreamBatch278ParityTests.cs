using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 278 upstream ERPNext fixes:
/// - PR #62654 (share_transfer.py): respect currency precision when validating and normalizing ShareTransfer.Amount
/// - PR #62730 (payment_request.py): resolve selected payment schedules from reference document instead of trusting caller amounts
/// - PR #62722 (consolidated_financial_statement.py): enforce company permission check on every consolidated company
/// - PR #62885 (quotation/mapper.py): guard against missing quotation in validate_quotation_expiry
/// - PR #62862 (job_card.py &amp; work_order/services/operations.py): clear stale actual dates when time logs empty; use first scheduled block for planned start
/// - PR #62717 (stock_entry.py): clear work_order/job_card/from_bom/bom_no links hidden by Stock Entry purpose
/// - PR #62675 (valuation_adjustment.py): block manual selection of Adjustment Entry purpose in Stock Reconciliation
/// - PR #62649 (cost_center_allocation.py): validate each child cost center row belongs to allocation company
/// </summary>
public class UpstreamBatch278ParityTests
{
    #region PR #62654 — ShareTransfer Amount Precision

    [Fact]
    public void ShareTransfer_Validate_RespectsAmountPrecisionAndAutoComputesWhenZero_PR62654()
    {
        var transfer = new ShareTransfer(
            Guid.NewGuid(),
            Guid.NewGuid(),
            ShareTransferType.Issue,
            new DateTime(2026, 10, 28),
            Guid.NewGuid(),
            fromNo: 1,
            toNo: 3,
            rate: 33.333m)
        {
            ToShareholderId = Guid.NewGuid(),
            Amount = 100.00m,
        };

        // 33.333 * 3 = 99.999 -> rounds to 100.00 at precision 2 -> passes!
        Should.NotThrow(() => transfer.Validate(amountPrecision: 2));
        transfer.Amount.ShouldBe(100.00m);

        // Zero/unset amount auto-populates to rounded expected amount
        transfer.Amount = 0m;
        Should.NotThrow(() => transfer.Validate(amountPrecision: 2));
        transfer.Amount.ShouldBe(100.00m);

        // Truly mismatched amount still throws
        transfer.Amount = 95.00m;
        var ex = Should.Throw<BusinessException>(() => transfer.Validate(amountPrecision: 2));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ShareTransferAmountMismatch);
    }

    #endregion

    #region PR #62730 — Authoritative Payment Request Schedule Amounts

    [Fact]
    public void PaymentRequest_ResolveSelectedPaymentSchedulesFromReference_RejectsForeignAndUsesAuthoritativeAmount_PR62730()
    {
        var row1 = Guid.NewGuid();
        var row2 = Guid.NewGuid();
        var foreignRow = Guid.NewGuid();

        var refSchedules = new (Guid ScheduleRowId, decimal PaymentAmount)[]
        {
            (row1, 250m),
            (row2, 750m),
        };

        var resolved = PaymentRequest.ResolveSelectedPaymentSchedulesFromReference(
            "Sales Invoice", "SINV-001", "MYR", refSchedules, new[] { row1, row1, row2 });

        resolved.Count.ShouldBe(2);
        resolved[0].ShouldBe((row1, 250m, "MYR"));
        resolved[1].ShouldBe((row2, 750m, "MYR"));

        var ex = Should.Throw<BusinessException>(() =>
            PaymentRequest.ResolveSelectedPaymentSchedulesFromReference(
                "Sales Invoice", "SINV-001", "MYR", refSchedules, new[] { foreignRow }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("does not belong to Sales Invoice SINV-001");
    }

    #endregion

    #region PR #62722 — Consolidated Financial Statement Company Permissions

    [Fact]
    public void CompanyRestriction_ValidateConsolidatedCompaniesPermission_RejectsUnauthorizedSubsidiary_PR62722()
    {
        var parentId = Guid.NewGuid();
        var subId = Guid.NewGuid();
        var companies = new (Guid CompanyId, string CompanyName)[]
        {
            (parentId, "Parent Co"),
            (subId, "Sub Co"),
        };

        Should.NotThrow(() => CompanyRestrictionValidationService.ValidateConsolidatedCompaniesPermission(
            companies, new HashSet<Guid> { parentId, subId }));

        var ex = Should.Throw<BusinessException>(() =>
            CompanyRestrictionValidationService.ValidateConsolidatedCompaniesPermission(
                companies, new HashSet<Guid> { parentId }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyRestrictionBlocked);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Sub Co");
    }

    #endregion

    #region PR #62885 — Missing Quotation Guard in Expiry Check

    [Fact]
    public void SalesOrder_ValidateQuotationExpiry_GuardsNullQuotationAndBlocksExpired_PR62885()
    {
        var today = new DateTime(2026, 10, 29);

        // Missing/deleted quotation does not throw NullReferenceException
        Should.NotThrow(() => SalesOrderManager.ValidateQuotationExpiry(
            allowExpiredQuotation: false, quotation: null, today: today));

        // Valid future quotation passes
        Should.NotThrow(() => SalesOrderManager.ValidateQuotationExpiry(
            allowExpiredQuotation: false,
            quotation: (new DateTime(2026, 10, 1), new DateTime(2026, 11, 15)),
            today: today));

        // Expired quotation throws
        var ex = Should.Throw<BusinessException>(() => SalesOrderManager.ValidateQuotationExpiry(
            allowExpiredQuotation: false,
            quotation: (new DateTime(2026, 10, 1), new DateTime(2026, 10, 15)),
            today: today));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Validity period of this quotation has ended");
    }

    #endregion

    #region PR #62862 — Job Card Stale Actual Dates & Capacity Planned Start

    [Fact]
    public void JobCardAndWorkOrder_ClearsStaleActualDatesAndUsesFirstScheduledBlockStart_PR62862()
    {
        // Empty time logs clear both actual start and end dates
        var empty = JobCard.ResolveActualDatesFromTimeLogs(Array.Empty<(DateTime?, DateTime?)>());
        empty.ActualStartDate.ShouldBeNull();
        empty.ActualEndDate.ShouldBeNull();

        var t1 = new DateTime(2026, 10, 28, 8, 0, 0);
        var t2 = new DateTime(2026, 10, 28, 12, 0, 0);
        var t3 = new DateTime(2026, 10, 28, 13, 0, 0);
        var t4 = new DateTime(2026, 10, 28, 17, 0, 0);

        var actual = JobCard.ResolveActualDatesFromTimeLogs(new (DateTime?, DateTime?)[]
        {
            (t3, t4),
            (t1, t2),
        });
        actual.ActualStartDate.ShouldBe(t1);
        actual.ActualEndDate.ShouldBe(t4);

        // Capacity planned operation start comes from FIRST scheduled block, end from LAST block
        var planned = WorkOrderManager.ResolveCapacityPlannedOperationTimes(new (DateTime FromTime, DateTime ToTime)[]
        {
            (t1, t2),
            (t3, t4),
        });
        planned.PlannedStartTime.ShouldBe(t1);
        planned.PlannedEndTime.ShouldBe(t4);
    }

    #endregion

    #region PR #62717 — Clear Hidden Manufacturing Links on Stock Entry Purpose Change

    [Fact]
    public void StockEntry_ClearManufacturingLinksHiddenForPurpose_ClearsByPurposeMatrix_PR62717()
    {
        var wo = Guid.NewGuid();
        var jc = Guid.NewGuid();
        var bom = Guid.NewGuid();

        // Manufacture keeps all links
        var mfg = StockEntryManager.ClearManufacturingLinksHiddenForPurpose("Manufacture", wo, jc, true, bom);
        mfg.ShouldBe((wo, jc, true, bom));

        // Material Issue clears work order & job card, but keeps from_bom & bom_no
        var issue = StockEntryManager.ClearManufacturingLinksHiddenForPurpose("Material Issue", wo, jc, true, bom);
        issue.ShouldBe((null, null, true, bom));

        // Material Receipt clears all manufacturing & BOM links
        var receipt = StockEntryManager.ClearManufacturingLinksHiddenForPurpose("Material Receipt", wo, jc, true, bom);
        receipt.ShouldBe((null, null, false, null));
    }

    #endregion

    #region PR #62675 — Block Manual Adjustment Entry Purpose in Stock Reconciliation

    [Fact]
    public void StockReconciliation_ValidateAdjustmentEntryMadeFromReport_BlocksManualSelection_PR62675()
    {
        // System-created from Stock Valuation Comparison report passes
        Should.NotThrow(() => StockReconciliation.ValidateAdjustmentEntryMadeFromReport(
            "Adjustment Entry", isMadeFromValuationComparison: true));

        // Regular Stock Reconciliation passes
        Should.NotThrow(() => StockReconciliation.ValidateAdjustmentEntryMadeFromReport(
            "Stock Reconciliation", isMadeFromValuationComparison: false));

        // Manual Adjustment Entry throws
        var ex = Should.Throw<BusinessException>(() => StockReconciliation.ValidateAdjustmentEntryMadeFromReport(
            "Adjustment Entry", isMadeFromValuationComparison: false));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Stock Valuation Comparison report");
    }

    #endregion

    #region PR #62649 — Cost Center Allocation Child Cost Center Company Check

    [Fact]
    public void CostCenterAllocation_ValidateAllocationChildCostCenterCompanies_RejectsForeignChildCompany_PR62649()
    {
        var compA = Guid.NewGuid();
        var compB = Guid.NewGuid();

        Should.NotThrow(() => CostCenterAllocationService.ValidateAllocationChildCostCenterCompanies(
            compA, "Company A", new (int, string, Guid)[] { (1, "Sales - A", compA) }));

        var ex = Should.Throw<BusinessException>(() =>
            CostCenterAllocationService.ValidateAllocationChildCostCenterCompanies(
                compA, "Company A", new (int, string, Guid)[]
                {
                    (1, "Sales - A", compA),
                    (2, "Ops - B", compB),
                }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.CompanyMismatch);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Row 2: Cost Center Ops - B does not belong to Company Company A");
    }

    #endregion
}
