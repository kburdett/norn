using Norn.Core.Tasks;

namespace Norn.Core.Tests.Tasks;

public sealed class TaskSortTests
{
    private static TaskMoment? Due(string? local, string? utc = null) => TaskMoment.Parse(local, utc, TimeZoneInfo.Utc);

    private static readonly (string Title, int Level, TaskMoment? Due)[] s_tasks =
    [
        ("undated", Priority.None, null),
        ("undated, high", Priority.High, null),
        ("tomorrow", Priority.None, Due("2026-12-01")),
        ("today, low", Priority.Low, Due("2026-11-30")),
        ("Today, high", Priority.High, Due("2026-11-30")),
        ("today at 9", Priority.None, Due("2026-11-30T09:00:00")),
        ("overdue", Priority.None, Due("2026-11-27")),
        ("Also overdue", Priority.None, Due("2026-11-27")),
    ];

    private static IEnumerable<string> Sorted(TaskSort sort) =>
        TaskSorts.Order(s_tasks, sort, t => t.Level, t => t.Due, t => t.Title).Select(t => t.Title);

    /// <summary>On one day, a timed task comes before those due by the end of it.</summary>
    [Fact]
    public void ByDueDateTheEarliestIsFirstAndUndatedLast() => Assert.Equal(
        ["Also overdue", "overdue", "today at 9", "Today, high", "today, low", "tomorrow", "undated, high", "undated"],
        Sorted(TaskSort.DueDate));

    [Fact]
    public void ByPriorityTheHighestIsFirstThenByDueDate() => Assert.Equal(
        ["Today, high", "undated, high", "today, low", "Also overdue", "overdue", "today at 9", "tomorrow", "undated"],
        Sorted(TaskSort.Priority));
}
