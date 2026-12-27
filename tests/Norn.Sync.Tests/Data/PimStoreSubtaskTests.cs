using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

public sealed class PimStoreSubtaskTests : PimStoreTestBase
{
    private static readonly DateOnly s_today = new(2026, 12, 2);

    private StoredItem Create(StoredItem parent, string text) =>
        Store.CreateSubtask(parent.Id, "sub", QuickAdd.Parse(text, s_today, []), "America/New_York", Clock.GetUtcNow());

    [Fact]
    public void ASubtaskGoesUnderItsParentInTheSameList()
    {
        AddList("Other");
        Pull(Item("trip"));

        Create(Get("trip"), "Book flights fri p4");

        StoredTask sub = Store.GetTasks().Single(t => t.Uid == "sub");
        Assert.Equal(("trip", List.Id, "Book flights", "2026-12-04"), (sub.ParentUid, sub.CalendarId, sub.Summary, sub.Due));
        Assert.Contains("RELATED-TO;RELTYPE=PARENT:trip", Get("sub").RawIcs, StringComparison.Ordinal);
        Assert.Equal(1, Store.CountSubtasks(Get("trip").Id));
        Assert.Equal("create", Assert.Single(Store.GetOutbox()).Operation);
    }

    [Fact]
    public void AReadOnlyListTakesNoSubtasks()
    {
        Pull(Item("trip"));
        AddList("Tasks", isReadOnly: true);

        Assert.Throws<StoreRefusalException>(() => Create(Get("trip"), "Book flights"));
        Assert.Empty(Store.GetOutbox());
    }

    private string? ParentOf(string uid) => Store.GetTasks().Single(t => t.Uid == uid).ParentUid;

    [Fact]
    public void ATaskGoesUnderAnotherAndBackToTheTop()
    {
        Pull(Item("trip"), Item("book"), Item("seats", "RELATED-TO:book"));

        Store.SetParent(Get("book").Id, Get("trip").Id, Clock.GetUtcNow());
        Assert.Equal(("trip", "book"), (ParentOf("book"), ParentOf("seats"))); // its own subtasks stay
        Assert.Equal("update", Assert.Single(Store.GetOutbox()).Operation);

        Store.SetParent(Get("book").Id, null, Clock.GetUtcNow());
        Assert.Null(ParentOf("book"));
        Assert.DoesNotContain("RELATED-TO", Get("book").RawIcs, StringComparison.Ordinal);
    }

    [Fact]
    public void ATaskCantGoUnderItselfItsSubtasksOrAnotherList()
    {
        StoredCalendar other = AddList("Other");
        Pull(Item("trip"), Item("book", "RELATED-TO:trip"), Item("seats", "RELATED-TO:book"));
        Store.ApplyPull(other.Id, [Item("elsewhere")], [], new CollectionSyncState("t1", null));

        foreach (long parent in new[] { Get("trip").Id, Get("book").Id, Get("seats").Id, Get("elsewhere").Id })
            Assert.Throws<StoreRefusalException>(() => Store.SetParent(Get("trip").Id, parent, Clock.GetUtcNow()));
        Assert.Null(ParentOf("trip"));
    }

    [Fact]
    public void ADeletedTaskTakesNoSubtasks()
    {
        Pull(Item("trip"));
        StoredItem trip = Get("trip");
        Store.DeleteTask(trip.Id);

        Assert.Throws<StoreRefusalException>(() => Create(trip, "Book flights"));
    }
}
