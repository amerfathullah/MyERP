using System;
using MyERP.Core;
using MyERP.Sales.Entities;
using Shouldly;
using Volo.Abp;
using Xunit;

namespace MyERP.Domain.Tests;

public class UpstreamBatch244ParityTests
{
    private static SalesInvoice CreatePosInvoice(Guid companyId, decimal grandTotal, decimal paidAmount, decimal writeOff = 0m, string currency = "MYR", decimal exchangeRate = 1m)
    {
        var si = new SalesInvoice(Guid.NewGuid(), companyId, Guid.NewGuid(), "POS-244", new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc))
        {
            IsPos = true,
            DisableRoundedTotal = true,
            CurrencyCode = currency,
            ExchangeRate = exchangeRate,
            AmountPaid = paidAmount,
            WriteOffAmount = writeOff,
        };
        si.AddItem(Guid.NewGuid(), "Coffee", 1m, grandTotal, 0m);
        return si;
    }

    [Fact]
    public void SalesInvoice_ValidatePosChangeAdjustment_EnforcesAllAccountAndAmountGuards_Commits6bf30016_133fd897_f0a96033()
    {
        var companyId = Guid.NewGuid();
        var validAccount = new PosChangeAdjustmentAccountInfo(
            Guid.NewGuid(), "Cash Over/Short", companyId,
            IsGroup: false, IsProfitAndLoss: true, IsDisabled: false, CurrencyCode: "MYR");

        // 195 total, 200 paid, 5 kept by store -> valid; change becomes 0
        var si = CreatePosInvoice(companyId, 195m, 200m);
        var (adj, baseAdj) = si.ValidatePosChangeAdjustment(5m, hasCashPayment: true, validAccount, "MYR");
        adj.ShouldBe(5m);
        baseAdj.ShouldBe(5m);
        si.CalculatePosChangeWithAdjustment(adj, hasCashPayment: true).ShouldBe(0m);

        // 194.99 total, 200 paid, 0.01 kept (no 1-cent coin) -> change becomes 5.00
        var coinSi = CreatePosInvoice(companyId, 194.99m, 200m);
        var (coinAdj, _) = coinSi.ValidatePosChangeAdjustment(0.01m, hasCashPayment: true, validAccount, "MYR");
        coinSi.CalculatePosChangeWithAdjustment(coinAdj, hasCashPayment: true).ShouldBe(5m);

        // Excess paid cap: changeAdjustment > excessPaid throws
        Should.Throw<BusinessException>(() =>
            si.ValidatePosChangeAdjustment(6m, hasCashPayment: true, validAccount, "MYR"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Non-cash payment rejected
        Should.Throw<BusinessException>(() =>
            si.ValidatePosChangeAdjustment(5m, hasCashPayment: false, validAccount, "MYR"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Missing account rejected
        Should.Throw<BusinessException>(() =>
            si.ValidatePosChangeAdjustment(5m, hasCashPayment: true, null, "MYR"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Balance sheet (non-P&L) account rejected
        var bsAccount = validAccount with { IsProfitAndLoss = false, AccountName = "Debtors" };
        Should.Throw<BusinessException>(() =>
            si.ValidatePosChangeAdjustment(5m, hasCashPayment: true, bsAccount, "MYR"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Commit f0a9603313: disabled change adjustment account rejected immediately
        var disabledAccount = validAccount with { IsDisabled = true };
        Should.Throw<BusinessException>(() =>
            si.ValidatePosChangeAdjustment(5m, hasCashPayment: true, disabledAccount, "MYR"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Commit 133fd89762: foreign currency account not matching company or invoice currency rejected
        var usdAccount = validAccount with { CurrencyCode = "USD" };
        Should.Throw<BusinessException>(() =>
            si.ValidatePosChangeAdjustment(5m, hasCashPayment: true, usdAccount, "MYR"))
            .Code.ShouldBe(MyERPDomainErrorCodes.ValidationFailed);

        // Matching invoice currency is allowed
        var usdSi = CreatePosInvoice(companyId, 195m, 200m, currency: "USD", exchangeRate: 4.5m);
        var (usdAdj, usdBaseAdj) = usdSi.ValidatePosChangeAdjustment(5m, hasCashPayment: true, usdAccount, "MYR");
        usdAdj.ShouldBe(5m);
        usdBaseAdj.ShouldBe(22.5m);
    }

    [Fact]
    public void SalesInvoice_PosReportsExcludeChangeAdjustmentFromSettledPayment_CommitA319b8b3()
    {
        // 195 total, 200 paid, 0 change handed back, 5 kept by store as change adjustment -> settled receivable is 195, not 200
        SalesInvoice.CalculatePosReceivableCredit(
            isPos: true,
            loyaltyAmount: 0m,
            basePaidAmount: 200m,
            baseChangeAmount: 0m,
            baseChangeAdjustment: 5m,
            baseWriteOffAmount: 0m).ShouldBe(195m);

        SalesInvoice.CalculatePosPaidInvoiceReportAmount(
            basePaidAmount: 200m,
            baseChangeAmount: 0m,
            baseChangeAdjustment: 5m).ShouldBe(195m);

        // Non-POS invoice only counts loyalty redemption in receivable credit
        SalesInvoice.CalculatePosReceivableCredit(
            isPos: false,
            loyaltyAmount: 15m,
            basePaidAmount: 200m,
            baseChangeAmount: 0m,
            baseChangeAdjustment: 5m,
            baseWriteOffAmount: 0m).ShouldBe(15m);
    }
}
