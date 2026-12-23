namespace Norn.Sync;

/// <summary>Why a sync ran (design: "Muninn: sync engine", When it runs).</summary>
public enum SyncTrigger
{
    /// <summary>The app started.</summary>
    Startup,

    /// <summary>The regular interval came round.</summary>
    Interval,

    /// <summary>The network came back.</summary>
    NetworkRestored,

    /// <summary>A local edit, a few seconds later (debounced).</summary>
    LocalChange,

    /// <summary>The user asked for it.</summary>
    Manual,
}

/// <summary>When syncs happen. <see cref="Default"/> is the design's: every 15 minutes.</summary>
/// <param name="Interval">Time between regular syncs (also the longest wait after a failure).</param>
/// <param name="StartupDelay">Wait after starting, so the window is up first.</param>
/// <param name="LocalChangeDelay">Wait after a local edit; each further edit restarts it.</param>
/// <param name="NetworkRestoredDelay">Wait after the network comes back, for it to settle.</param>
public sealed record SyncSchedule(TimeSpan Interval, TimeSpan StartupDelay, TimeSpan LocalChangeDelay, TimeSpan NetworkRestoredDelay)
{
    public static SyncSchedule Default { get; } = new(
        Interval: TimeSpan.FromMinutes(15),
        StartupDelay: TimeSpan.FromSeconds(2),
        LocalChangeDelay: TimeSpan.FromSeconds(3),
        NetworkRestoredDelay: TimeSpan.FromSeconds(3));
}

/// <summary>One sync: why it ran, when, and how it went.</summary>
public sealed record SyncRun<T>(SyncTrigger Trigger, DateTimeOffset Started, DateTimeOffset Finished, T? Result, Exception? Error, bool Succeeded);

/// <summary>
/// Muninn's scheduler: decides when to sync, and makes sure only one sync runs at a time.
/// Syncs at startup, on an interval, when the network comes back, shortly after local edits
/// (debounced), and on request. Requests that arrive during a sync are folded into one
/// follow-up. Scheduled syncs are skipped while offline; manual ones still run, so the user
/// sees the real error. After a failed sync it retries sooner: 1, 2, 4… minutes, at most the interval.
/// </summary>
/// <typeparam name="T">What a sync returns (e.g. a summary of what it did).</typeparam>
public sealed class SyncScheduler<T> : IAsyncDisposable
{
    private readonly Func<SyncTrigger, CancellationToken, Task<T>> _sync;
    private readonly Func<T, bool> _succeeded;
    private readonly Func<bool> _isOnline;
    private readonly TimeProvider _clock;
    private readonly Action<Exception>? _handlerFailed;
    private SyncSchedule _schedule;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();

    private TaskCompletionSource _wake = NewSignal();
    private DateTimeOffset _due = DateTimeOffset.MaxValue;
    private SyncTrigger _dueTrigger = SyncTrigger.Interval;
    private int _failures;
    private List<TaskCompletionSource<SyncRun<T>>> _waiters = [];
    private Task? _loop;
    private volatile bool _isSyncing;
    private int _disposed;

    /// <param name="sync">Runs one sync. Called on a thread-pool thread, never twice at once.</param>
    /// <param name="succeeded">Whether a sync's result counts as success (failures retry sooner).</param>
    /// <param name="isOnline">Whether the network is up; scheduled syncs wait for it.</param>
    /// <param name="handlerFailed">
    /// Told about an exception from an event subscriber, from <paramref name="isOnline"/>, or from a
    /// sync's cancellation callback. None of them stop the scheduler. May be called on any thread.
    /// </param>
    public SyncScheduler(
        Func<SyncTrigger, CancellationToken, Task<T>> sync, Func<T, bool> succeeded, Func<bool> isOnline,
        TimeProvider clock, SyncSchedule schedule, Action<Exception>? handlerFailed = null)
    {
        _sync = sync ?? throw new ArgumentNullException(nameof(sync));
        _succeeded = succeeded ?? throw new ArgumentNullException(nameof(succeeded));
        _isOnline = isOnline ?? throw new ArgumentNullException(nameof(isOnline));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
        _handlerFailed = handlerFailed;
    }

    /// <summary>A sync is starting. Raised on a thread-pool thread.</summary>
    public event EventHandler<SyncTrigger>? Started;

    /// <summary>A sync finished. Raised on a thread-pool thread.</summary>
    public event EventHandler<SyncRun<T>>? Completed;

