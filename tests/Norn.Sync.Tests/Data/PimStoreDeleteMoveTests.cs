using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Deleting and moving a task takes its subtasks along (RELATED-TO only links within a list).</summary>
public sealed class PimStoreDeleteMoveTests : PimStoreTestBase
{
    private readonly StoredCalendar _other;

    public PimStoreDeleteMoveTests()
    {
        _other = AddList("Other");
        Pull(
            Item("parent"),
            Item("child", "RELATED-TO;RELTYPE=PARENT:parent"),
            Item("grandchild", "RELATED-TO;RELTYPE=PARENT:child"),
            Item("unrelated"));
    }

    [Fact]
    public void CountsSubtasksAtAnyDepth() => Assert.Equal(2, Store.CountSubtasks(Get("parent").Id));

    [Fact]
    public void DeletingATaskDeletesItsSubtasks()
    {
        Store.DeleteTask(Get("parent").Id);

        Assert.Empty(Store.FindItemsByUid("parent"));
        Assert.Empty(Store.FindItemsByUid("child"));
        Assert.Empty(Store.FindItemsByUid("grandchild"));
        Assert.Single(Store.FindItemsByUid("unrelated"));
        Assert.Equal(3, Store.GetPendingChanges(List.Id, Clock.GetUtcNow()).Count(c => c.Operation is OutboxOperation.Delete));
    }

    [Fact]
    public void MovingATaskMovesItsSubtasks()
    {
        Store.MoveTask(Get("parent").Id, _other.Id);

        Assert.All(["parent", "child", "grandchild"], uid => Assert.Equal(_other.Id, Get(uid).CalendarId));
        Assert.Equal(List.Id, Get("unrelated").CalendarId);
        Assert.Equal(3, Store.GetPendingChanges(_other.Id, Clock.GetUtcNow()).Count(c => c.Operation is OutboxOperation.Move));
    }

    [Fact]
    public void ATreeThatCantAllMoveOrGoStaysWhole()
    {
        // The parent's move has been pushed, but not its subtasks' yet.
        Store.MoveTask(Get("parent").Id, _other.Id);
        Store.CompletePush(Store.GetPendingChanges(_other.Id, Clock.GetUtcNow()).Single(c => c.Uid == "parent"), "\"2\"", null);

        Assert.Throws<StoreRefusalException>(() => Store.MoveTask(Get("parent").Id, List.Id));
        Assert.Throws<StoreRefusalException>(() => Store.DeleteTask(Get("parent").Id));

        Assert.All(["parent", "child", "grandchild"], uid => Assert.Equal(_other.Id, Get(uid).CalendarId));
        Assert.DoesNotContain(Store.GetPendingChanges(_other.Id, Clock.GetUtcNow()), c => c.Uid == "parent");
    }

    [Fact]
    public async Task AWritersOperationIsSavedWholeOrNotAtAll()
    {
        StoreWriter writer = new(Store);
        long unrelated = Get("unrelated").Id;

        await Assert.ThrowsAsync<StoreRefusalException>(() => writer.RunAsync(s =>
        {
            s.DeleteTask(unrelated);
            s.MoveTask(Get("parent").Id, targetCalendarId: 999);
        }, TestContext.Current.CancellationToken));
        Assert.Single(Store.FindItemsByUid("unrelated"));
        Assert.Empty(Store.GetOutbox());

        await writer.RunAsync(s => s.DeleteTask(unrelated), TestContext.Current.CancellationToken); // nothing is left open
        Assert.Empty(Store.FindItemsByUid("unrelated"));
    }

    [Fact]
    public void APartThatFailedCantBeIgnored()
    {
        long unrelated = Get("unrelated").Id;
        Assert.Throws<InvalidOperationException>(() => Store.AllOrNothing(() =>
        {
            Store.DeleteTask(unrelated);
            return Record.Exception(() => Store.AllOrNothing<int>(() => throw new FormatException()));
        }));
        Assert.Single(Store.FindItemsByUid("unrelated"));
    }

    [Fact]
    public void UndoingADeleteIsAllOrNothing()
    {
        IReadOnlyList<ItemSnapshot> before = Store.Snapshot(Get("parent").Id, withSubtasks: true);
        Store.DeleteTask(Get("parent").Id);

        Assert.Throws<StoreRefusalException>(() => Store.RestoreDeleted(
            [before[0], before[1] with { ItemId = 0, Uid = "never-here", CalendarId = 999 }], Clock.GetUtcNow()));

        Assert.Empty(Store.FindItemsByUid("parent"));
    }

    [Fact]
    public void TheDetailKnowsItsListAndAccount()
    {
        TaskDetail detail = Store.GetTaskDetail(Get("parent").Id)!;
        Assert.Equal(List.Id, detail.CalendarId);
        Assert.Equal(List.AccountId, detail.AccountId);
    }
}
