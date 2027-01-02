using System;
using System.Collections.Generic;
using System.Linq;
using MyERP.Assets.DomainServices;
using Volo.Abp;

namespace MyERP.Assets;

/// <summary>What a depreciation schedule is built from: one finance book of one asset.</summary>
public sealed record DepreciationTerms
{
    public required DepreciationMethod Method { get; init; }
    public required int LifeMonths { get; init; }
    public required int FrequencyMonths { get; init; }

    /// <summary>Yearly rate in percent, for Written Down Value.</summary>
    public decimal YearlyRate { get; init; }

    public required DateTime AvailableForUseDate { get; init; }

    /// <summary>Date of the first pending period (ERPNext Depreciation Posting Date). Without it, the first
    /// row falls one full period after the available-for-use date.</summary>
    public DateTime? FirstPostingDate { get; init; }

    /// <summary>Periods booked before the asset was imported.</summary>
    public int OpeningPeriods { get; init; }

    /// <summary>Value left after the booked rows.</summary>
    public required decimal BookValue { get; init; }

    public decimal SalvageValue { get; init; }

    /// <summary>First month of the company's fiscal year, 1 to 12.</summary>
    public int FiscalYearStartMonth { get; init; } = 1;

    /// <summary>Weight straight line periods by their calendar days.</summary>
    public bool UseTotalDays { get; init; }

    /// <summary>
    /// Additional useful-life months added by capitalized Asset Repairs (ERPNext PR #71739 &amp; PR #73149).
    /// Used to extend the original end-of-life date while preserving month-end alignment (e.g. Feb 29 -> Mar 31).
    /// </summary>
    public int IncreaseInAssetLifeMonths { get; init; }
}

public readonly record struct DepreciationRow(DateTime ScheduleDate, decimal Amount);

/// <summary>
/// Builds the pending rows of a depreciation schedule, per ERPNext DepreciationScheduleController.
/// A first period shorter than one frequency is charged by its days, and the rest of the life then falls
/// into one more row at the end.
/// </summary>
public static class DepreciationCalculator
{
    private sealed record Period(DateTime Start, DateTime End, int Days, decimal Share);

    public static List<DepreciationRow> GetPendingRows(
        DepreciationTerms terms, IReadOnlyCollection<DepreciationRow> bookedRows)
    {
        var rows = new List<DepreciationRow>();
        if (terms.LifeMonths <= 0 || terms.FrequencyMonths <= 0 || terms.BookValue <= terms.SalvageValue)
            return rows;

        var periods = GetPendingPeriods(GetPeriods(terms, bookedRows.Count > 0), bookedRows);
        var yearlyRate = GetYearlyRate(terms);
        var depreciable = terms.BookValue - terms.SalvageValue;
        var pendingShares = periods.Sum(p => p.Share);
        var pendingDays = periods.Sum(p => p.Days);

        var bookValue = terms.BookValue;
        DateTime? yearStart = null;
        var yearOpeningValue = 0m;

        for (var i = 0; i < periods.Count; i++)
        {
            var remaining = bookValue - terms.SalvageValue;
            if (remaining <= 0)
                break;

            var period = periods[i];
            decimal amount;
            if (i == periods.Count - 1)
            {
                // The last period takes what is left, so the asset ends at its salvage value.
                amount = remaining;
            }
            else if (terms.Method is DepreciationMethod.WrittenDownValue or DepreciationMethod.DoubleDecliningBalance)
            {
                var start = GetFiscalYearStart(period.End, terms.FiscalYearStartMonth);
                if (start != yearStart)
                {
                    yearStart = start;
                    // A reschedule can start mid-year: add back what is already booked in that year.
                    yearOpeningValue = bookValue
                        + bookedRows.Where(r => r.ScheduleDate.Date >= start).Sum(r => r.Amount);
                }

                amount = yearOpeningValue * yearlyRate / 100m * terms.FrequencyMonths / 12m * period.Share;
            }
            else if (terms.UseTotalDays && pendingDays > 0)
            {
                amount = depreciable * period.Days / pendingDays;
            }
            else
            {
                amount = depreciable * period.Share / pendingShares;
            }

            amount = Math.Min(Math.Round(amount, 2, MidpointRounding.ToEven), remaining);
            if (amount <= 0)
                continue;

            bookValue -= amount;
            rows.Add(new DepreciationRow(period.End, amount));
        }

        return rows;
    }

    public static DateTime GetFiscalYearStart(DateTime date, int startMonth) =>
        new(date.Month >= startMonth ? date.Year : date.Year - 1, startMonth, 1);

    private static decimal GetYearlyRate(DepreciationTerms terms) => terms.Method switch
    {
        DepreciationMethod.DoubleDecliningBalance => 200m * 12m / terms.LifeMonths,
        DepreciationMethod.WrittenDownValue => terms.YearlyRate,
        _ => 0m,
    };

