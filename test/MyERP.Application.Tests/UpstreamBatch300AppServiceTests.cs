using MyERP.Accounting;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch300AppServiceTests
{
    #region PR #68272 — General Ledger IsTotalRow markers on Opening/Total/Closing rows

    [Fact]
    public void GeneralLedger_BuildSummaryRows_MarksOpeningTotalAndClosingWithIsTotalRow()
    {
        var summary = GeneralLedgerAppService.BuildSummaryRows(
            openingBalance: 250m,
            totalDebit: 600m,
            totalCredit: 400m,
            presentationCurrency: "MYR");

        summary.Count.ShouldBe(3);
        summary.ShouldAllBe(r => r.IsTotalRow);

        summary[0].AccountName.ShouldBe("Opening");
        summary[0].DebitAmount.ShouldBe(250m);
        summary[0].CreditAmount.ShouldBe(0m);
        summary[0].Balance.ShouldBe(250m);

        summary[1].AccountName.ShouldBe("Total");
        summary[1].DebitAmount.ShouldBe(600m);
        summary[1].CreditAmount.ShouldBe(400m);
        summary[1].Balance.ShouldBe(200m);

        summary[2].AccountName.ShouldBe("Closing (Opening + Total)");
        summary[2].DebitAmount.ShouldBe(450m);
        summary[2].CreditAmount.ShouldBe(0m);
        summary[2].Balance.ShouldBe(450m);

        // Negative opening and closing balances land on CreditAmount
        var creditSummary = GeneralLedgerAppService.BuildSummaryRows(
            openingBalance: -100m,
            totalDebit: 50m,
            totalCredit: 200m,
            presentationCurrency: "USD");

        creditSummary[0].CreditAmount.ShouldBe(100m);
        creditSummary[0].DebitAmount.ShouldBe(0m);
        creditSummary[2].CreditAmount.ShouldBe(250m);
        creditSummary[2].DebitAmount.ShouldBe(0m);
        creditSummary[2].Balance.ShouldBe(-250m);
    }

    #endregion
}
