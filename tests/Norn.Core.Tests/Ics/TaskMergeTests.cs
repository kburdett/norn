using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Ics;

public class TaskMergeTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static string Task(string summary, int sequence, params string[] lines) => string.Join("\r\n", [
        "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Tasks.org//EN",
        "BEGIN:VTODO", "UID:t@norn.invalid", "DTSTAMP:20261127T200000Z", $"SEQUENCE:{sequence}",
        $"SUMMARY:{summary}", .. lines, "END:VTODO", "END:VCALENDAR", ""]);

    private static TaskFields Fields(string ics) => IcsItemParser.Parse(ics).Task!;

    private static readonly string s_base = Task("Pay bill", 1, "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261204", "PRIORITY:5", "X-TASKS-ORG:keep");

    [Fact]
    public void ChangesToDifferentFieldsBothSurvive()
    {
        string local = Task("Pay bill", 2, "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261204", "PRIORITY:1", "X-TASKS-ORG:keep");
        string server = Task("Pay water bill", 2, "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261204", "PRIORITY:5", "X-TASKS-ORG:keep");

        MergeResult merged = TaskMerge.Merge(s_base, local, server, s_now);

        Assert.Empty(merged.Conflicts);
        Assert.Equal("Pay water bill", Fields(merged.Ics).Summary); // server's change
        Assert.Equal(1, Fields(merged.Ics).Priority);              // local change
        Assert.Contains("X-TASKS-ORG:keep", merged.Ics, StringComparison.Ordinal);
        Assert.Contains("SEQUENCE:3", merged.Ics, StringComparison.Ordinal); // above both sides
    }

    [Fact]
    public void BothChangingTheSameFieldIsAConflictTheServerWins()
    {
        string local = Task("Pay the bill today", 2, "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261204", "PRIORITY:5", "X-TASKS-ORG:keep");
        string server = Task("Pay water bill", 2, "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261204", "PRIORITY:5", "X-TASKS-ORG:keep");

        MergeResult merged = TaskMerge.Merge(s_base, local, server, s_now);

        MergeConflict conflict = Assert.Single(merged.Conflicts);
        Assert.Equal("Title", conflict.Field);
        Assert.Contains("Pay the bill today", conflict.Local, StringComparison.Ordinal);
        Assert.Contains("Pay water bill", conflict.Server, StringComparison.Ordinal);
        Assert.Equal("Pay water bill", Fields(merged.Ics).Summary);

        // "Use mine" puts the local title back, keeping everything else as merged.
        string applied = TaskMerge.ApplyLocal(merged.Ics, local, ["Title"], s_now);
        Assert.Equal("Pay the bill today", Fields(applied).Summary);
    }

    [Fact]
    public void TheSameChangeOnBothSidesIsNotAConflict()
    {
        string both = Task("Pay water bill", 2, "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261204", "PRIORITY:5", "X-TASKS-ORG:keep");
        Assert.Empty(TaskMerge.Merge(s_base, both, both, s_now).Conflicts);
    }

    [Fact]
    public void ACompletionMergesWithAServerRename()
    {
        string local = Task("Pay bill", 2, "STATUS:COMPLETED", "COMPLETED:20261201T110000Z", "PERCENT-COMPLETE:100",
            "DUE;VALUE=DATE:20261204", "PRIORITY:5", "X-TASKS-ORG:keep");
        string server = Task("Pay water bill", 2, "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261204", "PRIORITY:5", "X-TASKS-ORG:keep");

        MergeResult merged = TaskMerge.Merge(s_base, local, server, s_now);

        Assert.Empty(merged.Conflicts);
        TaskFields fields = Fields(merged.Ics);
        Assert.Equal(TodoStatus.Completed, fields.Status);
        Assert.Equal(100, fields.PercentComplete);
        Assert.Equal("Pay water bill", fields.Summary);
    }

    [Fact]
    public void ARecurringAdvanceAgainstAServerRescheduleIsOneDatesConflictNotAMixture()
    {
        string baseTask = Task("Trash", 1, "STATUS:NEEDS-ACTION", "DTSTART;VALUE=DATE:20261201", "DUE;VALUE=DATE:20261201", "RRULE:FREQ=WEEKLY");
        string local = Task("Trash", 2, "STATUS:NEEDS-ACTION", "DTSTART;VALUE=DATE:20261208", "DUE;VALUE=DATE:20261208", "RRULE:FREQ=WEEKLY");
        string server = Task("Trash", 2, "STATUS:NEEDS-ACTION", "DTSTART;VALUE=DATE:20261202", "DUE;VALUE=DATE:20261202", "RRULE:FREQ=WEEKLY;BYDAY=WE");

        MergeResult merged = TaskMerge.Merge(baseTask, local, server, s_now);

        Assert.Equal("Dates and repeat", Assert.Single(merged.Conflicts).Field);
        TaskFields fields = Fields(merged.Ics);
        Assert.Equal("2026-12-02", fields.Due!.Value);
        Assert.Equal("2026-12-02", fields.Start!.Value);
        Assert.Equal("FREQ=WEEKLY;BYDAY=WE", fields.RecurrenceRule);
    }

    [Fact]
    public void RemindersMergeAsOneField()
    {
        string baseTask = Task("Call", 1);
        string local = Task("Call", 2, "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:Call", "TRIGGER:-PT15M", "END:VALARM");
        string server = Task("Call Ana", 2);

        MergeResult merged = TaskMerge.Merge(baseTask, local, server, s_now);

        Assert.Empty(merged.Conflicts);
        Assert.Contains("TRIGGER:-PT15M", merged.Ics, StringComparison.Ordinal);
        Assert.Equal("Call Ana", Fields(merged.Ics).Summary);
    }

    [Fact]
    public void ALocalTimeZoneTheServerDoesntHaveIsCarriedOver()
    {
        string baseTask = Task("Call", 1);
        string local = TaskEdits.SetDue(baseTask, new TaskDate(new DateOnly(2026, 12, 4), new TimeOnly(9, 0)), "America/New_York", s_now);
        string server = Task("Call Ana", 2);

        MergeResult merged = TaskMerge.Merge(baseTask, local, server, s_now);

        Assert.Empty(merged.Conflicts);
        Assert.Contains("BEGIN:VTIMEZONE", merged.Ics, StringComparison.Ordinal);
        Assert.Equal("America/New_York", Fields(merged.Ics).Due!.TzId);
        Assert.Equal("Call Ana", Fields(merged.Ics).Summary);
    }

    [Fact]
    public void AnOtherAppsPropertyAddedOnTheServerIsKept()
    {
        string local = Task("Pay bill", 2, "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261204", "PRIORITY:1", "X-TASKS-ORG:keep");
        string server = Task("Pay bill", 2, "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261204", "PRIORITY:5", "X-TASKS-ORG:keep", "X-APPLE-SORT-ORDER:12");

        MergeResult merged = TaskMerge.Merge(s_base, local, server, s_now);

        Assert.Empty(merged.Conflicts);
        Assert.Contains("X-APPLE-SORT-ORDER:12", merged.Ics, StringComparison.Ordinal);
        Assert.Equal(1, Fields(merged.Ics).Priority);
    }

    [Fact]
    public void CoordinatesAndPlaceNameAreOneLocation()
    {
        string baseTask = Task("Visit", 1, "GEO:40.5;-73.25", "LOCATION:Old office");
        string local = Task("Visit", 2, "GEO:41.5;-74.25", "LOCATION:Old office");
        string server = Task("Visit", 2, "GEO:40.5;-73.25", "LOCATION:New office");

        MergeResult merged = TaskMerge.Merge(baseTask, local, server, s_now);

        // Not the new coordinates under the other place's name.
        Assert.Equal("Location", Assert.Single(merged.Conflicts).Field);
        Assert.Equal("New office", Fields(merged.Ics).Location);
        Assert.Equal(new GeoPoint(40.5, -73.25), Fields(merged.Ics).Geo);

        TaskFields mine = Fields(TaskMerge.ApplyLocal(merged.Ics, local, ["Location"], s_now));
        Assert.Equal(("Old office", new GeoPoint(41.5, -74.25)), (mine.Location, mine.Geo));
    }

    [Theory]
    [InlineData("Title", "Pay bill")]
    [InlineData("Notes", "Account 42")]
    [InlineData("Priority", "High priority")]
    [InlineData("Categories", "Home, Money")]
    [InlineData("Completion", "Completed")]
    [InlineData("Dates and repeat", "Starts 2026-12-01 · Due 2026-12-04 · Every week")]
    [InlineData("Reminders", "2 reminders")]
    [InlineData("Parent task", "p@norn.invalid")]
    [InlineData("X-APPLE-SORT-ORDER", "12")]
    public void AFieldIsDescribedInWords(string field, string expected)
    {
        string task = Task("Pay bill", 1, "DESCRIPTION:Account 42", "PRIORITY:1", "CATEGORIES:Home,Money", "STATUS:COMPLETED",
            "DTSTART;VALUE=DATE:20261201", "DUE;VALUE=DATE:20261204", "RRULE:FREQ=WEEKLY", "RELATED-TO:p@norn.invalid", "X-APPLE-SORT-ORDER:12",
            "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:x", "TRIGGER:-PT15M", "END:VALARM",
            "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:x", "TRIGGER:-PT1H", "END:VALARM");
        Assert.Equal(expected, Describe(task, field));
    }

    [Theory]
    [InlineData("Title", "(none)")]
    [InlineData("Notes", "(none)")]
    [InlineData("Priority", "No priority")]
    [InlineData("Categories", "(none)")]
    [InlineData("Completion", "Not completed")]
    [InlineData("Dates and repeat", "(none)")]
    [InlineData("Reminders", "(none)")]
    [InlineData("Parent task", "(none)")]
    [InlineData("Location", "(none)")]
    [InlineData("X-APPLE-SORT-ORDER", "(none)")]
    public void AFieldThatIsntSetSaysSo(string field, string expected) => Assert.Equal(expected, Describe(Task("", 1), field));

    [Fact]
    public void DescriptionsOfTheRemainingCases()
    {
        Assert.Equal("Cancelled", Describe(Task("A", 1, "STATUS:CANCELLED"), "Completion"));
        Assert.Equal("1 reminder", Describe(Task("A", 1, "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:x", "TRIGGER:-PT15M", "END:VALARM"), "Reminders"));
        Assert.EndsWith(" · Old office", Describe(Task("A", 1, "GEO:40.5;-73.25", "LOCATION:Old office"), "Location"), StringComparison.Ordinal);
        Assert.Equal(new string('n', 80) + "…", Describe(Task("A", 1, "DESCRIPTION:" + new string('n', 81)), "Notes"));
        Assert.Equal("(unreadable)", Describe("not a calendar", "Title"));
    }

    private static string Describe(string ics, string field) =>
        TaskMerge.DescribeField(ics, field, TimeZoneInfo.Utc, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void WithoutABaseFieldsSetDifferentlyConflictAndFieldsOnOneSideAreAdded()
    {
        string local = Task("Mine", 0, "PRIORITY:1");
        string server = Task("Theirs", 0);

        MergeResult merged = TaskMerge.Merge(null, local, server, s_now);

        Assert.Equal("Title", Assert.Single(merged.Conflicts).Field);
        Assert.Equal("Theirs", Fields(merged.Ics).Summary);
        Assert.Equal(1, Fields(merged.Ics).Priority); // nothing says the server removed it
    }
}
