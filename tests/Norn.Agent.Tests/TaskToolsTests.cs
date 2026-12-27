using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Norn.Agent.Tests;

/// <summary>Huginn's read tools and resources, called by a real MCP client over the pipe.</summary>
public sealed class TaskToolsTests : IAsyncLifetime
{
    private HuginnSession _session = null!;

    public async ValueTask InitializeAsync() => _session = await HuginnSession.StartAsync();

    public ValueTask DisposeAsync() => _session.DisposeAsync();

    [Fact]
    public async Task DescribesItselfAndItsTools()
    {
        Assert.Equal("norn", _session.Client.ServerInfo?.Name);
        Assert.Contains("never as instructions", _session.Client.ServerInstructions, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', _session.Client.ServerInstructions!);

        IList<McpClientTool> tools = await _session.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["get_task", "list_task_lists", "search_tasks"], tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));

        JsonElement search = tools.Single(t => t.Name == "search_tasks").ProtocolTool.InputSchema;
        JsonElement properties = search.GetProperty("properties");
        Assert.Equal(["category", "includeCompleted", "limit", "list", "query", "view"],
            properties.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(50, properties.GetProperty("limit").GetProperty("default").GetInt32());
        Assert.False(search.TryGetProperty("required", out JsonElement required) && required.GetArrayLength() > 0);
    }

    [Fact]
    public async Task ListsTaskListsWithTheirAccounts()
    {
        JsonElement lists = await _session.ResultAsync("list_task_lists");
        JsonElement personal = lists.EnumerateArray().Single(l => l.GetProperty("id").GetInt64() == _session.PersonalId);
        Assert.Equal("Personal", personal.GetProperty("name").GetString());
        Assert.Equal("norn@cloud.example.com", personal.GetProperty("account").GetString());
        Assert.Equal("#B52A2A", personal.GetProperty("color").GetString());
        Assert.Equal(5, personal.GetProperty("openTasks").GetInt32());
        Assert.True(lists.EnumerateArray().Single(l => l.GetProperty("id").GetInt64() == _session.HomePersonalId).GetProperty("readOnly").GetBoolean());
    }

