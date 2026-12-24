using System.Text.Json;
using ModelContextProtocol.Client;
using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Agent.Tests;

/// <summary>Huginn's write tools, the agent activity they record, and undoing from it.</summary>
public sealed class WriteToolsTests : IAsyncLifetime
{
    private static readonly DateTimeOffset s_later = HuginnSession.Now.AddMinutes(5);

    private HuginnSession _session = null!;

    public async ValueTask InitializeAsync() => _session = await HuginnSession.StartAsync(writable: true);

    public ValueTask DisposeAsync() => _session.DisposeAsync();

    private PimStore Store => _session.Store;

    private Task<JsonElement> GetAsync(string uid) => _session.ResultAsync("get_task", $$"""{"uid":"{{uid}}"}""");

    private AgentActivity Latest() => Store.GetAgentActivity(1).Single();

    [Fact]
    public async Task OffersWriteToolsThatDontDelete()
    {
        IList<McpClientTool> tools = await _session.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["complete_task", "create_task", "get_task", "list_task_lists", "move_task", "reopen_task", "search_tasks", "update_task"],
            tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        foreach (McpClientTool write in tools.Where(t => t.Name is "create_task" or "update_task" or "complete_task" or "reopen_task" or "move_task"))
        {
            Assert.False(write.ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.False(write.ProtocolTool.Annotations?.DestructiveHint);
        }
        Assert.Contains("undo", _session.Client.ServerInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddsATaskWithEveryField()
    {
        JsonElement result = await _session.ResultAsync("create_task", """
            {"title":"Book dentist","list":"Work","due":"2026-12-28T09:30","priority":"high",
             "notes":"Ask about the crown","categories":["Health","health"," "],"repeat":"FREQ=YEARLY"}
            """);
        Assert.Equal("Added “Book dentist” to Work", result.GetProperty("done").GetString());
        string uid = result.GetProperty("task").GetProperty("uid").GetString()!;

        JsonElement task = await GetAsync(uid);
        Assert.Equal("Book dentist", task.GetProperty("title").GetString());
        Assert.Equal(_session.WorkId, task.GetProperty("listId").GetInt64());
        Assert.Equal("2026-12-28T09:30", task.GetProperty("due").GetString());
        Assert.Equal("2026-12-28T09:30", task.GetProperty("start").GetString()); // a repeating task starts when it's due
        Assert.Equal("high", task.GetProperty("priority").GetString());
        Assert.Equal("Ask about the crown", task.GetProperty("notes").GetString());
        Assert.Equal(["Health"], task.GetProperty("categories").EnumerateArray().Select(c => c.GetString()));
        Assert.StartsWith("Every year", task.GetProperty("repeat").GetString(), StringComparison.Ordinal);
        Assert.True(task.GetProperty("pendingSync").GetBoolean());

        // Written in the user's zone, so other apps see 09:30 local too.
        string raw = Store.FindItemsByUid(uid).Single().RawIcs;
        Assert.Contains("DUE;TZID=Europe/Paris:20261228T093000", raw, StringComparison.Ordinal);
        Assert.Single(Store.GetOutbox(), o => o.Operation == "create");
    }

    [Fact]
    public async Task ATaskInAnotherZoneIsReadAndChangedInLocalTime()
    {
        string raw = TestIcs.Todo("call", "Call New York", "DUE;TZID=America/New_York:20270701T090000");
        Store.RecordLocalCreate(_session.WorkId, "call", raw);

        // Summer in Paris, though it's winter now.
        Assert.Equal("2027-07-01T15:00", (await GetAsync("call")).GetProperty("due").GetString());

        await _session.ResultAsync("update_task", """{"uid":"call","due":"2027-07-02T16:00"}""");
        Assert.Contains("DUE;TZID=America/New_York:20270702T100000", Store.FindItemsByUid("call").Single().RawIcs, StringComparison.Ordinal);
        Assert.Equal("2027-07-02T16:00", (await GetAsync("call")).GetProperty("due").GetString());
    }

    [Fact]
    public async Task AddsToTheFirstWritableListByDefault()
    {
        JsonElement result = await _session.ResultAsync("create_task", """{"title":"Plain"}""");
        Assert.Equal("Personal", result.GetProperty("task").GetProperty("list").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("task").GetProperty("due").ValueKind);
    }

    [Fact]
    public async Task RecordsWhoChangedWhatInTheActivity()
    {
        await _session.ResultAsync("create_task", """{"title":"Book dentist","due":"2026-12-28"}""");
        AgentActivity entry = Latest();
        Assert.Equal("Test Agent", entry.Client);
        Assert.Equal("create_task", entry.Tool);
        Assert.Equal("Added “Book dentist” to Personal", entry.Description);
        Assert.Equal("""{"title":"Book dentist","due":"2026-12-28"}""", entry.Arguments);
        Assert.Equal(AgentUndo.DeleteCreated, entry.Undo);
        Assert.False(entry.Seen);
        Assert.Equal(1, Store.CountUnseenAgentActivity());
        Store.MarkAgentActivitySeen();
        Assert.Equal(0, Store.CountUnseenAgentActivity());
    }

    [Fact]
    public async Task ChangesOnlyWhatIsPassed()
    {
        JsonElement result = await _session.ResultAsync("update_task", """{"uid":"milk","title":"Buy oat milk","due":"2026-12-20","priority":"none"}""");
        Assert.Equal("Changed the title, due date and priority of “Buy milk” (now “Buy oat milk”)", result.GetProperty("done").GetString());
        JsonElement milk = await GetAsync("milk");
        Assert.Equal("Buy oat milk", milk.GetProperty("title").GetString());
        Assert.Equal("2026-12-20", milk.GetProperty("due").GetString());
        Assert.Equal("none", milk.GetProperty("priority").GetString());
        Assert.Equal(["Errand"], milk.GetProperty("categories").EnumerateArray().Select(c => c.GetString()));
    }

    [Fact]
    public async Task LeavesOutCharactersATaskCantHold()
    {
        string uid = (await _session.ResultAsync("create_task",
                """{"title":"Book\u0007 dentist","notes":"One\u007f\nTwo","categories":["He\u0000alth","\u0001"]}"""))
            .GetProperty("task").GetProperty("uid").GetString()!;
        JsonElement task = await GetAsync(uid);
        Assert.Equal("Book dentist", task.GetProperty("title").GetString());
        Assert.Equal("One\nTwo", task.GetProperty("notes").GetString());
        Assert.Equal(["Health"], task.GetProperty("categories").EnumerateArray().Select(c => c.GetString()));

        await _session.ResultAsync("update_task", """{"uid":"milk","title":"Buy\u0007 oat milk","notes":"\u0008Two"}""");
        Assert.Equal("Buy oat milk", (await GetAsync("milk")).GetProperty("title").GetString());
        Assert.Contains("title can't be empty", await _session.ErrorAsync("update_task", """{"uid":"milk","title":"\u0007"}"""), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClearsWithNoneAndAnEmptyList()
    {
        await _session.ResultAsync("update_task", """{"uid":"taxes","due":"none","notes":"none"}""");
        await _session.ResultAsync("update_task", """{"uid":"milk","categories":[]}""");
        JsonElement taxes = await GetAsync("taxes");
        Assert.Equal(JsonValueKind.Null, taxes.GetProperty("due").ValueKind);
        Assert.Equal(JsonValueKind.Null, taxes.GetProperty("notes").ValueKind);
        Assert.Empty((await GetAsync("milk")).GetProperty("categories").EnumerateArray());
    }

    [Fact]
    public async Task CompletesATaskOrMovesARepeatingOneOn()
    {
        Assert.Equal("Completed “File taxes”", (await _session.ResultAsync("complete_task", """{"uid":"taxes"}""")).GetProperty("done").GetString());
        Assert.Equal("completed", (await GetAsync("taxes")).GetProperty("status").GetString());

        JsonElement review = await _session.ResultAsync("complete_task", """{"uid":"review"}""");
        Assert.StartsWith("Completed “Weekly review” (next due ", review.GetProperty("done").GetString(), StringComparison.Ordinal);
        Assert.Equal("2026-12-28", review.GetProperty("task").GetProperty("due").GetString());
        Assert.Equal("open", review.GetProperty("task").GetProperty("status").GetString());

        Assert.Contains("is already completed", await _session.ErrorAsync("complete_task", """{"uid":"taxes"}"""), StringComparison.Ordinal);
        Assert.Contains("is already completed", await _session.ErrorAsync("complete_task", """{"uid":"old"}"""), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MovesATaskWithItsSubtasks()
    {
        JsonElement result = await _session.ResultAsync("move_task", """{"uid":"taxes","list":"Work"}""");
        Assert.Equal("Moved “File taxes” to Work with 1 subtask(s)", result.GetProperty("done").GetString());
        Assert.Equal(_session.WorkId, (await GetAsync("receipts")).GetProperty("listId").GetInt64());
        Assert.Contains("is already in Work", await _session.ErrorAsync("move_task", """{"uid":"taxes","list":"Work"}"""), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WontMoveATaskWhoseSubtaskCantMove()
    {
        StoredItem receipts = Store.FindItemsByUid("receipts").Single();
        Store.RecordLocalEdit(receipts.Id, TaskEdits.SetPriority(receipts.RawIcs, 1, HuginnSession.Now));
        OutboxEntry pending = Store.GetPendingChanges(_session.PersonalId, s_later).Single(e => e.ItemId == receipts.Id);
        Store.MarkConflict(pending, "\"server\"", null, "Changed on the server");

        string error = await _session.ErrorAsync("move_task", """{"uid":"taxes","list":"Work"}""");
        Assert.Contains("has a conflict with the server's version", error, StringComparison.Ordinal);
        Assert.Contains("Nothing was changed.", error, StringComparison.Ordinal);
        Assert.Equal(_session.PersonalId, Store.FindItemsByUid("taxes").Single().CalendarId);
        Assert.Equal(_session.PersonalId, Store.FindItemsByUid("receipts").Single().CalendarId);
        Assert.Empty(Store.GetAgentActivity());
    }

    [Fact]
    public async Task RefusesWithASentenceTheAgentCanActOn()
    {
        Assert.Contains("title is required", await _session.ErrorAsync("create_task", """{"title":"  "}"""), StringComparison.Ordinal);
        Assert.Contains("due must be a date (2026-12-24) or a date and local time (2026-12-24T15:00), not \"tomorrow\"",
            await _session.ErrorAsync("create_task", """{"title":"X","due":"tomorrow"}"""), StringComparison.Ordinal);
        Assert.Contains("priority must be none, low, medium or high, not \"urgent\"",
            await _session.ErrorAsync("create_task", """{"title":"X","priority":"urgent"}"""), StringComparison.Ordinal);
        Assert.Contains("needs a due date", await _session.ErrorAsync("create_task", """{"title":"X","repeat":"FREQ=DAILY"}"""), StringComparison.Ordinal);
        Assert.Contains("can't use the repeat rule \"every day\"",
            await _session.ErrorAsync("create_task", """{"title":"X","due":"2026-12-20","repeat":"every day"}"""), StringComparison.Ordinal);
        Assert.Contains("is read-only",
            await _session.ErrorAsync("create_task", $$"""{"title":"X","list":"{{_session.HomePersonalId}}"}"""), StringComparison.Ordinal);
        // A move is checked first (the other account's list is read-only).
        Assert.Contains("“Personal” is read-only",
            await _session.ErrorAsync("move_task", $$"""{"uid":"milk","list":"{{_session.HomePersonalId}}"}"""), StringComparison.Ordinal);
        Assert.Contains("Nothing to change", await _session.ErrorAsync("update_task", """{"uid":"milk"}"""), StringComparison.Ordinal);
        Assert.Contains("no task with uid \"nope\"", await _session.ErrorAsync("update_task", """{"uid":"nope","title":"Y"}"""), StringComparison.Ordinal);

        // A refusal changes nothing, so the activity stays empty.
        Assert.Empty(Store.GetAgentActivity());
        Assert.Empty(Store.GetOutbox());
    }

    [Fact]
    public async Task UndoRemovesATaskTheAgentAdded()
    {
        string uid = (await _session.ResultAsync("create_task", """{"title":"Book dentist"}""")).GetProperty("task").GetProperty("uid").GetString()!;
        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.Empty(Store.FindItemsByUid(uid));
        Assert.Empty(Store.GetOutbox()); // never uploaded, so nothing to tell the server
        Assert.NotNull(Latest().UndoneAt);
    }

    [Fact]
    public async Task UndoPutsAnEditBack()
    {
        await _session.ResultAsync("update_task", """{"uid":"milk","title":"Buy oat milk","priority":"high"}""");
        Store.UndoAgentActivity(Latest().Id, s_later);
        JsonElement milk = await GetAsync("milk");
        Assert.Equal("Buy milk", milk.GetProperty("title").GetString());
        Assert.Equal("low", milk.GetProperty("priority").GetString());
    }

    [Fact]
    public async Task UndoReopensACompletedTaskAndPutsARepeatingOneBack()
    {
        await _session.ResultAsync("complete_task", """{"uid":"taxes"}""");
        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.Equal("open", (await GetAsync("taxes")).GetProperty("status").GetString());

        await _session.ResultAsync("complete_task", """{"uid":"review"}""");
        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.Equal("2026-12-21", (await GetAsync("review")).GetProperty("due").GetString());
    }

    [Fact]
    public async Task UndoMovesTasksBack()
    {
        await _session.ResultAsync("move_task", """{"uid":"taxes","list":"Work"}""");
        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.Equal(_session.PersonalId, (await GetAsync("taxes")).GetProperty("listId").GetInt64());
        Assert.Equal(_session.PersonalId, (await GetAsync("receipts")).GetProperty("listId").GetInt64());
    }

    [Fact]
    public async Task WontUndoOverALaterChange()
    {
        await _session.ResultAsync("update_task", """{"uid":"milk","title":"Buy oat milk"}""");
        StoredItem item = Store.FindItemsByUid("milk").Single();
        Store.RecordLocalEdit(item.Id, TaskEdits.SetPriority(item.RawIcs, 1, s_later)); // the user, afterwards

        StoreRefusalException refused = Assert.Throws<StoreRefusalException>(() => Store.UndoAgentActivity(Latest().Id, s_later));
        Assert.Equal("“Buy oat milk” has changed since, so undoing this would overwrite the later change.", refused.Message);
        Assert.Equal("Buy oat milk", (await GetAsync("milk")).GetProperty("title").GetString());
        Assert.Null(Latest().UndoneAt);
    }

    [Fact]
    public async Task AChangeOnlyToItsStampsIsntALaterChange()
    {
        await _session.ResultAsync("update_task", """{"uid":"milk","title":"Buy oat milk"}""");
        StoredItem item = Store.FindItemsByUid("milk").Single();
        Store.RecordLocalEdit(item.Id, TaskEdits.AsNewRevision(item.RawIcs, item.RawIcs, s_later));
        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.Equal("Buy milk", (await GetAsync("milk")).GetProperty("title").GetString());
    }

    [Fact]
    public async Task WontUndoAChangeToATaskDeletedSince()
    {
        await _session.ResultAsync("update_task", """{"uid":"milk","title":"Buy oat milk"}""");
        Store.DeleteTask(Store.FindItemsByUid("milk").Single().Id);
        Assert.Equal("“Buy oat milk” has been deleted since, so this can't be undone.",
            Assert.Throws<StoreRefusalException>(() => Store.UndoAgentActivity(Latest().Id, s_later)).Message);
        Assert.Null(Latest().UndoneAt);
    }

    [Fact]
    public async Task UndoingAnAddedTaskThatIsAlreadyGoneIsFine()
    {
        string uid = (await _session.ResultAsync("create_task", """{"title":"Book dentist"}""")).GetProperty("task").GetProperty("uid").GetString()!;
        Store.DeleteTask(Store.FindItemsByUid(uid).Single().Id);
        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.NotNull(Latest().UndoneAt);
    }

    [Fact]
    public void KeepsTheLatest500Changes()
    {
        long first = Record();
        for (int i = 1; i < PimStore.AgentActivityKept; i++) Record();
        Assert.Equal(PimStore.AgentActivityKept, Store.GetAgentActivity(int.MaxValue).Count);

        long last = Record();

        IReadOnlyList<AgentActivity> kept = Store.GetAgentActivity(int.MaxValue);
        Assert.Equal((500, last), (kept.Count, kept[0].Id));
        Assert.DoesNotContain(kept, a => a.Id == first);
        Assert.Equal("That change is no longer in the activity list.",
            Assert.Throws<StoreRefusalException>(() => Store.UndoAgentActivity(first, s_later)).Message);

        long Record() => Store.RecordAgentActivity("Test Agent", "update_task", "{}", "Changed", AgentUndo.RestoreEdits, [], [], HuginnSession.Now);
    }

    [Fact]
    public async Task UndoesOnlyOnce()
    {
        await _session.ResultAsync("update_task", """{"uid":"milk","title":"Buy oat milk"}""");
        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.Equal("That change has already been undone.",
            Assert.Throws<StoreRefusalException>(() => Store.UndoAgentActivity(Latest().Id, s_later)).Message);
    }

    [Fact]
    public async Task WontDeleteAnAddedTaskThatGainedSubtasks()
    {
        string uid = (await _session.ResultAsync("create_task", """{"title":"Plan the trip"}""")).GetProperty("task").GetProperty("uid").GetString()!;
        long activity = Latest().Id;
        Store.RecordLocalCreate(_session.PersonalId, "sub", TestIcs.Todo("sub", "Pack", $"RELATED-TO:{uid}"));

        Assert.Contains("has subtasks now",
            Assert.Throws<StoreRefusalException>(() => Store.UndoAgentActivity(activity, s_later)).Message, StringComparison.Ordinal);
        Assert.Single(Store.FindItemsByUid(uid));
    }
}
