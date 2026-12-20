using System.Globalization;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class ReminderTextTests
{
    private static readonly DateOnly s_today = new(2026, 12, 1);
    private static readonly CultureInfo s_us = CultureInfo.GetCultureInfo("en-US");
    private static readonly TimeZoneInfo s_eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static string Describe(TaskAlarm alarm) => ReminderText.Describe(alarm, s_eastern, s_today, s_us);

    [Theory]
    [InlineData("END", 0, "At due time")]
    [InlineData("START", 0, "At start time")]
    [InlineData("END", -300, "5 minutes before due")]
    [InlineData("END", -60, "1 minute before due")]
    [InlineData("END", -5400, "90 minutes before due")]
    [InlineData("END", -3600, "1 hour before due")]
    [InlineData("START", -7200, "2 hours before start")]
    [InlineData("END", -86400, "1 day before due")]
    [InlineData("END", -1209600, "2 weeks before due")]
    [InlineData("END", 1800, "30 minutes after due")]
    [InlineData("END", -30, "30 seconds before due")]
    public void Relative(string related, long offset, string expected) =>
        Assert.Equal(expected, Describe(new TaskAlarm(related, offset, null, "DISPLAY")));

    [Theory]
    [InlineData("2026-12-01T22:00:00Z", "Today, 5:00 PM")]
    [InlineData("2026-12-02T14:30:00Z", "Tomorrow, 9:30 AM")]
    [InlineData("2026-12-04T22:00:00Z", "Fri, Dec 4, 5:00 PM")]
    [InlineData("2027-01-04T14:00:00Z", "Mon, Jan 4, 2027, 9:00 AM")]
    public void AFixedTimeIsShownInTheLocalZone(string utc, string expected) =>
        // ICU (Linux) puts a narrow no-break space before AM/PM; Windows a plain one.
        Assert.Equal(expected, Describe(new TaskAlarm(null, null, utc, "DISPLAY")).Replace(' ', ' '));

    [Fact]
    public void Summary()
    {
        TaskAlarm a = new("END", -900, null, "DISPLAY"), b = new("END", 0, null, "DISPLAY");
        Assert.Equal("None", ReminderText.Summary([], s_eastern, s_today, s_us));
        Assert.Equal("15 minutes before due", ReminderText.Summary([a], s_eastern, s_today, s_us));
        Assert.Equal("15 minutes before due and 1 more", ReminderText.Summary([a, b], s_eastern, s_today, s_us));
    }
}
