using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>The detail pane's task, and resolving its conflicts.</summary>
public sealed partial class MainViewModel
{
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
        TaskDetailViewModel pane = new(detail, SaveFieldAsync, CultureInfo.CurrentCulture, _clock, _settings.MapProvider);
        pane.SetConflicts(_store.GetConflictCopy(itemId), _store.GetConflict(itemId), detail.RawIcs, CultureInfo.CurrentCulture);
        pane.SourceIcs = detail.RawIcs;
        pane.SetMoveTargets(Lists.Where(l => l.AccountId == detail.AccountId && (!l.IsReadOnly || l.Id == detail.CalendarId)).ToList(), detail.CalendarId);
        Detail = pane;
    }

    public void CloseDetail() => Detail = null;

    // ---- Resolving conflicts (from the detail pane) ----

    /// <summary>"Use mine": the values a merge gave to the server go back to the local ones.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ApplyConflictCopyAsync() => ResolveAsync(id => Accounts.ApplyConflictCopyAsync(id));

    /// <summary>"Keep the server's": the merged version stands; the kept local values are dropped.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task DiscardConflictCopyAsync() => ResolveAsync(id => Accounts.DiscardConflictCopyAsync(id));

    /// <summary>A conflict that couldn't be merged: push the local change anyway.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task KeepMineAsync() => ResolveAsync(id => Accounts.ResolveConflictAsync(id, keepMine: true));

    /// <summary>A conflict that couldn't be merged: take the server's version.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task UseServersAsync() => ResolveAsync(id => Accounts.ResolveConflictAsync(id, keepMine: false));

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
}