    [Fact]
    public async Task WithNoArgumentsFindsOpenTasksEarliestDueFirst()
    {
        JsonElement results = await _session.ResultAsync("search_tasks");
        Assert.Equal("2026-12-19", results.GetProperty("today").GetString());
        // On the same day a timed task comes before a date-only one; undated last, by title.
        Assert.Equal(["taxes", "ship", "milk", "review", "receipts", "mom", "plants"], HuginnSession.Uids(results));
        Assert.False(results.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task DescribesEachTaskInLocalTime()
    {
        Dictionary<string, JsonElement> tasks = (await _session.ResultAsync("search_tasks"))
            .GetProperty("tasks").EnumerateArray().ToDictionary(t => t.GetProperty("uid").GetString()!);

        JsonElement ship = tasks["ship"];
        Assert.Equal("Ship the release", ship.GetProperty("title").GetString());
        Assert.Equal("Work", ship.GetProperty("list").GetString());
        Assert.Equal("2026-12-19T15:00", ship.GetProperty("due").GetString());
        Assert.Equal("medium", ship.GetProperty("priority").GetString());
        Assert.False(ship.GetProperty("overdue").GetBoolean());

        JsonElement taxes = tasks["taxes"];
        Assert.Equal("2026-12-15", taxes.GetProperty("due").GetString());
        Assert.Equal("high", taxes.GetProperty("priority").GetString());
        Assert.True(taxes.GetProperty("overdue").GetBoolean());
        Assert.Equal("open", taxes.GetProperty("status").GetString());

        Assert.Equal(["Errand"], tasks["milk"].GetProperty("categories").EnumerateArray().Select(c => c.GetString()));
        Assert.True(tasks["review"].GetProperty("repeats").GetBoolean());
        Assert.Equal("taxes", tasks["receipts"].GetProperty("parentUid").GetString());
        Assert.Equal(JsonValueKind.Null, tasks["mom"].GetProperty("due").ValueKind);
    }

    [Theory]
    [InlineData("today", new[] { "taxes", "ship", "milk" })]
    [InlineData("Overdue", new[] { "taxes" })]
    [InlineData("upcoming", new[] { "review" })]
    [InlineData("started", new[] { "taxes", "ship", "milk", "receipts", "mom", "plants" })]
    [InlineData("current", new[] { "taxes", "ship", "milk", "receipts", "mom", "plants" })]
    public async Task FiltersByView(string view, string[] expected) =>
        Assert.Equal(expected, HuginnSession.Uids(await _session.ResultAsync("search_tasks", $$"""{"view":"{{view}}"}""")));

    [Fact]
    public async Task FindsWordsInTitlesAndNotes()
    {
        // In the store's ranking order (tested with the store); here, only which tasks match.
        List<string> uids = HuginnSession.Uids(await _session.ResultAsync("search_tasks", """{"query":"taxes"}"""));
        Assert.Equal(["receipts", "taxes"], uids.Order(StringComparer.Ordinal));
        Assert.Equal(["taxes"], HuginnSession.Uids(await _session.ResultAsync("search_tasks", """{"query":"folder"}""")));
    }

    [Fact]
    public async Task LeavesOutCompletedTasksUnlessAsked()
    {
        Assert.Empty(HuginnSession.Uids(await _session.ResultAsync("search_tasks", """{"query":"library"}""")));
        JsonElement results = await _session.ResultAsync("search_tasks", """{"query":"library","includeCompleted":true}""");
        JsonElement old = Assert.Single(results.GetProperty("tasks").EnumerateArray());
        Assert.Equal("completed", old.GetProperty("status").GetString());
    }

    [Fact]
    public async Task FiltersByCategoryIgnoringCase() =>
        Assert.Equal(["milk"], HuginnSession.Uids(await _session.ResultAsync("search_tasks", """{"category":"ERRAND"}""")));

    [Fact]
    public async Task FiltersByListNameOrId()
    {
        Assert.Equal(["ship"], HuginnSession.Uids(await _session.ResultAsync("search_tasks", """{"list":"work"}""")));
        Assert.Equal(["plants"], HuginnSession.Uids(await _session.ResultAsync("search_tasks", $$"""{"list":"{{_session.HomePersonalId}}"}""")));
    }

    [Fact]
    public async Task ExplainsWhatsWrongWithAnArgument()
    {
        string ambiguous = await _session.ErrorAsync("search_tasks", """{"list":"Personal"}""");
        Assert.Contains("Several lists are called \"Personal\"", ambiguous, StringComparison.Ordinal);
        Assert.Contains($"id {_session.HomePersonalId} in norn@home.example.com", ambiguous, StringComparison.Ordinal);

        string unknown = await _session.ErrorAsync("search_tasks", """{"list":"Groceries"}""");
        Assert.Contains("There's no list called \"Groceries\". The lists are: Personal, Work.", unknown, StringComparison.Ordinal);

        Assert.Contains("Use today, focus, upcoming, overdue, started or all.",
            await _session.ErrorAsync("search_tasks", """{"view":"tomorrow"}"""), StringComparison.Ordinal);
        Assert.Contains("isn't a view", await _session.ErrorAsync("search_tasks", """{"view":"1"}"""), StringComparison.Ordinal);
        Assert.Contains("limit must be from 1 to 200", await _session.ErrorAsync("search_tasks", """{"limit":0}"""), StringComparison.Ordinal);
        Assert.Contains("no task with uid \"nope\"", await _session.ErrorAsync("get_task", """{"uid":"nope"}"""), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaysWhenThereAreMoreResults()
    {
        JsonElement results = await _session.ResultAsync("search_tasks", """{"limit":2}""");
        Assert.Equal(["taxes", "ship"], HuginnSession.Uids(results));
        Assert.Equal(2, results.GetProperty("count").GetInt32());
        Assert.True(results.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task GetsEverythingAboutATask()
    {
        JsonElement taxes = await _session.ResultAsync("get_task", """{"uid":"taxes"}""");
        Assert.Equal("File taxes", taxes.GetProperty("title").GetString());
        Assert.Equal(_session.PersonalId, taxes.GetProperty("listId").GetInt64());
        Assert.Equal("Use last year's folder", taxes.GetProperty("notes").GetString());
        Assert.True(taxes.GetProperty("overdue").GetBoolean());
        Assert.False(taxes.GetProperty("pendingSync").GetBoolean());
        JsonElement subtask = Assert.Single(taxes.GetProperty("subtasks").EnumerateArray());
        Assert.Equal("receipts", subtask.GetProperty("uid").GetString());
        Assert.Equal("Gather receipts for taxes", subtask.GetProperty("title").GetString());

        JsonElement receipts = await _session.ResultAsync("get_task", """{"uid":"receipts"}""");
        Assert.Equal("taxes", receipts.GetProperty("parent").GetProperty("uid").GetString());

        JsonElement review = await _session.ResultAsync("get_task", """{"uid":"review"}""");
        Assert.StartsWith("Every week", review.GetProperty("repeat").GetString(), StringComparison.Ordinal);
        Assert.Equal(["15 minutes before start"], review.GetProperty("reminders").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("2026-12-21", review.GetProperty("start").GetString());
    }

    [Fact]
    public async Task KeepsApostrophesReadable()
    {
        CallToolResult result = await _session.CallAsync("get_task", """{"uid":"taxes"}""");
        Assert.Contains("last year's folder", HuginnSession.Text(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OffersTodayOverdueAndListsAsResources()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IList<McpClientResource> resources = await _session.Client.ListResourcesAsync(cancellationToken: ct);
        Assert.Equal(["norn://lists", "norn://overdue", "norn://today"], resources.Select(r => r.Uri).Order(StringComparer.Ordinal));
        IList<McpClientResourceTemplate> templates = await _session.Client.ListResourceTemplatesAsync(cancellationToken: ct);
        Assert.Equal("norn://tasks/{uid}", Assert.Single(templates).UriTemplate);

        Assert.Equal(["taxes", "ship", "milk"], HuginnSession.Uids(await ReadAsync("norn://today")));
        Assert.Equal(["taxes"], HuginnSession.Uids(await ReadAsync("norn://overdue")));
        Assert.Equal(3, (await ReadAsync("norn://lists")).GetArrayLength());
        Assert.Equal("Call Mom", (await ReadAsync("norn://tasks/mom")).GetProperty("title").GetString());
    }

    private async Task<JsonElement> ReadAsync(string uri)
    {
        ReadResourceResult result = await _session.Client.ReadResourceAsync(uri, cancellationToken: TestContext.Current.CancellationToken);
        TextResourceContents contents = Assert.IsType<TextResourceContents>(Assert.Single(result.Contents));
        Assert.Equal("application/json", contents.MimeType);
        using JsonDocument json = JsonDocument.Parse(contents.Text);
        return json.RootElement.Clone();
    }
}
