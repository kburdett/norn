using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Norn.App.Services;
using Norn.Data;
using Norn.Sync;

namespace Norn.App.ViewModels;

/// <summary>How syncing is going: the status bar, and accounts that need the user.</summary>
public sealed partial class MainViewModel
{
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
        if (reload)
        {
            await LoadAsync();
            if (_detached) return;
            RefreshDetail();
        }
        // After a sync, so that a task reopened on another device isn't deleted.
        if (run.Succeeded) await DeleteOldCompletedAsync();
    }

    /// <summary>Deletes tasks completed long enough ago, if the user has turned that on (design: "Completed tasks").</summary>
    private async Task DeleteOldCompletedAsync()
    {
        if (_settings.DeleteCompletedAfterDays is not { } days || days <= 0) return;
        IReadOnlyList<ItemSnapshot> deleted;
        try
        {
            deleted = await Accounts.DeleteOldCompletedAsync(days, _settings.KeptCompleted.ToList());
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            LogEditFailure(0, ex); // the next sync tries again
            return;
        }
        if (_detached || deleted.Count == 0) return;
        _scheduler.Request(SyncTrigger.LocalChange);
        await LoadAsync();
        if (_detached) return;
        if (Detail is { } pane && deleted.Any(d => d.ItemId == pane.ItemId)) Detail = null;
        Record($"Deleted {Phrases.Count(deleted.Count, "task")} completed over {days} days ago", null, async () =>
        {
            // First, so that a sync finishing meanwhile doesn't delete them again.
            KeepCompleted(deleted.Select(d => d.Uid).OfType<string>());
            await Accounts.RestoreDeletedAsync(deleted);
        });
    }

    /// <summary>Tasks that were brought back aren't deleted on their own again. Those that are gone are forgotten.</summary>
    private void KeepCompleted(IEnumerable<string> uids)
    {
        HashSet<string> known = _shown.Tasks.Select(t => t.Uid).OfType<string>().ToHashSet(StringComparer.Ordinal);
        _settings.KeptCompleted.RemoveAll(u => !known.Contains(u));
        _settings.KeptCompleted.AddRange(uids.Except(_settings.KeptCompleted, StringComparer.Ordinal).ToList());
        _settings.Save();
    }

    // ---- Status bar ----

    /// <summary>"Synced at 1:06 AM", "2 changes not synced", "Syncing…", "Sync didn't finish · last synced 1:06 AM", "Offline…".</summary>
    [ObservableProperty]
    public partial string SyncStatusText { get; set; } = "";

    /// <summary>Tooltip for the sync item: what clicking it does.</summary>
    [ObservableProperty]
    public partial string SyncStatusTip { get; set; } = "Sync now";

    [ObservableProperty]
    public partial string SyncStatusGlyph { get; set; } = ""; // CheckMark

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

    /// <summary>"2 changes not synced", beside a sync item that says something else; empty when everything is on the server.</summary>
    [ObservableProperty]
    public partial string PendingChangesText { get; set; } = "";

    private DateTimeOffset? _lastSynced;

    /// <summary>The last sync worked and nothing has happened since: the sync item says so, or what's waiting for the next one.</summary>
    private bool _isSynced;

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
        _isSynced = !HasSyncError;
        if (HasSyncError)
        {
            SyncStatusText = "Sync didn't finish" + (_lastSynced is { } last ? $" · last synced {Phrases.Time(last)}" : "");
            SyncStatusTip = "Show what went wrong";
            SyncStatusGlyph = ""; // Error
        }
        else
        {
            _lastSynced = finished;
        }
        ShowPendingChanges(_store.GetOutbox().Count);

        // Conflicts get a toast (warnings stay until closed), not just the status bar.
        if (summary is { Conflicts: > 0 })
        {
            ShowStatus(NoticeSeverity.Warning, "Conflicts need a decision",
                $"{Phrases.Count(summary.Conflicts, "task")} couldn't be merged with the server's version (for example, deleted there). "
                    + "Open each one to choose.");
        }
        if (summary is { KeptAside: > 0 })
        {
            ShowStatus(NoticeSeverity.Warning, "Changed here and on the server",
                $"{Phrases.Count(summary.KeptAside, "task")} had the same field changed on both sides. "
                    + "The server's values are used; yours are kept on the task, to use instead.");
        }
    }

    private void ShowPendingChanges(int pending)
    {
        PendingChangesText = _isSynced ? "" : Phrases.NotSynced(pending);
        if (!_isSynced || _lastSynced is not { } last) return;
        string synced = $"Synced at {Phrases.Time(last)}";
        SyncStatusText = pending == 0 ? synced : Phrases.NotSynced(pending);
        SyncStatusTip = pending == 0 ? "Sync now (push local changes, then pull)" : $"{synced}. Sync now";
        SyncStatusGlyph = pending == 0 ? "\uE73E" : "\uE898"; // CheckMark, Upload
    }
}
