using System;
using System.Collections.Generic;
using MyERP.Accounting.DomainServices;
using MyERP.Inventory.DomainServices;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream ERPNext parity tests (Batch 315):
/// - PR #62346 (236edaa07e): CurrencyExchange side-specific buying/selling priority and opposite-side inverse rate fallback
/// - PR #63540 (a35cabc2cd): Keep credit limit enforced under Sales Order bypass and count delivered-unbilled SO exposure
/// - PR #62583 (871557dd68): Limit Job Card input (CompletedQty + ProcessLossQty) to previous operation completed qty
/// - PR #62647 (7c7dcea304): Round up Production Plan quantities before process loss for whole-number UOMs
/// - PR #63542 (2b7eefc606): Cap bundle entries to reserved qty, close source SRE on handoff, and preserve target voucher_qty
/// </summary>
public class UpstreamBatch315ParityTests
{
    [Fact]
    public void CurrencyExchangeService_ResolveStoredExchangeRate_PrefersSideSpecificAndOppositeInverse()
    {
        var day = new DateTime(2026, 12, 10);
        var entries = new[]
        {
            // Both-sides record vs buying-only record on the same date -> buying-only wins for for_buying
            new StoredCurrencyExchangeEntry("CE-002", "USD", "MYR", day, 4.40m, ForBuying: true, ForSelling: true),
            new StoredCurrencyExchangeEntry("CE-001", "USD", "MYR", day, 4.35m, ForBuying: true, ForSelling: false),
            // Reverse pair MYR -> EUR only marked for_buying=true -> used inverted when requesting EUR -> MYR for_selling
            new StoredCurrencyExchangeEntry("CE-003", "MYR", "EUR", day, 0.20m, ForBuying: true, ForSelling: false),
        };

        // Side-specific buying-only (4.35) beats both-sides (4.40) on same date even with lower name
        CurrencyExchangeService.ResolveStoredExchangeRate(entries, "USD", "MYR", day, "for_buying")
            .ShouldBe(4.35m);

        // Selling query ignores buying-only and picks both-sides (4.40)
        CurrencyExchangeService.ResolveStoredExchangeRate(entries, "USD", "MYR", day, "for_selling")
            .ShouldBe(4.40m);

        // Opposite-side inverse: EUR -> MYR for_selling inverts MYR -> EUR for_buying (1 / 0.20 = 5.0)
        CurrencyExchangeService.ResolveStoredExchangeRate(entries, "EUR", "MYR", day, "for_selling")
            .ShouldBe(5m);

        // EUR -> MYR for_buying looks for MYR -> EUR for_selling -> none exists
        CurrencyExchangeService.ResolveStoredExchangeRate(entries, "EUR", "MYR", day, "for_buying")
            .ShouldBeNull();
    }

    [Fact]
    public void CreditLimitService_EnforcesCreditLimitUnderSalesOrderBypass()
    {
        // Customer has bypass=true AND limit=5000 -> limit stays 5000 (not wiped to 0!)
        var (limit, bypass) = CreditLimitService.ResolveCreditLimitSettingsWithBypass(
            customerCreditLimit: 5000m,
            customerBypassAtSalesOrder: true,
            groupCreditLimit: 0m,
            groupBypassAtSalesOrder: false,
            companyCreditLimit: 10000m);
        limit.ShouldBe(5000m);
        bypass.ShouldBeTrue();

        // Customer has no limit (0), group has limit 8000 and bypass=true -> inherits both
        var (groupLimit, groupBypass) = CreditLimitService.ResolveCreditLimitSettingsWithBypass(
            customerCreditLimit: 0m,
            customerBypassAtSalesOrder: false,
            groupCreditLimit: 8000m,
            groupBypassAtSalesOrder: true,
            companyCreditLimit: 10000m);
        groupLimit.ShouldBe(8000m);
        groupBypass.ShouldBeTrue();

        // Delivered-but-unbilled SO exposure under SO bypass:
        // Item 1: qty 10, delivered 6 (60%), amount 1000, billed 200 (20%) -> unbilled delivered share 40%
        // Item 2: qty 5, delivered 2 (40%), amount 500, billed 300 (60%) -> ahead of delivery, clamped to 0%
        // SO baseNetTotal = 1500, baseGrandTotal = 1650 (10% tax) -> 0.4 * 1000 / 1500 * 1650 = 440
        var exposure = CreditLimitService.CalculateSalesOrderDeliveredUnbilledOutstanding(
            baseGrandTotal: 1650m,
            baseNetTotal: 1500m,
            new[]
            {
                (Qty: 10m, DeliveredQty: 6m, Amount: 1000m, BilledAmt: 200m, BaseNetAmount: 1000m),
                (Qty: 5m, DeliveredQty: 2m, Amount: 500m, BilledAmt: 300m, BaseNetAmount: 500m),
            });
        exposure.ShouldBe(440m);
    }

