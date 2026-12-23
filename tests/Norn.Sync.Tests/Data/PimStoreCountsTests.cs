using System.Globalization;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Counting every task's subtasks at once gives what <see cref="PimStore.CountSubtasks"/> gives for each.</summary>
public sealed class PimStoreCountsTests : PimStoreTestBase
{
    private readonly StoredCalendar _other;

    public PimStoreCountsTests()
    {
        _other = AddList("Other");
    }

    private static ItemFromServer Item(string uid, string? parent = null) =>
        new($"/cal/tasks/{uid}.ics", "\"1\"", parent is null ? TestIcs.Todo(uid, uid) : TestIcs.Todo(uid, uid, $"RELATED-TO;RELTYPE=PARENT:{parent}"));

    private long Id(string uid) => Get(uid).Id;

    /// <summary>The batch count of every task, after checking each against the one-at-a-time count.</summary>
    private IReadOnlyDictionary<long, int> Counts()
    {
        IReadOnlyDictionary<long, int> counts = Store.CountAllSubtasks();
        long[] ids = [.. new[] { List, _other }.SelectMany(l => Store.GetItemStates(l.Id).Values).Select(s => s.Id)];
        Assert.NotEmpty(ids);
        Assert.All(ids, id => Assert.Equal(Store.CountSubtasks(id), counts.GetValueOrDefault(id)));
        return counts;
    }

    [Fact]
    public void CountsAtAnyDepthAndLeavesOutTasksWithoutSubtasks()
    {
        Pull(Item("parent"), Item("child", "parent"), Item("second", "parent"), Item("grandchild", "child"), Item("alone"));

        IReadOnlyDictionary<long, int> counts = Counts();

        Assert.Equal(3, counts[Id("parent")]);
        Assert.Equal(1, counts[Id("child")]);
        Assert.Equal(2, counts.Count);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("conflict")]
    public void WalksThroughTasksItDoesNotCount(string state)
    {
        Pull(Item("parent"), Item("child", "parent"), Item("grandchild", "child"));
        long parent = Id("parent");
        Store.SetLocalState(List.Id, "/cal/tasks/child.ics", state);

        Assert.Equal(1, Counts()[parent]);
    }

    [Fact]
    public void AParentInAnotherListDoesNotCount()
    {
        Pull(Item("parent"));
        Store.ApplyPull(_other.Id, [Item("child", "parent")], [], new CollectionSyncState("t1", null));

        Assert.Empty(Counts());
    }

    [Fact]
    public void ALoopEndsAndCountsEachTaskOnce()
    {
        Pull(Item("a", "b"), Item("b", "a"), Item("self", "self"));

        Assert.Equal(3, Counts().Count);
    }

    [Fact]
    public void StopsAtTheSameDepth()
    {
        Pull([Item("t0"), .. Enumerable.Range(1, 60).Select(i => Item(Name(i), Name(i - 1)))]);

        Assert.Equal(50, Counts()[Id("t0")]);

        static string Name(int i) => "t" + i.ToString(CultureInfo.InvariantCulture);
    }
}
