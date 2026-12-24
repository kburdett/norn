namespace Norn.Core.Tasks;

/// <summary>The built-in lists across all accounts (design: "UI and UX"), in the sidebar's order.</summary>
public enum SmartList
{
    /// <summary>Open tasks due today or earlier, overdue first.</summary>
    Today,

    /// <summary>Open tasks due in the next 7 days, from tomorrow.</summary>
    Upcoming,

    /// <summary>Open tasks past their due date (or due time).</summary>
    Overdue,

    /// <summary>Open tasks that have started (start date reached, or none).</summary>
    Started,

    /// <summary>Every open task.</summary>
    All,
}

/// <summary>What each smart list includes, and in what order.</summary>
public static class SmartLists
{
    public const int UpcomingDays = 7;

    /// <param name="list">The smart list.</param>
    /// <param name="isOpen">The task isn't completed or cancelled.</param>
    /// <param name="due">When it's due, or null.</param>
    /// <param name="start">When it starts (DTSTART), or null.</param>
    /// <param name="now">The current local time.</param>
    public static bool Includes(SmartList list, bool isOpen, TaskMoment? due, TaskMoment? start, DateTimeOffset now)
    {
        if (!isOpen) return false;
        DateOnly today = DateOnly.FromDateTime(now.DateTime);
        return list switch
        {
            SmartList.Today => due is not null && due.Day <= today,
            SmartList.Upcoming => due is not null && due.Day > today && due.Day <= today.AddDays(UpcomingDays),
            SmartList.Overdue => due is not null && due.IsOverdue(now),
            SmartList.Started => HasStarted(start, now),
            SmartList.All => true,
            _ => throw new ArgumentOutOfRangeException(nameof(list)),
        };
    }

    /// <summary>
    /// A task has started if it has no start date, or its start has arrived: a date-only start
    /// from that day on, a timed start once its time is reached.
    /// </summary>
    public static bool HasStarted(TaskMoment? start, DateTimeOffset now) => start is null || start.HasArrived(now);

    /// <summary>Earliest due first, undated last, then by title.</summary>
    public static IEnumerable<T> Order<T>(IEnumerable<T> tasks, Func<T, TaskMoment?> due, Func<T, string?> title) =>
        tasks.OrderBy(t => due(t) is null)
            .ThenBy(t => due(t)?.SortKey ?? DateTime.MaxValue)
            .ThenBy(t => title(t), StringComparer.CurrentCultureIgnoreCase);
}
