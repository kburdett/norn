// Spike: does an MCP server on ModelContextProtocol.Core work under Native AOT,
// over a named pipe reached through a stdio relay? See README.md.
using System.ComponentModel;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

return args switch
{
    ["serve-stdio"] => await ServeStdio(),
    ["serve-pipe", var name] => await ServePipe(name),
    ["relay", var name] => await Relay(name),
    ["schemas"] => PrintSchemas(),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("usage: McpAot serve-stdio | serve-pipe <name> | relay <name> | schemas");
    return 2;
}

static async Task<int> ServeStdio()
{
    var options = Sample.Options();
    await using var transport = new StdioServerTransport("McpAot", NullLoggerFactory.Instance);
    await using var server = McpServer.Create(transport, options, NullLoggerFactory.Instance, null);
    await server.RunAsync();
    return 0;
}

// What Norn would do: one pipe, current user only, a session per connection.
static async Task<int> ServePipe(string name)
{
    var options = Sample.Options();
    Console.Error.WriteLine($"listening on \\\\.\\pipe\\{name}");
    while (true)
    {
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.WaitForConnectionAsync();
        _ = Task.Run(async () =>
        {
            await using (pipe)
            {
                try
                {
                    await using var transport = new StreamServerTransport(pipe, pipe, "McpAot", NullLoggerFactory.Instance);
                    await using var server = McpServer.Create(transport, options, NullLoggerFactory.Instance, null);
                    await server.RunAsync();
                }
                catch (Exception e) when (e is IOException or OperationCanceledException)
                {
                }
                Console.Error.WriteLine("session ended");
            }
        });
    }
}

// What norn-mcp would do: bytes in, bytes out, no MCP knowledge at all.
static async Task<int> Relay(string name)
{
    await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    try
    {
        await pipe.ConnectAsync(2000);
    }
    catch (TimeoutException)
    {
        Console.Error.WriteLine("Norn isn't running.");
        return 1;
    }
    await using var stdin = Console.OpenStandardInput();
    await using var stdout = Console.OpenStandardOutput();
    var up = Task.Run(async () =>
    {
        await stdin.CopyToAsync(pipe);
        pipe.WaitForPipeDrain();
    });
    var down = pipe.CopyToAsync(stdout);
    await Task.WhenAny(up, down);
    // Client closed stdin: give the server a moment to answer what's in flight.
    if (up.IsCompleted)
    {
        try { await down.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (TimeoutException) { }
    }
    return 0;
}

static int PrintSchemas()
{
    foreach (var tool in Sample.Options().ToolCollection!)
        Console.WriteLine($"{tool.ProtocolTool.Name}: {tool.ProtocolTool.InputSchema.GetRawText()}");
    return 0;
}

internal enum Priority { None, Low, Medium, High }

internal sealed record TaskSummary(string Uid, string Title, string List, DateOnly? Due, Priority Priority);

internal sealed record TaskDetail(string Uid, string Title, string List, DateOnly? Due, Priority Priority,
    string? Notes, IReadOnlyList<string> Categories, DateTimeOffset? Completed);

[JsonSourceGenerationOptions(UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TaskSummary))]
[JsonSerializable(typeof(TaskSummary[]))]
[JsonSerializable(typeof(TaskDetail))]
[JsonSerializable(typeof(Priority))]
[JsonSerializable(typeof(DateOnly?))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
internal sealed partial class SpikeJson : JsonSerializerContext;

internal static class Sample
{
    private static readonly TaskDetail[] Tasks =
    [
        new("a1", "Buy milk", "Groceries", new DateOnly(2026, 12, 18), Priority.Low, null, ["errand"], null),
        new("a2", "File taxes", "Personal", new DateOnly(2026, 12, 15), Priority.High, "Use last year's folder", [], null),
        new("a3", "Call Mom", "Personal", null, Priority.None, null, ["family"], null),
    ];

    private static int s_created;

    public static readonly JsonSerializerOptions Json = Build();

    private static JsonSerializerOptions Build()
    {
        var json = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions);
        json.TypeInfoResolverChain.Insert(0, SpikeJson.Default);
        json.MakeReadOnly();
        return json;
    }

    public static McpServerOptions Options() => new()
    {
        ServerInfo = new Implementation { Name = "McpAot", Version = "0.0.1" },
        ServerInstructions = "A spike that pretends to be Norn.",
        ToolCollection =
        [
            McpServerTool.Create(SearchTasks, new() { Name = "search_tasks", SerializerOptions = Json, ReadOnly = true }),
            McpServerTool.Create(GetTask, new() { Name = "get_task", SerializerOptions = Json, ReadOnly = true, UseStructuredContent = true }),
            McpServerTool.Create(CreateTask, new() { Name = "create_task", SerializerOptions = Json }),
        ],
        ResourceCollection =
        [
            McpServerResource.Create(Today, new() { UriTemplate = "norn://today", Name = "today", MimeType = "application/json", SerializerOptions = Json }),
            McpServerResource.Create(TaskResource, new() { UriTemplate = "norn://tasks/{uid}", Name = "task", MimeType = "application/json", SerializerOptions = Json }),
        ],
        PromptCollection =
        [
            McpServerPrompt.Create(PlanMyDay, new() { Name = "plan_my_day", SerializerOptions = Json }),
        ],
    };

    [Description("Searches tasks by text in the title or notes.")]
    private static TaskSummary[] SearchTasks(
        [Description("Text to look for.")] string query,
        [Description("Most results to return.")] int limit = 10) =>
        [.. Tasks.Where(t => t.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (t.Notes?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            .Take(limit).Select(Summary)];

    [Description("Gets one task with its notes and categories.")]
    private static TaskDetail GetTask([Description("The task's UID.")] string uid) =>
        Tasks.FirstOrDefault(t => t.Uid == uid) ?? throw new McpException($"No task with UID {uid}.");

    [Description("Creates a task.")]
    private static TaskSummary CreateTask(
        [Description("What needs doing.")] string title,
        [Description("When it's due, if ever.")] DateOnly? due = null,
        Priority priority = Priority.None,
        string? list = null) =>
        new($"n{Interlocked.Increment(ref s_created)}", title, list ?? "Tasks", due, priority);

    [Description("Tasks due today or overdue.")]
    private static string Today() =>
        JsonSerializer.Serialize(Tasks.Where(t => t.Due <= new DateOnly(2026, 12, 18)).Select(Summary).ToArray(),
            SpikeJson.Default.TaskSummaryArray);

    [Description("One task, by UID.")]
    private static TextResourceContents TaskResource(string uid) => new()
    {
        Uri = $"norn://tasks/{uid}",
        MimeType = "application/json",
        Text = JsonSerializer.Serialize(GetTask(uid), SpikeJson.Default.TaskDetail),
    };

    [Description("Helps plan the day from what's due.")]
    private static ChatMessage[] PlanMyDay([Description("Hours available today.")] int hours = 8) =>
    [
        new(ChatRole.User, $"I have {hours} hours today. Here is what's due:\n{Today()}\nWhat should I do first?"),
    ];

    private static TaskSummary Summary(TaskDetail t) => new(t.Uid, t.Title, t.List, t.Due, t.Priority);
}
