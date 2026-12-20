using System.Text.Json;
using System.Text.Json.Serialization;

namespace Norn.App.Services;

/// <summary>
/// The app's own preferences (not task data): a small JSON file next to the database, so a test
/// database (<c>NORN_DB</c>) has its own. The settings page will edit these; for now they're things
/// the window remembers, like the detail pane's width.
/// </summary>
public sealed class AppSettings
{
    /// <summary>The settings for this run: loaded once, shared by the window and the settings page.</summary>
    public static AppSettings Current { get; } = Load();

    /// <summary>The detail pane's width, as last resized; null for the default.</summary>
    public double? DetailPaneWidth { get; set; }

    /// <summary>Minutes between regular syncs (15 by default). <c>NORN_SYNC_INTERVAL_SECONDS</c> overrides it, for testing.</summary>
    public int SyncIntervalMinutes { get; set; } = 15;

    /// <summary>Also log each HTTP request (method, host, path, status, time). Off by default.</summary>
    public bool VerboseLogging { get; set; }

    /// <summary>Which web map opens locations and street addresses in notes (Google by default).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<Norn.Core.Tasks.MapProvider>))]
    public Norn.Core.Tasks.MapProvider MapProvider { get; set; }

    /// <summary>Closing the window leaves Norn running in the notification area (on by default), so reminders and sync carry on.</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>Whether the "Norn is still running" tip has been shown (it's shown the first time the window is closed to the tray).</summary>
    public bool TrayTipShown { get; set; }

    /// <summary>
    /// AI agents can read tasks through Norn's MCP server (Huginn, via norn-mcp). Off by default:
    /// nothing reaches an agent until the user turns it on.
    /// </summary>
    public bool AgentAccess { get; set; }

    /// <summary>Whether quick add's syntax help is open (closed by default; it stays as last left).</summary>
    public bool QuickAddHelpOpen { get; set; }

    /// <summary>Lists whose completed section is expanded (collapsed by default).</summary>
    public List<long> ExpandedCompletedLists { get; set; } = [];

    /// <summary>
    /// Why the saved settings couldn't be read at start (defaults are used), for the log: they're
    /// loaded before logging starts.
    /// </summary>
    public static string? LoadProblem { get; private set; }

    private static string FilePath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(AppPaths.Database)) ?? ".", "settings.json");

    /// <summary>The saved settings, or defaults if there are none (or the file can't be read).</summary>
    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJson.Default.AppSettings) ?? new AppSettings()
                : new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadProblem = ex.Message;
            return new AppSettings(); // a damaged settings file shouldn't stop the app
        }
    }

    /// <summary>Saves the settings: written to a temporary file first, so a crash never leaves half a file.</summary>
    public void Save()
    {
        try
        {
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, SettingsJson.Default.AppSettings));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Preferences are a convenience: not saving one isn't worth interrupting the user.
            AppLog.For("Norn").FileNotSaved("settings.json", ex.Message);
        }
    }
}

/// <summary>Source-generated JSON for <see cref="AppSettings"/> (Native AOT can't serialize by reflection).</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJson : JsonSerializerContext;
