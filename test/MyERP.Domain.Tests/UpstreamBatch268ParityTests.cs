using System;
using MyERP.CRM.DomainServices;
using MyERP.HumanResources.DomainServices;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Support.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 268 upstream ERPNext fixes:
/// - PR #71131 (manufacturing): shared Work Order WIP warehouse, Job Card remaining/unbooked loss qty, BOM backflush resolution &amp; later operation loss sum
/// - PR #69638 (crm/hr/support): compare/store user emails instead of opaque user IDs across Lead, Employee, and Issue
/// - PR #69639 (pos): display user email/name instead of opaque ID, fix POS Closing cashier mismatch to reference closing user, skip blank POS Profile user rows
/// </summary>
public class UpstreamBatch268ParityTests
{
    #region PR #71131 — Shared Manufacturing Quantity, Warehouse & Backflush Helpers

    [Fact]
    public void JobCard_ComputesQtyLeftToManufactureAndUnbookedProcessLoss_PR71131()
    {
        JobCard.GetQtyLeftToManufacture(qtyToProduce: 100m, manufacturedQty: 60m, consumedProcessLoss: 5m)
            .ShouldBe(35m);

        JobCard.GetUnbookedProcessLossQty(processLossQty: 8m, consumedProcessLoss: 3m)
            .ShouldBe(5m);

        // Never returns negative unbooked loss when consumed exceeds recorded loss
        JobCard.GetUnbookedProcessLossQty(processLossQty: 2m, consumedProcessLoss: 5m)
            .ShouldBe(0m);
    }

    [Fact]
    public void WorkOrder_UsesWipWarehouseAndResolvesManufactureAndJobCardWarehouses_PR71131()
    {
        var woWip = Guid.NewGuid();
        var woSrc = Guid.NewGuid();
        var opWip = Guid.NewGuid();
        var opSrc = Guid.NewGuid();

        WorkOrderManager.UsesWipWarehouse(skipTransfer: false, fromWipWarehouse: false).ShouldBeTrue();
        WorkOrderManager.UsesWipWarehouse(skipTransfer: true, fromWipWarehouse: true).ShouldBeTrue();
        WorkOrderManager.UsesWipWarehouse(skipTransfer: true, fromWipWarehouse: false).ShouldBeFalse();

        // Manufacture source warehouse uses WIP whenever UsesWipWarehouse holds
        WorkOrderManager.ResolveManufactureSourceWarehouse(skipTransfer: true, fromWipWarehouse: true, woWip, woSrc)
            .ShouldBe(woWip);
        WorkOrderManager.ResolveManufactureSourceWarehouse(skipTransfer: true, fromWipWarehouse: false, woWip, woSrc)
            .ShouldBe(woSrc);

        // Job Card warehouse prefers operation WIP when tracking semi-finished goods and using WIP
        WorkOrderManager.ResolveJobCardWipWarehouse(
            trackSemiFinishedGoods: true, skipTransfer: false, fromWipWarehouse: false,
            woWip, woSrc, opWip, opSrc).ShouldBe(opWip);
        WorkOrderManager.ResolveJobCardWipWarehouse(
            trackSemiFinishedGoods: false, skipTransfer: false, fromWipWarehouse: false,
            woWip, woSrc, opWip, opSrc).ShouldBe(woWip);
        WorkOrderManager.ResolveJobCardWipWarehouse(
            trackSemiFinishedGoods: true, skipTransfer: true, fromWipWarehouse: false,
            woWip, woSrc, opWip, opSrc).ShouldBe(woSrc);
    }

    [Fact]
    public void WorkOrder_ResolvesBackflushAndSumsLaterOperationProcessLoss_PR71131()
    {
        // Picks first non-empty BOM backflush setting before falling back to Manufacturing Settings
        WorkOrderManager.ResolveBackflushBasedOn(new[] { null, " ", "BOM", "Material Transferred for Manufacture" }, "Fallback")
            .ShouldBe("BOM");
        WorkOrderManager.ResolveBackflushBasedOn(new string?[] { null, "" }, "Material Transferred for Manufacture")
            .ShouldBe("Material Transferred for Manufacture");

        var op1 = Guid.NewGuid();
        var op2 = Guid.NewGuid();
        var op3 = Guid.NewGuid();
        var opFg = Guid.NewGuid();

        var ops = new[]
        {
            new WorkOrderOperationLossRow(op1, RowIndex: 1, SequenceId: 1, HasFinishedGood: false, ProcessLossQty: 2m),
            new WorkOrderOperationLossRow(op2, RowIndex: 2, SequenceId: 2, HasFinishedGood: false, ProcessLossQty: 4m),
            new WorkOrderOperationLossRow(op3, RowIndex: 3, SequenceId: 3, HasFinishedGood: false, ProcessLossQty: 3m),
            new WorkOrderOperationLossRow(opFg, RowIndex: 4, SequenceId: 4, HasFinishedGood: true, ProcessLossQty: 10m),
        };

        // Later loss after op1 includes op2 (4) + op3 (3), excludes op1 (same seq) and opFg (finished good)
        WorkOrderManager.GetLaterOperationProcessLoss(op1, ops).ShouldBe(7m);
        WorkOrderManager.GetLaterOperationProcessLoss(op2, ops).ShouldBe(3m);
        WorkOrderManager.GetLaterOperationProcessLoss(op3, ops).ShouldBe(0m);
    }

