using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>A task's row in the task list.</summary>
public sealed partial class TaskRowViewModel : TaskListRow
{
    private const double IndentPerLevel = 28;

    /// <param name="zone">The user's time zone, which <paramref name="now"/> is in.</param>
    /// <param name="showList">Show which list the task is in (views that mix lists).</param>
    /// <param name="parentTitle">The task it's a subtask of, in views that don't show it under that one.</param>
    public TaskRowViewModel(StoredTask task, int depth, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture, bool showList = false, string? parentTitle = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ListName = showList ? task.ListName : "";
        ListBrush = ReadableListBrush(task.ListColor);
        HasListName = showList;
        ParentTitle = parentTitle ?? "";
        HasParent = ParentTitle.Length > 0;
        Title = task.ParseError is not null ? $"Couldn't read this task: {task.ParseError}" : task.Summary ?? "(no title)";
        IsCompleted = !task.IsOpen;
        Indent = new Thickness(depth * IndentPerLevel, 0, 0, 0);

        DueDisplay? due = Norn.Core.Tasks.DueText.Describe(task.Due, task.DueUtc, now, zone, culture);
        DueText = due?.Text ?? "";
        HasDue = due is not null;
        string dueBrush = due is { IsOverdue: true } && !IsCompleted ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush";
        DueBrush = Resource(dueBrush);

        // Not started yet (start date in the future): dimmed, with "Starts …" saying when. The
        // caption is what a screen reader announces; dimming alone wouldn't be.
        TaskMoment? start = TaskMoment.Parse(task.Start, task.StartUtc, zone);
        IsNotStarted = !IsCompleted && !SmartLists.HasStarted(start, now);
        StartText = IsNotStarted ? "Starts " + Norn.Core.Tasks.DueText.Describe(task.Start, task.StartUtc, now, zone, culture)!.Text : "";

        IsRecurring = task.RecurrenceRule is not null;
        Categories = task.Categories.Length == 0 ? "" : "%" + task.Categories.Replace("\n", "  %", StringComparison.Ordinal); // as quick add writes them
        HasCategories = Categories.Length > 0;
        HasLocation = task.HasLocation;
        HasDetails = HasDue || IsRecurring || HasCategories || HasListName || IsNotStarted || HasLocation || HasParent;

        // The priority level: the checkbox's color (none gray, low blue, medium yellow, high red),
        // and marks in the caption, for anyone who can't tell the colors apart.
        int level = Priority.Level(task.Priority);
        (string checkBoxStyle, PriorityMark) = level switch
        {
            Priority.High => ("PriorityHighCheckBoxStyle", "!!!"),
            Priority.Medium => ("PriorityMediumCheckBoxStyle", "!!"),
            Priority.Low => ("PriorityLowCheckBoxStyle", "!"),
            _ => ("PriorityNoneCheckBoxStyle", ""),
        };
        CheckBoxStyle = (Style)Application.Current.Resources[checkBoxStyle];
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
        CheckBoxName = (IsCompleted ? "Uncheck " : "Complete ") + Title;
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
            LocalStates.Clean => "",
            _ => "Not synced yet",
        };
        HasSyncNote = SyncNote.Length > 0;
        _spoken = string.Join(", ", new[]
        {
            Title,
            IsCompleted ? "completed" : "",
            HasPriority ? PriorityName : "",
            due is null ? "" : due.IsOverdue && !IsCompleted ? $"overdue, due {DueText}" : $"due {DueText}",
            StartText,
            IsRecurring ? "repeats" : "",
            HasLocation ? "has a location" : "",
            HasParent ? $"part of {ParentTitle}" : "",
            HasListName ? $"in {ListName}" : "",
            task.Categories.Replace("\n", ", ", StringComparison.Ordinal),
            IsCompletedEarly ? "ended early by another app" : "",
            SyncNote,
        }.Where(part => part.Length > 0));
        _look = new Look(Title, IsCompleted, depth, DueText, dueBrush, IsNotStarted, StartText, IsRecurring, Categories,
            HasLocation, ListName, ParentTitle, task.ListColor, level, IsCompletedEarly, CanToggle, CheckBoxTip, SyncNote);
    }

    /// <summary>Everything the row shows; brushes by their resource name, the list's color as stored.</summary>
    private readonly record struct Look(
        string Title, bool IsCompleted, int Depth, string DueText, string DueBrush, bool IsNotStarted, string StartText,
        bool IsRecurring, string Categories, bool HasLocation, string ListName, string ParentTitle, string? ListColor, int PriorityLevel,
        bool IsCompletedEarly, bool CanToggle, string CheckBoxTip, string SyncNote);

    private readonly Look _look;

    private readonly string _spoken;

    public override long Key => ItemId;

    public override bool LooksLike(TaskListRow other) => other is TaskRowViewModel row && row._look == _look;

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

    /// <summary>The list's color for its name, adjusted to stay readable on this theme's background.</summary>
    public Brush ListBrush { get; }

    private static Brush ReadableListBrush(string? color)
    {
        if (ListColor.Parse(color) is not { } rgba) return Resource("TextFillColorSecondaryBrush");
        // Mica's base colors, near enough: text has to stand out against these.
        Rgba background = Application.Current.RequestedTheme == ApplicationTheme.Dark
            ? new Rgba(0x20, 0x20, 0x20, 0xFF)
            : new Rgba(0xF3, 0xF3, 0xF3, 0xFF);
        Rgba shown = ListColor.ReadableOn(rgba, background);
        return new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(shown.A, shown.R, shown.G, shown.B));
    }

    public bool IsCompleted { get; }

    /// <summary>The start date is still in the future.</summary>
    public bool IsNotStarted { get; }

    /// <summary>"Starts Tuesday", for a task that hasn't started; empty otherwise.</summary>
    public string StartText { get; }

    public Thickness Indent { get; }

    public string DueText { get; }

    public bool HasDue { get; }

    public Brush DueBrush { get; }

    public bool IsRecurring { get; }

    /// <summary>The task has coordinates or a place name: a pin in the row.</summary>
    public bool HasLocation { get; }

    public string Categories { get; }

    public bool HasCategories { get; }

    public bool HasDetails { get; }

    /// <summary>The checkbox in its priority's color.</summary>
    public Style CheckBoxStyle { get; }

    /// <summary>"!!!" high, "!!" medium, "!" low; empty for none.</summary>
    public string PriorityMark { get; }

    public bool HasPriority { get; }

    public string PriorityName { get; }

    public int PriorityLevel { get; }

    /// <summary>Dimmed for a completed task, or one that hasn't started.</summary>
    public double TitleOpacity { get; }

    public string SyncNote { get; }

    public bool HasSyncNote { get; }

    private static Brush Resource(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>What screen readers announce for the row: the title, then what the row shows about it.</summary>
    public override string ToString() => _spoken;
}
