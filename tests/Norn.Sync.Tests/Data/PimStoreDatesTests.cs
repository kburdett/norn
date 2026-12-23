using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Dates in the store: their order, the user's day, and the ones older versions couldn't read.</summary>
public sealed class PimStoreDatesTests : IDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 8, 2, 30, 0, TimeSpan.Zero); // Dec 7, 9:30 pm in New York

    private readonly TempDatabase _db = new();
    private readonly FakeTimeProvider _clock = new(s_now);
    private PimStore _store;
    private readonly StoredCalendar _list;

    public PimStoreDatesTests()
    {
        _clock.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
        _store = PimStore.Open(_db.Path, _clock);
        StoredAccount account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private void Pull(params (string Uid, string[] Lines)[] items) =>
        _store.ApplyPull(_list.Id, [.. items.Select(i => new ItemFromServer($"/cal/tasks/{i.Uid}.ics", "\"1\"", TestIcs.Todo(i.Uid, i.Uid, i.Lines)))],
            [], new CollectionSyncState("t1", null));

    private StoredTask Task(string uid) => _store.GetTasks().Single(t => t.Uid == uid);

    [Fact]
    public void TasksAreInTheOrderTheUserSeesThem()
    {
        Pull(("undated", []),
            ("day", ["DUE;VALUE=DATE:20261208"]),
            ("evening", ["DUE:20261209T020000Z"]), // Dec 8, 9 pm in New York
            ("noon", ["DUE:20261208T120000"]), // floating
            ("berlin", ["DUE;TZID=Europe/Berlin:20261208T160000"]), // 10 am
            ("next", ["DUE;VALUE=DATE:20261209"]),
            ("done", ["STATUS:COMPLETED", "DUE;VALUE=DATE:20261201"]));

        // On one day, timed tasks come before those due by its end.
        Assert.Equal(["berlin", "noon", "evening", "day", "next", "undated", "done"], _store.GetTasks().Select(t => t.Uid!));
    }

    [Fact]
    public void RepeatAfterCompletionCountsFromTheUsersDay()
    {
        Pull(("walk", ["DUE:20261208T020000Z", "RRULE:FREQ=DAILY", TaskRecurrence.RepeatFromProperty + ":COMPLETION"]));
        _store.CompleteTask(Task("walk").ItemId, _clock.GetLocalNow());
        Assert.Equal("2026-12-09T02:00:00Z", Task("walk").Due);
    }

    [Fact]
    public void UpgradingReadsDatesOlderVersionsCouldnt()
    {
        string[] lines = ["DTSTART;TZID=America/New_York:20261208T090000", "DURATION:PT1H"];
        Pull(("duration", lines), ("plain", ["DUE:20261208T120000"]));
        _store.Dispose();
        using (SqliteConnection connection = new($"Data Source={_db.Path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            // As version 8 stored it.
            command.CommandText = "UPDATE tasks SET due = NULL, due_tzid = NULL, due_utc = NULL WHERE summary = 'duration'; PRAGMA user_version = 8;";
            command.ExecuteNonQuery();
        }

        _store = PimStore.Open(_db.Path, _clock);
        Assert.Equal(PimStore.LatestSchemaVersion, _store.SchemaVersion);
        Assert.Equal("2026-12-08T10:00:00", Task("duration").Due);
        Assert.Equal("2026-12-08T15:00:00Z", Task("duration").DueUtc);
        Assert.Equal("2026-12-08T12:00:00", Task("plain").Due);
    }
}
