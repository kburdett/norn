using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Deleting and moving a task takes its subtasks along (RELATED-TO only links within a list).</summary>
public sealed class PimStoreDeleteMoveTests : IDisposable
{
    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly StoredCalendar _list;
    private readonly StoredCalendar _other;

    public PimStoreDeleteMoveTests()
    {
        _store = PimStore.Open(_db.Path);
        StoredAccount account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        _other = _store.UpsertCollection(account.Id, "/cal/other/", "Other", null, true, false, false);
        _store.ApplyPull(_list.Id, [
            Item("parent"),
            Item("child", "RELATED-TO;RELTYPE=PARENT:parent"),
            Item("grandchild", "RELATED-TO;RELTYPE=PARENT:child"),
            Item("unrelated"),
        ], [], new CollectionSyncState("t1", null));
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private static ItemFromServer Item(string uid, params string[] extra) =>
        new($"/cal/tasks/{uid}.ics", "\"1\"", TestIcs.Todo(uid, uid, extra));

    private StoredItem Get(string uid) => _store.FindItemsByUid(uid).Single();

    [Fact]
    public void CountsSubtasksAtAnyDepth() => Assert.Equal(2, _store.CountSubtasks(Get("parent").Id));

    [Fact]
    public void DeletingATaskDeletesItsSubtasks()
    {
        _store.DeleteTask(Get("parent").Id);

        Assert.Empty(_store.FindItemsByUid("parent"));
        Assert.Empty(_store.FindItemsByUid("child"));
        Assert.Empty(_store.FindItemsByUid("grandchild"));
        Assert.Single(_store.FindItemsByUid("unrelated"));
        Assert.Equal(3, _store.GetPendingChanges(_list.Id, DateTimeOffset.UtcNow).Count(c => c.Operation is OutboxOperation.Delete));
    }

    [Fact]
    public void MovingATaskMovesItsSubtasks()
    {
        _store.MoveTask(Get("parent").Id, _other.Id);

        Assert.All(["parent", "child", "grandchild"], uid => Assert.Equal(_other.Id, Get(uid).CalendarId));
        Assert.Equal(_list.Id, Get("unrelated").CalendarId);
        Assert.Equal(3, _store.GetPendingChanges(_other.Id, DateTimeOffset.UtcNow).Count(c => c.Operation is OutboxOperation.Move));
    }

    [Fact]
    public void TheDetailKnowsItsListAndAccount()
    {
        TaskDetail detail = _store.GetTaskDetail(Get("parent").Id)!;
        Assert.Equal(_list.Id, detail.CalendarId);
        Assert.Equal(_list.AccountId, detail.AccountId);
    }
}
