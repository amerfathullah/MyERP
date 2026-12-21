using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Accounting.Entities;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.HumanResources.DomainServices;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 280 upstream ERPNext fixes:
/// - PR #62557 (chart_of_accounts_importer.py): select default Receivable/Payable accounts in company currency
/// - PR #62337 (vehicle.py &amp; vehicle_dashboard.py): allow optional insurance start/end dates and conditional Vehicle Log dashboard link
/// - PR #62729 (payment_request.py): enforce caller submit permission when immediately submitting a newly created Payment Request
/// - PR #62548 (employee.py): require User write access (or prior Employee-status disable) to re-enable a disabled User from Employee Active status
/// - PR #62679 &amp; #62796 (stock_controller.py &amp; ledger_preview.py): require ledger read access and apply data masking in ledger previews
/// - PR #62572 (set_fg_qty_on_job_card_material_request_transfers.py): restore missing fg_completed_qty on Job Card MR transfer entries
/// - PR #62703 (queries.js): null-safe items guard for Company Address lookup on item-less documents like Dunning
/// </summary>
public class UpstreamBatch280ParityTests
{
    #region PR #62557 — Chart Import Default Accounts in Company Currency

    [Fact]
    public void ChartOfAccountsImport_SelectDefaultAccountInCompanyCurrency_SkipsForeignCurrency_PR62557()
    {
        var companyId = Guid.NewGuid();
        var usdAr = new Account(Guid.NewGuid(), companyId, "1130-USD", "Debtors - USD", AccountType.Asset)
        {
            IsGroup = false,
            AccountSubType = AccountSubType.AccountsReceivable,
            Currency = "USD",
        };
        var myrAr = new Account(Guid.NewGuid(), companyId, "1130-MYR", "Debtors - MYR", AccountType.Asset)
        {
            IsGroup = false,
            AccountSubType = AccountSubType.AccountsReceivable,
            Currency = "MYR",
        };

        // USD appears first, but MYR company must select MYR Receivable
        var selected = ChartOfAccountsImportService.SelectDefaultAccountInCompanyCurrency(
            new[] { usdAr, myrAr }, "MYR", AccountSubType.AccountsReceivable, "Receivable");

        selected.ShouldBe(myrAr.Id);
    }

    #endregion

    #region PR #62337 — Vehicle Optional Insurance Dates & Dashboard Transactions

    [Fact]
    public void Vehicle_ValidateInsuranceDates_HandlesOptionalDatesAndDashboardLinks_PR62337()
    {
        var vehicle = new Vehicle(Guid.NewGuid(), Guid.NewGuid(), "WXY 1234");

        // Both null -> passes
        Should.NotThrow(() => vehicle.ValidateInsuranceDates());

        // Only start date set -> passes
        vehicle.InsuranceStartDate = new DateTime(2026, 1, 1);
        vehicle.InsuranceEndDate = null;
        Should.NotThrow(() => vehicle.ValidateInsuranceDates());

        // Start > End -> throws
        vehicle.InsuranceEndDate = new DateTime(2025, 12, 31);
        var ex = Should.Throw<BusinessException>(() => vehicle.ValidateInsuranceDates());
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Future carbon check date -> throws
        vehicle.InsuranceEndDate = new DateTime(2026, 12, 31);
        Should.Throw<BusinessException>(() => vehicle.ValidateInsuranceDates(
            carbonCheckDate: new DateTime(2026, 11, 1),
            today: new DateTime(2026, 10, 26)));

        Vehicle.GetDashboardTransactionDocTypes(hasVehicleLogDocType: false).ShouldBe(new[] { "Delivery Trip" });
        Vehicle.GetDashboardTransactionDocTypes(hasVehicleLogDocType: true).ShouldBe(new[] { "Vehicle Log", "Delivery Trip" });
    }

    #endregion

    #region PR #62729 — Payment Request Submit Permission on Create

