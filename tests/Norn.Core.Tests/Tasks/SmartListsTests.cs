using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class SmartListsTests
{
    // Monday Nov 30, 2026, 3:00 PM in New York (UTC-5).
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 15, 0, 0, TimeSpan.FromHours(-5));

    private static DueMoment? Due(string? value, string? utc = null) => DueMoment.Parse(value, utc, Now.Offset);

    private static bool In(SmartList list, string? due, string? utc = null, bool open = true) =>
        SmartLists.Includes(list, open, Due(due, utc), Now);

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
        var due = Due("2026-11-30T23:30:00Z", "2026-11-30T23:30:00Z")!;
        Assert.Equal(new DateOnly(2026, 11, 30), due.Day);
        // 03:00 UTC on Dec 1 is 22:00 on Nov 30 in New York.
        Assert.True(In(SmartList.Today, "2026-12-01T03:00:00Z", "2026-12-01T03:00:00Z"));
    }

    [Fact]
    public void AllIsEveryOpenTaskAndNoListShowsCompletedOnes()
    {
        Assert.True(In(SmartList.All, null));
        foreach (var list in Enum.GetValues<SmartList>())
            Assert.False(In(list, "2026-11-30", open: false));
    }

    [Fact]
    public void OrdersByDueTimedBeforeDateOnlyOnTheSameDayUndatedLast()
    {
        var tasks = new (string Title, DueMoment? Due)[]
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
        var due = Due("2026-11-30T17:00:00")!;
        Assert.Equal(new DateTime(2026, 11, 30, 17, 0, 0), due.LocalTime);
    }
}
