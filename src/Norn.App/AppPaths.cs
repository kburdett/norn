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
