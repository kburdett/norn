using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

/// <summary>The rules the repeat editor can show, and those it can't.</summary>
public class RepeatRuleTests
{
    private static readonly TimeZoneInfo s_newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    [Theory]
    [InlineData("FREQ=DAILY")]
    [InlineData("FREQ=DAILY;INTERVAL=3")]
    [InlineData("FREQ=WEEKLY")]
    [InlineData("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,TH,SU")]
    [InlineData("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO;WKST=SU")]
    [InlineData("FREQ=MONTHLY")]
    [InlineData("FREQ=MONTHLY;BYDAY=2TU")]
    [InlineData("FREQ=MONTHLY;BYDAY=-1FR")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=15")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=-1")]
    [InlineData("FREQ=YEARLY;COUNT=3")]
    [InlineData("FREQ=WEEKLY;UNTIL=20261231")]
    public void RulesItCanShowComeBackTheSame(string rule) =>
        Assert.Equal(rule, RepeatRule.Parse(rule, s_newYork)!.ToRuleText());

    [Theory]
    [InlineData(null)]
    [InlineData("nonsense")]
    [InlineData("FREQ=HOURLY")]
    [InlineData("FREQ=DAILY;BYDAY=MO")]
    [InlineData("FREQ=WEEKLY;BYDAY=1MO")]
    [InlineData("FREQ=MONTHLY;BYDAY=TU")]
    [InlineData("FREQ=MONTHLY;BYDAY=1TU,3TU")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=1,15")]
    [InlineData("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1")]
    [InlineData("FREQ=YEARLY;BYMONTH=3")]
    [InlineData("FREQ=DAILY;INTERVAL=0")]
    [InlineData("FREQ=DAILY;COUNT=2;UNTIL=20261231")]
    public void AnythingMoreIsNotShown(string? rule) => Assert.Null(RepeatRule.Parse(rule, s_newYork));

    [Fact]
    public void AnEndTimeIsReadAsTheUsersDay() =>
        Assert.Equal(new DateOnly(2026, 12, 31), RepeatRule.Parse("FREQ=DAILY;UNTIL=20270101T045959Z", s_newYork)!.Until);

    [Fact]
    public void ATaskWithNoDateStartsOnTheFirstOfItsDays()
    {
        DateOnly wednesday = new(2026, 12, 2);
        RepeatRule weekly = new(RepeatUnit.Week);
        Assert.Equal(wednesday, weekly.FirstDay(wednesday));
        Assert.Equal(new DateOnly(2026, 12, 7), (weekly with { Weekdays = [DayOfWeek.Monday, DayOfWeek.Tuesday] }).FirstDay(wednesday));
    }
}
