using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>
/// Changes the store won't make, because they'd lose something: each is refused with a sentence to
/// show, and changes nothing.
/// </summary>
public sealed class PimStoreRefusalsTests : IDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly StoredCalendar _list;
    private readonly StoredCalendar _other;
    private readonly StoredCalendar _readOnly;
    private readonly StoredCalendar _otherAccounts;
    private readonly long _id;

    public PimStoreRefusalsTests()
    {
        _store = PimStore.Open(_db.Path);
        StoredAccount account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        StoredAccount second = _store.UpsertAccount(new Uri("https://other.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        _other = _store.UpsertCollection(account.Id, "/cal/other/", "Other", null, true, false, false);
        _readOnly = _store.UpsertCollection(account.Id, "/cal/shared/", "Shared", null, true, false, true);
        _otherAccounts = _store.UpsertCollection(second.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        _store.ApplyPull(_list.Id, [new ItemFromServer("/cal/tasks/a.ics", "\"1\"", TestIcs.Todo("a", "A"))], [], new CollectionSyncState("t1", null));
        _store.ApplyPull(_readOnly.Id, [new ItemFromServer("/cal/shared/r.ics", "\"1\"", TestIcs.Todo("r", "R"))], [], new CollectionSyncState("t1", null));
        _id = Get("a").Id;
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private StoredItem Get(string uid) => _store.FindItemsByUid(uid).Single();

    private void Rename(long id) => _store.EditTask(id, raw => TaskEdits.Rename(raw, "Renamed", s_now));

    /// <summary>Checks the change is refused for this reason, leaving the task and its pending change as they were.</summary>
    private void AssertRefused(string reason, Action change)
    {
        IReadOnlyList<OutboxSummary> outbox = _store.GetOutbox();
        IReadOnlyList<StoredTask> tasks = _store.GetTasks();

        Assert.Contains(reason, Assert.Throws<StoreRefusalException>(change).Message, StringComparison.Ordinal);

        Assert.Equal(outbox, _store.GetOutbox());
        Assert.Equal(tasks.Select(t => (t.ItemId, t.CalendarId, t.Summary)), _store.GetTasks().Select(t => (t.ItemId, t.CalendarId, t.Summary)));
    }

    [Fact]
    public void WhileAMoveIsWaitingTheTaskCantBeDeletedOrMovedAgain()
    {
        _store.RecordLocalMove(_id, _other.Id);

        AssertRefused("Push it first, then delete", () => _store.DeleteTask(_id));
        AssertRefused("already has a move waiting", () => _store.MoveTask(_id, _list.Id));
        Rename(_id); // an edit is fine: it goes along with the move
        Assert.Equal("move", Assert.Single(_store.GetOutbox()).Operation);
    }

    [Fact]
    public void ATaskCantMoveToAnotherAccountOrToAReadOnlyList()
    {
        AssertRefused("between accounts", () => _store.MoveTask(_id, _otherAccounts.Id));
        AssertRefused("'Shared' is read-only", () => _store.MoveTask(_id, _readOnly.Id));
        AssertRefused("list no longer exists", () => _store.MoveTask(_id, 9999));
    }

    [Fact]
    public void ATaskInAReadOnlyListCantChange()
    {
        long id = Get("r").Id;
        AssertRefused("'Shared' is read-only", () => Rename(id));
        AssertRefused("'Shared' is read-only", () => _store.DeleteTask(id));
        AssertRefused("'Shared' is read-only", () => _store.MoveTask(id, _other.Id));
    }

    [Fact]
    public void MovingATaskToItsOwnListDoesNothing()
    {
        _store.MoveTask(_id, _list.Id);
        Assert.Equal("clean", Get("a").LocalState);
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public void ADeletedTaskCantChange()
    {
        _store.DeleteTask(_id);
        AssertRefused("has been deleted", () => Rename(_id));
        AssertRefused("has been deleted", () => _store.DeleteTask(_id));
        AssertRefused("has been deleted", () => _store.MoveTask(_id, _other.Id));
    }

    [Fact]
    public void AConflictHasToBeResolvedBeforeAnythingElse()
    {
        Rename(_id);
        Assert.True(_store.MarkConflict(_store.GetPendingChanges(_list.Id, s_now).Single(), null, null, "Conflict: gone."));

        AssertRefused("must be resolved first", () => Rename(_id));
        AssertRefused("must be resolved first", () => _store.DeleteTask(_id));
        AssertRefused("must be resolved first", () => _store.MoveTask(_id, _other.Id));
        Assert.False(_store.GetTaskDetail(_id)!.IsEditable);
    }

    [Fact]
    public void ThereMustBeAConflictToResolveAndACopyToApply()
    {
        AssertRefused("no conflict to resolve", () => _store.ResolveConflict(_id, keepMine: true));
        AssertRefused("no conflict copy", () => _store.ApplyConflictCopy(_id, s_now));
        Assert.Null(_store.GetConflict(_id));
    }

    [Fact]
    public void OneRefusedEditLeavesTheOthersOut()
    {
        string renamed = TaskEdits.Rename(Get("a").RawIcs, "Renamed", s_now);
        AssertRefused("read-only", () => _store.RecordLocalEdits([(_id, renamed), (Get("r").Id, renamed)]));
    }
}
