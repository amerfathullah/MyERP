using System;
using Shouldly;
using Xunit;

namespace MyERP.Core;

public class MalaysiaTimeTests
{
    [Theory]
    [InlineData("2026-12-30T15:59:59", "2026-12-30T23:59:59")]
    [InlineData("2026-12-30T16:00:00", "2026-12-31T00:00:00")] // still the 30th in UTC
    [InlineData("2026-12-31T16:30:00", "2027-01-01T00:30:00")]
    [InlineData("2026-12-31T23:59:59", "2027-01-01T07:59:59")]
    [InlineData("2028-02-28T20:00:00", "2028-02-29T04:00:00")]
    public void Malaysia_Is_Eight_Hours_Ahead_Of_Utc(string utc, string expected)
    {
        var utcTime = DateTime.SpecifyKind(DateTime.Parse(utc), DateTimeKind.Utc);

        MalaysiaTime.FromUtc(utcTime).ShouldBe(DateTime.Parse(expected));
    }

    [Fact]
    public void Dates_Carry_No_Utc_Marker()
    {
        // A date marked as UTC is sent with a "Z" and the browser would shift it
        MalaysiaTime.Now.Kind.ShouldBe(DateTimeKind.Unspecified);
        MalaysiaTime.Today.Kind.ShouldBe(DateTimeKind.Unspecified);
        MalaysiaTime.Today.TimeOfDay.ShouldBe(TimeSpan.Zero);
    }
}
