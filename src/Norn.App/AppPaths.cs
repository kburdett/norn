using System.Globalization;

namespace Norn.App;

/// <summary>Where the app keeps its data (design: "%LOCALAPPDATA%\Norn").</summary>
internal static class AppPaths
{
    private static readonly string s_root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Norn");

    /// <summary>
    /// <c>pim.db</c>, or the file named by <c>NORN_DB</c> (e.g. the sync harness's database,
    /// until the app can add accounts itself).
    /// </summary>
    public static string Database =>
        Environment.GetEnvironmentVariable("NORN_DB") is { Length: > 0 } path ? path : Path.Combine(s_root, "pim.db");

    /// <summary>Norn's icon, beside the executable (also built into it, for Explorer).</summary>
    public static string Icon => Path.Combine(AppContext.BaseDirectory, "Assets", "Norn.ico");

    /// <summary>
    /// The sync interval: the settings page's choice (15 minutes by default), unless
    /// <c>NORN_SYNC_INTERVAL_SECONDS</c> overrides it (for testing).
    /// </summary>
    public static TimeSpan SyncInterval(int settingMinutes) =>
        IntervalOverride ?? TimeSpan.FromMinutes(Math.Clamp(settingMinutes, 1, 24 * 60));

    /// <summary><c>NORN_SYNC_INTERVAL_SECONDS</c>, if set (at least 10 seconds).</summary>
    public static TimeSpan? IntervalOverride =>
        int.TryParse(Environment.GetEnvironmentVariable("NORN_SYNC_INTERVAL_SECONDS"), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) && seconds >= 10
            ? TimeSpan.FromSeconds(seconds)
            : null;

    /// <summary>Appends an unhandled exception to <c>logs\crash.log</c> (beside the regular logs; written even if logging never started).</summary>
    public static void WriteCrashLog(Exception exception)
    {
        try
        {
            string logs = Norn.App.Services.AppLog.Folder;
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
