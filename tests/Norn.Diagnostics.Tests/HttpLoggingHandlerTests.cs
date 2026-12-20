using System.Net;
using Microsoft.Extensions.Logging;

namespace Norn.Diagnostics.Tests;

public class HttpLoggingHandlerTests
{
    private static readonly Uri s_item = new("https://dav.example.com/calendars/kevin/personal/1234-uid.ics?x=secret");
    private const string RedactedItem = "dav.example.com/calendars/~user/personal/~item.ics";

    [Fact]
    public async Task SuccessIsLoggedAtDebugWithTheRedactedTargetAndStatus()
    {
        CapturingLogger log = new(LogLevel.Debug);
        using HttpMessageInvoker invoker = Invoker(log, (_, _) => new HttpResponseMessage(HttpStatusCode.MultiStatus));

        using HttpResponseMessage response = await Send(invoker, TestContext.Current.CancellationToken);

        LogEntry entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.StartsWith("REPORT " + RedactedItem + " -> 207 in ", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("kevin", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NothingIsLoggedWhenDebugIsOff()
    {
        CapturingLogger log = new(LogLevel.Information);
        using HttpMessageInvoker invoker = Invoker(log, (_, _) => new HttpResponseMessage(HttpStatusCode.OK));

        using HttpResponseMessage response = await Send(invoker, TestContext.Current.CancellationToken);

        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task HttpRequestExceptionIsLoggedWithoutItsMessageAndRethrown()
    {
        CapturingLogger log = new(LogLevel.Information);
        HttpRequestException thrown = new(HttpRequestError.NameResolutionError, "No such host: " + s_item);
        using HttpMessageInvoker invoker = Invoker(log, (_, _) => throw thrown);

        HttpRequestException caught = await Assert.ThrowsAsync<HttpRequestException>(() => Send(invoker, TestContext.Current.CancellationToken));

        Assert.Same(thrown, caught);
        LogEntry entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(RedactedItem, entry.Message, StringComparison.Ordinal);
        Assert.Contains("HttpRequestException (NameResolutionError)", entry.Message, StringComparison.Ordinal);
        Assert.Contains(" ms", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("kevin", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IOExceptionIsLoggedAndRethrown()
    {
        CapturingLogger log = new(LogLevel.Information);
        IOException thrown = new("Unable to read data from the transport connection.");
        using HttpMessageInvoker invoker = Invoker(log, (_, _) => throw thrown);

        IOException caught = await Assert.ThrowsAsync<IOException>(() => Send(invoker, TestContext.Current.CancellationToken));

        Assert.Same(thrown, caught);
        LogEntry entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("failed after", entry.Message, StringComparison.Ordinal);
        Assert.Contains("IOException", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TimeoutIsLoggedAndRethrown()
    {
        CapturingLogger log = new(LogLevel.Information);
        TaskCanceledException thrown = new("The operation was canceled.", new TimeoutException());
        using HttpMessageInvoker invoker = Invoker(log, (_, _) => throw thrown);

        TaskCanceledException caught = await Assert.ThrowsAsync<TaskCanceledException>(() => Send(invoker, TestContext.Current.CancellationToken));

        Assert.Same(thrown, caught);
        LogEntry entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.StartsWith("REPORT " + RedactedItem + " timed out after ", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellationIsNotLoggedAsAFailure()
    {
        CapturingLogger log = new(LogLevel.Debug);
        using CancellationTokenSource cancel = new();
        using HttpMessageInvoker invoker = Invoker(log, (_, token) =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send(invoker, cancel.Token));

        Assert.Empty(log.Entries);
    }

    private static HttpMessageInvoker Invoker(CapturingLogger log, Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) =>
        new(new HttpLoggingHandler(log, "kevin") { InnerHandler = new FakeHandler(respond) }, disposeHandler: true);

    private static async Task<HttpResponseMessage> Send(HttpMessageInvoker invoker, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(new HttpMethod("REPORT"), s_item);
        return await invoker.SendAsync(request, cancellationToken);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request, cancellationToken));
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class CapturingLogger(LogLevel minimum) : ILogger
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Entries.Add(new LogEntry(logLevel, formatter(state, exception)));
        }
    }
}
