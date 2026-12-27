using System.Globalization;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

/// <summary>Wall times and instants across daylight saving changes: lists, smart lists and reminders must agree.</summary>
public class LocalTimesTests
{
    private static readonly TimeZoneInfo s_newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly CultureInfo s_us = CultureInfo.GetCultureInfo("en-US");

    private static DateTimeOffset NewYork(string wall) =>
        LocalTimes.AtWall(DateTime.Parse(wall, CultureInfo.InvariantCulture), s_newYork);

    private static TaskMoment Moment(string value, string? utc = null) => TaskMoment.Parse(value, utc, s_newYork)!;

    [Theory]
    [InlineData("America/New_York", "2026-07-01T09:00:00", "2026-07-01T09:00:00-04:00")]
    [InlineData("America/New_York", "2026-12-01T09:00:00", "2026-12-01T09:00:00-05:00")]
    [InlineData("America/New_York", "2026-03-08T02:30:00", "2026-03-08T03:30:00-04:00")] // skipped
    [InlineData("America/New_York", "2026-11-01T01:30:00", "2026-11-01T01:30:00-04:00")] // twice: the first
    [InlineData("Australia/Lord_Howe", "2026-10-04T02:10:00", "2026-10-04T02:40:00+11:00")] // half an hour skipped
    [InlineData("America/Santiago", "2026-09-06T00:00:00", "2026-09-06T01:00:00-03:00")] // midnight skipped
    public void AWallTimeIsReadAsRfc5545Does(string zone, string wall, string expected)
    {
        DateTimeOffset at = LocalTimes.AtWall(DateTime.Parse(wall, CultureInfo.InvariantCulture), TimeZoneInfo.FindSystemTimeZoneById(zone));
        Assert.Equal(expected, at.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("2026-12-22T12:00", "2027-07-01T09:00:00", "2027-07-01T13:00:00Z", "Jul 1, 2027, 9:00 AM")]
    [InlineData("2026-12-22T12:00", "2027-07-01T00:00:00", "2027-07-01T04:00:00Z", "Jul 1, 2027, 12:00 AM")]
    [InlineData("2026-07-22T12:00", "2026-12-15T23:30:00", "2026-12-16T04:30:00Z", "Dec 15, 11:30 PM")]
    [InlineData("2026-10-31T12:00", "2026-11-01T23:30:00", "2026-11-02T04:30:00Z", "Tomorrow, 11:30 PM")]
    public void ATimeAcrossAClockChangeKeepsItsHourAndDay(string now, string due, string utc, string expected) =>
        Assert.Equal(expected, DueText.Describe(due, utc, NewYork(now), s_newYork, s_us)!.Text.Replace('\u202f', ' '));

    [Fact]
    public void ATaskDueLateInAWeekIsUpcomingAcrossAClockChange() =>
        Assert.True(SmartLists.Includes(
            SmartList.Upcoming, true, false, Moment("2026-11-07T23:30:00", "2026-11-08T04:30:00Z"), null, NewYork("2026-10-31T12:00")));

    [Fact]
    public void AUtcTimeWithoutItsInstantIsTheSameForListsAndReminders()
    {
        TaskMoment due = Moment("2026-12-08T18:00:00Z");
        Assert.Equal(new DateTime(2026, 12, 8, 13, 0, 0), due.LocalTime);
        Assert.Equal(due.At, Reminders.TriggerAt(new TaskAlarm("END", 0, null, "DISPLAY"), "2026-12-08T18:00:00Z", null, null, null, s_newYork));
    }

    [Fact]
    public void InTheHourThatHappensTwiceATaskIsOverdueOnlyOncePastItsInstant()
    {
        // Due 1:50 the second time around; it's 1:55 the first time.
        TaskMoment due = Moment("2026-11-01T06:50:00Z", "2026-11-01T06:50:00Z");
        DateTimeOffset now = new(2026, 11, 1, 1, 55, 0, TimeSpan.FromHours(-4));
        Assert.False(due.IsOverdue(now));
        Assert.True(due.IsOverdue(now.AddHours(1)));
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00")]
    [InlineData("0001-01-01T00:00:00Z")]
    [InlineData("9999-12-31T23:59:59")]
    [InlineData("9999-12-31T23:59:59Z")]
    [InlineData("0001-01-01")]
    [InlineData("9999-12-31")]
    public void TheFirstAndLastDatesThereAreDontFail(string value)
    {
        foreach (string zone in (string[])["America/New_York", "Asia/Tokyo"])
        {
            TimeZoneInfo local = TimeZoneInfo.FindSystemTimeZoneById(zone);
            Assert.NotNull(TaskMoment.Parse(value, null, local));
            foreach (long seconds in (long[])[0, -86400, 86400, long.MinValue, long.MaxValue])
                _ = Reminders.TriggerAt(new TaskAlarm("END", seconds, null, "DISPLAY"), value, null, null, null, local);
        }
    }

    [Theory]
    [InlineData("2026-11-01T09:00:00", "2026-11-01T14:00:00Z", -86400, "2026-10-31T09:00:00-04:00")]
    [InlineData("2026-11-01", null, -86400, "2026-10-31T09:00:00-04:00")]
    [InlineData("2026-03-09T09:00:00", "2026-03-09T13:00:00Z", -7 * 86400, "2026-03-02T09:00:00-05:00")]
    [InlineData("2026-11-01T09:00:00", "2026-11-01T14:00:00Z", -12 * 3600, "2026-10-31T22:00:00-04:00")] // hours are hours
    public void DaysBeforeAreCalendarDays(string due, string? utc, long seconds, string expected)
    {
        DateTimeOffset at = Reminders.TriggerAt(new TaskAlarm("END", seconds, null, "DISPLAY"), due, utc, null, null, s_newYork)!.Value;
        Assert.Equal(DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture), at);
    }

    [Fact]
    public void ChangedBetweenNoticesADueTimeAndAnEndOfDay()
    {
        TaskMoment timed = Moment("2026-12-08T13:00:00");
        Assert.False(timed.ChangedBetween(NewYork("2026-12-08T12:58"), NewYork("2026-12-08T12:59")));
        Assert.True(timed.ChangedBetween(NewYork("2026-12-08T12:59"), NewYork("2026-12-08T13:00")));
        Assert.True(timed.ChangedBetween(NewYork("2026-12-08T13:00"), NewYork("2026-12-08T13:01")));
        Assert.False(timed.ChangedBetween(NewYork("2026-12-08T13:01"), NewYork("2026-12-08T13:02")));
        Assert.True(Moment("2026-12-08").ChangedBetween(NewYork("2026-12-08T23:59"), NewYork("2026-12-09T00:00")));
    }

    [Fact]
    public void AZonesIanaIdIsWhatCalendarsUse()
    {
        Assert.Equal("America/New_York", LocalTimes.IanaId(s_newYork));
        Assert.Equal("UTC", LocalTimes.IanaId(TimeZoneInfo.CreateCustomTimeZone("Nowhere", TimeSpan.FromHours(1), "Nowhere", "Nowhere")));
    }
}