    [Fact]
    public void PaymentRequest_ValidateSubmitPermissionOnCreate_RequiresCallerSubmitPerm_PR62729()
    {
        Should.NotThrow(() => PaymentRequest.ValidateSubmitPermissionOnCreate(submitDoc: false, callerHasSubmitPermission: false));
        Should.NotThrow(() => PaymentRequest.ValidateSubmitPermissionOnCreate(submitDoc: true, callerHasSubmitPermission: true));

        var ex = Should.Throw<BusinessException>(() =>
            PaymentRequest.ValidateSubmitPermissionOnCreate(submitDoc: true, callerHasSubmitPermission: false));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    #endregion

    #region PR #62548 — Re-Enable User From Employee Status Permission

    [Fact]
    public void EmployeeLifecycle_CanReenableUserFromEmployeeStatus_BlocksReenablingAdminDisabledUser_PR62548()
    {
        // Caller has User write access -> allowed
        EmployeeLifecycleManager.CanReenableUserFromEmployeeStatus(
            callerHasUserWritePermission: true,
            hasLastEnabledVersionChange: false,
            lastModifierHadRoleUserWritePermission: true).ShouldBeTrue();

        // Caller lacks User write access, last disable was by HR without role User write -> allowed
        EmployeeLifecycleManager.CanReenableUserFromEmployeeStatus(
            callerHasUserWritePermission: false,
            hasLastEnabledVersionChange: true,
            lastModifierHadRoleUserWritePermission: false).ShouldBeTrue();

        // Caller lacks User write access, last disable was by System Manager -> blocked
        EmployeeLifecycleManager.CanReenableUserFromEmployeeStatus(
            callerHasUserWritePermission: false,
            hasLastEnabledVersionChange: true,
            lastModifierHadRoleUserWritePermission: true).ShouldBeFalse();
    }

    #endregion

    #region PRs #62679 & #62796 — Ledger Preview Permission & Data Masking

    [Fact]
    public void DocumentPosting_EnforcesLedgerReadAccessAndMasksPreviewFields_PR62679_PR62796()
    {
        Should.NotThrow(() => DocumentPostingOrchestrator.ValidateLedgerPreviewAccess("GL Entry", true, true));
        Should.Throw<BusinessException>(() => DocumentPostingOrchestrator.ValidateLedgerPreviewAccess("GL Entry", true, false));
        Should.Throw<BusinessException>(() => DocumentPostingOrchestrator.ValidateLedgerPreviewAccess("Stock Ledger Entry", false, true));

        DocumentPostingOrchestrator.ShouldShowLedgerPreviewButton(isNewDocument: false, isDraft: true, canReadLedger: true).ShouldBeTrue();
        DocumentPostingOrchestrator.ShouldShowLedgerPreviewButton(isNewDocument: false, isDraft: true, canReadLedger: false).ShouldBeFalse();

        var masked = DocumentPostingOrchestrator.MaskLedgerPreviewEntries(
            new[]
            {
                new Dictionary<string, object?> { ["account"] = "Debtors", ["debit"] = 500m, ["party"] = "CUST-01" },
            },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "party" });

        masked[0]["account"].ShouldBe("Debtors");
        masked[0]["debit"].ShouldBe(500m);
        masked[0]["party"].ShouldBe("********");
    }

    #endregion

    #region PR #62572 — Restore Missing FG Qty on Job Card MR Transfers

    [Fact]
    public void WorkOrder_ResolveMissingJobCardMaterialRequestTransferFgQty_RestoresShortfallOnlyForEligibleTransfers_PR62572()
    {
        var jc = Guid.NewGuid();

        // Eligible submitted MR transfer with fg_completed_qty == 0 -> restores for_qty - transferred_qty
        WorkOrderManager.ResolveMissingJobCardMaterialRequestTransferFgQty(
            isSubmitted: true,
            purpose: "Material Transfer for Manufacture",
            jobCardId: jc,
            currentFgCompletedQty: 0m,
            isReturn: false,
            hasMaterialRequestItem: true,
            jobCardForQuantity: 10m,
            jobCardTransferredQty: 4m).ShouldBe(6m);

        // Already has fg_completed_qty > 0 -> 0 (untouched)
        WorkOrderManager.ResolveMissingJobCardMaterialRequestTransferFgQty(
            true, "Material Transfer for Manufacture", jc, 6m, false, true, 10m, 4m).ShouldBe(0m);

        // Not from Material Request -> 0
        WorkOrderManager.ResolveMissingJobCardMaterialRequestTransferFgQty(
            true, "Material Transfer for Manufacture", jc, 0m, false, false, 10m, 4m).ShouldBe(0m);
    }

    #endregion

    #region PR #62703 — Null-Safe Company Address Query for Item-less Documents (Dunning)

    [Fact]
    public void PartyDefaults_ResolveCompanyAddressQueryFilter_HandlesNullItemsAndDropShip_PR62703()
    {
        var companyId = Guid.NewGuid();

        // Item-less document (Dunning) -> filters to companyId without throwing
        PartyDefaultsService.ResolveCompanyAddressQueryFilter(companyId, itemDeliveredBySupplierFlags: null)
            .ShouldBe(companyId);

        // Drop-ship document -> unfiltered (null)
        PartyDefaultsService.ResolveCompanyAddressQueryFilter(companyId, new[] { false, true })
            .ShouldBeNull();
    }

    #endregion
}
