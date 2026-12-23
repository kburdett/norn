namespace Norn.App.Services;

/// <summary>
/// Where unexpected exceptions go (design: "Errors"). Code that expects a failure (a sync error, a
/// read-only list) handles it where it happens; anything else ends up here: logged with its stack
/// and shown as an error toast, and Norn keeps running. The log is written in the background, so
/// reporting never waits on the disk; only an error the log could miss goes straight to
/// <c>logs\crash.log</c>.
/// <para>
/// WinUI only reports exceptions from XAML event handlers (Application.UnhandledException). One
/// thrown from a dispatcher callback, a timer tick, or an <c>async void</c> handler after its first
/// <c>await</c> ends the process with no log at all (0xC000027B), and one in a discarded task is
/// lost. So every way onto the UI thread goes through a guard: <c>GuardedSynchronizationContext</c>
/// for <c>await</c>, <c>DispatcherGuards</c> for queued work and timers (the raw APIs are
/// banned in BannedSymbols.txt), and <see cref="Forget"/> for tasks nobody awaits.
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
    public static void Report(Exception exception) => Report(exception, dying: false);

    /// <summary>
    /// For an exception that ends the process: also written to crash.log before this returns, as
    /// the log's queue may never be. Then writes out what the log has queued, waiting briefly.
    /// </summary>
    public static void ReportFatal(Exception exception)
    {
        Report(exception, dying: true);
        AppLog.Stop();
    }

    private static void Report(Exception exception, bool dying)
    {
        ArgumentNullException.ThrowIfNull(exception);
        // An exception while reporting one (the toast's own code failing) mustn't loop.
        if (s_reporting) return;
        s_reporting = true;
        try
        {
            if (dying || !AppLog.IsRunning) AppPaths.WriteCrashLog(exception);
            AppLog.For("Norn").Unhandled(exception);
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

    /// <summary>For a task nobody awaits (<c>_ = DoAsync()</c> loses its exception): reports it if it fails.</summary>
    public static void Forget(this Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        _ = task.ContinueWith(t => Report(t.Exception!.InnerExceptions.Count == 1 ? t.Exception.InnerException! : t.Exception),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Runs one step of several: if it fails, that's reported and the next can still run.</summary>
    public static async Task GuardAsync(Func<Task> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        try
        {
            await step().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Reported: see the class summary.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Report(ex);
        }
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
