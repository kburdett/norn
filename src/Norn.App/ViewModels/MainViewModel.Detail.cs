using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Norn.App.Services;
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
        if (Detail?.ItemId != itemId) ShowDetail(itemId);
    }

    /// <summary>Shows a task in the pane as it is now, or closes the pane if the task is gone.</summary>
    private void ShowDetail(long itemId)
    {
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
        if (await EditAsync(itemId, "Couldn't resolve the conflict", resolve, fromList: false) && Detail?.ItemId == itemId) RenewDetail();
    }

    private async Task<bool> SaveFieldAsync(long itemId, Func<string, DateTimeOffset, string> edit)
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(itemId, withSubtasks: false);
        string title = Detail?.ItemId == itemId ? Detail.Title : "a task";
        // Changed elsewhere, and not shown yet because of the typing: saving this doesn't make that seen.
        if (_savingFields == 0 && Detail is { } typedIn && typedIn.ItemId == itemId
            && before is [var shown] && shown.RawIcs != typedIn.SourceIcs)
        {
            _detailIsStale = true;
        }
        _savingFields++;
        bool saved;
        try
        {
            saved = await EditAsync(itemId, "Couldn't save the change", async id =>
            {
                await Accounts.EditTaskAsync(id, edit);
                // The pane's own change isn't news: remember the text it now shows, before a refresh
                // could take it for someone else's and rebuild the pane under the user.
                if (!_detached && Detail is { } pane && pane.ItemId == id && _store.GetTaskDetail(id) is { } now) pane.SourceIcs = now.RawIcs;
            }, fromList: false);
        }
        finally
        {
            _savingFields--;
        }
        if (saved) RecordEdit($"Edited “{title}”", itemId, before);
        if (!_detached) ShowStaleDetail();
        return saved;
    }

    /// <summary>The pane's own saves under way. Until they're done, the stored text differing from the pane's may be their doing.</summary>
    private int _savingFields;

    /// <summary>The pane's task has changed since it was shown, and what's there now waits for the typing to end.</summary>
    private bool _detailIsStale;

    /// <summary>
    /// Whether the user is typing in the pane's title or notes, which showing the task afresh would
    /// wipe. Set by the window; <see cref="ShowStaleDetail"/> follows when the typing ends.
    /// </summary>
    public Func<bool> IsTypingInDetail { get; set; } = () => false;

    /// <summary>
    /// Saves what's typed in the pane's boxes for the task it's leaving. Set by the window. The boxes
    /// save when focus leaves them, but a click on another task changes the pane's task first.
    /// </summary>
    public Func<TaskDetailViewModel, Task> SaveTypedAsync { get; set; } = _ => Task.CompletedTask;

    /// <summary>The pane goes to another task, or closes: the last chance to save what's in its boxes, which are about to be refilled.</summary>
    partial void OnDetailChanging(TaskDetailViewModel? oldValue, TaskDetailViewModel? newValue)
    {
        if (_detached || oldValue is not { IsEditable: true } leaving || leaving.ItemId == newValue?.ItemId) return;
        if (_store.GetTaskDetail(leaving.ItemId) is null) return; // deleted: nothing to save it to
        SaveTypedAsync(leaving).Forget();
    }

    /// <summary>Shows the pane's task as it is now: at once, or when the user stops typing in it.</summary>
    private void RenewDetail()
    {
        _detailIsStale = true;
        ShowStaleDetail();
    }

    /// <summary>The user may have stopped typing in the pane: shows what changed meanwhile, if anything did.</summary>
    public void ShowStaleDetail()
    {
        if (_detailIsStale && Detail is { } pane && !IsTypingInDetail()) ShowDetail(pane.ItemId);
    }

    /// <summary>
    /// Renews the pane if its task changed outside it (a sync's merge or conflict, another device's
    /// edit, a change made in the list), so it never shows a stale version.
    /// </summary>
    private void RefreshDetail()
    {
        if (Detail is not { } pane) return;
        TaskDetail? current = _store.GetTaskDetail(pane.ItemId);
        if (current is null) Detail = null;
        else if (current.RawIcs != pane.SourceIcs || current.LocalState == LocalStates.Conflict != pane.HasBlockedConflict
            || (_store.GetConflictCopy(pane.ItemId) is not null) != pane.HasConflictCopy)
        {
            RenewDetail();
        }
    }
}