    [Fact]
    public void JobCard_ValidateInputFromPreviousOperations_IncludesProcessLoss()
    {
        var previousOps = new[] { ("Cut", 8m) };

        // Prior submitted (completed 3 + loss 1) + current (completed 3 + loss 1) = 8 <= 8 -> passes
        Should.NotThrow(() => JobCard.ValidateInputFromPreviousOperations(
            "JC-002", "Weld", forQuantity: 5m,
            currentCardCompletedQty: 3m, currentCardProcessLossQty: 1m,
            priorSubmittedCompletedQty: 3m, priorSubmittedProcessLossQty: 1m,
            previousOperations: previousOps));

        // Available qty deducts prior completed + prior process loss + current completed: 8 - (3 + 1 + 3) = 1
        JobCard.CalculateAvailableQtyFromPreviousOperations(8m, 3m, 1m, 3m, trackSemiFinishedGoods: false)
            .ShouldBe(1m);

        // Current (completed 4 + loss 1) + prior (3 + 1) = 9 > 8 -> throws with suggested ForQuantity = 4
        var ex = Should.Throw<BusinessException>(() => JobCard.ValidateInputFromPreviousOperations(
            "JC-002", "Weld", forQuantity: 5m,
            currentCardCompletedQty: 4m, currentCardProcessLossQty: 1m,
            priorSubmittedCompletedQty: 3m, priorSubmittedProcessLossQty: 1m,
            previousOperations: previousOps));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["suggestedForQuantity"].ShouldBe(4m);
        ex.Data["detail"]!.ToString()!.ShouldContain("Reduce For Quantity to 4");
    }

    [Fact]
    public void WorkOrderManager_CalculateQtyBeforeProcessLoss_RoundsUpWholeNumberUom()
    {
        // Need 10 good units with 10% process loss -> 10 / 0.9 = 11.1111... -> whole-number UOM rounds up to 12
        WorkOrderManager.CalculateQtyBeforeProcessLoss(10m, 10m, uomMustBeWholeNumber: true)
            .ShouldBe(12m);

        // Non-whole-number UOM (e.g., Kg) keeps exact fractional quantity
        Math.Round(WorkOrderManager.CalculateQtyBeforeProcessLoss(10m, 20m, uomMustBeWholeNumber: false), 4)
            .ShouldBe(12.5m);

        // 100% or 0% loss returns qty unchanged (no divide-by-zero)
        WorkOrderManager.CalculateQtyBeforeProcessLoss(10m, 100m, uomMustBeWholeNumber: true).ShouldBe(10m);
        WorkOrderManager.CalculateQtyBeforeProcessLoss(10m, 0m, uomMustBeWholeNumber: true).ShouldBe(10m);
    }

    [Fact]
    public void StockReservationManager_HandoffCappingStatusAndVoucherQty_FollowPR63542()
    {
        // Bundle has batches [6, 5, 4] = 15, SRE only reserves 8 -> takes [6, 2] and stops
        var capped = StockReservationManager.CapBundleEntriesToReservedQty(
            reservedQty: 8m,
            new (string?, string?, decimal)[]
            {
                (null, "B-1", 6m),
                (null, "B-2", 5m),
                (null, "B-3", 4m),
            });

        capped.Count.ShouldBe(2);
        capped[0].ShouldBe((null, "B-1", 6m));
        capped[1].ShouldBe((null, "B-2", 2m));

        // Partial handoff keeps Reserved; full handoff closes source SRE
        StockReservationManager.ComputeHandoffDeliveredQtyAndStatus(2m, 3m, 8m).ShouldBe((5m, "Reserved"));
        StockReservationManager.ComputeHandoffDeliveredQtyAndStatus(5m, 3m, 8m).ShouldBe((8m, "Closed"));

        // Target voucher_qty preserves target row required_qty (10) rather than shrinking to handoff qty (4)
        StockReservationManager.ResolveHandoffVoucherQty(targetRowRequiredQty: 10m, qtyToReserve: 4m).ShouldBe(10m);
        StockReservationManager.ResolveHandoffVoucherQty(targetRowRequiredQty: null, qtyToReserve: 4m).ShouldBe(4m);
    }
}
