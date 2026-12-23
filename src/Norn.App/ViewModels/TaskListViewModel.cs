using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>A task list in the sidebar.</summary>
public sealed partial class TaskListViewModel(TaskListSummary list)
{
    public long Id { get; } = list.Id;

    public string Name { get; } = list.Name;

    public long AccountId { get; } = list.AccountId;

    public string AccountName { get; } = list.AccountName;

    public int OpenTasks { get; } = list.OpenTasks;

    public bool IsReadOnly { get; } = list.IsReadOnly;

    /// <summary>The list's own color, as the server has it; empty if it has none.</summary>
    public string Color { get; } = list.Color ?? "";

    /// <summary>The list's name: what screen readers announce for it in a picker.</summary>
    public override string ToString() => Name;
}
