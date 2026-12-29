using System;

namespace MyERP;

public static class GuidExtensions
{
    /// <summary>
    /// Eight characters that tell one id from another, for generated document numbers and for
    /// labels of documents without a number.
    /// Ids are sequential: part of each one is a timestamp, at the start or at the end depending on
    /// the database, so ids created close together share it. The first 8 characters repeat for about
    /// a minute and the first 6 for hours. These come from the middle, which is always random.
    /// The Angular app has the same function in shared/utils/short-id.util.ts.
    /// </summary>
    public static string ToShortCode(this Guid id) => id.ToString("N").Substring(12, 8).ToUpperInvariant();
}
