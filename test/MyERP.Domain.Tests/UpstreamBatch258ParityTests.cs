using System;
using System.Collections.Generic;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests for Batch 258:
/// - PR #70440: Valuation Rate Breakdown HTML-escaped error messages &amp; existence checks before permission checks
/// - PR #70305: StatusUpdater validate_overflow vs validate_qty &amp; Supplier Quotation overflow warnings
/// </summary>
public class UpstreamBatch258ParityTests
{
    // ── PR #70440: Valuation Rate Breakdown access & HTML-escaped messages ──

    [Fact]
    public void ValidateValuationBreakdownAccess_ShouldThrowEntityNotFound_BeforePermissionCheck_AndEscapeHtml()
    {
        var ex = Should.Throw<BusinessException>(() =>
            StockLedgerAuditService.ValidateValuationBreakdownAccess(
                hasSleReadPermission: true,
                itemCode: "<img src=x onerror=alert(1)>",
                itemExists: false,
                hasItemReadPermission: false,
                warehouseName: "Main WH",
                warehouseExists: true,
                hasWarehouseReadPermission: true));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.EntityNotFound);
        var detail = ex.Data["detail"]?.ToString() ?? string.Empty;
        detail.ShouldContain("&lt;img src=x onerror=alert(1)&gt;");
        detail.ShouldNotContain("<img");
        detail.ShouldEndWith("does not exist");
    }

    [Fact]
    public void ValidateValuationBreakdownAccess_ShouldThrowEntityNotFound_ForMissingWarehouse_BeforePermissionCheck()
    {
        var ex = Should.Throw<BusinessException>(() =>
            StockLedgerAuditService.ValidateValuationBreakdownAccess(
                hasSleReadPermission: true,
                itemCode: "ITEM-01",
                itemExists: true,
                hasItemReadPermission: true,
                warehouseName: "<b>Ghost WH</b>",
                warehouseExists: false,
                hasWarehouseReadPermission: false));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.EntityNotFound);
        var detail = ex.Data["detail"]?.ToString() ?? string.Empty;
        detail.ShouldBe("Warehouse &lt;b&gt;Ghost WH&lt;/b&gt; does not exist");
    }

    [Fact]
    public void ValidateValuationBreakdownAccess_ShouldThrowPermissionError_WhenExistsButNotPermitted()
    {
        var ex = Should.Throw<BusinessException>(() =>
            StockLedgerAuditService.ValidateValuationBreakdownAccess(
                hasSleReadPermission: true,
                itemCode: "ITEM-01",
                itemExists: true,
                hasItemReadPermission: false,
                warehouseName: "Main WH",
                warehouseExists: true,
                hasWarehouseReadPermission: true));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Not permitted to read Item ITEM-01.");
    }

    [Fact]
    public void ValidateValuationBreakdownAccess_ShouldPass_WhenAllExistAndPermitted()
    {
        Should.NotThrow(() =>
            StockLedgerAuditService.ValidateValuationBreakdownAccess(
                hasSleReadPermission: true,
                itemCode: "ITEM-01",
                itemExists: true,
                hasItemReadPermission: true,
                warehouseName: "Main WH",
                warehouseExists: true,
                hasWarehouseReadPermission: true));
    }

    [Fact]
    public void ValidateValuationBreakdownRepostEntry_ShouldEscapeHtml_WhenMissingOrCancelled()
    {
        var ex = Should.Throw<BusinessException>(() =>
            StockLedgerAuditService.ValidateValuationBreakdownRepostEntry(
                entryName: "<script>alert(1)</script>",
                entryExists: true,
                isCancelled: true));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.EntityNotFound);
        (ex.Data["detail"]?.ToString() ?? string.Empty)
            .ShouldBe("Stock Ledger Entry &lt;script&gt;alert(1)&lt;/script&gt; does not exist");
    }

    [Fact]
    public void ValidateValuationBreakdownFocusBelongsToItem_ShouldEscapeBothNames()
    {
        var ex = Should.Throw<BusinessException>(() =>
            StockLedgerAuditService.ValidateValuationBreakdownFocusBelongsToItem(
                focusDocType: "Batch",
                focusName: "B<1>",
                itemCode: "I&2",
                focusExists: true,
                focusItemCode: "OTHER"));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty)
            .ShouldBe("Batch B&lt;1&gt; does not belong to item I&amp;2");
    }

    [Fact]
    public void ValidateValuationBreakdownAnchor_ShouldEscapeEntryName_WhenMismatched()
    {
        var ex = Should.Throw<BusinessException>(() =>
            StockLedgerAuditService.ValidateValuationBreakdownAnchor(
                entryName: "SLE-\"xss\"",
                anchorExists: true,
                anchorItemCode: "ITEM-A",
                anchorWarehouse: "WH-1",
                expectedItemCode: "ITEM-A",
                expectedWarehouse: "WH-2"));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty)
            .ShouldBe("Stock Ledger Entry SLE-&quot;xss&quot; does not belong to this item and warehouse");
    }

    // ── PR #70305: StatusUpdater validate_overflow & Supplier Quotation warnings ──

    [Fact]
    public void EvaluateStatusUpdaterOverflowPolicy_PurchaseOrderToSupplierQuotation_ShouldWarnWithoutBlocking()
    {
        var policy = TransactionValidationService.EvaluateStatusUpdaterOverflowPolicy(
            "Purchase Order",
            "Supplier Quotation");

        policy.ValidateOverflow.ShouldBeFalse();
        policy.WarnOnOverflow.ShouldBeTrue();
        policy.EnforceAllowanceRules.ShouldBeTrue();
    }

    [Theory]
    [InlineData("Pick List", "Material Request", false, false, false, true)]
    [InlineData("Purchase Receipt", "Material Request", false, false, false, true)]
    [InlineData("Purchase Invoice", "Material Request", false, false, false, true)]
    [InlineData("Subcontracting Receipt", "Subcontracting Receipt", true, false, false, true)]
    [InlineData("Purchase Order", "Material Request", false, true, false, true)]
    [InlineData("Delivery Note", "Packed Item", false, true, false, false)]
    public void EvaluateStatusUpdaterOverflowPolicy_ShouldClassifyDoctypePairsAccurately(
        string sourceDocType,
        string targetDocType,
        bool isReturn,
        bool expectedValidateOverflow,
        bool expectedWarnOnOverflow,
        bool expectedEnforceAllowance)
    {
        var policy = TransactionValidationService.EvaluateStatusUpdaterOverflowPolicy(
            sourceDocType,
            targetDocType,
            isReturn);

        policy.ValidateOverflow.ShouldBe(expectedValidateOverflow);
        policy.WarnOnOverflow.ShouldBe(expectedWarnOnOverflow);
        policy.EnforceAllowanceRules.ShouldBe(expectedEnforceAllowance);
    }

    [Fact]
    public void ShouldWarnAboutOverflow_ShouldTriggerOnDraftSaveOrRelevantUpdateItemsChange()
    {
        TransactionValidationService.ShouldWarnAboutOverflow(true, false, false, false, false).ShouldBeTrue();
        TransactionValidationService.ShouldWarnAboutOverflow(false, true, true, false, false).ShouldBeTrue();
        TransactionValidationService.ShouldWarnAboutOverflow(false, true, false, true, false).ShouldBeTrue();
        TransactionValidationService.ShouldWarnAboutOverflow(false, true, false, false, true).ShouldBeTrue();
        TransactionValidationService.ShouldWarnAboutOverflow(false, true, false, false, false).ShouldBeFalse();
        TransactionValidationService.ShouldWarnAboutOverflow(false, false, true, true, true).ShouldBeFalse();
    }

    [Fact]
    public void BuildTargetQtyOverflowWarnings_DraftPo_ShouldAggregateCurrentRowsWithAlreadyOrderedQty()
    {
        var sqItem1 = Guid.NewGuid();
        var sqItem2 = Guid.NewGuid();

        var sourceRows = new[]
        {
            new TargetQtyOverflowSourceRow(2, sqItem2, "ITEM-B", 4m, "Nos"),
            new TargetQtyOverflowSourceRow(1, sqItem1, "ITEM-A", 6m, "Kg"),
            new TargetQtyOverflowSourceRow(3, sqItem1, "ITEM-A", 5m, "Kg"),
        };

        var targets = new Dictionary<Guid, TargetQtyOverflowSnapshot>
        {
            [sqItem1] = new(sqItem1, "SQ-0001", TargetRefQty: 10m, CurrentFulfilledQty: 2m), // 2 + (6+5) = 13 -> over 3
            [sqItem2] = new(sqItem2, "SQ-0001", TargetRefQty: 10m, CurrentFulfilledQty: 6m), // 6 + 4 = 10 -> no overflow
        };

        var warnings = TransactionValidationService.BuildTargetQtyOverflowWarnings(
            isDraft: true,
            targetParentDocType: "Supplier Quotation",
            sourceRows,
            targets);

        warnings.Count.ShouldBe(1);
        warnings[0].RowIdx.ShouldBe(1);
        warnings[0].ItemCode.ShouldBe("ITEM-A");
        warnings[0].OverQty.ShouldBe(3m);
        warnings[0].Uom.ShouldBe("Kg");
        warnings[0].Message.ShouldBe(
            "Row #1: Item ITEM-A exceeds the quantity in Supplier Quotation SQ-0001 by 3 Kg, counting all documents made against it.");
    }

    [Fact]
    public void BuildTargetQtyOverflowWarnings_SubmittedUpdateItems_ShouldNotDoubleCountCurrentRows()
    {
        var sqItem = Guid.NewGuid();
        var sourceRows = new[]
        {
            new TargetQtyOverflowSourceRow(1, sqItem, "ITEM-A", 12m, "Nos"),
        };
        // Submitted PO already updated SQ ordered_qty to 12 via update_prevdoc_status()
        var targets = new Dictionary<Guid, TargetQtyOverflowSnapshot>
        {
            [sqItem] = new(sqItem, "SQ-0002", TargetRefQty: 10m, CurrentFulfilledQty: 12m),
        };

        var warnings = TransactionValidationService.BuildTargetQtyOverflowWarnings(
            isDraft: false,
            targetParentDocType: "Supplier Quotation",
            sourceRows,
            targets);

        warnings.Count.ShouldBe(1);
        warnings[0].OverQty.ShouldBe(2m);
    }
}
