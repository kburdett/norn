using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Sync.Tests.Data;

/// <summary>Completing through the store: subtasks reopen when a recurring parent advances (corpus round 1, G and H).</summary>
public sealed class PimStoreCompletionTests : IDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 11, 27, 15, 0, 0, TimeSpan.FromHours(-5));

    private readonly TempDatabase _db = new();
    private readonly PimStore _store;
    private readonly StoredCalendar _list;

    public PimStoreCompletionTests()
    {
        _store = PimStore.Open(_db.Path);
        StoredAccount account = _store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        _list = _store.UpsertCollection(account.Id, "/cal/tasks/", "Tasks", null, true, false, false);
        _store.ApplyPull(_list.Id, [
            Item("g", "STATUS:NEEDS-ACTION", "DUE;VALUE=DATE:20261130", "RRULE:FREQ=WEEKLY"),
            Item("h", "STATUS:COMPLETED", "COMPLETED:20261127T195000Z", "PERCENT-COMPLETE:100", "RELATED-TO;RELTYPE=PARENT:g"),
            Item("h2", "STATUS:COMPLETED", "RELATED-TO;RELTYPE=PARENT:h"),
            Item("open", "STATUS:NEEDS-ACTION", "RELATED-TO;RELTYPE=PARENT:g"),
            Item("once", "STATUS:NEEDS-ACTION"),
            Item("once-sub", "STATUS:COMPLETED", "RELATED-TO;RELTYPE=PARENT:once"),
        ], [], new CollectionSyncState("t1", null));
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private static ItemFromServer Item(string uid, params string[] extra) =>
        new($"/cal/tasks/{uid}.ics", "\"1\"", TestIcs.Todo(uid, uid, extra));

    private StoredItem Get(string uid) => _store.FindItemsByUid(uid).Single();

    private string? Status(string uid) => IcsItemParser.Parse(Get(uid).RawIcs).Task!.Status;

    [Fact]
    public void AdvancingARecurringTaskReopensItsCompletedSubtasksAtAnyDepth()
    {
        CompletionOutcome outcome = _store.CompleteTask(Get("g").Id, s_now);

        Assert.Equal(CompletionOutcome.Advanced, outcome);
        Assert.Equal("2026-12-07", IcsItemParser.Parse(Get("g").RawIcs).Task!.Due!.Value);
        Assert.Equal("NEEDS-ACTION", Status("h"));
        Assert.Equal("NEEDS-ACTION", Status("h2"));
        Assert.Equal("dirty", Get("h").LocalState);
        Assert.Equal("clean", Get("open").LocalState);

        // Three pending changes: the parent and the two reopened subtasks.
        Assert.Equal(3, _store.GetPendingChanges(_list.Id, s_now).Count);
    }

    [Fact]
    public void UncheckingReopensOnTheSameDate()
    {
        _store.ReopenTask(Get("h").Id, s_now);

        TaskFields task = IcsItemParser.Parse(Get("h").RawIcs).Task!;
        Assert.Equal("NEEDS-ACTION", task.Status);
        Assert.Null(task.CompletedUtc);
        Assert.Null(task.PercentComplete);
        Assert.Equal("dirty", Get("h").LocalState);
    }

    [Fact]
    public void TasksSayWhetherTheirListIsReadOnly()
    {
        StoredCalendar shared = _store.UpsertCollection(_list.AccountId, "/cal/shared/", "Shared", null, true, false, isReadOnly: true);
        _store.ApplyPull(shared.Id, [new ItemFromServer("/cal/shared/x.ics", "\"1\"", TestIcs.Todo("x", "x"))], [], new CollectionSyncState("t1", null));

        Assert.True(_store.GetTasks(shared.Id).Single().IsReadOnly);
        Assert.False(_store.GetTasks(_list.Id)[0].IsReadOnly);
        Assert.Throws<InvalidOperationException>(() => _store.CompleteTask(_store.FindItemsByUid("x").Single().Id, s_now));
    }

    [Fact]
    public void CompletingAOneOffTaskLeavesItsSubtasksAlone()
    {
        Assert.Equal(CompletionOutcome.Completed, _store.CompleteTask(Get("once").Id, s_now));
        Assert.Equal("COMPLETED", Status("once"));
        Assert.Equal("COMPLETED", Status("once-sub"));
        Assert.Equal("clean", Get("once-sub").LocalState);
    }
}
