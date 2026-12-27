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

    // ---- Making a task a subtask, and back ----

    /// <summary>A task another can go under. <paramref name="Text"/> is its title, and its own parent's.</summary>
    public sealed record ParentChoice(long ItemId, string Title, string Text);

    /// <summary>The open tasks in its list that a task can go under, by title: not its own subtasks, nor the one it's under.</summary>
    public IReadOnlyList<ParentChoice> ParentChoices(TaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_shown.Tasks.FirstOrDefault(t => t.ItemId == row.ItemId) is not { } task) return [];
        StoredTask? parent = ParentOf(task);
        return _shown.Tasks
            .Where(t => t.CalendarId == task.CalendarId && t is { NeedsDoing: true, Uid: not null, ParseError: null }
                && t.ItemId != parent?.ItemId && !IsUnder(t))
            .Select(t => (Title: Title(t), Parent: ParentOf(t) is { } above ? Title(above) : null, t.ItemId))
            .Select(t => new ParentChoice(t.ItemId, t.Title, t.Parent is null ? t.Title : $"{t.Title} (part of “{t.Parent}”)"))
            .OrderBy(c => c.Text, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        static string Title(StoredTask t) => TaskTitle.Plain(TaskTitle.Of(t.Summary));

        // The task itself, or anything under it. Links from a server can form a loop, so each is looked at once.
        bool IsUnder(StoredTask other)
        {
            HashSet<long> seen = [];
            for (StoredTask? at = other; at is not null && seen.Add(at.ItemId); at = ParentOf(at))
                if (at.ItemId == task.ItemId || (at.Uid is not null && at.Uid == task.Uid)) return true;
            return false;
        }
    }

    /// <summary>The choices with every word of <paramref name="query"/> in them.</summary>
    public static IReadOnlyList<ParentChoice> Matching(IReadOnlyList<ParentChoice> choices, string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        string[] words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return choices.Where(c => words.All(w => c.Text.Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
    }

    /// <summary>The title of the task a row is a subtask of; null if it isn't one.</summary>
    public string? ParentTitleOf(TaskRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return _shown.Tasks.FirstOrDefault(t => t.ItemId == row.ItemId) is { } task && ParentOf(task) is { } parent
            ? TaskTitle.Plain(TaskTitle.Of(parent.Summary)) : null;
    }

    /// <summary>Puts a task, with its own subtasks, under another in its list; or at the top of the list, with null.</summary>
    public async Task SetParentAsync(TaskRowViewModel row, ParentChoice? parent, bool fromList = true)
    {
        ArgumentNullException.ThrowIfNull(row);
        string? from = ParentTitleOf(row);
        IReadOnlyList<ItemSnapshot> before = _store.Snapshot(row.ItemId, withSubtasks: false);
        if (!await EditAsync(row.ItemId, "Couldn't move the task", id => Accounts.SetParentAsync(id, parent?.ItemId), fromList)) return;
        RecordEdit(parent is null ? $"Took “{row.Title}” out of “{from}”" : $"Put “{row.Title}” under “{parent.Title}”", row.ItemId, before);
        RefreshDetail();
    }

    // ---- Adding ----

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
