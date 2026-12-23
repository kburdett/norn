using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>
/// Changes the store won't make, because they'd lose something: each is refused with a sentence to
/// show, and changes nothing.
/// </summary>
public sealed class PimStoreRefusalsTests : PimStoreTestBase
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    private readonly StoredCalendar _other;
    private readonly StoredCalendar _readOnly;
    private readonly StoredCalendar _otherAccounts;
    private readonly long _id;

    public PimStoreRefusalsTests()
    {
        StoredAccount second = Store.UpsertAccount(new Uri("https://other.example.com/"), "norn", null, null);
        _other = AddList("Other");
        _readOnly = AddList("Shared", isReadOnly: true);
        _otherAccounts = AddList("Tasks", second);
        Pull(Item("a"));
        Store.ApplyPull(_readOnly.Id, [new ItemFromServer("/cal/shared/r.ics", "\"1\"", TestIcs.Todo("r", "R"))], [], new CollectionSyncState("t1", null));
        _id = Get("a").Id;
    }

    private void Rename(long id) => Store.EditTask(id, raw => TaskEdits.Rename(raw, "Renamed", s_now));

    /// <summary>Checks the change is refused for this reason, leaving the task and its pending change as they were.</summary>
    private void AssertRefused(string reason, Action change)
    {
        IReadOnlyList<OutboxSummary> outbox = Store.GetOutbox();
        IReadOnlyList<StoredTask> tasks = Store.GetTasks();

        Assert.Contains(reason, Assert.Throws<StoreRefusalException>(change).Message, StringComparison.Ordinal);

        Assert.Equal(outbox, Store.GetOutbox());
        Assert.Equal(tasks.Select(t => (t.ItemId, t.CalendarId, t.Summary)), Store.GetTasks().Select(t => (t.ItemId, t.CalendarId, t.Summary)));
    }

    [Fact]
    public void WhileAMoveIsWaitingTheTaskCantBeDeletedOrMovedAgain()
    {
        Store.RecordLocalMove(_id, _other.Id);

        AssertRefused("Push it first, then delete", () => Store.DeleteTask(_id));
        AssertRefused("already has a move waiting", () => Store.MoveTask(_id, List.Id));
        Rename(_id); // an edit is fine: it goes along with the move
        Assert.Equal("move", Assert.Single(Store.GetOutbox()).Operation);
    }

    [Fact]
    public void ATaskCantMoveToAnotherAccountOrToAReadOnlyList()
    {
        AssertRefused("between accounts", () => Store.MoveTask(_id, _otherAccounts.Id));
        AssertRefused("'Shared' is read-only", () => Store.MoveTask(_id, _readOnly.Id));
        AssertRefused("list no longer exists", () => Store.MoveTask(_id, 9999));
    }

    [Fact]
    public void ATaskInAReadOnlyListCantChange()
    {
        long id = Get("r").Id;
        AssertRefused("'Shared' is read-only", () => Rename(id));
        AssertRefused("'Shared' is read-only", () => Store.DeleteTask(id));
        AssertRefused("'Shared' is read-only", () => Store.MoveTask(id, _other.Id));
    }

    [Fact]
    public void MovingATaskToItsOwnListDoesNothing()
    {
        Store.MoveTask(_id, List.Id);
        Assert.Equal("clean", Get("a").LocalState);
        Assert.Empty(Store.GetOutbox());
    }

    [Fact]
    public void ADeletedTaskCantChange()
    {
        Store.DeleteTask(_id);
        AssertRefused("has been deleted", () => Rename(_id));
        AssertRefused("has been deleted", () => Store.DeleteTask(_id));
        AssertRefused("has been deleted", () => Store.MoveTask(_id, _other.Id));
    }

    [Fact]
    public void AConflictHasToBeResolvedBeforeAnythingElse()
    {
        Rename(_id);
        Assert.True(Store.MarkConflict(Store.GetPendingChanges(List.Id, s_now).Single(), null, null, "Conflict: gone."));

        AssertRefused("must be resolved first", () => Rename(_id));
        AssertRefused("must be resolved first", () => Store.DeleteTask(_id));
        AssertRefused("must be resolved first", () => Store.MoveTask(_id, _other.Id));
        Assert.False(Store.GetTaskDetail(_id)!.IsEditable);
    }

    [Fact]
    public void ThereMustBeAConflictToResolveAndACopyToApply()
    {
        AssertRefused("no conflict to resolve", () => Store.ResolveConflict(_id, keepMine: true));
        AssertRefused("no conflict copy", () => Store.ApplyConflictCopy(_id, s_now));
        Assert.Null(Store.GetConflict(_id));
    }

    [Fact]
    public void OneRefusedEditLeavesTheOthersOut()
    {
        string renamed = TaskEdits.Rename(Get("a").RawIcs, "Renamed", s_now);
        AssertRefused("read-only", () => Store.RecordLocalEdits([(_id, renamed), (Get("r").Id, renamed)]));
    }
}
