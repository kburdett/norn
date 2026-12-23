using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Putting things back: edits, deletes and moves (design: "Undo").</summary>
public sealed class PimStoreUndoTests : IDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 2, 9, 0, 0, TimeSpan.FromHours(-5));

    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly StoredCalendar _list;
    private readonly StoredCalendar _other;

    public PimStoreUndoTests()
    {
        _store = PimStore.Open(_db.Path);
        StoredAccount account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        _other = _store.UpsertCollection(account.Id, "/cal/other/", "Other", null, true, false, false);
        _store.ApplyPull(_list.Id, [
            Item("parent", "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261202", "RRULE:FREQ=WEEKLY"),
            Item("child", "STATUS:COMPLETED", "RELATED-TO;RELTYPE=PARENT:parent"),
        ], [], new CollectionSyncState("t1", null));
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private static ItemFromServer Item(string uid, params string[] extra) => new($"/cal/tasks/{uid}.ics", "\"1\"", TestIcs.Todo(uid, uid, extra));

    private StoredItem Get(string uid) => _store.FindItemsByUid(uid).Single();

    private TaskFields Fields(string uid) => IcsItemParser.Parse(Get(uid).RawIcs).Task!;

    [Fact]
    public void UndoingARecurringCompletionPutsBackTheDateAndTheSubtask()
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Get("parent").Id, withSubtasks: true);
        _store.CompleteTask(Get("parent").Id, s_now); // moves on a week; reopens the child
        Assert.Equal("2026-12-09", Fields("parent").Due!.Value);
        Assert.Equal("NEEDS-ACTION", Fields("child").Status);

        _store.RestoreEdits(before, s_now);

        Assert.Equal("2026-12-02", Fields("parent").Due!.Value);
        Assert.Equal("COMPLETED", Fields("child").Status);
        Assert.Equal("dirty", Get("parent").LocalState); // a normal edit, so it syncs
        // A new revision, not the old one: SEQUENCE keeps going up (completing made it 1).
        Assert.Contains("SEQUENCE:2", Get("parent").RawIcs, StringComparison.Ordinal);
    }

    [Fact]
    public void UndoingAnUnpushedDeleteCancelsIt()
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Get("parent").Id, withSubtasks: true);
        _store.DeleteTask(Get("parent").Id);
        Assert.Empty(_store.FindItemsByUid("parent"));

        _store.RestoreDeleted(before, s_now);

        Assert.Equal("dirty", Get("parent").LocalState);
        Assert.Equal("COMPLETED", Fields("child").Status);
        Assert.All(_store.GetPendingChanges(_list.Id, s_now), c => Assert.IsType<OutboxOperation.Update>(c.Operation));
    }

    [Fact]
    public void UndoingADeleteAlreadyOnTheServerRecreatesTheTask()
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Get("parent").Id, withSubtasks: false);
        _store.DeleteTask(Get("parent").Id);
        foreach (OutboxEntry change in _store.GetPendingChanges(_list.Id, s_now)) _store.CompleteDelete(change); // pushed

        _store.RestoreDeleted(before.Take(1), s_now);

        Assert.Equal("new", Get("parent").LocalState);
        Assert.IsType<OutboxOperation.Create>(Assert.Single(_store.GetPendingChanges(_list.Id, s_now), c => c.ItemId == Get("parent").Id).Operation);
    }

    [Fact]
    public void UndoingAnUnpushedMoveCancelsIt()
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Get("parent").Id, withSubtasks: true);
        string oldHref = Get("parent").Href;
        _store.MoveTask(Get("parent").Id, _other.Id);

        _store.UndoMove(before);

        Assert.Equal(_list.Id, Get("parent").CalendarId);
        Assert.Equal(oldHref, Get("parent").Href);
        Assert.Equal(_list.Id, Get("child").CalendarId);
        Assert.DoesNotContain(_store.GetPendingChanges(_list.Id, s_now), c => c.Operation is OutboxOperation.Move);
    }

    [Fact]
    public void UndoingAMoveAlreadyOnTheServerMovesTheTaskBack()
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Get("parent").Id, withSubtasks: true);
        _store.MoveTask(Get("parent").Id, _other.Id);
        foreach (OutboxEntry change in _store.GetPendingChanges(_other.Id, s_now))
        {
            Assert.True(_store.CompleteMoveUpload(change, "\"2\""));
            _store.CompletePush(change, "\"2\"", serverIcs: null);
        }
        Assert.Empty(_store.GetOutbox()); // the move is done

        _store.UndoMove(before);

        Assert.All(["parent", "child"], uid => Assert.Equal((_list.Id, $"/cal/tasks/{uid}.ics"), (Get(uid).CalendarId, Get(uid).Href)));
        Assert.All(_store.GetPendingChanges(_list.Id, s_now), change =>
        {
            OutboxOperation.Move move = Assert.IsType<OutboxOperation.Move>(change.Operation);
            Assert.StartsWith("/cal/other/", move.SourceHref, StringComparison.Ordinal);
            Assert.Equal("\"2\"", move.BaseETag);
        });
    }

    [Fact]
    public void AMoveHalfwayToTheServerCantBeUndoneUntilItsFinished()
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Get("child").Id, withSubtasks: false);
        _store.MoveTask(Get("child").Id, _other.Id);
        _store.CompleteMoveUpload(_store.GetPendingChanges(_other.Id, s_now).Single(), "\"2\"");

        Assert.Throws<StoreRefusalException>(() => _store.UndoMove(before));
        Assert.Equal(_other.Id, Get("child").CalendarId);
    }

    [Fact]
    public void UndoingSkipsTasksThatAreGone()
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Get("child").Id, withSubtasks: false);
        _store.DeleteTask(Get("child").Id);
        _store.CompleteDelete(_store.GetPendingChanges(_list.Id, s_now).Single());

        _store.RestoreEdits(before, s_now);
        _store.UndoMove(before);

        Assert.Empty(_store.FindItemsByUid("child"));
        Assert.Empty(_store.GetOutbox());
    }

    [Fact]
    public void RestoringTheSameTextAgainDoesNothing()
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(Get("parent").Id, withSubtasks: false);
        _store.RestoreEdits(before, s_now);
        Assert.Equal("clean", Get("parent").LocalState);
    }
}
