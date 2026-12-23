using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Putting things back: edits, deletes and moves (design: "Undo").</summary>
public sealed class PimStoreUndoTests : PimStoreTestBase
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 2, 9, 0, 0, TimeSpan.FromHours(-5));

    private readonly StoredCalendar _other;

    public PimStoreUndoTests()
    {
        _other = AddList("Other");
        Pull(
            Item("parent", "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261202", "RRULE:FREQ=WEEKLY"),
            Item("child", "STATUS:COMPLETED", "RELATED-TO;RELTYPE=PARENT:parent"));
    }

    private TaskFields Fields(string uid) => IcsItemParser.Parse(Get(uid).RawIcs).Task!;

    [Fact]
    public void UndoingARecurringCompletionPutsBackTheDateAndTheSubtask()
    {
        IReadOnlyList<ItemSnapshot> before = Store.Snapshot(Get("parent").Id, withSubtasks: true);
        Store.CompleteTask(Get("parent").Id, s_now); // moves on a week; reopens the child
        Assert.Equal("2026-12-09", Fields("parent").Due!.Value);
        Assert.Equal("NEEDS-ACTION", Fields("child").Status);

        Store.RestoreEdits(before, s_now);

        Assert.Equal("2026-12-02", Fields("parent").Due!.Value);
        Assert.Equal("COMPLETED", Fields("child").Status);
        Assert.Equal("dirty", Get("parent").LocalState); // a normal edit, so it syncs
        // A new revision, not the old one: SEQUENCE keeps going up (completing made it 1).
        Assert.Contains("SEQUENCE:2", Get("parent").RawIcs, StringComparison.Ordinal);
    }

    [Fact]
    public void UndoingAnUnpushedDeleteCancelsIt()
    {
        IReadOnlyList<ItemSnapshot> before = Store.Snapshot(Get("parent").Id, withSubtasks: true);
        Store.DeleteTask(Get("parent").Id);
        Assert.Empty(Store.FindItemsByUid("parent"));

        Store.RestoreDeleted(before, s_now);

        Assert.Equal("dirty", Get("parent").LocalState);
        Assert.Equal("COMPLETED", Fields("child").Status);
        Assert.All(Store.GetPendingChanges(List.Id, s_now), c => Assert.IsType<OutboxOperation.Update>(c.Operation));
    }

    [Fact]
    public void UndoingADeleteAlreadyOnTheServerRecreatesTheTask()
    {
        IReadOnlyList<ItemSnapshot> before = Store.Snapshot(Get("parent").Id, withSubtasks: false);
        Store.DeleteTask(Get("parent").Id);
        foreach (OutboxEntry change in Store.GetPendingChanges(List.Id, s_now)) Store.CompleteDelete(change); // pushed

        Store.RestoreDeleted(before.Take(1), s_now);

        Assert.Equal("new", Get("parent").LocalState);
        Assert.IsType<OutboxOperation.Create>(Assert.Single(Store.GetPendingChanges(List.Id, s_now), c => c.ItemId == Get("parent").Id).Operation);
    }

    [Fact]
    public void UndoingAnUnpushedMoveCancelsIt()
    {
        IReadOnlyList<ItemSnapshot> before = Store.Snapshot(Get("parent").Id, withSubtasks: true);
        string oldHref = Get("parent").Href;
        Store.MoveTask(Get("parent").Id, _other.Id);

        Store.UndoMove(before);

        Assert.Equal(List.Id, Get("parent").CalendarId);
        Assert.Equal(oldHref, Get("parent").Href);
        Assert.Equal(List.Id, Get("child").CalendarId);
        Assert.DoesNotContain(Store.GetPendingChanges(List.Id, s_now), c => c.Operation is OutboxOperation.Move);
    }

    [Fact]
    public void UndoingAMoveAlreadyOnTheServerMovesTheTaskBack()
    {
        IReadOnlyList<ItemSnapshot> before = Store.Snapshot(Get("parent").Id, withSubtasks: true);
        Store.MoveTask(Get("parent").Id, _other.Id);
        foreach (OutboxEntry change in Store.GetPendingChanges(_other.Id, s_now))
        {
            Assert.True(Store.CompleteMoveUpload(change, "\"2\""));
            Store.CompletePush(change, "\"2\"", serverIcs: null);
        }
        Assert.Empty(Store.GetOutbox()); // the move is done

        Store.UndoMove(before);

        Assert.All(["parent", "child"], uid => Assert.Equal((List.Id, $"/cal/tasks/{uid}.ics"), (Get(uid).CalendarId, Get(uid).Href)));
        Assert.All(Store.GetPendingChanges(List.Id, s_now), change =>
        {
            OutboxOperation.Move move = Assert.IsType<OutboxOperation.Move>(change.Operation);
            Assert.StartsWith("/cal/other/", move.SourceHref, StringComparison.Ordinal);
            Assert.Equal("\"2\"", move.BaseETag);
        });
    }

    [Fact]
    public void AMoveHalfwayToTheServerCantBeUndoneUntilItsFinished()
    {
        IReadOnlyList<ItemSnapshot> before = Store.Snapshot(Get("child").Id, withSubtasks: false);
        Store.MoveTask(Get("child").Id, _other.Id);
        Store.CompleteMoveUpload(Store.GetPendingChanges(_other.Id, s_now).Single(), "\"2\"");

        Assert.Throws<StoreRefusalException>(() => Store.UndoMove(before));
        Assert.Equal(_other.Id, Get("child").CalendarId);
    }

    [Fact]
    public void UndoingSkipsTasksThatAreGone()
    {
        IReadOnlyList<ItemSnapshot> before = Store.Snapshot(Get("child").Id, withSubtasks: false);
        Store.DeleteTask(Get("child").Id);
        Store.CompleteDelete(Store.GetPendingChanges(List.Id, s_now).Single());

        Store.RestoreEdits(before, s_now);
        Store.UndoMove(before);

        Assert.Empty(Store.FindItemsByUid("child"));
        Assert.Empty(Store.GetOutbox());
    }

    [Fact]
    public void RestoringTheSameTextAgainDoesNothing()
    {
        IReadOnlyList<ItemSnapshot> before = Store.Snapshot(Get("parent").Id, withSubtasks: false);
        Store.RestoreEdits(before, s_now);
        Assert.Equal("clean", Get("parent").LocalState);
    }
}
