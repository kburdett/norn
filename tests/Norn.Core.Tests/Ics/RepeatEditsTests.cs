using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Ics;

/// <summary>Setting, changing and removing a task's repeat rule.</summary>
public class RepeatEditsTests
{
    private const string Zone = "America/New_York";
    private static readonly DateTimeOffset s_now = new(2026, 12, 2, 9, 0, 0, TimeSpan.FromHours(-5));
    private static readonly DateOnly s_today = new(2026, 12, 2);
    private static readonly TimeZoneInfo s_newYork = TimeZoneInfo.FindSystemTimeZoneById(Zone);
    private static readonly RepeatRule s_weekly = new(RepeatUnit.Week);

    private static string Task(params string[] lines) => TestIcs.Todo("t@norn.invalid", "Test", ["STATUS:NEEDS-ACTION", "X-TASKS-ORG:keep", .. lines]);

    private static string? Line(string ics, string name) =>
        ics.Split("\r\n").FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.Ordinal) || l.StartsWith(name + ";", StringComparison.Ordinal));

    private static string Set(string ics, RepeatRule? rule, bool afterCompletion = false) =>
        TaskEdits.SetRepeat(ics, rule, afterCompletion, s_today, Zone, s_now);

    [Fact]
    public void ATaskWithNoDateIsDueOnTheRulesFirstDay()
    {
        string set = Set(Task(), s_weekly with { Weekdays = [DayOfWeek.Friday] });
        Assert.Equal("RRULE:FREQ=WEEKLY;BYDAY=FR", Line(set, "RRULE"));
        Assert.Equal("DUE;VALUE=DATE:20261204", Line(set, "DUE"));
        Assert.Equal("DTSTART;VALUE=DATE:20261204", Line(set, "DTSTART"));
        Assert.Equal("X-TASKS-ORG:keep", Line(set, "X-TASKS-ORG"));
        Assert.Equal("SEQUENCE:1", Line(set, "SEQUENCE"));
    }

    [Fact]
    public void ADueDateGivesTheStartItsZoneAndSeconds()
    {
        string set = Set(Task("DUE;TZID=Europe/Paris:20261204T170001"), s_weekly);
        Assert.Equal("DTSTART;TZID=Europe/Paris:20261204T170001", Line(set, "DTSTART"));
        Assert.Equal("DUE;TZID=Europe/Paris:20261204T170001", Line(set, "DUE"));
    }

    [Fact]
    public void DatesItHasStay()
    {
        string set = Set(Task("DTSTART;VALUE=DATE:20261201", "DUE;VALUE=DATE:20261204"), s_weekly with { Weekdays = [DayOfWeek.Monday] });
        Assert.Equal("DTSTART;VALUE=DATE:20261201", Line(set, "DTSTART"));
        Assert.Equal("DUE;VALUE=DATE:20261204", Line(set, "DUE"));
        Assert.Null(Line(Set(Task("DTSTART;VALUE=DATE:20261201"), s_weekly), "DUE")); // repeats by its start
    }

    [Theory]
    [InlineData("DUE;VALUE=DATE:20261204", "UNTIL=20261231")]
    [InlineData("DUE:20261204T200000", "UNTIL=20261231T235959")]
    [InlineData("DUE;TZID=America/New_York:20261204T200000", "UNTIL=20270101T045959Z")]
    public void TheEndIsWrittenAsTheDatesAre(string due, string until)
    {
        string set = Set(Task(due), s_weekly with { Until = new DateOnly(2026, 12, 31) });
        Assert.Equal("RRULE:FREQ=WEEKLY;" + until, Line(set, "RRULE"));
        Assert.Equal(new DateOnly(2026, 12, 31), RepeatRule.Parse(IcsItemParser.Parse(set).Task!.RecurrenceRule, s_newYork)!.Until);
    }

    [Fact]
    public void AnEveningTaskIsStillDueOnItsLastDay()
    {
        // 8 pm on Dec 11 in New York is Dec 12 in UTC.
        string set = Set(Task("DUE;TZID=America/New_York:20261204T200000"), s_weekly with { Until = new DateOnly(2026, 12, 11) });
        TaskCompletion first = TaskEdits.Complete(set, s_now, s_newYork);
        Assert.Equal("DUE;TZID=America/New_York:20261211T200000", Line(first.Ics, "DUE"));
        Assert.Equal(CompletionOutcome.SeriesCompleted, TaskEdits.Complete(first.Ics, s_now, s_newYork).Outcome);
    }

    [Fact]
    public void TheEndKeepsItsDayWhenTheTimeIsRemovedOrAdded()
    {
        string timed = Set(Task("DUE;TZID=America/New_York:20261204T200000"), s_weekly with { Until = new DateOnly(2026, 12, 31) });
        string day = TaskEdits.SetDue(timed, new TaskDate(new DateOnly(2026, 12, 4)), Zone, s_now);
        Assert.Equal("RRULE:FREQ=WEEKLY;UNTIL=20261231", Line(day, "RRULE"));
        string again = TaskEdits.SetDue(day, new TaskDate(new DateOnly(2026, 12, 4), new TimeOnly(20, 0)), Zone, s_now);
        Assert.Equal("RRULE:FREQ=WEEKLY;UNTIL=20270101T045959Z", Line(again, "RRULE"));
    }

    [Fact]
    public void RepeatingFromCompletionIsMarkedOnceAndUnmarked()
    {
        string set = Set(Set(Task("DUE;VALUE=DATE:20261204"), s_weekly, afterCompletion: true), s_weekly, afterCompletion: true);
        Assert.Single(set.Split("\r\n"), l => l.StartsWith(TaskRecurrence.RepeatFromProperty, StringComparison.Ordinal));
        Assert.True(IcsItemParser.Parse(set).Task!.RepeatsFromCompletion);
        Assert.False(IcsItemParser.Parse(Set(set, s_weekly)).Task!.RepeatsFromCompletion);
    }

    [Fact]
    public void ChangingTheRuleKeepsSkippedDatesAndStoppingRemovesThem()
    {
        string task = Task("DTSTART;VALUE=DATE:20261204", "DUE;VALUE=DATE:20261204", "RRULE:FREQ=WEEKLY", "EXDATE;VALUE=DATE:20261211");
        string daily = Set(task, new RepeatRule(RepeatUnit.Day));
        Assert.Equal("RRULE:FREQ=DAILY", Line(daily, "RRULE"));
        Assert.NotNull(Line(daily, "EXDATE"));

        string stopped = Set(TaskEdits.SetRepeat(task, s_weekly, true, s_today, Zone, s_now), null);
        Assert.All(["RRULE", "EXDATE", TaskRecurrence.RepeatFromProperty], name => Assert.Null(Line(stopped, name)));
        Assert.Equal("DUE;VALUE=DATE:20261204", Line(stopped, "DUE"));
        Assert.Equal(CompletionOutcome.Completed, TaskEdits.Complete(stopped, s_now, s_newYork).Outcome);
    }

    [Fact]
    public void UpcomingDatesAreWhereCompletingItWouldGo()
    {
        DateOnly friday = new(2026, 12, 4);
        Assert.Equal([new(2026, 12, 7), new(2026, 12, 9), new(2026, 12, 14)],
            TaskRecurrence.Upcoming(s_weekly with { Weekdays = [DayOfWeek.Monday, DayOfWeek.Wednesday] }, friday, 3));
        Assert.Equal([new(2026, 12, 11)], TaskRecurrence.Upcoming(s_weekly with { Until = new DateOnly(2026, 12, 17) }, friday, 3));
        Assert.Equal([new(2026, 12, 11)], TaskRecurrence.Upcoming(s_weekly with { Count = 2 }, friday, 3));
        Assert.Equal([new(2027, 1, 31), new(2027, 3, 31)], TaskRecurrence.Upcoming(new RepeatRule(RepeatUnit.Month), new DateOnly(2026, 12, 31), 2));
    }

    [Fact]
    public void TheCountIncludesACurrentDateThatIsntOneOfTheRulesDays()
    {
        DateOnly friday = new(2026, 12, 4);
        RepeatRule mondays = s_weekly with { Weekdays = [DayOfWeek.Monday] };
        Assert.Equal([new(2026, 12, 7)], TaskRecurrence.Upcoming(mondays with { Count = 2 }, friday, 3));
        Assert.Empty(TaskRecurrence.Upcoming(mondays with { Count = 1 }, friday, 3));
    }

    [Fact]
    public void ARuleThatNeverComesRoundHasNoDates() =>
        // Every 12 months from February, on the 31st.
        Assert.Empty(TaskRecurrence.Upcoming(new RepeatRule(RepeatUnit.Month, 12) { MonthlyOn = new MonthlyDay(31) }, new DateOnly(2027, 2, 10), 3));
}
