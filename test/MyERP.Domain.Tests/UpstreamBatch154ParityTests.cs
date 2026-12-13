using System;
using System.Collections.Generic;
using MyERP.Core.DomainServices;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing;
using MyERP.Purchasing.Entities;
using Shouldly;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch154ParityTests
{
    [Fact]
    public void MaintainSameRate_EnforcedForInterCompany_SkippedOnlyForSameCompanyTransfer_PR67150()
    {
        var coA = Guid.NewGuid();
        var coB = Guid.NewGuid();

        // Inter-company (coA != coB) MUST still enforce maintain_same_rate
        TransactionValidationService.ShouldEnforceMaintainSameRate(
            maintainSameRateSetting: true,
            isReturn: false,
            isInternalParty: true,
            companyId: coA,
            representsCompanyId: coB).ShouldBeTrue();

        // Same-company internal transfer (coA == coA) is exempt
        TransactionValidationService.ShouldEnforceMaintainSameRate(
            maintainSameRateSetting: true,
            isReturn: false,
            isInternalParty: true,
            companyId: coA,
            representsCompanyId: coA).ShouldBeFalse();

        // Return or setting disabled -> exempt
        TransactionValidationService.ShouldEnforceMaintainSameRate(true, true, false, coA, null).ShouldBeFalse();
        TransactionValidationService.ShouldEnforceMaintainSameRate(false, false, false, coA, null).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Material Transfer for Manufacture", 15, 10, 15)]
    [InlineData("MaterialTransferForManufacture", 0, 10, 10)]
    [InlineData("Manufacture", 15, 10, 10)]
    public void WorkOrder_AllowancePercentage_UsesTransferExtraWithOverproductionFallback_PR67352(
        string purpose,
        decimal transferExtraPct,
        decimal overproductionPct,
        decimal expected)
    {
        WorkOrderManager.ResolveWorkOrderAllowancePercentage(purpose, transferExtraPct, overproductionPct)
            .ShouldBe(expected);
    }

    [Fact]
    public void MaterialRequest_TransferSourceWarehouseStockLookup_HidesUnpermittedWithoutError_PR68731()
    {
        var whId = Guid.NewGuid();

        MaterialRequest.ResolveTransferSourceWarehouseForStockLookup(
            MaterialRequestType.MaterialTransfer, whId, isFromWarehousePermitted: true).ShouldBe(whId);

        MaterialRequest.ResolveTransferSourceWarehouseForStockLookup(
            MaterialRequestType.MaterialTransfer, whId, isFromWarehousePermitted: false).ShouldBeNull();

        MaterialRequest.ResolveTransferSourceWarehouseForStockLookup(
            MaterialRequestType.Purchase, whId, isFromWarehousePermitted: true).ShouldBeNull();
    }

    [Fact]
    public void MasterProductionSchedule_CumulativeLeadTime_UsesSupplierPurchaseLeadDaysForLeafItems_PR67494()
    {
        var fg = Guid.NewGuid();
        var sub = Guid.NewGuid();
        var rmFast = Guid.NewGuid();
        var rmSlow = Guid.NewGuid();
        var bomFg = Guid.NewGuid();
        var bomSub = Guid.NewGuid();

        var purchaseLeadDays = new Dictionary<Guid, decimal>
        {
            [rmFast] = 3m,
            [rmSlow] = 9m, // includes supplier lead time
        };

        var total = MasterProductionSchedule.ComputeCumulativeLeadTimeDays(
            fg,
            bomFg,
            qty: 10m,
            getPurchaseLeadDays: id => purchaseLeadDays[id],
            getManufactureOwnLeadDays: (id, _) => id == fg ? 2m : 4m,
            getBomComponents: bom => bom == bomFg
                ? new[] { (sub, (Guid?)bomSub, 1m), (rmFast, (Guid?)null, 2m) }
                : new[] { (rmSlow, (Guid?)null, 3m) });

        // fg(2) + max(sub(4) + rmSlow(9) = 13, rmFast(3)) = 15
        total.ShouldBe(15m);
    }
}
