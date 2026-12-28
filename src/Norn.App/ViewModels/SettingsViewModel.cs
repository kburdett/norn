using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.Agent;
using Norn.App.Services;
using Norn.Core.Tasks;
using Norn.Data;
using Norn.Sync;

namespace Norn.App.ViewModels;

/// <summary>An account on the settings page.</summary>
public sealed partial class AccountRowViewModel(StoredAccount account, int lists, int pending)
{
    public long Id { get; } = account.Id;

    public string Name { get; } = account.DisplayName;

    public string Server { get; } = account.ServerUrl.Host;

    /// <summary>The full server address, as stored (shown, not editable, when editing the account).</summary>
    public string ServerUrl { get; } = account.ServerUrl.AbsoluteUri;

    public string UserName { get; } = account.UserName;

    /// <summary>Screen-reader names for the icon buttons, which say which account they act on.</summary>
    public string EditName { get; } = $"Edit {account.DisplayName}";

    public string NewListName { get; } = $"New list in {account.DisplayName}";

    public string RemoveName { get; } = $"Remove {account.DisplayName}";

    public string RebuildName { get; } = $"Rebuild {account.DisplayName} from server";

    /// <summary>"3 lists · 2 changes not synced".</summary>
    public string Summary { get; } = Phrases.Count(lists, "list")
        + (pending == 0 ? "" : $" · {Phrases.NotSynced(pending)}");
}

/// <summary>A smart list on the settings page, and whether the sidebar shows it.</summary>
public sealed partial class SmartListChoice(SmartList kind, bool isShown, Action<SmartList, bool> changed) : ObservableObject
{
    public string Name { get; } = kind.ToString();

    [ObservableProperty]
    public partial bool IsShown { get; set; } = isShown;

    partial void OnIsShownChanged(bool value) => changed(kind, value);
}

/// <summary>A pending change on the Diagnostics section: what, where, and how it's going.</summary>
public sealed partial class OutboxRowViewModel(OutboxSummary change)
{
    public string Text { get; } = $"{change.Operation} · {change.ListName}"
        + (change.LocalState == LocalStates.Conflict ? " · conflict" : "")
        + (change.Attempts > 0 ? $" · {change.Attempts} failed attempt(s)" : "");

    public string Detail { get; } = change.LastError ?? "Waiting for the next sync";
}

/// <summary>A sync from the history.</summary>
public sealed partial class SyncLogRowViewModel(SyncLogEntry entry)
{
    public string Text { get; } = $"{Time(entry.Finished)} · {entry.ListName ?? "(removed list)"} · {entry.Result}";

    public string Detail { get; } = entry.Detail ?? "";

    private static string Time(string iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset t)
            ? t.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
            : iso;
}

