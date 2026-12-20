using System.Globalization;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class RecurrenceTextTests
{
    private static readonly CultureInfo s_english = CultureInfo.GetCultureInfo("en-US");

    [Theory]
    [InlineData("FREQ=WEEKLY", "Every week")]
    [InlineData("FREQ=DAILY;INTERVAL=3", "Every 3 days")]
    [InlineData("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,TH", "Every 2 weeks on Mon, Thu")]
    [InlineData("FREQ=MONTHLY;BYDAY=2TU", "Every month on the 2nd Tue")]
    [InlineData("FREQ=MONTHLY;BYDAY=-1FR", "Every month on the last Fri")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=15", "Every month on the 15th")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=-1", "Every month on the last day")]
    [InlineData("FREQ=YEARLY;BYMONTH=3", "Every year in Mar")]
    [InlineData("FREQ=DAILY;COUNT=3", "Every day · 3 times left")]
    [InlineData("FREQ=DAILY;COUNT=1", "Every day · last time")]
    [InlineData("FREQ=WEEKLY;UNTIL=20261231", "Every week · until 12/31/2026")]
    [InlineData("FREQ=WEEKLY;UNTIL=20261208T180000Z", "Every week · until 12/8/2026")]
    public void DescribesCommonRules(string rule, string expected) =>
        Assert.Equal(expected, RecurrenceText.Describe(rule, s_english));

    [Theory]
    [InlineData("FREQ=WEEKLY;BYSETPOS=1")]
    [InlineData("FREQ=FORTNIGHTLY")]
    [InlineData("nonsense")]
    public void FallsBackToTheRuleForWhatItCantDescribe(string rule) =>
        Assert.Equal(rule, RecurrenceText.Describe(rule, s_english));

    [Fact]
    public void NoRuleIsEmpty() => Assert.Equal("", RecurrenceText.Describe(null, s_english));
}
