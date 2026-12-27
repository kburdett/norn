using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public sealed class DateGroupTests
{
    private static readonly DateTimeOffset s_now = new(2026, 11, 30, 15, 0, 0, TimeSpan.FromHours(-5));

    [Theory]
    [InlineData(null, DateGroup.NoDate)]
    [InlineData("2026-11-29", DateGroup.Overdue)]
    [InlineData("2026-11-30T14:59:00", DateGroup.Overdue)] // earlier today
    [InlineData("2026-11-30", DateGroup.Today)]
    [InlineData("2026-11-30T17:00:00", DateGroup.Today)]
    [InlineData("2026-12-01", DateGroup.Tomorrow)]
    [InlineData("2026-12-02", DateGroup.NextSevenDays)]
    [InlineData("2026-12-07", DateGroup.NextSevenDays)]
    [InlineData("2026-12-08", DateGroup.Later)]
    public void GroupsByWhenItsDue(string? due, DateGroup expected) =>
        Assert.Equal(expected, DateGroups.Of(Due(due), s_now));

    [Theory]
    [InlineData("2026-12-01")]
    [InlineData("2026-12-07")]
    [InlineData("2026-12-08")]
    public void TheNextSevenDaysEndWhereUpcomingDoes(string due) =>
        Assert.Equal(DateGroups.Of(Due(due), s_now) != DateGroup.Later, SmartLists.Includes(SmartList.Upcoming, true, false, Due(due), null, s_now));

    private static TaskMoment? Due(string? value) =>
        TaskMoment.Parse(value, null, TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
}
