using System;
using System.Collections.Generic;
using MyERP.Accounting.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Inventory.Entities;
using MyERP.Purchasing.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch149ParityTests
{
    [Fact]
    public void BankTransaction_ForeignCurrencyBankJournal_ValidatesAndBalances_PR71199_PR71099()
    {
        var accId = Guid.NewGuid();
        var postingDate = new DateTime(2026, 12, 1);

        // Missing second account throws (#71199)
        Should.Throw<BusinessException>(() =>
            BankTransaction.ResolveForeignCurrencyBankJournalAmounts(
                null, "USD", "MYR", 100m, 0m, 4.5m, false, postingDate))
            .Data["detail"]!.ToString()!.ShouldContain("Please select an Account");

        // Missing exchange rate with live rates disabled throws actionable message (#71199)
        Should.Throw<BusinessException>(() =>
            BankTransaction.ResolveForeignCurrencyBankJournalAmounts(
                accId, "USD", "MYR", 100m, 0m, null, true, postingDate))
            .Data["detail"]!.ToString()!.ShouldContain("Currency Exchange Settings");

        // Foreign currency rounds account-currency amount and derives balancing effective exchange rate (#71099)
        var (effectiveRate, credit, debit) = BankTransaction.ResolveForeignCurrencyBankJournalAmounts(
            accId, "USD", "MYR", 100m, 0m, 4.3333m, false, postingDate, precision: 2);

        credit.ShouldBe(23.08m);
        debit.ShouldBe(0m);
        Math.Round(credit * effectiveRate, 2).ShouldBe(100m);

        // Same currency passes through at rate 1
        var (sameRate, sameCredit, sameDebit) = BankTransaction.ResolveForeignCurrencyBankJournalAmounts(
            accId, "MYR", "MYR", 0m, 250m, null, true, postingDate);
        sameRate.ShouldBe(1m);
        sameCredit.ShouldBe(0m);
        sameDebit.ShouldBe(250m);
    }

    [Fact]
    public void StockValuation_SellingIncomingRate_RecalculatesOnSubmit_PR71155()
    {
        // Draft Delivery Note saved with incoming_rate=10, then submitted (non-standalone, FIFO) -> MUST recalculate
        StockValuationService.ShouldRecalculateSellingIncomingRate(
            currentIncomingRate: 10m,
            isNew: false,
            isSubmitted: true,
            isStandaloneReturn: false,
            isInternalTransfer: false,
            isMovingAverage: false,
            isReturn: false).ShouldBeTrue();

        // Standalone credit note with user-entered rate on submit -> keeps rate
        StockValuationService.ShouldRecalculateSellingIncomingRate(
            currentIncomingRate: 10m,
            isNew: false,
            isSubmitted: true,
            isStandaloneReturn: true,
            isInternalTransfer: false,
            isMovingAverage: false,
            isReturn: true).ShouldBeFalse();

        // Saved draft (not new, not submitted, FIFO, non-zero rate) -> keeps rate
        StockValuationService.ShouldRecalculateSellingIncomingRate(
            currentIncomingRate: 10m,
            isNew: false,
            isSubmitted: false,
            isStandaloneReturn: false,
            isInternalTransfer: false,
            isMovingAverage: false,
            isReturn: false).ShouldBeFalse();
    }

    [Fact]
    public void StockReservation_PartlyDeliveredSalesOrderAndSplitBundle_PR71071()
    {
        StockReservationEntry.IsSourceRowLimitedFromVoucherType("Stock Entry").ShouldBeTrue();
        StockReservationEntry.IsSourceRowLimitedFromVoucherType("Production Plan").ShouldBeTrue();
        StockReservationEntry.IsSourceRowLimitedFromVoucherType("Sales Order").ShouldBeFalse();

        // SO row: 24 stock_qty (2 boxes * 12), 1 box delivered (12 stock_qty), 4 already reserved -> 8 pending
        var pending = StockReservationEntry.ComputeSalesOrderRowPendingQty(
            stockQty: 24m,
            deliveredQty: 1m,
            conversionFactor: 12m,
            otherReservedQty: 4m);
        pending.ShouldBe(8m);

        // Source-row limited (Stock Entry of 10 FG) for partly delivered SO (12 delivered, 8 pending):
        // must NOT subtract 12 from 10 (which would yield -2), instead caps at min(available=10, voucher=10, pending=8) = 8
        var allowed = StockReservationEntry.ComputeAllowedReservationQty(
            availableQty: 10m,
            voucherQty: 10m,
            voucherDeliveredQty: 12m,
            totalReservedQty: 0m,
            isSalesOrder: true,
            fromVoucherType: "Stock Entry",
            salesOrderRowPendingQty: pending);
        allowed.ShouldBe(8m);

        // Bundle split across two SREs (4 and 5) from two entries (qty 6 and qty 4)
        var e1 = Guid.NewGuid();
        var e2 = Guid.NewGuid();
        var b1 = Guid.NewGuid();
        var b2 = Guid.NewGuid();
        var allocations = StockReservationEntry.AllocateBundleEntriesAcrossReservations(
            new[] { (e1, (string?)null, (Guid?)b1, 6m), (e2, (string?)null, (Guid?)b2, 4m) },
            new[] { 4m, 5m });

        allocations.Count.ShouldBe(2);
        allocations[0].ShouldBe(new[] { (e1, (string?)null, (Guid?)b1, 4m) });
        allocations[1].ShouldBe(new[]
        {
            (e1, (string?)null, (Guid?)b1, 2m),
            (e2, (string?)null, (Guid?)b2, 3m),
        });
    }

    [Theory]
    [InlineData(true, "Ordered", 100, 50, true)]
    [InlineData(true, "Partially Received", 50, 100, true)]
    [InlineData(true, "Received", 100, 100, false)]
    [InlineData(true, "Stopped", 50, 50, false)]
    [InlineData(false, "Draft", 0, 0, false)]
    public void MaterialRequest_CanStopSubmitted_ChecksPerReceivedOrPerOrdered_PR71129(
        bool isSubmitted,
        string status,
        decimal perReceived,
        decimal perOrdered,
        bool expected)
    {
        MaterialRequest.CanStopSubmittedMaterialRequest(isSubmitted, status, perReceived, perOrdered)
            .ShouldBe(expected);
    }
}
