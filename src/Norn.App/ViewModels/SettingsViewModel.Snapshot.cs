using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>A list offered as the default for new tasks.</summary>
public sealed record ListChoice(long Id, string Name)
{
    /// <summary>What screen readers announce for it in the picker.</summary>
    public override string ToString() => Name;
}

/// <summary>What the settings page shows from the store: accounts, pending changes and the sync history.</summary>
public sealed record SettingsSnapshot(
    IReadOnlyList<(StoredAccount Account, int Lists, int Pending)> Accounts,
    IReadOnlyList<OutboxSummary> Outbox,
    IReadOnlyList<SyncLogEntry> SyncLog,
    IReadOnlyList<ListChoice> WritableLists)
{
    public static SettingsSnapshot Read(PimStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        IReadOnlyList<TaskListSummary> lists = store.GetTaskLists();
        IReadOnlyList<StoredAccount> accounts = store.GetAccounts();
        return new SettingsSnapshot(
            accounts.Select(a => (a, lists.Count(l => l.AccountId == a.Id), store.CountPendingChanges(a.Id))).ToList(),
            store.GetOutbox(),
            store.GetSyncLog(50),
            lists.Where(l => !l.IsReadOnly)
                .Select(l => new ListChoice(l.Id, accounts.Count > 1 ? $"{l.Name} ({l.AccountName})" : l.Name))
                .ToList());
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
        if (!DefaultLists.SequenceEqual(fresh.WritableLists)) // else a sync would close the open picker
        {
            DefaultLists.Clear();
            foreach (ListChoice list in fresh.WritableLists) DefaultLists.Add(list);
            DefaultListIndex = DefaultLists.Count == 0 ? -1 : Math.Max(0, DefaultLists.ToList().FindIndex(l => l.Id == _settings.DefaultListId));
            OnPropertyChanged(nameof(HasDefaultLists));
        }
        OnPropertyChanged(nameof(HasSyncLog));
        OnPropertyChanged(nameof(HasOutbox));
        OnPropertyChanged(nameof(OutboxTitle));
        OnPropertyChanged(nameof(HasAccounts));
    }
}
