using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>
/// Everything a refresh of the window needs from the store, read once (off the UI thread) and never
/// changed after: the sidebar, the status bar, and the tasks every view is made from.
/// </summary>
public sealed record StoreSnapshot(
    IReadOnlyList<TaskListSummary> Lists,
    bool HasAccounts,
    IReadOnlyList<StoredTask> Tasks,
    IReadOnlyDictionary<long, int> SubtaskCounts,
    IReadOnlyList<(SmartList Kind, int Count)> SmartListCounts,
    IReadOnlyList<(string Name, int Count)> Categories,
    int PendingChanges,
    int UnseenAgentActivity,
    bool HasAgentActivity)
{
    /// <summary>What the settings page shows; null if it wasn't open.</summary>
    public SettingsSnapshot? Settings { get; init; }

    /// <summary>Before the first read.</summary>
    public static StoreSnapshot Empty { get; } = new([], false, [], new Dictionary<long, int>(), [], [], 0, 0, false);

    /// <param name="zone">The user's time zone, which <paramref name="now"/> is in.</param>
    /// <param name="byName">Sorts category names as the user's language does (they're matched regardless of it).</param>
    /// <param name="withSettings">The settings page is open: read what it shows too.</param>
    public static StoreSnapshot Read(PimStore store, DateTimeOffset now, TimeZoneInfo zone, StringComparer byName, bool withSettings)
    {
        ArgumentNullException.ThrowIfNull(store);
        IReadOnlyList<StoredTask> tasks = store.GetTasks();
        List<StoredTask> open = tasks.Where(t => t.NeedsDoing).ToList();
        int unseen = store.CountUnseenAgentActivity();
        return new StoreSnapshot(
            store.GetTaskLists(),
            store.GetAccounts().Count > 0,
            tasks,
            store.CountAllSubtasks(),
            Enum.GetValues<SmartList>()
                .Select(kind => (kind, open.Count(t => SmartLists.Includes(kind, true, t.InFocus, t.DueAt(zone), t.StartAt(zone), now))))
                .ToList(),
            open.SelectMany(t => t.Categories.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                .GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
                .Select(g => (g.First(), g.Count()))
                .OrderBy(c => c.Item1, byName)
                .ToList(),
            store.GetOutbox().Count,
            unseen,
            unseen > 0 || store.GetAgentActivity(1).Count > 0)
        {
            Settings = withSettings ? SettingsSnapshot.Read(store) : null,
        };
    }
}
