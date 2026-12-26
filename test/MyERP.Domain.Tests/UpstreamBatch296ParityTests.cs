using System;
using System.Collections.Generic;
using MyERP.Accounting.DomainServices;
using MyERP.Core.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Tax.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 296 upstream ERPNext fixes:
/// - PR #71702 (tax_withholding_entry.py / taxes_and_totals.py): preserve fixed company-currency base
///   amount on TDS rows and clear stale FixedBaseTaxAmount even when TaxAmount is already 0
/// - PR #72110 (job_card.py): early-return when candidate FromTime is null and detect time-log overlaps
///   (including running draft logs when includeRunning is true) with simplified interval predicate
/// - PR #72794 (company.json): ignore user permissions on all 7 Company Warehouse link fields
/// - PR #69763 (account_balance.json): server-side validation of Account Balance report filters
/// </summary>
public class UpstreamBatch296ParityTests
{
    #region PR #71702 — Fixed Base Tax Amount on Multi-Currency Withholding Tax

    [Fact]
    public void TaxWithholding_PreservesFixedBaseAmountAndClearsStaleBaseOnReset_PR71702()
    {
        // Preserves withholding entry's fixed base amount instead of letting exchange rate drift overwrite it
        TaxesAndTotalsService.ApplyFixedBaseTaxAmount(computedBaseTaxAmount: 423.45m, fixedBaseTaxAmount: 423.504m, baseTaxPrecision: 2)
            .ShouldBe(423.50m);
        TaxesAndTotalsService.ApplyFixedBaseTaxAmount(computedBaseTaxAmount: 423.45m, fixedBaseTaxAmount: null, baseTaxPrecision: 2)
            .ShouldBe(423.45m);

        // Reset clears FixedBaseTaxAmount even on a TDS row whose TaxAmount was already 0,
        // while leaving non-TDS rows untouched
        var rows = new List<WithholdingTaxRowState>
        {
            new() { IsTaxWithholdingAccount = true, TaxAmount = 0m, BaseTaxAmountAfterDiscountAmount = 10m, FixedBaseTaxAmount = 10m },
            new() { IsTaxWithholdingAccount = true, TaxAmount = 50m, BaseTaxAmountAfterDiscountAmount = 225m, FixedBaseTaxAmount = 225m },
            new() { IsTaxWithholdingAccount = false, TaxAmount = 60m, BaseTaxAmountAfterDiscountAmount = 60m, FixedBaseTaxAmount = null },
        };

        TaxWithholdingService.ResetWithholdingTaxRows(rows);

        rows[0].TaxAmount.ShouldBe(0m);
        rows[0].BaseTaxAmountAfterDiscountAmount.ShouldBe(0m);
        rows[0].FixedBaseTaxAmount.ShouldBeNull();
        rows[1].TaxAmount.ShouldBe(0m);
        rows[1].BaseTaxAmountAfterDiscountAmount.ShouldBe(0m);
        rows[1].FixedBaseTaxAmount.ShouldBeNull();
        rows[2].TaxAmount.ShouldBe(60m);
    }

    #endregion

    #region PR #72110 — Job Card Time-Log Overlap Predicate & Running Draft Logs

