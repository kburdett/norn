using Norn.Core.Tasks;

namespace Norn.App.ViewModels;

/// <summary>
/// What the main pane shows. Closed (C# 15): every switch over it must handle each kind, so a
/// new kind of view can't be half-supported. Records compare by value, so the sidebar can find
/// the item for the current view again after a reload.
/// </summary>
public closed record TaskView
{
    /// <summary>One task list, subtasks under their parents.</summary>
    public sealed record List(long ListId) : TaskView;

    /// <summary>A smart list across all accounts: Today, Upcoming, Overdue, All.</summary>
    public sealed record Smart(SmartList Kind) : TaskView;

    /// <summary>Open tasks with a category, across all accounts.</summary>
    public sealed record Category(string Name) : TaskView;

    /// <summary>Full-text search results.</summary>
    public sealed record Search(string Query) : TaskView;
}
