using System.Globalization;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

public sealed class PimStoreTests : PimStoreTestBase
{
    private static ItemFromServer Item(string name, string etag, string summary) =>
        new($"/cal/tasks/{name}.ics", etag, TestIcs.Todo(name, summary));

    [Fact]
    public void MigratesToTheLatestSchemaAndReopens()
    {
        Assert.Equal(PimStore.LatestSchemaVersion, Store.SchemaVersion);
        Assert.Equal(0, Store.UpgradedFrom); // a new database
        Reopen();
        Assert.Equal(PimStore.LatestSchemaVersion, Store.SchemaVersion);
        Assert.Null(Store.UpgradedFrom); // nothing to do
    }

    [Fact]
    public void RefusesADatabaseFromANewerNorn()
    {
        Execute($"PRAGMA user_version = {PimStore.LatestSchemaVersion + 1}");
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => Reopen());
        Assert.Contains("newer version of Norn", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordsTimesFromTheGivenClock()
    {
        Store.LogSync(List.Id, Clock.GetUtcNow(), "ok", null);

        Assert.Equal("2026-12-02T12:00:00.000Z", Assert.Single(Store.GetSyncLog()).Finished);
    }

    [Fact]
    public void CategoriesThatDifferOnlyInCaseAreOneInEveryCulture()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR"); // where I and i are different letters
        try
        {
            Store.ApplyPull(List.Id, [
                new ItemFromServer("/cal/tasks/a.ics", "1", TestIcs.Todo("a", "A", "CATEGORIES:FILING")),
                new ItemFromServer("/cal/tasks/b.ics", "1", TestIcs.Todo("b", "B", "CATEGORIES:filing")),
            ], [], new CollectionSyncState("t1", "c1"));

            Assert.Single(Store.GetCategoryNames());
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void RefusesToChangeATaskThatIsGone()
    {
        StoreRefusalException refused = Assert.Throws<StoreRefusalException>(() => Store.RecordLocalDelete(12345));
        Assert.Equal("This task no longer exists.", refused.Message);
    }

    [Fact]
    public void AddsUpdatesAndDeletesInOnePullWithTheNewSyncState()
    {
        Store.ApplyPull(List.Id, [Item("a", "\"1\"", "A"), Item("b", "\"1\"", "B")], [], new CollectionSyncState("t1", "c1"));
        PullApplied applied = Store.ApplyPull(List.Id, [Item("a", "\"2\"", "A edited")], ["/cal/tasks/b.ics"], new CollectionSyncState("t2", "c2"));

        Assert.Equal(new PullApplied(Added: 0, Updated: 1, Deleted: 1, SkippedLocalChanges: 0, ParseErrors: 0), applied);
        IReadOnlyDictionary<string, ItemState> states = Store.GetItemStates(List.Id);
        Assert.Equal(["/cal/tasks/a.ics"], states.Keys);
        Assert.Equal("\"2\"", states["/cal/tasks/a.ics"].ETag);
        Assert.Equal("A edited", Assert.Single(Store.GetTasks()).Summary);

        StoredCalendar list = Store.GetCollection(List.AccountId, List.Href)!;
        Assert.Equal(("t2", "c2"), (list.SyncToken, list.CTag));
        Assert.NotNull(list.LastSyncedAt);
    }

    [Fact]
    public void NeverOverwritesOrDeletesAnItemWithLocalChanges()
    {
        Store.ApplyPull(List.Id, [Item("a", "\"1\"", "A"), Item("b", "\"1\"", "B")], [], new CollectionSyncState("t1", null));
        SetLocalState("a", "dirty");
        SetLocalState("b", "dirty");

        PullApplied applied = Store.ApplyPull(List.Id, [Item("a", "\"2\"", "Server edit")], ["/cal/tasks/b.ics"], new CollectionSyncState("t2", null));

        Assert.Equal(2, applied.SkippedLocalChanges);
        IReadOnlyDictionary<string, ItemState> states = Store.GetItemStates(List.Id);
        Assert.Equal("\"1\"", states["/cal/tasks/a.ics"].ETag);
        Assert.True(states.ContainsKey("/cal/tasks/b.ics"));
        Assert.DoesNotContain(Store.GetTasks(), t => t.Summary == "Server edit");
    }

    [Fact]
    public void StoresAnItemThatCannotBeParsedWithItsError()
    {
        PullApplied applied = Store.ApplyPull(
            List.Id, [new ItemFromServer("/cal/tasks/bad.ics", "\"1\"", "not iCalendar")],
            [], new CollectionSyncState("t1", null));

        Assert.Equal(1, applied.ParseErrors);
        Assert.Equal(1, applied.Added);
        Assert.NotNull(Assert.Single(Store.GetTasks()).ParseError);
    }

    [Fact]
    public void EachPulledTaskKeepsOnlyItsOwnFields()
    {
        string[] reminders =
        [
            "BEGIN:VALARM", "ACTION:DISPLAY", "TRIGGER;RELATED=END:-PT15M", "END:VALARM",
            "BEGIN:VALARM", "ACTION:AUDIO", "TRIGGER;VALUE=DATE-TIME:20261219T080000Z", "END:VALARM",
        ];
        string full = TestIcs.Todo("full", "Full",
            ["PRIORITY:1", "CATEGORIES:Home,Errands", "LOCATION:Main St", "DUE;VALUE=DATE:20261220", "RRULE:FREQ=WEEKLY", .. reminders]);

        // One pull writes them all with the same statements, so nothing may be left over from the one before.
        PullApplied applied = Store.ApplyPull(List.Id,
            [
                new ItemFromServer("/cal/tasks/full.ics", "\"1\"", full),
                new ItemFromServer("/cal/tasks/bad.ics", "\"1\"", "not iCalendar"),
                Item("bare", "\"1\"", "Bare"),
            ],
            [], new CollectionSyncState("t1", null));

        Assert.Equal((3, 1), (applied.Added, applied.ParseErrors));
        StoredTask first = Store.GetTasks().Single(t => t.Uid == "full");
        Assert.Equal((1, "Home\nErrands", "2026-12-20", "FREQ=WEEKLY", true),
            (first.Priority, first.Categories, first.Due, first.RecurrenceRule, first.HasLocation));
        StoredTask last = Store.GetTasks().Single(t => t.Uid == "bare");
        Assert.Equal(("Bare", null, "", null, null, false), (last.Summary, last.Priority, last.Categories, last.Due, last.RecurrenceRule, last.HasLocation));
        Assert.Equal([("full", -900L, "DISPLAY"), ("full", null, "AUDIO")], Store.GetReminders().Select(r => (r.Uid, r.Alarm.OffsetSeconds, r.Alarm.Action)));
    }

    [Fact]
    public void TaskListsCountOpenTasksAndLeaveOutEventCalendars()
    {
        Store.ApplyPull(List.Id,
            [Item("a", "\"1\"", "A"), new ItemFromServer("/cal/tasks/done.ics", "\"1\"", TestIcs.Todo("done", "Done", "STATUS:COMPLETED"))],
            [], new CollectionSyncState("t1", null));
        Store.UpsertCollection(List.AccountId, "/cal/events/", "Events", null, supportsTasks: false, supportsEvents: true, isReadOnly: false);

        Store.UpsertCollection(List.AccountId, List.Href, "Tasks", "#4D7071FF", true, false, false);

        TaskListSummary list = Assert.Single(Store.GetTaskLists());

        Assert.Equal(("Tasks", "norn@cloud.example.com", "#4D7071FF", 1), (list.Name, list.AccountName, list.Color, list.OpenTasks));
    }

    [Fact]
    public void TasksCanBeReadForOneList()
    {
        StoredCalendar other = Store.UpsertCollection(List.AccountId, "/cal/other/", "Other", null, true, false, false);
        Store.ApplyPull(List.Id, [Item("a", "\"1\"", "A")], [], new CollectionSyncState("t1", null));
        Store.ApplyPull(other.Id, [new ItemFromServer("/cal/other/b.ics", "\"1\"", TestIcs.Todo("b", "B"))], [], new CollectionSyncState("t1", null));

        Assert.Equal(["A"], Store.GetTasks(List.Id).Select(t => t.Summary));
        Assert.Equal(["B"], Store.GetTasks(other.Id).Select(t => t.Summary));
        Assert.Equal(2, Store.GetTasks().Count);
    }

    [Fact]
    public void CollectionMetadataUpdatesWithoutLosingSyncState()
    {
        Store.ApplyPull(List.Id, [], [], new CollectionSyncState("t1", "c1"));
        StoredCalendar renamed = Store.UpsertCollection(List.AccountId, List.Href, "Renamed", null, true, true, true);

        Assert.Equal(List.Id, renamed.Id);
        Assert.Equal("Renamed", renamed.DisplayName);
        Assert.True(renamed.IsReadOnly);
        Assert.Equal("t1", renamed.SyncToken);
    }
}
