using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Norn.Data;

namespace Norn.Agent.Tests;

/// <summary>
/// A database of made-up tasks, Huginn serving it on a pipe of its own, and a real MCP client
/// connected over that pipe: the path an agent's requests take, minus norn-mcp's byte copying.
/// </summary>
internal sealed class HuginnSession : IAsyncDisposable
{
    /// <summary>Saturday, Dec 19, 2026, 10:00, in a UTC+1 zone.</summary>
    public static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.FromHours(1));

    private readonly string _database;

    private HuginnSession(string database, string pipeName, Huginn huginn, McpClient client, DirectWriter? writer, FakeTimeProvider clock)
    {
        Clock = clock;
        _database = database;
        Writer = writer;
        PipeName = pipeName;
        Huginn = huginn;
        Client = client;
    }

    public string PipeName { get; }

    public FakeTimeProvider Clock { get; }

    public Huginn Huginn { get; }

    public McpClient Client { get; private set; }

    /// <summary>The app's writer, as tests stand it in (null for a read-only Huginn).</summary>
    public DirectWriter? Writer { get; }

    /// <summary>The writer's connection, for checking and changing what the agent changed.</summary>
    public PimStore Store => Writer?.Store ?? throw new InvalidOperationException("Started read-only.");

    public long PersonalId { get; private set; }

    public long WorkId { get; private set; }

    public long HomePersonalId { get; private set; }

    /// <param name="writable">With the write tools (through a <see cref="DirectWriter"/>), or read-only.</param>
    /// <param name="confirmer">With the confirmed tools (deletes, bulk changes), answered by this; needs <paramref name="writable"/>.</param>
    /// <param name="logger">Where Huginn logs; by default, nowhere.</param>
    /// <param name="wrapWriter">Stands something in front of the writer Huginn is given (to make writes fail, say); needs <paramref name="writable"/>.</param>
    public static async Task<HuginnSession> StartAsync(
        bool writable = false, FakeConfirmer? confirmer = null, ILogger? logger = null, Func<IAgentWriter, IAgentWriter>? wrapWriter = null)
    {
        string database = Path.Combine(Path.GetTempPath(), "norn-tests", Guid.NewGuid().ToString("N") + ".db");
        (long Personal, long Work, long HomePersonal) ids = Seed(database);
        FakeTimeProvider clock = new(Now.ToUniversalTime());
        // Europe/Paris is UTC+1 in December, like the seeded times assume, and has an IANA ID to write.
        clock.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris"));
        string pipeName = "norn-test-" + Guid.NewGuid().ToString("N");
        DirectWriter? writer = writable ? new DirectWriter(PimStore.Open(database, clock)) : null;
        IAgentWriter? given = writer is null || wrapWriter is null ? writer : wrapWriter(writer);
        Huginn huginn = new(database, pipeName, clock, given, confirmer, logger);
        huginn.Start();
        McpClient client = await ConnectAsync(pipeName);
        return new HuginnSession(database, pipeName, huginn, client, writer, clock)
        {
            PersonalId = ids.Personal,
            WorkId = ids.Work,
            HomePersonalId = ids.HomePersonal,
        };
    }

    public static async Task<McpClient> ConnectAsync(string pipeName, int timeoutMs = 5000)
    {
        NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeoutMs, TestContext.Current.CancellationToken);
        StreamClientTransport transport = new(pipe, pipe, NullLoggerFactory.Instance);
        McpClientOptions options = new() { ClientInfo = new Implementation { Name = "test-agent", Title = "Test Agent", Version = "1" } };
        return await McpClient.CreateAsync(transport, options, NullLoggerFactory.Instance, TestContext.Current.CancellationToken);
    }

    /// <summary>Calls a tool with arguments written as JSON, so nothing needs reflection.</summary>
    public async Task<CallToolResult> CallAsync(string tool, string arguments = "{}")
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        Dictionary<string, JsonElement> args = json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        return await Client.CallToolAsync(new CallToolRequestParams { Name = tool, Arguments = args }, TestContext.Current.CancellationToken);
    }

    /// <summary>A successful call's JSON result.</summary>
    public async Task<JsonElement> ResultAsync(string tool, string arguments = "{}")
    {
        CallToolResult result = await CallAsync(tool, arguments);
        Assert.True(result.IsError is not true, Text(result));
        using JsonDocument json = JsonDocument.Parse(Text(result));
        return json.RootElement.Clone();
    }

    /// <summary>A refused call's message.</summary>
    public async Task<string> ErrorAsync(string tool, string arguments)
    {
        CallToolResult result = await CallAsync(tool, arguments);
        Assert.True(result.IsError, "Expected an error, got: " + Text(result));
        return Text(result);
    }

    public static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    public static List<string> Uids(JsonElement results) =>
        [.. results.GetProperty("tasks").EnumerateArray().Select(t => t.GetProperty("uid").GetString()!)];

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await Huginn.DisposeAsync();
        Writer?.Dispose();
        SqliteCleanup();
    }

    private void SqliteCleanup()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_database + suffix); }
            catch (IOException) { /* best effort */ }
        }
    }

    private static (long Personal, long Work, long HomePersonal) Seed(string database)
    {
        using PimStore store = PimStore.Open(database);
        StoredAccount cloud = store.UpsertAccount(new Uri("https://cloud.example.com/"), "norn", null, null);
        StoredAccount home = store.UpsertAccount(new Uri("https://home.example.com/"), "norn", null, null);
        StoredCalendar personal = store.UpsertCollection(cloud.Id, "/cal/personal/", "Personal", "#B52A2A", true, false, false);
        StoredCalendar work = store.UpsertCollection(cloud.Id, "/cal/work/", "Work", null, true, false, false);
        StoredCalendar homePersonal = store.UpsertCollection(home.Id, "/cal/personal/", "Personal", null, true, false, true);

        Pull(store, personal,
            Todo("milk", "Buy milk", "DUE;VALUE=DATE:20261219", "PRIORITY:9", "CATEGORIES:Errand"),
            Todo("taxes", "File taxes", "DUE;VALUE=DATE:20261215", "PRIORITY:1", "DESCRIPTION:Use last year's folder"),
            Todo("mom", "Call Mom"),
            Todo("old", "Return library books", "STATUS:COMPLETED", "COMPLETED:20261201T100000Z"),
            Todo("receipts", "Gather receipts for taxes", "DUE;VALUE=DATE:20261230", "RELATED-TO:taxes"),
            Todo("review", "Weekly review", "DTSTART;VALUE=DATE:20261221", "DUE;VALUE=DATE:20261221", "RRULE:FREQ=WEEKLY;BYDAY=MO",
                "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:Review", "TRIGGER:-PT15M", "END:VALARM"));
        // 14:00 UTC is 15:00 in the test zone: due today, later than now, so not overdue yet.
        Pull(store, work, Todo("ship", "Ship the release", "DUE:20261219T140000Z", "PRIORITY:5"));
        Pull(store, homePersonal, Todo("plants", "Water plants"));
        return (personal.Id, work.Id, homePersonal.Id);
    }

    private static void Pull(PimStore store, StoredCalendar list, params (string Uid, string Ics)[] items) =>
        store.ApplyPull(list.Id, [.. items.Select(i => new ItemFromServer($"{list.Href}{i.Uid}.ics", "\"1\"", i.Ics))], [],
            new CollectionSyncState("t", null));

    private static (string, string) Todo(string uid, string summary, params string[] extra) =>
        (uid, string.Join("\r\n", [
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//test//EN",
            "BEGIN:VTODO", $"UID:{uid}", "DTSTAMP:20261127T200000Z", $"SUMMARY:{summary}", .. extra, "END:VTODO",
            "END:VCALENDAR", ""]));
}

/// <summary>Stands in for the app's writer: its own connection, one write at a time.</summary>
internal sealed class DirectWriter(PimStore store) : IAgentWriter, IDisposable
{
    private readonly Lock _gate = new();

    public PimStore Store { get; } = store;

    public Task<T> WriteAsync<T>(Func<PimStore, T> write) => Task.Run(() =>
    {
        lock (_gate) return write(Store);
    });

    public void Dispose() => Store.Dispose();
}
/// <summary>Stands in for the app's dialog: records each request and answers as the test says.</summary>
internal sealed class FakeConfirmer : IAgentConfirmer
{
    private readonly TaskCompletionSource<AgentConfirmation> _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<AgentConfirmation> Requests { get; } = [];

    /// <summary>The answer; by default, allowed.</summary>
    public Func<AgentConfirmation, CancellationToken, Task<bool>> Answer { get; set; } = (_, _) => Task.FromResult(true);

    /// <summary>Completes when the first request arrives.</summary>
    public Task<AgentConfirmation> Asked => _asked.Task;

    public async Task<bool> ConfirmAsync(AgentConfirmation request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        _asked.TrySetResult(request);
        return await Answer(request, cancellationToken);
    }
}
