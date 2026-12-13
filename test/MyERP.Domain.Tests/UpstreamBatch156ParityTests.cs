using System;
using MyERP.Accounting.DomainServices;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Manufacturing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 156):
/// - PR #70629 (accounts/services/advances.py): skip auto-allocating advances for return invoices
/// - PR #70564 (accounts/services/child_item_update.py): fetch price list rate when new Update Items row omits rate
/// - PR #70527 (work_order/services/operations.py): populate Work Order operations from BOM on new API docs with empty tables
/// - PR #71093 (assets/doctype/asset/mapper.py): enforce Asset read permission in make_sales_invoice
/// </summary>
public class UpstreamBatch156ParityTests
{
    #region PR #70629 — Skip auto advances for return invoices

    [Fact]
    public void ResolveAutoAllocatedAdvancesForInvoice_ReturnsEmptyForReturnInvoice()
    {
        var advances = new[]
        {
            new OpenAdvanceAllocationCandidate("PaymentEntry", Guid.NewGuid(), 500m),
        };

        var result = PaymentReconciliationEngine.ResolveAutoAllocatedAdvancesForInvoice(
            isReturn: true,
            invoiceGrandTotal: 300m,
            openAdvances: advances);

        result.ShouldBeEmpty();
    }

    [Fact]
    public void ResolveAutoAllocatedAdvancesForInvoice_AllocatesUpToGrandTotalForRegularInvoice()
    {
        var pe1 = Guid.NewGuid();
        var pe2 = Guid.NewGuid();
        var advances = new[]
        {
            new OpenAdvanceAllocationCandidate("PaymentEntry", pe1, 200m),
            new OpenAdvanceAllocationCandidate("PaymentEntry", pe2, 250m),
        };

        var result = PaymentReconciliationEngine.ResolveAutoAllocatedAdvancesForInvoice(
            isReturn: false,
            invoiceGrandTotal: 320m,
            openAdvances: advances);

        result.Count.ShouldBe(2);
        result[0].ReferenceId.ShouldBe(pe1);
        result[0].AllocatedAmount.ShouldBe(200m);
        result[1].ReferenceId.ShouldBe(pe2);
        result[1].AllocatedAmount.ShouldBe(120m);
    }

    #endregion

    #region PR #70564 — Update Items fetches price list rate when rate omitted

    [Fact]
    public void ResolveNewOrderChildItemRates_UsesFetchedPriceListRateWhenRateOmitted()
    {
        var resolved = ChildItemUpdateService.ResolveNewOrderChildItemRates(
            providedRate: null,
            providedPriceListRate: null,
            fetchedPriceListRate: 149.996m,
            precision: 2);

        resolved.Rate.ShouldBe(150.00m);
        resolved.PriceListRate.ShouldBe(150.00m);
    }

    [Fact]
    public void ResolveNewOrderChildItemRates_PreservesExplicitZeroOrCustomRate()
    {
        var explicitZero = ChildItemUpdateService.ResolveNewOrderChildItemRates(
            providedRate: 0m,
            providedPriceListRate: 50m,
            fetchedPriceListRate: 120m);

        explicitZero.Rate.ShouldBe(0m);
        explicitZero.PriceListRate.ShouldBe(50m);

        var explicitCustom = ChildItemUpdateService.ResolveNewOrderChildItemRates(
            providedRate: 85m,
            providedPriceListRate: null,
            fetchedPriceListRate: 120m);

        explicitCustom.Rate.ShouldBe(85m);
        explicitCustom.PriceListRate.ShouldBe(0m);
    }

    #endregion

    #region PR #70527 — Work Order operations synced from BOM on new API docs

    [Fact]
    public void ShouldPopulateOperationsFromBom_FillsNewDocOnlyWhenBothTablesEmpty()
    {
        var bomId = Guid.NewGuid();

        // API/report creation leaves both operations and required_items empty -> populate operations
        WorkOrderManager.ShouldPopulateOperationsFromBom(
            isNewWorkOrder: true,
            hasExistingOperations: false,
            hasExistingRequiredItems: false,
            previousBomId: null,
            currentBomId: bomId,
            previousUseMultiLevelBom: false,
            currentUseMultiLevelBom: false).ShouldBeTrue();

        // Form filled required_items and user deliberately cleared operations -> do NOT repopulate
        WorkOrderManager.ShouldPopulateOperationsFromBom(
            isNewWorkOrder: true,
            hasExistingOperations: false,
            hasExistingRequiredItems: true,
            previousBomId: null,
            currentBomId: bomId,
            previousUseMultiLevelBom: false,
            currentUseMultiLevelBom: false).ShouldBeFalse();
    }

    [Fact]
    public void ShouldPopulateOperationsFromBom_ResyncsExistingDocWhenBomOrMultiLevelChanges()
    {
        var bom1 = Guid.NewGuid();
        var bom2 = Guid.NewGuid();

        WorkOrderManager.ShouldPopulateOperationsFromBom(
            isNewWorkOrder: false,
            hasExistingOperations: true,
            hasExistingRequiredItems: true,
            previousBomId: bom1,
            currentBomId: bom2,
            previousUseMultiLevelBom: false,
            currentUseMultiLevelBom: false).ShouldBeTrue();

        WorkOrderManager.ShouldPopulateOperationsFromBom(
            isNewWorkOrder: false,
            hasExistingOperations: true,
            hasExistingRequiredItems: true,
            previousBomId: bom1,
            currentBomId: bom1,
            previousUseMultiLevelBom: false,
            currentUseMultiLevelBom: true).ShouldBeTrue();

        WorkOrderManager.ShouldPopulateOperationsFromBom(
            isNewWorkOrder: false,
            hasExistingOperations: true,
            hasExistingRequiredItems: true,
            previousBomId: bom1,
            currentBomId: bom1,
            previousUseMultiLevelBom: false,
            currentUseMultiLevelBom: false).ShouldBeFalse();
    }

    #endregion

    #region PR #71093 — Asset read permission guard for make_sales_invoice

    [Fact]
    public void ValidateAssetReadPermissionForSalesInvoice_ThrowsWithoutReadPermission()
    {
        var assetId = Guid.NewGuid();

        var ex = Should.Throw<BusinessException>(() =>
            Asset.ValidateAssetReadPermissionForSalesInvoice(assetId, hasAssetReadPermission: false));

        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["assetId"].ShouldBe(assetId);
        ex.Data["permission"].ShouldBe("Asset.Read");

        Should.NotThrow(() =>
            Asset.ValidateAssetReadPermissionForSalesInvoice(assetId, hasAssetReadPermission: true));
    }

    #endregion
}
