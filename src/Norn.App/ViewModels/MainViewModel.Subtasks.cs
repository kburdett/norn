using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>The pane's parent and subtasks (design: "Detail pane").</summary>
public sealed partial class MainViewModel
{
    /// <summary>What's shown, by list and UID, made when first asked for: a subtask names its parent by UID, within its list.</summary>
    private Dictionary<(long List, string Uid), StoredTask>? _byUid;

    private StoredTask? ParentOf(StoredTask task)
    {
        if (task.ParentUid is not { } parent) return null;
        if (_byUid is null)
        {
            _byUid = new();
            foreach (StoredTask t in _shown.Tasks)
                if (t.Uid is { } uid) _byUid.TryAdd((t.CalendarId, uid), t);
        }
        return _byUid.GetValueOrDefault((task.CalendarId, parent));
    }

    /// <summary>The task the pane's task is part of; null if it isn't a subtask.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPaneParent), nameof(PaneParentText))]
    public partial StoredTask? PaneParent { get; private set; }

    public bool HasPaneParent => PaneParent is not null;

    public string PaneParentText => PaneParent is { } parent ? $"Part of “{TaskTitle.Plain(TaskTitle.Of(parent.Summary))}”" : "";

    /// <summary>The pane's task's own subtasks (theirs are reached by opening them), as in its list.</summary>
    public ObservableCollection<TaskRowViewModel> PaneSubtasks { get; } = [];

    /// <summary>There are some, or one can be added.</summary>
    [ObservableProperty]
    public partial bool ShowsSubtasks { get; private set; }

    [ObservableProperty]
    public partial bool CanSortSubtasks { get; private set; }

    [ObservableProperty]
    public partial string SubtaskText { get; set; } = "";

    /// <summary>What was understood of <see cref="SubtaskText"/>, as quick add says it.</summary>
    [ObservableProperty]
    public partial string SubtaskPreview { get; private set; } = "";

    partial void OnSubtaskTextChanged(string value) =>
        SubtaskPreview = string.IsNullOrWhiteSpace(value) ? "" : QuickAdd.Describe(ParseSubtask(value), Today, CultureInfo.CurrentCulture);

    /// <summary>A subtask goes in its parent's list, so #List means nothing here and stays in the title.</summary>
    private QuickAddResult ParseSubtask(string text) => QuickAdd.Parse(text, Today, []);

    partial void OnDetailChanged(TaskDetailViewModel? oldValue, TaskDetailViewModel? newValue)
    {
        _detailIsStale = false;
        if (oldValue?.ItemId != newValue?.ItemId && newValue is not null) SubtaskText = ""; // it was for another task
        ShowFamily();
    }

    /// <summary>The pane's task as a row, for its menu; null if there's none, or it's gone.</summary>
    public TaskRowViewModel? PaneRow() => PaneTask is { } task ? Row(task) : null;

    private StoredTask? PaneTask => Detail is { } pane ? _shown.Tasks.FirstOrDefault(t => t.ItemId == pane.ItemId) : null;

    private TaskRowViewModel Row(StoredTask task) => new(task, 0, _clock.GetLocalNow(), _clock.LocalTimeZone, CultureInfo.CurrentCulture);

    /// <summary>Fills in the parent and subtasks. Rows that look the same stay, so a refresh doesn't take the focus from one.</summary>
    private void ShowFamily()
    {
        StoredTask? task = PaneTask;
        PaneParent = task is null ? null : ParentOf(task);
        SubtaskSort = SortOf(SubtasksSortKey);
        List<TaskRowViewModel> rows = task?.Uid is not { } uid ? [] : Sorted(
                _shown.Tasks.Where(t => t.ParentUid == uid && t.CalendarId == task.CalendarId && t.ItemId != task.ItemId), SubtaskSort)
            .OrderBy(t => !t.NeedsDoing)
            .Select(Row)
            .ToList();
        for (int i = 0; i < rows.Count; i++)
        {
            if (i >= PaneSubtasks.Count) PaneSubtasks.Add(rows[i]);
            else if (PaneSubtasks[i].Key != rows[i].Key || !PaneSubtasks[i].LooksLike(rows[i])) PaneSubtasks[i] = rows[i];
        }
        while (PaneSubtasks.Count > rows.Count) PaneSubtasks.RemoveAt(PaneSubtasks.Count - 1);
        ShowsSubtasks = rows.Count > 0 || Detail is { IsEditable: true };
        CanSortSubtasks = rows.Count > 1;
    }

    /// <summary>Enter in the subtask box: adds it under the pane's task. The box is cleared at once, as for <see cref="QuickAddAsync"/>.</summary>
    public async Task AddSubtaskAsync()
    {
        string text = SubtaskText;
        if (Detail is not { IsEditable: true } pane || string.IsNullOrWhiteSpace(text)) return;
        QuickAddResult fields = ParseSubtask(text);
        if (fields.Title.Length == 0)
        {
            SubtaskPreview = "Add a title as well";
            return;
        }
        string? uid = null;
        string parent = pane.Title;
        SubtaskText = "";
        try
        {
            if (await EditAsync(pane.ItemId, "Couldn't add the subtask",
                    async id => uid = await Accounts.AddSubtaskAsync(id, fields, LocalTimes.IanaId(_clock.LocalTimeZone)), fromList: false)
                && uid is { } added) Record($"Added “{fields.Title}” to “{parent}”", null, () => Accounts.DeleteByUidAsync(added));
        }
        finally
        {
            if (uid is null && !_detached && Detail?.ItemId == pane.ItemId && SubtaskText.Length == 0) SubtaskText = text;
        }
    }
}
