using System;
using System.Collections.Generic;
using MyERP.Assets.DomainServices;
using MyERP.Manufacturing;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.DomainServices;
using MyERP.Tax.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 284 upstream ERPNext fixes:
/// - PR #61589 (job_card.py): derive Workstation status from active Job Card statuses including in-memory current card
/// - PR #61488 (vat_audit_report.py): separate Add (input) and Deduct (output) VAT buckets for reverse-charge invoices
/// - PR #60641 (production_plan.py): reject Item Templates (HasVariants=true) in Production Plans
/// - PR #61296 (accounts_controller.py): skip applying source additional discounts when mapped slice adds zero rows
/// - PR #61314 (item_price_stock.py): display Item Price Stock report rates in the Item Price's own currency
/// - PR #61481 (asset/depreciation.py): enforce Asset Depreciation Schedule, Asset, and Journal Entry permissions
/// - PR #61619 (master_production_schedule): cover individual dated MRP demand parts against supply arrival dates
/// </summary>
public class UpstreamBatch284ParityTests
{
    #region PR #61589 — Workstation Status Priority From Active Job Cards

    [Fact]
    public void JobCard_ResolveWorkstationStatusFromJobCards_PrioritizesWipThenOnHoldThenOff_PR61589()
    {
        var currentId = Guid.NewGuid();
        var otherId = Guid.NewGuid();

        // Current card is On Hold, another card is Open -> Idle (not Off!)
        JobCard.ResolveWorkstationStatusFromJobCards(
            currentId,
            currentJobCardIsDraft: true,
            currentJobCardStatus: JobCardStatus.OnHold,
            otherDraftNonCompletedCards: new (Guid, JobCardStatus)[] { (otherId, JobCardStatus.Open) })
            .ShouldBe("Idle");

        // Another card is Work In Progress -> Production wins over On Hold
        JobCard.ResolveWorkstationStatusFromJobCards(
            currentId,
            currentJobCardIsDraft: true,
            currentJobCardStatus: JobCardStatus.OnHold,
            otherDraftNonCompletedCards: new (Guid, JobCardStatus)[] { (otherId, JobCardStatus.WorkInProgress) })
            .ShouldBe("Production");

        // Current card submitted/completed and no other active cards -> Off
        JobCard.ResolveWorkstationStatusFromJobCards(
            currentId,
            currentJobCardIsDraft: false,
            currentJobCardStatus: JobCardStatus.Completed,
            otherDraftNonCompletedCards: Array.Empty<(Guid, JobCardStatus)>())
            .ShouldBe("Off");
    }

    #endregion

    #region PR #61488 — Reverse-Charge VAT Audit Report Input & Output Buckets

    [Fact]
    public void TaxesAndTotals_AggregateReverseChargeVatAuditRows_SeparatesAddAndDeductBuckets_PR61488()
    {
        var item1 = Guid.NewGuid();
        var result = TaxesAndTotalsService.AggregateReverseChargeVatAuditRows(
            new (Guid ItemRowId, decimal TaxRate, bool IsDeduct, decimal TaxAmount, decimal TaxableAmount, decimal ItemBaseNetAmount, bool IsZeroRated)[]
            {
                // Reverse-charge purchase invoice: +15% input VAT and -15% output VAT on same item
                (item1, 15m, false, 150m, 1000m, 1000m, false),
                (item1, 15m, true, -150m, -1000m, 1000m, false),
            });

        result.Count.ShouldBe(2);
        result[(15m, false)].ShouldBe((1000m, 150m, 1150m));
        result[(15m, true)].ShouldBe((1000m, -150m, 850m));
    }

    #endregion

    #region PR #60641 — Reject Template Items in Production Plans

    [Fact]
    public void WorkOrder_ValidateProductionPlanItemsNotTemplates_RejectsTemplateItem_PR60641()
    {
        Should.NotThrow(() => WorkOrderManager.ValidateProductionPlanItemsNotTemplates(
            new (int, string, bool)[] { (1, "ITEM-VAR-RED", false) }));

        var ex = Should.Throw<BusinessException>(() => WorkOrderManager.ValidateProductionPlanItemsNotTemplates(
            new (int, string, bool)[] { (2, "ITEM-TEMPLATE", true) }));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Row #2: Item Template ITEM-TEMPLATE cannot be planned.");
    }

    #endregion

    #region PR #61296 — Skip Source Additional Discount on Empty Mapped Slice

    [Fact]
    public void TaxesAndTotals_ResolveMappedSliceAdditionalDiscount_ResetsWhenNoNewRowsAdded_PR61296()
    {
        var skipped = TaxesAndTotalsService.ResolveMappedSliceAdditionalDiscount(
            currentItemCount: 2, existingItemCount: 2, sourceAdditionalDiscountPercentage: 10m, sourceDiscountAmount: 50m);
        skipped.ShouldBe((false, 0m, 0m));

        var applied = TaxesAndTotalsService.ResolveMappedSliceAdditionalDiscount(
            currentItemCount: 3, existingItemCount: 2, sourceAdditionalDiscountPercentage: 10m, sourceDiscountAmount: 50m);
        applied.ShouldBe((true, 10m, 50m));
    }

    #endregion

    #region PR #61314 — Item Price Stock Report Currency

    [Fact]
    public void PricingRule_ResolveItemPriceStockDisplayCurrency_UsesItemPriceCurrency_PR61314()
    {
        PricingRuleApplicationService.ResolveItemPriceStockDisplayCurrency("EUR", "MYR").ShouldBe("EUR");
        PricingRuleApplicationService.ResolveItemPriceStockDisplayCurrency(null, "MYR").ShouldBe("MYR");
    }

    #endregion

    #region PR #61481 — Depreciation Entry Permissions

    [Fact]
    public void AssetLifecycle_ValidateDepreciationEntryPermissions_RequiresScheduleAssetAndJeAccess_PR61481()
    {
        Should.NotThrow(() => AssetLifecycleManager.ValidateDepreciationEntryPermissions(true, true, true));
        Should.Throw<BusinessException>(() => AssetLifecycleManager.ValidateDepreciationEntryPermissions(false, true, true));
        Should.Throw<BusinessException>(() => AssetLifecycleManager.ValidateDepreciationEntryPermissions(true, false, true));
        Should.Throw<BusinessException>(() => AssetLifecycleManager.ValidateDepreciationEntryPermissions(true, true, false));
    }

    #endregion

    #region PR #61619 — Dated Supply Coverage Per Demand Part in MRP

    [Fact]
    public void WorkOrder_CoverDatedMrpDemandParts_CoversLaterDemandWhenSupplyArrivesBetweenDates_PR61619()
    {
        var day1 = new DateTime(2026, 10, 10);
        var day5 = new DateTime(2026, 10, 15);
        var supplyDay3 = new DateTime(2026, 10, 13);

        // Supply on Oct 13 cannot cover Oct 10 demand, but DOES cover Oct 15 demand!
        var (covered, remaining) = WorkOrderManager.CoverDatedMrpDemandParts(
            new (DateTime DemandDate, decimal Qty)[]
            {
                (day1, 5m),
                (day5, 10m),
            },
            supplyDate: supplyDay3,
            availableSupplyQty: 7m);

        covered.ShouldBe(7m);
        remaining.Count.ShouldBe(2);
        remaining[0].ShouldBe((day1, 5m));
        remaining[1].ShouldBe((day5, 3m));
    }

    #endregion
}
