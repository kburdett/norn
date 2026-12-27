using System.Diagnostics;
using Norn.Core.Ics;

namespace Norn.Core.Tests.Ics;

/// <summary>
/// Recurring completion must match Tasks.org. Each "golden" case starts from a task as
/// it was before it was completed in Tasks.org (<c>tests/corpus/round-1/01-created.ics</c>) and
/// checks Norn ends up where Tasks.org did (<c>round-1/02-tasksorg.ics</c>, and
/// <c>round-2/04-tasksorg-EFcomplete.ics</c> for the end of a series).
/// </summary>
public class TaskRecurrenceTests
{
    /// <summary>When round 1 was completed on the phone: Nov 27, 3 pm in New York.</summary>
    private static readonly DateTimeOffset s_roundOne = new(2026, 11, 27, 15, 0, 14, TimeSpan.FromHours(-5));

    private static readonly TimeZoneInfo s_newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static string Task(params string[] lines) =>
        TestIcs.Todo("t@norn.invalid", "Test", ["STATUS:NEEDS-ACTION", .. lines]);

    /// <summary>The value of a property line, e.g. <c>DUE;VALUE=DATE:20261207</c>, or null.</summary>
    private static string? Line(string ics, string name) =>
        ics.Split("\r\n").FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.Ordinal) || l.StartsWith(name + ";", StringComparison.Ordinal));

    private static bool IsFlagged(string ics) => IcsItemParser.Parse(ics).Task!.SeriesCompletedEarly;

    private static TaskCompletion Complete(string ics, DateTimeOffset? when = null) => TaskEdits.Complete(ics, when ?? s_roundOne);

    /// <summary>Another app's rule can match nothing; trying every second until the year 9999 would hang the sync that read it.</summary>
    [Theory]
    [InlineData("SECONDLY")]
    [InlineData("MINUTELY")]
    [InlineData("HOURLY")]
    [InlineData("DAILY")]
    public void ARuleThatMatchesNothingIsGivenUpOn(string frequency)
    {
        string rule = $"RRULE:FREQ={frequency};BYMONTH=2;BYMONTHDAY=30";
        long started = Stopwatch.GetTimestamp();

        Assert.False(IsFlagged(TestIcs.Todo("t@norn.invalid", "Test", "STATUS:COMPLETED", "DUE:20261130T090000Z", rule)));
        Assert.Equal(CompletionOutcome.SeriesCompleted, Complete(Task("DUE:20261130T090000Z", rule)).Outcome);

        Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(20)); // a fraction of one, really
    }

    [Theory]
    [InlineData("YEARLY", "20320229T230000Z")]
    [InlineData("DAILY", "20320229T230000Z")]
    [InlineData("HOURLY", "20320229T000000Z")]
    public void ARuleThatSkipsYearsIsNotGivenUpOn(string frequency, string next) =>
        Assert.Equal("DUE:" + next, Line(Complete(Task("DUE:20280229T230000Z", $"RRULE:FREQ={frequency};BYMONTH=2;BYMONTHDAY=29")).Ics, "DUE"));

    [Fact]
    public void CaseAWeeklyAdvancesOneWeekAndStaysOpen()
    {
        TaskCompletion done = Complete(Task("DTSTART;VALUE=DATE:20261130", "DUE;VALUE=DATE:20261130", "RRULE:FREQ=WEEKLY", "X-NORN-TEST:keep-me"));

        Assert.Equal(CompletionOutcome.Advanced, done.Outcome);
        Assert.Equal("DTSTART;VALUE=DATE:20261207", Line(done.Ics, "DTSTART"));
        Assert.Equal("DUE;VALUE=DATE:20261207", Line(done.Ics, "DUE"));
        Assert.Equal("STATUS:NEEDS-ACTION", Line(done.Ics, "STATUS"));
        Assert.Equal("RRULE:FREQ=WEEKLY", Line(done.Ics, "RRULE"));
        Assert.Null(Line(done.Ics, "COMPLETED"));
        Assert.Null(Line(done.Ics, "PERCENT-COMPLETE"));
        Assert.Equal("X-NORN-TEST:keep-me", Line(done.Ics, "X-NORN-TEST"));
        Assert.Equal("SEQUENCE:1", Line(done.Ics, "SEQUENCE"));
    }

    [Fact]
    public void AdvancingTakesATaskOutOfFocusButFinishingItDoesNot()
    {
        string task = Task("DUE;VALUE=DATE:20261130", "CATEGORIES:Garden", "CATEGORIES:focus", "RRULE:FREQ=WEEKLY");
        Assert.Equal("CATEGORIES:Garden", Line(Complete(task).Ics, "CATEGORIES"));
        Assert.Null(Line(Complete(Task("DUE;VALUE=DATE:20261130", "CATEGORIES:Focus", "RRULE:FREQ=WEEKLY")).Ics, "CATEGORIES"));
        Assert.Equal("CATEGORIES:Focus", Line(Complete(Task("DUE;VALUE=DATE:20261130", "CATEGORIES:Focus")).Ics, "CATEGORIES"));
    }

    [Fact]
    public void CaseBAnOlderVersionsMarkerIsIgnoredButKept()
    {
        TaskCompletion done = Complete(Task("DTSTART;VALUE=DATE:20261128", "DUE;VALUE=DATE:20261128", "RRULE:FREQ=DAILY;INTERVAL=3",
            $"{TaskRecurrence.RepeatFromProperty}:COMPLETION"));

        // Completed Nov 27 (a day early): three days from the due date, as in other apps.
        Assert.Equal("DTSTART;VALUE=DATE:20261201", Line(done.Ics, "DTSTART"));
        Assert.Equal("DUE;VALUE=DATE:20261201", Line(done.Ics, "DUE"));
        Assert.Equal($"{TaskRecurrence.RepeatFromProperty}:COMPLETION", Line(done.Ics, TaskRecurrence.RepeatFromProperty));
    }

    [Fact]
    public void CaseBWithoutTheMarkerCountsFromTheDueDate()
    {
        TaskCompletion done = Complete(Task("DTSTART;VALUE=DATE:20261128", "DUE;VALUE=DATE:20261128", "RRULE:FREQ=DAILY;INTERVAL=3"));
        Assert.Equal("DUE;VALUE=DATE:20261201", Line(done.Ics, "DUE"));
    }

    [Fact]
    public void CaseCSecondTuesdayMonthlyInATimeZone()
    {
        TaskCompletion done = Complete(Task("DTSTART;TZID=America/New_York:20261208T130000", "DUE;TZID=America/New_York:20261208T130000",
            "RRULE:FREQ=MONTHLY;BYDAY=2TU"));

        // Tasks.org wrote DUE as 13:00:01 (its "has a time" marker); Norn keeps seconds as written.
        Assert.Equal("DTSTART;TZID=America/New_York:20270112T130000", Line(done.Ics, "DTSTART"));
        Assert.Equal("DUE;TZID=America/New_York:20270112T130000", Line(done.Ics, "DUE"));
    }

    [Fact]
    public void CaseCKeepsTasksOrgSeconds()
    {
        // Tasks.org's own output from C, completed again.
        TaskCompletion done = Complete(Task("DTSTART;TZID=America/New_York:20270112T130000", "DUE;TZID=America/New_York:20270112T130001",
            "RRULE:FREQ=MONTHLY;BYDAY=2TU"));

        Assert.Equal("DTSTART;TZID=America/New_York:20270209T130000", Line(done.Ics, "DTSTART"));
        Assert.Equal("DUE;TZID=America/New_York:20270209T130001", Line(done.Ics, "DUE"));
    }

    [Fact]
    public void CaseDStartKeepsItsDistanceFromDue()
    {
        TaskCompletion done = Complete(Task("DTSTART;VALUE=DATE:20261201", "DUE;VALUE=DATE:20261204", "RRULE:FREQ=WEEKLY"));

        Assert.Equal("DTSTART;VALUE=DATE:20261208", Line(done.Ics, "DTSTART"));
        Assert.Equal("DUE;VALUE=DATE:20261211", Line(done.Ics, "DUE"));
    }

    [Fact]
    public void CaseECountIsDecrementedThenTheLastOccurrenceCompletesTheSeries()
    {
        TaskCompletion first = Complete(Task("DTSTART;VALUE=DATE:20261128", "DUE;VALUE=DATE:20261128", "RRULE:FREQ=DAILY;COUNT=3"));
        Assert.Equal(CompletionOutcome.Advanced, first.Outcome);
        Assert.Equal("DUE;VALUE=DATE:20261129", Line(first.Ics, "DUE"));
        Assert.Equal("RRULE:FREQ=DAILY;COUNT=2", Line(first.Ics, "RRULE"));

        TaskCompletion second = Complete(first.Ics);
        Assert.Equal(CompletionOutcome.Advanced, second.Outcome);
        Assert.Equal("DUE;VALUE=DATE:20261130", Line(second.Ics, "DUE"));
        Assert.Equal("RRULE:FREQ=DAILY;COUNT=1", Line(second.Ics, "RRULE"));

        // Round 2: dates and COUNT=1 stay; the series is completed.
        TaskCompletion last = Complete(second.Ics);
        Assert.Equal(CompletionOutcome.SeriesCompleted, last.Outcome);
        Assert.Equal("DTSTART;VALUE=DATE:20261130", Line(last.Ics, "DTSTART"));
        Assert.Equal("DUE;VALUE=DATE:20261130", Line(last.Ics, "DUE"));
        Assert.Equal("RRULE:FREQ=DAILY;COUNT=1", Line(last.Ics, "RRULE"));
        Assert.Equal("STATUS:COMPLETED", Line(last.Ics, "STATUS"));
        Assert.Equal("PERCENT-COMPLETE:100", Line(last.Ics, "PERCENT-COMPLETE"));
        Assert.NotNull(Line(last.Ics, "COMPLETED"));
    }

    [Fact]
    public void CaseFUntilNeverChangesAndTheLastOccurrenceCompletesTheSeries()
    {
        string ics = Task("DTSTART;VALUE=DATE:20261129", "DUE;VALUE=DATE:20261129", "RRULE:FREQ=WEEKLY;UNTIL=20261231");
        string[] expected = ["20261206", "20261213", "20261220", "20261227"];
        foreach (string day in expected)
        {
            TaskCompletion step = Complete(ics);
            Assert.Equal(CompletionOutcome.Advanced, step.Outcome);
            Assert.Equal($"DUE;VALUE=DATE:{day}", Line(step.Ics, "DUE"));
            Assert.Equal("RRULE:FREQ=WEEKLY;UNTIL=20261231", Line(step.Ics, "RRULE"));
            ics = step.Ics;
        }

        TaskCompletion last = Complete(ics);
        Assert.Equal(CompletionOutcome.SeriesCompleted, last.Outcome);
        Assert.Equal("DUE;VALUE=DATE:20261227", Line(last.Ics, "DUE"));
        Assert.Equal("RRULE:FREQ=WEEKLY;UNTIL=20261231", Line(last.Ics, "RRULE"));
        Assert.Equal("STATUS:COMPLETED", Line(last.Ics, "STATUS"));
    }

    [Fact]
    public void CaseITimedWeeklyKeepsItsReminder()
    {
        TaskCompletion done = Complete(Task("DTSTART;TZID=America/New_York:20261202T090000", "DUE;TZID=America/New_York:20261202T090000",
            "RRULE:FREQ=WEEKLY", "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:Reminder", "TRIGGER;RELATED=END:-PT30M", "END:VALARM"));

        Assert.Equal("DUE;TZID=America/New_York:20261209T090000", Line(done.Ics, "DUE"));
        Assert.Equal("TRIGGER;RELATED=END:-PT30M", Line(done.Ics, "TRIGGER"));
    }

    [Fact]
    public void TimedAcrossDaylightSavingKeepsTheLocalTime()
    {
        // Nov 1, 2026 is the end of daylight saving in New York.
        TaskCompletion done = Complete(Task("DUE;TZID=America/New_York:20261029T090000", "RRULE:FREQ=WEEKLY"),
            new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.FromHours(-4)));
        Assert.Equal("DUE;TZID=America/New_York:20261105T090000", Line(done.Ics, "DUE"));
    }

    /// <summary>Completed on Friday, Nov 27, at 3 pm in New York.</summary>
    [Theory]
    [InlineData("DUE;VALUE=DATE:20261120", "FREQ=DAILY", "DUE;VALUE=DATE:20261127")] // today is a date like any other
    [InlineData("DUE;VALUE=DATE:20261126", "FREQ=DAILY", "DUE;VALUE=DATE:20261127")]
    [InlineData("DUE;VALUE=DATE:20261127", "FREQ=DAILY", "DUE;VALUE=DATE:20261128")]
    [InlineData("DUE;VALUE=DATE:20261019", "FREQ=WEEKLY", "DUE;VALUE=DATE:20261130")] // still on Mondays
    [InlineData("DUE;VALUE=DATE:20261007", "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE", "DUE;VALUE=DATE:20261130")] // and in the same weeks
    [InlineData("DUE;VALUE=DATE:20260131", "FREQ=MONTHLY", "DUE;VALUE=DATE:20261231")] // months without a 31st don't move it
    [InlineData("DUE;VALUE=DATE:20190101", "FREQ=DAILY", "DUE;VALUE=DATE:20261127")]
    [InlineData("DUE;TZID=America/New_York:20261120T090000", "FREQ=DAILY", "DUE;TZID=America/New_York:20261127T090000")] // earlier today
    [InlineData("DUE:20261120T090000", "FREQ=DAILY", "DUE:20261127T090000")]
    [InlineData("DUE:20261120T030000Z", "FREQ=DAILY", "DUE:20261128T030000Z")] // the 27th's was at 10 pm yesterday, here
    [InlineData("DUE;TZID=Asia/Tokyo:20261120T090000", "FREQ=DAILY", "DUE;TZID=Asia/Tokyo:20261128T090000")]
    public void AnOverdueTaskSkipsDatesAlreadyPast(string due, string rule, string expected)
    {
        TaskCompletion done = Complete(Task(due, "RRULE:" + rule));
        Assert.Equal(CompletionOutcome.Advanced, done.Outcome);
        Assert.Equal(expected, Line(done.Ics, "DUE"));
        Assert.Equal("RRULE:" + rule, Line(done.Ics, "RRULE"));
    }

    /// <summary>The result is what completing each date in turn leaves (on that day), so the series ends when it would have.</summary>
    [Theory]
    [InlineData("FREQ=DAILY;COUNT=10")]
    [InlineData("FREQ=WEEKLY;COUNT=3")]
    [InlineData("FREQ=DAILY;UNTIL=20261130")]
    [InlineData("FREQ=DAILY;COUNT=9", "EXDATE;VALUE=DATE:20261122,20261125")]
    [InlineData("FREQ=WEEKLY;BYDAY=MO;COUNT=4")] // due on a Friday, which isn't one of its days
    public void SkippedDatesCountAsIfEachWasCompleted(string rule, string? extra = null)
    {
        string[] lines = ["DTSTART;VALUE=DATE:20261118", "DUE;VALUE=DATE:20261120", "RRULE:" + rule, .. extra is null ? Array.Empty<string>() : [extra]];
        string inTurn = Task(lines);
        while (string.CompareOrdinal(Line(inTurn, "DUE"), "DUE;VALUE=DATE:20261127") < 0)
            inTurn = Complete(inTurn, new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero)).Ics;

        string atOnce = Complete(Task(lines)).Ics;
        Assert.Equal((Line(inTurn, "DTSTART"), Line(inTurn, "DUE"), Line(inTurn, "RRULE")),
            (Line(atOnce, "DTSTART"), Line(atOnce, "DUE"), Line(atOnce, "RRULE")));
    }

    [Theory]
    [InlineData("FREQ=DAILY;COUNT=4", "FREQ=DAILY;COUNT=1")]
    [InlineData("FREQ=DAILY;UNTIL=20261123", "FREQ=DAILY;UNTIL=20261123")]
    public void ASeriesWhoseDatesHaveAllPassedIsCompletedOnItsLast(string rule, string left)
    {
        TaskCompletion done = Complete(Task("DUE;VALUE=DATE:20261120", "RRULE:" + rule));
        Assert.Equal(CompletionOutcome.SeriesCompleted, done.Outcome);
        Assert.Equal(("DUE;VALUE=DATE:20261123", "RRULE:" + left, "STATUS:COMPLETED"),
            (Line(done.Ics, "DUE"), Line(done.Ics, "RRULE"), Line(done.Ics, "STATUS")));
        Assert.False(IsFlagged(done.Ics));
    }

    [Theory]
    [InlineData("FREQ=WEEKLY", "20261127")]
    [InlineData("FREQ=WEEKLY;UNTIL=20261115", "20261113")] // none left: it stays open on the last
    public void RepairSkipsDatesAlreadyPastToo(string rule, string due)
    {
        string early = Task("DUE;VALUE=DATE:20261106", "RRULE:" + rule).Replace("STATUS:NEEDS-ACTION", "STATUS:COMPLETED", StringComparison.Ordinal);
        Assert.True(IsFlagged(early));
        string repaired = TaskEdits.RepairEarlyCompletion(early, s_roundOne);
        Assert.Equal(("DUE;VALUE=DATE:" + due, "STATUS:NEEDS-ACTION"), (Line(repaired, "DUE"), Line(repaired, "STATUS")));
    }

    [Fact]
    public void TheLastWeekdayOfTheMonthAdvancesToTheNextMonths()
    {
        string task = Task("DUE;VALUE=DATE:20261130", "RRULE:FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1");
        string december = Complete(task).Ics;
        Assert.Equal("DUE;VALUE=DATE:20261231", Line(december, "DUE")); // a Thursday
        Assert.Equal("DUE;VALUE=DATE:20270129", Line(Complete(december).Ics, "DUE")); // a Friday; the 31st is a Sunday
    }

    [Fact]
    public void CompletingASeriesLeavesItsChangedOccurrencesAlone()
    {
        string task = Task("DTSTART;VALUE=DATE:20261130", "DUE;VALUE=DATE:20261130", "RRULE:FREQ=WEEKLY")
            .Replace("END:VCALENDAR", string.Join("\r\n", "BEGIN:VTODO", "UID:t@norn.invalid", "DTSTAMP:20261127T200000Z",
                "RECURRENCE-ID;VALUE=DATE:20261214", "SUMMARY:Moved one", "DUE;VALUE=DATE:20261215", "END:VTODO", "END:VCALENDAR"), StringComparison.Ordinal);

        TaskCompletion done = Complete(task);

        Assert.Equal(CompletionOutcome.Advanced, done.Outcome);
        Assert.Equal("2026-12-07", IcsItemParser.Parse(done.Ics).Task!.Due!.Value);
        Assert.Contains("RECURRENCE-ID;VALUE=DATE:20261214", done.Ics, StringComparison.Ordinal);
        Assert.Contains("SUMMARY:Moved one", done.Ics, StringComparison.Ordinal);
        Assert.Contains("DUE;VALUE=DATE:20261215", done.Ics, StringComparison.Ordinal);
        Assert.DoesNotContain("COMPLETED:", done.Ics, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutADueDateTheStartDateIsTheAnchor()
    {
        TaskCompletion done = Complete(Task("DTSTART;VALUE=DATE:20261130", "RRULE:FREQ=WEEKLY"));
        Assert.Equal("DTSTART;VALUE=DATE:20261207", Line(done.Ics, "DTSTART"));
        Assert.Null(Line(done.Ics, "DUE"));
    }

    [Fact]
    public void ExcludedDatesAreSkipped()
    {
        TaskCompletion done = Complete(Task("DTSTART;VALUE=DATE:20261130", "DUE;VALUE=DATE:20261130", "RRULE:FREQ=WEEKLY", "EXDATE;VALUE=DATE:20261207"));
        Assert.Equal("DUE;VALUE=DATE:20261214", Line(done.Ics, "DUE"));
    }

    [Fact]
    public void ExcludedDatesFollowTheStartWhenItDiffersFromDue()
    {
        // EXDATE names the instance by its DTSTART (Dec 8), whose due date is Dec 11.
        TaskCompletion done = Complete(Task("DTSTART;VALUE=DATE:20261201", "DUE;VALUE=DATE:20261204", "RRULE:FREQ=WEEKLY", "EXDATE;VALUE=DATE:20261208"));
        Assert.Equal("DTSTART;VALUE=DATE:20261215", Line(done.Ics, "DTSTART"));
        Assert.Equal("DUE;VALUE=DATE:20261218", Line(done.Ics, "DUE"));
    }

    [Fact]
    public void RecurringWithoutAnyDateCompletesLikeAOneOff()
    {
        TaskCompletion done = Complete(Task("RRULE:FREQ=WEEKLY"));
        Assert.Equal(CompletionOutcome.SeriesCompleted, done.Outcome);
        Assert.Equal("STATUS:COMPLETED", Line(done.Ics, "STATUS"));
    }

    [Fact]
    public void CaseJOneOffTaskIsCompleted()
    {
        TaskCompletion done = Complete(Task("DUE;VALUE=DATE:20261203"));
        Assert.Equal(CompletionOutcome.Completed, done.Outcome);
        Assert.Equal("STATUS:COMPLETED", Line(done.Ics, "STATUS"));
        Assert.Equal("DUE;VALUE=DATE:20261203", Line(done.Ics, "DUE"));
    }

    [Fact]
    public void CompleteForeverEndsTheRuleAtTheCurrentOccurrence()
    {
        string ics = TaskEdits.CompleteForever(Task("DTSTART;VALUE=DATE:20261128", "DUE;VALUE=DATE:20261130", "RRULE:FREQ=DAILY;COUNT=5"), s_roundOne);

        Assert.Equal("RRULE:FREQ=DAILY;UNTIL=20261130", Line(ics, "RRULE"));
        Assert.Equal("DUE;VALUE=DATE:20261130", Line(ics, "DUE"));
        Assert.Equal("STATUS:COMPLETED", Line(ics, "STATUS"));
        Assert.False(IsFlagged(ics));
    }

    [Fact]
    public void CompleteForeverOnATimedTaskUsesUtcUntil()
    {
        string ics = TaskEdits.CompleteForever(Task("DUE;TZID=America/New_York:20261208T130000", "RRULE:FREQ=MONTHLY;BYDAY=2TU"), s_roundOne);
        Assert.Equal("RRULE:FREQ=MONTHLY;UNTIL=20261208T180000Z;BYDAY=2TU", Line(ics, "RRULE"));
    }

    [Fact]
    public void CaseKThunderbirdCompletionIsASeriesCompletedEarly()
    {
        // Task K after Thunderbird ticked it off (round-1/03-thunderbird.ics): no dates moved.
        string thunderbird = Task("DTSTART;TZID=America/New_York:20261208T130000", "DUE;TZID=America/New_York:20261208T130000",
            "RRULE:FREQ=MONTHLY;BYDAY=2TU", "COMPLETED:20261127T201500Z", "PERCENT-COMPLETE:100", "X-MOZ-GENERATION:1")
            .Replace("STATUS:NEEDS-ACTION", "STATUS:COMPLETED", StringComparison.Ordinal);

        Assert.True(IsFlagged(thunderbird));

        string repaired = TaskEdits.RepairEarlyCompletion(thunderbird, s_roundOne);
        Assert.Equal("DUE;TZID=America/New_York:20270112T130000", Line(repaired, "DUE"));
        Assert.Equal("STATUS:NEEDS-ACTION", Line(repaired, "STATUS"));
        Assert.Null(Line(repaired, "COMPLETED"));
        Assert.Null(Line(repaired, "PERCENT-COMPLETE"));
        Assert.False(IsFlagged(repaired));
    }

    [Fact]
    public void ACompletedSeriesWithNothingLeftIsNotEarly()
    {
        string finished = Task("DUE;VALUE=DATE:20261227", "RRULE:FREQ=WEEKLY;UNTIL=20261231")
            .Replace("STATUS:NEEDS-ACTION", "STATUS:COMPLETED", StringComparison.Ordinal);
        Assert.False(IsFlagged(finished));
    }

    [Fact]
    public void ReopenClearsTheCompletion()
    {
        string completed = TaskEdits.Complete(Task("DUE;VALUE=DATE:20261203"), s_roundOne).Ics;
        string reopened = TaskEdits.Reopen(completed, s_roundOne);

        Assert.Equal("STATUS:NEEDS-ACTION", Line(reopened, "STATUS"));
        Assert.Null(Line(reopened, "COMPLETED"));
        Assert.Null(Line(reopened, "PERCENT-COMPLETE"));
    }
}
