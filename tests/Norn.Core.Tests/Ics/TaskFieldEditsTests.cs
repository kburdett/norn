using System.Globalization;
using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Core.Tests.Ics;

/// <summary>The field edits the detail pane makes.</summary>
public class TaskFieldEditsTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(-5));
    private const string Zone = "America/New_York";

    private static string Task(params string[] lines) =>
        TestIcs.Todo("t@norn.invalid", "Test",
        ["SEQUENCE:1", "STATUS:NEEDS-ACTION", "X-TASKS-ORG:keep", .. lines]);

    private static string? Line(string ics, string name) =>
        ics.Split("\r\n").FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.Ordinal) || l.StartsWith(name + ";", StringComparison.Ordinal));

    private static TaskFields Fields(string ics) => IcsItemParser.Parse(ics).Task!;

    [Fact]
    public void DescriptionIsSetAndRemoved()
    {
        string set = TaskEdits.SetDescription(Task(), "Bring the forms\nand a pen", s_now);
        Assert.Equal("Bring the forms\nand a pen", Fields(set).Description);
        Assert.Equal("SEQUENCE:2", Line(set, "SEQUENCE"));

        Assert.Null(Line(TaskEdits.SetDescription(set, "", s_now), "DESCRIPTION"));
    }

    [Fact]
    public void ParentIsSetReplacedAndRemovedLeavingOtherLinks()
    {
        // The sibling link names the same task as the parent link, so only its RELTYPE tells them apart.
        string task = Task("RELATED-TO;RELTYPE=SIBLING:a", "RELATED-TO:a", "RELATED-TO;RELTYPE=CHILD:b");
        Assert.Equal("a", Fields(task).ParentUid);

        string moved = TaskEdits.SetParent(task, "c", s_now);
        Assert.Equal("c", Fields(moved).ParentUid);
        Assert.Equal(["RELATED-TO;RELTYPE=CHILD:b", "RELATED-TO;RELTYPE=PARENT:c", "RELATED-TO;RELTYPE=SIBLING:a"], Links(moved));
        Assert.Equal("SEQUENCE:2", Line(moved, "SEQUENCE"));
        Assert.NotNull(Line(moved, "X-TASKS-ORG"));

        string top = TaskEdits.SetParent(moved, null, s_now);
        Assert.Null(Fields(top).ParentUid);
        Assert.Equal(["RELATED-TO;RELTYPE=CHILD:b", "RELATED-TO;RELTYPE=SIBLING:a"], Links(top));

        static IEnumerable<string> Links(string ics) =>
            ics.Split("\r\n").Where(l => l.StartsWith("RELATED-TO", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
    }

    [Fact]
    public void PriorityIsSetAndNoneRemovesIt()
    {
        string high = TaskEdits.SetPriority(Task(), 1, s_now);
        Assert.Equal("PRIORITY:1", Line(high, "PRIORITY"));
        Assert.Null(Line(TaskEdits.SetPriority(high, 0, s_now), "PRIORITY"));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaskEdits.SetPriority(Task(), 10, s_now));
    }

    [Fact]
    public void CoordinatesAreSetRoundedAndRemovedLeavingThePlaceName()
    {
        string set = TaskEdits.SetGeo(Task("LOCATION:The office"), new GeoPoint(38.89767634, -77.0365298), s_now);
        Assert.Equal("GEO:38.897676;-77.036530", Line(set, "GEO"));
        Assert.Equal(new GeoPoint(38.897676, -77.03653), Fields(set).Geo);
        Assert.Equal("The office", Fields(set).Location);
        Assert.Equal("SEQUENCE:2", Line(set, "SEQUENCE"));

        string removed = TaskEdits.SetGeo(set, null, s_now);
        Assert.Null(Line(removed, "GEO"));
        Assert.Equal("The office", Fields(removed).Location);
        Assert.NotNull(Line(removed, "X-TASKS-ORG"));
    }

    [Fact]
    public void CoordinatesFromAnotherAppAreRead()
    {
        Assert.Equal(new GeoPoint(-33.8568, 151.2153), Fields(Task("GEO:-33.8568;151.2153")).Geo);
        Assert.Null(Fields(Task()).Geo);
        Assert.Null(Fields(Task()).Location);
    }

    [Fact]
    public void CategoriesAreReplacedTrimmedAndDeduplicated()
    {
        string ics = TaskEdits.SetCategories(Task("CATEGORIES:Old", "CATEGORIES:Older"), [" Errands", "Household", "errands", ""], s_now);

        Assert.Equal(["Errands", "Household"], Fields(ics).Categories);
        Assert.Null(Line(TaskEdits.SetCategories(ics, [], s_now), "CATEGORIES"));
    }

    /// <summary>Turkish pairs "i" with "İ", not "I": a culture-aware comparison would keep both.</summary>
    [Fact]
    public void CategoriesAreDeduplicatedTheSameWayInEveryCulture()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
        try
        {
            string ics = TaskEdits.SetCategories(Task(), ["ID", "id"], s_now);
            Assert.Equal(["ID"], Fields(ics).Categories);
            Assert.Equal(["ID"], QuickAdd.Parse("Renew passport %ID %id", new DateOnly(2026, 12, 1), []).Categories);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void ADateWithoutATimeIsWrittenAsADate()
    {
        string ics = TaskEdits.SetDue(Task(), new TaskDate(new DateOnly(2026, 12, 4)), Zone, s_now);
        Assert.Equal("DUE;VALUE=DATE:20261204", Line(ics, "DUE"));
        Assert.Null(Line(ics, "BEGIN:VTIMEZONE"));
    }

    [Fact]
    public void ANewTimeUsesTheLocalZoneAndAddsItsTimeZone()
    {
        string ics = TaskEdits.SetDue(Task(), new TaskDate(new DateOnly(2026, 12, 4), new TimeOnly(14, 30)), Zone, s_now);

        Assert.Equal("DUE;TZID=America/New_York:20261204T143000", Line(ics, "DUE"));
        Assert.Contains("BEGIN:VTIMEZONE", ics, StringComparison.Ordinal);
        Assert.Contains("TZID:America/New_York", ics, StringComparison.Ordinal);
        Assert.Equal("2026-12-04T19:30:00Z", Fields(ics).Due!.Utc);
    }

    [Fact]
    public void ATimeIsTheUsersAndKeepsTheZoneTheTaskAlreadyHad()
    {
        string ics = TaskEdits.SetStart(Task("DTSTART;TZID=Europe/Berlin:20261204T090000"),
            new TaskDate(new DateOnly(2026, 12, 5), new TimeOnly(10, 0)), Zone, s_now);
        // 10:00 for the user, in New York, is 16:00 in Berlin.
        Assert.Equal("DTSTART;TZID=Europe/Berlin:20261205T160000", Line(ics, "DTSTART"));
    }

    [Fact]
    public void MovingTheDayKeepsTasksOrgSecondsWhenTheTimeIsUnchanged()
    {
        string task = Task("DUE;TZID=America/New_York:20270112T130001");
        string moved = TaskEdits.SetDue(task, new TaskDate(new DateOnly(2027, 1, 19), new TimeOnly(13, 0)), Zone, s_now);
        Assert.Equal("DUE;TZID=America/New_York:20270119T130001", Line(moved, "DUE"));

        string retimed = TaskEdits.SetDue(task, new TaskDate(new DateOnly(2027, 1, 12), new TimeOnly(15, 0)), Zone, s_now);
        Assert.Equal("DUE;TZID=America/New_York:20270112T150000", Line(retimed, "DUE"));
    }

    [Fact]
    public void ClearingRemovesTheDateAndKeepsEverythingElse()
    {
        string ics = TaskEdits.SetDue(Task("DUE;VALUE=DATE:20261204"), null, Zone, s_now);
        Assert.Null(Line(ics, "DUE"));
        Assert.Equal("X-TASKS-ORG:keep", Line(ics, "X-TASKS-ORG"));
        Assert.Equal("SEQUENCE:2", Line(ics, "SEQUENCE"));
    }
}
