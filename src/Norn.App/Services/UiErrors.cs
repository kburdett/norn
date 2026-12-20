using Microsoft.UI.Dispatching;

namespace Norn.App.Services;

/// <summary>
/// Where unexpected exceptions go (design: "Errors"). Code that expects a failure (a sync error, a
/// read-only list) handles it where it happens; anything else ends up here: logged with its stack,
/// appended to <c>logs\crash.log</c>, and shown as an error toast, and Norn keeps running.
/// <para>
/// WinUI only reports exceptions from XAML event handlers (Application.UnhandledException). One
/// thrown from a dispatcher callback, a timer tick, or an <c>async void</c> handler after its first
/// <c>await</c> ends the process with no log at all (0xC000027B), and one in a discarded task is
/// lost. So every way onto the UI thread goes through a guard: <see cref="GuardedSynchronizationContext"/>
/// for <c>await</c>, <see cref="Run"/> and <see cref="OnTick"/> for queued work and timers (the raw
/// APIs are banned in BannedSymbols.txt), and <see cref="Forget"/> for tasks nobody awaits.
/// </para>
/// </summary>
public static class UiErrors
{
    // Per thread: a report that fails and re-enters on the same thread is the loop to stop; another
    // thread failing at the same moment is a separate error, and is reported too.
    [ThreadStatic]
    private static bool s_reporting;

    /// <summary>Raised (on any thread) after an unexpected exception was logged, for the error toast.</summary>
    public static event EventHandler<Exception>? Reported;

    /// <summary>Logs an unexpected exception and tells the user; never throws.</summary>
    public static void Report(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        // An exception while reporting one (the toast's own code failing) mustn't loop.
        if (s_reporting) return;
        s_reporting = true;
        try
        {
            AppLog.For("Norn").Unhandled(exception);
            AppPaths.WriteCrashLog(exception);
            Reported?.Invoke(null, exception);
        }
#pragma warning disable CA1031, RCS1075 // The last line of defence: nothing may escape it.
        catch (Exception)
#pragma warning restore CA1031, RCS1075
        {
            // Nowhere left to report it.
        }
        finally
        {
            s_reporting = false;
        }
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread, later; an exception is reported, not fatal.</summary>
    public static bool Run(this DispatcherQueue queue, Action action) => queue.Run(DispatcherQueuePriority.Normal, action);

    /// <inheritdoc cref="Run(DispatcherQueue, Action)"/>
    public static bool Run(this DispatcherQueue queue, DispatcherQueuePriority priority, Action action)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(action);
#pragma warning disable RS0030 // The one place the raw API is allowed.
        return queue.TryEnqueue(priority, () => Guard(action));
#pragma warning restore RS0030
    }

    /// <summary>Handles a timer's ticks; an exception is reported, not fatal.</summary>
    public static void OnTick(this DispatcherQueueTimer timer, Action action)
    {
        ArgumentNullException.ThrowIfNull(timer);
        ArgumentNullException.ThrowIfNull(action);
#pragma warning disable RS0030 // The one place the raw API is allowed.
        timer.Tick += (_, _) => Guard(action);
#pragma warning restore RS0030
    }

    /// <summary>For a task nobody awaits (<c>_ = DoAsync()</c> loses its exception): reports it if it fails.</summary>
    public static void Forget(this Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        _ = task.ContinueWith(t => Report(t.Exception!.InnerExceptions.Count == 1 ? t.Exception.InnerException! : t.Exception),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal static void Guard(Action action)
    {
        try
        {
            action();
        }
#pragma warning disable CA1031 // Reported: see the class summary.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Report(ex);
        }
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
