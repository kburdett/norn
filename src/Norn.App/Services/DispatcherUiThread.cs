using Microsoft.UI.Dispatching;

namespace Norn.App.Services;

/// <summary>Queued work and timers whose exceptions are reported rather than fatal (see <see cref="UiErrors"/>).</summary>
public static class DispatcherGuards
{
    /// <summary>Runs <paramref name="action"/> on the UI thread, later; an exception is reported, not fatal.</summary>
    public static bool Run(this DispatcherQueue queue, Action action) => queue.Run(DispatcherQueuePriority.Normal, action);

    /// <inheritdoc cref="Run(DispatcherQueue, Action)"/>
    public static bool Run(this DispatcherQueue queue, DispatcherQueuePriority priority, Action action)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(action);
#pragma warning disable RS0030 // The one place the raw API is allowed.
        return queue.TryEnqueue(priority, () => UiErrors.Guard(action));
#pragma warning restore RS0030
    }

    /// <summary>Handles a timer's ticks; an exception is reported, not fatal.</summary>
    public static void OnTick(this DispatcherQueueTimer timer, Action action)
    {
        ArgumentNullException.ThrowIfNull(timer);
        ArgumentNullException.ThrowIfNull(action);
#pragma warning disable RS0030 // The one place the raw API is allowed.
        timer.Tick += (_, _) => UiErrors.Guard(action);
#pragma warning restore RS0030
    }
}

/// <summary>WinUI's UI thread, for what doesn't depend on WinUI.</summary>
public sealed class DispatcherUiThread(DispatcherQueue queue) : IUiThread
{
    public bool Run(Action action) => queue.Run(action);

    public IUiTimer CreateTimer(Action tick)
    {
        DispatcherQueueTimer timer = queue.CreateTimer();
        timer.IsRepeating = false;
        timer.OnTick(() =>
        {
            timer.Stop(); // using it here also keeps it alive until it ticks
            tick();
        });
        return new Timer(timer);
    }

    private sealed class Timer(DispatcherQueueTimer timer) : IUiTimer
    {
        public void Start(TimeSpan after)
        {
            timer.Stop();
            timer.Interval = after;
            timer.Start();
        }

        public void Cancel() => timer.Stop();
    }
}

/// <summary>
/// The UI thread's synchronization context, with every callback guarded (see <see cref="UiErrors"/>):
/// <c>await</c> continuations, and an <c>async void</c> handler's exception, which the framework
/// posts here to be thrown. Replaces WinUI's own DispatcherQueueSynchronizationContext at start.
/// </summary>
public sealed class GuardedSynchronizationContext(DispatcherQueue queue) : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state)
    {
        ArgumentNullException.ThrowIfNull(d);
        queue.Run(() => d(state));
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        ArgumentNullException.ThrowIfNull(d);
        // Like WinUI's own: running synchronously is only possible on the UI thread itself.
        if (!queue.HasThreadAccess) throw new NotSupportedException("Send isn't supported from another thread; use Post.");
        d(state);
    }

    public override SynchronizationContext CreateCopy() => new GuardedSynchronizationContext(queue);
}
