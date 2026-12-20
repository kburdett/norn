using Microsoft.Data.Sqlite;
using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>A series completed early by another app: flagged, repaired, or kept as ended on purpose.</summary>
public sealed class PimStoreEarlyCompletionTests : IDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 11, 30, 12, 0, 0, TimeSpan.FromHours(-5));

    private readonly TempDatabase _db = new();
    private PimStore _store;
    private readonly StoredCalendar _list;

    public PimStoreEarlyCompletionTests()
    {
        _store = PimStore.Open(_db.Path);
        StoredAccount account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        _store.ApplyPull(_list.Id, [
            // Round 5, task S: what Thunderbird leaves.
            Item("s", "STATUS:COMPLETED", "COMPLETED:20261130T170000Z", "PERCENT-COMPLETE:100",
                "DTSTART;VALUE=DATE:20261203", "DUE;VALUE=DATE:20261203", "RRULE:FREQ=WEEKLY", "X-MOZ-GENERATION:1"),
            Item("s-sub", "STATUS:COMPLETED", "RELATED-TO;RELTYPE=PARENT:s"),
            // A series that really is over (round 2, task F).
            Item("f", "STATUS:COMPLETED", "DUE;VALUE=DATE:20261227", "RRULE:FREQ=WEEKLY;UNTIL=20261231"),
            Item("open", "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261203", "RRULE:FREQ=WEEKLY"),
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

    private string Raw(string uid) => _store.FindItemsByUid(uid).Single().RawIcs;

    [Fact]
    public void FlagsOnlyASeriesCompletedWithDatesLeft()
    {
        Assert.True(Task("s").SeriesCompletedEarly);
        Assert.False(Task("f").SeriesCompletedEarly);
        Assert.False(Task("open").SeriesCompletedEarly);
    }

    [Fact]
    public void RepairReopensAtTheNextDateWithItsSubtasks()
    {
        _store.RepairEarlyCompletion(Task("s").ItemId, s_now);

        StoredTask repaired = Task("s");
        Assert.False(repaired.SeriesCompletedEarly);
        Assert.Equal("NEEDS-ACTION", repaired.Status);
        Assert.Equal("2026-12-10", repaired.Due);
        Assert.Equal("NEEDS-ACTION", Task("s-sub").Status);
        Assert.Equal("dirty", repaired.LocalState);
    }

    [Fact]
    public void EndedOnPurposeKeepsTheCompletionAndStopsTheFlag()
    {
        _store.ConfirmSeriesEnded(Task("s").ItemId, s_now);

        StoredTask ended = Task("s");
        Assert.False(ended.SeriesCompletedEarly);
        Assert.Equal("COMPLETED", ended.Status);
        Assert.Equal("2026-12-03", ended.Due);
        Assert.Contains("RRULE:FREQ=WEEKLY;UNTIL=20261203", Raw("s"), StringComparison.Ordinal);
        Assert.Contains("COMPLETED:20261130T170000Z", Raw("s"), StringComparison.Ordinal);
        Assert.Equal("COMPLETED", Task("s-sub").Status);
    }

    [Fact]
    public void UpgradingFlagsTasksStoredBeforeTheColumnExisted()
    {
        // Take the database back to schema 3, as an older Norn left it.
        _store.Dispose();
        using (SqliteConnection connection = new($"Data Source={_db.Path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DROP TABLE conflict_copies; ALTER TABLE tasks DROP COLUMN completed_early; " +
                "ALTER TABLE tasks DROP COLUMN geo_lat; ALTER TABLE tasks DROP COLUMN geo_lon; ALTER TABLE tasks DROP COLUMN location; DROP TABLE agent_activity_items; DROP TABLE agent_activity; DROP TABLE alarms; PRAGMA user_version = 3;";
            command.ExecuteNonQuery();
        }

        _store = PimStore.Open(_db.Path);
        Assert.Equal(PimStore.LatestSchemaVersion, _store.SchemaVersion);
        Assert.Equal(3, _store.UpgradedFrom);
        Assert.True(Task("s").SeriesCompletedEarly);
        Assert.False(Task("f").SeriesCompletedEarly);
    }

    [Fact]
    public void TheParserFlagsTheSameWay()
    {
        Assert.True(TaskEdits.IsSeriesCompletedEarly(Raw("s")));
        Assert.False(TaskEdits.IsSeriesCompletedEarly(Raw("f")));
    }
}
