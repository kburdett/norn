using Microsoft.Data.Sqlite;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Stored reminders: open tasks only, kept current by edits, and filled in on upgrade.</summary>
public sealed class PimStoreRemindersTests : IDisposable
{
    private const string Before30 = "BEGIN:VALARM\r\nTRIGGER;RELATED=END:-PT30M\r\nACTION:DISPLAY\r\nDESCRIPTION:x\r\nEND:VALARM";

    private readonly TempDatabase _db = new();
    private PimStore _store;
    private readonly StoredCalendar _list;

    public PimStoreRemindersTests()
    {
        _store = PimStore.Open(_db.Path);
        StoredAccount account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        _store.ApplyPull(_list.Id, [
            Item("open", "DUE:20261209T140000Z", Before30),
            Item("done", "STATUS:COMPLETED", "DUE:20261209T140000Z", Before30),
            Item("none", "DUE:20261209T140000Z"),
        ], [], new CollectionSyncState("t1", null));
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private static ItemFromServer Item(string uid, params string[] extra) =>
        new($"/cal/tasks/{uid}.ics", "\"1\"", TestIcs.Todo(uid, uid, extra));

    [Fact]
    public void OnlyOpenTasksRemind()
    {
        ReminderSource reminder = Assert.Single(_store.GetReminders());
        Assert.Equal("open", reminder.Uid);
        Assert.Equal("Tasks", reminder.ListName);
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 13, 30, 0, TimeSpan.Zero), reminder.FireAt(TimeZoneInfo.Utc));
    }

    [Fact]
    public void OpenTaskUidsLeaveOutCompletedAndDeletedTasks()
    {
        Assert.Equal(["none", "open"], _store.GetOpenTaskUids().Order(StringComparer.Ordinal));
        _store.RecordLocalDelete(_store.FindItemsByUid("none").Single().Id);
        Assert.Equal(["open"], _store.GetOpenTaskUids());
    }

    [Fact]
    public void AnEditThatRemovesTheReminderRemovesItHere()
    {
        long id = _store.FindItemsByUid("open").Single().Id;
        _store.RecordLocalEdit(id, TestIcs.Todo("open", "open", "DUE:20261209T140000Z"));
        Assert.Empty(_store.GetReminders());
    }

    [Fact]
    public void UpgradingFillsInRemindersStoredBeforeTheTableExisted()
    {
        _store.Dispose();
        using (SqliteConnection connection = new($"Data Source={_db.Path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DROP TABLE agent_activity_items; DROP TABLE agent_activity; DROP TABLE alarms; PRAGMA user_version = 6;";
            command.ExecuteNonQuery();
        }

        _store = PimStore.Open(_db.Path);
        Assert.Equal(PimStore.LatestSchemaVersion, _store.SchemaVersion);
        Assert.Equal("open", Assert.Single(_store.GetReminders()).Uid);
    }
}
