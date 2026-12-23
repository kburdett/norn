using Norn.Core.Ics;

namespace Norn.Core.Tasks;

/// <summary>Moving a task to another day in one step ("Due tomorrow"), without touching its times.</summary>
public static class Reschedule
{
    /// <summary>
    /// The start and due dates after moving the due date to <paramref name="day"/>. The due time
    /// stays. A repeating task's start moves along, since the gap between the two carries over to
    /// every later date; a one-off's start moves only if it would otherwise come after the due date.
    /// </summary>
    public static (TaskDate? Start, TaskDate Due) To(TaskDate? start, TaskDate? due, DateOnly day, bool repeats)
    {
        TaskDate moved = new(day, due?.Time);
        if (start is null || !(StartsAfter(start, moved) || (repeats && due is not null))) return (start, moved);

        TaskDate shifted = start with { Day = due is null ? day : start.Day.AddDays(day.DayNumber - due.Day.DayNumber) };
        return (StartsAfter(shifted, moved) ? moved : shifted, moved);
    }

    /// <summary>Start after due: compared by day, and by time too when both have one.</summary>
    public static bool StartsAfter(TaskDate? start, TaskDate? due)
    {
        if (start is null || due is null) return false;
        if (start.Day != due.Day) return start.Day > due.Day;
        return start.Time is { } s && due.Time is { } d && s > d;
    }

    /// <summary>The Monday after <paramref name="today"/>, as quick add reads "next week".</summary>
    public static DateOnly NextWeek(DateOnly today) => today.AddDays(((int)DayOfWeek.Monday - (int)today.DayOfWeek + 6) % 7 + 1);
}
