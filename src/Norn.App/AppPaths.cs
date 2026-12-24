using System.Globalization;
using Norn.App.Services;

namespace Norn.App;

/// <summary>Where the app keeps its data (design: "Settings and diagnostics").</summary>
internal static class AppPaths
{
    private static readonly string s_root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Norn");

    /// <summary>
    /// <c>pim.db</c>, or the file named by <c>NORN_DB</c> (a test database, or the sync harness's).
    /// </summary>
    public static string Database =>
        Environment.GetEnvironmentVariable("NORN_DB") is { Length: > 0 } path ? path : Path.Combine(s_root, "pim.db");

    /// <summary>The folder the database is in. Norn's other files go beside it, so a test database has its own.</summary>
    public static string DataFolder => Path.GetDirectoryName(Path.GetFullPath(Database)) ?? ".";

    // The names of what goes beside a database.
    public const string SettingsName = "settings.json";
    public const string RemindersName = "reminders.json";
    public const string LogsName = "logs";

    /// <summary>The app's preferences (see <see cref="AppSettings"/>).</summary>
    public static string SettingsFile => Path.Combine(DataFolder, SettingsName);

    /// <summary>Which reminders have been shown (see <see cref="ReminderState"/>).</summary>
    public static string RemindersFile => Path.Combine(DataFolder, RemindersName);

    /// <summary>The folder the log files are in.</summary>
    public static string LogFolder => Path.Combine(DataFolder, LogsName);

    /// <summary>Exceptions that ended Norn, or that came while it wasn't logging, beside the regular logs.</summary>
    public static string CrashLog => Path.Combine(LogFolder, "crash.log");

    private const long MaxCrashLogBytes = 1024 * 1024;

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
        int.TryParse(Environment.GetEnvironmentVariable("NORN_SYNC_INTERVAL_SECONDS"), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)
        && seconds >= 10
            ? TimeSpan.FromSeconds(seconds)
            : null;

    /// <summary>
    /// <c>NORN_CHECK_UPDATES=1</c> (for testing): check for updates after starting even in a copy the
    /// installer didn't put here, such as a development build.
    /// </summary>
    public static bool AlwaysCheckForUpdates => Environment.GetEnvironmentVariable("NORN_CHECK_UPDATES") == "1";

    /// <summary>
    /// Appends an exception to <see cref="CrashLog"/>, starting the file again once it's past 1 MB.
    /// Waits on the disk, so only for when the log can't be relied on (see <see cref="Services.UiErrors"/>).
    /// </summary>
    public static void WriteCrashLog(Exception exception)
    {
        try
        {
            Directory.CreateDirectory(LogFolder);
            if (new FileInfo(CrashLog) is { Exists: true, Length: > MaxCrashLogBytes }) File.Delete(CrashLog);
            // The system's clock: this runs when nothing else works, with nothing to be given one by.
            File.AppendAllText(CrashLog,
                $"{DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture)} {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nowhere left to report it.
        }
    }
}
