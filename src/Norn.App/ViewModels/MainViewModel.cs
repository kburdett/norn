using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.App.Services;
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
    private readonly AppSettings _settings;
    private readonly Func<SettingsViewModel> _openSettings;
    private readonly IUiThread _ui;
    private readonly EventHandler<SyncTrigger> _onStarted;
    private readonly EventHandler<SyncRun<SyncSummary>> _onCompleted;
    private readonly EventHandler _onWaitingForNetwork;
    private readonly EventHandler<Exception> _onError;
    private bool _detached;

    /// <param name="store">The UI thread's connection.</param>
    /// <param name="reader">Reads off the UI thread; this closes it when it's detached.</param>
    /// <param name="openSettings">Makes the settings page's view model, each time the page opens.</param>
    public MainViewModel(
        PimStore store, StoreReader reader, AccountsService accounts, SyncScheduler<SyncSummary> scheduler,
        AppSettings settings, IUiThread ui, TimeProvider clock, Func<SettingsViewModel> openSettings)
    {
        _store = store;
        Accounts = accounts;
        _scheduler = scheduler;
        _clock = clock;
        _reader = reader;
        _settings = settings;
        _openSettings = openSettings;
        _ui = ui;

        // The scheduler raises these on the thread pool; the UI is updated on its own thread.
        // An update can already be queued when the window closes, so each checks _detached first.
        _onStarted = (_, _) => OnUi(() =>
        {
            IsSyncing = true;
            _isSynced = false;
            SyncStatusText = "Syncing…";
        });
        _onCompleted = (_, run) => OnUi(() => OnSyncCompletedAsync(run).Forget());
        _onWaitingForNetwork = (_, _) => OnUi(() =>
        {
            _isSynced = false;
            SyncStatusText = "Offline · will sync when you're back online";
            SyncStatusGlyph = ""; // NetworkOffline
        });
        // Something failed that nothing expected (UiErrors): say so, rather than nothing happening.
        _onError = (_, _) => OnUi(() => ShowStatus(NoticeSeverity.Error, "Something went wrong",
            "Norn kept running, but that last action may not have finished. The details are in the log (Settings, Open log folder)."));
        scheduler.Started += _onStarted;
        scheduler.Completed += _onCompleted;
        scheduler.WaitingForNetwork += _onWaitingForNetwork;
        UiErrors.Reported += _onError;

        _lastMinute = _clock.GetLocalNow();
        _lastZone = _clock.LocalTimeZone;
        _minute = _ui.CreateTimer(OnMinute);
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
        _minute.Cancel();
        _noticeTimer?.Cancel();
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

    private readonly IUiTimer _minute;
    private DateTimeOffset _lastMinute;
    private TimeZoneInfo _lastZone;

    private void WaitForNextMinute() => _minute.Start(TimeSpan.FromSeconds(60 - _clock.GetLocalNow().Second));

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
        if (moved) RenewDetail(); // its times are in the old zone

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
            CanSort = false;
            ManagedList = null;
            Tasks.Clear();
            Heading = HasAccounts ? "Norn" : "Welcome to Norn";
            Subheading = "";
            EmptyMessage = HasAccounts
                ? "There are no task lists yet. To add one, open Settings and choose + on your account."
                : "Norn keeps your tasks from Nextcloud, or any CalDAV server, on this PC. "
                    + "View and change them here, even offline, and they sync both ways. "
                    + "Add an account to start.";
        }
        // The list shown may be gone from the server.
        CurrentView = StillThere(CurrentView);
        _viewBeforeSearch = StillThere(_viewBeforeSearch);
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

    /// <summary>The view, or Today if it's of a list Norn no longer has.</summary>
    private TaskView? StillThere(TaskView? view) =>
        view is TaskView.List(var id) && Lists.All(l => l.Id != id) ? new TaskView.Smart(SmartList.Today) : view;

    // ---- Settings ----

    /// <summary>The settings page, while it's showing (null otherwise).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsOpen))]
    public partial SettingsViewModel? Settings { get; set; }

    public bool IsSettingsOpen => Settings is not null;

    public void OpenSettings()
    {
        Detail = null;
        Settings = _openSettings();
        Settings.SidebarChanged += (_, _) => ListsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CloseSettings() => Settings = null;

    /// <summary>"Rebuild from server": the account's local copy is dropped and downloaded afresh.</summary>
    public async Task RebuildAccountAsync(long accountId, string name)
    {
        IsSyncing = true;
        _isSynced = false;
        SyncStatusText = "Rebuilding from the server…";
        try
        {
            SyncSummary summary = await Accounts.RebuildAccountAsync(accountId);
            if (_detached) return;
            ReportSync(summary, error: null, _clock.GetLocalNow());
            await LoadAsync();
            if (summary.Succeeded && !_detached) ShowStatus(NoticeSeverity.Success, "Rebuilt from the server", $"{name} was downloaded afresh.");
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            LogEditFailure(0, ex);
            if (_detached) return;
            ShowStatus(NoticeSeverity.Error, $"Couldn't rebuild {name}", ex.Message);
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
        bool isPasswordGone;
        try
        {
            isPasswordGone = await Accounts.RemoveAccountAsync(accountId);
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            LogEditFailure(0, ex);
            if (_detached) return;
            ShowStatus(NoticeSeverity.Error, $"Couldn't remove {name}", ex.Message);
            return;
        }
        if (_detached) return;
        ShowSignInProblems((long[])[accountId], (SignInProblem[])[]);
        CurrentView = null;
        await LoadAsync();
        if (_detached) return;
        if (isPasswordGone)
        {
            ShowStatus(NoticeSeverity.Informational, "Account removed", $"{name} was removed from Norn. Nothing on the server was changed.");
            return;
        }
        ShowStatus(NoticeSeverity.Warning, "Account removed, but not its password",
            $"{name} was removed from Norn, but Windows couldn't delete its saved password. You can delete it in Credential Manager, under Web Credentials.");
    }

    /// <summary>An account's details were changed: show its new name, and sync with the new sign-in.</summary>
    public void OnAccountEdited(string name)
    {
        if (_detached) return;
        ShowStatus(NoticeSeverity.Success, "Account updated", $"{name} was saved.");
        _scheduler.Request(SyncTrigger.LocalChange);
        LoadAsync().Forget();
    }

    /// <summary>Pending changes an account has (for the rebuild and remove confirmations).</summary>
    public int CountPendingChanges(long accountId) => _store.CountPendingChanges(accountId);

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
        if (firstSync.Succeeded && !_detached) ShowStatus(NoticeSeverity.Success, "Account added", $"{Lists.Count} task list(s) synced.");
    }
}
