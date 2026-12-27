using System.Data.Common;
using System.Globalization;
using Norn.App.Services;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;
using Norn.Sync;

namespace Norn.App.ViewModels;

/// <summary>Changes to tasks: every one is saved through the accounts service, shown, and recorded for undo.</summary>
public sealed partial class MainViewModel
{
    /// <summary>A task by UID, for a reminder's buttons: its item, list and title; null if it's gone.</summary>
    public (long ItemId, long ListId, string Title)? FindTask(string uid)
    {
        StoredItem? item = _store.FindItemsByUid(uid).FirstOrDefault(i => i.LocalState != LocalStates.Deleted);
        return item is null || _store.GetTaskDetail(item.Id) is not { } detail
            ? null
            : (item.Id, item.CalendarId, TaskTitle.Of(detail.Task?.Summary));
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

    /// <summary>The tasks whose checkbox was used and whose change is still being saved or shown.</summary>
    private readonly HashSet<long> _toggling = [];

    /// <summary>
    /// The checkbox: completes an open task (a repeating one moves on to its next date), or
    /// unchecks a completed one, on the same date. For a series another app completed early,
    /// unchecking is what unticking it in Tasks.org does; Repair is the other option. Asked again
    /// before that's done, it does nothing: a repeating task would move on twice.
    /// </summary>
    /// <param name="fromList">Ticked in the task list, which then gets the focus back; not in the pane.</param>
    public async Task ToggleCompletedAsync(TaskRowViewModel row, bool fromList = true)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!_toggling.Add(row.ItemId)) return;
        try
        {
            await ToggleAsync(row, fromList);
        }
        finally
        {
            _toggling.Remove(row.ItemId);
        }
    }

    private async Task ToggleAsync(TaskRowViewModel row, bool fromList)
    {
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
            // Where a repeating task went goes in the history and the notice, not a toast (design: "Notices").
            string? next = outcome == CompletionOutcome.Advanced && _shown.Tasks.FirstOrDefault(t => t.ItemId == row.ItemId) is { } moved
                ? DueText.Describe(moved.Due, moved.DueUtc, _clock.GetLocalNow(), _clock.LocalTimeZone, CultureInfo.CurrentCulture)?.Text
                : null;
            RecordEdit($"Completed “{row.Title}”" + (next is null ? "" : $" (next due {next})"), row.ItemId, before);
            ShowCompletedNotice(History[0].Description);
            RefreshDetail();
        }
    }

    /// <summary>"Complete forever": ends a repeating task, with no next date.</summary>
    public async Task CompleteForeverAsync(TaskRowViewModel row, bool fromList = true)
    {
        ArgumentNullException.ThrowIfNull(row);
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(row.ItemId, withSubtasks: false);
        if (!await EditAsync(row.ItemId, "Couldn't complete the task", id => Accounts.CompleteForeverAsync(id), fromList)) return;
        RecordEdit($"Completed “{row.Title}” forever", row.ItemId, before);
        ShowCompletedNotice(History[0].Description);
        RefreshDetail();
    }

    // ---- The task menu's quick edits ----

    /// <summary>Moves the due date to <paramref name="day"/>, keeping its time (and see <see cref="Reschedule.To"/> for the start).</summary>
    public async Task RescheduleAsync(TaskRowViewModel row, DateOnly day, bool fromList = true)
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
        }, fromList);
    }

    public async Task SetPriorityAsync(TaskRowViewModel row, int level, bool fromList = true)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (level == row.PriorityLevel) return; // so a PRIORITY:2 from another app isn't rewritten as 1
        await EditRowAsync(row, $"Changed the priority of “{row.Title}”", (raw, now) => TaskEdits.SetPriority(raw, Priority.ToRfc(level), now), fromList);
    }

    /// <summary>The task is in the Focus list.</summary>
    public bool IsInFocus(TaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return _shown.Tasks.FirstOrDefault(t => t.ItemId == row.ItemId) is { InFocus: true };
    }

    /// <summary>Picks the task to do next, whatever its dates, or takes it out again (design: "Focus").</summary>
    public Task SetFocusAsync(TaskRowViewModel row, bool inFocus, bool fromList = true)
    {
        ArgumentNullException.ThrowIfNull(row);
        return EditRowAsync(row, inFocus ? $"Added “{row.Title}” to Focus" : $"Removed “{row.Title}” from Focus",
            (raw, now) => TaskEdits.SetFocus(raw, inFocus, now), fromList);
    }

    /// <summary>The lists a task can move to: the others in its account that can be written to.</summary>
    public IReadOnlyList<TaskListViewModel> MoveTargets(TaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        long? current = _shown.Tasks.FirstOrDefault(t => t.ItemId == row.ItemId)?.CalendarId;
        long? account = Lists.FirstOrDefault(l => l.Id == current)?.AccountId;
        return Lists.Where(l => l.AccountId == account && l.Id != current && !l.IsReadOnly).ToList();
    }

    private async Task EditRowAsync(TaskRowViewModel row, string description, Func<string, DateTimeOffset, string> edit, bool fromList)
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(row.ItemId, withSubtasks: false);
        if (!await EditAsync(row.ItemId, "Couldn't save the change", id => Accounts.EditTaskAsync(id, edit), fromList)) return;
        RecordEdit(description, row.ItemId, before);
        RefreshDetail();
    }

    // ---- Delete and move ----

    /// <summary>Every category in use, for the detail pane's category picker.</summary>
    public IReadOnlyList<string> AllCategoryNames() => _store.GetCategoryNames();

    /// <summary>How many subtasks go along with a delete or move (for the confirmation).</summary>
    public int CountSubtasks(long itemId) => _store.CountSubtasks(itemId);

    /// <summary>Deletes a task and its subtasks; the pane closes if it was showing one of them.</summary>
    public async Task DeleteTaskAsync(long itemId, string title, bool fromList = true)
    {
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(itemId, withSubtasks: true);
        if (await EditAsync(itemId, "Couldn't delete the task", id => Accounts.DeleteTaskAsync(id), fromList))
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
            if (Detail?.ItemId == itemId) RenewDetail();
            Record($"Moved “{title}” to {target?.Name ?? "another list"}", itemId, () => Accounts.UndoMoveAsync(before));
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
            ShowStatus(NoticeSeverity.Error, failureTitle, ex.Message);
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
}
