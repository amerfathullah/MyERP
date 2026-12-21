using System;
using System.Collections.Generic;
using MyERP.Assets.DomainServices;
using MyERP.Core.Entities;
using MyERP.CRM.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 269 upstream ERPNext fixes:
/// - PR #67900 (work_order/services/operations.py): set Work Order PlannedEndDate from latest operation PlannedEndTime across parallel operations
/// - PR #69258 (bom.py): resolve BOM item expense account fallback via CompanyDefaultAccountRegistry (StockAdjustment)
/// - PR #69638 (delivery_trip.py, asset_maintenance.py, portal/utils.py): resolve user emails &amp; display IDs instead of opaque user IDs
/// </summary>
public class UpstreamBatch269ParityTests
{
    #region PR #67900 — Work Order Planned End Date From Latest Operation End

    [Fact]
    public void WorkOrder_ResolvePlannedEndDate_UsesLatestOperationEndAcrossParallelOperations_PR67900()
    {
        var earlierFinish = new DateTime(2026, 12, 22, 14, 0, 0);
        var longerParallelOpFinish = new DateTime(2026, 12, 23, 18, 30, 0);
        var lastRowShorterFinish = new DateTime(2026, 12, 22, 16, 0, 0);

        // Even though the final row ends earlier, PlannedEndDate picks the max end time across all operations
        WorkOrderManager.ResolvePlannedEndDate(new DateTime?[]
        {
            earlierFinish,
            longerParallelOpFinish,
            null,
            lastRowShorterFinish,
        }).ShouldBe(longerParallelOpFinish);

        WorkOrderManager.ResolvePlannedEndDate(new DateTime?[] { null, null }).ShouldBeNull();
        WorkOrderManager.ResolvePlannedEndDate(Array.Empty<DateTime?>()).ShouldBeNull();
    }

    #endregion

    #region PR #69258 — BOM Item Expense Account Fallback via CompanyDefaultAccountRegistry

    [Fact]
    public void BomValidation_ResolveBomItemCompanyFallbackAccount_UsesStockAdjustmentWhenMissingOrOtherCompany_PR69258()
    {
        var company = new Company(Guid.NewGuid(), "Acme Sdn Bhd");
        var stockAdjId = Guid.NewGuid();
        var itemExpenseId = Guid.NewGuid();
        var otherCompanyId = Guid.NewGuid();
        company.DefaultStockAdjustmentAccountId = stockAdjId;

        // Same-company item expense account is kept
        BomValidationService.ResolveBomItemCompanyFallbackAccount(company, itemExpenseId, company.Id)
            .ShouldBe(itemExpenseId);

        // Missing item expense account falls back to Company StockAdjustment via registry
        BomValidationService.ResolveBomItemCompanyFallbackAccount(company, null, null)
            .ShouldBe(stockAdjId);

        // Account belonging to a different company falls back to target company's StockAdjustment
        BomValidationService.ResolveBomItemCompanyFallbackAccount(company, itemExpenseId, otherCompanyId)
            .ShouldBe(stockAdjId);

        // Null company returns null (e.g. Work Order requesting BOM items before selecting company)
        BomValidationService.ResolveBomItemCompanyFallbackAccount(null, itemExpenseId, company.Id)
            .ShouldBeNull();
    }

    #endregion

    #region PR #69638 — Delivery Trip, Asset Maintenance & Portal User Email Resolution

    [Fact]
    public void DeliveryTrip_ResolveDriverEmail_SkipsStandardUsersAndFallsBackToEmployeeEmail_PR69638()
    {
        // Linked non-standard driver user email wins
        DeliveryTrip.ResolveDriverEmail("usr-driver-1", "driver@acme.com", "usr-emp-1", "emp@acme.com")
            .ShouldBe("driver@acme.com");

        // Standard user (Administrator) is ignored and falls back to linked Employee personal/company email
        DeliveryTrip.ResolveDriverEmail("Administrator", "admin@acme.com", "usr-emp-1", null, "emp.personal@mail.com", "emp@acme.com")
            .ShouldBe("emp.personal@mail.com");

        DeliveryTrip.ResolveDriverEmail(null, null, "Guest", "guest@acme.com", null, "fleet@acme.com")
            .ShouldBe("fleet@acme.com");
    }

    [Fact]
    public void AssetMaintenance_ValidatesTeamMemberWithDisplayIdAndStoresAssigneeEmail_PR69638()
    {
        var teamMembers = new HashSet<string>(StringComparer.Ordinal) { "usr-tech-1" };

        Should.NotThrow(() => AssetLifecycleManager.ValidateMaintenanceTaskAssigneeInTeam(
            rowIndex: 1,
            assigneeUserId: "usr-tech-1",
            assigneeEmail: "tech1@acme.com",
            assigneeDisplayName: "Tech One",
            maintenanceTeamName: "Plant Ops",
            teamMemberUserIds: teamMembers));

        // Non-member throws error displaying email rather than opaque user ID
        var ex = Should.Throw<BusinessException>(() => AssetLifecycleManager.ValidateMaintenanceTaskAssigneeInTeam(
            rowIndex: 2,
            assigneeUserId: "usr-outsider-99",
            assigneeEmail: "outsider@acme.com",
            assigneeDisplayName: "Outsider",
            maintenanceTeamName: "Plant Ops",
            teamMemberUserIds: teamMembers));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("outsider@acme.com");
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldNotContain("usr-outsider-99");

        AssetLifecycleManager.ResolveMaintenanceLogAssigneeEmail("usr-tech-1", "tech1@acme.com")
            .ShouldBe("tech1@acme.com");
        AssetLifecycleManager.ResolveMaintenanceLogAssigneeEmail(null, "tech1@acme.com")
            .ShouldBeNull();
    }

    [Fact]
    public void LeadManager_ResolvePortalPartyContactFullName_DisambiguatesDualCustomerSupplier_PR69638()
    {
        LeadManager.ResolvePortalPartyContactFullName("Alice Tan", "Customer", existsInAlternatePartyType: false)
            .ShouldBe("Alice Tan");
        LeadManager.ResolvePortalPartyContactFullName("Alice Tan", "Supplier", existsInAlternatePartyType: true)
            .ShouldBe("Alice Tan-Supplier");
    }

    #endregion
}
