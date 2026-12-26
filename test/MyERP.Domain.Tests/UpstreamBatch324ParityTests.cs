using System;
using System.Linq;
using MyERP.Accounting.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Manufacturing.Entities;
using MyERP.Purchasing.Entities;
using MyERP.Sales.Entities;
using MyERP.Tax.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

/// <summary>
/// Upstream Batch 324 parity tests covering ERPNext PRs:
/// #62987 (Sales Order bundle over-delivery limit + lazy idempotent return status updaters on Delivery Note),
/// #63090 (BOM item cost and remaining operating cost in company base currency),
/// #63142 (BOM cost allocation 100% check at field precision),
/// #62497 (reset Bank Transaction status to Pending on draft/amend),
/// #63134 (sum Job Card transferred/consumed qty in stock UOM via TransferQty),
/// #63128 (value rejected Purchase Receipt materials in company currency via BaseNetRate),
/// #62420 (carry inclusive-tax net rounding remainder across items in the same tax group).
/// </summary>
public class UpstreamBatch324ParityTests
{
    [Fact]
    public void PR62987_DeliveryNote_LimitsActiveProductBundleOverDeliveryAndAttachesReturnUpdatersIdempotently()
    {
        // Active submitted Product Bundle (non-stock parent) MUST still be over-delivery limited
        DeliveryNote.ShouldCheckOverDeliveryLimitForItem(
            isQtyCheck: true,
            isInstallation: false,
            isStockItem: false,
            isActiveSubmittedProductBundle: true).ShouldBeTrue();

        // Plain non-stock service item is exempt from qty over-delivery check
        DeliveryNote.ShouldCheckOverDeliveryLimitForItem(
            isQtyCheck: true,
            isInstallation: false,
            isStockItem: false,
            isActiveSubmittedProductBundle: false).ShouldBeFalse();

        // Lazy idempotent return status updater attachment (submit attaches once, subsequent cancel does not duplicate)
        DeliveryNote.ShouldAttachReturnStatusUpdaters(isReturn: true, returnUpdatersAlreadyAttached: false).ShouldBeTrue();
        DeliveryNote.ShouldAttachReturnStatusUpdaters(isReturn: true, returnUpdatersAlreadyAttached: true).ShouldBeFalse();
        DeliveryNote.ShouldAttachReturnStatusUpdaters(isReturn: false, returnUpdatersAlreadyAttached: false).ShouldBeFalse();
    }

    [Fact]
    public void PR63090_And_PR63142_BomCostsUseBaseCurrencyAndValidateCostAllocationAtPrecision()
    {
        // #63090: items table uses base_amount (company currency); exploded_items uses amount
        BomCostPropagationService.ResolveBomItemCostInCompanyCurrency(isItemsTable: true, baseAmount: 450m, amount: 100m)
            .ShouldBe(450m);
        BomCostPropagationService.ResolveBomItemCostInCompanyCurrency(isItemsTable: false, baseAmount: 450m, amount: 450m)
            .ShouldBe(450m);

        // #63090: remaining operating cost falls back to base_operating_cost / quantity
        BomCostPropagationService.CalculateBomRemainingOperatingCostPerUnit(
            workOrderRemainingOperatingCost: 0m,
            bomBaseOperatingCost: 900m,
            bomQuantity: 3m).ShouldBe(300m);

        // #63142: 33.33 + 33.33 + 33.34 = 100.00 at precision 2 passes without float-drift false failure
        var (fgPct, fgAmt) = BomCostPropagationService.CalculateAndValidateBomCostAllocation(
            rawMaterialCost: 1000m,
            secondaryItems: new[] { (0m, 33.33m), (0m, 33.33m) },
            percentagePrecision: 2,
            amountPrecision: 2);
        fgPct.ShouldBe(33.34m);
        fgAmt.ShouldBe(333.40m);

        // Sum > 100% throws validation error
        Should.Throw<BusinessException>(() =>
            BomCostPropagationService.CalculateAndValidateBomCostAllocation(
                rawMaterialCost: 1000m,
                secondaryItems: new[] { (0m, 60m), (0m, 50m) },
                percentagePrecision: 2));
    }

    [Fact]
    public void PR62497_BankTransaction_ResetsAmendedDraftStatusToPending()
    {
        BankTransaction.ResolveLifecycleStatus(docStatus: 0, unallocatedAmount: 0m).ShouldBe("Pending");
        BankTransaction.ResolveLifecycleStatus(docStatus: 0, unallocatedAmount: 500m).ShouldBe("Pending");
        BankTransaction.ResolveLifecycleStatus(docStatus: 1, unallocatedAmount: 250m).ShouldBe("Unreconciled");
        BankTransaction.ResolveLifecycleStatus(docStatus: 1, unallocatedAmount: 0m).ShouldBe("Reconciled");
        BankTransaction.ResolveLifecycleStatus(docStatus: 2, unallocatedAmount: 250m).ShouldBe("Cancelled");
    }