/// <summary>
/// The settings page (design: "Settings and diagnostics"): sync frequency, accounts (rebuild from
/// the server, remove), and diagnostics (verbose logging, the log folder, a diagnostic report, the
/// pending changes and the sync history).
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    /// <summary>The intervals offered, in minutes.</summary>
    public static IReadOnlyList<int> IntervalChoices { get; } = (int[])[5, 15, 30, 60];

    private readonly PimStore _store;
    private readonly SyncScheduler<SyncSummary> _scheduler;
    private readonly AppSettings _settings;
    private readonly Huginn _huginn;
    private readonly IStartupRegistration _startup;

    private readonly TimeProvider _clock;

    public SettingsViewModel(
        PimStore store, SyncScheduler<SyncSummary> scheduler, AppSettings settings, Huginn huginn, IStartupRegistration startup, TimeProvider clock)
    {
        _clock = clock;
        _store = store;
        _scheduler = scheduler;
        _settings = settings;
        _huginn = huginn;
        _startup = startup;
        AgentAccess = settings.AgentAccess;
        int chosen = IntervalChoices.ToList().IndexOf(settings.SyncIntervalMinutes);
        IntervalIndex = chosen >= 0 ? chosen : 1; // 15 minutes if the file holds something else
        VerboseLogging = settings.VerboseLogging;
        MapIndex = (int)settings.MapProvider;
        CloseToTray = settings.CloseToTray;
        StartWithWindows = startup.IsEnabled;
        SmartListChoices = Enum.GetValues<SmartList>()
            .Select(kind => new SmartListChoice(kind, !settings.HiddenSmartLists.Contains(kind), ShowSmartList))
            .ToList();
        Refresh();
    }

    /// <summary>Closing the window leaves Norn running in the notification area.</summary>
    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    partial void OnCloseToTrayChanged(bool value)
    {
        if (value == _settings.CloseToTray) return;
        _settings.CloseToTray = value;
        _settings.Save();
    }

    /// <summary>The smart lists, each of which can be left out of the sidebar.</summary>
    public IReadOnlyList<SmartListChoice> SmartListChoices { get; }

    /// <summary>The sidebar should show other entries than before.</summary>
    public event EventHandler? SidebarChanged;

    private void ShowSmartList(SmartList kind, bool shown)
    {
        _settings.HiddenSmartLists.Remove(kind);
        if (!shown) _settings.HiddenSmartLists.Add(kind);
        _settings.Save();
        SidebarChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Windows starts Norn (in the background) at sign-in. Read from, and written to, the registry.</summary>
    [ObservableProperty]
    public partial bool StartWithWindows { get; set; }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (value != _startup.IsEnabled) _startup.TurnOn(value);
    }

    /// <summary>AI agents can read and change tasks through Norn's MCP server; switching it starts or stops the server.</summary>
    [ObservableProperty]
    public partial bool AgentAccess { get; set; }

    partial void OnAgentAccessChanged(bool value)
    {
        if (value == _settings.AgentAccess) return;
        _settings.AgentAccess = value;
        _settings.Save();
        if (value) _huginn.Start();
        else _huginn.StopAsync().Forget();
    }

    /// <summary>What an agent runs to reach Norn: norn-mcp, beside Norn.exe.</summary>
    public static string McpCommand => Path.Combine(AppContext.BaseDirectory, "norn-mcp.exe");

    /// <summary>The map provider, as an index in <see cref="MapProvider"/>'s order.</summary>
    [ObservableProperty]
    public partial int MapIndex { get; set; }

    partial void OnMapIndexChanged(int value)
    {
        if (!Enum.IsDefined((MapProvider)value) || (MapProvider)value == _settings.MapProvider) return;
        _settings.MapProvider = (MapProvider)value;
        _settings.Save();
    }

    /// <summary>The lists new tasks can go to by default.</summary>
    public ObservableCollection<ListChoice> DefaultLists { get; } = [];

    public bool HasDefaultLists => DefaultLists.Count > 0;

    /// <summary>The chosen default list, as an index into <see cref="DefaultLists"/>.</summary>
    [ObservableProperty]
    public partial int DefaultListIndex { get; set; } = -1;

    partial void OnDefaultListIndexChanged(int value)
    {
        if (_settings is null || value < 0 || value >= DefaultLists.Count) return;
        long chosen = DefaultLists[value].Id;
        if (chosen == (_settings.DefaultListId ?? DefaultLists[0].Id)) return; // shown, not chosen
        _settings.DefaultListId = chosen;
        _settings.Save();
    }

    /// <summary>When completed tasks are deleted, in days; null for never.</summary>
    public static IReadOnlyList<int?> DeleteCompletedChoices { get; } = (int?[])[null, 7, 30, 90];

    /// <summary>The choice made, as an index into <see cref="DeleteCompletedChoices"/>. Changed by <see cref="DeleteCompletedAfter"/>.</summary>
    public int DeleteCompletedIndex => Math.Max(0, DeleteCompletedChoices.ToList().IndexOf(_settings.DeleteCompletedAfterDays));

    /// <summary>How many tasks a choice deletes to begin with, for the page to ask first.</summary>
    public int CountOldCompleted(int choice)
    {
        if (DeleteCompletedChoices[choice] is not { } days) return 0;
        return _store.GetOldCompleted(_clock.GetUtcNow().AddDays(-days), _settings.KeptCompleted).Sum(id => 1 + _store.CountSubtasks(id));
    }

    /// <summary>Deletes completed tasks after that long, from the next sync on.</summary>
    public void DeleteCompletedAfter(int choice)
    {
        if (choice == DeleteCompletedIndex) return;
        _settings.DeleteCompletedAfterDays = DeleteCompletedChoices[choice];
        _settings.Save();
        OnPropertyChanged(nameof(DeleteCompletedIndex));
    }

    /// <summary>The interval choice, as an index into <see cref="IntervalChoices"/>.</summary>
    [ObservableProperty]
    public partial int IntervalIndex { get; set; }

    /// <summary>Set when <c>NORN_SYNC_INTERVAL_SECONDS</c> overrides the choice (testing).</summary>
    public static string IntervalNote => AppPaths.IntervalOverride is { } o
        ? $"NORN_SYNC_INTERVAL_SECONDS is set, so Norn syncs every {o.TotalSeconds:0} seconds until it's removed."
        : "";

    public static bool HasIntervalNote => IntervalNote.Length > 0;

    [ObservableProperty]
    public partial bool VerboseLogging { get; set; }

    public static string LogFolder => AppPaths.LogFolder;

    public ObservableCollection<AccountRowViewModel> Accounts { get; } = [];

    public ObservableCollection<OutboxRowViewModel> Outbox { get; } = [];

    public ObservableCollection<SyncLogRowViewModel> SyncLog { get; } = [];

    public bool HasSyncLog => SyncLog.Count > 0;

    public bool HasOutbox => Outbox.Count > 0;

    /// <summary>Says how many are waiting, so the section needn't be opened to find out.</summary>
    public string OutboxTitle => HasOutbox ? $"Changes waiting to sync ({Outbox.Count})" : "Changes waiting to sync";

    public bool HasAccounts => Accounts.Count > 0;

    partial void OnIntervalIndexChanged(int value)
    {
        if (value < 0 || value >= IntervalChoices.Count || IntervalChoices[value] == _settings.SyncIntervalMinutes) return;
        _settings.SyncIntervalMinutes = IntervalChoices[value];
        _settings.Save();
        if (AppPaths.IntervalOverride is null) _scheduler.ChangeInterval(TimeSpan.FromMinutes(IntervalChoices[value]));
    }

    partial void OnVerboseLoggingChanged(bool value)
    {
        if (value == _settings.VerboseLogging) return;
        _settings.VerboseLogging = value;
        _settings.Save();
        AppLog.SetVerbose(value);
    }

    /// <summary>Re-reads accounts, pending changes and history from the store.</summary>
    public void Refresh() => Refresh(SettingsSnapshot.Read(_store));

    /// <summary>
    /// A plain-text report for a bug report: versions, paths, counts, pending changes and recent
    /// sync results. No task content and no passwords.
    /// </summary>
    public string DiagnosticReport()
    {
        StringBuilder report = new();
        report.AppendLine(CultureInfo.InvariantCulture, $"Norn {typeof(SettingsViewModel).Assembly.GetName().Version}");
        report.AppendLine(CultureInfo.InvariantCulture,
            $".NET {Environment.Version}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}");
        report.AppendLine(CultureInfo.InvariantCulture,
            $"Database schema {_store.SchemaVersion}; logs in {AppPaths.LogFolder}; verbose logging {(AppLog.Verbose ? "on" : "off")}");
        report.AppendLine(CultureInfo.InvariantCulture, $"Sync every {(AppPaths.IntervalOverride?.ToString() ?? $"{_settings.SyncIntervalMinutes} min")}");
        report.AppendLine(CultureInfo.InvariantCulture,
            $"AI agent access {(_huginn.IsRunning ? "on" : "off")}; norn-mcp {(File.Exists(McpCommand) ? "present" : "missing")}");
        report.AppendLine();
        foreach (AccountRowViewModel account in Accounts)
            report.AppendLine(CultureInfo.InvariantCulture, $"Account {account.Id} on {account.Server}: {account.Summary}");
        IReadOnlyList<OutboxSummary> outbox = _store.GetOutbox();
        IEnumerable<string> kinds = outbox.GroupBy(o => o.Operation, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}");
        string byKind = outbox.Count == 0 ? "" : $" ({string.Join(", ", kinds)})";
        report.AppendLine(CultureInfo.InvariantCulture, $"Pending changes: {outbox.Count}{byKind}");
        report.AppendLine(CultureInfo.InvariantCulture, $"Conflicts: {outbox.Count(o => o.LocalState == LocalStates.Conflict)}");
        foreach (OutboxSummary failing in outbox.Where(o => o.LastError is not null))
            report.AppendLine(CultureInfo.InvariantCulture, $"  {failing.Operation}: {failing.LastError}");
        report.AppendLine();
        report.AppendLine("Recent syncs that changed something or failed:");
        foreach (SyncLogEntry entry in _store.GetSyncLog(15))
            report.AppendLine(CultureInfo.InvariantCulture, $"  {entry.Finished} {entry.Result} {entry.Detail}");
        return report.ToString();
    }
}
