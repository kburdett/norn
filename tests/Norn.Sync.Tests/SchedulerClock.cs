using Microsoft.Extensions.Time.Testing;

namespace Norn.Sync.Tests;

/// <summary>A fake clock that knows when the scheduler's loop, asleep on its timer, will next wake up.</summary>
internal sealed class SchedulerClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    private readonly Lock _lock = new();
    private DateTimeOffset? _wakesAt;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Waits (real time) until the loop is asleep until exactly <paramref name="due"/>.</summary>
    public async Task WaitUntilAsleepUntilAsync(DateTimeOffset due, TimeSpan patience, CancellationToken cancellationToken)
    {
        using CancellationTokenSource giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        giveUp.CancelAfter(patience);
        while (true)
        {
            DateTimeOffset? wakesAt;
            Task changed;
            lock (_lock) (wakesAt, changed) = (_wakesAt, _changed.Task);
            if (wakesAt == due) return;
            try
            {
                await changed.WaitAsync(giveUp.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Assert.Fail($"Expected the scheduler to sleep until {due:O}; it's {(wakesAt is null ? "not asleep" : $"asleep until {wakesAt:O}")}.");
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        new WatchedTimer(this, base.CreateTimer(callback, state, dueTime, period));

    private void SetWakesAt(DateTimeOffset? at)
    {
        TaskCompletionSource changed;
        lock (_lock)
        {
            _wakesAt = at;
            changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.SetResult();
    }

    private sealed class WatchedTimer(SchedulerClock clock, ITimer timer) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            bool changed = timer.Change(dueTime, period);
            clock.SetWakesAt(clock.GetUtcNow() + dueTime);
            return changed;
        }

        public void Dispose()
        {
            clock.SetWakesAt(null);
            timer.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            clock.SetWakesAt(null);
            return timer.DisposeAsync();
        }
    }
}
