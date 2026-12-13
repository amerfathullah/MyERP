using System;
using MyERP.Accounting.Entities;
using MyERP.Assets.Entities;
using MyERP.Inventory.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch142ParityTests
{
    [Fact]
    public void SerialNoValidation_ExpandSerialNoRange_GuardsInvertedAndCappedRanges()
    {
        // Per ERPNext PR #71337: ignore inverted ranges (end < start), cap range size at 100,000,
        // and preserve prefix and zero-padding width on valid ranges.
        SerialNoValidationService.ExpandSerialNoRange("SN-005", "SN-001").ShouldBeEmpty();
        SerialNoValidationService.ExpandSerialNoRange("SN-ABC", "SN-DEF").ShouldBeEmpty();
        SerialNoValidationService.ExpandSerialNoRange("A-001", "B-005").ShouldBeEmpty();

        var valid = SerialNoValidationService.ExpandSerialNoRange("SN-008", "SN-010");
        valid.ShouldBe(new[] { "SN-008", "SN-009", "SN-010" });

        var ex = Should.Throw<BusinessException>(() =>
            SerialNoValidationService.ExpandSerialNoRange("SN-000001", "SN-100001"));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldContain("100000");
    }

    [Fact]
    public void StockPostingService_ShouldWarnZeroRateForVoucherType_ExcludesPosInvoice()
    {
        // Per ERPNext PR #71360: POS Invoice is excluded from StockController zero-rate warning.
        StockPostingService.ShouldWarnZeroRateForVoucherType("POS Invoice").ShouldBeFalse();
        StockPostingService.ShouldWarnZeroRateForVoucherType("PosInvoice").ShouldBeFalse();

        StockPostingService.ShouldWarnZeroRateForVoucherType("Sales Invoice").ShouldBeTrue();
        StockPostingService.ShouldWarnZeroRateForVoucherType("SalesInvoice").ShouldBeTrue();
        StockPostingService.ShouldWarnZeroRateForVoucherType("Purchase Invoice").ShouldBeTrue();
        StockPostingService.ShouldWarnZeroRateForVoucherType("Delivery Note").ShouldBeTrue();
        StockPostingService.ShouldWarnZeroRateForVoucherType("Purchase Receipt").ShouldBeTrue();
    }

    [Fact]
    public void Asset_ShouldIgnorePermissionsOnCancelMovement_OnlyForSingleAssetReceiptMovement()
    {
        // Per ERPNext PR #70033: cancelling an Asset ignores movement cancel permissions only
        // for a Receipt movement whose sole asset is that Asset.
        var assetA = Guid.NewGuid();
        var assetB = Guid.NewGuid();

        Asset.ShouldIgnorePermissionsOnCancelMovement("Receipt", new[] { assetA }, assetA).ShouldBeTrue();
        Asset.ShouldIgnorePermissionsOnCancelMovement("Receipt", new[] { assetA, assetA }, assetA).ShouldBeTrue();
        Asset.ShouldIgnorePermissionsOnCancelMovement("Receipt", new[] { assetA, assetB }, assetA).ShouldBeFalse();
        Asset.ShouldIgnorePermissionsOnCancelMovement("Transfer", new[] { assetA }, assetA).ShouldBeFalse();
        Asset.ShouldIgnorePermissionsOnCancelMovement("Issue", new[] { assetA }, assetA).ShouldBeFalse();
        Asset.ShouldIgnorePermissionsOnCancelMovement("Receipt", new[] { assetB }, assetA).ShouldBeFalse();
    }

    [Fact]
    public void BankTransaction_ValidateVoucherNotOverAllocated_FormatsVoucherAndAmount()
    {
        // Per ERPNext PR #71366: over-allocation throws with both voucher reference and formatted positive amount.
        Should.NotThrow(() => BankTransaction.ValidateVoucherNotOverAllocated("PE-001", 0m, "MYR"));
        Should.NotThrow(() => BankTransaction.ValidateVoucherNotOverAllocated("PE-001", 25.50m, "MYR"));

        var ex = Should.Throw<BusinessException>(() =>
            BankTransaction.ValidateVoucherNotOverAllocated("PE-001", -12.5m, "MYR"));
        ex.Code.ShouldBe(MyERPDomainErrorCodes.OverAllocation);
        (ex.Data["detail"]?.ToString() ?? string.Empty).ShouldBe("Voucher PE-001 is over-allocated by MYR 12.50");
    }
}