    [Fact]
    public void PR63134_JobCard_SumsTransferQtyInStockUomInsteadOfTransactionUomQty()
    {
        var jcItemId = Guid.NewGuid();
        var otherItemId = Guid.NewGuid();

        // 2 Boxes (Qty=2) with conversion factor 12 -> TransferQty=24 Units
        var rows = new[]
        {
            (IsSubmitted: true, Purpose: "Material Transfer for Manufacture", JobCardItemId: (Guid?)jcItemId, Qty: 2m, TransferQty: 24m),
            (IsSubmitted: true, Purpose: "Material Transfer for Manufacture", JobCardItemId: (Guid?)jcItemId, Qty: 1m, TransferQty: 12m),
            (IsSubmitted: false, Purpose: "Material Transfer for Manufacture", JobCardItemId: (Guid?)jcItemId, Qty: 5m, TransferQty: 60m),
            (IsSubmitted: true, Purpose: "Manufacture", JobCardItemId: (Guid?)jcItemId, Qty: 1m, TransferQty: 12m),
            (IsSubmitted: true, Purpose: "Material Transfer for Manufacture", JobCardItemId: (Guid?)otherItemId, Qty: 3m, TransferQty: 36m)
        };

        JobCard.SumJobCardStockEntryTransferQty(rows, jcItemId, "Material Transfer for Manufacture").ShouldBe(36m);
        JobCard.SumJobCardStockEntryTransferQty(rows, jcItemId, "Manufacture").ShouldBe(12m);
    }

    [Fact]
    public void PR63128_PurchaseReceipt_ValuesRejectedMaterialsInCompanyCurrency()
    {
        // Foreign currency USD rate = 10, company MYR base_net_rate = 45, rejected_qty = 2 -> 90 MYR
        PurchaseReceipt.CalculateRejectedMaterialNetValue(
            rejectedQty: 2m,
            baseNetRate: 45m,
            setValuationRateForRejectedMaterials: true).ShouldBe(90m);

        PurchaseReceipt.CalculateRejectedMaterialNetValue(
            rejectedQty: 2m,
            baseNetRate: 45m,
            setValuationRateForRejectedMaterials: false).ShouldBe(0m);
    }

    [Fact]
    public void PR62420_TaxesAndTotals_CarriesInclusiveNetRoundingAcrossSameTaxGroupWithoutMixingGroups()
    {
        // 3 identical lines of 10.00 inclusive of 19% VAT:
        // Unrounded net per line = 10 / 1.19 = 8.403361...
        // Row-wise rounding gives 8.40 * 3 = 25.20 (loses 0.01 vs 30 / 1.19 = 25.21!)
        // Carrying rounding across same tax group yields 8.40, 8.41, 8.40 -> sum = 25.21!
        var items = new[]
        {
            new InclusiveNetRoundingInput("row-1", Amount: 10m, BilledQty: 1m, TotalTaxSlope: 0.19m, TaxGroupKey: "VAT-19"),
            new InclusiveNetRoundingInput("row-2", Amount: 10m, BilledQty: 1m, TotalTaxSlope: 0.19m, TaxGroupKey: "VAT-19"),
            new InclusiveNetRoundingInput("row-3", Amount: 10m, BilledQty: 1m, TotalTaxSlope: 0.19m, TaxGroupKey: "VAT-19"),
            // Alternative quotation row must NOT share cumulative pool
            new InclusiveNetRoundingInput("alt-4", Amount: 10m, BilledQty: 1m, TotalTaxSlope: 0.19m, TaxGroupKey: "VAT-19", IsAlternative: true)
        };

        var distributed = TaxesAndTotalsService.DistributeInclusiveTaxNetRounding(
            items,
            roundRowWiseTax: false,
            isQuotation: true,
            netAmountPrecision: 2);

        distributed.Take(3).Sum(r => r.NetAmount).ShouldBe(25.21m);
        distributed[3].NetAmount.ShouldBe(8.40m);

        // With roundRowWiseTax = true, each row rounds independently (8.40 * 3 = 25.20)
        var rowWise = TaxesAndTotalsService.DistributeInclusiveTaxNetRounding(
            items.Take(3),
            roundRowWiseTax: true,
            netAmountPrecision: 2);
        rowWise.Sum(r => r.NetAmount).ShouldBe(25.20m);
    }
}
