using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>The main window: the task lists in the sidebar, and the selected list's tasks.</summary>
public sealed partial class MainViewModel(PimStore store, TimeProvider clock) : ObservableObject
{
    /// <summary>Every task list, grouped by account (the order the sidebar shows them in).</summary>
    public ObservableCollection<TaskListViewModel> Lists { get; } = [];

    /// <summary>The selected list's tasks, subtasks under their parents.</summary>
    public ObservableCollection<TaskRowViewModel> Tasks { get; } = [];

    [ObservableProperty]
    public partial string Heading { get; set; } = "Norn";

    [ObservableProperty]
    public partial string Subheading { get; set; } = "";

    /// <summary>Shown instead of the list when there's nothing to show.</summary>
    [ObservableProperty]
    public partial string? EmptyMessage { get; set; }

    public void Load()
    {
        Lists.Clear();
        foreach (var list in store.GetTaskLists()) Lists.Add(new TaskListViewModel(list));
        if (Lists.Count == 0)
        {
            Heading = "Norn";
            Subheading = "";
            EmptyMessage = "No accounts yet. Adding a CalDAV account comes in the next step of milestone 2.";
        }
    }

    public void Show(TaskListViewModel list)
    {
        ArgumentNullException.ThrowIfNull(list);
        var now = clock.GetLocalNow();
        var tasks = store.GetTasks(list.Id);

        Tasks.Clear();
        foreach (var (task, depth) in TaskTree.Flatten(tasks, t => t.Uid, t => t.ParentUid))
            Tasks.Add(new TaskRowViewModel(task, depth, now, CultureInfo.CurrentCulture));

        Heading = list.Name;
        var open = tasks.Count(t => t.Status is not ("COMPLETED" or "CANCELLED"));
        Subheading = $"{open} open" + (tasks.Count > open ? $", {tasks.Count - open} completed" : "") + $" · {list.AccountName}";
        EmptyMessage = Tasks.Count == 0 ? "No tasks in this list." : null;
    }
}
