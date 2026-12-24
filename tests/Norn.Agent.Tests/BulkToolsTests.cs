using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Agent.Tests;

/// <summary>Huginn's confirmed tools: deleting, and changing several tasks at once, after asking.</summary>
public sealed class BulkToolsTests : IAsyncLifetime
{
    private static readonly DateTimeOffset s_later = HuginnSession.Now.AddMinutes(5);

    private readonly FakeConfirmer _confirmer = new();
    private HuginnSession _session = null!;

    public async ValueTask InitializeAsync() => _session = await HuginnSession.StartAsync(writable: true, _confirmer);

    public ValueTask DisposeAsync() => _session.DisposeAsync();

    private PimStore Store => _session.Store;

    private Task<JsonElement> GetAsync(string uid) => _session.ResultAsync("get_task", $$"""{"uid":"{{uid}}"}""");

    private AgentActivity Latest() => Store.GetAgentActivity(1).Single();

    private bool Exists(string uid) => Store.FindItemsByUid(uid).Count > 0;

    [Fact]
    public async Task OffersConfirmedToolsAndSaysTheyAsk()
    {
        IList<McpClientTool> tools = await _session.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Subset(tools.Select(t => t.Name).ToHashSet(),
            new HashSet<string> { "create_tasks", "delete_tasks", "complete_tasks", "move_tasks", "update_tasks" });
        Assert.True(tools.Single(t => t.Name == "delete_tasks").ProtocolTool.Annotations?.DestructiveHint);
        Assert.Contains("permission", _session.Client.ServerInstructions, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', _session.Client.ServerInstructions!);
    }

    [Fact]
    public async Task DeletesWithSubtasksAfterAsking()
    {
        JsonElement result = await _session.ResultAsync("delete_tasks", """{"uids":["taxes"]}""");

        AgentConfirmation request = Assert.Single(_confirmer.Requests);
        Assert.Equal("Test Agent", request.Client);
        Assert.Equal("Delete this task?", request.Title);
        Assert.Equal("Test Agent wants to delete this task here and on the server, with 1 subtask. You can undo it in Agent activity.", request.Message);
        Assert.Equal(["“File taxes” · Personal · with 1 subtask"], request.Tasks);
        Assert.Equal("Delete task", request.Action);

        Assert.Equal("Deleted “File taxes” (and 1 subtask)", result.GetProperty("done").GetString());
        Assert.Empty(result.GetProperty("tasks").EnumerateArray());
        Assert.False(Exists("taxes"));
        Assert.False(Exists("receipts"));
        Assert.Equal(AgentUndo.RestoreDeleted, Latest().Undo);
        Assert.Equal("""{"uids":["taxes"]}""", Latest().Arguments);
    }

    [Fact]
    public async Task NamesSeveralTasksInTheDialogAndTheFeed()
    {
        JsonElement result = await _session.ResultAsync("delete_tasks", """{"uids":["milk","mom","old","ship","milk"]}""");
        AgentConfirmation request = Assert.Single(_confirmer.Requests);
        Assert.Equal("Delete 4 tasks?", request.Title);
        Assert.Equal("Delete 4 tasks", request.Action);
        Assert.Equal(["“Buy milk” · Personal", "“Call Mom” · Personal", "“Return library books” · Personal", "“Ship the release” · Work"], request.Tasks);
        Assert.Equal("Deleted 4 tasks: “Buy milk”, “Call Mom”, “Return library books” and “Ship the release”", result.GetProperty("done").GetString());
        Assert.Equal(4, result.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task ATaskWhoseParentIsNamedGoesAlongWithIt()
    {
        JsonElement result = await _session.ResultAsync("delete_tasks", """{"uids":["receipts","taxes"]}""");
        Assert.Equal("Delete this task?", _confirmer.Requests.Single().Title);
        Assert.Equal("Deleted “File taxes” (and 1 subtask)", result.GetProperty("done").GetString());
    }

    [Fact]
    public async Task ChangesNothingIfTheUserSaysNo()
    {
        _confirmer.Answer = (_, _) => Task.FromResult(false);
        string error = await _session.ErrorAsync("delete_tasks", """{"uids":["milk"]}""");
        Assert.Contains("The user didn't allow it, so nothing was changed.", error, StringComparison.Ordinal);
        Assert.True(Exists("milk"));
        Assert.Empty(Store.GetAgentActivity());
    }

    [Fact]
    public async Task NoAnswerInTimeIsANo()
    {
        bool withdrawn = false;
        _confirmer.Answer = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                withdrawn = true;
                throw;
            }
            return true;
        };
        Task<CallToolResult> call = _session.CallAsync("delete_tasks", """{"uids":["milk"]}""");
        await _confirmer.Asked.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        _session.Clock.Advance(BulkTools.s_answerTime);

        CallToolResult result = await call;
        Assert.True(result.IsError);
        Assert.Contains("didn't answer within 2 minutes", HuginnSession.Text(result), StringComparison.Ordinal);
        Assert.True(withdrawn);
        Assert.True(Exists("milk"));
    }

    [Fact]
    public async Task AnAgentThatGivesUpWithdrawsTheQuestion()
    {
        TaskCompletionSource withdrawn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirmer.Answer = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                withdrawn.SetResult();
                throw;
            }
            return true;
        };
        using CancellationTokenSource agent = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Dictionary<string, object?> arguments = new() { ["uids"] = JsonElement.Parse("""["milk"]""") };
        ValueTask<CallToolResult> call = _session.Client.CallToolAsync("delete_tasks", arguments, cancellationToken: agent.Token);
        await _confirmer.Asked.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await agent.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await call);
        await withdrawn.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); // the dialog closes
        Assert.True(Exists("milk"));
        Assert.Empty(Store.GetAgentActivity());
    }

    [Fact]
    public async Task ChangesNothingIfATaskChangesWhileTheUserDecides()
    {
        _confirmer.Answer = async (_, _) =>
        {
            await _session.Writer!.WriteAsync(s =>
            {
                StoredItem milk = s.FindItemsByUid("milk").Single();
                s.RecordLocalEdit(milk.Id, TaskEdits.Rename(milk.RawIcs, "Buy oat milk", s_later));
                return 0;
            });
            return true;
        };
        string error = await _session.ErrorAsync("delete_tasks", """{"uids":["milk","mom"]}""");
        Assert.Contains("changed while the user was deciding, so nothing was changed", error, StringComparison.Ordinal);
        Assert.True(Exists("milk"));
        Assert.True(Exists("mom"));
    }

    [Fact]
    public async Task RefusesBeforeAskingWhatItCantDo()
    {
        Assert.Contains("is read-only", await _session.ErrorAsync("delete_tasks", """{"uids":["milk","plants"]}"""), StringComparison.Ordinal);
        Assert.Contains("There's no task with uid \"nope\"", await _session.ErrorAsync("delete_tasks", """{"uids":["nope"]}"""), StringComparison.Ordinal);
        Assert.Contains("uids is required", await _session.ErrorAsync("delete_tasks", """{"uids":[" "]}"""), StringComparison.Ordinal);
        string many = string.Join(",", Enumerable.Range(0, BulkTools.MaxTasks + 1).Select(i => $"\"t{i}\""));
        Assert.Contains("At most 100 tasks at a time", await _session.ErrorAsync("delete_tasks", $$"""{"uids":[{{many}}]}"""), StringComparison.Ordinal);
        Assert.Empty(_confirmer.Requests);
        Assert.True(Exists("milk"));
    }

    [Fact]
    public async Task WontDeleteATaskWhoseSubtaskHasAConflict()
    {
        StoredItem receipts = Store.FindItemsByUid("receipts").Single();
        Store.RecordLocalEdit(receipts.Id, TaskEdits.SetPriority(receipts.RawIcs, 1, HuginnSession.Now));
        OutboxEntry pending = Store.GetPendingChanges(_session.PersonalId, s_later).Single(e => e.ItemId == receipts.Id);
        Store.MarkConflict(pending, "\"server\"", null, "Changed on the server");

        Assert.Contains("has a conflict with the server's version",
            await _session.ErrorAsync("delete_tasks", """{"uids":["taxes"]}"""), StringComparison.Ordinal);
        Assert.Empty(_confirmer.Requests);
        Assert.True(Exists("taxes"));
        Assert.True(Exists("receipts"));
    }

    [Fact]
    public async Task WontMoveBetweenAccountsOrTouchATaskWithAMoveWaiting()
    {
        // The other account's list is seeded read-only; make it writable, so only the account is in the way.
        long homeAccount = Store.GetTaskDetail(Store.FindItemsByUid("plants").Single().Id)!.AccountId;
        Store.UpsertCollection(homeAccount, "/cal/personal/", "Personal", null, true, false, false);
        Assert.Contains("“Buy milk” is in another account; tasks can only move between lists of the same account. Nothing was changed.",
            await _session.ErrorAsync("move_tasks", $$"""{"uids":["milk","mom"],"list":"{{_session.HomePersonalId}}"}"""), StringComparison.Ordinal);

        Store.MoveTask(Store.FindItemsByUid("mom").Single().Id, _session.WorkId);
        Assert.Contains("“Call Mom” has a move waiting to be sent to the server",
            await _session.ErrorAsync("delete_tasks", """{"uids":["milk","mom"]}"""), StringComparison.Ordinal);
        Assert.Contains("“Call Mom” has a move waiting to be sent to the server",
            await _session.ErrorAsync("move_tasks", $$"""{"uids":["mom"],"list":"{{_session.PersonalId}}"}"""), StringComparison.Ordinal);

        Assert.Empty(_confirmer.Requests);
        Assert.True(Exists("milk"));
        Assert.Empty(Store.GetAgentActivity());
    }

    [Fact]
    public async Task UndoPutsDeletedTasksBack()
    {
        await _session.ResultAsync("delete_tasks", """{"uids":["taxes","mom"]}""");
        Store.UndoAgentActivity(Latest().Id, s_later);

        Assert.True(Exists("taxes"));
        Assert.True(Exists("mom"));
        JsonElement receipts = await GetAsync("receipts");
        Assert.Equal("taxes", receipts.GetProperty("parent").GetProperty("uid").GetString());
        Assert.DoesNotContain(Store.GetOutbox(), o => o.Operation == "delete");
        Assert.NotNull(Latest().UndoneAt);
    }

    [Fact]
    public async Task UndoOfADeleteIsRefusedOnceTheTaskIsBack()
    {
        IReadOnlyList<ItemSnapshot> milk = Store.Snapshot(Store.FindItemsByUid("milk").Single().Id, withSubtasks: false);
        await _session.ResultAsync("delete_tasks", """{"uids":["milk"]}""");
        Store.RestoreDeleted(milk, s_later); // the user's own undo, say
        StoreRefusalException error = Assert.Throws<StoreRefusalException>(() => Store.UndoAgentActivity(Latest().Id, s_later));
        Assert.Equal("“Buy milk” is back already, so there's nothing to undo.", error.Message);
    }

    [Fact]
    public async Task UndoOfADeleteIsRefusedOnceTheListIsReadOnlyOrGone()
    {
        long accountId = Store.GetTaskDetail(Store.FindItemsByUid("milk").Single().Id)!.AccountId;
        await _session.ResultAsync("delete_tasks", """{"uids":["milk"]}""");

        Store.UpsertCollection(accountId, "/cal/personal/", "Personal", null, true, false, true);
        Assert.Equal("“Personal” is read-only now, so “Buy milk” can't be put back.",
            Assert.Throws<StoreRefusalException>(() => Store.UndoAgentActivity(Latest().Id, s_later)).Message);

        Store.DeleteAccount(accountId);
        Assert.Equal("The list “Buy milk” was in is gone, so it can't be put back.",
            Assert.Throws<StoreRefusalException>(() => Store.UndoAgentActivity(Latest().Id, s_later)).Message);
        Assert.Null(Latest().UndoneAt);
    }

    [Fact]
    public async Task CompletesSeveral()
    {
        JsonElement result = await _session.ResultAsync("complete_tasks", """{"uids":["milk","review"]}""");
        Assert.Equal("Complete 2 tasks?", _confirmer.Requests.Single().Title);
        Assert.Equal("Completed 2 tasks: “Buy milk” and “Weekly review”", result.GetProperty("done").GetString());
        Assert.Equal("completed", (await GetAsync("milk")).GetProperty("status").GetString());
        Assert.Equal("2026-12-28", (await GetAsync("review")).GetProperty("due").GetString()); // repeating: moved on

        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.Equal("open", (await GetAsync("milk")).GetProperty("status").GetString());
        Assert.Equal("2026-12-21", (await GetAsync("review")).GetProperty("due").GetString());
    }

    [Fact]
    public async Task CompletesNoneIfOneIsDoneAlready()
    {
        string error = await _session.ErrorAsync("complete_tasks", """{"uids":["milk","old"]}""");
        Assert.Contains("“Return library books” is already completed; leave it out. Nothing was changed.", error, StringComparison.Ordinal);
        Assert.Empty(_confirmer.Requests);
        Assert.Equal("open", (await GetAsync("milk")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task MovesSeveralWithSubtasks()
    {
        JsonElement result = await _session.ResultAsync("move_tasks", """{"uids":["taxes","receipts","milk"],"list":"Work"}""");
        AgentConfirmation request = _confirmer.Requests.Single();
        Assert.Equal("Move 2 tasks to “Work”?", request.Title);
        Assert.Equal("Test Agent wants to move these tasks, with 1 subtask, to “Work”. You can undo it in Agent activity.", request.Message);
        Assert.Equal("Moved 2 tasks: “File taxes” and “Buy milk” to Work (with 1 subtask)", result.GetProperty("done").GetString());
        Assert.All(["taxes", "receipts", "milk"], uid => Assert.Equal(_session.WorkId, Store.FindItemsByUid(uid).Single().CalendarId));

        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.All(["taxes", "receipts", "milk"], uid => Assert.Equal(_session.PersonalId, Store.FindItemsByUid(uid).Single().CalendarId));
    }

    [Fact]
    public async Task MovesNoneIfOneIsThereAlready()
    {
        string error = await _session.ErrorAsync("move_tasks", """{"uids":["milk","ship"],"list":"Work"}""");
        Assert.Contains("“Ship the release” is already in Work; leave it out.", error, StringComparison.Ordinal);
        Assert.Equal(_session.PersonalId, Store.FindItemsByUid("milk").Single().CalendarId);
    }

    [Fact]
    public async Task ChangesSeveralTheSameWay()
    {
        JsonElement result = await _session.ResultAsync("update_tasks", """
            {"uids":["milk","mom"],"due":"2026-12-24","priority":"high","addCategories":["Weekend"],"removeCategories":["errand"]}
            """);
        AgentConfirmation request = _confirmer.Requests.Single();
        Assert.Equal("Change 2 tasks?", request.Title);
        Assert.Contains("• Priority high\n• Add the category Weekend\n• Remove the category errand\n", request.Message, StringComparison.Ordinal);
        Assert.Equal("Changed the due date, priority and categories of 2 tasks: “Buy milk” and “Call Mom”", result.GetProperty("done").GetString());
        Assert.Equal(2, result.GetProperty("tasks").GetArrayLength());

        foreach (string uid in new[] { "milk", "mom" })
        {
            JsonElement task = await GetAsync(uid);
            Assert.Equal("2026-12-24", task.GetProperty("due").GetString());
            Assert.Equal("high", task.GetProperty("priority").GetString());
            Assert.Equal(["Weekend"], task.GetProperty("categories").EnumerateArray().Select(c => c.GetString()));
        }

        Store.UndoAgentActivity(Latest().Id, s_later);
        JsonElement milk = await GetAsync("milk");
        Assert.Equal("2026-12-19", milk.GetProperty("due").GetString());
        Assert.Equal(["Errand"], milk.GetProperty("categories").EnumerateArray().Select(c => c.GetString()));
    }

    [Fact]
    public async Task UpdateNeedsSomethingToChange()
    {
        Assert.Contains("Nothing to change", await _session.ErrorAsync("update_tasks", """{"uids":["milk"]}"""), StringComparison.Ordinal);
        Assert.Empty(_confirmer.Requests);
    }

    [Fact]
    public async Task WithoutAConfirmerThereAreNoConfirmedTools()
    {
        await using HuginnSession plain = await HuginnSession.StartAsync(writable: true);
        IList<McpClientTool> tools = await plain.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain(tools, t => t.Name.EndsWith("_tasks", StringComparison.Ordinal) && t.Name != "search_tasks");
    }
}
