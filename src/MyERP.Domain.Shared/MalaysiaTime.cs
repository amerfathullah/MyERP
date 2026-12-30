using System;

namespace MyERP;

/// <summary>
/// The calendar day and wall clock in Malaysia, whatever time zone the server runs in. Use these for business dates:
/// posting, issue and due dates, "as of today" reports and every check against today. Between 00:00 and 08:00 in
/// Malaysia the UTC date is still the day before.
/// Keep <see cref="DateTime.UtcNow"/> for moments: LHDN submission and signing times, token expiry, SLA clocks, logs.
/// </summary>
public static class MalaysiaTime
{
    // Malaysia has no daylight saving, so a fixed offset needs no time zone data on the server
    private static readonly TimeSpan UtcOffset = TimeSpan.FromHours(8);

    public static DateTime Now => FromUtc(DateTime.UtcNow);

    public static DateTime Today => Now.Date;

    /// <summary>Unspecified kind, so it is sent to the browser as a plain date and not shifted again.</summary>
    public static DateTime FromUtc(DateTime utc) => DateTime.SpecifyKind(utc.Add(UtcOffset), DateTimeKind.Unspecified);
}
