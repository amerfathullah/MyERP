using System;
using System.Collections.Generic;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

/// <summary>
/// Parity tests for Batch 290 upstream ERPNext fixes:
/// - PR #72504 (repost_item_valuation.py / stock_ledger_entry.py): name Accounts/Stock freeze settings and override roles in repost errors
/// - PR #72552 (serial_and_batch_bundle/services/returns.py): aggregate all bundle entries of a batch when limiting sales return qty
/// - PR #72574 (serial_and_batch_bundle/services/returns.py): compute qty-weighted average delivery rate for a batch split across bundle entries
/// - PR #72399 (serial_batch_bundle/availability/batches.py): check batch expiry against posting date &amp; cap outward auto-pick by future balance
/// - PR #71517 (serial_batch_bundle/availability/serial_nos.py): do not ignore POS-held serials during inward stock-level duplicate checks
/// - PR #72387 (stock_reconciliation.py): require bundle for zero-qty batch reconciliation row when warehouse stock exists
/// - PR #72447 (stock_reservation_entry.py): round reservation bundle entries by running-total steps, drop zero rows, and match rounding-unit shortfalls
/// </summary>
public class UpstreamBatch290ParityTests
{
    #region PR #72504 — Freeze Setting Names in Repost Item Valuation & Stock Errors