    #endregion

    #region PR #69638 — Store & Compare User Email Instead of Opaque User ID

    [Fact]
    public void Lead_RejectsLeadEmailMatchingLeadOwnerEmail_PR69638()
    {
        Should.Throw<BusinessException>(() =>
            LeadManager.ValidateLeadEmailNotOwnerEmail("Alice@Acme.com", "alice@acme.com"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        Should.NotThrow(() =>
            LeadManager.ValidateLeadEmailNotOwnerEmail("prospect@client.com", "alice@acme.com"));
    }

    [Fact]
    public void Employee_ResolvesLinkedUserEmailSkippingStandardUsers_PR69638()
    {
        EmployeeLifecycleManager.ResolveLinkedUserEmail("Administrator", "admin@acme.com").ShouldBeNull();
        EmployeeLifecycleManager.ResolveLinkedUserEmail("Guest", "guest@acme.com").ShouldBeNull();
        EmployeeLifecycleManager.ResolveLinkedUserEmail("usr-42", "ali@acme.com").ShouldBe("ali@acme.com");

        // Falls back to personal email then company email when linked user is Administrator
        EmployeeLifecycleManager.ResolveEmployeeEmail("Administrator", "admin@acme.com", "personal@mail.com", "work@acme.com")
            .ShouldBe("personal@mail.com");
        EmployeeLifecycleManager.ResolveEmployeeEmail("usr-42", "ali@acme.com", "personal@mail.com", "work@acme.com")
            .ShouldBe("ali@acme.com");
    }

    [Fact]
    public void Issue_ResolvesRaisedByEmailAndEvaluatesPortalPermissionByEmail_PR69638()
    {
        // Guest preserves typed email address
        Issue.ResolveRaisedByEmail("visitor@example.com", "Guest", null, isWebFormNew: true)
            .ShouldBe("visitor@example.com");

        // Authenticated user populates email (not opaque ID) when blank or new web form
        Issue.ResolveRaisedByEmail("old@example.com", "usr-99", "customer@acme.com", isWebFormNew: true)
            .ShouldBe("customer@acme.com");
        Issue.ResolveRaisedByEmail(null, "usr-99", "customer@acme.com", isWebFormNew: false)
            .ShouldBe("customer@acme.com");

        // Website permission matches raised_by against user email; Guest denied; sibling customer read-only
        Issue.HasWebsitePermission("customer@acme.com", "usr-99", "CUSTOMER@acme.com", belongsToSameCustomer: false, isReadPermission: false)
            .ShouldBeTrue();
        Issue.HasWebsitePermission("other@acme.com", "usr-99", "customer@acme.com", belongsToSameCustomer: true, isReadPermission: true)
            .ShouldBeTrue();
        Issue.HasWebsitePermission("other@acme.com", "usr-99", "customer@acme.com", belongsToSameCustomer: true, isReadPermission: false)
            .ShouldBeFalse();
        Issue.HasWebsitePermission("guest@example.com", "Guest", "guest@example.com", belongsToSameCustomer: true, isReadPermission: true)
            .ShouldBeFalse();
    }

    #endregion

    #region PR #69639 — User Display ID & POS Closing / Profile Fixes

    [Fact]
    public void PosConsolidation_FormatsDisplayIdCashierMismatchAndFiltersBlankProfileUsers_PR69639()
    {
        PosConsolidationService.FormatUserDisplayId("cashier@acme.com", "Jane", "usr-1")
            .ShouldBe("cashier@acme.com");
        PosConsolidationService.FormatUserDisplayId(null, "Jane", "usr-1")
            .ShouldBe("Jane");
        PosConsolidationService.FormatUserDisplayId(null, null, "usr-1")
            .ShouldBe("usr-1");

        PosConsolidationService.FormatPosClosingCashierMismatchMessage(
            isSalesInvoice: false,
            closingEntryUserEmail: "cashier@acme.com",
            closingEntryUserName: "Jane",
            closingEntryUserId: "usr-1")
            .ShouldBe("POS Invoice isn't created by user cashier@acme.com");

        PosConsolidationService.FormatPosClosingCashierMismatchMessage(
            isSalesInvoice: true,
            closingEntryUserEmail: null,
            closingEntryUserName: "Jane",
            closingEntryUserId: "usr-1")
            .ShouldBe("Sales Invoice isn't created by user Jane");

        var filtered = PosConsolidationService.FilterConfiguredPosProfileUserIds(new[] { null, "  ", "usr-1", " usr-2 " });
        filtered.ShouldBe(new[] { "usr-1", "usr-2" });
    }

    #endregion
}
