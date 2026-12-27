using Norn.Core.Tasks;

namespace Norn.App.ViewModels;

/// <summary>
/// What one sidebar entry shows. Plain values, so that a refresh finds out what changed (usually a
/// count, or nothing) without making controls to compare. Closed, like <see cref="TaskView"/>.
/// </summary>
public closed record SidebarEntry
{
    /// <summary>An account's name, or "Categories".</summary>
    /// <param name="AccountId">The account, which a list can be added to; null for "Categories".</param>
    public sealed record Header(string Text, long? AccountId = null) : SidebarEntry;

    /// <summary>The narrow sidebar's one entry for every category.</summary>
    public sealed record AllCategories : SidebarEntry;

    /// <summary>A smart list, a list or a category, with how many open tasks it has.</summary>
    public sealed record View(TaskView Target, string Name, int Count) : SidebarEntry
    {
        /// <summary>A list's own color; empty if it has none.</summary>
        public string Color { get; init; } = "";

        public bool IsReadOnly { get; init; }
    }

    /// <summary>What stays the same while an entry's name, count or color changes.</summary>
    private object Key => this is View view ? view.Target : this;

    /// <summary>Both have the same entries in the same order, though what they show may differ.</summary>
    public static bool AreSameEntries(IReadOnlyList<SidebarEntry> before, IReadOnlyList<SidebarEntry> after) =>
        before.Select(e => e.Key).SequenceEqual(after.Select(e => e.Key));

    /// <summary>Smart lists (but those hidden in Settings), then task lists by account, then categories.</summary>
    public static IReadOnlyList<SidebarEntry> All(MainViewModel main, IReadOnlyCollection<SmartList> hidden)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(hidden);
        List<SidebarEntry> entries = [];
        if (main.HasAccounts)
        {
            foreach ((SmartList kind, int count) in main.SmartListCounts)
                if (!hidden.Contains(kind)) entries.Add(new View(new TaskView.Smart(kind), kind.ToString(), count));
        }

        long? account = null;
        foreach (TaskListViewModel list in main.Lists)
        {
            if (list.AccountId != account)
            {
                account = list.AccountId;
                entries.Add(new Header(list.AccountName, account));
            }
            entries.Add(new View(new TaskView.List(list.Id), list.Name, list.OpenTasks) { Color = list.Color, IsReadOnly = list.IsReadOnly });
        }

        // Focus has its own entry at the top, unless that's hidden.
        List<(string Name, int Count)> categories = main.Categories.Where(c => hidden.Contains(SmartList.Focus) || !Focus.Is(c.Name)).ToList();
        if (categories.Count > 0)
        {
            entries.Add(new AllCategories());
            entries.Add(new Header("Categories"));
            foreach ((string name, int count) in categories) entries.Add(new View(new TaskView.Category(name), name, count));
        }
        return entries;
    }
}
