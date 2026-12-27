using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Which completed tasks go on their own, when the user has turned that on. Anything else must stay.</summary>
public sealed class PimStoreOldCompletedTests : PimStoreTestBase
{
    private const string Done = "STATUS:COMPLETED";
    private const string Old = "COMPLETED:20261101T120000Z";
    private const string Recent = "COMPLETED:20261130T120000Z";

    /// <summary>A week before the clock's Dec 2.</summary>
    private DateTimeOffset Cutoff => Clock.GetUtcNow().AddDays(-7);

    private string[] Delete(params string[] keep) => [.. Store.DeleteOldCompleted(Cutoff, keep).Select(d => d.Uid!).Order(StringComparer.Ordinal)];

    [Fact]
    public void OnlyTasksCompletedLongEnoughAgoGo()
    {
        Pull(Item("open"), Item("old", Done, Old), Item("recent", Done, Recent), Item("undated", Done), Item("cancelled", "STATUS:CANCELLED"),
            Item("early", Done, Old, "DTSTART;VALUE=DATE:20261030", "DUE;VALUE=DATE:20261030", "RRULE:FREQ=WEEKLY"));

        Assert.Equal(["old"], Delete());
        Assert.Equal(["cancelled", "early", "open", "recent", "undated"], Store.GetTasks().Select(t => t.Uid!).Order(StringComparer.Ordinal));
        Assert.Equal("delete", Assert.Single(Store.GetOutbox()).Operation); // on the server too
        Assert.Empty(Delete());
    }

    [Fact]
    public void ATaskWaitsForEverythingUnderIt()
    {
        Pull(Item("a", Done, Old), Item("a-open", "RELATED-TO:a"),
            Item("b", Done, Old), Item("b-recent", "RELATED-TO:b", Done, Recent), Item("b-old", "RELATED-TO:b", Done, Old),
            Item("c", Done, Old), Item("c-old", "RELATED-TO:c", Done, Old), Item("c-old-2", "RELATED-TO:c-old", Done, Old));
        Assert.Equal(["b-old", "c", "c-old", "c-old-2"], Delete());
    }

    /// <summary>They're a checklist for each time: they reopen when it moves on.</summary>
    [Fact]
    public void DoneSubtasksOfAnOpenRepeatingTaskStay()
    {
        Pull(Item("monthly", "DTSTART;VALUE=DATE:20261210", "DUE;VALUE=DATE:20261210", "RRULE:FREQ=MONTHLY"),
            Item("step", "RELATED-TO:monthly", Done, Old), Item("detail", "RELATED-TO:step", Done, Old),
            Item("trip"), Item("book", "RELATED-TO:trip", Done, Old));
        Assert.Equal(["book"], Delete());
    }

    [Fact]
    public void ConflictsReadOnlyListsAndTasksBroughtBackStay()
    {
        StoredCalendar shared = AddList("Shared", isReadOnly: true);
        Store.ApplyPull(shared.Id, [Item("theirs", Done, Old)], [], new CollectionSyncState("t1", null));
        Pull(Item("conflict", Done, Old), Item("kept", Done, Old), Item("parent", Done, Old), Item("sub", "RELATED-TO:parent", Done, Old));
        SetLocalState("conflict", LocalStates.Conflict);
        SetLocalState("sub", LocalStates.Conflict);
        Assert.Empty(Delete("kept"));
    }

    [Fact]
    public void WhatWentCanBePutBack()
    {
        Pull(Item("old", Done, Old), Item("sub", "RELATED-TO:old", Done, Old));
        Store.RestoreDeleted(Store.DeleteOldCompleted(Cutoff, []), Clock.GetUtcNow());
        Assert.Equal(["old", "sub"], Store.GetTasks().Select(t => t.Uid!).Order(StringComparer.Ordinal));
    }
}
