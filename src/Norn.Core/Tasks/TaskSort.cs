namespace Norn.Core.Tasks;

/// <summary>What a view's tasks are sorted by, chosen for each view (design: "Sorting").</summary>
public enum TaskSort
{
    /// <summary>The highest first; tasks with the same priority by due date.</summary>
    Priority,

    /// <summary>The earliest first, undated last; tasks due at the same time by priority.</summary>
    DueDate,
}

public static class TaskSorts
{
    /// <summary>Sorted by <paramref name="sort"/>, then by the other one, then by title.</summary>
    /// <param name="level">The task's priority level (see <see cref="Priority.Level"/>).</param>
    public static IEnumerable<T> Order<T>(
        IEnumerable<T> tasks, TaskSort sort, Func<T, int> level, Func<T, TaskMoment?> due, Func<T, string?> title)
    {
        IOrderedEnumerable<T> sorted = sort == TaskSort.DueDate
            ? tasks.OrderBy(When).ThenByDescending(level)
            : tasks.OrderByDescending(level).ThenBy(When);
        return sorted.ThenBy(title, StringComparer.CurrentCultureIgnoreCase);

        DateTime When(T task) => due(task)?.SortKey ?? DateTime.MaxValue;
    }

    /// <summary>"Priority" or "Due date"</summary>
    public static string Name(TaskSort sort) => sort == TaskSort.DueDate ? "Due date" : "Priority";
}
