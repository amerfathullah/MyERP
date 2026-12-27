using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using MyERP.Sales.Entities;

namespace MyERP.Sales.DomainServices;

public sealed record DunningEmailRow(string InvoiceNumber, DateTime DueDate, int OverdueDays, decimal Outstanding);

/// <summary>
/// Lays out the email of a dunning notice: letter text, table of payments still owed, charges, closing text.
/// All text is plain and gets HTML-encoded.
/// </summary>
public static class DunningEmailBuilder
{
    private const string DefaultBody =
        "This is a reminder that the payments below are overdue. Please arrange payment at your earliest convenience.";

    public static string Build(
        Dunning dunning, string customerName, string companyName, IReadOnlyList<DunningEmailRow> rows)
    {
        var outstanding = rows.Sum(r => r.Outstanding);
        var html = new StringBuilder();
        html.Append(Paragraph(string.IsNullOrWhiteSpace(dunning.BodyText)
            ? $"Dear {customerName},\n\n{DefaultBody}"
            : dunning.BodyText));

        html.Append("<table border=\"1\" cellpadding=\"6\" style=\"border-collapse:collapse\">")
            .Append("<tr><th align=\"left\">Invoice</th><th align=\"left\">Due date</th>")
            .Append("<th align=\"right\">Days overdue</th><th align=\"right\">Outstanding</th></tr>");
        foreach (var row in rows.OrderByDescending(r => r.OverdueDays))
        {
            html.Append("<tr><td>").Append(WebUtility.HtmlEncode(row.InvoiceNumber))
                .Append("</td><td>").Append(row.DueDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture))
                .Append("</td><td align=\"right\">").Append(row.OverdueDays)
                .Append("</td><td align=\"right\">").Append(Money(dunning, row.Outstanding)).Append("</td></tr>");
        }
        Total("Total outstanding", outstanding);
        if (dunning.InterestAmount > 0m)
            Total("Interest", dunning.InterestAmount);
        if (dunning.DunningFee > 0m)
            Total("Dunning fee", dunning.DunningFee);
        if (dunning.PaidDunningAmount > 0m)
            Total("Interest and fee already paid", -dunning.PaidDunningAmount);
        Total("Amount due", outstanding + dunning.UnpaidDunningAmount);
        html.Append("</table>");

        html.Append(Paragraph(string.IsNullOrWhiteSpace(dunning.ClosingText)
            ? $"Regards,\n{companyName}"
            : dunning.ClosingText));
        return html.ToString();

        void Total(string label, decimal amount)
            => html.Append("<tr><td colspan=\"3\"><strong>").Append(label)
                .Append("</strong></td><td align=\"right\"><strong>").Append(Money(dunning, amount))
                .Append("</strong></td></tr>");
    }

    private static string Money(Dunning dunning, decimal amount)
        => WebUtility.HtmlEncode($"{dunning.Currency} {amount.ToString("N2", CultureInfo.InvariantCulture)}");

    private static string Paragraph(string text)
        => $"<p>{WebUtility.HtmlEncode(text.Trim()).Replace("\r\n", "\n").Replace("\n", "<br>")}</p>";
}