    [Fact]
    public void StockRepostGuard_ValidateAccountsAndStockFreeze_NamesSettingsAndRoles_PR72504()
    {
        var frozenTill = new DateTime(2026, 6, 30);

        // Posting on or before AccountsFrozenTillDate throws with company setting & role names
        var exAcct = Should.Throw<BusinessException>(() =>
            StockRepostGuardService.ValidateAccountsFreezeForRepost(
                new DateTime(2026, 6, 30), frozenTill, "Acme Sdn Bhd"));
        exAcct.Code.ShouldBe(MyERPDomainErrorCodes.AccountingPeriodClosed);
        (exAcct.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Accounts Frozen Till Date");
        (exAcct.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Acme Sdn Bhd");
        (exAcct.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Roles Allowed to Set and Edit Frozen Account Entries");

        // Authorized role or later date passes
        Should.NotThrow(() => StockRepostGuardService.ValidateAccountsFreezeForRepost(
            new DateTime(2026, 6, 30), frozenTill, "Acme Sdn Bhd", userHasFrozenAccountEditRole: true));
        Should.NotThrow(() => StockRepostGuardService.ValidateAccountsFreezeForRepost(
            new DateTime(2026, 7, 1), frozenTill, "Acme Sdn Bhd"));

        // StockFrozenUpto names Stock Settings field & override role
        var exUpto = Should.Throw<BusinessException>(() =>
            StockRepostGuardService.ValidateStockFreezeForRepost(
                new DateTime(2026, 5, 10), stockFrozenUpto: new DateTime(2026, 5, 10)));
        (exUpto.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Stock Frozen Upto");
        (exUpto.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Stock Settings");
        (exUpto.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Role Allowed to Edit Frozen Stock");

        // StockFrozenUptoDays names days field & override role
        var exDays = Should.Throw<BusinessException>(() =>
            StockRepostGuardService.ValidateStockFreezeForRepost(
                new DateTime(2026, 5, 1), stockFrozenUpto: null, stockFrozenUptoDays: 10, today: new DateTime(2026, 5, 11)));
        (exDays.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Freeze Stocks Older Than [Days]");
        (exDays.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("Stock Settings");

        Should.NotThrow(() => StockRepostGuardService.ValidateStockFreezeForRepost(
            new DateTime(2026, 5, 1), stockFrozenUpto: null, stockFrozenUptoDays: 10, today: new DateTime(2026, 5, 11), userHasStockAuthRole: true));
    }

    #endregion

    #region PR #72552 & PR #72574 — Multi-Entry Batch Return Qty Limit & Weighted Average Rate

    [Fact]
    public void SerialBatch_MultiEntryBatchReturn_AggregatesQtyAndComputesWeightedRate_PR72552_PR72574()
    {
        // Same batch B1 delivered in two entries of the same bundle: qty -3 @ 100 and qty -2 @ 150
        var deliveredQtys = SerialBatchBundleValidationService.AggregateDeliveredBatchQuantitiesFromBundleEntries(
            new (string, decimal)[] { ("B1", -3m), ("B1", -2m), ("B2", -4m) });

        deliveredQtys["B1"].ShouldBe(5m);
        deliveredQtys["B2"].ShouldBe(4m);

        // Weighted average delivery rate for B1 in SBB-1 = (3*100 + 2*150) / 5 = 120 (NOT last row's 150)
        var rates = SerialBatchBundleValidationService.CalculateWeightedBatchReturnRates(
            new (string, string, decimal, decimal)[]
            {
                ("SBB-1", "B1", -3m, 100m),
                ("SBB-1", "B1", -2m, 150m),
                ("SBB-2", "B2", -4m, 80m),
            });

        rates["B1"].ShouldBe(120m);
        rates["B2"].ShouldBe(80m);
    }

    #endregion

    #region PR #72399 — Batch Expiry on Posting Date & Future-Balance Cap

    [Fact]
    public void SerialBatch_PostingDateExpiryAndFutureCap_RespectsHistoricalLevelsAndBackdatedAutoPick_PR72399()
    {
        // Batch expired on 2026-06-15 is valid for backdated 2026-06-10 delivery, invalid for 2026-06-16
        SerialBatchBundleValidationService.IsBatchValidOnPostingDate(new DateTime(2026, 6, 15), new DateTime(2026, 6, 10)).ShouldBeTrue();
        SerialBatchBundleValidationService.IsBatchValidOnPostingDate(new DateTime(2026, 6, 15), new DateTime(2026, 6, 15)).ShouldBeTrue();
        SerialBatchBundleValidationService.IsBatchValidOnPostingDate(new DateTime(2026, 6, 15), new DateTime(2026, 6, 16)).ShouldBeFalse();

        // Outward auto-pick caps posting-date qty (10) by remaining future balance (4)
        SerialBatchBundleValidationService.CapAvailableBatchQtyByFutureBalance(10m, futureNetQty: 4m, forStockLevels: false).ShouldBe(4m);
        SerialBatchBundleValidationService.CapAvailableBatchQtyByFutureBalance(10m, futureNetQty: -2m, forStockLevels: false).ShouldBe(0m);

        // Stock level view (forStockLevels = true) reads exact ledger as of posting date without capping
        SerialBatchBundleValidationService.CapAvailableBatchQtyByFutureBalance(10m, futureNetQty: 4m, forStockLevels: true).ShouldBe(10m);
    }

    #endregion

    #region PR #71517 — Refuse Receiving Serial No Held by Open POS Invoice

    [Fact]
    public void SerialBatch_ShouldExcludePosReservedSerialNos_FalseForStockLevelInwardDuplicateChecks_PR71517()
    {
        SerialBatchBundleValidationService.ShouldExcludePosReservedSerialNos(forStockLevels: true).ShouldBeFalse();
        SerialBatchBundleValidationService.ShouldExcludePosReservedSerialNos(forStockLevels: false).ShouldBeTrue();
    }

    #endregion

    #region PR #72387 — Require Bundle for Zero-Qty Batch Reconciliation Row When Stock Exists

    [Fact]
    public void SerialBatch_RequiresBundleForZeroQtyBatchReconciliationRow_WhenWarehouseHasStock_PR72387()
    {
        // Zero-qty batch row without bundle when warehouse holds stock -> MUST require bundle
        SerialBatchBundleValidationService.RequiresSerialBatchBundleForReconciliationRow(
            hasBatchNo: true, hasSerialNo: false, hasBundleOrSerialBatchFields: false,
            rowQty: 0m, hasWarehouse: true, currentWarehouseQty: 15m).ShouldBeTrue();

        // Zero-qty batch row when warehouse is empty -> does not require bundle
        SerialBatchBundleValidationService.RequiresSerialBatchBundleForReconciliationRow(
            hasBatchNo: true, hasSerialNo: false, hasBundleOrSerialBatchFields: false,
            rowQty: 0m, hasWarehouse: true, currentWarehouseQty: 0m).ShouldBeFalse();

        // Serial-only zero-qty row -> does not trigger batch-only zero-qty check
        SerialBatchBundleValidationService.RequiresSerialBatchBundleForReconciliationRow(
            hasBatchNo: false, hasSerialNo: true, hasBundleOrSerialBatchFields: false,
            rowQty: 0m, hasWarehouse: true, currentWarehouseQty: 5m).ShouldBeFalse();
    }

    #endregion

    #region PR #72447 — Reservation Bundle Step Rounding & Precision Unit Boundary

    [Fact]
    public void SerialBatch_RoundReservationBundleEntries_PreservesTotalDropsZerosAndMatchesUnitBoundary_PR72447()
    {
        // Three 1/3 entries at precision 3: 0.333 + 0.334 + 0.333 = 1.000; tiny 0.0001 entry drops out
        var rounded = SerialBatchBundleValidationService.RoundReservationBundleEntriesToLedgerQty(
            new (string, decimal)[]
            {
                ("B1", 0.3334m),
                ("B2", 0.3334m),
                ("B3", 0.3332m),
                ("B4", 0.0001m),
            },
            precision: 3);

        rounded.Count.ShouldBe(3);
        rounded[0].ShouldBe(("B1", 0.333m));
        rounded[1].ShouldBe(("B2", 0.334m));
        rounded[2].ShouldBe(("B3", 0.333m));

        // Shortfall strictly less than 10^-3 (0.001) closes reservation in full
        SerialBatchBundleValidationService.GetQtyUpToRounding(0.9994m, 1.000m, precision: 3).ShouldBe(1.000m);
        // Shortfall of exactly 1 precision unit (0.001) keeps reservation open (returns qty)
        SerialBatchBundleValidationService.GetQtyUpToRounding(0.999m, 1.000m, precision: 3).ShouldBe(0.999m);
    }

    #endregion
}
