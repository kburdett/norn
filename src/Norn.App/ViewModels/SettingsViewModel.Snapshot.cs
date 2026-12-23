using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>What the settings page shows from the store: accounts, pending changes and the sync history.</summary>
public sealed record SettingsSnapshot(
    IReadOnlyList<(StoredAccount Account, int Lists, int Pending)> Accounts,
    IReadOnlyList<OutboxSummary> Outbox,
    IReadOnlyList<SyncLogEntry> SyncLog)
{
    public static SettingsSnapshot Read(PimStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        IReadOnlyList<TaskListSummary> lists = store.GetTaskLists();
        return new SettingsSnapshot(
            store.GetAccounts().Select(a => (a, lists.Count(l => l.AccountId == a.Id), store.CountPendingChanges(a.Id))).ToList(),
            store.GetOutbox(),
            store.GetSyncLog(50));
    }
}

public sealed partial class SettingsViewModel
{
    /// <summary>Shows what a refresh of the window read (off the UI thread).</summary>
    public void Refresh(SettingsSnapshot fresh)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        Accounts.Clear();
        foreach ((StoredAccount account, int lists, int pending) in fresh.Accounts) Accounts.Add(new AccountRowViewModel(account, lists, pending));
        Outbox.Clear();
        foreach (OutboxSummary change in fresh.Outbox) Outbox.Add(new OutboxRowViewModel(change));
        SyncLog.Clear();
        foreach (SyncLogEntry entry in fresh.SyncLog) SyncLog.Add(new SyncLogRowViewModel(entry));
        OnPropertyChanged(nameof(HasOutbox));
        OnPropertyChanged(nameof(HasAccounts));
    }
}
