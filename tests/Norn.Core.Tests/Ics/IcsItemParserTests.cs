using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Ics;

public class IcsItemParserTests
{
    private static string Calendar(params string[] lines) =>
        string.Join("\r\n", ["BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//test//EN", .. lines, "END:VCALENDAR", ""]);

    private const string NewYork = """
        BEGIN:VTIMEZONE
        TZID:America/New_York
        BEGIN:STANDARD
        TZOFFSETFROM:-0400
        TZOFFSETTO:-0500
        DTSTART:20071104T020000
        RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU
        END:STANDARD
        BEGIN:DAYLIGHT
        TZOFFSETFROM:-0500
        TZOFFSETTO:-0400
        DTSTART:20070311T020000
        RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU
        END:DAYLIGHT
        END:VTIMEZONE
        """;

    private static TaskFields Task(params string[] properties) =>
        IcsItemParser.Parse(Calendar(["BEGIN:VTODO", "UID:t@norn.invalid", "DTSTAMP:20261127T200000Z", .. properties, "END:VTODO"])).Task!;

    [Fact]
    public void ReadsIdentityAndPlainFields()
    {
        ParsedItem item = IcsItemParser.Parse(Calendar("BEGIN:VTODO", "UID:t@norn.invalid", "SUMMARY:Pay water bill",
            "DESCRIPTION:Line one\\nLine two", "STATUS:NEEDS-ACTION", "PRIORITY:1", "PERCENT-COMPLETE:40", "END:VTODO"));

        Assert.Equal("t@norn.invalid", item.Uid);
        Assert.Equal("VTODO", item.Component);
        Assert.Equal("Pay water bill", item.Task!.Summary);
        Assert.Equal("Line one\nLine two", item.Task.Description);
        Assert.Equal(TodoStatus.NeedsAction, item.Task.Status);
        Assert.Equal(1, item.Task.Priority);
        Assert.Equal(40, item.Task.PercentComplete);
    }

    [Fact]
    public void AbsentPriorityAndPercentAreNull()
    {
        TaskFields task = Task("SUMMARY:x");
        Assert.Null(task.Priority);
        Assert.Null(task.PercentComplete);
    }

    [Fact]
    public void DateOnlyStaysDateOnly()
    {
        IcsDateValue due = Task("DUE;VALUE=DATE:20261208").Due!;
        Assert.Equal("2026-12-08", due.Value);
        Assert.True(due.IsDateOnly);
        Assert.Null(due.Utc);
    }

    [Fact]
    public void ZonedTimeKeepsWallTimeZoneAndUtcInstant()
    {
        ParsedItem item = IcsItemParser.Parse(Calendar(NewYork.Split("\n").Select(l => l.TrimEnd('\r')).Concat(
            ["BEGIN:VTODO", "UID:t", "DUE;TZID=America/New_York:20261208T130001", "END:VTODO"]).ToArray()));
        IcsDateValue due = item.Task!.Due!;

        Assert.Equal("2026-12-08T13:00:01", due.Value);
        Assert.Equal("America/New_York", due.TzId);
        Assert.Equal("2026-12-08T18:00:01Z", due.Utc);
        Assert.False(due.IsDateOnly);
    }

    [Fact]
    public void UtcTimeIsMarkedUtc()
    {
        IcsDateValue due = Task("DUE:20261208T180000Z").Due!;
        Assert.Equal("2026-12-08T18:00:00Z", due.Value);
        Assert.Null(due.TzId);
        Assert.Equal("2026-12-08T18:00:00Z", due.Utc);
    }

    [Fact]
    public void FloatingTimeHasNoInstant()
    {
        IcsDateValue due = Task("DUE:20261208T170000").Due!;
        Assert.Equal("2026-12-08T17:00:00", due.Value);
        Assert.Null(due.TzId);
        Assert.Null(due.Utc);
    }

    [Fact]
    public void UnresolvableTzIdKeepsWallTimeWithoutInstant()
    {
        IcsDateValue due = Task("DUE;TZID=Custom/Nowhere:20261208T090000").Due!;
        Assert.Equal("2026-12-08T09:00:00", due.Value);
        Assert.Equal("Custom/Nowhere", due.TzId);
        Assert.Null(due.Utc);
    }

    [Fact]
    public void CompletedIsUtc()
    {
        Assert.Equal("2026-12-01T10:00:00Z", Task("COMPLETED:20261201T100000Z").CompletedUtc);
    }

    [Fact]
    public void ParentIsRelatedToWithParentOrNoRelType()
    {
        Assert.Equal("g@norn.invalid", Task("RELATED-TO;RELTYPE=PARENT:g@norn.invalid").ParentUid);
        Assert.Equal("g@norn.invalid", Task("RELATED-TO:g@norn.invalid").ParentUid); // PARENT is the default
        Assert.Null(Task("RELATED-TO;RELTYPE=SIBLING:s@norn.invalid").ParentUid);
    }

    [Fact]
    public void ReadsCategoriesFromSeveralLinesAndSortOrder()
    {
        TaskFields task = Task("CATEGORIES:Errands", "CATEGORIES:Home,Garden", "X-APPLE-SORT-ORDER:123456");
        Assert.Equal(["Errands", "Home", "Garden"], task.Categories);
        Assert.Equal(123456, task.SortOrder);
    }

    [Fact]
    public void ReadsRecurrenceRule()
    {
        Assert.Equal("FREQ=MONTHLY;BYDAY=2TU", Task("DTSTART;VALUE=DATE:20261208", "RRULE:FREQ=MONTHLY;BYDAY=2TU").RecurrenceRule);
    }

    [Fact]
    public void PicksTheMasterOverAnOverride()
    {
        ParsedItem item = IcsItemParser.Parse(Calendar(
            "BEGIN:VTODO", "UID:r", "RECURRENCE-ID;VALUE=DATE:20261215", "SUMMARY:Override", "END:VTODO",
            "BEGIN:VTODO", "UID:r", "DTSTART;VALUE=DATE:20261208", "RRULE:FREQ=WEEKLY", "SUMMARY:Master", "END:VTODO"));
        Assert.Equal("Master", item.Task!.Summary);
    }

    [Fact]
    public void EventHasNoTaskFields()
    {
        ParsedItem item = IcsItemParser.Parse(Calendar("BEGIN:VEVENT", "UID:e@norn.invalid", "DTSTART:20261208T090000Z", "SUMMARY:Meeting", "END:VEVENT"));
        Assert.Equal("VEVENT", item.Component);
        Assert.Equal("e@norn.invalid", item.Uid);
        Assert.Null(item.Task);
    }

    [Fact]
    public void GarbageIsAFormatException()
    {
        Assert.Throws<FormatException>(() => IcsItemParser.Parse("this is not iCalendar"));
    }
}
