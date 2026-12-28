using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>What the task list shows: a list, a smart list, a category or a search.</summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// Shows <paramref name="view"/>: at once from what's been read, or, for a search or while a
    /// refresh is under way, when the read is done.
    /// </summary>
    /// <returns>False if it isn't what's shown in the end: the window closed, or another view was chosen meanwhile.</returns>
    public async Task<bool> ShowAsync(TaskView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (_detached) return false;
        CurrentView = view;
        if (view is not TaskView.Search) _viewBeforeSearch = view;
        if (view is TaskView.Search search ? _reloadWanted || _found?.Query != search.Query : _reloadWanted)
            await (view is TaskView.Search ? ReadAgainAsync() : _refreshing.IsCompleted ? LoadAsync() : _refreshing);
        else
            ShowRows(view);
        return !_detached && Equals(CurrentView, view);
    }

    /// <summary>Fills in the heading and the rows for <paramref name="view"/> from what's been read.</summary>
    private void ShowRows(TaskView view)
    {
        DateTimeOffset now = _clock.GetLocalNow();
        CultureInfo culture = CultureInfo.CurrentCulture;
        List<TaskListRow> rows = new();
        _deletableCompleted = [];
        CanFillList = false;
        Sort = SortOf(SortKey(view));

        switch (view)
        {
            case TaskView.List(var listId):
            {
                // Finished trees go to a collapsible section at the bottom (design: "Completed tasks").
                TaskListViewModel? list = Lists.FirstOrDefault(l => l.Id == listId);
                List<StoredTask> tasks = Sorted(_shown.Tasks.Where(t => t.CalendarId == listId), Sort)
                    .OrderBy(t => !t.NeedsDoing).ToList(); // a done subtask after its open siblings
                CompletedSplit<StoredTask> split = CompletedSection.Split(tasks, t => t.Uid, t => t.ParentUid, t => !t.NeedsDoing, t => t.CompletedUtc);
                ShowTree(rows, split.Open, now, _clock.LocalTimeZone, culture);
                if (split.Completed.Count > 0 || split.Deletable.Count > 0)
                {
                    bool expanded = _settings.ExpandedCompletedLists.Contains(listId);
                    _deletableCompleted = split.Deletable;
                    int removed = split.Deletable.Sum(t => 1 + _shown.SubtaskCounts.GetValueOrDefault(t.ItemId));
                    rows.Add(new CompletedHeaderRow(split.Completed.Count(r => r.Depth == 0), removed, expanded, list is { IsReadOnly: false }));
                    if (expanded) ShowTree(rows, split.Completed, now, _clock.LocalTimeZone, culture);
                }
                int openCount = tasks.Count(t => t.NeedsDoing);
                Heading = list?.Name ?? "Tasks";
                Subheading = $"{openCount} open" + (tasks.Count > openCount ? $", {tasks.Count - openCount} completed" : "")
                    + (list is null ? "" : $" · {list.AccountName}") + (list is { IsReadOnly: true } ? " · read-only" : "");
                EmptyMessage = rows.Count == 0 ? "No tasks in this list." : null;
                CanFillList = rows.Count == 0 && list is { IsReadOnly: false };
                break;
            }
            case TaskView.Smart(var kind):
            {
                List<StoredTask> shown = Sorted(
                    _shown.Tasks.Where(t => SmartLists.Includes(kind, t.NeedsDoing, t.InFocus, Due(t), Start(t), now)), Sort).ToList();
                if (kind == SmartList.All)
                    ShowTree(rows, TaskTree.Flatten(shown, UidInList, ParentUidInList), now, _clock.LocalTimeZone, culture, showList: true);
                else if (kind is SmartList.Upcoming or SmartList.Started) ShowByDate(rows, shown, now, _clock.LocalTimeZone, culture);
                else ShowMixed(rows, shown, now, _clock.LocalTimeZone, culture);
                Heading = kind.ToString();
                Subheading = Phrases.Count(shown.Count, "open task") + kind switch
                {
                    SmartList.Today => " due today or earlier",
                    SmartList.Focus => " picked to do next",
                    SmartList.Upcoming => $" due in the next {SmartLists.UpcomingDays} days",
                    SmartList.Overdue => " past due",
                    SmartList.Started => " that have started (or have no start date)",
                    SmartList.All => " in all lists",
                    _ => "",
                };
                EmptyMessage = rows.Count > 0 ? null : kind switch
                {
                    SmartList.Today => "Nothing due today.",
                    SmartList.Focus => "Nothing in Focus. To plan a task without changing its dates, choose Add to Focus in its menu.",
                    SmartList.Upcoming => "Nothing due in the next week.",
                    SmartList.Overdue => "Nothing overdue.",
                    SmartList.Started => "No open tasks have started yet.",
                    _ => "No open tasks.",
                };
                break;
            }
            case TaskView.Category(var name):
            {
                ShowMixed(rows, Sorted(
                    _shown.Tasks.Where(t => t.NeedsDoing && t.Categories.Split('\n').Contains(name, StringComparer.OrdinalIgnoreCase)), Sort),
                    now, _clock.LocalTimeZone, culture);
                Heading = $"%{name}"; // as quick add writes it
                Subheading = Phrases.Count(rows.Count, "open task");
                EmptyMessage = rows.Count == 0 ? "No open tasks with this category." : null;
                break;
            }
            case TaskView.Search(var query):
            {
                // Best match first; completed tasks are found too (dimmed), since you may be looking for one.
                ShowMixed(rows, _found?.Tasks ?? [], now, _clock.LocalTimeZone, culture);
                Heading = "Search";
                Subheading = $"{Phrases.Count(rows.Count, "result")} for “{query}”";
                EmptyMessage = rows.Count == 0 ? $"No tasks match “{query}”." : null;
                break;
            }
        }
        CanSort = view is not TaskView.Search && rows.Count > 0;
        ManagedList = view is TaskView.List(var shownId) ? Lists.FirstOrDefault(l => l.Id == shownId && !l.IsReadOnly) : null;
        ReplaceRows(rows);
        QuickAddPreview = PreviewFor(QuickAddText); // the view decides the default list
    }

    /// <summary>
    /// Shows search results for <paramref name="query"/>, or goes back to the view before the
    /// search when it's empty.
    /// </summary>
    public async Task SearchAsync(string query)
    {
        if (!string.IsNullOrWhiteSpace(query)) await ShowAsync(new TaskView.Search(query.Trim()));
        else if (CurrentView is TaskView.Search && _viewBeforeSearch is { } previous) await ShowAsync(previous);
    }

    /// <summary>
    /// Subtasks under their parents, unless those are collapsed. With tasks from any list
    /// (<paramref name="showList"/>), each names its list, and its parent if that isn't shown (it's done).
    /// </summary>
    private void ShowTree(
        List<TaskListRow> rows, IReadOnlyList<(StoredTask, int)> tree, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture, bool showList = false)
    {
        foreach (TreeRow<StoredTask> row in TaskTree.Collapse(tree, t => t.Uid is { } uid && _settings.CollapsedTasks.Contains(uid)))
        {
            string? parent = showList && row.Depth == 0 ? ParentOf(row.Item)?.Summary : null;
            rows.Add(new TaskRowViewModel(row.Item, row.Depth, now, zone, culture, showList, parent, row.Subtasks, row.IsCollapsed, row.LinesBelow));
        }
    }

    /// <summary>A UID that's only the same within one list: two lists can hold copies of the same task.</summary>
    private static string? UidInList(StoredTask task) => task.Uid is { } uid ? $"{task.CalendarId} {uid}" : null;

    private static string? ParentUidInList(StoredTask task) => task.ParentUid is { } uid ? $"{task.CalendarId} {uid}" : null;

    /// <summary>Tasks from any list, each naming its list and, for a subtask, its parent, which may be far away or not there.</summary>
    private void ShowMixed(List<TaskListRow> rows, IEnumerable<StoredTask> tasks, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture)
    {
        foreach (StoredTask task in tasks) rows.Add(new TaskRowViewModel(task, 0, now, zone, culture, showList: true, ParentOf(task)?.Summary));
    }

    /// <summary>The same, under a heading for each part of the calendar that has any.</summary>
    private void ShowByDate(List<TaskListRow> rows, IEnumerable<StoredTask> tasks, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture)
    {
        foreach (IGrouping<DateGroup, StoredTask> group in tasks.GroupBy(t => DateGroups.Of(Due(t), now)).OrderBy(g => g.Key))
        {
            rows.Add(new DateHeaderRow(group.Key, group.Count()));
            ShowMixed(rows, group, now, zone, culture);
        }
    }

    // ---- Sorting (design: "Sorting") ----

    /// <summary>What the view shown is sorted by.</summary>
    [ObservableProperty]
    public partial TaskSort Sort { get; private set; }

    /// <summary>There's something to sort. A search is in order of match instead.</summary>
    [ObservableProperty]
    public partial bool CanSort { get; private set; }

    /// <summary>What the pane's subtasks are sorted by, for every task.</summary>
    [ObservableProperty]
    public partial TaskSort SubtaskSort { get; private set; }

    private const string SubtasksSortKey = "subtasks";

    /// <summary>A view's name in the settings.</summary>
    private static string SortKey(TaskView view) => view switch
    {
        TaskView.List(var id) => $"list:{id}",
        TaskView.Smart(var kind) => $"smart:{kind}",
        TaskView.Category(var name) => $"category:{name}",
        _ => "",
    };

    private TaskSort SortOf(string key) =>
        _settings.SortedByDueDate.Contains(key, StringComparer.OrdinalIgnoreCase) ? TaskSort.DueDate : TaskSort.Priority;

    private void SaveSort(string key, TaskSort sort)
    {
        _settings.SortedByDueDate.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (sort == TaskSort.DueDate) _settings.SortedByDueDate.Add(key);
        _settings.Save();
    }

    private IEnumerable<StoredTask> Sorted(IEnumerable<StoredTask> tasks, TaskSort sort) =>
        TaskSorts.Order(tasks, sort, t => Priority.Level(t.Priority), Due, t => t.Summary);

    /// <summary>Sorts the view shown, and remembers it for that view.</summary>
    public async Task SortAsync(TaskSort sort)
    {
        if (!CanSort || Sort == sort || CurrentView is not { } view || !Equals(_rowsView, view)) return;
        SaveSort(SortKey(view), sort);
        _rowsView = null; // most rows move: replace them in place rather than move each
        await ShowAsync(view);
    }

    /// <summary>Sorts the pane's subtasks, for this task and every other.</summary>
    public void SortSubtasks(TaskSort sort)
    {
        if (SubtaskSort == sort) return;
        SaveSort(SubtasksSortKey, sort);
        ShowFamily();
    }

    // ---- Collapsing (design: "Subtasks in lists") ----

    /// <summary>Hides a task's subtasks in the list, or shows them again; remembered per task.</summary>
    public async Task SetCollapsedAsync(TaskRowViewModel row, bool collapsed)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!row.HasSubtasks || row.IsCollapsed == collapsed || CurrentView is not { } view || !Equals(_rowsView, view)) return;
        if (_shown.Tasks.FirstOrDefault(t => t.ItemId == row.ItemId)?.Uid is not { } uid) return;

        // Deleted tasks are forgotten here, so the setting can't only grow.
        HashSet<string> known = _shown.Tasks.Select(t => t.Uid).OfType<string>().ToHashSet(StringComparer.Ordinal);
        _settings.CollapsedTasks.RemoveAll(u => u == uid || !known.Contains(u));
        if (collapsed) _settings.CollapsedTasks.Add(uid);
        _settings.Save();

        bool paneWasShown = Detail is { } pane && Tasks.Any(t => t.Key == pane.ItemId);
        await ShowAsync(view);
        // The pane's task was just hidden: its parent takes its place, as in any tree.
        if (!_detached && paneWasShown && Detail is { } open && Tasks.All(t => t.Key != open.ItemId)) OpenDetail(row.ItemId);
    }

    // ---- Completed section (design: "Completed tasks") ----

    /// <summary>What "Delete completed" removes from the list shown (each with its subtasks, all done).</summary>
    private IReadOnlyList<StoredTask> _deletableCompleted = [];

    /// <summary>Expands or collapses the list's completed section; remembered per list.</summary>
    public async Task ToggleCompletedSectionAsync()
    {
        // The list on screen, not one chosen a moment ago that's still being read.
        if (CurrentView is not TaskView.List(var listId) || !Equals(_rowsView, CurrentView)) return;
        List<long> expanded = _settings.ExpandedCompletedLists;
        if (!expanded.Remove(listId)) expanded.Add(listId);
        _settings.Save();
        await ShowAsync(CurrentView);
    }

    /// <summary>Deletes the shown list's completed tasks (one undo entry puts them all back).</summary>
    public async Task DeleteCompletedAsync()
    {
        if (CurrentView is not TaskView.List || _deletableCompleted.Count == 0) return;
        string listName = Heading;
        List<long> tops = _deletableCompleted.Select(t => t.ItemId).ToList();
        List<ItemSnapshot> before = tops.SelectMany(id => _store.Snapshot(id, withSubtasks: true)).ToList();
        if (await EditAsync(tops[0], "Couldn't delete the completed tasks", _ => Accounts.DeleteTasksAsync(tops), fromList: false))
        {
            if (Detail is { } pane && _store.GetTaskDetail(pane.ItemId) is null) Detail = null;
            Record($"Deleted {Phrases.Count(before.Count, "completed task")} from “{listName}”", tops[0], () => Accounts.RestoreDeletedAsync(before));
        }
    }

    /// <summary>The view <see cref="Tasks"/> shows, to tell a refresh of it from a change of view.</summary>
    private TaskView? _rowsView;

    /// <summary>
    /// Puts <paramref name="rows"/> in <see cref="Tasks"/>. Refreshing the same view (after a
    /// sync or an edit) touches only what changed: a row that looks the same stays as it is, so
    /// the list doesn't redraw every row. Another view replaces the rows in place rather than
    /// clearing the list, which would animate every row out and in.
    /// </summary>
    private void ReplaceRows(List<TaskListRow> rows)
    {
        if (Equals(_rowsView, CurrentView)) UpdateRows(rows);
        else
        {
            for (int i = 0; i < rows.Count; i++)
            {
                if (i < Tasks.Count) Tasks[i] = rows[i];
                else Tasks.Add(rows[i]);
            }
            while (Tasks.Count > rows.Count) Tasks.RemoveAt(Tasks.Count - 1);
            // Another view that doesn't show the pane's task: close the pane, rather than offer to
            // edit or delete a task that isn't on screen. (A null _rowsView is this same view, redrawn.)
            if (_rowsView is not null && Detail is { } pane && !rows.Any(r => r.Key == pane.ItemId)) Detail = null;
        }
        _rowsView = CurrentView;
        RowsReplaced?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes rows that are gone, moves and inserts the rest into place, and replaces only rows that changed.</summary>
    private void UpdateRows(List<TaskListRow> rows)
    {
        HashSet<long> keys = rows.Select(r => r.Key).ToHashSet();
        for (int i = Tasks.Count - 1; i >= 0; i--)
            if (!keys.Contains(Tasks[i].Key)) Tasks.RemoveAt(i);
        for (int i = 0; i < rows.Count; i++)
        {
            TaskListRow row = rows[i];
            if (i >= Tasks.Count || Tasks[i].Key != row.Key)
            {
                int from = -1;
                for (int j = i + 1; j < Tasks.Count && from < 0; j++)
                    if (Tasks[j].Key == row.Key) from = j;
                if (from < 0)
                {
                    Tasks.Insert(i, row);
                    continue;
                }
                Tasks.Move(from, i);
            }
            if (!Tasks[i].LooksLike(row)) Tasks[i] = row;
        }
        while (Tasks.Count > rows.Count) Tasks.RemoveAt(Tasks.Count - 1);
    }

    /// <summary>Raised after the rows are rebuilt (the window reselects the detail pane's task).</summary>
    public event EventHandler? RowsReplaced;

    /// <summary>Raised after an edit has been saved and shown, with the task it was made to (for keyboard focus).</summary>
    public event EventHandler<long>? Edited;
}
