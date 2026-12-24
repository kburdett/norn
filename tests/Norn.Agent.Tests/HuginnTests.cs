using System.IO.Pipes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Norn.Agent.Tests;

/// <summary>Huginn's pipe: sessions, stopping and starting.</summary>
public sealed class HuginnTests
{
    /// <summary>How long a step may take before the test fails; none should come near it.</summary>
    private static readonly TimeSpan s_failAfter = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ServesSeveralSessionsAtOnce()
    {
        await using HuginnSession session = await HuginnSession.StartAsync();
        await using McpClient second = await HuginnSession.ConnectAsync(session.PipeName);
        Assert.Equal("norn", second.ServerInfo?.Name);
        Assert.Equal(["taxes"], HuginnSession.Uids(await session.ResultAsync("search_tasks", """{"view":"overdue"}""")));
        Assert.NotEmpty(await second.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StopsListeningWhenStoppedAndStartsAgain()
    {
        await using HuginnSession session = await HuginnSession.StartAsync();
        await session.Huginn.StopAsync();
        Assert.False(session.Huginn.IsRunning);
        await Assert.ThrowsAsync<TimeoutException>(() => HuginnSession.ConnectAsync(session.PipeName, timeoutMs: 300));

        session.Huginn.Start();
        await using McpClient again = await HuginnSession.ConnectAsync(session.PipeName);
        Assert.NotEmpty(await again.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StoppingDuringAConfirmationLeavesTheCallersThreadFree()
    {
        CapturingLogger log = new();
        TaskCompletionSource callerIsFree = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeConfirmer confirmer = new()
        {
            // Like the app's dialog: it closes when cancelled, but needs the thread that called StopAsync to do it.
            Answer = async (_, cancelled) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancelled).ContinueWith(_ => { }, TaskScheduler.Default);
                await callerIsFree.Task;
                throw new OperationCanceledException(cancelled);
            },
        };
        await using HuginnSession session = await HuginnSession.StartAsync(writable: true, confirmer, log);
        Task<CallToolResult> call = session.CallAsync("delete_tasks", """{"uids":["milk"]}""");
        await confirmer.Asked.WaitAsync(s_failAfter, TestContext.Current.CancellationToken);

        StuckContext context = new();
        SynchronizationContext? before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        Task stop;
        try
        {
            stop = session.Huginn.StopAsync();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
        Assert.False(session.Huginn.IsRunning);
        callerIsFree.SetResult();

        // The session's clock stands still, so this can't be the time limit letting go.
        await stop.WaitAsync(s_failAfter, TestContext.Current.CancellationToken);
        Assert.Equal(0, context.Posts);
        Assert.Contains("Huginn stopped", log.Messages);
        await AssertEndedWithoutDeletingAsync(session, call);
    }

    [Fact]
    public async Task StopsWithoutASessionThatOutlivesTheLimit()
    {
        CapturingLogger log = new();
        TaskCompletionSource<bool> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeConfirmer confirmer = new() { Answer = (_, _) => answer.Task };
        await using HuginnSession session = await HuginnSession.StartAsync(writable: true, confirmer, log);
        Task<CallToolResult> call = session.CallAsync("delete_tasks", """{"uids":["milk"]}""");
        await confirmer.Asked.WaitAsync(s_failAfter, TestContext.Current.CancellationToken);

        Task stop = session.Huginn.StopAsync();
        Assert.False(stop.IsCompleted);
        session.Clock.Advance(TimeSpan.FromSeconds(3));
        await stop.WaitAsync(s_failAfter, TestContext.Current.CancellationToken);
        Assert.Contains("Huginn is stopping with agent sessions still running: 1", log.Messages);

        answer.SetResult(false);
        await AssertEndedWithoutDeletingAsync(session, call);
    }

    [Fact]
    public async Task StartingWhileAStopIsFinishingEndsRunning()
    {
        TaskCompletionSource<bool> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeConfirmer confirmer = new() { Answer = (_, _) => answer.Task };
        await using HuginnSession session = await HuginnSession.StartAsync(writable: true, confirmer);
        Task<CallToolResult> call = session.CallAsync("delete_tasks", """{"uids":["milk"]}""");
        await confirmer.Asked.WaitAsync(s_failAfter, TestContext.Current.CancellationToken);

        // The unanswered confirmation holds the first run open while the second starts.
        Task stop = session.Huginn.StopAsync();
        session.Huginn.Start();
        Assert.True(session.Huginn.IsRunning);
        Assert.False(stop.IsCompleted);
        await using McpClient again = await HuginnSession.ConnectAsync(session.PipeName);

        answer.SetResult(false);
        await stop.WaitAsync(s_failAfter, TestContext.Current.CancellationToken);
        await AssertEndedWithoutDeletingAsync(session, call);

        // The late stop closed its own store and sessions, not the new run's.
        Assert.True(session.Huginn.IsRunning);
        await AssertReadsAsync(again);
    }

    [Fact]
    public async Task FlippingTheSwitchQuicklyEndsAsLastAsked()
    {
        await using HuginnSession session = await HuginnSession.StartAsync();
        List<Task> stops = [];
        for (int i = 0; i < 20; i++)
        {
            stops.Add(session.Huginn.StopAsync());
            session.Huginn.Start();
        }
        // Connecting at once: no stopped run's pipe may take this client.
        await using McpClient again = await HuginnSession.ConnectAsync(session.PipeName);
        await Task.WhenAll(stops).WaitAsync(s_failAfter, TestContext.Current.CancellationToken);
        Assert.True(session.Huginn.IsRunning);
        await AssertReadsAsync(again);
    }

    [Fact]
    public async Task TwoStopsAtOnceBothWaitForTheSameEnd()
    {
        CapturingLogger log = new();
        TaskCompletionSource<bool> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeConfirmer confirmer = new() { Answer = (_, _) => answer.Task };
        await using HuginnSession session = await HuginnSession.StartAsync(writable: true, confirmer, log);
        Task<CallToolResult> call = session.CallAsync("delete_tasks", """{"uids":["milk"]}""");
        await confirmer.Asked.WaitAsync(s_failAfter, TestContext.Current.CancellationToken);

        Task first = session.Huginn.StopAsync();
        Task second = session.Huginn.StopAsync();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        answer.SetResult(false);
        await Task.WhenAll(first, second).WaitAsync(s_failAfter, TestContext.Current.CancellationToken);
        Assert.False(session.Huginn.IsRunning);
        Assert.Single(log.Messages, m => m == "Huginn stopped");
        await AssertEndedWithoutDeletingAsync(session, call);
    }

    [Fact]
    public async Task StoppingWhenNeverStartedDoesNothing()
    {
        CapturingLogger log = new();
        await using Huginn huginn = new("never-opened.db", "norn-test-" + Guid.NewGuid().ToString("N"), TimeProvider.System, logger: log);
        Task stop = huginn.StopAsync();
        Assert.True(stop.IsCompletedSuccessfully);
        Assert.False(huginn.IsRunning);
        Assert.Empty(log.Messages);
    }

    [Fact]
    public async Task StoppingDisconnectsConnectedClients()
    {
        await using HuginnSession session = await HuginnSession.StartAsync();
        await using NamedPipeClientStream pipe = new(".", session.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(TestContext.Current.CancellationToken);
        await session.Huginn.StopAsync().WaitAsync(s_failAfter, TestContext.Current.CancellationToken);

        await AssertDisconnectedAsync(pipe);
        await session.Client.Completion.WaitAsync(s_failAfter, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AClientThatConnectsAsItStopsIsDisconnected()
    {
        await using HuginnSession session = await HuginnSession.StartAsync();
        await session.Huginn.StopAsync().WaitAsync(s_failAfter, TestContext.Current.CancellationToken);
        for (int i = 0; i < 100; i++)
        {
            session.Huginn.Start();
            await using NamedPipeClientStream pipe = new(".", session.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(TestContext.Current.CancellationToken);
            Thread.SpinWait(i); // a little later each time, so the stop meets the connection at every stage
            await session.Huginn.StopAsync().WaitAsync(s_failAfter, TestContext.Current.CancellationToken);
            await AssertDisconnectedAsync(pipe);
        }
    }

    [Fact]
    public async Task GivesUpWhenThePipesNameIsTaken()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses a pipe name that's in use this way, and Norn only runs there.");
        CapturingLogger log = new();
        await using HuginnSession session = await HuginnSession.StartAsync(logger: log);
        await session.Huginn.StopAsync().WaitAsync(s_failAfter, TestContext.Current.CancellationToken);

        // Windows denies access to a pipe name in use with another direction.
        await using (NamedPipeServerStream taken = new(session.PipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances))
        {
            session.Huginn.Start();
            Assert.False(session.Huginn.IsRunning);
            Assert.Single(log.Exceptions.OfType<UnauthorizedAccessException>());
            await session.Huginn.StopAsync().WaitAsync(s_failAfter, TestContext.Current.CancellationToken);
        }

        session.Huginn.Start();
        Assert.True(session.Huginn.IsRunning);
        await using McpClient again = await HuginnSession.ConnectAsync(session.PipeName);
        await AssertReadsAsync(again);
    }

    /// <summary>
    /// A delete that a stop interrupted: its caller is told something, and the task is still there.
    /// Whether that's a refusal or a broken connection depends on which gets to the pipe first.
    /// </summary>
    private static async Task AssertEndedWithoutDeletingAsync(HuginnSession session, Task<CallToolResult> call)
    {
        Task ended = await Task.WhenAny(call, Task.Delay(s_failAfter, TestContext.Current.CancellationToken));
        Assert.Same(call, ended);
        _ = call.Exception; // seen: a broken connection is one of the right answers
        Assert.Single(session.Store.FindItemsByUid("milk"));
    }

    /// <summary>A tool call that needs the run's store, not only its pipe.</summary>
    private static async Task AssertReadsAsync(McpClient client)
    {
        CallToolResult result = await client.CallToolAsync(new CallToolRequestParams { Name = "search_tasks" }, TestContext.Current.CancellationToken);
        Assert.True(result.IsError is not true, HuginnSession.Text(result));
    }

    /// <summary>A UI thread that never gets round to what is posted to it.</summary>
    private sealed class StuckContext : SynchronizationContext
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);

        public override void Send(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);
    }

    [Fact]
    public void NamesOnePipePerDatabase()
    {
        string a = HuginnPipe.NameFor(Path.Combine(Path.GetTempPath(), "a", "pim.db"));
        Assert.Equal(a, HuginnPipe.NameFor(Path.Combine(Path.GetTempPath(), "A", "PIM.db")));
        Assert.NotEqual(a, HuginnPipe.NameFor(Path.Combine(Path.GetTempPath(), "b", "pim.db")));
        Assert.StartsWith("Norn-Huginn-", a, StringComparison.Ordinal);
        Assert.Equal("Norn-Huginn-".Length + 32, a.Length);
    }

    /// <summary>Huginn closed its side: the end of the stream, or on Linux (where a pipe is a socket) perhaps a reset.</summary>
    private static async Task AssertDisconnectedAsync(NamedPipeClientStream pipe)
    {
        int read;
        try
        {
            read = await pipe.ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(s_failAfter, TestContext.Current.CancellationToken);
        }
        catch (IOException) when (!OperatingSystem.IsWindows())
        {
            read = 0;
        }
        Assert.Equal(0, read);
    }
}
