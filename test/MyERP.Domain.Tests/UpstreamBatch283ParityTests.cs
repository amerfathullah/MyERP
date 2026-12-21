using System;
using System.Collections.Generic;
using MyERP.CRM.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.DomainServices;
using MyERP.Purchasing.DomainServices;
using MyERP.Sales.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 283 upstream ERPNext fixes:
/// - PR #61489 (crm/doctype/utils.py): normalize Call Log phone numbers to trailing 10 digits (min 7) for matching across prefixes
/// - PR #61639 (stock_reservation_entry.py): pool Sales Order row reservation limits across warehouses and scope source-row limits to Stock Entry/Production Plan
/// - PR #61583 (subcontracting_controller.py): reserve subcontracted Job Card raw materials from their Job Card source warehouse
/// - PR #61577 (subcontracting_controller.py): validate consumed batches inside Serial and Batch Bundles against transferred batches
/// - PR #61580 (work_order.py): match repeated Work Order operations to distinct source BOM rows when creating a BOM
/// - PR #61568 (order_billing_provision): compute posted-to-replayed provision factors for provisional reversals
/// - PR #61524 (territory_wise_sales.py): show selected company's currency on Territory-wise Sales report
/// </summary>
public class UpstreamBatch283ParityTests
{
    #region PR #61489 — Normalized Phone Number Digit Matching

    [Fact]
    public void LeadManager_NormalizesAndMatchesPhoneNumbersAcrossPrefixes_PR61489()
    {
        LeadManager.StripPhoneNumberDigits("+91 78883-83332").ShouldBe("917888383332");
        LeadManager.StripPhoneNumberDigits("07888383332").ShouldBe("7888383332");

        LeadManager.GetNormalizedPhoneNumberKey("+91 78883-83332").ShouldBe("7888383332");
        LeadManager.GetNormalizedPhoneNumberKey("07888383332").ShouldBe("7888383332");
        LeadManager.GetNormalizedPhoneNumberKey("12345").ShouldBeNull(); // < 7 digits

        var leadA = Guid.NewGuid();
        var leadB = Guid.NewGuid();
        var matched = LeadManager.MatchRecordsByPhoneNumber(
            "+60 12-345 6789",
            new (Guid RecordId, string? Phone)[]
            {
                (leadA, "0123456789"),
                (leadA, "+60123456789"), // duplicate -> deduplicated
                (leadB, "0199999999"),
            });

        matched.ShouldBe(new[] { leadA });
    }

    #endregion

    #region PR #61639 — Cross-Warehouse SO Reservation Limit & Source-Row Limit Scope

    [Fact]
    public void StockReservation_PoolsSalesOrderRowLimitsAcrossWarehousesAndScopesSourceLimits_PR61639()
    {
        var wh = Guid.NewGuid();
        StockReservationManager.ResolveReservationLimitWarehouse("Sales Order", wh).ShouldBeNull();
        StockReservationManager.ResolveReservationLimitWarehouse("Work Order", wh).ShouldBe(wh);

        StockReservationManager.ShouldUseSourceRowReservationLimit("Stock Entry").ShouldBeTrue();
        StockReservationManager.ShouldUseSourceRowReservationLimit("Production Plan").ShouldBeTrue();
        StockReservationManager.ShouldUseSourceRowReservationLimit("Pick List").ShouldBeFalse();
    }

    #endregion

    #region PRs #61583 & #61577 — Subcontracting Job Card Reserve Warehouse & Bundle Batch Validation

