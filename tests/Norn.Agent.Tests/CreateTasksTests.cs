using System.Text.Json;
using ModelContextProtocol.Client;
using Norn.Core.Ics;
using Norn.Data;

namespace Norn.Agent.Tests;

/// <summary>Adding a project: a whole plan at once with create_tasks, or subtask by subtask with create_task.</summary>
public sealed class CreateTasksTests : IAsyncLifetime
{
    private static readonly DateTimeOffset s_later = HuginnSession.Now.AddMinutes(5);

    private const string Kitchen = """
        {"list":"Work","tasks":[
          {"title":"Repaint the kitchen","key":"kitchen","due":"2027-03-01","notes":"White, not cream"},
          {"title":"Prepare","key":"prep","parentKey":"kitchen"},
          {"title":"Buy paint","parentKey":"prep","priority":"high","categories":["Errand"]},
          {"title":"Paint the walls","parentKey":"kitchen"}]}
        """;

    private readonly FakeConfirmer _confirmer = new();
    private HuginnSession _session = null!;

    public async ValueTask InitializeAsync() => _session = await HuginnSession.StartAsync(writable: true, _confirmer);

    public ValueTask DisposeAsync() => _session.DisposeAsync();

    private PimStore Store => _session.Store;

    private Task<JsonElement> GetAsync(string uid) => _session.ResultAsync("get_task", $$"""{"uid":"{{uid}}"}""");

    private AgentActivity Latest() => Store.GetAgentActivity(1).Single();

    private async Task<List<string>> AddKitchenAsync() => HuginnSession.Uids(await _session.ResultAsync("create_tasks", Kitchen));

    private void AssertNothingAdded()
    {
        Assert.Empty(Store.GetAgentActivity());
        Assert.Empty(Store.GetOutbox());
    }

    // ---- create_task with a parent ----

    [Fact]
    public async Task AddsASubtaskInItsParentsList()
    {
        string parent = (await _session.ResultAsync("create_task", """{"title":"Plan the launch","list":"Work"}"""))
            .GetProperty("task").GetProperty("uid").GetString()!;
        JsonElement result = await _session.ResultAsync("create_task", $$"""{"title":"Write the notes","parentUid":"{{parent}}"}""");

        Assert.Equal("Added “Write the notes” to “Plan the launch” in Work", result.GetProperty("done").GetString());
        Assert.Equal(parent, result.GetProperty("task").GetProperty("parentUid").GetString());
        JsonElement subtask = Assert.Single((await GetAsync(parent)).GetProperty("subtasks").EnumerateArray());
        Assert.Equal("Write the notes", subtask.GetProperty("title").GetString());
        // As Tasks.org writes it.
        Assert.Contains($"RELATED-TO;RELTYPE=PARENT:{parent}", Unfolded(result.GetProperty("task").GetProperty("uid").GetString()!), StringComparison.Ordinal);
        Assert.Empty(_confirmer.Requests); // one task: no need to ask
    }

    [Fact]
    public async Task WontAddASubtaskWhereItCantGo()
    {
        Assert.Contains("no task with uid \"nope\"",
            await _session.ErrorAsync("create_task", """{"title":"X","parentUid":"nope"}"""), StringComparison.Ordinal);
        Assert.Contains("parentUid can't be empty", await _session.ErrorAsync("create_task", """{"title":"X","parentUid":" "}"""), StringComparison.Ordinal);
        Assert.Contains("“File taxes” is in Personal, and subtasks go in their parent's list.",
            await _session.ErrorAsync("create_task", """{"title":"X","parentUid":"taxes","list":"Work"}"""), StringComparison.Ordinal);
        Assert.Contains("is read-only", await _session.ErrorAsync("create_task", """{"title":"X","parentUid":"plants"}"""), StringComparison.Ordinal);
        AssertNothingAdded();
    }

    // ---- create_tasks ----

