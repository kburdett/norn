using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Norn.App.Services;
using Norn.Data;
using Norn.Sync;

namespace Norn.App.ViewModels;

/// <summary>This session's undo history (design: "Undo").</summary>
public sealed partial class MainViewModel
{
    // ---- "Completed …", with Undo ----

    /// <summary>"Completed “Pay water bill”", for a few seconds or until the next change; empty otherwise.</summary>
    [ObservableProperty]
    public partial string CompletedNotice { get; set; } = "";

    private IUiTimer? _noticeTimer;

    private void ShowCompletedNotice(string text)
    {
        CompletedNotice = text;
        _noticeTimer ??= _ui.CreateTimer(() => CompletedNotice = "");
        _noticeTimer.Start(TimeSpan.FromSeconds(8));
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

    private Task _undoing = Task.CompletedTask;

    /// <summary>
    /// Undoes the newest change not yet undone (Ctrl+Z, or the history's Undo button). One at a
    /// time: asked again meanwhile, it goes on to the change before.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    public Task UndoAsync() => _undoing = UndoAfterAsync(_undoing);

    private async Task UndoAfterAsync(Task earlier)
    {
        // Whoever asked for the earlier one hears if it failed.
        await earlier.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        if (_detached) return;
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
            ShowStatus(NoticeSeverity.Error, "Couldn't undo that", ex.Message);
            return;
        }
        entry.IsUndone = true;
        OnUndoChanged();
        if (_detached) return;
        _scheduler.Request(SyncTrigger.LocalChange);
        await LoadAsync();
        if (_detached) return;
        RenewDetail();
    }
}
