using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using Norn.App.Services;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>
/// The main window: the task lists in the sidebar, the selected list's tasks, and syncing.
/// Reads through <paramref name="store"/> (the UI's connection); every write goes through
/// <paramref name="accounts"/>.
/// </summary>
public sealed partial class MainViewModel(PimStore store, AccountsService accounts, TimeProvider clock) : ObservableObject
{
    private TaskListViewModel? _shown;

    /// <summary>Raised after <see cref="Lists"/> is reloaded, so the sidebar can be rebuilt.</summary>
    public event EventHandler? ListsChanged;

    /// <summary>Every task list, grouped by account (the order the sidebar shows them in).</summary>
    public ObservableCollection<TaskListViewModel> Lists { get; } = [];

    /// <summary>The selected list's tasks, subtasks under their parents.</summary>
    public ObservableCollection<TaskRowViewModel> Tasks { get; } = [];

    public AccountsService Accounts => accounts;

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
        foreach (var list in store.GetTaskLists()) Lists.Add(new TaskListViewModel(list));
        HasAccounts = store.GetAccounts().Count > 0;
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
        var now = clock.GetLocalNow();
        var tasks = store.GetTasks(list.Id);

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
    }

    [RelayCommand]
    private async Task SyncAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        try
        {
            var summary = await accounts.SyncAllAsync();
            Load();
            Report(summary, "Up to date");
        }
        finally
        {
            IsSyncing = false;
        }
    }

    private void Report(SyncSummary summary, string successTitle)
    {
        if (summary.Errors.Count > 0)
        {
            StatusSeverity = InfoBarSeverity.Error;
            StatusTitle = "Sync didn't finish";
            StatusMessage = string.Join(Environment.NewLine, summary.Errors.Take(3));
        }
        else if (summary.Conflicts > 0)
        {
            StatusSeverity = InfoBarSeverity.Warning;
            StatusTitle = "Synced, with conflicts";
            StatusMessage = $"{summary.Conflicts} task(s) changed both here and on the server. Both versions are kept; resolving them comes in milestone 3.";
        }
        else if (!summary.Succeeded)
        {
            StatusSeverity = InfoBarSeverity.Warning;
            StatusTitle = "Some changes didn't upload";
            StatusMessage = "They'll be retried on the next sync.";
        }
        else
        {
            StatusSeverity = InfoBarSeverity.Success;
            StatusTitle = successTitle;
            StatusMessage = $"Synced at {clock.GetLocalNow().ToString("t", CultureInfo.CurrentCulture)}.";
        }
        IsStatusOpen = true;
    }
}
