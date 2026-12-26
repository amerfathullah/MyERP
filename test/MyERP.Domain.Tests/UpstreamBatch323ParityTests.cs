using System;
using System.Collections.Generic;
using MyERP.Manufacturing.DomainServices;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream Batch 323 parity tests covering ERPNext PRs:
/// #63162 (Customer hold released on release_date + exempt consolidated POS invoices and returns),
/// #63173 (keep Job Card Material Requests out of Work Order pending qty),
/// #63174 (allow transfer_extra_materials_percentage in Work Order Material Requests),
/// #63135 (clear stale Customer on non-CustomerProvided Material Request before party-specific validation),
/// #62495 (block switching POS Settings to Sales Invoice with unconsolidated POS Invoices + mandatory POS fields).
/// </summary>
public class UpstreamBatch323ParityTests
{
    [Fact]
    public void PR63162_CustomerHold_UnblocksOnReleaseDateAndExemptsConsolidatedPosAndReturns()
    {
        var customer = new Customer(Guid.NewGuid(), Guid.NewGuid(), "Hold Customer")
        {
            OnHold = true,
            ReleaseDate = new DateTime(2026, 9, 10)
        };

        customer.IsBlockedOn(new DateTime(2026, 9, 9)).ShouldBeTrue();
        customer.IsBlockedOn(new DateTime(2026, 9, 10)).ShouldBeFalse();
        customer.IsBlockedOn(new DateTime(2026, 9, 11)).ShouldBeFalse();

        Customer.ShouldEnforceHoldOnDocument("Sales Invoice", isConsolidated: false, isReturn: false).ShouldBeTrue();
        Customer.ShouldEnforceHoldOnDocument("Sales Invoice", isConsolidated: true, isReturn: false).ShouldBeFalse();
        Customer.ShouldEnforceHoldOnDocument("Sales Invoice", isConsolidated: false, isReturn: true).ShouldBeFalse();
        Customer.ShouldEnforceHoldOnDocument("POS Invoice", isConsolidated: false, isReturn: true).ShouldBeFalse();
        Customer.ShouldEnforceHoldOnDocument("Quotation", isConsolidated: false, isReturn: false).ShouldBeFalse();
    }

    [Fact]
    public void PR63173_JobCardMaterialRequests_ExcludedFromWorkOrderPendingValidationAndAggregation()
    {
        var woId = Guid.NewGuid();
        var jcId = Guid.NewGuid();

        MaterialRequest.ShouldValidateWorkOrderPendingQty(woId, jobCardId: null, MaterialRequestType.MaterialTransfer)
            .ShouldBeTrue();
        MaterialRequest.ShouldValidateWorkOrderPendingQty(woId, jobCardId: jcId, MaterialRequestType.MaterialTransfer)
            .ShouldBeFalse();
        MaterialRequest.ShouldValidateWorkOrderPendingQty(woId, jobCardId: null, MaterialRequestType.Purchase)
            .ShouldBeFalse();

        WorkOrderManager.ShouldIncludeMaterialRequestInWorkOrderPendingQty(
            isSubmitted: true,
            materialRequestWorkOrderId: woId,
            targetWorkOrderId: woId,
            jobCardId: null,
            requestType: MaterialRequestType.MaterialTransfer,
            status: "Pending",
            stockQty: 10m,
            orderedQty: 4m).ShouldBeTrue();

        WorkOrderManager.ShouldIncludeMaterialRequestInWorkOrderPendingQty(
            isSubmitted: true,
            materialRequestWorkOrderId: woId,
            targetWorkOrderId: woId,
            jobCardId: jcId,
            requestType: MaterialRequestType.MaterialTransfer,
            status: "Pending",
            stockQty: 10m,
            orderedQty: 4m).ShouldBeFalse();
    }