    [Fact]
    public void Subcontracting_ResolvesJobCardReserveWarehouseAndValidatesBundleBatches_PR61583_PR61577()
    {
        var headerWh = Guid.NewGuid();
        var jcWh = Guid.NewGuid();
        var itemWh = Guid.NewGuid();
        var jcId = Guid.NewGuid();
        var rmItemId = Guid.NewGuid();
        var jcMap = new Dictionary<(Guid, Guid), Guid?> { [(jcId, rmItemId)] = jcWh };

        // Header reserve warehouse takes top priority
        SubcontractingManager.ResolveSubcontractOrderReserveWarehouse(headerWh, jcId, rmItemId, jcMap, itemWh)
            .ShouldBe(headerWh);
        // Without header reserve warehouse, Job Card source warehouse beats item warehouse
        SubcontractingManager.ResolveSubcontractOrderReserveWarehouse(null, jcId, rmItemId, jcMap, itemWh)
            .ShouldBe(jcWh);
        // Without Job Card match, falls back to item warehouse
        SubcontractingManager.ResolveSubcontractOrderReserveWarehouse(null, null, rmItemId, jcMap, itemWh)
            .ShouldBe(itemWh);

        // PR #61577: bundle batch not in transferred batches throws
        var transferred = new HashSet<string> { "BATCH-OK" };
        Should.NotThrow(() => SubcontractingManager.ValidateSubcontractConsumedBatches(
            "Subcontracting Order", "SCO-001", null, new[] { "BATCH-OK" }, transferred));

        var ex = Should.Throw<BusinessException>(() => SubcontractingManager.ValidateSubcontractConsumedBatches(
            "Subcontracting Order", "SCO-001", null, new[] { "BATCH-OK", "BATCH-BAD" }, transferred));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("BATCH-BAD");
    }

    #endregion

    #region PR #61580 — Match Repeated Operations to Distinct Source BOM Rows

    [Fact]
    public void WorkOrder_MatchWorkOrderOperationToSourceBomRow_MatchesEachRepeatedOccurrence_PR61580()
    {
        var bomId = Guid.NewGuid();
        var opId = Guid.NewGuid();
        var bomOpRow1 = Guid.NewGuid();
        var bomOpRow2 = Guid.NewGuid();

        var available = new HashSet<Guid> { bomOpRow1, bomOpRow2 };
        var byBomOp = new Dictionary<(Guid, Guid), IReadOnlyList<Guid>>
        {
            [(bomId, opId)] = new[] { bomOpRow1, bomOpRow2 },
        };
        var counters = new Dictionary<(Guid, Guid), int>();

        // Explicit BomOperationId wins directly
        WorkOrderManager.MatchWorkOrderOperationToSourceBomRow(bomOpRow2, bomId, opId, available, byBomOp, counters)
            .ShouldBe(bomOpRow2);

        // Without explicit ID, sequential calls advance through repeated occurrences
        WorkOrderManager.MatchWorkOrderOperationToSourceBomRow(null, bomId, opId, available, byBomOp, counters)
            .ShouldBe(bomOpRow1);
        WorkOrderManager.MatchWorkOrderOperationToSourceBomRow(null, bomId, opId, available, byBomOp, counters)
            .ShouldBe(bomOpRow2);
    }

    #endregion

    #region PR #61568 — Posted-to-Replayed Provision Reversal Factors

    [Fact]
    public void PurchaseReceipt_CalculatePostedToReplayedProvisionFactors_ScalesToPostedBalances_PR61568()
    {
        var (openFactor, reversedFactor) = PurchaseReceiptManager.CalculatePostedToReplayedProvisionFactors(
            postedBookedAmount: 1000m,
            postedReversedAmount: 200m,
            replayedOpenAmount: 1000m,
            replayedReversedAmount: 400m);

        openFactor.ShouldBe(0.8m);
        reversedFactor.ShouldBe(0.5m);
    }

    #endregion

    #region PR #61524 — Territory-Wise Sales Report Currency

    [Fact]
    public void SalesOrder_ResolveTerritorySalesReportCurrency_PrefersSelectedCompanyCurrency_PR61524()
    {
        SalesOrderManager.ResolveTerritorySalesReportCurrency("USD", "MYR").ShouldBe("USD");
        SalesOrderManager.ResolveTerritorySalesReportCurrency(null, "MYR").ShouldBe("MYR");
    }

    #endregion
}
