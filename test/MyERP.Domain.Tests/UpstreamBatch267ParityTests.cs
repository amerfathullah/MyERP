using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Accounting;
using MyERP.Accounting.DomainServices;
using MyERP.Core.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 267 upstream ERPNext fixes:
/// - PR #69257 (accounts/default_accounts.py): CompanyDefaultAccountRegistry purpose registry, fallback resolution, account validation &amp; auto-populate filtering
/// - PR #71878 (stock/doctype/inventory_dimension/inventory_dimension.py): server-side mandatory dimension field matrix (source, rejected, transfer) &amp; enforcement
/// - PR #71861 (selling/doctype/sales_order/sales_order.py): Sales Order / Subcontracting Order write-permission gate for cancelling stock reservations
/// - PR #70462 (public/js/bom_creator/design_view.js): BOM Creator STEP mesh path matcher for solid bodies under nested sub-assemblies
/// </summary>
public class UpstreamBatch267ParityTests
{
    #region PR #69257 — Company Default Account Registry

    [Fact]
    public void CompanyDefaultAccountRegistry_ResolvesFallbackChainAndThrowsWhenRequiredUnset_PR69257()
    {
        var company = new Company(Guid.NewGuid(), "Acme Sdn Bhd");
        var gainLossId = Guid.NewGuid();
        var gainSpecificId = Guid.NewGuid();
        company.ExchangeGainLossAccountId = gainLossId;

        // ExchangeGain falls back to ExchangeGainLoss when specific account is unset
        CompanyDefaultAccountRegistry.ResolveDefaultAccountId(company, CompanyDefaultAccountRegistry.ExchangeGain)
            .ShouldBe(gainLossId);
        CompanyDefaultAccountRegistry.ResolveDefaultAccountId(company, CompanyDefaultAccountRegistry.ExchangeLoss)
            .ShouldBe(gainLossId);

        // Specific ExchangeGain takes precedence over ExchangeGainLoss
        company.ExchangeGainAccountId = gainSpecificId;
        CompanyDefaultAccountRegistry.ResolveDefaultAccountId(company, CompanyDefaultAccountRegistry.ExchangeGain)
            .ShouldBe(gainSpecificId);

        // Null company returns null when not required, throws when required
        CompanyDefaultAccountRegistry.ResolveDefaultAccountId(null, CompanyDefaultAccountRegistry.Income, required: false)
            .ShouldBeNull();
        var ex = Should.Throw<BusinessException>(() =>
            CompanyDefaultAccountRegistry.ResolveDefaultAccountId(company, CompanyDefaultAccountRegistry.Income, required: true));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.DefaultAccountNotConfigured);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Default Income Account");

