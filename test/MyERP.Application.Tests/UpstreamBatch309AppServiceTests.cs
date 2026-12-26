using System;
using System.Collections.Generic;
using MyERP.Accounting;
using Shouldly;
using Xunit;

namespace MyERP;

public class UpstreamBatch309AppServiceTests
{
    #region PR #64154 — Keep group separator when consolidated AR/AP subtotal is skipped

    [Fact]
    public void AppendConsolidatedGroupWithSeparator_KeepsBlankSeparatorForMultiCurrencyGroups()
    {
        var output = new List<string>();

        // Single-currency group -> rows + subtotal + blank separator
        AgingReportAppService.AppendConsolidatedGroupWithSeparator(
            output,
            groupRows: new[] { "INV-1:MYR", "INV-2:MYR" },
            getCurrencies: rows => new[] { "MYR", "MYR" },
            buildSubtotal: _ => "SUBTOTAL:MYR",
            buildBlankSeparator: () => "");

        output.ShouldBe(new[] { "INV-1:MYR", "INV-2:MYR", "SUBTOTAL:MYR", "" });

        // Multi-currency group -> subtotal skipped, but blank separator MUST still be appended (PR #64154)
        AgingReportAppService.AppendConsolidatedGroupWithSeparator(
            output,
            groupRows: new[] { "INV-3:MYR", "INV-4:USD" },
            getCurrencies: rows => new[] { "MYR", "USD" },
            buildSubtotal: _ => "SUBTOTAL:SHOULD_NOT_APPEAR",
            buildBlankSeparator: () => "");

        output.ShouldBe(new[]
        {
            "INV-1:MYR", "INV-2:MYR", "SUBTOTAL:MYR", "",
            "INV-3:MYR", "INV-4:USD", ""
        });

        // No subtotal builder -> neither subtotal nor blank separator appended
        var ungrouped = new List<string>();
        AgingReportAppService.AppendConsolidatedGroupWithSeparator(
            ungrouped,
            groupRows: new[] { "INV-5:MYR" },
            getCurrencies: _ => new[] { "MYR" },
            buildSubtotal: null,
            buildBlankSeparator: () => "");
        ungrouped.ShouldBe(new[] { "INV-5:MYR" });
    }

    #endregion
}