    /// <summary>Every period from the first row of this schedule to the end of the asset's life.</summary>
    private static List<Period> GetPeriods(DepreciationTerms terms, bool isReschedule)
    {
        var frequency = terms.FrequencyMonths;
        var useDate = terms.AvailableForUseDate.Date;
        var firstDate = terms.FirstPostingDate?.Date;
        var keepMonthEnd = IsMonthEnd(firstDate ?? useDate);

        DateTime DateOf(int index)
        {
            var date = firstDate?.AddMonths(index * frequency)
                ?? useDate.AddMonths((terms.OpeningPeriods + index + 1) * frequency);
            return keepMonthEnd ? ToMonthEnd(date) : date;
        }

        var firstShare = firstDate.HasValue ? GetFirstPeriodShare(terms, firstDate.Value, isReschedule) : 1m;
        var pending = (decimal)terms.LifeMonths / frequency;
        if (terms.OpeningPeriods > 0)
            pending -= terms.OpeningPeriods - 1 + firstShare;

        var periods = new List<Period>();
        for (var index = 0; pending > 0.0001m; index++)
        {
            var isShortFirst = index == 0 && terms.OpeningPeriods == 0 && firstShare < 1m;
            var share = Math.Min(isShortFirst ? firstShare : 1m, pending);
            var start = isShortFirst ? useDate.AddDays(-1) : DateOf(index - 1);
            var end = DateOf(index);
            var days = (end - start).Days;

            if (index > 0 && share < 1m)
            {
                // Per ERPNext PR #71739 & PR #73149: when asset life was extended by a capitalized repair,
                // extend from the original end-of-life date and preserve month-end alignment if the original
                // end-of-life landed on a month end (even 29 February -> 31 March).
                var originalLifeMonths = terms.LifeMonths - terms.IncreaseInAssetLifeMonths;
                if (terms.IncreaseInAssetLifeMonths > 0 && originalLifeMonths > 0 && firstShare < 1m)
                {
                    var originalEnd = useDate.AddMonths(originalLifeMonths);
                    if (IsMonthEnd(useDate))
                        originalEnd = ToMonthEnd(originalEnd);
                    end = originalEnd.AddMonths(terms.IncreaseInAssetLifeMonths);
                    if (IsMonthEnd(originalEnd))
                        end = ToMonthEnd(end);
                }
                else if (terms.IncreaseInAssetLifeMonths > 0 && originalLifeMonths > 0 && firstDate.HasValue)
                {
                    var originalPendingPeriods = (originalLifeMonths / frequency) - terms.OpeningPeriods;
                    var originalEnd = originalPendingPeriods > 0
                        ? DateOf(originalPendingPeriods - 1)
                        : firstDate.Value;
                    end = originalEnd.AddMonths(terms.IncreaseInAssetLifeMonths);
                    if (keepMonthEnd)
                        end = ToMonthEnd(end);
                }
                else
                {
                    // The rest of the life ends when the asset's life does, not on the next regular date.
                    end = useDate.AddMonths(terms.LifeMonths);
                    if (IsMonthEnd(useDate))
                        end = ToMonthEnd(end);
                }
                if (end <= start)
                    end = start.AddDays(1);
                // That date is the first day after the life, so it is not charged itself.
                days = Math.Max(1, (end - start).Days - 1);
            }

            periods.Add(new Period(start, end, days, share));
            pending -= share;
        }

        return periods;
    }

    /// <summary>Share of the first period the asset was in use, per ERPNext _check_is_pro_rata.</summary>
    private static decimal GetFirstPeriodShare(DepreciationTerms terms, DateTime firstDate, bool isReschedule)
    {
        var declining = terms.Method is DepreciationMethod.WrittenDownValue or DepreciationMethod.DoubleDecliningBalance;
        if (declining && terms.OpeningPeriods > 0)
            return 1m;

        var firstPeriodEnd = AssetLifecycleManager.GetProRataPreviousDepreciationStartDate(
            firstDate, terms.FrequencyMonths, terms.OpeningPeriods);
        var periodStart = firstPeriodEnd.AddMonths(-terms.FrequencyMonths);
        if (IsMonthEnd(firstPeriodEnd))
            periodStart = ToMonthEnd(periodStart);

        var days = (firstPeriodEnd - terms.AvailableForUseDate.Date).Days + 1;
        if (days <= 0)
        {
            // Rows already posted cannot be undone by correcting the dates, so only a new schedule is refused.
            if (isReschedule)
                return 1m;

            throw new BusinessException(MyERPDomainErrorCodes.ValidationFailed)
                .WithData("detail", terms.OpeningPeriods > 0
                    ? $"This asset already has {terms.OpeningPeriods} depreciation periods booked. The Depreciation Posting Date must be at least {terms.OpeningPeriods} periods after the Available-for-use Date."
                    : "Depreciation Posting Date cannot be before the Available-for-use Date.");
        }

        return Math.Min(1m, (decimal)days / (firstPeriodEnd - periodStart).Days);
    }

    /// <summary>
    /// Periods without a booked row. A row stays pending when a later one was posted first, for example
    /// because its date was frozen. Rows booked on another date than the schedule has count as its next period.
    /// </summary>
    private static List<Period> GetPendingPeriods(List<Period> periods, IReadOnlyCollection<DepreciationRow> bookedRows)
    {
        var pending = periods.ToList();
        var unmatched = 0;
        foreach (var row in bookedRows)
        {
            var index = pending.FindIndex(p => p.End == row.ScheduleDate.Date);
            if (index >= 0)
                pending.RemoveAt(index);
            else
                unmatched++;
        }

        pending.RemoveRange(0, Math.Min(unmatched, pending.Count));
        return pending;
    }

    private static bool IsMonthEnd(DateTime date) => date.Day == DateTime.DaysInMonth(date.Year, date.Month);

    private static DateTime ToMonthEnd(DateTime date) =>
        new(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month));
}
