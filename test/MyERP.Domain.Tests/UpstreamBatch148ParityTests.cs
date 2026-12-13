using System;
using System.Collections.Generic;
using MyERP.Assets.Entities;
using MyERP.Core.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Sales.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch148ParityTests
{
    [Fact]
    public void JobCard_HasShortTransferredMaterial_RespectsEditableRequiredQty_PR71141()
    {
        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();

        // Operator lowered RequiredQty to 4 and transferred 4 (below WO share of 10) -> NOT short
        JobCard.HasShortTransferredMaterial(
            new[] { (itemA, 4m, 4m) },
            new HashSet<Guid> { itemA }).ShouldBeFalse();

        // Transferred 3 < editable RequiredQty 4 and below WO share -> short
        JobCard.HasShortTransferredMaterial(
            new[] { (itemA, 3m, 4m) },
            new HashSet<Guid> { itemA }).ShouldBeTrue();

        // Item short of WO share with no card row defaults to short
        JobCard.HasShortTransferredMaterial(
            new[] { (itemA, 4m, 4m) },
            new HashSet<Guid> { itemB }).ShouldBeTrue();

        // Duplicate item rows: any short row marks item short
        JobCard.HasShortTransferredMaterial(
            new[] { (itemA, 4m, 4m), (itemA, 1m, 2m) },
            new HashSet<Guid> { itemA }).ShouldBeTrue();

        // Nothing short of WO share -> not short even if row required qty > transferred
        JobCard.HasShortTransferredMaterial(
            new[] { (itemA, 3m, 5m) },
            new HashSet<Guid>()).ShouldBeFalse();
    }

    [Fact]
    public void TransactionValidation_ReportCompanyPermission_RejectsFalsyAndUnauthorized_PR71175()
    {
        var allowed = new[] { "Company A", "Company B" };

        // Null or empty string bypasses restriction check
        Should.NotThrow(() => TransactionValidationService.ValidateReportCompanyPermission((string?)null, allowed));
        Should.NotThrow(() => TransactionValidationService.ValidateReportCompanyPermission("", allowed));
        Should.NotThrow(() => TransactionValidationService.ValidateReportCompanyPermission("Company A", allowed));

        // Falsy strings like "0" or "false" must NOT bypass check
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateReportCompanyPermission("0", allowed));
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateReportCompanyPermission("false", allowed));
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateReportCompanyPermission("Company C", allowed));

        // GUID overload
        var co1 = Guid.NewGuid();
        var co2 = Guid.NewGuid();
        Should.NotThrow(() => TransactionValidationService.ValidateReportCompanyPermission(co1, new[] { co1 }));
        Should.NotThrow(() => TransactionValidationService.ValidateReportCompanyPermission((Guid?)null, new[] { co1 }));
        Should.Throw<BusinessException>(() =>
            TransactionValidationService.ValidateReportCompanyPermission(co2, new[] { co1 }));
    }

    [Fact]
    public void LoyaltyPointService_SilentSkipWithoutCustomerWritePermission_PR70931()
    {
        LoyaltyPointService.ShouldSilentlyUpdateCustomerLoyaltyProgram(true).ShouldBeTrue();
        LoyaltyPointService.ShouldSilentlyUpdateCustomerLoyaltyProgram(false).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Asset Depreciation Schedule", true)]
    [InlineData("AssetDepreciationSchedule", true)]
    [InlineData("Payment Entry", true)]
    [InlineData("GL Entry", true)]
    [InlineData("Account Closing Balance", true)]
    [InlineData("Sales Invoice", false)]
    [InlineData(null, false)]
    public void Asset_AutoCancelExemptedDocTypes_IncludesDepreciationSchedule_PR70728(
        string? docType,
        bool expected)
    {
        Asset.IsAutoCancelExemptedDocType(docType).ShouldBe(expected);
    }
}