        // Unknown purpose throws ValidationFailed
        Should.Throw<BusinessException>(() => CompanyDefaultAccountRegistry.GetPurpose("NON_EXISTENT_PURPOSE"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
    }

    [Fact]
    public void CompanyDefaultAccountRegistry_ValidatesAccountFiltersAndPerpetualInventoryAutoPopulate_PR69257()
    {
        var companyId = Guid.NewGuid();
        var otherCompanyId = Guid.NewGuid();

        // Valid receivable account passes
        Should.NotThrow(() => CompanyDefaultAccountRegistry.ValidateAccountForPurpose(
            CompanyDefaultAccountRegistry.Receivable,
            companyId,
            companyId,
            "Debtors - ACME",
            AccountType.Asset,
            AccountSubType.AccountsReceivable));

        // Wrong company rejected
        Should.Throw<BusinessException>(() => CompanyDefaultAccountRegistry.ValidateAccountForPurpose(
            CompanyDefaultAccountRegistry.Receivable,
            otherCompanyId,
            companyId,
            "Debtors - OTHER",
            AccountType.Asset,
            AccountSubType.AccountsReceivable));

        // Group account rejected
        Should.Throw<BusinessException>(() => CompanyDefaultAccountRegistry.ValidateAccountForPurpose(
            CompanyDefaultAccountRegistry.Income,
            companyId,
            companyId,
            "Income Group",
            AccountType.Revenue,
            AccountSubType.OperatingRevenue,
            isGroup: true));

        // Asset Disposal requires P&L (Revenue/Expense), rejects Asset
        Should.Throw<BusinessException>(() => CompanyDefaultAccountRegistry.ValidateAccountForPurpose(
            CompanyDefaultAccountRegistry.AssetDisposal,
            companyId,
            companyId,
            "Fixed Assets",
            AccountType.Asset,
            AccountSubType.FixedAsset));

        // Auto-populate respects EnablePerpetualInventory
        var withoutPerpetual = CompanyDefaultAccountRegistry.GetAutoPopulatePurposes(enablePerpetualInventory: false)
            .Select(p => p.Key)
            .ToHashSet();
        var withPerpetual = CompanyDefaultAccountRegistry.GetAutoPopulatePurposes(enablePerpetualInventory: true)
            .Select(p => p.Key)
            .ToHashSet();

        withoutPerpetual.ShouldContain(CompanyDefaultAccountRegistry.Bank);
        withoutPerpetual.ShouldNotContain(CompanyDefaultAccountRegistry.Inventory);
        withoutPerpetual.ShouldNotContain(CompanyDefaultAccountRegistry.StockReceivedButNotBilled);
        withPerpetual.ShouldContain(CompanyDefaultAccountRegistry.Inventory);
        withPerpetual.ShouldContain(CompanyDefaultAccountRegistry.StockReceivedButNotBilled);
        withPerpetual.ShouldContain(CompanyDefaultAccountRegistry.StockDeliveredButNotBilled);
    }

    #endregion

    #region PR #71878 — Server-Side Mandatory Inventory Dimension Field Matrix

    [Fact]
    public void InventoryDimension_GetMandatoryDimensionFields_CoversSourceRejectedAndTransfer_PR71878()
    {
        var shelfDim = new InventoryDimensionDefinition(
            DimensionName: "Shelf",
            SourceFieldName: "shelf",
            DocumentType: null,
            ApplyToAllDocumentTypes: true,
            IsRequired: true);

        // Stock Entry Detail: source conditioned on doc.s_warehouse, transfer to_shelf on doc.t_warehouse
        var seFields = InventoryDimensionValidationService.GetMandatoryDimensionFields("Stock Entry Detail", shelfDim);
        seFields.Count.ShouldBe(2);
        seFields[0].FieldName.ShouldBe("shelf");
        seFields[0].Condition.ShouldBe("(doc.s_warehouse)");
        seFields[1].FieldName.ShouldBe("to_shelf");
        seFields[1].Condition.ShouldBe("(doc.t_warehouse)");

        // Purchase Receipt Item: base (conditioned on doc.qty per PR #72517) + rejected_shelf + from_shelf (internal supplier)
        var prFields = InventoryDimensionValidationService.GetMandatoryDimensionFields("Purchase Receipt Item", shelfDim);
        prFields.Count.ShouldBe(3);
        prFields[0].FieldName.ShouldBe("shelf");
        prFields[0].Condition.ShouldBe("(doc.qty)");
        prFields[1].FieldName.ShouldBe("rejected_shelf");
        prFields[1].Condition.ShouldBe("(doc.rejected_qty > 0)");
        prFields[2].FieldName.ShouldBe("from_shelf");
        prFields[2].Condition.ShouldBe("(parent.is_internal_supplier == 1)");

        // Conditional (non-reqd) dimension joins backend condition cleanly
        var condDim = new InventoryDimensionDefinition(
            DimensionName: "Rack",
            SourceFieldName: "rack",
            DocumentType: "Delivery Note Item",
            ApplyToAllDocumentTypes: false,
            IsRequired: false,
            MandatoryDependsOnBackend: "doc.qty > 10");
        var dnFields = InventoryDimensionValidationService.GetMandatoryDimensionFields("Delivery Note Item", condDim);
        dnFields[0].FieldName.ShouldBe("rack");
        dnFields[0].Condition.ShouldBe("(doc.qty > 10)");
        dnFields[1].FieldName.ShouldBe("to_rack");
        dnFields[1].Condition.ShouldBe("(parent.is_internal_customer == 1) and (doc.qty > 10)");
    }

    [Fact]
    public void InventoryDimension_ValidateMandatoryDimensions_EnforcesTransferAndRejectedAndSkipsServiceRows_PR71878()
    {
        var dims = new[]
        {
            new InventoryDimensionDefinition("Shelf", "shelf", null, ApplyToAllDocumentTypes: true, IsRequired: true),
        };

        // Stock Entry receipt (no s_warehouse, has t_warehouse) requires to_shelf, not shelf
        var receiptRowMissingTarget = new InventoryDimensionRowSnapshot(
            RowIndex: 1,
            IsStockItem: true,
            DimensionValues: new Dictionary<string, string?>(),
            SourceWarehouseId: null,
            TargetWarehouseId: Guid.NewGuid());
        var ex = Should.Throw<BusinessException>(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "Stock Entry", "Stock Entry Detail", isCancelled: false, isDraft: false,
                ignoreMandatory: false, updateStock: true, dims, new[] { receiptRowMissingTarget }));
        (ex.Data["fieldName"]?.ToString() ?? string.Empty).ShouldBe("to_shelf");

        // Providing to_shelf passes for receipt row without s_warehouse
        var receiptRowValid = receiptRowMissingTarget with
        {
            DimensionValues = new Dictionary<string, string?> { ["to_shelf"] = "A-01" },
        };
        Should.NotThrow(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "Stock Entry", "Stock Entry Detail", isCancelled: false, isDraft: false,
                ignoreMandatory: false, updateStock: true, dims, new[] { receiptRowValid }));

