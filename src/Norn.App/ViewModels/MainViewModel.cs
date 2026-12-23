using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Norn.Agent;
using Norn.App.Services;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;
using Norn.Sync;

namespace Norn.App.ViewModels;

/// <summary>
/// The main window: the task lists in the sidebar, the selected list's tasks, and sync status.
/// What the window lists is read off the UI thread, all at once (<see cref="LoadAsync"/>); one task's
/// details are read through the UI's own store connection. Every write goes through the accounts
/// service. Every sync, background or manual, goes through the scheduler.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly PimStore _store;
    private readonly StoreReader _reader;
    private readonly SyncScheduler<SyncSummary> _scheduler;
    private readonly TimeProvider _clock;
    private readonly Huginn _huginn;
    private readonly DispatcherQueue _ui;
    private readonly EventHandler<SyncTrigger> _onStarted;
    private readonly EventHandler<SyncRun<SyncSummary>> _onCompleted;
    private readonly EventHandler _onWaitingForNetwork;
    private readonly EventHandler<Exception> _onError;
    private bool _detached;

    public MainViewModel(PimStore store, AccountsService accounts, SyncScheduler<SyncSummary> scheduler, TimeProvider clock, Huginn huginn)
    {
        _store = store;
        Accounts = accounts;
        _scheduler = scheduler;
        _clock = clock;
        _reader = new StoreReader(AppPaths.Database, clock);
        _huginn = huginn;
        _ui = DispatcherQueue.GetForCurrentThread();

        // The scheduler raises these on the thread pool; the UI is updated on its own thread.
        // An update can already be queued when the window closes, so each checks _detached first.
        _onStarted = (_, _) => OnUi(() =>
        {
            IsSyncing = true;
            SyncStatusText = "Syncing…";
        });
        _onCompleted = (_, run) => OnUi(() => OnSyncCompletedAsync(run).Forget());
        _onWaitingForNetwork = (_, _) => OnUi(() =>
        {
            SyncStatusText = "Offline · will sync when you're back online";
            SyncStatusGlyph = ""; // NetworkOffline
        });
        // Something failed that nothing expected (UiErrors): say so, rather than nothing happening.
        _onError = (_, _) => OnUi(() => ShowStatus(InfoBarSeverity.Error, "Something went wrong",
            "Norn kept running, but that last action may not have finished. The details are in the log (Settings, Open log folder)."));
        scheduler.Started += _onStarted;
        scheduler.Completed += _onCompleted;
        scheduler.WaitingForNetwork += _onWaitingForNetwork;
        UiErrors.Reported += _onError;

        _lastMinute = _clock.GetLocalNow();
        _lastZone = _clock.LocalTimeZone;
        _minute = _ui.CreateTimer();
        _minute.IsRepeating = false;
        _minute.OnTick(OnMinute);
        WaitForNextMinute();
    }

    /// <summary>
    /// Stops listening to the scheduler, and ignores any update already queued. Call when the
    /// window closes, before disposing the store: a sync finishing at that moment must not touch it.
    /// The connection refreshes read through closes after the last read (see <see cref="DisposeAsync"/>).
    /// </summary>
    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _minute.Stop();
        _noticeTimer?.Stop();
        _closing = _reader.DisposeAsync().AsTask();
        _scheduler.Started -= _onStarted;
        _scheduler.Completed -= _onCompleted;
        _scheduler.WaitingForNetwork -= _onWaitingForNetwork;
        UiErrors.Reported -= _onError;
    }

    private Task _closing = Task.CompletedTask;

    /// <summary>Waits for the last read to finish and its connection to close. From any thread, after <see cref="Detach"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        Detach();
        await _closing.ConfigureAwait(false);
    }

    // ---- Time passing: what's shown depends on the time, not only on the tasks ----

    private readonly DispatcherQueueTimer _minute;
    private DateTimeOffset _lastMinute;
    private TimeZoneInfo _lastZone;

    private void WaitForNextMinute()
    {
        _minute.Interval = TimeSpan.FromSeconds(60 - _clock.GetLocalNow().Second);
        _minute.Start();
    }

    /// <summary>
    /// As each minute begins (or on waking from sleep): shows the tasks again if that changes
    /// anything. It's another day, a task's due or start time has come, or Windows' time zone changed.
    /// </summary>
    private void OnMinute()
    {
        if (_detached) return;
        WaitForNextMinute();
        TimeZoneInfo.ClearCachedData(); // .NET keeps the zone it first saw
        DateTimeOffset before = _lastMinute;
        DateTimeOffset now = _clock.GetLocalNow();
        TimeZoneInfo zone = _clock.LocalTimeZone;
        bool moved = !zone.Equals(_lastZone);
        (_lastMinute, _lastZone) = (now, zone);
        if (!moved && before.Date == now.Date
            && !_shown.Tasks.Any(t => t.NeedsDoing && (Changed(Due(t)) || Changed(Start(t))))) return;

        LoadAsync().Forget();
        if (moved && Detail is { } pane)
        {
            Detail = null; // its times are in the old zone
            OpenDetail(pane.ItemId);
        }

        bool Changed(TaskMoment? moment) => moment?.ChangedBetween(before, now) == true;
    }

    private void OnUi(Action action) => _ui.Run(() =>
    {
        if (!_detached) action();
    });

    /// <summary>Raised after <see cref="Lists"/> is reloaded, so the sidebar can be rebuilt.</summary>
    public event EventHandler? ListsChanged;

    /// <summary>Every task list, grouped by account (the order the sidebar shows them in).</summary>
    public ObservableCollection<TaskListViewModel> Lists { get; } = [];

    /// <summary>The selected list's tasks, subtasks under their parents.</summary>
    public ObservableCollection<TaskListRow> Tasks { get; } = [];

    public AccountsService Accounts { get; }

    [ObservableProperty]
    public partial string Heading { get; set; } = "Norn";

    [ObservableProperty]
    public partial string Subheading { get; set; } = "";

    /// <summary>Shown instead of the list when there's nothing to show.</summary>
    [ObservableProperty]
    public partial string? EmptyMessage { get; set; }

    /// <summary>An empty list that tasks can be added to: offers to add one.</summary>
    [ObservableProperty]
    public partial bool CanFillList { get; set; }

    [ObservableProperty]
    public partial bool HasAccounts { get; set; }

    /// <summary>There's no account yet, as opposed to not having looked.</summary>
    [ObservableProperty]
    public partial bool IsFirstRun { get; set; }

    [ObservableProperty]
    public partial bool IsSyncing { get; set; }

    /// <summary>The smart lists, with how many open tasks each holds.</summary>
    public IReadOnlyList<(SmartList Kind, int Count)> SmartListCounts { get; private set; } = [];

    /// <summary>Categories on open tasks, with how many tasks have each, by name.</summary>
    public IReadOnlyList<(string Name, int Count)> Categories { get; private set; } = [];

    /// <summary>What the main pane shows; the window reselects it in the sidebar after a reload.</summary>
    public TaskView? CurrentView { get; private set; }

    /// <summary>The view to go back to when the search box is cleared.</summary>
    private TaskView? _viewBeforeSearch;

    // ---- Refreshing: read off the UI thread, shown on it ----

    /// <summary>What the last refresh read; every view but a search is made from it.</summary>
    private StoreSnapshot _shown = StoreSnapshot.Empty;

    /// <summary>The last search's results, as current as <see cref="_shown"/>.</summary>
    private (string Query, IReadOnlyList<StoredTask> Tasks)? _found;

    /// <summary>The store has changed (or was never read): <see cref="_shown"/> is out of date.</summary>
    private bool _reloadWanted = true;

    /// <summary>Goes up with each request; a read that began before the latest one is thrown away.</summary>
    private int _asked;

    private Task _refreshing = Task.CompletedTask;

    /// <summary>
    /// The store changed: reads it again and shows the result. Done once everything shown is at
    /// least as new as this call, so what the caller just saved is there. Check
    /// <see cref="_detached"/> after awaiting it: the window may have closed meanwhile.
    /// </summary>
    public Task LoadAsync()
    {
        _reloadWanted = true;
        return ReadAgainAsync();
    }

    /// <summary>Asks for a read that starts from now on; requests made close together share one.</summary>
    private Task ReadAgainAsync()
    {
        _asked++;
        if (_refreshing.IsCompleted) _refreshing = RefreshAsync();
        return _refreshing;
    }

    private async Task RefreshAsync()
    {
        await Task.Yield(); // so that _refreshing is set before anything is shown
        int asked;
        do
        {
            if (_detached) return;
            asked = _asked;
            bool reload = _reloadWanted;
            string? query = (CurrentView as TaskView.Search)?.Query;
            DateTimeOffset now = _clock.GetLocalNow();
            TimeZoneInfo zone = _clock.LocalTimeZone;
            StringComparer byName = StringComparer.CurrentCultureIgnoreCase;
            bool withSettings = IsSettingsOpen;
            StoreSnapshot? fresh;
            IReadOnlyList<StoredTask>? found;
            try
            {
                (fresh, found) = await _reader.ReadAsync(store => (
                    reload ? StoreSnapshot.Read(store, now, zone, byName, withSettings) : null,
                    query is null ? null : store.SearchTasks(query)));
            }
#pragma warning disable CA1031 // Reported, and the newer request still gets its read; without one, it goes to the callers.
            catch (Exception ex) when (asked != _asked && !_detached)
#pragma warning restore CA1031
            {
                UiErrors.Report(ex);
                continue;
            }
            if (_detached) return;
            if (asked != _asked) continue; // out of date already: showing it could undo what the user just did

            _found = query is null ? null : (query, found!);
            if (fresh is not null)
            {
                _reloadWanted = false;
                Apply(fresh);
            }
            else if (CurrentView is TaskView.Search current && current.Query == query)
            {
                ShowRows(current);
            }
        }
        while (asked != _asked);
    }

    private void Apply(StoreSnapshot fresh)
    {
        _shown = fresh;
        _byUid = null;
        Lists.Clear();
        foreach (TaskListSummary list in fresh.Lists) Lists.Add(new TaskListViewModel(list));
        HasAccounts = fresh.HasAccounts;
        IsFirstRun = !fresh.HasAccounts;
        CanFillList = false;
        SmartListCounts = fresh.SmartListCounts;
        Categories = fresh.Categories;

        if (Lists.Count == 0)
        {
            CurrentView = null;
            Tasks.Clear();
            Heading = HasAccounts ? "Norn" : "Welcome to Norn";
            Subheading = "";
            EmptyMessage = HasAccounts
                ? "This account has no task lists yet."
                : "Norn keeps your tasks from Nextcloud, or any CalDAV server, on this PC. View and change them here, even offline, and they sync both ways. Add an account to start.";
        }
        // The pane's task may have been deleted on the server by the sync that caused this reload.
        if (Detail is { } shown && _store.GetTaskDetail(shown.ItemId) is null) Detail = null;
        OnPropertyChanged(nameof(CanQuickAdd));
        ShowPendingChanges(fresh.PendingChanges);
        ShowFamily();
        UnseenAgentActivity = fresh.UnseenAgentActivity;
        HasAgentActivity = fresh.HasAgentActivity;
        // Accounts, pending changes and the sync history may have changed. A page opened during
        // the read has read them itself.
        if (fresh.Settings is { } settings) Settings?.Refresh(settings);
        ListsChanged?.Invoke(this, EventArgs.Empty); // the window shows the current view again
    }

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

        switch (view)
        {
            case TaskView.List(var listId):
            {
                // Finished trees go to a collapsible section at the bottom (design: "Completed tasks").
                TaskListViewModel? list = Lists.FirstOrDefault(l => l.Id == listId);
                List<StoredTask> tasks = _shown.Tasks.Where(t => t.CalendarId == listId).ToList();
                CompletedSplit<StoredTask> split = CompletedSection.Split(tasks, t => t.Uid, t => t.ParentUid, t => !t.NeedsDoing, t => t.CompletedUtc);
                foreach ((StoredTask task, int depth) in split.Open) rows.Add(new TaskRowViewModel(task, depth, now, _clock.LocalTimeZone, culture));
                if (split.Completed.Count > 0 || split.Deletable.Count > 0)
                {
                    bool expanded = AppSettings.Current.ExpandedCompletedLists.Contains(listId);
                    _deletableCompleted = split.Deletable;
                    int removed = split.Deletable.Sum(t => 1 + _shown.SubtaskCounts.GetValueOrDefault(t.ItemId));
                    rows.Add(new CompletedHeaderRow(split.Completed.Count(r => r.Depth == 0), removed, expanded, list is { IsReadOnly: false }));
                    if (expanded) foreach ((StoredTask task, int depth) in split.Completed) rows.Add(new TaskRowViewModel(task, depth, now, _clock.LocalTimeZone, culture));
                }
                int openCount = tasks.Count(t => t.IsOpen);
                Heading = list?.Name ?? "Tasks";
                Subheading = $"{openCount} open" + (tasks.Count > openCount ? $", {tasks.Count - openCount} completed" : "")
                    + (list is null ? "" : $" · {list.AccountName}") + (list is { IsReadOnly: true } ? " · read-only" : "");
                EmptyMessage = rows.Count == 0 ? "No tasks in this list." : null;
                CanFillList = rows.Count == 0 && list is { IsReadOnly: false };
                break;
            }
            case TaskView.Smart(var kind):
            {
                IEnumerable<StoredTask> tasks = SmartLists.Order(
                    _shown.Tasks.Where(t => SmartLists.Includes(kind, t.NeedsDoing, Due(t), Start(t), now)),
                    t => Due(t), t => t.Summary);
                int shown = kind is SmartList.Upcoming or SmartList.Started or SmartList.All
                    ? ShowByDate(rows, tasks, now, _clock.LocalTimeZone, culture)
                    : ShowMixed(rows, tasks, now, _clock.LocalTimeZone, culture);
                Heading = kind.ToString();
                Subheading = Phrases.Count(shown, "open task") + kind switch
                {
                    SmartList.Today => " due today or earlier",
                    SmartList.Upcoming => $" due in the next {SmartLists.UpcomingDays} days",
                    SmartList.Overdue => " past due",
                    SmartList.Started => " that have started (or have no start date)",
                    SmartList.All => " in all lists",
                    _ => "",
                };
                EmptyMessage = rows.Count > 0 ? null : kind switch
                {
                    SmartList.Today => "Nothing due today.",
                    SmartList.Upcoming => "Nothing due in the next week.",
                    SmartList.Overdue => "Nothing overdue.",
                    SmartList.Started => "No open tasks have started yet.",
                    _ => "No open tasks.",
                };
                break;
            }
            case TaskView.Category(var name):
            {
                IEnumerable<StoredTask> tasks = SmartLists.Order(
                    _shown.Tasks.Where(t => t.NeedsDoing && t.Categories.Split('\n').Contains(name, StringComparer.OrdinalIgnoreCase)),
                    t => Due(t), t => t.Summary);
                ShowMixed(rows, tasks, now, _clock.LocalTimeZone, culture);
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

    /// <summary>Tasks from any list, each naming its list and, for a subtask, its parent, which may be far away or not there.</summary>
    /// <returns>How many.</returns>
    private int ShowMixed(List<TaskListRow> rows, IEnumerable<StoredTask> tasks, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture)
    {
        int before = rows.Count;
        foreach (StoredTask task in tasks) rows.Add(new TaskRowViewModel(task, 0, now, zone, culture, showList: true, ParentOf(task)?.Summary));
        return rows.Count - before;
    }

    /// <summary>The same, under a heading for each part of the calendar that has any.</summary>
    /// <returns>How many tasks.</returns>
    private int ShowByDate(List<TaskListRow> rows, IEnumerable<StoredTask> tasks, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture)
    {
        int shown = 0;
        foreach (IGrouping<DateGroup, StoredTask> group in tasks.GroupBy(t => DateGroups.Of(Due(t), now)).OrderBy(g => g.Key))
        {
            rows.Add(new DateHeaderRow(group.Key, group.Count()));
            shown += ShowMixed(rows, group, now, zone, culture);
        }
        return shown;
    }

    // ---- Completed section (design: "Completed tasks") ----

    /// <summary>What "Delete completed" removes from the list shown (each with its subtasks, all done).</summary>
    private IReadOnlyList<StoredTask> _deletableCompleted = [];

    /// <summary>Expands or collapses the list's completed section; remembered per list.</summary>
    public async Task ToggleCompletedSectionAsync()
    {
        // The list on screen, not one chosen a moment ago that's still being read.
        if (CurrentView is not TaskView.List(var listId) || !Equals(_rowsView, CurrentView)) return;
        List<long> expanded = AppSettings.Current.ExpandedCompletedLists;
        if (!expanded.Remove(listId)) expanded.Add(listId);
        AppSettings.Current.Save();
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

    /// <summary>A task by UID, for a reminder's buttons: its item, list and title; null if it's gone.</summary>
    public (long ItemId, long ListId, string Title)? FindTask(string uid)
    {
        StoredItem? item = _store.FindItemsByUid(uid).FirstOrDefault(i => i.LocalState != LocalStates.Deleted);
        return item is null || _store.GetTaskDetail(item.Id) is not { } detail
            ? null
            : (item.Id, item.CalendarId, detail.Task?.Summary ?? "(no title)");
    }

    /// <summary>"Complete" on a reminder: like ticking the task (a repeating one moves on), with undo.</summary>
    public async Task<bool> CompleteFromReminderAsync(string uid)
    {
        if (FindTask(uid) is not { } task || _store.GetTaskDetail(task.ItemId) is not { IsEditable: true } detail) return false;
        if (detail.Task is { IsOpen: false }) return true; // already done elsewhere
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(task.ItemId, withSubtasks: true);
        if (!await EditAsync(task.ItemId, "Couldn't complete the task", id => Accounts.CompleteTaskAsync(id), fromList: false)) return false;
        RecordEdit($"Completed “{task.Title}” from its reminder", task.ItemId, before);
        return true;
    }

    /// <summary>
    /// The checkbox: completes an open task (a repeating one moves on to its next date), or
    /// unchecks a completed one, on the same date. For a series another app completed early,
    /// unchecking is what unticking it in Tasks.org does; Repair is the other option.
    /// </summary>
    /// <param name="fromList">Ticked in the task list, which then gets the focus back; not in the pane.</param>
    public async Task ToggleCompletedAsync(TaskRowViewModel row, bool fromList = true)
    {
        ArgumentNullException.ThrowIfNull(row);
        // Completing a repeating task can reopen its subtasks, so they're part of what undo restores.
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(row.ItemId, withSubtasks: true);
        if (row.IsCompleted)
        {
            if (await EditAsync(row.ItemId, "Couldn't uncheck the task", id => Accounts.ReopenTaskAsync(id), fromList))
            {
                RecordEdit($"Unchecked “{row.Title}”", row.ItemId, before);
                RefreshDetail();
            }
            return;
        }

        CompletionOutcome outcome = CompletionOutcome.Completed;
        if (await EditAsync(row.ItemId, "Couldn't complete the task", async id => outcome = await Accounts.CompleteTaskAsync(id), fromList))
        {
            // Where a repeating task went goes in the history and the notice, not a toast (design: "toasts only for major events").
            string? next = outcome == CompletionOutcome.Advanced && _shown.Tasks.FirstOrDefault(t => t.ItemId == row.ItemId) is { } moved
                ? DueText.Describe(moved.Due, moved.DueUtc, _clock.GetLocalNow(), _clock.LocalTimeZone, CultureInfo.CurrentCulture)?.Text
                : null;
            RecordEdit($"Completed “{row.Title}”" + (next is null ? "" : $" (next due {next})"), row.ItemId, before);
            ShowCompletedNotice(History[0].Description);
            RefreshDetail();
        }
    }

    /// <summary>"Complete forever": ends a repeating task, with no next date.</summary>
    public async Task CompleteForeverAsync(TaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(row.ItemId, withSubtasks: false);
        if (!await EditAsync(row.ItemId, "Couldn't complete the task", id => Accounts.CompleteForeverAsync(id))) return;
        RecordEdit($"Completed “{row.Title}” forever", row.ItemId, before);
        ShowCompletedNotice(History[0].Description);
        RefreshDetail();
    }

    // ---- The right-click menu's quick edits ----

    /// <summary>Moves the due date to <paramref name="day"/>, keeping its time (and see <see cref="Reschedule.To"/> for the start).</summary>
    public async Task RescheduleAsync(TaskRowViewModel row, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_shown.Tasks.FirstOrDefault(t => t.ItemId == row.ItemId) is not { } task) return;
        TaskDate? oldStart = TaskDetailViewModel.ToTaskDate(Start(task)), oldDue = TaskDetailViewModel.ToTaskDate(Due(task));
        (TaskDate? start, TaskDate due) = Reschedule.To(oldStart, oldDue, day, row.IsRecurring);
        if (due == oldDue) return;
        string zone = LocalTimes.IanaId(_clock.LocalTimeZone);
        await EditRowAsync(row, $"Changed when “{row.Title}” is due", (raw, now) =>
        {
            string edited = TaskEdits.SetDue(raw, due, zone, now);
            return start == oldStart ? edited : TaskEdits.SetStart(edited, start, zone, now);
        });
    }

    public async Task SetPriorityAsync(TaskRowViewModel row, int level)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (level == row.PriorityLevel) return; // so a PRIORITY:2 from another app isn't rewritten as 1
        await EditRowAsync(row, $"Changed the priority of “{row.Title}”", (raw, now) => TaskEdits.SetPriority(raw, Priority.ToRfc(level), now));
    }

    /// <summary>The lists a task can move to: the others in its account that can be written to.</summary>
    public IReadOnlyList<TaskListViewModel> MoveTargets(TaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        long? current = _shown.Tasks.FirstOrDefault(t => t.ItemId == row.ItemId)?.CalendarId;
        long? account = Lists.FirstOrDefault(l => l.Id == current)?.AccountId;
        return Lists.Where(l => l.AccountId == account && l.Id != current && !l.IsReadOnly).ToList();
    }

    private async Task EditRowAsync(TaskRowViewModel row, string description, Func<string, DateTimeOffset, string> edit)
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(row.ItemId, withSubtasks: false);
        if (!await EditAsync(row.ItemId, "Couldn't save the change", id => Accounts.EditTaskAsync(id, edit))) return;
        RecordEdit(description, row.ItemId, before);
        RefreshDetail();
    }

    // ---- "Completed …", with Undo ----

    /// <summary>"Completed “Pay water bill”", for a few seconds or until the next change; empty otherwise.</summary>
    [ObservableProperty]
    public partial string CompletedNotice { get; set; } = "";

    private DispatcherQueueTimer? _noticeTimer;

    private void ShowCompletedNotice(string text)
    {
        if (_noticeTimer is null)
        {
            _noticeTimer = _ui.CreateTimer();
            _noticeTimer.Interval = TimeSpan.FromSeconds(8);
            _noticeTimer.IsRepeating = false;
            _noticeTimer.OnTick(() => CompletedNotice = "");
        }
        CompletedNotice = text;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    // ---- Undo (design: "Undo") ----

    /// <summary>This session's changes, newest first (behind the undo button in the status bar).</summary>
    public ObservableCollection<UndoEntryViewModel> History { get; } = [];

    private const int MaxHistory = 50;

    /// <summary>The newest change not yet undone: what Undo and Ctrl+Z put back.</summary>
    public UndoEntryViewModel? NextUndo => History.FirstOrDefault(e => !e.IsUndone);

    public bool CanUndo => NextUndo is not null;

    public bool HasHistory => History.Count > 0;

    /// <summary>"Undo: Completed “Pay water bill”", for the button and its tooltip.</summary>
    public string UndoLabel => NextUndo is { } next ? $"Undo: {next.Description}" : "Nothing to undo";

    private void Record(string description, long? itemId, Func<Task> undo)
    {
        History.Insert(0, new UndoEntryViewModel(description, _clock.GetLocalNow(), itemId, undo));
        while (History.Count > MaxHistory) History.RemoveAt(History.Count - 1);
        CompletedNotice = ""; // its Undo would now undo this change instead
        OnUndoChanged();
    }

    private void RecordEdit(string description, long itemId, IReadOnlyList<ItemSnapshot> before) =>
        Record(description, itemId, () => Accounts.RestoreEditsAsync(before));

    private void OnUndoChanged()
    {
        OnPropertyChanged(nameof(NextUndo));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(UndoLabel));
    }

    /// <summary>Undoes the newest change not yet undone (Ctrl+Z, or the history's Undo button).</summary>
    public async Task UndoAsync()
    {
        if (NextUndo is not { } entry) return;
        CompletedNotice = "";
        try
        {
            await entry.Undo();
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            LogEditFailure(entry.ItemId ?? 0, ex);
            if (_detached) return;
            ShowStatus(InfoBarSeverity.Error, "Couldn't undo that", ex.Message);
            return;
        }
        entry.IsUndone = true;
        OnUndoChanged();
        if (_detached) return;
        _scheduler.Request(SyncTrigger.LocalChange);
        await LoadAsync();
        if (_detached) return;
        if (Detail is { } pane) // show the pane's task as it is now (or close it, if it's gone)
        {
            long id = pane.ItemId;
            Detail = null;
            OpenDetail(id);
        }
    }

    // ---- Agent activity (design: "Huginn", safety rules) ----

    /// <summary>The feed's entries, newest first; loaded when it opens.</summary>
    public ObservableCollection<AgentActivityRowViewModel> AgentActivity { get; } = [];

    /// <summary>Agent changes not seen in the feed yet (the status bar's badge).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnseenAgentActivity))]
    public partial int UnseenAgentActivity { get; set; }

    public bool HasUnseenAgentActivity => UnseenAgentActivity > 0;

    /// <summary>An agent has changed something (ever): the status bar shows the feed's button.</summary>
    [ObservableProperty]
    public partial bool HasAgentActivity { get; set; }

    /// <summary>
    /// An agent changed tasks (on the UI thread, after the write): show it, as after a sync, and
    /// send it soon.
    /// </summary>
    public void OnAgentChanged() => ShowAgentChangeAsync().Forget();

    private async Task ShowAgentChangeAsync()
    {
        if (_detached) return;
        _scheduler.Request(SyncTrigger.LocalChange);
        await LoadAsync(); // also updates the feed's badge
        if (_detached) return;
        RefreshDetail();
        if (_agentActivityOpen) await OpenAgentActivityAsync(); // showing it: it's seen
    }

    private bool _agentActivityOpen;

    public void CloseAgentActivity() => _agentActivityOpen = false;

    /// <summary>The feed opened: show its entries, and count them as seen.</summary>
    public async Task OpenAgentActivityAsync()
    {
        _agentActivityOpen = true;
        LoadAgentActivity();
        if (UnseenAgentActivity == 0) return;
        UnseenAgentActivity = 0;
        await Accounts.MarkAgentActivitySeenAsync();
        if (_detached) return;
        // A read from before they were marked would bring the badge back: drop one still under
        // way, and clear what one that just finished set.
        _asked++;
        UnseenAgentActivity = 0;
    }

    private void LoadAgentActivity()
    {
        DateTimeOffset now = _clock.GetLocalNow();
        List<AgentActivityRowViewModel> rows = _store.GetAgentActivity().Select(e => new AgentActivityRowViewModel(e, now, CultureInfo.CurrentCulture)).ToList();
        AgentActivity.Clear();
        foreach (AgentActivityRowViewModel row in rows) AgentActivity.Add(row);
    }

    /// <summary>An entry's Undo: refused (with the reason shown) if a task it touched changed since.</summary>
    public async Task UndoAgentActivityAsync(AgentActivityRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        try
        {
            await Accounts.UndoAgentActivityAsync(row.Id);
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            LogEditFailure(0, ex);
            if (_detached) return;
            ShowStatus(ex is InvalidOperationException ? InfoBarSeverity.Warning : InfoBarSeverity.Error, "Couldn't undo that", ex.Message);
            return;
        }
        row.IsUndone = true;
        if (_detached) return;
        _scheduler.Request(SyncTrigger.LocalChange);
        await LoadAsync();
        if (!_detached) RefreshDetail();
    }

    // ---- Quick add (design: "Quick add syntax") ----

    /// <summary>What's typed in the quick add box.</summary>
    [ObservableProperty]
    public partial string QuickAddText { get; set; } = "";

    /// <summary>What Norn understood, and where the task will go: "Due Fri, Dec 4 · %Errands → Inbox".</summary>
    [ObservableProperty]
    public partial string QuickAddPreview { get; set; } = "";

    /// <summary>There's a list to add to (some account has a writable list).</summary>
    public bool CanQuickAdd => Lists.Any(l => !l.IsReadOnly);

    partial void OnQuickAddTextChanged(string value) => QuickAddPreview = PreviewFor(value);

    private string PreviewFor(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        (QuickAddResult fields, TaskListViewModel? list) = ResolveQuickAdd(text);
        string understood = QuickAdd.Describe(fields, Today, CultureInfo.CurrentCulture);
        string target = list is null ? "No list to add to" : $"→ {list.Name}";
        return understood.Length == 0 ? target : $"{understood}  {target}";
    }

    /// <summary>The time now, on this computer's clock.</summary>
    public DateTimeOffset Now => _clock.GetLocalNow();

    private DateOnly Today => DateOnly.FromDateTime(Now.DateTime);

    /// <summary>
    /// Parses quick add text and picks its list: the one named with #List, else the list being
    /// viewed, else the default one from Settings, else the first writable one. In Today, a task with no date is due today; in a
    /// category's view, it gets that category.
    /// </summary>
    private (QuickAddResult Fields, TaskListViewModel? List) ResolveQuickAdd(string text)
    {
        List<TaskListViewModel> writable = Lists.Where(l => !l.IsReadOnly).ToList();
        QuickAddResult fields = QuickAdd.Parse(text, Today, writable.Select(l => l.Name).Distinct(StringComparer.Ordinal).ToList());

        if (fields.Due is null && CurrentView is TaskView.Smart(SmartList.Today))
            fields = fields with { Due = new TaskDate(Today) }; // a repeating task always has a date already
        if (CurrentView is TaskView.Category(var category) && !fields.Categories.Contains(category, StringComparer.OrdinalIgnoreCase))
            fields = fields with { Categories = (string[])[.. fields.Categories, category] };

        TaskListViewModel? list = fields.List is { } named ? writable.FirstOrDefault(l => l.Name.Equals(named, StringComparison.OrdinalIgnoreCase))
            : CurrentView is TaskView.List(var id) ? writable.FirstOrDefault(l => l.Id == id)
            : null;
        return (fields, list ?? writable.FirstOrDefault(l => l.Id == AppSettings.Current.DefaultListId) ?? writable.FirstOrDefault());
    }

    /// <summary>Enter in the quick add box: adds the task, clears the box, and asks for a sync soon.</summary>
    public async Task QuickAddAsync()
    {
        string text = QuickAddText;
        if (string.IsNullOrWhiteSpace(text)) return;
        (QuickAddResult fields, TaskListViewModel? list) = ResolveQuickAdd(text);
        if (list is null || fields.Title.Length == 0)
        {
            QuickAddPreview = list is null ? "No list to add to" : "Add a title as well";
            return;
        }

        string? uid = null;
        if (await EditAsync(0, "Couldn't add the task", async _ => uid = await Accounts.AddTaskAsync(list.Id, fields, LocalTimes.IanaId(_clock.LocalTimeZone)), fromList: false))
        {
            QuickAddText = ""; // only once it's saved, so a failure doesn't lose what was typed
            if (uid is { } added) Record($"Added “{fields.Title}” to {list.Name}", null, () => Accounts.DeleteByUidAsync(added));
        }
    }

    /// <summary>The detail pane's task, or null when the pane is closed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    public partial TaskDetailViewModel? Detail { get; set; }

    public bool HasDetail => Detail is not null;

    /// <summary>Opens the detail pane on a task (reading it fresh from the store).</summary>
    public void OpenDetail(long itemId)
    {
        if (Detail?.ItemId == itemId) return;
        if (_store.GetTaskDetail(itemId) is not { } detail)
        {
            Detail = null;
            return;
        }
        TaskDetailViewModel pane = new(detail, SaveFieldAsync, CultureInfo.CurrentCulture, _clock);
        pane.SetConflicts(_store.GetConflictCopy(itemId), _store.GetConflict(itemId), detail.RawIcs, CultureInfo.CurrentCulture);
        pane.SourceIcs = detail.RawIcs;
        pane.SetMoveTargets(Lists.Where(l => l.AccountId == detail.AccountId && (!l.IsReadOnly || l.Id == detail.CalendarId)).ToList(), detail.CalendarId);
        Detail = pane;
    }

    public void CloseDetail() => Detail = null;

    // ---- Settings ----

    /// <summary>The settings page, while it's showing (null otherwise).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsOpen))]
    public partial SettingsViewModel? Settings { get; set; }

    public bool IsSettingsOpen => Settings is not null;

    public void OpenSettings()
    {
        Detail = null;
        Settings = new SettingsViewModel(_store, _scheduler, AppSettings.Current, _huginn);
        Settings.SidebarChanged += (_, _) => ListsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CloseSettings() => Settings = null;

    /// <summary>"Rebuild from server": the account's local copy is dropped and downloaded afresh.</summary>
    public async Task RebuildAccountAsync(long accountId, string name)
    {
        IsSyncing = true;
        SyncStatusText = "Rebuilding from the server…";
        try
        {
            SyncSummary summary = await Accounts.RebuildAccountAsync(accountId);
            if (_detached) return;
            ReportSync(summary, error: null, _clock.GetLocalNow());
            await LoadAsync();
            if (summary.Succeeded && !_detached) ShowStatus(InfoBarSeverity.Success, "Rebuilt from the server", $"{name} was downloaded afresh.");
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            LogEditFailure(0, ex);
            if (_detached) return;
            ShowStatus(InfoBarSeverity.Error, $"Couldn't rebuild {name}", ex.Message);
            await LoadAsync();
        }
        finally
        {
            if (!_detached) IsSyncing = false;
        }
    }

    /// <summary>Removes an account, its lists and tasks from Norn, and its saved password.</summary>
    public async Task RemoveAccountAsync(long accountId, string name)
    {
        try
        {
            await Accounts.RemoveAccountAsync(accountId);
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            LogEditFailure(0, ex);
            if (_detached) return;
            ShowStatus(InfoBarSeverity.Error, $"Couldn't remove {name}", ex.Message);
            return;
        }
        if (_detached) return;
        ShowSignInProblems((long[])[accountId], (SignInProblem[])[]);
        CurrentView = null;
        await LoadAsync();
        if (_detached) return;
        ShowStatus(InfoBarSeverity.Informational, "Account removed", $"{name} was removed from Norn. Nothing on the server was changed.");
    }

    /// <summary>An account's details were changed: show its new name, and sync with the new sign-in.</summary>
    public void OnAccountEdited(string name)
    {
        if (_detached) return;
        ShowStatus(InfoBarSeverity.Success, "Account updated", $"{name} was saved.");
        _scheduler.Request(SyncTrigger.LocalChange);
        LoadAsync().Forget();
    }

    /// <summary>Pending changes an account has (for the rebuild and remove confirmations).</summary>
    public int CountPendingChanges(long accountId) => _store.CountPendingChanges(accountId);

    // ---- Delete and move ----

    /// <summary>Every category in use, for the detail pane's category picker.</summary>
    public IReadOnlyList<string> AllCategoryNames() => _store.GetCategoryNames();

    /// <summary>How many subtasks go along with a delete or move (for the confirmation).</summary>
    public int CountSubtasks(long itemId) => _store.CountSubtasks(itemId);

    /// <summary>Deletes a task and its subtasks; the pane closes if it was showing one of them.</summary>
    public async Task DeleteTaskAsync(long itemId, string title)
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(itemId, withSubtasks: true);
        if (await EditAsync(itemId, "Couldn't delete the task", id => Accounts.DeleteTaskAsync(id), fromList: true))
        {
            if (Detail is { } pane && _store.GetTaskDetail(pane.ItemId) is null) Detail = null;
            Record($"Deleted “{title}”" + (before.Count > 1 ? $" and {before.Count - 1} subtask(s)" : ""), itemId,
                () => Accounts.RestoreDeletedAsync(before));
        }
    }

    /// <summary>Moves a task (and its subtasks) to another list of the same account.</summary>
    public async Task MoveTaskAsync(long itemId, string title, long targetListId, bool fromList = true)
    {
        TaskListViewModel? target = Lists.FirstOrDefault(l => l.Id == targetListId);
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(itemId, withSubtasks: true);
        if (await EditAsync(itemId, "Couldn't move the task", id => Accounts.MoveTaskAsync(id, targetListId), fromList))
        {
            if (Detail?.ItemId == itemId)
            {
                Detail = null;
                OpenDetail(itemId);
            }
            Record($"Moved “{title}” to {target?.Name ?? "another list"}", itemId, () => Accounts.UndoMoveAsync(before));
        }
    }

    // ---- Resolving conflicts (from the detail pane) ----

    /// <summary>"Use mine": the values a merge gave to the server go back to the local ones.</summary>
    public Task ApplyConflictCopyAsync() => ResolveAsync(id => Accounts.ApplyConflictCopyAsync(id));

    /// <summary>"Keep the server's": the merged version stands; the kept local values are dropped.</summary>
    public Task DiscardConflictCopyAsync() => ResolveAsync(id => Accounts.DiscardConflictCopyAsync(id));

    /// <summary>A conflict that couldn't be merged: push the local change anyway, or take the server's version.</summary>
    public Task ResolveConflictAsync(bool keepMine) => ResolveAsync(id => Accounts.ResolveConflictAsync(id, keepMine));

    private async Task ResolveAsync(Func<long, Task> resolve)
    {
        if (Detail is not { } pane) return;
        long itemId = pane.ItemId;
        if (await EditAsync(itemId, "Couldn't resolve the conflict", resolve, fromList: false))
        {
            // The task changed (or is gone): show it as it is now.
            Detail = null;
            OpenDetail(itemId);
        }
    }

    private async Task<bool> SaveFieldAsync(long itemId, Func<string, DateTimeOffset, string> edit)
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(itemId, withSubtasks: false);
        string title = Detail?.ItemId == itemId ? Detail.Title : "a task";
        bool saved = await EditAsync(itemId, "Couldn't save the change", async id =>
        {
            await Accounts.EditTaskAsync(id, edit);
            // The pane's own change isn't news: remember the text it now shows, before a refresh
            // could take it for someone else's and rebuild the pane under the user.
            if (!_detached && Detail is { } pane && pane.ItemId == id && _store.GetTaskDetail(id) is { } now) pane.SourceIcs = now.RawIcs;
        }, fromList: false);
        if (saved) RecordEdit($"Edited “{title}”", itemId, before);
        return saved;
    }

    /// <summary>
    /// Rebuilds the pane if its task changed outside it (a sync's merge or conflict, another device's
    /// edit, a change made in the list), so it never shows a stale version.
    /// </summary>
    private void RefreshDetail()
    {
        if (Detail is not { } pane) return;
        TaskDetail? current = _store.GetTaskDetail(pane.ItemId);
        if (current is null || current.RawIcs != pane.SourceIcs || current.LocalState == LocalStates.Conflict != pane.HasBlockedConflict
            || (_store.GetConflictCopy(pane.ItemId) is not null) != pane.HasConflictCopy)
        {
            Detail = null;
            if (current is not null) OpenDetail(pane.ItemId);
        }
    }

    /// <summary>"Repair": a series another app completed early reopens at its next date.</summary>
    public async Task RepairEarlyCompletionAsync(TaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(row.ItemId, withSubtasks: true);
        if (await EditAsync(row.ItemId, "Couldn't repair the task", id => Accounts.RepairEarlyCompletionAsync(id)))
            RecordEdit($"Repaired “{row.Title}”", row.ItemId, before);
    }

    /// <summary>"Ended on purpose": the series stays completed and stops being flagged.</summary>
    public async Task ConfirmSeriesEndedAsync(TaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(row.ItemId, withSubtasks: false);
        if (await EditAsync(row.ItemId, "Couldn't update the task", id => Accounts.ConfirmSeriesEndedAsync(id)))
            RecordEdit($"Marked “{row.Title}” as ended on purpose", row.ItemId, before);
    }

    /// <summary>Saves a local edit, shows it, and asks for a sync soon (debounced) to send it.</summary>
    /// <returns>True once it's saved and shown; false if it failed, or the window has closed (there's nothing left to update).</returns>
    private async Task<bool> EditAsync(long itemId, string failureTitle, Func<long, Task> edit, bool fromList = true)
    {
        try
        {
            await edit(itemId);
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            // Refresh anyway, so a checkbox the click toggled (and disabled while saving) shows
            // the real state again.
            LogEditFailure(itemId, ex);
            if (_detached) return false;
            ShowStatus(InfoBarSeverity.Error, failureTitle, ex.Message);
            _rowsView = null; // replace every row: the checkbox's own would look unchanged, and be left alone
            await LoadAsync();
            return false;
        }
        if (_detached) return false;
        _scheduler.Request(SyncTrigger.LocalChange);
        await LoadAsync(); // rebuilds the sidebar counts, which re-shows the current view
        if (_detached) return false;
        if (fromList) Edited?.Invoke(this, itemId); // from the pane, focus stays where the user moved it
        return true;
    }

    /// <summary>
    /// A failed change the user is told about, with the reason: a refusal (a read-only list, a
    /// conflict, text that can't be edited), the database busy or the disk full, or Credential
    /// Manager refusing. Anything else is unexpected, and goes to <see cref="UiErrors"/>.
    /// </summary>
    private static bool IsEditFailure(Exception ex) =>
        ex is InvalidOperationException or FormatException or DbException or IOException or CredentialStoreException;

    /// <summary>A refusal is logged by its message; storage trouble with its stack, to diagnose.</summary>
    private static void LogEditFailure(long itemId, Exception ex)
    {
        if (ex is InvalidOperationException or FormatException) AppLog.For("Norn.Edits").EditFailed(itemId, ex.Message);
        else AppLog.For("Norn.Edits").EditFailedUnexpectedly(itemId, ex);
    }

    private TaskMoment? Due(StoredTask task) => task.DueAt(_clock.LocalTimeZone);

    private TaskMoment? Start(StoredTask task) => task.StartAt(_clock.LocalTimeZone);

    /// <summary>A new account was added (and synced once): show it.</summary>
    public void OnAccountAdded(SyncSummary firstSync)
    {
        ArgumentNullException.ThrowIfNull(firstSync);
        ShowNewAccountAsync(firstSync).Forget();
    }

    private async Task ShowNewAccountAsync(SyncSummary firstSync)
    {
        if (_detached) return;
        CurrentView = null;
        ReportSync(firstSync, error: null, _clock.GetLocalNow());
        await LoadAsync();
        if (firstSync.Succeeded && !_detached) ShowStatus(InfoBarSeverity.Success, "Account added", $"{Lists.Count} task list(s) synced.");
    }

    /// <summary>Sync now: waits behind a sync already running, then runs a fresh one.</summary>
    [RelayCommand]
    private async Task SyncAsync() => await _scheduler.SyncNowAsync();

    private async Task OnSyncCompletedAsync(SyncRun<SyncSummary> run)
    {
        IsSyncing = false;
        // Before the reload: the next sync may start during it, and has its own status to show.
        ReportSync(run.Result, run.Error, run.Finished.ToLocalTime());

        // Reload only when something changed, so the list doesn't jump under the user every
        // 15 minutes. Startup and manual syncs may also have found new or renamed lists.
        bool manual = run.Trigger == SyncTrigger.Manual;
        bool reload = manual || run.Trigger == SyncTrigger.Startup || run.Result is not { Changes: 0 };
        if (!reload)
        {
            ShowPendingChanges(_store.GetOutbox().Count);
            return;
        }
        await LoadAsync();
        if (!_detached) RefreshDetail();
    }

    // ---- Status bar ----

    /// <summary>"Synced at 1:06 AM", "Syncing…", "Sync didn't finish · last synced 1:06 AM", "Offline…".</summary>
    [ObservableProperty]
    public partial string SyncStatusText { get; set; } = "";

    /// <summary>Tooltip for the sync item: what clicking it does.</summary>
    [ObservableProperty]
    public partial string SyncStatusTip { get; set; } = "Sync now";

    [ObservableProperty]
    public partial string SyncStatusGlyph { get; set; } = ""; // CheckMark

    [ObservableProperty]
    public partial Brush SyncStatusBrush { get; set; } = Resource("TextFillColorSecondaryBrush");

    /// <summary>The last sync failed; <see cref="SyncErrors"/> says why (the status bar's flyout).</summary>
    [ObservableProperty]
    public partial bool HasSyncError { get; set; }

    public ObservableCollection<string> SyncErrors { get; } = [];

    /// <summary>Accounts whose sign-in the user has to fix: the bars above the task list.</summary>
    public ObservableCollection<SignInProblem> SignInProblems { get; } = [];

    /// <summary>What a sync found replaces what was known of the accounts it was for (one, after adding or rebuilding it).</summary>
    private void ShowSignInProblems(IReadOnlyList<long> accountIds, IReadOnlyList<SignInProblem> found)
    {
        List<SignInProblem> now = SignInProblems.Where(p => !accountIds.Contains(p.AccountId)).Concat(found).ToList();
        if (now.SequenceEqual(SignInProblems)) return; // nothing redraws, or loses focus, on every sync
        SignInProblems.Clear();
        foreach (SignInProblem problem in now) SignInProblems.Add(problem);
    }

    /// <summary>An account as the edit dialog wants it; null if it's gone.</summary>
    public AccountRowViewModel? FindAccount(long accountId) =>
        _store.GetAccounts().FirstOrDefault(a => a.Id == accountId) is { } account
            ? new AccountRowViewModel(account, Lists.Count(l => l.AccountId == accountId), CountPendingChanges(accountId))
            : null;

    /// <summary>"2 changes not synced"; empty when everything is on the server.</summary>
    [ObservableProperty]
    public partial string PendingChangesText { get; set; } = "";

    private DateTimeOffset? _lastSynced;

    private void ReportSync(SyncSummary? summary, Exception? error, DateTimeOffset finished)
    {
        SyncErrors.Clear();
        if (error is not null) SyncErrors.Add(error.Message);
        if (summary is not null)
        {
            foreach (string message in summary.Errors) SyncErrors.Add(message);
            ShowSignInProblems(summary.AccountIds, summary.SignIn);
            if (SyncErrors.Count == 0 && !summary.Succeeded)
                SyncErrors.Add("Some changes didn't upload. They'll be retried on the next sync.");
        }

        HasSyncError = SyncErrors.Count > 0;
        if (HasSyncError)
        {
            SyncStatusText = "Sync didn't finish" + (_lastSynced is { } last ? $" · last synced {Phrases.Time(last)}" : "");
            SyncStatusTip = "Show what went wrong";
            SyncStatusGlyph = ""; // Error
            SyncStatusBrush = Resource("SystemFillColorCriticalBrush");
        }
        else
        {
            _lastSynced = finished;
            SyncStatusText = $"Synced at {Phrases.Time(finished)}";
            SyncStatusTip = "Sync now (push local changes, then pull)";
            SyncStatusGlyph = "";
            SyncStatusBrush = Resource("TextFillColorSecondaryBrush");
        }

        // Conflicts get a toast (warnings stay until closed), not just the status bar.
        if (summary is { Conflicts: > 0 })
        {
            ShowStatus(InfoBarSeverity.Warning, "Conflicts need a decision",
                $"{Phrases.Count(summary.Conflicts, "task")} couldn't be merged with the server's version (for example, deleted there). Open each one to choose.");
        }
        if (summary is { KeptAside: > 0 })
        {
            ShowStatus(InfoBarSeverity.Warning, "Changed here and on the server",
                $"{Phrases.Count(summary.KeptAside, "task")} had the same field changed on both sides. The server's values are used; yours are kept on the task, to use instead.");
        }
    }

    private void ShowPendingChanges(int pending) => PendingChangesText = Phrases.NotSynced(pending);

    // ---- Notifications (toasts, and the bell's list) ----

    /// <summary>How many toasts show at once; older ones leave the corner but stay behind the bell.</summary>
    private const int MaxToasts = 5;

    /// <summary>The toasts in the window's corner, oldest first (the newest is at the bottom).</summary>
    public ObservableCollection<NotificationViewModel> Toasts { get; } = [];

    /// <summary>Every notice this session, newest first (behind the bell in the status bar).</summary>
    public ObservableCollection<NotificationViewModel> Notifications { get; } = [];

    /// <summary>Notices since the bell's list was last opened.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread))]
    public partial int UnreadCount { get; set; }

    public bool HasUnread => UnreadCount > 0;

    public bool HasNotifications => Notifications.Count > 0;

    /// <summary>Shows a toast, and keeps the notice in the session's list.</summary>
    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        NotificationViewModel notice = new(severity, title, message, _clock.GetLocalNow());
        Notifications.Insert(0, notice);
        UnreadCount++;
        OnPropertyChanged(nameof(HasNotifications));

        Toasts.Add(notice);
        while (Toasts.Count > MaxToasts) Toasts.RemoveAt(0);
        if (!notice.StaysUntilClosed)
        {
            DispatcherQueueTimer timer = _ui.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(6);
            timer.IsRepeating = false;
            timer.OnTick(() =>
            {
                timer.Stop();
                DismissToast(notice);
            });
            timer.Start();
        }
    }

    public void DismissToast(NotificationViewModel notice) => Toasts.Remove(notice);

    /// <summary>The bell's list was opened: everything in it has been seen.</summary>
    public void MarkNotificationsRead() => UnreadCount = 0;

    public void ClearNotifications()
    {
        Notifications.Clear();
        Toasts.Clear();
        UnreadCount = 0;
        OnPropertyChanged(nameof(HasNotifications));
    }

    private static Brush Resource(string key) =>
        (Brush)Application.Current.Resources[key];
}
