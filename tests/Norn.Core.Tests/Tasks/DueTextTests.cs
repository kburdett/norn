using System.Globalization;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class DueTextTests
{
    // Friday Nov 27, 2026, 3:00 PM in New York (UTC-5).
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 15, 0, 0, TimeSpan.FromHours(-5));
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    private static DueDisplay Describe(string value, string? utc = null) => DueText.Describe(value, utc, Now, Us)!;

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
        var due = Describe("2026-11-27");
        Assert.True(due.IsToday);
        Assert.False(due.IsOverdue);
        Assert.True(Describe("2026-11-26").IsOverdue);
    }

    [Fact]
    public void ZonedTimeShowsInLocalTimeWithoutSeconds()
    {
        // 13:00:01 in Chicago is 14:00:01 in New York.
        var due = Describe("2026-12-08T13:00:01", "2026-12-08T19:00:01Z");
        Assert.Equal("Dec 8, 2:00 PM", due.Text);
    }

    [Fact]
    public void TimedTaskEarlierTodayIsOverdue()
    {
        var due = Describe("2026-11-27T09:00:00", "2026-11-27T14:00:00Z");
        Assert.Equal("Today, 9:00 AM", due.Text);
        Assert.True(due.IsOverdue);
        Assert.True(due.IsToday);
    }

    [Fact]
    public void FloatingTimeShowsAsWritten()
    {
        Assert.Equal("Tomorrow, 5:00 PM", Describe("2026-11-28T17:00:00").Text);
    }

    [Fact]
    public void NoDueDateIsNull()
    {
        Assert.Null(DueText.Describe(null, null, Now, Us));
    }
}