        // Purchase Receipt with RejectedQty > 0 requires rejected_shelf
        var prRowMissingRejected = new InventoryDimensionRowSnapshot(
            RowIndex: 2,
            IsStockItem: true,
            DimensionValues: new Dictionary<string, string?> { ["shelf"] = "A-01" },
            RejectedQty: 3m);
        var prEx = Should.Throw<BusinessException>(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "Purchase Receipt", "Purchase Receipt Item", isCancelled: false, isDraft: false,
                ignoreMandatory: false, updateStock: true, dims, new[] { prRowMissingRejected }));
        (prEx.Data["fieldName"]?.ToString() ?? string.Empty).ShouldBe("rejected_shelf");

        // Service item row is always skipped
        var serviceRow = new InventoryDimensionRowSnapshot(
            RowIndex: 3,
            IsStockItem: false,
            DimensionValues: new Dictionary<string, string?>(),
            SourceWarehouseId: Guid.NewGuid(),
            TargetWarehouseId: Guid.NewGuid());
        Should.NotThrow(() =>
            InventoryDimensionValidationService.ValidateMandatoryDimensions(
                "Stock Entry", "Stock Entry Detail", isCancelled: false, isDraft: false,
                ignoreMandatory: false, updateStock: true, dims, new[] { serviceRow }));
    }

    #endregion

    #region PR #71861 — Sales Order Write Check Before Cancelling Stock Reservations

    [Fact]
    public void StockReservation_RequiresOrderWritePermissionForDirectUserCancel_PR71861()
    {
        StockReservationManager.CanCancelOrderReservationsForUser(
            hasOrderWritePermission: true,
            canCancelStockReservation: true,
            hasReservedStock: true,
            isSubcontracted: false).ShouldBeTrue();

        // Read-only Sales Order user cannot unreserve even with Stock Reservation cancel permission
        StockReservationManager.CanCancelOrderReservationsForUser(
            hasOrderWritePermission: false,
            canCancelStockReservation: true,
            hasReservedStock: true,
            isSubcontracted: false).ShouldBeFalse();

        // Subcontracted SO hides direct SO unreserve button
        StockReservationManager.CanCancelOrderReservationsForUser(
            hasOrderWritePermission: true,
            canCancelStockReservation: true,
            hasReservedStock: true,
            isSubcontracted: true).ShouldBeFalse();

        // Direct user endpoint enforces write permission; internal order cancel/close bypasses it
        StockReservationManager.RequiresOrderWritePermissionForCancellation(isDirectUserCall: true).ShouldBeTrue();
        StockReservationManager.RequiresOrderWritePermissionForCancellation(isDirectUserCall: false).ShouldBeFalse();
    }

    #endregion

    #region PR #70462 — BOM Creator STEP Mesh Path Matcher for Named Solid Bodies

    [Fact]
    public void BomCreator_DoesDesignPathMatchPart_HighlightsSolidBodiesInNestedAssemblies_PR70462()
    {
        var rootAsm = new BomDesignPartNode("MainFrame", "ASM-100");
        var subAsm = new BomDesignPartNode("DriveModule", "SUB-200");
        var gear = new BomDesignPartNode("SpurGear", "PRT-300", Aliases: new[] { "Solid_SpurGear_01" });

        // Top index skips design root wrapper when present
        var path = new[] { "RobotDesign", "MainFrame", "DriveModule", "SpurGear", "Solid_SpurGear_01" };
        BomCreatorService.ResolveDesignTopIndex(path, "RobotDesign", "TOP-000").ShouldBe(1);

        // Matches nested leaf part even when mesh path ends in solid body name rather than part name
        BomCreatorService.DoesDesignPathMatchPart(
            path,
            gear,
            ancestors: new[] { rootAsm, subAsm },
            designName: "RobotDesign").ShouldBeTrue();

        // Top-level part matches directly at top index
        BomCreatorService.DoesDesignPathMatchPart(
            new[] { "RobotDesign", "MainFrame", "FrameBody" },
            rootAsm,
            ancestors: Array.Empty<BomDesignPartNode>(),
            designName: "RobotDesign").ShouldBeTrue();

        // Wrong top assembly never matches even if leaf name collides
        BomCreatorService.DoesDesignPathMatchPart(
            new[] { "RobotDesign", "OtherFrame", "DriveModule", "SpurGear" },
            gear,
            ancestors: new[] { rootAsm, subAsm },
            designName: "RobotDesign").ShouldBeFalse();
    }

    #endregion
}
