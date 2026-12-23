using System.Globalization;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Counting every task's subtasks at once gives what <see cref="PimStore.CountSubtasks"/> gives for each.</summary>
public sealed class PimStoreCountsTests : IDisposable
{
    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly StoredCalendar _list;
    private readonly StoredCalendar _other;

    public PimStoreCountsTests()
    {
        _store = PimStore.Open(_db.Path);
        StoredAccount account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        _other = _store.UpsertCollection(account.Id, "/cal/other/", "Other", null, true, false, false);
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private static ItemFromServer Item(string uid, string? parent = null) =>
        new($"/cal/tasks/{uid}.ics", "\"1\"", parent is null ? TestIcs.Todo(uid, uid) : TestIcs.Todo(uid, uid, $"RELATED-TO;RELTYPE=PARENT:{parent}"));

    private void Store(StoredCalendar list, params ItemFromServer[] items) =>
        _store.ApplyPull(list.Id, items, [], new CollectionSyncState("t1", null));

    private long Id(string uid) => _store.FindItemsByUid(uid).Single().Id;

    /// <summary>The batch count of every task, after checking each against the one-at-a-time count.</summary>
    private IReadOnlyDictionary<long, int> Counts()
    {
        IReadOnlyDictionary<long, int> counts = _store.CountAllSubtasks();
        long[] ids = [.. new[] { _list, _other }.SelectMany(l => _store.GetItemStates(l.Id).Values).Select(s => s.Id)];
        Assert.NotEmpty(ids);
        Assert.All(ids, id => Assert.Equal(_store.CountSubtasks(id), counts.GetValueOrDefault(id)));
        return counts;
    }

    [Fact]
    public void CountsAtAnyDepthAndLeavesOutTasksWithoutSubtasks()
    {
        Store(_list, Item("parent"), Item("child", "parent"), Item("second", "parent"), Item("grandchild", "child"), Item("alone"));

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
        Store(_list, Item("parent"), Item("child", "parent"), Item("grandchild", "child"));
        long parent = Id("parent");
        _store.SetLocalState(_list.Id, "/cal/tasks/child.ics", state);

        Assert.Equal(1, Counts()[parent]);
    }

    [Fact]
    public void AParentInAnotherListDoesNotCount()
    {
        Store(_list, Item("parent"));
        Store(_other, Item("child", "parent"));

        Assert.Empty(Counts());
    }

    [Fact]
    public void ALoopEndsAndCountsEachTaskOnce()
    {
        Store(_list, Item("a", "b"), Item("b", "a"), Item("self", "self"));

        Assert.Equal(3, Counts().Count);
    }

    [Fact]
    public void StopsAtTheSameDepth()
    {
        Store(_list, [Item("t0"), .. Enumerable.Range(1, 60).Select(i => Item(Name(i), Name(i - 1)))]);

        Assert.Equal(50, Counts()[Id("t0")]);

        static string Name(int i) => "t" + i.ToString(CultureInfo.InvariantCulture);
    }
}
