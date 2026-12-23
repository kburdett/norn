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

    [Fact]
    public void ADeletedTaskTakesNoSubtasks()
    {
        Pull(Item("trip"));
        StoredItem trip = Get("trip");
        Store.DeleteTask(trip.Id);

        Assert.Throws<StoreRefusalException>(() => Create(trip, "Book flights"));
    }
}