    [Fact]
    public void PR63174_WorkOrderMaterialRequest_AllowsTransferExtraMaterialsPercentage()
    {
        // Required = 100, Transfer Extra = 10% -> allowed = 110
        WorkOrderManager.CalculateAllowedTransferQty(100m, 10m).ShouldBe(110m);

        // Already transferred 100, requesting 10 more -> within 110 allowance -> allowed!
        Should.NotThrow(() => WorkOrderManager.ValidateIncomingWorkOrderMaterialRequestQty(
            requiredQty: 100m,
            transferExtraMaterialsPercentage: 10m,
            transferredQty: 100m,
            requestedQty: 0m,
            pickedQty: 0m,
            incomingQty: 10m,
            itemCode: "RM-001",
            uom: "Nos",
            workOrderNumber: "WO-001"));

        // Requesting 11 more -> exceeds 110 allowance -> throws
        var ex = Should.Throw<BusinessException>(() => WorkOrderManager.ValidateIncomingWorkOrderMaterialRequestQty(
            requiredQty: 100m,
            transferExtraMaterialsPercentage: 10m,
            transferredQty: 100m,
            requestedQty: 0m,
            pickedQty: 0m,
            incomingQty: 11m,
            itemCode: "RM-001",
            uom: "Nos",
            workOrderNumber: "WO-001"));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Only 10");
    }

    [Fact]
    public void PR63135_MaterialRequest_ClearsStaleCustomerForNonCustomerProvidedRequestTypes()
    {
        var customerId = Guid.NewGuid();

        MaterialRequest.NormalizeCustomerForMaterialRequestType(MaterialRequestType.CustomerProvided, customerId)
            .ShouldBe(customerId);
        MaterialRequest.NormalizeCustomerForMaterialRequestType(MaterialRequestType.Purchase, customerId)
            .ShouldBeNull();
        MaterialRequest.NormalizeCustomerForMaterialRequestType(MaterialRequestType.MaterialTransfer, customerId)
            .ShouldBeNull();
    }

    [Fact]
    public void PR62495_PosSettings_BlocksSwitchToSalesInvoiceWithUnconsolidatedPosInvoicesAndEnforcesMandatoryFields()
    {
        var ex = Should.Throw<BusinessException>(() =>
            PosClosingEntry.ValidateCanSwitchPosInvoiceTypeToSalesInvoice(
                "Sales Invoice",
                new[] { "POS-INV-001", "POS-INV-002" }));
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("POS-INV-001, POS-INV-002");

        // No unconsolidated POS Invoices -> switch allowed
        Should.NotThrow(() =>
            PosClosingEntry.ValidateCanSwitchPosInvoiceTypeToSalesInvoice("Sales Invoice", Array.Empty<string>()));

        // Staying on POS Invoice -> allowed even if unconsolidated exist
        Should.NotThrow(() =>
            PosClosingEntry.ValidateCanSwitchPosInvoiceTypeToSalesInvoice("POS Invoice", new[] { "POS-INV-001" }));

        // Mandatory POS Settings fields enforcement (singular vs plural message)
        var specs = new[]
        {
            new PosMandatoryFieldSpec("po_no", "Customer PO No"),
            new PosMandatoryFieldSpec("remarks", "Remarks")
        };
        var singleEx = Should.Throw<BusinessException>(() =>
            SalesInvoice.ValidateMandatoryPosFields(
                "POS Invoice",
                "POS Invoice",
                isConsolidatedSalesInvoice: false,
                specs,
                new Dictionary<string, object?> { ["po_no"] = "", ["remarks"] = "ok" }));
        (singleEx.Data["detail"]?.ToString() ?? string.Empty).ShouldBe("Customer PO No is mandatory in POS Settings");

        var pluralEx = Should.Throw<BusinessException>(() =>
            SalesInvoice.ValidateMandatoryPosFields(
                "POS Invoice",
                "POS Invoice",
                isConsolidatedSalesInvoice: false,
                specs,
                new Dictionary<string, object?> { ["po_no"] = "", ["remarks"] = "" }));
        (pluralEx.Data["detail"]?.ToString() ?? string.Empty).ShouldBe("Customer PO No, Remarks are mandatory in POS Settings");
    }
}