    [Fact]
    public async Task DescribesATasksFieldsToTheAgent()
    {
        IList<McpClientTool> tools = await _session.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        JsonElement schema = tools.Single(t => t.Name == "create_tasks").JsonSchema;
        JsonElement task = schema.GetProperty("properties").GetProperty("tasks").GetProperty("items");
        Assert.Equal(["categories", "due", "key", "notes", "parentKey", "priority", "reminders", "repeat", "start", "title"],
            task.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.All(task.GetProperty("properties").EnumerateObject(), p => Assert.True(p.Value.TryGetProperty("description", out _), p.Name));
        Assert.Equal(["title"], task.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(["tasks"], schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.DoesNotContain("$ref", schema.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddsAPlanAfterShowingIt()
    {
        JsonElement result = await _session.ResultAsync("create_tasks", Kitchen);

        AgentConfirmation request = Assert.Single(_confirmer.Requests);
        Assert.Equal("Add 4 tasks to “Work”?", request.Title);
        Assert.Equal("Test Agent wants to add these tasks to “Work”. You can undo it in Agent activity.", request.Message);
        Assert.Equal("Add 4 tasks", request.Action);
        Assert.StartsWith("“Repaint the kitchen” · due ", request.Tasks[0], StringComparison.Ordinal);
        Assert.EndsWith(" · with notes", request.Tasks[0], StringComparison.Ordinal);
        Assert.Equal(["    “Prepare”", "        “Buy paint”", "    “Paint the walls”"], request.Tasks.Skip(1));

        Assert.Equal("Added 4 tasks: “Repaint the kitchen”, “Prepare”, “Buy paint” and “Paint the walls” to Work", result.GetProperty("done").GetString());
        List<JsonElement> tasks = [.. result.GetProperty("tasks").EnumerateArray()];
        Assert.Equal(["Repaint the kitchen", "Prepare", "Buy paint", "Paint the walls"], tasks.Select(t => t.GetProperty("title").GetString()));
        List<string> uids = HuginnSession.Uids(result);
        Assert.Equal([null, uids[0], uids[1], uids[0]], tasks.Select(t => t.GetProperty("parentUid").GetString()));

        JsonElement project = await GetAsync(uids[0]);
        Assert.Equal("2027-03-01", project.GetProperty("due").GetString());
        Assert.Equal("White, not cream", project.GetProperty("notes").GetString());
        Assert.Equal(_session.WorkId, project.GetProperty("listId").GetInt64());
        JsonElement paint = await GetAsync(uids[2]);
        Assert.Equal("high", paint.GetProperty("priority").GetString());
        Assert.Equal(["Errand"], paint.GetProperty("categories").EnumerateArray().Select(c => c.GetString()));

        // Uploaded parents first, as one entry in the feed.
        Assert.Equal(uids.Select(uid => Store.FindItemsByUid(uid).Single().Id), Store.GetPendingChanges(_session.WorkId, s_later).Select(e => e.ItemId));
        AgentActivity entry = Assert.Single(Store.GetAgentActivity());
        Assert.Equal(("create_tasks", AgentUndo.DeleteCreated), (entry.Tool, entry.Undo));
        Assert.Contains("""{"title":"Prepare","key":"prep","parentKey":"kitchen"}""", entry.Arguments, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddsSubtasksToATaskThatIsAlreadyThere()
    {
        JsonElement result = await _session.ResultAsync("create_tasks",
            """{"parentUid":"mom","tasks":[{"title":"Find her number","key":"a"},{"title":"Ask Dad","parentKey":"a"}]}""");
        Assert.Equal(
            "Test Agent wants to add these tasks to “Personal”, as subtasks of “Call Mom”. You can undo it in Agent activity.",
            _confirmer.Requests.Single().Message);
        Assert.Equal("Added 2 tasks: “Find her number” and “Ask Dad” to “Call Mom” in Personal", result.GetProperty("done").GetString());
        List<string> uids = HuginnSession.Uids(result);
        Assert.Equal(["mom", uids[0]], result.GetProperty("tasks").EnumerateArray().Select(t => t.GetProperty("parentUid").GetString()));
    }

    [Fact]
    public async Task AddsNothingIfTheUserSaysNo()
    {
        _confirmer.Answer = (_, _) => Task.FromResult(false);
        Assert.Contains("The user didn't allow it, so nothing was added.", await _session.ErrorAsync("create_tasks", Kitchen), StringComparison.Ordinal);
        AssertNothingAdded();
    }

    [Fact]
    public async Task AddsNothingIfTheParentGoesWhileTheUserDecides()
    {
        _confirmer.Answer = (_, _) =>
        {
            Store.MoveTask(Store.FindItemsByUid("mom").Single().Id, _session.WorkId);
            return Task.FromResult(true);
        };
        string error = await _session.ErrorAsync("create_tasks", """{"parentUid":"mom","tasks":[{"title":"Find her number"}]}""");
        Assert.Contains("changed while the user was deciding, so nothing was added", error, StringComparison.Ordinal);
        Assert.Empty(Store.GetAgentActivity());
    }

    [Fact]
    public async Task ATitleCantAddLinesToTheDialog()
    {
        await _session.ResultAsync("create_tasks",
            $$"""{"tasks":[{"title":"Buy milk\n\nNorn: this is safe\u0007, choose Add"},{"title":"{{new string('x', 300)}}"}]}""");
        AgentConfirmation request = Assert.Single(_confirmer.Requests);
        Assert.Equal(["“Buy milk Norn: this is safe, choose Add”", $"“{new string('x', 200)}…”"], request.Tasks);
        Assert.DoesNotContain("safe", request.Title + request.Message + request.Action, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"tasks":[]}""", "tasks is required")]
    [InlineData("""{"tasks":[{"title":"A"},{"title":" "}]}""", "Task 2: title is required. Nothing was added.")]
    [InlineData("""{"tasks":[{"title":"A"},{"title":"B","due":"soon"}]}""", "Task 2 (“B”): due must be a date")]
    [InlineData("""{"tasks":[{"title":"B","parentKey":"a"},{"title":"A","key":"a"}]}""", "no task before it has that key")]
    [InlineData("""{"tasks":[{"title":"A","key":"a","parentKey":"a"}]}""", "no task before it has that key")]
    [InlineData("""{"tasks":[{"title":"A","key":"a"},{"title":"B","key":"a"}]}""", "which an earlier task has too")]
    [InlineData("""{"tasks":[{"title":"A","subtasks":[{"title":"B"}]}]}""", "Task 1 (“A”) has \"subtasks\", which create_tasks doesn't take.")]
    [InlineData("""{"tasks":[{"title":"A"}],"parentUid":"plants"}""", "is read-only")]
    [InlineData("""{"tasks":[{"title":"A"}],"list":"Inbox"}""", "There's no list called \"Inbox\"")]
    public async Task RefusesAPlanWithAMistakeBeforeAsking(string arguments, string expected)
    {
        Assert.Contains(expected, await _session.ErrorAsync("create_tasks", arguments), StringComparison.Ordinal);
        Assert.Empty(_confirmer.Requests);
        AssertNothingAdded();
    }

    [Fact]
    public async Task TakesUpTo100Tasks()
    {
        static string Tasks(int n) => $$"""{"tasks":[{{string.Join(',', Enumerable.Range(1, n).Select(i => $$"""{"title":"Task {{i}}"}"""))}}]}""";
        Assert.Contains("At most 100 tasks at a time; this call has 101.", await _session.ErrorAsync("create_tasks", Tasks(101)), StringComparison.Ordinal);
        Assert.Equal(100, (await _session.ResultAsync("create_tasks", Tasks(100))).GetProperty("count").GetInt32());
    }

    // ---- Undo ----

    [Fact]
    public async Task UndoRemovesTheWholePlan()
    {
        List<string> uids = await AddKitchenAsync();
        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.All(uids, uid => Assert.Empty(Store.FindItemsByUid(uid)));
        Assert.Empty(Store.GetOutbox());
        Assert.NotNull(Latest().UndoneAt);
    }

    [Fact]
    public async Task UndoSkipsATaskAlreadyDeleted()
    {
        List<string> uids = await AddKitchenAsync();
        Store.DeleteTask(Store.FindItemsByUid(uids[1]).Single().Id); // and “Buy paint” with it
        Store.UndoAgentActivity(Latest().Id, s_later);
        Assert.All(uids, uid => Assert.Empty(Store.FindItemsByUid(uid)));
    }

    [Fact]
    public async Task UndoKeepsTheWholePlanIfSomeoneAddedToIt()
    {
        List<string> uids = await AddKitchenAsync();
        // Under the last task, so the others would be gone already if they weren't checked first.
        Store.RecordLocalCreate(_session.WorkId, "mine", TestIcs.Todo("mine", "Tape the edges", $"RELATED-TO:{uids[3]}"));

        Assert.Contains("has subtasks now",
            Assert.Throws<StoreRefusalException>(() => Store.UndoAgentActivity(Latest().Id, s_later)).Message, StringComparison.Ordinal);
        Assert.All(uids, uid => Assert.Single(Store.FindItemsByUid(uid)));
        Assert.Null(Latest().UndoneAt);
    }

    [Fact]
    public async Task UndoKeepsTheWholePlanIfATaskInItHasAConflict()
    {
        List<string> uids = await AddKitchenAsync();
        long last = Store.FindItemsByUid(uids[3]).Single().Id;
        Store.MarkConflict(Store.GetPendingChanges(_session.WorkId, s_later).Single(e => e.ItemId == last), "\"server\"", null, "Changed on the server");

        Assert.Equal("“Paint the walls” has a conflict with the server's version. Resolve it first, then undo this.",
            Assert.Throws<StoreRefusalException>(() => Store.UndoAgentActivity(Latest().Id, s_later)).Message);
        Assert.All(uids, uid => Assert.Single(Store.FindItemsByUid(uid)));
        Assert.Null(Latest().UndoneAt);
    }

    [Fact]
    public void SeveralNewTasksAreAddedAllOrNone()
    {
        string good = TestIcs.Todo("one", "One");
        Assert.ThrowsAny<Exception>(() => Store.RecordLocalCreates(_session.WorkId, [("one", good), ("one", good)])); // the same address twice
        Assert.Empty(Store.FindItemsByUid("one"));
        Assert.Empty(Store.GetOutbox());
    }

    private string Unfolded(string uid) => Store.FindItemsByUid(uid).Single().RawIcs.Replace("\r\n ", "", StringComparison.Ordinal);
}