    /// <summary>A scheduled sync was skipped because the network is down. Raised on a thread-pool thread.</summary>
    public event EventHandler? WaitingForNetwork;

    public bool IsSyncing => _isSyncing;

    /// <summary>Starts scheduling: the first sync runs after <see cref="SyncSchedule.StartupDelay"/>.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_loop is not null) throw new InvalidOperationException("The scheduler has already started.");
            Schedule(SyncTrigger.Startup, _clock.GetUtcNow() + _schedule.StartupDelay, debounce: false);
            _loop = Task.Run(LoopAsync);
        }
    }

    /// <summary>Asks for a sync: now (manual), or after the trigger's delay.</summary>
    public void Request(SyncTrigger trigger)
    {
        TimeSpan delay = trigger switch
        {
            SyncTrigger.LocalChange => _schedule.LocalChangeDelay,
            SyncTrigger.NetworkRestored => _schedule.NetworkRestoredDelay,
            SyncTrigger.Startup or SyncTrigger.Interval or SyncTrigger.Manual => TimeSpan.Zero,
            _ => throw new ArgumentOutOfRangeException(nameof(trigger)),
        };
        lock (_lock)
        {
            Schedule(trigger, _clock.GetUtcNow() + delay, debounce: trigger == SyncTrigger.LocalChange);
        }
        _wake.TrySetResult();
    }

    /// <summary>
    /// Changes how often regular syncs run (from the settings page). If the next sync is a regular
    /// one, it's rescheduled a new interval from now; requested syncs (an edit, Sync now) keep theirs.
    /// </summary>
    public void ChangeInterval(TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval), interval, "The interval must be positive.");
        lock (_lock)
        {
            _schedule = _schedule with { Interval = interval };
            if (_dueTrigger == SyncTrigger.Interval && _due != DateTimeOffset.MaxValue) _due = _clock.GetUtcNow() + interval;
        }
        _wake.TrySetResult();
    }

    /// <summary>
    /// Syncs now and returns how it went. If a sync is already running, this waits for a fresh
    /// one after it, so the result reflects everything up to the moment of asking.
    /// </summary>
    public Task<SyncRun<T>> SyncNowAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource<SyncRun<T>> waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _waiters.Add(waiter);
        Request(SyncTrigger.Manual);
        return waiter.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Stops scheduling and cancels a sync in progress. Safe to call more than once.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A sync's cancellation callback that throws mustn't cut the shutdown short; it's reported.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Report(ex);
        }

        try
        {
            if (_loop is not null) await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
        {
            lock (_lock)
            {
                foreach (TaskCompletionSource<SyncRun<T>> waiter in _waiters) waiter.TrySetCanceled();
                _waiters.Clear();
            }
            _stop.Dispose();
        }
    }

    /// <summary>
    /// Moves the next sync earlier if <paramref name="at"/> is sooner. A debounced request (a
    /// local edit) may also push a pending local-edit sync later, so a burst of edits syncs once.
    /// </summary>
    private void Schedule(SyncTrigger trigger, DateTimeOffset at, bool debounce)
    {
        if (at < _due || (debounce && _dueTrigger == SyncTrigger.LocalChange))
        {
            _due = at;
            _dueTrigger = trigger;
        }
    }

    private async Task LoopAsync()
    {
        CancellationToken stopping = _stop.Token;
        while (!stopping.IsCancellationRequested)
        {
            DateTimeOffset due;
            Task wake;
            lock (_lock)
            {
                due = _due;
                wake = _wake.Task;
            }

            TimeSpan wait = due - _clock.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await WaitUntilAsync(due, wake, stopping).ConfigureAwait(false);
                lock (_lock)
                {
                    if (_wake.Task.IsCompleted) _wake = NewSignal();
                }
                continue; // Something may have moved the due time; look again.
            }

            SyncTrigger trigger;
            List<TaskCompletionSource<SyncRun<T>>> waiters;
            lock (_lock)
            {
                // Someone waiting for "Sync now" makes this run manual, even if it came due for
                // another reason just before: a scheduled one is skipped while offline.
                trigger = _waiters.Count > 0 ? SyncTrigger.Manual : _dueTrigger;
                waiters = _waiters;
                _waiters = [];
                _due = DateTimeOffset.MaxValue; // Requests made during the sync bring this back down.
                _dueTrigger = SyncTrigger.Interval;
            }

            if (trigger != SyncTrigger.Manual && !IsOnline())
            {
                lock (_lock) Schedule(SyncTrigger.Interval, _clock.GetUtcNow() + _schedule.Interval, debounce: false);
                Raise(WaitingForNetwork, handler => handler(this, EventArgs.Empty));
                continue;
            }

            SyncRun<T>? run = await RunOneAsync(trigger, stopping).ConfigureAwait(false);
            if (run is null)
            {
                foreach (TaskCompletionSource<SyncRun<T>> waiter in waiters) waiter.TrySetCanceled(stopping);
                break; // Shutting down.
            }

            lock (_lock)
            {
                _failures = run.Succeeded ? 0 : _failures + 1;
                TimeSpan next = run.Succeeded
                    ? _schedule.Interval
                    : TimeSpan.FromMinutes(Math.Min(_schedule.Interval.TotalMinutes, Math.Pow(2, _failures - 1)));
                Schedule(SyncTrigger.Interval, _clock.GetUtcNow() + next, debounce: false);
            }
            foreach (TaskCompletionSource<SyncRun<T>> waiter in waiters) waiter.TrySetResult(run);
            Raise(Completed, handler => handler(this, run));
        }
    }

    /// <summary>
    /// Waits until <paramref name="due"/> on the clock, until <paramref name="wake"/> completes, or
    /// until stopping. A timer counts from when it's set, so if the clock moves between reading it
    /// and setting the timer, the timer would run late: with the real clock that's microseconds,
    /// but a test's fake clock can jump minutes in that gap and hang the loop. So the clock is
    /// read again after setting the timer, and the timer reset until the two readings agree.
    /// </summary>
    private async Task WaitUntilAsync(DateTimeOffset due, Task wake, CancellationToken stopping)
    {
        TaskCompletionSource elapsed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ITimer timer = _clock.CreateTimer(_ => elapsed.TrySetResult(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        using CancellationTokenRegistration stop = stopping.Register(() => elapsed.TrySetResult());
        for (int attempt = 0; attempt < 5; attempt++)
        {
            DateTimeOffset before = _clock.GetUtcNow();
            TimeSpan wait = due - before;
            if (wait <= TimeSpan.Zero)
            {
                elapsed.TrySetResult();
                break;
            }
            timer.Change(wait, Timeout.InfiniteTimeSpan);
            if (_clock.GetUtcNow() - before < TimeSpan.FromMilliseconds(1)) break;
        }
        await Task.WhenAny(elapsed.Task, wake).ConfigureAwait(false);
    }

    /// <summary>Runs one sync; null if it was cancelled because the scheduler is stopping.</summary>
    private async Task<SyncRun<T>?> RunOneAsync(SyncTrigger trigger, CancellationToken stopping)
    {
        _isSyncing = true;
        Raise(Started, handler => handler(this, trigger));
        DateTimeOffset started = _clock.GetUtcNow();
        try
        {
            T? result = await _sync(trigger, stopping).ConfigureAwait(false);
            return new SyncRun<T>(trigger, started, _clock.GetUtcNow(), result, null, _succeeded(result));
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return null;
        }
#pragma warning disable CA1031 // A sync must never take the scheduler down; the error is reported in the run.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new SyncRun<T>(trigger, started, _clock.GetUtcNow(), default, ex, false);
        }
        finally
        {
            _isSyncing = false;
        }
    }

    /// <summary>Whether the network is up. If the check itself fails, assume it is: a sync that then fails reports itself.</summary>
    private bool IsOnline()
    {
        try
        {
            return _isOnline();
        }
#pragma warning disable CA1031 // A failed network check must never take the scheduler down; it's reported.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Report(ex);
            return true;
        }
    }

    /// <summary>Calls every subscriber, even if one throws: that's reported, and the scheduler carries on.</summary>
    private void Raise<THandler>(THandler? handlers, Action<THandler> call)
        where THandler : Delegate
    {
        if (handlers is null) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                call((THandler)handler);
            }
#pragma warning disable CA1031 // A subscriber must never take the scheduler down; its exception is reported.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Report(ex);
            }
        }
    }

    private void Report(Exception error)
    {
        try
        {
            _handlerFailed?.Invoke(error);
        }
#pragma warning disable CA1031, RCS1075 // The reporter itself failed: there's nowhere left to report it.
        catch (Exception)
#pragma warning restore CA1031, RCS1075
        {
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
