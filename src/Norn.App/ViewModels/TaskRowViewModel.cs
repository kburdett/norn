using System.Globalization;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>A task's row in the task list.</summary>
public sealed partial class TaskRowViewModel : TaskListRow
{
    /// <param name="zone">The user's time zone, which <paramref name="now"/> is in.</param>
    /// <param name="showList">Show which list the task is in (views that mix lists).</param>
    /// <param name="parentTitle">The task it's a subtask of, in views that don't show it under that one.</param>
    /// <param name="subtasks">How many tasks are under it, in views that show them there.</param>
    /// <param name="isCollapsed">Those are hidden.</param>
    /// <param name="linesBelow">See <see cref="LinesBelow"/>.</param>
    public TaskRowViewModel(
        StoredTask task, int depth, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture,
        bool showList = false, string? parentTitle = null, int subtasks = 0, bool isCollapsed = false, ulong linesBelow = 0)
    {
        ArgumentNullException.ThrowIfNull(task);
        ListName = showList ? task.ListName : "";
        ListColor = task.ListColor ?? "";
        HasListName = showList;
        ParentTitle = TaskTitle.Plain(parentTitle ?? "");
        HasParent = ParentTitle.Length > 0;
        Title = task.ParseError is not null ? $"Couldn't read this task: {task.ParseError}" : TaskTitle.Of(task.Summary);
        IsCompleted = !task.IsOpen;
        Depth = depth;
        Subtasks = subtasks;
        IsCollapsed = isCollapsed;
        LinesBelow = linesBelow;

        DueDisplay? due = Norn.Core.Tasks.DueText.Describe(task.Due, task.DueUtc, now, zone, culture);
        DueText = due?.Text ?? "";
        HasDue = due is not null;
        IsOverdue = due is { IsOverdue: true } && !IsCompleted;

        // Not started yet (start date in the future): dimmed, with "Starts …" saying when. The
        // caption is what a screen reader announces; dimming alone wouldn't be.
        TaskMoment? start = TaskMoment.Parse(task.Start, task.StartUtc, zone);
        IsNotStarted = !IsCompleted && !SmartLists.HasStarted(start, now);
        StartText = IsNotStarted ? "Starts " + Norn.Core.Tasks.DueText.Describe(task.Start, task.StartUtc, now, zone, culture)!.Text : "";

        IsRecurring = task.RecurrenceRule is not null;
        Categories = task.Categories.Replace("\n", ", ", StringComparison.Ordinal);
        HasCategories = Categories.Length > 0;
        HasLocation = task.HasLocation;
        HasDetails = HasDue || IsRecurring || HasCategories || HasListName || IsNotStarted || HasLocation || HasParent;

        // The priority level: the checkbox's color, and an arrow in the caption, for anyone who
        // can't tell the colors apart.
        int level = Priority.Level(task.Priority);
        PriorityGlyph = level switch
        {
            Priority.High => "\uE74A", // Up
            Priority.Medium => "\uE738", // Remove: a dash
            Priority.Low => "\uE74B", // Down
            _ => "",
        };
        HasPriority = level != Priority.None;
        PriorityName = Priority.Describe(level);
        PriorityLevel = level;
        HasDetails |= HasPriority;
        // Another app ended this repeating series with dates still left: not dimmed like other
        // completed tasks, since it needs a decision (Repair, or Ended on purpose).
        ItemId = task.ItemId;
        IsCompletedEarly = task.SeriesCompletedEarly;

        // The checkbox works unless the task can't be edited: a read-only list, a conflict
        // waiting to be resolved, or text Norn couldn't read.
        CanToggle = !task.IsReadOnly && task.ParseError is null && task.LocalState != LocalStates.Conflict;
        string plainTitle = TaskTitle.Plain(Title);
        CheckBoxName = (IsCompleted ? "Uncheck " : "Complete ") + plainTitle;
        CollapseTip = $"{(isCollapsed ? "Show" : "Hide")} {Phrases.Count(subtasks, "subtask")}";
        CollapseName = $"{CollapseTip} of {plainTitle}";
        CheckBoxTip = task.IsReadOnly ? "This list is read-only"
            : task.ParseError is not null ? "Norn couldn't read this task, so it can't change it"
            : !CanToggle ? "Can't be changed until the conflict is resolved"
            : IsCompleted ? "Mark as not done"
            : IsRecurring ? "Complete (moves on to the next date)"
            : "Complete";
        TitleOpacity = !IsCompletedEarly && (IsCompleted || IsNotStarted) ? 0.65 : 1.0; // still 4.5:1 in both themes
        SyncNote = task.LocalState switch
        {
            LocalStates.Conflict => "Conflict: open to choose a version",
            _ when task.HasConflictCopy => "Changed on the server too: open to compare",
            _ => "", // changes not sent yet are counted in the status bar
        };
        HasSyncNote = SyncNote.Length > 0;
        _spoken = string.Join(", ", new[]
        {
            plainTitle,
            IsCompleted ? "completed" : "",
            HasPriority ? PriorityName : "",
            due is null ? "" : IsOverdue ? $"overdue, due {DueText}" : $"due {DueText}",
            StartText,
            IsRecurring ? "repeats" : "",
            HasLocation ? "has a location" : "",
            HasParent ? $"part of {ParentTitle}" : "",
            HasListName ? $"in {ListName}" : "",
            Categories,
            IsCompletedEarly ? "ended early by another app" : "",
            SyncNote,
            isCollapsed ? $"{Phrases.Count(subtasks, "subtask")} hidden" : "",
        }.Where(part => part.Length > 0));
        _look = new Look(Title, IsCompleted, depth, DueText, IsOverdue, IsNotStarted, StartText, IsRecurring, Categories,
            HasLocation, ListName, ParentTitle, ListColor, level, IsCompletedEarly, CanToggle, CheckBoxTip, SyncNote, subtasks, isCollapsed, linesBelow);
    }