    [Fact]
    public void JobCardOverlap_SkipsMissingFromTimeAndDetectsClosedAndRunningOverlaps_PR72110()
    {
        var jc1 = Guid.NewGuid();
        var jc2 = Guid.NewGuid();
        var jc3 = Guid.NewGuid();
        var jcCancelled = Guid.NewGuid();
        var t0 = new DateTime(2026, 12, 26, 9, 0, 0);

        var existing = new[]
        {
            // Adjacent (ends at 10:00 when candidate starts at 10:00) -> NOT overlapping
            new JobCardOverlapTimeLog(Guid.NewGuid(), jc2, t0, t0.AddHours(1), IsDraft: false),
            // Overlaps 10:30..11:30
            new JobCardOverlapTimeLog(Guid.NewGuid(), jc2, t0.AddMinutes(90), t0.AddMinutes(150), IsDraft: false),
            // Running draft log started at 09:30 (ToTime == null) -> overlaps only when includeRunning == true
            new JobCardOverlapTimeLog(Guid.NewGuid(), jc3, t0.AddMinutes(30), null, IsDraft: true),
            // Cancelled job card -> ignored
            new JobCardOverlapTimeLog(Guid.NewGuid(), jcCancelled, t0.AddMinutes(60), t0.AddMinutes(120), IsDraft: false, IsCancelled: true),
            // Same parent Job Card -> ignored
            new JobCardOverlapTimeLog(Guid.NewGuid(), jc1, t0.AddMinutes(60), t0.AddMinutes(120), IsDraft: true),
        };

        // Missing FromTime -> early empty return
        var noStart = new JobCardOverlapTimeLog(Guid.NewGuid(), jc1, null, t0.AddHours(2));
        JobCardManager.FindOverlappingJobCardTimeLogs(noStart, existing, includeRunning: true).ShouldBeEmpty();

        // Candidate 10:00..11:00 without running logs -> matches only jc2 10:30..11:30
        var candidate = new JobCardOverlapTimeLog(Guid.NewGuid(), jc1, t0.AddHours(1), t0.AddHours(2));
        var closedOnly = JobCardManager.FindOverlappingJobCardTimeLogs(candidate, existing, includeRunning: false);
        closedOnly.Count.ShouldBe(1);
        closedOnly[0].JobCardId.ShouldBe(jc2);

        // With includeRunning == true -> also catches running draft log jc3
        var withRunning = JobCardManager.FindOverlappingJobCardTimeLogs(candidate, existing, includeRunning: true);
        withRunning.Count.ShouldBe(2);
        withRunning.ShouldContain(r => r.JobCardId == jc2);
        withRunning.ShouldContain(r => r.JobCardId == jc3);
    }

    #endregion

    #region PR #72794 — Company Warehouse Link Fields Ignore User Permissions

    [Fact]
    public void Company_MarksAllSevenWarehouseLinkFieldsIgnoreUserPermissions_PR72794()
    {
        var fields = new[]
        {
            nameof(Company.DefaultWarehouseForSalesReturnId),
            nameof(Company.DefaultInTransitWarehouseId),
            nameof(Company.DefaultWarehouseId),
            nameof(Company.SampleRetentionWarehouseId),
            nameof(Company.DefaultWipWarehouseId),
            nameof(Company.DefaultFgWarehouseId),
            nameof(Company.DefaultScrapWarehouseId),
            "default_warehouse_for_sales_return",
            "default_in_transit_warehouse",
            "default_warehouse",
            "sample_retention_warehouse",
            "default_wip_warehouse",
            "default_fg_warehouse",
            "default_scrap_warehouse",
        };

        foreach (var f in fields)
        {
            Company.ShouldIgnoreUserPermissionsForWarehouseField(f).ShouldBeTrue();
        }

        Company.ShouldIgnoreUserPermissionsForWarehouseField("default_bank_account").ShouldBeFalse();
        Company.ShouldIgnoreUserPermissionsForWarehouseField(null).ShouldBeFalse();
    }

    #endregion

    #region PR #69763 — Account Balance Report Filter Validation

    [Fact]
    public void AccountBalanceReport_ValidatesMandatoryDateAndAllowedRootAndAccountTypes_PR69763()
    {
        // Valid filters pass
        AccountBalanceService.ValidateAccountBalanceReportFilters(
            new DateTime(2026, 12, 26), rootType: "Asset", accountType: "Bank");

        // Missing date throws
        Should.Throw<BusinessException>(() =>
            AccountBalanceService.ValidateAccountBalanceReportFilters(null))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Invalid root type throws
        Should.Throw<BusinessException>(() =>
            AccountBalanceService.ValidateAccountBalanceReportFilters(new DateTime(2026, 12, 26), rootType: "BogusRoot"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Invalid account type throws
        Should.Throw<BusinessException>(() =>
            AccountBalanceService.ValidateAccountBalanceReportFilters(new DateTime(2026, 12, 26), accountType: "BogusAccountType"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    #endregion
}
