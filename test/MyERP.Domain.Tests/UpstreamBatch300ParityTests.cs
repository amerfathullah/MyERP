using System;
using System.Linq;
using MyERP.Inventory.Entities;
using MyERP.Manufacturing.DomainServices;
using MyERP.Purchasing.DomainServices;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP;

public class UpstreamBatch300ParityTests
{
    #region PR #67473 — Job Card total qty check without subtracting completed qty

    [Fact]
    public void ValidateTotalJobCardQty_DoesNotSubtractCompletedQty_RespectsOverproductionAndCorrectiveFlag()
    {
        // Even if earlier Job Cards completed 5 of 10, creating total 12 > 10 must throw
        Should.Throw<BusinessException>(() =>
            JobCardManager.ValidateTotalJobCardQty(totalJobCardQty: 12m, workOrderQty: 10m));

        // Exact WO qty passes
        Should.NotThrow(() =>
            JobCardManager.ValidateTotalJobCardQty(totalJobCardQty: 10m, workOrderQty: 10m));

        // Overproduction allowance 20% allows up to 12, rejects 12.01
        Should.NotThrow(() =>
            JobCardManager.ValidateTotalJobCardQty(totalJobCardQty: 12m, workOrderQty: 10m, overproductionAllowancePct: 20m));
        Should.Throw<BusinessException>(() =>
            JobCardManager.ValidateTotalJobCardQty(totalJobCardQty: 12.01m, workOrderQty: 10m, overproductionAllowancePct: 20m));

        // Corrective Job Cards bypass the total qty check
        Should.NotThrow(() =>
            JobCardManager.ValidateTotalJobCardQty(totalJobCardQty: 25m, workOrderQty: 10m, isCorrectiveJobCard: true));
    }

    #endregion

    #region PR #67455 — Purchase Receipt exchange rate difference GL legs

    [Fact]
    public void BuildExchangeRateDifferenceGlLegs_ProducesBalancedLegsWithMatchingAccountCurrency()
    {
        var srnbAccount = Guid.NewGuid();
        var fxAccount = Guid.NewGuid();

        // PI rate (4.50) > PR rate (4.20) on qty 10 * netRate 100 = +300.00 discrepancy
        var positiveLegs = PurchaseReceiptManager.BuildExchangeRateDifferenceGlLegs(
            srnbAccount, fxAccount, qty: 10m, netRate: 100m, invoiceExchangeRate: 4.50m, receiptExchangeRate: 4.20m);

        positiveLegs.Count.ShouldBe(2);
        positiveLegs.Sum(l => l.Debit).ShouldBe(positiveLegs.Sum(l => l.Credit));
        positiveLegs.Sum(l => l.DebitInAccountCurrency).ShouldBe(positiveLegs.Sum(l => l.CreditInAccountCurrency));
        positiveLegs[0].AccountId.ShouldBe(srnbAccount);
        positiveLegs[0].Credit.ShouldBe(300m);
        positiveLegs[0].CreditInAccountCurrency.ShouldBe(300m);
        positiveLegs[0].Debit.ShouldBe(0m);
        positiveLegs[0].DebitInAccountCurrency.ShouldBe(0m);
        positiveLegs[1].AccountId.ShouldBe(fxAccount);
        positiveLegs[1].Debit.ShouldBe(300m);
        positiveLegs[1].DebitInAccountCurrency.ShouldBe(300m);
        positiveLegs[1].Credit.ShouldBe(0m);
        positiveLegs[1].CreditInAccountCurrency.ShouldBe(0m);

        // PI rate (4.10) < PR rate (4.35) on qty 4 * netRate 50 = -50.00 discrepancy
        var negativeLegs = PurchaseReceiptManager.BuildExchangeRateDifferenceGlLegs(
            srnbAccount, fxAccount, qty: 4m, netRate: 50m, invoiceExchangeRate: 4.10m, receiptExchangeRate: 4.35m);

        negativeLegs.Count.ShouldBe(2);
        negativeLegs.Sum(l => l.Debit).ShouldBe(50m);
        negativeLegs.Sum(l => l.Credit).ShouldBe(50m);
        negativeLegs[0].Debit.ShouldBe(50m);
        negativeLegs[0].DebitInAccountCurrency.ShouldBe(50m);
        negativeLegs[1].Credit.ShouldBe(50m);
        negativeLegs[1].CreditInAccountCurrency.ShouldBe(50m);

        // Identical exchange rates produce no GL legs
        PurchaseReceiptManager.BuildExchangeRateDifferenceGlLegs(
            srnbAccount, fxAccount, qty: 10m, netRate: 100m, invoiceExchangeRate: 4.50m, receiptExchangeRate: 4.50m)
            .ShouldBeEmpty();
    }

    #endregion

    #region PR #70597 — Purchase Receipt batch stock value differences

    [Fact]
    public void AggregateStockValueDifferencesByRowAndWarehouse_SumsMultiSleRowsAndSkipsCancelled()
    {
        var row1 = Guid.NewGuid();
        var row2 = Guid.NewGuid();
        var whAccepted = Guid.NewGuid();
        var whTransit = Guid.NewGuid();

        var diffs = PurchaseReceiptManager.AggregateStockValueDifferencesByRowAndWarehouse(new[]
        {
            new ReceiptStockValueDiffRow(row1, whTransit, 200m),
            new ReceiptStockValueDiffRow(row1, whTransit, 50m),
            new ReceiptStockValueDiffRow(row1, whTransit, 999m, IsCancelled: true),
            new ReceiptStockValueDiffRow(row1, whAccepted, 400m),
            new ReceiptStockValueDiffRow(row2, whAccepted, 150m),
        });

        diffs[(row1, whTransit)].ShouldBe(250m);
        diffs[(row1, whAccepted)].ShouldBe(400m);
        diffs[(row2, whAccepted)].ShouldBe(150m);
        diffs.Count.ShouldBe(3);
    }

    #endregion

    #region PR #69852 — Landed Cost Voucher batch aggregation by receipt row

    [Fact]
    public void AggregateLandedCostByReceiptRow_SumsSubmittedChargesAndResolvesCostCenter()
    {
        var receiptRow1 = Guid.NewGuid();
        var receiptRow2 = Guid.NewGuid();
        var cc1 = Guid.NewGuid();

        var summary = LandedCostVoucher.AggregateLandedCostByReceiptRow(new[]
        {
            new LandedCostRowAllocation(receiptRow1, 120m, CostCenterId: null, IsSubmitted: true),
            new LandedCostRowAllocation(receiptRow1, 80m, CostCenterId: cc1, IsSubmitted: true),
            new LandedCostRowAllocation(receiptRow1, 500m, CostCenterId: Guid.NewGuid(), IsSubmitted: false),
            new LandedCostRowAllocation(receiptRow2, 45m, CostCenterId: null, IsSubmitted: true),
        });

        summary.Count.ShouldBe(2);
        summary[receiptRow1].ApplicableCharges.ShouldBe(200m);
        summary[receiptRow1].CostCenterId.ShouldBe(cc1);
        summary[receiptRow2].ApplicableCharges.ShouldBe(45m);
        summary[receiptRow2].CostCenterId.ShouldBeNull();
    }

    #endregion
}
