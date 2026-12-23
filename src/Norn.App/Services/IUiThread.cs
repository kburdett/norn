namespace Norn.App.Services;

/// <summary>
/// The UI thread, as the view models and services see it: a way onto it, and timers that tick on it.
/// They know no more of WinUI than this, so tests can run them without it
/// (<see cref="DispatcherUiThread"/> is the real one).
/// </summary>
public interface IUiThread
{
    /// <summary>Runs <paramref name="action"/> on the UI thread, later; an exception is reported (<see cref="UiErrors"/>), not fatal.</summary>
    /// <returns>False if the UI thread is shutting down, and it won't run.</returns>
    bool Run(Action action);

    /// <summary>A timer that calls <paramref name="tick"/> on the UI thread, with the same guard. It isn't started yet.</summary>
    IUiTimer CreateTimer(Action tick);
}

/// <summary>A timer that ticks once each time it's started.</summary>
public interface IUiTimer
{
    /// <summary>Ticks once, <paramref name="after"/> this long from now, whether or not it was waiting already.</summary>
    void Start(TimeSpan after);

    /// <summary>Doesn't tick, until started again.</summary>
    void Cancel();
}
