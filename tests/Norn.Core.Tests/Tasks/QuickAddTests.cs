using System.Globalization;
using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public class QuickAddTests
{
    /// <summary>Tuesday, Dec 1, 2026.</summary>
    private static readonly DateOnly s_today = new(2026, 12, 1);
    private static readonly DateTimeOffset s_now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly string[] s_lists = ["Inbox", "Home Projects", "Homelab"];

    private static QuickAddResult Parse(string text) => QuickAdd.Parse(text, s_today, s_lists);

    private static TaskDate Day(int month, int day, int year = 2026) => new(new DateOnly(year, month, day));

    [Fact]
    public void PlainTextIsJustATitle()
    {
        QuickAddResult result = Parse("Pay water bill");
        Assert.Equal("Pay water bill", result.Title);
        Assert.Null(result.Due);
        Assert.Null(result.Start);
        Assert.Null(result.RecurrenceRule);
        Assert.Null(result.List);
        Assert.Empty(result.Categories);
        Assert.Null(result.Priority);
    }

    [Fact]
    public void TheDesignExample()
    {
        QuickAddResult result = Parse("Pay water bill fri #Inbox %Errands p3");

        Assert.Equal("Pay water bill", result.Title);
        Assert.Equal(Day(12, 4), result.Due);
        Assert.Null(result.Start); // one-off tasks get no start date
        Assert.Equal("Inbox", result.List);
        Assert.Equal(["Errands"], result.Categories);
        Assert.Equal(5, result.Priority);
    }

    [Theory]
    [InlineData("today", 12, 1)]
    [InlineData("tod", 12, 1)]
    [InlineData("tomorrow", 12, 2)]
    [InlineData("tmr", 12, 2)]
    [InlineData("fri", 12, 4)]
    [InlineData("friday", 12, 4)]
    [InlineData("tue", 12, 8)] // today's weekday means next week, as in Todoist
    [InlineData("next week", 12, 7)]
    [InlineData("in 3 days", 12, 4)]
    [InlineData("in 2 weeks", 12, 15)]
    [InlineData("dec 5", 12, 5)]
    [InlineData("5 dec", 12, 5)]
    [InlineData("december 25th", 12, 25)]
    [InlineData("2026-12-05", 12, 5)]
    public void Days(string phrase, int month, int day)
    {
        QuickAddResult result = Parse($"Task {phrase}");
        Assert.Equal("Task", result.Title);
        Assert.Equal(Day(month, day), result.Due);
    }

    [Fact]
    public void AMonthAndDayAlreadyPastIsNextYear() => Assert.Equal(Day(11, 3, 2027), Parse("Renew nov 3").Due);

    [Theory]
    [InlineData("fri 5pm", 17, 0)]
    [InlineData("fri 5:30pm", 17, 30)]
    [InlineData("fri 5 pm", 17, 0)]
    [InlineData("fri at 17:00", 17, 0)]
    [InlineData("fri 12am", 0, 0)]
    [InlineData("fri 12pm", 12, 0)]
    public void DaysWithTimes(string phrase, int hour, int minute)
    {
        QuickAddResult result = Parse($"Call {phrase}");
        Assert.Equal("Call", result.Title);
        Assert.Equal(new TaskDate(new DateOnly(2026, 12, 4), new TimeOnly(hour, minute)), result.Due);
    }

    [Fact]
    public void ATimeAloneIsToday() => Assert.Equal(new TaskDate(s_today, new TimeOnly(15, 0)), Parse("Standup 3pm").Due);

    [Theory]
    [InlineData("Buy 5 apples")]
    [InlineData("May the fourth")]
    [InlineData("Meet at noon")]
    [InlineData("Read chapter 2026")]
    public void WordsThatOnlyLookLikeDatesStayInTheTitle(string text)
    {
        QuickAddResult result = Parse(text);
        Assert.Equal(text, result.Title);
        Assert.Null(result.Due);
    }

    [Fact]
    public void QuotedTextIsNeverATokenAndOnlyTheFirstDateCounts()
    {
        QuickAddResult result = Parse("Call \"Sun Life\" about the claim mon");
        Assert.Equal("Call Sun Life about the claim", result.Title);
        Assert.Equal(Day(12, 7), result.Due);

        QuickAddResult twoDates = Parse("Move meeting mon to fri");
        Assert.Equal("Move meeting to fri", twoDates.Title);
        Assert.Equal(Day(12, 7), twoDates.Due);
    }

    [Theory]
    [InlineData("daily", "FREQ=DAILY")]
    [InlineData("weekly", "FREQ=WEEKLY")]
    [InlineData("every day", "FREQ=DAILY")]
    [InlineData("every 3 days", "FREQ=DAILY;INTERVAL=3")]
    [InlineData("every other week", "FREQ=WEEKLY;INTERVAL=2")]
    [InlineData("every month", "FREQ=MONTHLY")]
    [InlineData("every year", "FREQ=YEARLY")]
    [InlineData("every mon", "FREQ=WEEKLY;BYDAY=MO")]
    [InlineData("every mon, wed and fri", "FREQ=WEEKLY;BYDAY=MO,WE,FR")]
    [InlineData("every fri,mon", "FREQ=WEEKLY;BYDAY=MO,FR")]
    [InlineData("every weekday", "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR")]
    [InlineData("every weekend", "FREQ=WEEKLY;BYDAY=SA,SU")]
    public void Repeats(string phrase, string rule)
    {
        QuickAddResult result = Parse($"Water plants {phrase}");
        Assert.Equal("Water plants", result.Title);
        Assert.Equal(rule, result.RecurrenceRule);
    }

    [Fact]
    public void ARepeatWithoutADateStartsAtItsFirstOccurrenceWithStartEqualToDue()
    {
        QuickAddResult daily = Parse("Stretch every day");
        Assert.Equal(new TaskDate(s_today), daily.Due);
        Assert.Equal(daily.Due, daily.Start);

        // Today is Tuesday: "every tue" starts today, "every fri" this Friday.
        Assert.Equal(new TaskDate(s_today), Parse("Trash every tue").Due);
        Assert.Equal(Day(12, 4), Parse("Report every fri").Due);
    }

    [Fact]
    public void ARepeatWithATimeKeepsTheTimeOnStartAndDue()
    {
        QuickAddResult result = Parse("Standup every weekday 9:30am");
        Assert.Equal(new TaskDate(s_today, new TimeOnly(9, 30)), result.Due);
        Assert.Equal(result.Due, result.Start);
    }

    [Theory]
    [InlineData("every mon", 7)]
    [InlineData("every tue", 1)] // today is one of its days, even if the time has passed: so is a plain "5pm"
    [InlineData("every mon, thu", 3)]
    [InlineData("every weekend", 5)]
    [InlineData("every other fri", 4)]
    [InlineData("every day", 1)]
    [InlineData("every week", 1)]
    public void ARepeatWithATimeAndNoDateIsDueOnTheFirstOfItsDays(string phrase, int day)
    {
        TaskDate expected = new(new DateOnly(2026, 12, day), new TimeOnly(17, 0));
        foreach (string text in new[] { $"Standup {phrase} 5pm", $"Standup 5pm {phrase}" })
        {
            QuickAddResult result = Parse(text);
            Assert.Equal("Standup", result.Title);
            Assert.Equal(expected, result.Due);
            Assert.Equal(expected, result.Start);
        }
    }

    [Theory]
    [InlineData("tomorrow", 7)]
    [InlineData("dec 7", 7)]
    [InlineData("dec 9", 14)]
    public void ATypedDateMovesToTheNextOfTheRepeatsDaysWithOrWithoutATime(string date, int day)
    {
        Assert.Equal(Day(12, day), Parse($"Standup every mon {date}").Due);
        Assert.Equal(new TaskDate(new DateOnly(2026, 12, day), new TimeOnly(17, 0)), Parse($"Standup every mon {date} 5pm").Due);
    }

    [Fact]
    public void ATypedStartDateStaysWhenTheDueDateMovesToARepeatDay()
    {
        QuickAddResult result = Parse("Standup {dec 2} every mon 5pm");
        Assert.Equal(Day(12, 2), result.Start);
        Assert.Equal(new TaskDate(new DateOnly(2026, 12, 7), new TimeOnly(17, 0)), result.Due);
    }

    [Fact]
    public void EveryWithAnExclamationMarkIsJustWords()
    {
        QuickAddResult result = Parse("Haircut every! 4 weeks"); // once counted from completion
        Assert.Equal(("Haircut every! 4 weeks", null), (result.Title, result.RecurrenceRule));
    }

    [Fact]
    public void AnExplicitStartDate()
    {
        QuickAddResult result = Parse("Taxes {dec 10} dec 31");
        Assert.Equal("Taxes", result.Title);
        Assert.Equal(Day(12, 10), result.Start);
        Assert.Equal(Day(12, 31), result.Due);
    }

    [Fact]
    public void ListNamesCanSpanWordsAndTheLongestWins()
    {
        Assert.Equal("Home Projects", Parse("Fix shelf #home projects").List);
        Assert.Equal("Fix shelf", Parse("Fix shelf #home projects").Title);
        Assert.Equal("Homelab", Parse("Patch router #homelab").List);

        QuickAddResult unknown = Parse("Fix #nothing");
        Assert.Null(unknown.List);
        Assert.Equal("Fix #nothing", unknown.Title);
    }

    [Fact]
    public void CategoriesWithPercentOrAtAndPriorities()
    {
        QuickAddResult result = Parse("Groceries %Errands @Household %errands p4");
        Assert.Equal(["Errands", "Household"], result.Categories);
        Assert.Equal(1, result.Priority); // p4: high, RFC 5545 PRIORITY 1

        // The picker's numbers: p3 medium, p2 low, p1 none (and it's still a token, not title text).
        Assert.Equal(5, Parse("Soon p3").Priority);
        Assert.Equal(9, Parse("Someday p2").Priority);
        QuickAddResult none = Parse("Whenever p1");
        Assert.Null(none.Priority);
        Assert.Equal("Whenever", none.Title);
    }

    [Fact]
    public void ThePreviewSaysWhatWasUnderstood()
    {
        QuickAddResult result = Parse("Pay water bill fri 5pm every month #Inbox %Errands p4");
        Assert.Equal("Due Fri, Dec 4, 5:00 PM · Every month · %Errands · High priority",
            QuickAdd.Describe(result, s_today, CultureInfo.GetCultureInfo("en-US")).Replace(' ', ' '));
    }

    [Fact]
    public void ANewTaskFromQuickAddHasTheFields()
    {
        QuickAddResult result = Parse("Standup every weekday 9:30am %Work p4");
        string ics = TaskEdits.NewTask("new@norn.invalid", result, "America/New_York", new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(-5)));
        TaskFields fields = IcsItemParser.Parse(ics).Task!;

        Assert.Equal("Standup", fields.Summary);
        Assert.Equal("2026-12-01T09:30:00", fields.Due!.Value);
        Assert.Equal("America/New_York", fields.Due.TzId);
        Assert.Equal(fields.Due, fields.Start);
        Assert.Equal("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR", fields.RecurrenceRule);
        Assert.Equal(["Work"], fields.Categories);
        Assert.Equal(1, fields.Priority);
        Assert.Contains("BEGIN:VTIMEZONE", ics, StringComparison.Ordinal);
    }

    // ---- Reminders (!) ----

    [Theory]
    [InlineData("!", 0L)]
    [InlineData("!30m", -1800L)]
    [InlineData("!30min", -1800L)]
    [InlineData("!2h", -7200L)]
    [InlineData("!1hr", -3600L)]
    [InlineData("!1d", -86400L)]
    [InlineData("!2days", -172800L)]
    [InlineData("!1w", -604800L)]
    public void ARelativeReminder(string token, long offset)
    {
        QuickAddResult result = Parse($"Pay water bill fri {token}");
        Assert.Equal("Pay water bill", result.Title);
        Assert.Equal([new QuickReminder(offset, null)], result.Reminders);
    }

    [Theory]
    [InlineData("!5pm", 17, 0)]
    [InlineData("!9:30am", 9, 30)]
    [InlineData("!17:00", 17, 0)]
    public void AReminderAtATime(string token, int hour, int minute) =>
        Assert.Equal([new QuickReminder(null, new TimeOnly(hour, minute))], Parse($"Call mom {token}").Reminders);

    [Theory]
    [InlineData("Ship it !!")]
    [InlineData("Count to !5")]
    [InlineData("Wow !great")]
    [InlineData("\"!30m\" is literal")]
    [InlineData("Too long !1000m")]
    public void OtherExclamationsStayInTheTitle(string text)
    {
        QuickAddResult result = Parse(text);
        Assert.Empty(result.Reminders);
        Assert.Equal(text.Replace("\"", "", StringComparison.Ordinal), result.Title);
    }

    [Fact]
    public void SeveralRemindersEachOnce()
    {
        Assert.Equal([new QuickReminder(-86400, null), new QuickReminder(0, null)], Parse("Taxes dec 5 !1d ! !1d").Reminders);
    }

    [Fact]
    public void ThePreviewDescribesReminders()
    {
        CultureInfo us = CultureInfo.GetCultureInfo("en-US");
        Assert.Equal("Due Fri, Dec 4 · Reminder 30 minutes before due · Reminder at 5:00 PM",
            QuickAdd.Describe(Parse("Pay fri !30m !5pm"), s_today, us).Replace(' ', ' ')); // ICU: narrow space before PM
        Assert.Equal("Starts Fri, Dec 4 · Reminder at start time", QuickAdd.Describe(Parse("Pay {fri} !"), s_today, us));
        Assert.Equal("Reminder needs a date", QuickAdd.Describe(Parse("Pay !30m"), s_today, us));
    }

    [Fact]
    public void ANewTaskGetsItsReminders()
    {
        DateTimeOffset now = new(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(-5));
        string ics = TaskEdits.NewTask("new@norn.invalid", Parse("Pay water bill fri !30m !5pm"), "America/New_York", now);

        Assert.Equal(
            [new TaskAlarm("END", -1800, null, "DISPLAY"), new TaskAlarm(null, null, "2026-12-04T22:00:00Z", "DISPLAY")],
            IcsItemParser.Parse(ics).Task!.Alarms);
        Assert.Contains("DESCRIPTION:Pay water bill", ics, StringComparison.Ordinal);
    }

    [Fact]
    public void ANewTaskWithNoDateKeepsOnlyATimeReminder()
    {
        DateTimeOffset now = new(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(-5));
        string ics = TaskEdits.NewTask("new@norn.invalid", Parse("Call mom !30m !5pm"), "America/New_York", now);

        // !30m has nothing to be before; !5pm is today.
        Assert.Equal([new TaskAlarm(null, null, "2026-12-01T22:00:00Z", "DISPLAY")], IcsItemParser.Parse(ics).Task!.Alarms);
    }

    [Fact]
    public void AStartOnlyTaskRemindsRelativeToItsStart()
    {
        string ics = TaskEdits.NewTask("new@norn.invalid", Parse("Review {fri 9am} !15m"), "America/New_York", s_now);
        Assert.Equal([new TaskAlarm("START", -900, null, "DISPLAY")], IcsItemParser.Parse(ics).Task!.Alarms);
    }
}
