using Microsoft.Extensions.Logging;
using Norn.Data;

namespace Norn.Agent.Tests;

/// <summary>
/// What Huginn logs about tool calls: tool names and what diagnoses a failure, never the task
/// content in arguments, refusals or exception messages (design: "Logging").
/// </summary>
public sealed class HuginnLoggingTests
{
    /// <summary>Task content and arguments the tests below send or touch; none may reach the log.</summary>
    private static readonly string[] s_content =
    [
        "Zanzibar dentist", "Ask about the crown", "Buy milk", "milk", "nope-uid", "tomorrow-ish", "urgent-ish",
        "read-only", "Bad line in",
    ];

    [Fact]
    public async Task LogsToolNamesButNoContentForWritesRefusalsAndBadInput()
    {
        CapturingLogger log = new();
        await using HuginnSession session = await HuginnSession.StartAsync(writable: true, logger: log);

        await session.ResultAsync("create_task", """{"title":"Zanzibar dentist","notes":"Ask about the crown","list":"Work"}""");
        Assert.Contains(log.Messages, m => m.StartsWith("Agent called create_task in ", StringComparison.Ordinal));

        // Refused by the store: the other account's list is read-only.
        await session.ErrorAsync("move_task", $$"""{"uid":"milk","list":"{{session.HomePersonalId}}"}""");
        Assert.Contains("Agent call to move_task refused", log.Messages);

        // Bad input, refused before any write: logged as a refusal too.
        await session.ErrorAsync("create_task", """{"title":"Zanzibar dentist","due":"tomorrow-ish"}""");
        await session.ErrorAsync("update_task", """{"uid":"nope-uid","priority":"urgent-ish"}""");
        Assert.Contains("Agent call to create_task refused", log.Messages);
        Assert.Contains("Agent call to update_task refused", log.Messages);
        Assert.Contains(log.Messages, m => m.StartsWith("Agent called update_task in ", StringComparison.Ordinal));

        AssertNoContent(log);
    }

    [Fact]
    public async Task LogsBadInputToConfirmedToolsAsRefusals()
    {
        CapturingLogger log = new();
        FakeConfirmer confirmer = new();
        await using HuginnSession session = await HuginnSession.StartAsync(writable: true, confirmer, log);

        await session.ErrorAsync("update_tasks", """{"uids":["milk"],"priority":"urgent-ish"}""");
        await session.ErrorAsync("complete_tasks", """{"uids":[" "]}""");
        Assert.Contains("Agent call to update_tasks refused", log.Messages);
        Assert.Contains("Agent call to complete_tasks refused", log.Messages);
        Assert.Contains(log.Messages, m => m.StartsWith("Agent called complete_tasks in ", StringComparison.Ordinal));
        Assert.Empty(confirmer.Requests);

        AssertNoContent(log);
    }

    [Fact]
    public async Task LogsAFailureByTypeAndFramesWithoutItsMessage()
    {
        CapturingLogger log = new();
        await using HuginnSession session = await HuginnSession.StartAsync(writable: true, logger: log, wrapWriter: _ => new FailingWriter());

        string error = await session.ErrorAsync("create_task", """{"title":"Zanzibar dentist"}""");
        Assert.Contains("Norn's log", error, StringComparison.Ordinal);

        string failed = Assert.Single(log.Messages, m => m.StartsWith("Agent call to create_task failed: ", StringComparison.Ordinal));
        Assert.Contains("System.FormatException -> System.IO.InvalidDataException", failed, StringComparison.Ordinal);
        Assert.Contains($"(0x{new FormatException().HResult:X8})", failed, StringComparison.Ordinal);
        AssertNoContent(log);
    }

    private static void AssertNoContent(CapturingLogger log)
    {
        Assert.NotEmpty(log.Messages);
        Assert.All(log.Exceptions, Assert.Null);
        foreach (string message in log.Messages)
        {
            foreach (string content in s_content)
                Assert.DoesNotContain(content, message, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Every write fails, with messages that quote a task, as a parser's might.</summary>
    private sealed class FailingWriter : IAgentWriter
    {
        public async Task<T> WriteAsync<T>(Func<PimStore, T> write)
        {
            await Task.Yield();
            throw new FormatException("Bad line in “Buy milk”", new InvalidDataException("uid milk"));
        }
    }
}

/// <summary>Keeps each log entry as it would be written, and the exception (if any) passed with it.</summary>
internal sealed class CapturingLogger : ILogger
{
    private readonly Lock _gate = new();
    private readonly List<string> _messages = [];
    private readonly List<Exception?> _exceptions = [];

    public List<string> Messages
    {
        get { lock (_gate) return [.. _messages]; }
    }

    public List<Exception?> Exceptions
    {
        get { lock (_gate) return [.. _exceptions]; }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        string message = formatter(state, exception);
        lock (_gate)
        {
            _messages.Add(message);
            _exceptions.Add(exception);
        }
    }
}
