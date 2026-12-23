using System.Threading.Channels;

namespace Norn.Sync.Tests;

/// <summary>
/// The scheduler with a fake clock: time only moves when a test advances it. The scheduler's
/// loop runs on the thread pool, so tests wait (with a real timeout) for it to react.
/// </summary>
public sealed class SyncSchedulerTests : IAsyncDisposable
{
    private static readonly SyncSchedule s_schedule = new(
        Interval: TimeSpan.FromMinutes(15),
        StartupDelay: TimeSpan.FromSeconds(2),
        LocalChangeDelay: TimeSpan.FromSeconds(3),
        NetworkRestoredDelay: TimeSpan.FromSeconds(3));

    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);

    private readonly SchedulerClock _clock = new(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
    private readonly Channel<SyncTrigger> _syncs = Channel.CreateUnbounded<SyncTrigger>();
    private readonly Channel<SyncRun<bool>> _completed = Channel.CreateUnbounded<SyncRun<bool>>();
    private readonly Channel<Exception> _handlerFailures = Channel.CreateUnbounded<Exception>();
    private readonly SyncScheduler<bool> _scheduler;
    private bool _online = true;
    private Exception? _onlineCheckError;
    private Exception? _reporterError;
    private Func<SyncTrigger, CancellationToken, Task<bool>> _behaviour = (_, _) => Task.FromResult(true);

    public SyncSchedulerTests()
    {
        _scheduler = new SyncScheduler<bool>(
            async (trigger, ct) =>
            {
                await _syncs.Writer.WriteAsync(trigger, ct);
                return await _behaviour(trigger, ct);
            },
            succeeded: ok => ok,
            isOnline: () => _onlineCheckError is null ? _online : throw _onlineCheckError,
            _clock, s_schedule,
            handlerFailed: ex =>
            {
                _handlerFailures.Writer.TryWrite(ex);
                if (_reporterError is not null) throw _reporterError;
            });
        _scheduler.Completed += (_, run) => _completed.Writer.TryWrite(run);
    }

    public async ValueTask DisposeAsync() => await _scheduler.DisposeAsync();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<SyncTrigger> NextSync() => await _syncs.Reader.ReadAsync(Token).AsTask().WaitAsync(s_patience, Token);

    private async Task<SyncRun<bool>> NextCompletion() => await _completed.Reader.ReadAsync(Token).AsTask().WaitAsync(s_patience, Token);

    private async Task<Exception> NextHandlerFailure() => await _handlerFailures.Reader.ReadAsync(Token).AsTask().WaitAsync(s_patience, Token);

    /// <summary>Checks the scheduler still works: Sync now completes, the next regular sync runs, and disposing doesn't throw.</summary>
    private async Task AssertStillSchedulingAndDisposesCleanly()
    {
        SyncRun<bool> run = await _scheduler.SyncNowAsync(Token).WaitAsync(s_patience, Token);
        Assert.Equal(SyncTrigger.Manual, run.Trigger);
        Assert.Equal(SyncTrigger.Manual, await NextSync());
        await NextCompletion();

        _clock.Advance(s_schedule.Interval);
        Assert.Equal(SyncTrigger.Interval, await NextSync());
        await NextCompletion();

        await _scheduler.DisposeAsync().AsTask().WaitAsync(s_patience, Token);
    }

    /// <summary>Waits for the loop to go to sleep, then checks it's until this long from now, and that it didn't sync first.</summary>
    private async Task AssertNoSyncFor(TimeSpan wait)
    {
        await _clock.WaitUntilAsleepUntilAsync(_clock.GetUtcNow() + wait, s_patience, Token);
        Assert.False(_syncs.Reader.TryRead(out SyncTrigger trigger), $"Unexpected sync ({trigger}).");
    }

    /// <summary>Starts the scheduler and lets the startup sync happen.</summary>
    private async Task StartAndSettle()
    {
        _scheduler.Start();
        _clock.Advance(s_schedule.StartupDelay);
        Assert.Equal(SyncTrigger.Startup, await NextSync());
        await NextCompletion();
    }

    [Fact]
    public async Task SyncsShortlyAfterStartingNotImmediately()
    {
        _scheduler.Start();
        await AssertNoSyncFor(s_schedule.StartupDelay);

        _clock.Advance(s_schedule.StartupDelay);

        Assert.Equal(SyncTrigger.Startup, await NextSync());
    }

    [Fact]
    public async Task SyncNowRunsOfflineEvenAsAScheduledSyncComesDue()
    {
        _online = false;
        TaskCompletionSource<Task<SyncRun<bool>>> asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The loop is in this handler, so both have happened when it looks again: the next regular
        // sync is due, and someone is waiting for a sync.
        _scheduler.WaitingForNetwork += (_, _) =>
        {
            if (asked.Task.IsCompleted) return;
            _clock.Advance(s_schedule.Interval);
            asked.SetResult(_scheduler.SyncNowAsync(Token));
        };
        _scheduler.Start();
        _clock.Advance(s_schedule.StartupDelay);

        SyncRun<bool> run = await (await asked.Task.WaitAsync(s_patience, Token)).WaitAsync(s_patience, Token);

        Assert.Equal(SyncTrigger.Manual, run.Trigger);
    }

    [Fact]
    public async Task SyncsAgainEveryInterval()
    {
        await StartAndSettle();

        _clock.Advance(s_schedule.Interval - TimeSpan.FromSeconds(1));
        await AssertNoSyncFor(TimeSpan.FromSeconds(1));
        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(SyncTrigger.Interval, await NextSync());
    }

    [Fact]
    public async Task SyncNowRunsAtOnceAndReturnsTheResult()
    {
        await StartAndSettle();

        SyncRun<bool> run = await _scheduler.SyncNowAsync(Token).WaitAsync(s_patience, Token);

        Assert.Equal(SyncTrigger.Manual, run.Trigger);
        Assert.True(run.Succeeded);
    }

    [Fact]
    public async Task SyncNowDuringASyncWaitsForAFreshOne()
    {
        TaskCompletionSource<bool> release = new();
        _behaviour = (trigger, _) => trigger == SyncTrigger.Startup ? release.Task : Task.FromResult(true);
        _scheduler.Start();
        _clock.Advance(s_schedule.StartupDelay);
        Assert.Equal(SyncTrigger.Startup, await NextSync()); // the startup sync is now running

        Task<SyncRun<bool>> manual = _scheduler.SyncNowAsync(Token);
        release.SetResult(true);

        SyncRun<bool> run = await manual.WaitAsync(s_patience, Token);
        Assert.Equal(SyncTrigger.Manual, run.Trigger); // not the startup sync's result
        Assert.Equal(SyncTrigger.Manual, await NextSync());
    }

    [Fact]
    public async Task RequestsDuringASyncFoldIntoOneFollowUp()
    {
        TaskCompletionSource<bool> release = new();
        _behaviour = (trigger, _) => trigger == SyncTrigger.Startup ? release.Task : Task.FromResult(true);
        _scheduler.Start();
        _clock.Advance(s_schedule.StartupDelay);
        await NextSync();

        _scheduler.Request(SyncTrigger.Manual);
        _scheduler.Request(SyncTrigger.Manual);
        _scheduler.Request(SyncTrigger.Manual);
        release.SetResult(true);
        await NextCompletion();

        Assert.Equal(SyncTrigger.Manual, await NextSync());
        await NextCompletion();
        await AssertNoSyncFor(s_schedule.Interval);
    }

    [Fact]
    public async Task ABurstOfLocalEditsSyncsOnceAfterTheLast()
    {
        await StartAndSettle();

        _scheduler.Request(SyncTrigger.LocalChange);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _scheduler.Request(SyncTrigger.LocalChange);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _scheduler.Request(SyncTrigger.LocalChange);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await AssertNoSyncFor(TimeSpan.FromSeconds(1)); // 2 s after the last edit

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SyncTrigger.LocalChange, await NextSync());
        await NextCompletion();
        await AssertNoSyncFor(s_schedule.Interval);
    }

    [Fact]
    public async Task OfflineSkipsScheduledSyncsAndTheNetworkComingBackTriggersOne()
    {
        await StartAndSettle();
        _online = false;
        TaskCompletionSource waiting = new();
        _scheduler.WaitingForNetwork += (_, _) => waiting.TrySetResult();

        _clock.Advance(s_schedule.Interval);
        await waiting.Task.WaitAsync(s_patience, Token);
        await AssertNoSyncFor(s_schedule.Interval);

        _online = true;
        _scheduler.Request(SyncTrigger.NetworkRestored);
        _clock.Advance(s_schedule.NetworkRestoredDelay);

        Assert.Equal(SyncTrigger.NetworkRestored, await NextSync());
    }

    [Fact]
    public async Task ChangingTheIntervalReschedulesTheNextRegularSync()
    {
        await StartAndSettle(); // the next regular sync is 15 minutes away

        _scheduler.ChangeInterval(TimeSpan.FromMinutes(5));
        _clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        await AssertNoSyncFor(TimeSpan.FromSeconds(1));
        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(SyncTrigger.Interval, await NextSync());
        await NextCompletion();

        // And every 5 minutes after that.
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(SyncTrigger.Interval, await NextSync());
    }

    [Fact]
    public async Task AManualSyncStillRunsOfflineSoTheUserSeesTheError()
    {
        await StartAndSettle();
        _online = false;

        SyncRun<bool> run = await _scheduler.SyncNowAsync(Token).WaitAsync(s_patience, Token);

        Assert.Equal(SyncTrigger.Manual, run.Trigger);
    }

    [Fact]
    public async Task FailuresRetrySoonerThenBackOffToTheInterval()
    {
        _behaviour = (_, _) => Task.FromResult(false);
        await StartAndSettle(); // failure 1: retry in 1 minute

        foreach (int minutes in new[] { 1, 2, 4, 8, 15, 15 })
        {
            _clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            await AssertNoSyncFor(TimeSpan.FromSeconds(1));
            _clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(SyncTrigger.Interval, await NextSync());
            await NextCompletion();
        }

        _behaviour = (_, _) => Task.FromResult(true);
        _clock.Advance(s_schedule.Interval);
        await NextSync();
        await NextCompletion(); // success resets: the next sync is a full interval away

        _clock.Advance(TimeSpan.FromMinutes(1));
        await AssertNoSyncFor(s_schedule.Interval - TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task AnExceptionIsReportedAsAFailedRunAndSchedulingCarriesOn()
    {
        _behaviour = (_, _) => throw new InvalidOperationException("boom");
        _scheduler.Start();
        _clock.Advance(s_schedule.StartupDelay);
        await NextSync();

        SyncRun<bool> run = await NextCompletion();
        Assert.False(run.Succeeded);
        Assert.IsType<InvalidOperationException>(run.Error);

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(SyncTrigger.Interval, await NextSync());
    }

    [Fact]
    public async Task DisposingCancelsASyncInProgress()
    {
        TaskCompletionSource cancelled = new();
        _behaviour = async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.SetResult();
                throw;
            }
            return true;
        };
        _scheduler.Start();
        _clock.Advance(s_schedule.StartupDelay);
        await NextSync();

        await _scheduler.DisposeAsync().AsTask().WaitAsync(s_patience, Token);

        await cancelled.Task.WaitAsync(s_patience, Token);
    }

    [Fact]
    public async Task AThrowingStartedSubscriberIsReportedAndSchedulingCarriesOn()
    {
        InvalidOperationException error = new("boom");
        TaskCompletionSource<SyncTrigger> second = new();
        _scheduler.Started += (_, _) => throw error;
        _scheduler.Started += (_, trigger) => second.TrySetResult(trigger);

        await StartAndSettle();

        Assert.Equal(SyncTrigger.Startup, await second.Task.WaitAsync(s_patience, Token));
        Assert.Same(error, await NextHandlerFailure());
        await AssertStillSchedulingAndDisposesCleanly();
    }

    [Fact]
    public async Task AThrowingCompletedSubscriberIsReportedAndSchedulingCarriesOn()
    {
        InvalidOperationException error = new("boom");
        TaskCompletionSource<SyncRun<bool>> second = new();
        _scheduler.Completed += (_, _) => throw error;
        _scheduler.Completed += (_, run) => second.TrySetResult(run);

        await StartAndSettle();

        Assert.Equal(SyncTrigger.Startup, (await second.Task.WaitAsync(s_patience, Token)).Trigger);
        Assert.Same(error, await NextHandlerFailure());
        await AssertStillSchedulingAndDisposesCleanly();
    }

    [Fact]
    public async Task AThrowingWaitingForNetworkSubscriberIsReportedAndSchedulingCarriesOn()
    {
        InvalidOperationException error = new("boom");
        TaskCompletionSource second = new();
        _scheduler.WaitingForNetwork += (_, _) => throw error;
        _scheduler.WaitingForNetwork += (_, _) => second.TrySetResult();
        await StartAndSettle();
        _online = false;

        _clock.Advance(s_schedule.Interval);

        await second.Task.WaitAsync(s_patience, Token);
        Assert.Same(error, await NextHandlerFailure());
        _online = true;
        await AssertStillSchedulingAndDisposesCleanly();
    }

    [Fact]
    public async Task AReporterThatThrowsIsIgnored()
    {
        InvalidOperationException error = new("boom");
        _reporterError = new InvalidOperationException("reporter");
        _scheduler.Started += (_, _) => throw error;

        await StartAndSettle();

        Assert.Same(error, await NextHandlerFailure());
        await AssertStillSchedulingAndDisposesCleanly();
    }

    [Fact]
    public async Task AThrowingNetworkCheckIsReportedAndCountsAsOnline()
    {
        InvalidOperationException error = new("boom");
        _onlineCheckError = error;

        await StartAndSettle();

        Assert.Same(error, await NextHandlerFailure());
        await AssertStillSchedulingAndDisposesCleanly();
    }

    [Fact]
    public async Task DisposingCancelsWaitersEvenIfACancellationCallbackThrows()
    {
        InvalidOperationException error = new("boom");
        TaskCompletionSource running = new();
        _behaviour = async (_, ct) =>
        {
            // Never unregistered: cancelling ends the delay first, and leaving this method would
            // otherwise race to take the callback away before it's called.
            ct.Register(() => throw error);
            running.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        };
        _scheduler.Start();
        _clock.Advance(s_schedule.StartupDelay);
        await running.Task.WaitAsync(s_patience, Token);
        Task<SyncRun<bool>> waiter = _scheduler.SyncNowAsync(Token); // queued behind the running sync

        await _scheduler.DisposeAsync().AsTask().WaitAsync(s_patience, Token);

        AggregateException reported = Assert.IsType<AggregateException>(await NextHandlerFailure());
        Assert.Same(error, Assert.Single(reported.InnerExceptions));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter.WaitAsync(s_patience, Token));
    }
}
