using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Norn.Core.Tasks;

namespace Norn.App.ViewModels;

/// <summary>A row in the task list: a task, or the header of the completed section.</summary>
public abstract class TaskListRow
{
    /// <summary>Which row this is across refreshes: the task's item id (the header has its own).</summary>
    public abstract long Key { get; }

    /// <summary>Whether <paramref name="other"/> would show exactly the same, so this row can stay as it is.</summary>
    public abstract bool LooksLike(TaskListRow other);
}

/// <summary>
/// The completed section's header at the bottom of a list (design: "Completed tasks"): shows how
/// many, expands or collapses the section, and deletes the list's completed tasks.
/// </summary>
public sealed class CompletedHeaderRow(int count, int deletable, bool isExpanded, bool canDelete) : TaskListRow
{
    /// <summary>Completed trees shown in the section (tasks, subtasks included).</summary>
    public int Count { get; } = count;

    /// <summary>How many tasks "Delete completed" removes (subtasks included).</summary>
    public int Deletable { get; } = deletable;

    public bool IsExpanded { get; } = isExpanded;

    public bool CanDelete { get; } = canDelete && deletable > 0;

    public string Title => $"Completed ({Count})";

    /// <summary>Chevron: down when expanded, right when collapsed.</summary>
    public string Glyph => IsExpanded ? "" : "";

    public string ToggleName => (IsExpanded ? "Hide " : "Show ") + Title;

    public string ToggleTip => IsExpanded ? "Hide completed tasks" : "Show completed tasks";

    public string DeleteTip => CanDelete ? "Delete this list's completed tasks" : "This list is read-only";

    /// <summary>One header per list, and item ids are positive.</summary>
    public override long Key => -1;

    public override bool LooksLike(TaskListRow other) =>
        other is CompletedHeaderRow h && h.Count == Count && h.Deletable == Deletable && h.IsExpanded == IsExpanded && h.CanDelete == CanDelete;

    /// <summary>What screen readers announce for the row.</summary>
    public override string ToString() => $"{Title}, {(IsExpanded ? "expanded" : "collapsed")}";
}

/// <summary>A heading over the tasks due at about the same time, in a long list ("Overdue", "Tomorrow", …). It can't be selected.</summary>
public sealed class DateHeaderRow(DateGroup group, int count) : TaskListRow
{
    public string Title { get; } = DateGroups.Name(group);

    public string CountText { get; } = count.ToString(CultureInfo.CurrentCulture);

    /// <summary>Below the completed header's, and item ids are positive.</summary>
    public override long Key => -10 - (long)group;

    public override bool LooksLike(TaskListRow other) => other is DateHeaderRow h && h.Key == Key && h.CountText == CountText;

    /// <summary>What screen readers announce for the row.</summary>
    public override string ToString() => $"{Title}, {Phrases.Count(count, "task")}";
}

/// <summary>Picks the task row or a header's template.</summary>
public sealed partial class TaskRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? TaskTemplate { get; set; }

    public DataTemplate? HeaderTemplate { get; set; }

    public DataTemplate? DateHeaderTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        CompletedHeaderRow => HeaderTemplate,
        DateHeaderRow => DateHeaderTemplate,
        _ => TaskTemplate,
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
