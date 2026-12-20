using Microsoft.Data.Sqlite;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Tasks with a location: flagged for the list's pin, edited, and filled in on upgrade.</summary>
public sealed class PimStoreLocationTests : IDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 2, 12, 0, 0, TimeSpan.FromHours(-5));

    private readonly TempDatabase _db = new();
    private PimStore _store;
    private readonly StoredCalendar _list;

    public PimStoreLocationTests()
    {
        _store = PimStore.Open(_db.Path);
        StoredAccount account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        _store.ApplyPull(_list.Id, [
            Item("geo", "GEO:38.8977;-77.0365"),
            Item("place", "LOCATION:The office"),
            Item("none"),
        ], [], new CollectionSyncState("t1", null));
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private static ItemFromServer Item(string uid, params string[] extra) =>
        new($"/cal/tasks/{uid}.ics", "\"1\"", TestIcs.Todo(uid, uid, extra));

    private StoredTask Task(string uid) => _store.GetTasks(_list.Id).Single(t => t.Uid == uid);

    [Fact]
    public void CoordinatesOrAPlaceNameCountAsALocation()
    {
        Assert.True(Task("geo").HasLocation);
        Assert.True(Task("place").HasLocation);
        Assert.False(Task("none").HasLocation);
    }

    [Fact]
    public void SettingAndRemovingCoordinatesUpdatesTheFlag()
    {
        _store.EditTask(Task("none").ItemId, raw => Norn.Core.Ics.TaskEdits.SetGeo(raw, new Norn.Core.Tasks.GeoPoint(1.5, 2.5), s_now));
        Assert.True(Task("none").HasLocation);
        Assert.Equal("dirty", Task("none").LocalState);

        _store.EditTask(Task("geo").ItemId, raw => Norn.Core.Ics.TaskEdits.SetGeo(raw, null, s_now));
        Assert.False(Task("geo").HasLocation);
    }

    [Fact]
    public void UpgradingFillsInLocationsStoredBeforeTheColumnsExisted()
    {
        // Take the database back to schema 5, as an older Norn left it.
        _store.Dispose();
        using (SqliteConnection connection = new($"Data Source={_db.Path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE tasks DROP COLUMN geo_lat; ALTER TABLE tasks DROP COLUMN geo_lon; ALTER TABLE tasks DROP COLUMN location;
                DROP TABLE agent_activity_items; DROP TABLE agent_activity; DROP TABLE alarms; PRAGMA user_version = 5;
                """;
            command.ExecuteNonQuery();
        }

        _store = PimStore.Open(_db.Path);
        Assert.Equal(PimStore.LatestSchemaVersion, _store.SchemaVersion);
        Assert.True(Task("geo").HasLocation);
        Assert.True(Task("place").HasLocation);
        Assert.False(Task("none").HasLocation);
    }
}
