using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using MyERP.Sales.Entities;

namespace MyERP.Sales.DomainServices;

public sealed record DunningLetter(string? Language, string? BodyText, string? ClosingText);

/// <summary>
/// Fills the placeholders of a Dunning Type letter with the values of a notice
/// (dunning.py: get_dunning_letter_text). Only the fields below can be used, written as
/// <c>{{ customer_name }}</c> or <c>{{ doc.customer_name }}</c>. Unknown placeholders stay as they are.
/// </summary>
public static class DunningLetterRenderer
{
    private static readonly Regex Placeholder = new(
        @"\{\{\s*(?:doc\.)?(?<field>[a-z_]+)\s*\}\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Picks the letter for a language, or the default letter when that language has none.
    /// Returns null when the type has no usable letter.
    /// </summary>
    public static DunningLetter? Render(DunningType? type, string? language, Dunning dunning, string? companyName)
    {
        if (type == null)
            return null;

        var requested = language?.Trim();
        var letter = (string.IsNullOrEmpty(requested)
                ? null
                : type.LetterText.FirstOrDefault(t =>
                    string.Equals(t.Language, requested, StringComparison.OrdinalIgnoreCase)))
            ?? type.LetterText.FirstOrDefault(t => t.IsDefaultLanguage);
        if (letter == null)
            return null;

        var fields = Fields(dunning, companyName);
        return new DunningLetter(letter.Language, Fill(letter.BodyText, fields), Fill(letter.ClosingText, fields));
    }

    private static string? Fill(string? template, IReadOnlyDictionary<string, string> fields)
        => string.IsNullOrWhiteSpace(template)
            ? null
            : Placeholder.Replace(template, match =>
                fields.TryGetValue(match.Groups["field"].Value, out var value) ? value : match.Value);

    private static Dictionary<string, string> Fields(Dunning d, string? companyName) => new()
    {
        ["customer_name"] = d.CustomerName ?? string.Empty,
        ["company"] = companyName ?? string.Empty,
        ["posting_date"] = d.PostingDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
        ["dunning_level"] = d.DunningLevel.ToString(CultureInfo.InvariantCulture),
        ["currency"] = d.Currency,
        ["rate_of_interest"] = d.RateOfInterest.ToString("0.##", CultureInfo.InvariantCulture),
        ["total_outstanding"] = Money(d.TotalOutstanding),
        ["total_interest"] = Money(d.InterestAmount),
        ["dunning_fee"] = Money(d.DunningFee),
        ["dunning_amount"] = Money(d.DunningAmount),
        ["grand_total"] = Money(d.GrandTotal),
        ["overdue_days"] = d.OverduePayments.Select(p => p.OverdueDays).DefaultIfEmpty(0).Max()
            .ToString(CultureInfo.InvariantCulture),
    };

    private static string Money(decimal value) => value.ToString("N2", CultureInfo.InvariantCulture);
}
