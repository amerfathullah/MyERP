using System;
using MyERP.Accounting.DomainServices;
using MyERP.Core.DomainServices;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch136ParityTests
{
    [Fact]
    public void ReturnSerialBatchMode_FallsBackToBundleWhenSerialAndBatchItemLacksSerialNo()
    {
        var bundleId = Guid.NewGuid();

        // Serial+Batch item with only batch_no populated on source row: legacy fields are incomplete
        SerialBatchBundleValidationService.HasCompleteSerialBatchFields(
            serialNo: null, batchNo: "BATCH-01", itemHasSerialNo: true).ShouldBeFalse();

        var resolved = SerialBatchBundleValidationService.ResolveReturnSerialBatchMode(
            sourceSerialAndBatchBundleId: bundleId,
            sourceUseSerialBatchFields: true,
            sourceSerialNo: null,
            sourceBatchNo: "BATCH-01",
            itemHasSerialNo: true);
        resolved.UseSerialBatchFields.ShouldBeFalse();
        resolved.SerialNo.ShouldBeNull();
        resolved.BatchNo.ShouldBeNull();

        // Batch-only item with batch_no populated: legacy fields are complete -> keep them
        SerialBatchBundleValidationService.HasCompleteSerialBatchFields(
            serialNo: null, batchNo: "BATCH-01", itemHasSerialNo: false).ShouldBeTrue();
        var batchOnly = SerialBatchBundleValidationService.ResolveReturnSerialBatchMode(
            sourceSerialAndBatchBundleId: bundleId,
            sourceUseSerialBatchFields: true,
            sourceSerialNo: null,
            sourceBatchNo: "BATCH-01",
            itemHasSerialNo: false);
        batchOnly.UseSerialBatchFields.ShouldBeTrue();
        batchOnly.BatchNo.ShouldBe("BATCH-01");

        // Serial+Batch item with serial_no populated: legacy fields are complete -> keep them
        var withSerial = SerialBatchBundleValidationService.ResolveReturnSerialBatchMode(
            sourceSerialAndBatchBundleId: bundleId,
            sourceUseSerialBatchFields: true,
            sourceSerialNo: "SN-001",
            sourceBatchNo: "BATCH-01",
            itemHasSerialNo: true);
        withSerial.UseSerialBatchFields.ShouldBeTrue();
        withSerial.SerialNo.ShouldBe("SN-001");
    }

    [Fact]
    public void ResolvePriceListConversionRate_MatchesDocumentRateForSameCurrencyWithoutExtraFetch()
    {
        var fetchCount = 0;
        decimal Fetch(string from, string to)
        {
            fetchCount++;
            return (from, to) switch
            {
                ("USD", "MYR") => 4.50m,
                ("EUR", "MYR") => 5.00m,
                _ => 1m,
            };
        }

        // Same foreign currency (USD doc + USD price list) with custom doc rate 4.40: plc follows 4.40, zero fetches
        var sameCurr = TransactionValidationService.ResolvePriceListConversionRate(
            companyCurrency: "MYR",
            documentCurrency: "USD",
            currentConversionRate: 4.40m,
            priceListCurrency: "USD",
            currentPlcConversionRate: 4.20m,
            previousPriceListCurrency: "EUR",
            fetchExchangeRate: Fetch);
        sameCurr.ConversionRate.ShouldBe(4.40m);
        sameCurr.PlcConversionRate.ShouldBe(4.40m);
        fetchCount.ShouldBe(0);

        // Different foreign price list currency (USD doc + EUR price list) refetches EUR -> MYR
        var diffCurr = TransactionValidationService.ResolvePriceListConversionRate(
            companyCurrency: "MYR",
            documentCurrency: "USD",
            currentConversionRate: 4.40m,
            priceListCurrency: "EUR",
            currentPlcConversionRate: 4.40m,
            previousPriceListCurrency: "USD",
            fetchExchangeRate: Fetch);
        diffCurr.ConversionRate.ShouldBe(4.40m);
        diffCurr.PlcConversionRate.ShouldBe(5.00m);
        fetchCount.ShouldBe(1);

        // Price list currency matching company currency always resolves to 1
        var compCurr = TransactionValidationService.ResolvePriceListConversionRate(
            companyCurrency: "MYR",
            documentCurrency: "USD",
            currentConversionRate: 4.40m,
            priceListCurrency: "MYR",
            currentPlcConversionRate: 4.40m,
            previousPriceListCurrency: "USD",
            fetchExchangeRate: Fetch);
        compCurr.PlcConversionRate.ShouldBe(1m);
    }

    [Fact]
    public void OutstandingReferenceVoucherFilter_AppliesExactVoucherTypeAndNoToNegativeInvoices()
    {
        var voucherFilter = PaymentLedgerService.ResolveOutstandingVoucherFilter("Sales Invoice", "SINV-001");
        voucherFilter.ShouldNotBeNull();
        voucherFilter!.Count.ShouldBe(1);
        voucherFilter[0].VoucherType.ShouldBe("Sales Invoice");
        voucherFilter[0].VoucherNo.ShouldBe("SINV-001");

        var rows = new[]
        {
            new NegativeOutstandingInvoiceRow("Sales Invoice", "SINV-CN-1", -100m),
            new NegativeOutstandingInvoiceRow("Sales Invoice", "SINV-CN-2", -250m),
            new NegativeOutstandingInvoiceRow("Purchase Invoice", "PINV-DN-1", -50m),
        };

        var matched = PaymentLedgerService.FilterNegativeOutstandingInvoicesByVoucher(
            "Customer", rows, voucherType: "Sales Invoice", voucherNo: "SINV-CN-2");
        matched.Count.ShouldBe(1);
        matched[0].VoucherNo.ShouldBe("SINV-CN-2");

        // Mismatched voucher type (e.g. Journal Entry for Customer) returns empty
        var mismatched = PaymentLedgerService.FilterNegativeOutstandingInvoicesByVoucher(
            "Customer", rows, voucherType: "Journal Entry", voucherNo: "JV-001");
        mismatched.ShouldBeEmpty();

        // Non-Customer/Supplier returns empty
        PaymentLedgerService.FilterNegativeOutstandingInvoicesByVoucher("Employee", rows).ShouldBeEmpty();
    }
}
