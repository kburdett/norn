using System.Globalization;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class DueTextTests
{
    // Friday Nov 27, 2026, 3:00 PM in New York (UTC-5).
    private static readonly DateTimeOffset s_now = new(2026, 11, 27, 15, 0, 0, TimeSpan.FromHours(-5));
    private static readonly CultureInfo s_us = CultureInfo.GetCultureInfo("en-US");

    private static readonly TimeZoneInfo s_newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static DueDisplay Describe(string value, string? utc = null) => DueText.Describe(value, utc, s_now, s_newYork, s_us)!;

    // The culture's own clock format: ICU versions differ in the space before AM/PM (Linux uses
    // U+202F NARROW NO-BREAK SPACE, Windows an ordinary space).
    private static string Time(int hour, int minute) =>
        new DateTime(2026, 1, 1, hour, minute, 0).ToString(s_us.DateTimeFormat.ShortTimePattern, s_us);

    [Theory]
    [InlineData("2026-11-27", "Today")]
    [InlineData("2026-11-28", "Tomorrow")]
    [InlineData("2026-11-26", "Yesterday")]
    [InlineData("2026-12-01", "Tuesday")]
    [InlineData("2026-12-08", "Dec 8")]
    [InlineData("2027-01-12", "Jan 12, 2027")]
    public void DatesReadRelativeToToday(string value, string expected)
    {
        Assert.Equal(expected, Describe(value).Text);
    }

    [Fact]
    public void DateOnlyTaskDueTodayIsNotOverdue()
    {
        DueDisplay due = Describe("2026-11-27");
        Assert.True(due.IsToday);
        Assert.False(due.IsOverdue);
        Assert.True(Describe("2026-11-26").IsOverdue);
    }

    [Fact]
    public void ZonedTimeShowsInLocalTimeWithoutSeconds()
    {
        // 13:00:01 in Chicago is 14:00:01 in New York.
        DueDisplay due = Describe("2026-12-08T13:00:01", "2026-12-08T19:00:01Z");
        Assert.Equal($"Dec 8, {Time(14, 0)}", due.Text);
    }

    [Fact]
    public void TimedTaskEarlierTodayIsOverdue()
    {
        DueDisplay due = Describe("2026-11-27T09:00:00", "2026-11-27T14:00:00Z");
        Assert.Equal($"Today, {Time(9, 0)}", due.Text);
        Assert.True(due.IsOverdue);
        Assert.True(due.IsToday);
    }

    [Fact]
    public void FloatingTimeShowsAsWritten()
    {
        Assert.Equal($"Tomorrow, {Time(17, 0)}", Describe("2026-11-28T17:00:00").Text);
    }

    [Fact]
    public void NoDueDateIsNull()
    {
        Assert.Null(DueText.Describe(null, null, s_now, s_newYork, s_us));
    }
}
