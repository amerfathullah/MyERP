using System;
using System.Collections.Generic;
using MyERP.Inventory.DomainServices;
using MyERP.Sales;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch121ParityTests
{
    [Fact]
    public void BatchValuation_EmptyBatchFallsBackToLatestLedgerRateExcludingPickList_PR70408()
    {
        var currentPosting = new DateTime(2026, 12, 5, 12, 0, 0);
        var currentCreation = new DateTime(2026, 12, 5, 12, 0, 5);
        var currentVoucherId = Guid.NewGuid();

        var history = new[]
        {
            // Earlier receipt at 10.00
            new BatchValuationLedgerRow(
                BatchNo: "BATCH-EMPTY",
                Qty: 10m,
                StockValueDifference: 100m,
                PostingDateTime: new DateTime(2026, 12, 1, 9, 0, 0),
                EntryCreationTime: new DateTime(2026, 12, 1, 9, 0, 1),
                SleCreationTime: new DateTime(2026, 12, 1, 9, 0, 2),
                TypeOfTransaction: "Inward",
                VoucherType: "PurchaseReceipt"),
            // Later outward issue at 14.50 (unconsolidated POS Invoice without SLE -> uses EntryCreationTime)
            new BatchValuationLedgerRow(
                BatchNo: "BATCH-EMPTY",
                Qty: -10m,
                StockValueDifference: -145m,
                PostingDateTime: new DateTime(2026, 12, 3, 10, 0, 0),
                EntryCreationTime: new DateTime(2026, 12, 3, 10, 0, 5),
                SleCreationTime: null,
                TypeOfTransaction: "Outward",
                VoucherType: "POSInvoice"),
            // Pick List entry at 99.00 -> must be ignored
            new BatchValuationLedgerRow(
                BatchNo: "BATCH-EMPTY",
                Qty: -1m,
                StockValueDifference: -99m,
                PostingDateTime: new DateTime(2026, 12, 4, 10, 0, 0),
                EntryCreationTime: new DateTime(2026, 12, 4, 10, 0, 5),
                TypeOfTransaction: "Outward",
                VoucherType: "Pick List"),
            // Cancelled entry at 88.00 -> must be ignored
            new BatchValuationLedgerRow(
                BatchNo: "BATCH-EMPTY",
                Qty: 2m,
                StockValueDifference: 176m,
                PostingDateTime: new DateTime(2026, 12, 4, 15, 0, 0),
                EntryCreationTime: new DateTime(2026, 12, 4, 15, 0, 5),
                IsCancelled: true,
                TypeOfTransaction: "Inward",
                VoucherType: "PurchaseReceipt"),
            // Current voucher entry -> excluded
            new BatchValuationLedgerRow(
                BatchNo: "BATCH-EMPTY",
                Qty: 1m,
                StockValueDifference: 50m,
                PostingDateTime: new DateTime(2026, 12, 5, 11, 0, 0),
                EntryCreationTime: new DateTime(2026, 12, 5, 11, 0, 1),
                VoucherType: "StockEntry",
                VoucherId: currentVoucherId),
        };

        var lastRates = SerialBatchBundleValidationService.GetLastBatchRates(
            new[] { "BATCH-EMPTY", "BATCH-UNKNOWN" },
            history,
            currentPostingDateTime: currentPosting,
            currentCreationTime: currentCreation,
            excludeVoucherType: "StockEntry",
            excludeVoucherId: currentVoucherId);

        lastRates.ShouldContainKey("BATCH-EMPTY");
        lastRates["BATCH-EMPTY"].ShouldBe(14.5m);
        lastRates.ShouldNotContainKey("BATCH-UNKNOWN");

        // Depleted batch (availableQty == 0) uses last known rate 14.5; non-empty batch uses stockValue / qty
        SerialBatchBundleValidationService.ResolveBatchAverageRate("BATCH-EMPTY", 0m, 0m, lastRates)
            .ShouldBe(14.5m);
        SerialBatchBundleValidationService.ResolveBatchAverageRate("BATCH-UNKNOWN", 0m, 0m, lastRates)
            .ShouldBe(0m);
        SerialBatchBundleValidationService.ResolveBatchAverageRate("BATCH-ACTIVE", 5m, 125m, lastRates)
            .ShouldBe(25m);
    }

    [Fact]
    public void ShippingRule_KeepsOwnRowAfterTaxesRejectsTaxedShippingAndShiftsOnRemoval_PR69629()
    {
        var freightAcctA = Guid.NewGuid();
        var freightAcctB = Guid.NewGuid();
        var ccA = Guid.NewGuid();
        var ccB = Guid.NewGuid();

        var ruleA = new ShippingRule(Guid.NewGuid(), "Express Freight", ShippingRuleType.Selling, ShippingCalculationMode.Fixed, freightAcctA)
        {
            CostCenterId = ccA,
        };
        var ruleB = new ShippingRule(Guid.NewGuid(), "Standard Courier", ShippingRuleType.Selling, ShippingCalculationMode.Fixed, freightAcctB)
        {
            CostCenterId = ccB,
        };

        // Template has its own Actual freight charge using the same account + SST tax row
        var taxes = new List<ShippingTaxRowState>
        {
            new() { RowIndex = 1, ChargeType = "Actual", AccountId = freightAcctA, Description = "Template Handling", TaxAmount = 15m, SetByShippingRule = false },
            new() { RowIndex = 2, ChargeType = "On Net Total", Description = "SST 8%", TaxAmount = 80m, SetByShippingRule = false },
        };

        // Applying ruleA appends its own row after taxes — does NOT overwrite template row #1
        var added = ruleA.UpsertShippingChargeRow(taxes, 30m);
        taxes.Count.ShouldBe(3);
        added.RowIndex.ShouldBe(3);
        added.SetByShippingRule.ShouldBeTrue();
        taxes[0].TaxAmount.ShouldBe(15m);
        taxes[0].SetByShippingRule.ShouldBeFalse();

        // Switching to ruleB updates shipping row #3 in place with new account, description, cost center, amount
        ruleB.UpsertShippingChargeRow(taxes, 22m);
        taxes.Count.ShouldBe(3);
        taxes[2].AccountId.ShouldBe(freightAcctB);
        taxes[2].Description.ShouldBe("Standard Courier");
        taxes[2].CostCenterId.ShouldBe(ccB);
        taxes[2].TaxAmount.ShouldBe(22m);

        // No subsequent tax charges shipping row -> valid
        Should.NotThrow(() => ShippingRule.ValidateUntaxedShippingCharge(taxes));

        // Adding a cascading tax row referencing shipping row #3 -> rejected
        taxes.Add(new ShippingTaxRowState
        {
            RowIndex = 4,
            ChargeType = "On Previous Row Total",
            ReferenceRowIndex = 3,
            Description = "Cess on Shipping",
            SetByShippingRule = false,
        });
        var ex = Should.Throw<BusinessException>(() => ShippingRule.ValidateUntaxedShippingCharge(taxes));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        ex.Data["detail"]!.ToString()!.ShouldContain("Row #4");
        ex.Data["detail"]!.ToString()!.ShouldContain("row #3");

        // Removing shipping row #3 shifts row #4's ReferenceRowIndex down from 3 to 2 and leaves template rows intact
        var removed = ShippingRule.RemoveShippingChargeRows(taxes);
        removed.ShouldBeTrue();
        taxes.Count.ShouldBe(3);
        taxes[0].Description.ShouldBe("Template Handling");
        taxes[1].Description.ShouldBe("SST 8%");
        taxes[2].Description.ShouldBe("Cess on Shipping");
        taxes[2].RowIndex.ShouldBe(3);
        taxes[2].ReferenceRowIndex.ShouldBe(2);
    }
}
