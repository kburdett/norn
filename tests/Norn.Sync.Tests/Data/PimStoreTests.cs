using System.Globalization;
using Microsoft.Data.Sqlite;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

public sealed class PimStoreTests : IDisposable
{
    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly StoredCalendar _list;

    public PimStoreTests()
    {
        _store = PimStore.Open(_db.Path);
        StoredAccount account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", "#4D7071FF", true, false, false);
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private static ItemFromServer Item(string name, string etag, string summary) =>
        new($"/cal/tasks/{name}.ics", etag, TestIcs.Todo(name, summary));

    [Fact]
    public void MigratesToTheLatestSchemaAndReopens()
    {
        Assert.Equal(PimStore.LatestSchemaVersion, _store.SchemaVersion);
        Assert.Equal(0, _store.UpgradedFrom); // a new database
        _store.Dispose();
        using PimStore reopened = PimStore.Open(_db.Path);
        Assert.Equal(PimStore.LatestSchemaVersion, reopened.SchemaVersion);
        Assert.Null(reopened.UpgradedFrom); // nothing to do
    }

    [Fact]
    public void RefusesADatabaseFromANewerNorn()
    {
        using (SqliteConnection connection = new($"Data Source={_db.Path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"PRAGMA user_version = {PimStore.LatestSchemaVersion + 1}";
            command.ExecuteNonQuery();
        }
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => PimStore.Open(_db.Path));
        Assert.Contains("newer version of Norn", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecordsTimesFromTheGivenClock()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        using PimStore store = PimStore.Open(_db.Path, new ManualClock(now));

        store.LogSync(_list.Id, now, "ok", null);

        Assert.Equal("2026-11-28T12:00:00.000Z", Assert.Single(store.GetSyncLog()).Finished);
    }

    [Fact]
    public void CategoriesThatDifferOnlyInCaseAreOneInEveryCulture()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR"); // where I and i are different letters
        try
        {
            _store.ApplyPull(_list.Id, [
                new ItemFromServer("/cal/tasks/a.ics", "1", TestIcs.Todo("a", "A", "CATEGORIES:FILING")),
                new ItemFromServer("/cal/tasks/b.ics", "1", TestIcs.Todo("b", "B", "CATEGORIES:filing")),
            ], [], new CollectionSyncState("t1", "c1"));

            Assert.Single(_store.GetCategoryNames());
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void RefusesToChangeATaskThatIsGone()
    {
        StoreRefusalException refused = Assert.Throws<StoreRefusalException>(() => _store.RecordLocalDelete(12345));
        Assert.Equal("This task no longer exists.", refused.Message);
    }

    [Fact]
    public void AddsUpdatesAndDeletesInOnePullWithTheNewSyncState()
    {
        _store.ApplyPull(_list.Id, [Item("a", "\"1\"", "A"), Item("b", "\"1\"", "B")], [], new CollectionSyncState("t1", "c1"));
        PullApplied applied = _store.ApplyPull(_list.Id, [Item("a", "\"2\"", "A edited")], ["/cal/tasks/b.ics"], new CollectionSyncState("t2", "c2"));

        Assert.Equal(new PullApplied(Added: 0, Updated: 1, Deleted: 1, SkippedLocalChanges: 0, ParseErrors: 0), applied);
        IReadOnlyDictionary<string, ItemState> states = _store.GetItemStates(_list.Id);
        Assert.Equal(["/cal/tasks/a.ics"], states.Keys);
        Assert.Equal("\"2\"", states["/cal/tasks/a.ics"].ETag);
        Assert.Equal("A edited", Assert.Single(_store.GetTasks()).Summary);

        StoredCalendar list = _store.GetCollection(_list.AccountId, _list.Href)!;
        Assert.Equal(("t2", "c2"), (list.SyncToken, list.CTag));
        Assert.NotNull(list.LastSyncedAt);
    }

    [Fact]
    public void NeverOverwritesOrDeletesAnItemWithLocalChanges()
    {
        _store.ApplyPull(_list.Id, [Item("a", "\"1\"", "A"), Item("b", "\"1\"", "B")], [], new CollectionSyncState("t1", null));
        _store.SetLocalState(_list.Id, "/cal/tasks/a.ics", "dirty");
        _store.SetLocalState(_list.Id, "/cal/tasks/b.ics", "dirty");

        PullApplied applied = _store.ApplyPull(_list.Id, [Item("a", "\"2\"", "Server edit")], ["/cal/tasks/b.ics"], new CollectionSyncState("t2", null));

        Assert.Equal(2, applied.SkippedLocalChanges);
        IReadOnlyDictionary<string, ItemState> states = _store.GetItemStates(_list.Id);
        Assert.Equal("\"1\"", states["/cal/tasks/a.ics"].ETag);
        Assert.True(states.ContainsKey("/cal/tasks/b.ics"));
        Assert.DoesNotContain(_store.GetTasks(), t => t.Summary == "Server edit");
    }

    [Fact]
    public void StoresAnItemThatCannotBeParsedWithItsError()
    {
        PullApplied applied = _store.ApplyPull(_list.Id, [new ItemFromServer("/cal/tasks/bad.ics", "\"1\"", "not iCalendar")], [], new CollectionSyncState("t1", null));

        Assert.Equal(1, applied.ParseErrors);
        Assert.Equal(1, applied.Added);
        Assert.NotNull(Assert.Single(_store.GetTasks()).ParseError);
    }

    [Fact]
    public void TaskListsCountOpenTasksAndLeaveOutEventCalendars()
    {
        _store.ApplyPull(_list.Id,
            [Item("a", "\"1\"", "A"), new ItemFromServer("/cal/tasks/done.ics", "\"1\"", TestIcs.Todo("done", "Done", "STATUS:COMPLETED"))],
            [], new CollectionSyncState("t1", null));
        _store.UpsertCollection(_list.AccountId, "/cal/events/", "Events", null, supportsTasks: false, supportsEvents: true, isReadOnly: false);

        TaskListSummary list = Assert.Single(_store.GetTaskLists());

        Assert.Equal(("Tasks", "norn@cloud.example.com", "#4D7071FF", 1), (list.Name, list.AccountName, list.Color, list.OpenTasks));
    }

    [Fact]
    public void TasksCanBeReadForOneList()
    {
        StoredCalendar other = _store.UpsertCollection(_list.AccountId, "/cal/other/", "Other", null, true, false, false);
        _store.ApplyPull(_list.Id, [Item("a", "\"1\"", "A")], [], new CollectionSyncState("t1", null));
        _store.ApplyPull(other.Id, [new ItemFromServer("/cal/other/b.ics", "\"1\"", TestIcs.Todo("b", "B"))], [], new CollectionSyncState("t1", null));

        Assert.Equal(["A"], _store.GetTasks(_list.Id).Select(t => t.Summary));
        Assert.Equal(["B"], _store.GetTasks(other.Id).Select(t => t.Summary));
        Assert.Equal(2, _store.GetTasks().Count);
    }

    [Fact]
    public void CollectionMetadataUpdatesWithoutLosingSyncState()
    {
        _store.ApplyPull(_list.Id, [], [], new CollectionSyncState("t1", "c1"));
        StoredCalendar renamed = _store.UpsertCollection(_list.AccountId, _list.Href, "Renamed", null, true, true, true);

        Assert.Equal(_list.Id, renamed.Id);
        Assert.Equal("Renamed", renamed.DisplayName);
        Assert.True(renamed.IsReadOnly);
        Assert.Equal("t1", renamed.SyncToken);
    }
}
