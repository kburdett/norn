using System.Globalization;

namespace Norn.App;

/// <summary>Where the app keeps its data (design: "%LOCALAPPDATA%\Norn").</summary>
internal static class AppPaths
{
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Norn");

    /// <summary>
    /// <c>pim.db</c>, or the file named by <c>NORN_DB</c> (e.g. the sync harness's database,
    /// until the app can add accounts itself).
    /// </summary>
    public static string Database =>
        Environment.GetEnvironmentVariable("NORN_DB") is { Length: > 0 } path ? path : Path.Combine(Root, "pim.db");

    /// <summary>
    /// The sync schedule: the design's default (every 15 minutes), unless
    /// <c>NORN_SYNC_INTERVAL_SECONDS</c> sets another interval (until there's a settings page).
    /// </summary>
    public static Norn.Sync.SyncSchedule SyncSchedule =>
        int.TryParse(Environment.GetEnvironmentVariable("NORN_SYNC_INTERVAL_SECONDS"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds >= 10
            ? Norn.Sync.SyncSchedule.Default with { Interval = TimeSpan.FromSeconds(seconds) }
            : Norn.Sync.SyncSchedule.Default;

    /// <summary>Appends an unhandled exception to <c>logs\crash.log</c>.</summary>
    public static void WriteCrashLog(Exception exception)
    {
        try
        {
            var logs = Path.Combine(Root, "logs");
            Directory.CreateDirectory(logs);
            File.AppendAllText(Path.Combine(logs, "crash.log"),
                $"{DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture)} {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // Nowhere left to report it.
        }
        catch (UnauthorizedAccessException)
        {
            // Nowhere left to report it.
        }
    }
}
