using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Norn.Diagnostics;

namespace Norn.App.Services;

/// <summary>
/// Norn's logging (design: "Diagnostics"): rolling text files in a <c>logs</c> folder next to the
/// database (<c>%LOCALAPPDATA%\Norn\logs</c> normally), one file a day, at most 10 MB each, kept for
/// 7 days (<see cref="FileLoggerProvider"/>: written in the background, and never failing the
/// caller); and the <c>Microsoft-Extensions-Logging</c> EventSource, for a live trace tool.
/// </summary>
/// <remarks>
/// What's logged: start and close, database upgrades, sync results and errors (with their stacks
/// when unexpected), conflict and kept-aside counts, HTTP requests (method, host, path with the
/// user name and item names replaced, status, time; verbose only), failed edits, and anything
/// unexpected. What's never logged: passwords or any header, query strings, and task content
/// (titles, notes): items are identified by their IDs.
/// </remarks>
public static class AppLog
{
    private static volatile ILoggerFactory? s_factory;
    private static FileLoggerProvider? s_file;
    private static volatile bool s_verbose;

    /// <summary>Between <see cref="Start"/> and <see cref="Stop"/>. Otherwise what's logged goes nowhere.</summary>
    public static bool IsRunning => s_factory is not null;

    /// <summary>Verbose: also log each HTTP request (Debug level). Off by default.</summary>
    public static bool Verbose
    {
        get => s_verbose;
        private set => s_verbose = value;
    }

    /// <summary>Sets up logging once, at startup.</summary>
    public static void Start(bool verbose)
    {
        Verbose = verbose;
        FileLoggerProvider file = new(AppPaths.LogFolder, TimeProvider.System);
        s_file = file;
        s_factory = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Debug)
            .AddFilter((_, level) => level >= (Verbose ? LogLevel.Debug : LogLevel.Information))
            .AddProvider(file)
            .AddEventSourceLogger());
    }

    /// <summary>Turns verbose logging on or off (from the settings page; takes effect at once).</summary>
    public static void SetVerbose(bool verbose) => Verbose = verbose;

    public static ILogger For(string category) => (s_factory ?? NullLoggerFactory.Instance).CreateLogger(category);

    /// <summary>Writes out what's queued, waiting briefly, and ends logging. Later lines are dropped.</summary>
    public static void Stop()
    {
        ILoggerFactory? factory = s_factory;
        s_factory = null; // first: a disposed factory throws when asked for a logger
        factory?.Dispose();
        s_file?.Dispose(); // the factory doesn't: it only disposes providers it made itself
    }
}
