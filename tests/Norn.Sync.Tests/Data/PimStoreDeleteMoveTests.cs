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
    public void TheDetailKnowsItsListAndAccount()
    {
        TaskDetail detail = Store.GetTaskDetail(Get("parent").Id)!;
        Assert.Equal(List.Id, detail.CalendarId);
        Assert.Equal(List.AccountId, detail.AccountId);
    }
}
