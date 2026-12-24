using System.Globalization;
using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Ics;

/// <summary>Times in every kind of zone an item can use, read, edited and advanced.</summary>
public class ItemTimesTests
{
    private const string Local = "America/New_York";
    private static readonly TimeZoneInfo s_newYork = TimeZoneInfo.FindSystemTimeZoneById(Local);
    private static readonly DateTimeOffset s_now = new(2026, 12, 7, 21, 30, 0, TimeSpan.FromHours(-5));

    /// <summary>US Eastern time, under a name no zone database has.</summary>
    private static readonly string[] s_custom =
    [
        "BEGIN:VTIMEZONE", "TZID:Custom",
        "BEGIN:DAYLIGHT", "DTSTART:20070311T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0400", "END:DAYLIGHT",
        "BEGIN:STANDARD", "DTSTART:20071104T020000", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500", "END:STANDARD",
        "END:VTIMEZONE",
    ];

    private static string Task(string[] zone, params string[] lines) => TestIcs.Calendar([
        .. zone, "BEGIN:VTODO", "UID:t@norn.invalid", "DTSTAMP:20261127T200000Z", "SUMMARY:Test", .. lines, "END:VTODO"]);

    private static string Task(params string[] lines) => Task([], lines);

    /// <summary>A line of the task itself (a VTIMEZONE has DTSTART lines too).</summary>
    private static string? Line(string ics, string name) =>
        ics.Split("\r\n").SkipWhile(l => l != "BEGIN:VTODO")
            .FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.Ordinal) || l.StartsWith(name + ";", StringComparison.Ordinal));

    private static TaskFields Fields(string ics) => IcsItemParser.Parse(ics).Task!;

    private static string Complete(string ics, DateTimeOffset? now = null) => TaskEdits.Complete(ics, now ?? s_now, s_newYork).Ics;

    private static TaskDate Date(string day, string? time = null) =>
        new(DateOnly.Parse(day, CultureInfo.InvariantCulture), time is null ? null : TimeOnly.Parse(time, CultureInfo.InvariantCulture));

    // ---- Reading ----

    [Theory]
    [InlineData("20261208T180000", "2026-12-08T23:00:00Z")]
    [InlineData("20260708T180000", "2026-07-08T22:00:00Z")]
    [InlineData("20260308T015959", "2026-03-08T06:59:59Z")]
    [InlineData("20260308T023000", "2026-03-08T07:30:00Z")] // skipped
    [InlineData("20260308T030000", "2026-03-08T07:00:00Z")]
    [InlineData("20261101T013000", "2026-11-01T05:30:00Z")] // twice: the first
    [InlineData("20261101T020000", "2026-11-01T07:00:00Z")]
    [InlineData("20060708T180000", "2006-07-08T23:00:00Z")] // before the zone's first change
    public void AZoneOnlyTheItemDefinesIsUnderstoodAsAKnownOneWouldBe(string wall, string utc)
    {
        Assert.Equal(utc, Fields(Task(s_custom, "DUE;TZID=Custom:" + wall)).Due!.Utc);
        if (!wall.StartsWith("2006", StringComparison.Ordinal)) Assert.Equal(utc, Fields(Task($"DUE;TZID={Local}:{wall}")).Due!.Utc);
    }

    [Fact]
    public void AZoneWhoseRuleMatchesNothingIsNotUnderstood()
    {
        string[] zone =
        [
            "BEGIN:VTIMEZONE", "TZID:Custom",
            "BEGIN:STANDARD", "DTSTART:20250101T000000", "RRULE:FREQ=SECONDLY;BYMONTH=2;BYMONTHDAY=30",
            "TZOFFSETFROM:+0200", "TZOFFSETTO:+0100", "END:STANDARD",
            "END:VTIMEZONE",
        ];
        Assert.Null(Fields(Task(zone, "DUE;TZID=Custom:20260701T090000")).Due!.Utc);
    }

    [Fact]
    public void AZonesRulesCanEndInUtcOrBeAListOfDates()
    {
        string[] zone =
        [
            "BEGIN:VTIMEZONE", "TZID:Custom",
            "BEGIN:DAYLIGHT", "DTSTART:20250330T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU;UNTIL=20260329T010000Z",
            "TZOFFSETFROM:+0100", "TZOFFSETTO:+0200", "END:DAYLIGHT",
            "BEGIN:STANDARD", "DTSTART:20241027T030000", "RDATE:20251026T030000,20261025T030000", "TZOFFSETFROM:+0200", "TZOFFSETTO:+0100", "END:STANDARD",
            "END:VTIMEZONE",
        ];
        Assert.Equal("2026-07-01T07:00:00Z", Fields(Task(zone, "DUE;TZID=Custom:20260701T090000")).Due!.Utc); // the last change, at UNTIL itself
        Assert.Equal("2026-01-01T08:00:00Z", Fields(Task(zone, "DUE;TZID=Custom:20260101T090000")).Due!.Utc);
        Assert.Equal("2027-07-01T08:00:00Z", Fields(Task(zone, "DUE;TZID=Custom:20270701T090000")).Due!.Utc);
    }

    [Theory]
    [InlineData("DTSTART:20261208T180000Z", "DURATION:PT1H", "2026-12-08T19:00:00Z")]
    [InlineData("DTSTART;VALUE=DATE:20261208", "DURATION:P2D", "2026-12-10")]
    [InlineData("DTSTART;TZID=America/New_York:20261031T090000", "DURATION:P1D", "2026-11-01T09:00:00")] // a calendar day
    [InlineData("DTSTART:20261208T180000", "DURATION:PT90M", "2026-12-08T19:30:00")]
    [InlineData("DTSTART;TZID=Nowhere/Place:20261208T180000", "DURATION:PT1H", "2026-12-08T19:00:00")]
    public void AStartAndADurationGiveADueDate(string start, string duration, string due) =>
        Assert.Equal(due, Fields(Task(start, duration)).Due!.Value);

    [Fact]
    public void ADurationWithoutAStartGivesNoDueDate() => Assert.Null(Fields(Task("DURATION:PT1H")).Due);

    // ---- Editing ----

    [Fact]
    public void KeepingTheTimeKeepsSecondsWhateverTheZone()
    {
        // 9:00:01 in New York.
        Assert.Equal("DUE;TZID=Europe/Berlin:20261211T150001",
            Line(TaskEdits.SetDue(Task("DUE;TZID=Europe/Berlin:20261210T150001"), Date("2026-12-11", "09:00"), Local, s_now), "DUE"));
        Assert.Equal("DUE;TZID=America/New_York:20261211T090001",
            Line(TaskEdits.SetDue(Task("DUE:20261210T140001Z"), Date("2026-12-11", "09:00"), Local, s_now), "DUE"));
    }

    [Theory]
    [InlineData("Nowhere/Place", false)]
    [InlineData("Custom", true)]
    public void ATimeInAnUnknownZoneMovesToTheUsers(string tzId, bool defined)
    {
        string ics = TaskEdits.SetDue(Task(defined ? s_custom : [], $"DUE;TZID={tzId}:20261210T090000"), Date("2026-12-11", "10:00"), Local, s_now);
        Assert.Equal("DUE;TZID=America/New_York:20261211T100000", Line(ics, "DUE"));
        Assert.Contains("TZID:America/New_York", ics, StringComparison.Ordinal);
    }

    [Fact]
    public void EditingADateOfATaskWithADurationLeavesTheOtherAlone()
    {
        string task = Task("DTSTART;TZID=America/New_York:20261208T090000", "DURATION:PT1H");

        string moved = TaskEdits.SetStart(task, Date("2026-12-07", "09:00"), Local, s_now);
        Assert.Equal("DUE;TZID=America/New_York:20261208T100000", Line(moved, "DUE"));
        Assert.Null(Line(moved, "DURATION"));

        string cleared = TaskEdits.SetDue(task, null, Local, s_now);
        Assert.Null(Line(cleared, "DUE"));
        Assert.Null(Line(cleared, "DURATION"));
        Assert.Null(Fields(cleared).Due);

        string set = TaskEdits.SetDue(task, Date("2026-12-09"), Local, s_now);
        Assert.Equal("DUE;VALUE=DATE:20261209", Line(set, "DUE"));
        Assert.Null(Line(set, "DURATION"));
    }

    // ---- Repeating ----

    [Theory]
    [InlineData(Local, "20260307T023000", "20260308T023000", "20260309T023000")]
    [InlineData("Europe/London", "20260328T010000", "20260329T010000", "20260330T010000")]
    [InlineData("America/Santiago", "20260905T000000", "20260906T000000", "20260907T000000")]
    public void ARepeatThatLandsOnASkippedTimeGoesOn(string zone, string first, string second, string third)
    {
        string once = Complete(Task($"DTSTART;TZID={zone}:{first}", $"DUE;TZID={zone}:{first}", "RRULE:FREQ=DAILY;COUNT=5"));
        Assert.Equal($"DUE;TZID={zone}:{second}", Line(once, "DUE"));

        string twice = Complete(once);
        Assert.Equal($"DUE;TZID={zone}:{third}", Line(twice, "DUE"));
        Assert.Equal($"DTSTART;TZID={zone}:{third}", Line(twice, "DTSTART"));
        Assert.Equal("RRULE:FREQ=DAILY;COUNT=3", Line(twice, "RRULE"));
    }

    [Fact]
    public void ARepeatEveryFewHoursAdvancesByHours() =>
        Assert.Equal("DUE;TZID=America/New_York:20261208T010000",
            Line(Complete(Task("DUE;TZID=America/New_York:20261207T210000", "RRULE:FREQ=HOURLY;INTERVAL=4")), "DUE"));

    [Theory]
    [InlineData("Nowhere/Place", false)]
    [InlineData("Custom", true)]
    public void ARepeatInAnUnknownZoneAdvances(string tzId, bool defined) =>
        Assert.Equal($"DUE;TZID={tzId}:20261208T210000",
            Line(Complete(Task(defined ? s_custom : [], $"DUE;TZID={tzId}:20261207T210000", "RRULE:FREQ=DAILY")), "DUE"));

    [Theory]
    [InlineData("DUE:20261208T020000Z", "DUE:20261209T020000Z")] // Dec 7, 9 pm in New York
    [InlineData("DUE;TZID=Asia/Tokyo:20261208T080000", "DUE;TZID=Asia/Tokyo:20261209T080000")] // Dec 7, 6 pm
    [InlineData("DUE;TZID=America/New_York:20261207T210000", "DUE;TZID=America/New_York:20261208T210000")]
    [InlineData("DUE;TZID=America/New_York:20261201T210000", "DUE;TZID=America/New_York:20261208T210000")] // done late
    public void RepeatAfterCompletionCountsTheUsersDaysInAnyZone(string due, string next) =>
        Assert.Equal(next, Line(Complete(Task(due, "RRULE:FREQ=DAILY", TaskRecurrence.RepeatFromProperty + ":COMPLETION")), "DUE"));

    [Theory]
    [InlineData("UNTIL=20261208", 1)] // a plain date: that whole day
    [InlineData("UNTIL=20261209T020000Z", 1)] // 9 pm on the 8th, exactly
    [InlineData("UNTIL=20261209T015959Z", 0)]
    [InlineData("UNTIL=20261207", 0)]
    public void ARepeatEndsWhereUntilSays(string until, int left)
    {
        string ics = Task("DUE;TZID=America/New_York:20261207T210000", "RRULE:FREQ=DAILY;" + until);
        int advanced = 0;
        while (TaskEdits.Complete(ics, s_now, s_newYork) is { Outcome: CompletionOutcome.Advanced } done && advanced < 5)
        {
            advanced++;
            ics = done.Ics;
        }
        Assert.Equal(left, advanced);
    }

    [Fact]
    public void AnExceptionWrittenInUtcIsSkipped() =>
        Assert.Equal("DUE;TZID=America/New_York:20261209T210000", Line(Complete(Task("DTSTART;TZID=America/New_York:20261207T210000",
            "DUE;TZID=America/New_York:20261207T210000", "EXDATE:20261209T020000Z", "RRULE:FREQ=DAILY")), "DUE"));

    [Fact]
    public void RepairCountsFromTheDayItWasCompletedWhateverTheClocksDoNow()
    {
        // Completed at 12:30 am on July 2 in New York, repaired in winter.
        string repaired = TaskEdits.RepairEarlyCompletion(Task("STATUS:COMPLETED", "COMPLETED:20260702T043000Z", "DUE;VALUE=DATE:20260701",
            "RRULE:FREQ=DAILY", TaskRecurrence.RepeatFromProperty + ":COMPLETION"), s_now, s_newYork);
        Assert.Equal("DUE;VALUE=DATE:20260703", Line(repaired, "DUE"));
    }

    // ---- Conflicts ----

    [Theory]
    [InlineData("DUE:20261208T020000Z", "Due 2026-12-07 21:00")]
    [InlineData("DUE;TZID=America/New_York:20261207T210001", "Due 2026-12-07 21:00:01")]
    [InlineData("DUE;VALUE=DATE:20261208", "Due 2026-12-08")]
    public void AConflictShowsLocalTimes(string due, string expected) =>
        Assert.Equal(expected, TaskMerge.DescribeField(Task(due), TaskMerge.FieldName("DUE"), s_newYork, CultureInfo.InvariantCulture));
}