    /// <summary>Everything the row shows.</summary>
    private readonly record struct Look(
        string Title, bool IsCompleted, int Depth, string DueText, bool IsOverdue, bool IsNotStarted, string StartText,
        bool IsRecurring, string Categories, bool HasLocation, string ListName, string ParentTitle, string ListColor, int PriorityLevel,
        bool IsCompletedEarly, bool CanToggle, string CheckBoxTip, string SyncNote, int Subtasks, bool IsCollapsed, ulong LinesBelow);

    private readonly Look _look;

    private readonly string _spoken;

    public override long Key => ItemId;

    public override bool LooksLike(TaskListRow other) => other is TaskRowViewModel row && row._look == _look;

    /// <summary>As typed, with any Markdown (see <see cref="TaskTitle.Runs"/>).</summary>
    public string Title { get; }

    /// <summary>The stored item, for edits.</summary>
    public long ItemId { get; }

    /// <summary>Another app (usually Thunderbird) completed this whole repeating series while dates were left.</summary>
    public bool IsCompletedEarly { get; }

    /// <summary>The checkbox can complete or uncheck this task.</summary>
    public bool CanToggle { get; }

    /// <summary>What the checkbox does, for screen readers: "Complete Pay rent".</summary>
    public string CheckBoxName { get; }

    public string CheckBoxTip { get; }

    /// <summary>Screen-reader names for the two buttons, which say which task they act on.</summary>
    public string RepairName => $"Repair {Title}";

    public string EndedOnPurposeName => $"{Title} ended on purpose";

    public string ListName { get; }

    public bool HasListName { get; }

    /// <summary>The task this is a subtask of; empty if it isn't one, or the view shows it already.</summary>
    public string ParentTitle { get; }

    public bool HasParent { get; }

    public string ParentTip => $"Part of “{ParentTitle}”";

    /// <summary>The list's own color, as the server has it; empty if it has none.</summary>
    public string ListColor { get; }

    public bool IsCompleted { get; }

    /// <summary>The start date is still in the future.</summary>
    public bool IsNotStarted { get; }

    /// <summary>"Starts Tuesday", for a task that hasn't started; empty otherwise.</summary>
    public string StartText { get; }

    /// <summary>How many levels of subtask down it is, where the view shows that.</summary>
    public int Depth { get; }

    /// <summary>Which tasks it's under have a line that goes on past this row (<see cref="TreeRow{T}.LinesBelow"/>).</summary>
    public ulong LinesBelow { get; }

    /// <summary>How many tasks are under it, at any depth, where the view shows them there; 0 elsewhere.</summary>
    public int Subtasks { get; }

    public bool HasSubtasks => Subtasks > 0;

    /// <summary>Its subtasks are hidden.</summary>
    public bool IsCollapsed { get; }

    /// <summary>Its subtasks are in the rows below it.</summary>
    public bool ShowsSubtasks => HasSubtasks && !IsCollapsed;

    /// <summary>Chevron: down while the subtasks show, right when they're hidden (as on the completed section).</summary>
    public string CollapseGlyph => IsCollapsed ? "\uE76C" : "\uE70D";

    /// <summary>How many subtasks are hidden; empty if none are.</summary>
    public string HiddenCount => IsCollapsed ? Subtasks.ToString(CultureInfo.CurrentCulture) : "";

    /// <summary>"Hide 3 subtasks"</summary>
    public string CollapseTip { get; }

    /// <summary>The same for screen readers, which say which task: "Hide 3 subtasks of Trip".</summary>
    public string CollapseName { get; }

    public string DueText { get; }

    public bool HasDue { get; }

    /// <summary>Past due, and still to do.</summary>
    public bool IsOverdue { get; }

    public bool IsRecurring { get; }

    /// <summary>The task has coordinates or a place name: a pin in the row.</summary>
    public bool HasLocation { get; }

    /// <summary>"Errands, Home"</summary>
    public string Categories { get; }

    public bool HasCategories { get; }

    public bool HasDetails { get; }

    /// <summary>An arrow up for high, a dash for medium, an arrow down for low; empty for none.</summary>
    public string PriorityGlyph { get; }

    public bool HasPriority { get; }

    public string PriorityName { get; }

    public int PriorityLevel { get; }

    /// <summary>Dimmed for a completed task, or one that hasn't started.</summary>
    public double TitleOpacity { get; }

    public string SyncNote { get; }

    public bool HasSyncNote { get; }

    /// <summary>What screen readers announce for the row: the title, then what the row shows about it.</summary>
    public override string ToString() => _spoken;
}
