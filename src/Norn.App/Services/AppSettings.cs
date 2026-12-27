using System.Text.Json;
using System.Text.Json.Serialization;
using Norn.Core.Tasks;

namespace Norn.App.Services;

/// <summary>
/// The app's own preferences (not task data): a small JSON file next to the database, so a test
/// database (<c>NORN_DB</c>) has its own. Some are chosen on the settings page; others are things the
/// window remembers, like the detail pane's width.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Saves them where they were loaded from; null for settings made in code, which aren't saved.</summary>
    private JsonFileSaver? _file;

    /// <summary>The detail pane's width, as last resized; null for the default.</summary>
    public double? DetailPaneWidth { get; set; }

    /// <summary>The window's size and position, as last left; null until it's first closed.</summary>
    public WindowPlacement? Window { get; set; }

    /// <summary>Minutes between regular syncs (15 by default). <c>NORN_SYNC_INTERVAL_SECONDS</c> overrides it, for testing.</summary>
    public int SyncIntervalMinutes { get; set; } = 15;

    /// <summary>Also log each HTTP request (method, host, path, status, time). Off by default.</summary>
    public bool VerboseLogging { get; set; }

    /// <summary>Which web map opens locations and street addresses in notes (Google by default).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<MapProvider>))]
    public MapProvider MapProvider { get; set; }

    /// <summary>Closing the window leaves Norn running in the notification area (on by default), so reminders and sync carry on.</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>Whether the "Norn is still running" tip has been shown (it's shown the first time the window is closed to the tray).</summary>
    public bool TrayTipShown { get; set; }

    /// <summary>
    /// AI agents can read and change tasks through Norn's MCP server (Huginn, via norn-mcp). Off by default:
    /// nothing reaches an agent until the user turns it on.
    /// </summary>
    public bool AgentAccess { get; set; }

    /// <summary>Whether quick add's syntax help is open (closed by default; it stays as last left).</summary>
    public bool QuickAddHelpOpen { get; set; }

    /// <summary>Where quick add puts a task when neither it nor the view names a list; null for the first list that can be written to.</summary>
    public long? DefaultListId { get; set; }

    /// <summary>Smart lists left out of the sidebar (none by default).</summary>
    public List<SmartList> HiddenSmartLists { get; set; } = [];

    /// <summary>Lists whose completed section is expanded (collapsed by default).</summary>
    public List<long> ExpandedCompletedLists { get; set; } = [];

    /// <summary>Tasks completed more than this many days ago are deleted, also on the server; null (the default) for never.</summary>
    public int? DeleteCompletedAfterDays { get; set; }

    /// <summary>Tasks (by UID) that were deleted that way and brought back: they stay.</summary>
    public List<string> KeptCompleted { get; set; } = [];

    /// <summary>Views sorted by due date (by priority by default); see <c>MainViewModel.SortKey</c>.</summary>
    public List<string> SortedByDueDate { get; set; } = [];

    /// <summary>
    /// Tasks whose subtasks are hidden in lists (shown by default), by UID: unlike an item's id, it's
    /// the same after an account is rebuilt from the server.
    /// </summary>
    public List<string> CollapsedTasks { get; set; } = [];

    /// <summary>
    /// The settings saved in <paramref name="file"/>, or defaults if there are none (or it can't be
    /// read). Loaded once, at start, and shared.
    /// </summary>
    /// <returns>The settings; and why the file couldn't be read, for the log, which starts after this.</returns>
    public static (AppSettings Settings, string? Problem) Load(string file)
    {
        (AppSettings settings, string? problem) = JsonFile.Load(file, SettingsJson.Default.AppSettings);
        settings._file = new JsonFileSaver(file, "Norn");
        return (settings, problem);
    }

    /// <summary>
    /// Saves the settings as they are now, without waiting for the disk. Preferences are a
    /// convenience: not saving one is logged, not worth interrupting the user.
    /// </summary>
    public void Save() => _file?.SaveAsync(JsonSerializer.Serialize(this, SettingsJson.Default.AppSettings)).Forget();

    /// <summary>When every save asked for so far has been written.</summary>
    public Task WhenSavedAsync() => _file?.WhenSavedAsync() ?? Task.CompletedTask;
}

/// <summary>
/// Where the window was. The position is in the desktop's pixels; the size is in effective pixels, so
/// it looks the same on a screen with another scale.
/// </summary>
public sealed record WindowPlacement
{
    /// <summary>Null for wherever Windows puts it.</summary>
    public int? X { get; init; }

    public int? Y { get; init; }

    public double Width { get; init; } = 1200;

    public double Height { get; init; } = 780;

    public bool IsMaximized { get; init; }
}

/// <summary>Source-generated JSON for <see cref="AppSettings"/> (Native AOT can't serialize by reflection).</summary>
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJson : JsonSerializerContext;
