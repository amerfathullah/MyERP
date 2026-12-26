using System;
using System.Collections.Generic;
using MyERP.Accounting;
using MyERP.Accounting.Entities;
using MyERP.Assets.Entities;
using MyERP.Inventory.DomainServices;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream Batch 326 parity tests covering ERPNext PRs:
/// #62496 (POS Opening Entry negative opening amount, duplicate mode of payment, and cashier profile validation),
/// #63124 (apply Add/Deduct signs to per-item valuation tax amounts on Purchase Receipt/Invoice),
/// #62984 (round Payment Entry unallocated amount to party account currency precision + signed rounding adjustment),
/// #63060 (carry reserved packed item warehouse from Sales Order only on non-returns when reserve_stock is set),
/// #62919 (do not regenerate fully booked Asset Depreciation Schedule),
/// #62925 (reconcile Employee journals by selected account's Receivable/Payable type instead of party_type).
/// </summary>
public class UpstreamBatch326ParityTests
{
    [Fact]
    public void PR62496_PosOpeningEntry_RejectsNegativeAmountsDuplicateModesAndUnauthorizedCashier()
    {
        var opening = new PosOpeningEntry(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var cashId = Guid.NewGuid();
        var cardId = Guid.NewGuid();

        opening.AddOpeningBalance(cashId, "Cash", 100m);
        opening.AddOpeningBalance(cardId, "Card", 0m);

        // Negative opening amount rejected
        var negEx = Should.Throw<BusinessException>(() => opening.AddOpeningBalance(Guid.NewGuid(), "E-Wallet", -5m));
        (negEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("cannot be negative");

        // Duplicate mode by ID rejected
        var dupIdEx = Should.Throw<BusinessException>(() => opening.AddOpeningBalance(cashId, "Cash Duplicate", 50m));
        (dupIdEx.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("more than once");

        // Duplicate mode by name (case-insensitive) rejected
        Should.Throw<BusinessException>(() => opening.AddOpeningBalance(Guid.NewGuid(), "cash", 50m));

        // Cashier restriction
        var allowedCashier = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        Should.NotThrow(() => PosOpeningEntry.ValidateCashierAssignedToProfile(allowedCashier, new[] { allowedCashier }, "Counter 1"));
        Should.Throw<BusinessException>(() => PosOpeningEntry.ValidateCashierAssignedToProfile(outsider, new[] { allowedCashier }, "Counter 1"));
        // Unrestricted profile (empty user list) allows any cashier
        Should.NotThrow(() => PosOpeningEntry.ValidateCashierAssignedToProfile(outsider, Array.Empty<Guid>(), "Counter 1"));
    }

    [Fact]
    public void PR63124_PurchaseReceipt_AppliesDeductSignToItemValuationTaxes()
    {
        var addTaxAcc = Guid.NewGuid();
        var deductTaxAcc = Guid.NewGuid();
        var naTaxAcc = Guid.NewGuid();

        var itemTaxRates = new Dictionary<Guid, decimal?>
        {
            [addTaxAcc] = 10m,
            [deductTaxAcc] = 5m,
            [naTaxAcc] = null
        };
        var valuationTaxes = new[]
        {
            (addTaxAcc, (string?)"Add"),
            (deductTaxAcc, (string?)"Deduct"),
            (naTaxAcc, (string?)"Deduct")
        };

        // Net = 1000: +10% (+100) - 5% (-50) = +50
        PurchaseReceipt.CalculateItemValuationTaxAmount(1000m, null, 10m, itemTaxRates, valuationTaxes)
            .ShouldBe(50m);
    }

    [Fact]
    public void PR62984_PaymentEntry_RoundsUnallocatedToPartyAccountPrecisionAndTracksSignedRounding()
    {
        // Party account in JPY (precision 0), exchange rate = 0.03 MYR/JPY
        // Base paid = 100 MYR, allocated = 0 -> 100 / 0.03 = 3333.333... JPY -> rounds to 3333 JPY
        // Base equivalent of 3333 JPY = 99.99 MYR -> rounding = 100 - 99.99 = +0.01 (Receive) / -0.01 (Pay)
        var (unallocRecv, roundRecv) = PaymentEntry.CalculateUnallocatedAmountAndAccountCurrencyRounding(
            PaymentType.Receive,
            hasParty: true,
            basePaidAmount: 100m,
            baseReceivedAmount: 100m,
            baseTotalAllocatedAmount: 0m,
            nonFxDeductions: 0m,
            includedTaxes: 0m,
            partyAccountExchangeRate: 0.03m,
            partyAccountCurrencyPrecision: 0,
            differencePrecision: 2);

        unallocRecv.ShouldBe(3333m);
        roundRecv.ShouldBe(0.01m);

        var (unallocPay, roundPay) = PaymentEntry.CalculateUnallocatedAmountAndAccountCurrencyRounding(
            PaymentType.Pay,
            hasParty: true,
            basePaidAmount: 100m,
            baseReceivedAmount: 100m,
            baseTotalAllocatedAmount: 0m,
            nonFxDeductions: 0m,
            includedTaxes: 0m,
            partyAccountExchangeRate: 0.03m,
            partyAccountCurrencyPrecision: 0,
            differencePrecision: 2);

        unallocPay.ShouldBe(3333m);
        roundPay.ShouldBe(-0.01m);
    }

    [Fact]
    public void PR63060_StockReservationManager_CarriesReservedPackedWarehouseOnlyForNonReturns()
    {
        var soDetailId = Guid.NewGuid();
        var reservedWh = Guid.NewGuid();
        var fallbackWh = Guid.NewGuid();

        // Non-return with reserve_stock=true -> carries SO packed warehouse
        StockReservationManager.ResolvePackedItemSourceWarehouse(soDetailId, isReturn: false, reservedWh, soPackedReserveStock: true, fallbackWh)
            .ShouldBe(reservedWh);

        // Return document -> preserves fallback/return warehouse
        StockReservationManager.ResolvePackedItemSourceWarehouse(soDetailId, isReturn: true, reservedWh, soPackedReserveStock: true, fallbackWh)
            .ShouldBe(fallbackWh);

        // reserve_stock=false -> preserves fallback warehouse
        StockReservationManager.ResolvePackedItemSourceWarehouse(soDetailId, isReturn: false, reservedWh, soPackedReserveStock: false, fallbackWh)
            .ShouldBe(fallbackWh);
    }

    [Fact]
    public void PR62919_Asset_DoesNotResetFullyBookedDepreciationScheduleIndexToZero()
    {
        // All 3 rows booked -> first non-depreciated index is 3 (NOT 0!)
        Asset.ResolveFirstNonDepreciatedScheduleRowIndex(new[] { true, true, true }).ShouldBe(3);

        // First gap at index 2 -> returns 2
        Asset.ResolveFirstNonDepreciatedScheduleRowIndex(new[] { true, true, false, true }).ShouldBe(2);

        // Unbooked from start -> returns 0
        Asset.ResolveFirstNonDepreciatedScheduleRowIndex(new[] { false, false }).ShouldBe(0);
    }

    [Fact]
    public void PR62925_PaymentReconciliation_ResolvesDirectionAndFxGainBySelectedAccountType()
    {
        // Employee reconciled against Receivable account (e.g. Employee Advances): positive diff = gain, Debit
        var recvPos = PaymentEntry.ResolveReconciliationPolarityByAccountType(AccountSubType.AccountsReceivable, 15m);
        recvPos.IsReceivableAccount.ShouldBeTrue();
        recvPos.IsExchangeGain.ShouldBeTrue();
        recvPos.GainLossSide.ShouldBe("Debit");

        // Employee reconciled against Payable account (e.g. Payroll Payable): positive diff = loss, Credit
        var payPos = PaymentEntry.ResolveReconciliationPolarityByAccountType(AccountSubType.AccountsPayable, 15m);
        payPos.IsReceivableAccount.ShouldBeFalse();
        payPos.IsExchangeGain.ShouldBeFalse();
        payPos.GainLossSide.ShouldBe("Credit");

        // Payable account with negative diff = gain, Debit
        var payNeg = PaymentEntry.ResolveReconciliationPolarityByAccountType(AccountSubType.AccountsPayable, -15m);
        payNeg.IsExchangeGain.ShouldBeTrue();
        payNeg.GainLossSide.ShouldBe("Debit");
    }
}
