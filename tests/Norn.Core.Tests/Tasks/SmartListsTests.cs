using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class SmartListsTests
{
    // Monday Nov 30, 2026, 3:00 PM in New York (UTC-5).
    private static readonly DateTimeOffset s_now = new(2026, 11, 30, 15, 0, 0, TimeSpan.FromHours(-5));

    private static readonly TimeZoneInfo s_newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static TaskMoment? Due(string? value, string? utc = null) => TaskMoment.Parse(value, utc, s_newYork);

    private static bool In(SmartList list, string? due, string? utc = null, bool open = true) =>
        SmartLists.Includes(list, open, Due(due, utc), start: null, s_now);

    private static bool Current(string? start, string? startUtc = null, bool open = true) =>
        SmartLists.Includes(SmartList.Current, open, due: null, Due(start, startUtc), s_now);

    [Theory]
    [InlineData(null, null, true)]                                         // no start date: current
    [InlineData("2026-11-20", null, true)]                                 // started last week
    [InlineData("2026-11-30", null, true)]                                 // date-only start today: started
    [InlineData("2026-12-01", null, false)]                                // starts tomorrow
    [InlineData("2026-11-30T09:00:00", "2026-11-30T14:00:00Z", true)]      // 9 AM today, now 3 PM
    [InlineData("2026-11-30T17:00:00", "2026-11-30T22:00:00Z", false)]     // 5 PM today, not yet
    [InlineData("2026-11-30T15:00:00", "2026-11-30T20:00:00Z", true)]      // exactly now: started
    public void CurrentIsTasksThatHaveStartedOrHaveNoStartDate(string? start, string? startUtc, bool expected) =>
        Assert.Equal(expected, Current(start, startUtc));

    [Fact]
    public void CurrentLeavesOutCompletedTasks() => Assert.False(Current(null, open: false));

    [Fact]
    public void AStartTimeIsJudgedInLocalTime()
    {
        // 02:00 UTC on Dec 1 is 21:00 on Nov 30 in New York: still in the future at 3 PM.
        Assert.False(Current("2026-12-01T02:00:00Z", "2026-12-01T02:00:00Z"));
        // 19:00 UTC on Nov 30 is 2 PM in New York: started.
        Assert.True(Current("2026-11-30T19:00:00Z", "2026-11-30T19:00:00Z"));
    }

    [Theory]
    [InlineData("2026-11-30", true)]   // due today
    [InlineData("2026-11-27", true)]   // overdue: Today includes it
    [InlineData("2026-12-01", false)]  // tomorrow
    [InlineData(null, false)]          // no due date
    public void TodayIsDueTodayOrEarlier(string? due, bool expected) => Assert.Equal(expected, In(SmartList.Today, due));

    [Theory]
    [InlineData("2026-11-30", false)]  // today belongs to Today
    [InlineData("2026-12-01", true)]
    [InlineData("2026-12-07", true)]   // 7 days out
    [InlineData("2026-12-08", false)]  // 8 days out
    [InlineData("2026-11-29", false)]
    public void UpcomingIsTheNextSevenDays(string due, bool expected) => Assert.Equal(expected, In(SmartList.Upcoming, due));

    [Fact]
    public void ADateOnlyTaskBecomesOverdueTheNextDay()
    {
        Assert.False(In(SmartList.Overdue, "2026-11-30"));
        Assert.True(In(SmartList.Overdue, "2026-11-29"));
    }

    [Fact]
    public void ATimedTaskIsOverdueOnceItsTimeHasPassed()
    {
        Assert.True(In(SmartList.Overdue, "2026-11-30T09:00:00", "2026-11-30T14:00:00Z"));   // 9 AM local, now 3 PM
        Assert.False(In(SmartList.Overdue, "2026-11-30T17:00:00", "2026-11-30T22:00:00Z"));  // 5 PM local
    }

    [Fact]
    public void TimeZonesDecideTheLocalDay()
    {
        // 23:30 UTC on Nov 30 is 18:30 in New York: today, not tomorrow.
        TaskMoment due = Due("2026-11-30T23:30:00Z", "2026-11-30T23:30:00Z")!;
        Assert.Equal(new DateOnly(2026, 11, 30), due.Day);
        // 03:00 UTC on Dec 1 is 22:00 on Nov 30 in New York.
        Assert.True(In(SmartList.Today, "2026-12-01T03:00:00Z", "2026-12-01T03:00:00Z"));
    }

    [Fact]
    public void AllIsEveryOpenTaskAndNoListShowsCompletedOnes()
    {
        Assert.True(In(SmartList.All, null));
        foreach (SmartList list in Enum.GetValues<SmartList>())
            Assert.False(In(list, "2026-11-30", open: false));
    }

    [Fact]
    public void OrdersByDueTimedBeforeDateOnlyOnTheSameDayUndatedLast()
    {
        (string Title, TaskMoment? Due)[] tasks = new (string Title, TaskMoment? Due)[]
        {
            ("undated", null),
            ("tomorrow", Due("2026-12-01")),
            ("today, date only", Due("2026-11-30")),
            ("today at 9", Due("2026-11-30T09:00:00", "2026-11-30T14:00:00Z")),
            ("overdue", Due("2026-11-27")),
        };

        Assert.Equal(["overdue", "today at 9", "today, date only", "tomorrow", "undated"],
            SmartLists.Order(tasks, t => t.Due, t => t.Title).Select(t => t.Title));
    }

    [Fact]
    public void FloatingTimeIsTheSameWallTimeAnywhere()
    {
        TaskMoment due = Due("2026-11-30T17:00:00")!;
        Assert.Equal(new DateTime(2026, 11, 30, 17, 0, 0), due.LocalTime);
    }
}
