using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Norn.App.Services;
using Norn.Core.Tasks;
using Norn.Data;
using Norn.Sync;

namespace Norn.App.ViewModels;

/// <summary>
/// The main window: the task lists in the sidebar, the selected list's tasks, and sync status.
/// Reads through the UI's own store connection; every write goes through the accounts service.
/// Every sync, background or manual, goes through the scheduler.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly PimStore _store;
    private readonly SyncScheduler<SyncSummary> _scheduler;
    private readonly TimeProvider _clock;
    private readonly DispatcherQueue _ui;
    private readonly EventHandler<SyncTrigger> _onStarted;
    private readonly EventHandler<SyncRun<SyncSummary>> _onCompleted;
    private readonly EventHandler _onWaitingForNetwork;
    private TaskListViewModel? _shown;
    private bool _statusFromBackgroundError;
    private bool _detached;

    public MainViewModel(PimStore store, AccountsService accounts, SyncScheduler<SyncSummary> scheduler, TimeProvider clock)
    {
        _store = store;
        Accounts = accounts;
        _scheduler = scheduler;
        _clock = clock;
        _ui = DispatcherQueue.GetForCurrentThread();

        // The scheduler raises these on the thread pool; the UI is updated on its own thread.
        // An update can already be queued when the window closes, so each checks _detached first.
        _onStarted = (_, _) => OnUi(() =>
        {
            IsSyncing = true;
            LastSyncText = "Syncing…";
        });
        _onCompleted = (_, run) => OnUi(() => OnSyncCompleted(run));
        _onWaitingForNetwork = (_, _) => OnUi(() => LastSyncText = "Offline. Will sync when you're back online.");
        scheduler.Started += _onStarted;
        scheduler.Completed += _onCompleted;
        scheduler.WaitingForNetwork += _onWaitingForNetwork;
    }

    /// <summary>
    /// Stops listening to the scheduler, and ignores any update already queued. Call when the
    /// window closes, before disposing the store: a sync finishing at that moment must not touch it.
    /// </summary>
    public void Detach()
    {
        _detached = true;
        _scheduler.Started -= _onStarted;
        _scheduler.Completed -= _onCompleted;
        _scheduler.WaitingForNetwork -= _onWaitingForNetwork;
    }

    private void OnUi(Action action) => _ui.TryEnqueue(() =>
    {
        if (!_detached) action();
    });

    /// <summary>Raised after <see cref="Lists"/> is reloaded, so the sidebar can be rebuilt.</summary>
    public event EventHandler? ListsChanged;

    /// <summary>Every task list, grouped by account (the order the sidebar shows them in).</summary>
    public ObservableCollection<TaskListViewModel> Lists { get; } = [];

    /// <summary>The selected list's tasks, subtasks under their parents.</summary>
    public ObservableCollection<TaskRowViewModel> Tasks { get; } = [];

    public AccountsService Accounts { get; }

    [ObservableProperty]
    public partial string Heading { get; set; } = "Norn";

    [ObservableProperty]
    public partial string Subheading { get; set; } = "";

    /// <summary>Shown instead of the list when there's nothing to show.</summary>
    [ObservableProperty]
    public partial string? EmptyMessage { get; set; }

    [ObservableProperty]
    public partial bool HasAccounts { get; set; }

    [ObservableProperty]
    public partial bool IsSyncing { get; set; }

    /// <summary>A quiet line under the Sync button: "Synced 2:15 PM", "Syncing…", "Offline…".</summary>
    [ObservableProperty]
    public partial string LastSyncText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsStatusOpen { get; set; }

    [ObservableProperty]
    public partial string StatusTitle { get; set; } = "";

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "";

    [ObservableProperty]
    public partial InfoBarSeverity StatusSeverity { get; set; }

    /// <summary>The list to show after a reload; the window reselects it in the sidebar.</summary>
    public long? SelectedListId => _shown?.Id;

    public void Load()
    {
        Lists.Clear();
        foreach (var list in _store.GetTaskLists()) Lists.Add(new TaskListViewModel(list));
        HasAccounts = _store.GetAccounts().Count > 0;
        if (Lists.Count == 0)
        {
            _shown = null;
            Tasks.Clear();
            Heading = "Norn";
            Subheading = "";
            EmptyMessage = HasAccounts
                ? "This account has no task lists yet."
                : "No accounts yet. Add a CalDAV account, such as Nextcloud, to see your tasks.";
        }
        ListsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Show(TaskListViewModel list)
    {
        ArgumentNullException.ThrowIfNull(list);
        _shown = list;
        var now = _clock.GetLocalNow();
        var tasks = _store.GetTasks(list.Id);

        Tasks.Clear();
        foreach (var (task, depth) in TaskTree.Flatten(tasks, t => t.Uid, t => t.ParentUid))
            Tasks.Add(new TaskRowViewModel(task, depth, now, CultureInfo.CurrentCulture));

        Heading = list.Name;
        var open = tasks.Count(t => t.Status is not ("COMPLETED" or "CANCELLED"));
        Subheading = $"{open} open" + (tasks.Count > open ? $", {tasks.Count - open} completed" : "") + $" · {list.AccountName}";
        EmptyMessage = Tasks.Count == 0 ? "No tasks in this list." : null;
    }

    /// <summary>A new account was added (and synced once): show it.</summary>
    public void OnAccountAdded(SyncSummary firstSync)
    {
        ArgumentNullException.ThrowIfNull(firstSync);
        _shown = null;
        Load();
        Report(firstSync, "Account added");
        LastSyncText = SyncedAt(_clock.GetLocalNow());
    }

    /// <summary>Sync now: waits behind a sync already running, then runs a fresh one.</summary>
    [RelayCommand]
    private async Task SyncAsync() => await _scheduler.SyncNowAsync();

    private void OnSyncCompleted(SyncRun<SyncSummary> run)
    {
        IsSyncing = false;
        var manual = run.Trigger == SyncTrigger.Manual;
        LastSyncText = run.Succeeded ? SyncedAt(run.Finished.ToLocalTime()) : "Last sync didn't finish";

        // Reload only when something changed, so the list doesn't jump under the user every
        // 15 minutes. Startup and manual syncs may also have found new or renamed lists.
        var reload = manual || run.Trigger == SyncTrigger.Startup || run.Result is not { Changes: 0 };
        if (reload) Load();

        if (run.Error is not null)
        {
            ShowStatus(InfoBarSeverity.Error, "Sync didn't finish", run.Error.Message, fromBackground: !manual);
        }
        else if (run.Result is { } summary)
        {
            if (manual || !summary.Succeeded || summary.Conflicts > 0)
            {
                Report(summary, "Up to date");
                _statusFromBackgroundError = !manual && !summary.Succeeded;
            }
            else if (_statusFromBackgroundError)
            {
                // A background sync failed earlier and this one worked: take the error down.
                IsStatusOpen = false;
                _statusFromBackgroundError = false;
            }
        }
    }

    private void Report(SyncSummary summary, string successTitle)
    {
        if (summary.Errors.Count > 0)
        {
            ShowStatus(InfoBarSeverity.Error, "Sync didn't finish", string.Join(Environment.NewLine, summary.Errors.Take(3)), fromBackground: false);
        }
        else if (summary.Conflicts > 0)
        {
            ShowStatus(InfoBarSeverity.Warning, "Synced, with conflicts",
                $"{summary.Conflicts} task(s) changed both here and on the server. Both versions are kept; resolving them comes in milestone 3.",
                fromBackground: false);
        }
        else if (!summary.Succeeded)
        {
            ShowStatus(InfoBarSeverity.Warning, "Some changes didn't upload", "They'll be retried on the next sync.", fromBackground: false);
        }
        else
        {
            ShowStatus(InfoBarSeverity.Success, successTitle, $"{SyncedAt(_clock.GetLocalNow())}.", fromBackground: false);
        }
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message, bool fromBackground)
    {
        StatusSeverity = severity;
        StatusTitle = title;
        StatusMessage = message;
        IsStatusOpen = true;
        _statusFromBackgroundError = fromBackground;
    }

    private static string SyncedAt(DateTimeOffset when) => $"Synced at {when.ToString("t", CultureInfo.CurrentCulture)}";
}
