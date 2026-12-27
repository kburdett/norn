using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Norn.App.Services;

/// <summary>What a launch asks of the Norn that's already running.</summary>
internal enum LaunchRequest
{
    /// <summary>Show the window.</summary>
    Show,

    /// <summary>Nothing: it only had to be running.</summary>
    Background,

    Quit,
}

/// <summary>What became of a launch (see <see cref="SingleInstance.Claim"/>).</summary>
internal enum LaunchResult
{
    /// <summary>No other Norn has the database: this one has it now.</summary>
    First,

    /// <summary>The running Norn has the request.</summary>
    HandedOver,

    /// <summary>Another Norn has the database, but doesn't hear this one.</summary>
    Unreachable,
}

/// <summary>
/// One Norn per database (design: "The tray"), whichever folder each copy is in. The Windows App
/// SDK's <c>AppInstance</c> can't do this: an unpackaged app's keys only count for one path.
/// <para>
/// The running Norn holds a mutex named after its database, which Windows lets go of however Norn
/// ends. It covers all of the user's sessions. While it can take requests, it also has an event
/// for each kind, in its own session only: a window shown in another session helps no one.
/// </para>
/// <para>Hold and dispose it on the same thread: a mutex belongs to one.</para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class SingleInstance(string database) : IDisposable
{
    private static readonly NamedWaitHandleOptions s_everySession = new() { CurrentUserOnly = true, CurrentSessionOnly = false };
    private static readonly NamedWaitHandleOptions s_thisSession = new() { CurrentUserOnly = true, CurrentSessionOnly = true };
    private static readonly TimeSpan s_retryAfter = TimeSpan.FromMilliseconds(100);

    private Mutex? _held;

    /// <summary>Whether this Norn has the database, taking it if it's free. Doesn't wait.</summary>
    public bool TryHold() => TryHold(TimeSpan.Zero);

    /// <summary>
    /// Takes the database, or passes the request to the Norn that has it. One that's starting or
    /// quitting takes no requests, so this keeps trying both for as long as <paramref name="patience"/>.
    /// </summary>
    public LaunchResult Claim(LaunchRequest request, TimeSpan patience)
    {
        long started = Stopwatch.GetTimestamp();
        if (TryHold()) return LaunchResult.First;
        while (true)
        {
            if (TryRequest(request)) return LaunchResult.HandedOver;
            if (Stopwatch.GetElapsedTime(started) >= patience) return LaunchResult.Unreachable;
            if (TryHold(s_retryAfter)) return LaunchResult.First;
        }
    }

    /// <summary>
    /// Takes other launches' requests until disposed. <paramref name="received"/> runs on a background thread.
    /// </summary>
    public static IDisposable Listen(string database, Action<LaunchRequest> received)
    {
        ArgumentNullException.ThrowIfNull(received);
        return new Listener(database, received);
    }

    public void Dispose()
    {
        if (_held is null) return;
        _held.ReleaseMutex();
        _held.Dispose();
        _held = null;
    }

    private bool TryHold(TimeSpan wait)
    {
        if (_held is not null) return true;
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, Name(database), s_everySession);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            // It's there, but not for this Norn to open: the other one runs as administrator, for example.
            Thread.Sleep(wait);
            return false;
        }
        if (IsFree(mutex, wait))
        {
            _held = mutex;
            return true;
        }
        mutex.Dispose();
        return false;
    }

    private static bool IsFree(Mutex mutex, TimeSpan wait)
    {
        try
        {
            return mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            return true; // the last Norn ended without letting go, and the mutex is this one's now
        }
    }

    private bool TryRequest(LaunchRequest request)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(EventName(database, request), s_thisSession, out EventWaitHandle? asked)) return false;
            using (asked) return asked.Set();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static string EventName(string database, LaunchRequest request) => $"{Name(database)}-{request}";

    /// <summary>One name per database file, so a test database (NORN_DB) runs beside the real one.</summary>
    private static string Name(string database) =>
        "Norn-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(database).ToUpperInvariant())))[..32];

    private sealed partial class Listener : IDisposable
    {
        private readonly List<(EventWaitHandle Asked, RegisteredWaitHandle Wait)> _waits = [];

        public Listener(string database, Action<LaunchRequest> received)
        {
            foreach (LaunchRequest request in Enum.GetValues<LaunchRequest>())
            {
                EventWaitHandle asked = new(initialState: false, EventResetMode.AutoReset, EventName(database, request), s_thisSession);
                _waits.Add((asked, ThreadPool.RegisterWaitForSingleObject(
                    asked, (_, _) => received(request), state: null, Timeout.Infinite, executeOnlyOnce: false)));
            }
        }

        public void Dispose()
        {
            foreach ((EventWaitHandle asked, RegisteredWaitHandle wait) in _waits)
            {
                wait.Unregister(null);
                asked.Dispose();
            }
            _waits.Clear();
        }
    }
}
