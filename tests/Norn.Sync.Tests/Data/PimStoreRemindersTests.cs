using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Stored reminders: open tasks only, kept current by edits, and filled in on upgrade.</summary>
public sealed class PimStoreRemindersTests : PimStoreTestBase
{
    private const string Before30 = "BEGIN:VALARM\r\nTRIGGER;RELATED=END:-PT30M\r\nACTION:DISPLAY\r\nDESCRIPTION:x\r\nEND:VALARM";


    public PimStoreRemindersTests()
    {
        Pull(
            Item("open", "DUE:20261209T140000Z", Before30),
            Item("done", "STATUS:COMPLETED", "DUE:20261209T140000Z", Before30),
            Item("none", "DUE:20261209T140000Z"));
    }

    [Fact]
    public void OnlyOpenTasksRemind()
    {
        ReminderSource reminder = Assert.Single(Store.GetReminders());
        Assert.Equal("open", reminder.Uid);
        Assert.Equal("Tasks", reminder.ListName);
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 13, 30, 0, TimeSpan.Zero), reminder.FireAt(TimeZoneInfo.Utc));
    }

    [Fact]
    public void OpenTaskUidsLeaveOutCompletedAndDeletedTasks()
    {
        Assert.Equal(["none", "open"], Store.GetOpenTaskUids().Order(StringComparer.Ordinal));
        Store.RecordLocalDelete(Store.FindItemsByUid("none").Single().Id);
        Assert.Equal(["open"], Store.GetOpenTaskUids());
    }

    [Fact]
    public void AnEditThatRemovesTheReminderRemovesItHere()
    {
        long id = Store.FindItemsByUid("open").Single().Id;
        Store.RecordLocalEdit(id, TestIcs.Todo("open", "open", "DUE:20261209T140000Z"));
        Assert.Empty(Store.GetReminders());
    }

    [Fact]
    public void UpgradingFillsInRemindersStoredBeforeTheTableExisted()
    {
        Reopen("DROP TABLE agent_activity_items; DROP TABLE agent_activity; DROP TABLE alarms; PRAGMA user_version = 6;");
        Assert.Equal(PimStore.LatestSchemaVersion, Store.SchemaVersion);
        Assert.Equal("open", Assert.Single(Store.GetReminders()).Uid);
    }
}
