namespace Norn.Core.Tasks;

/// <summary>When a task is due, for the headings in long lists. In the order they're shown.</summary>
public enum DateGroup
{
    Overdue,
    Today,
    Tomorrow,

    /// <summary>After tomorrow, up to where the Upcoming list ends.</summary>
    NextSevenDays,

    Later,
    NoDate,
}

public static class DateGroups
{
    public static DateGroup Of(TaskMoment? due, DateTimeOffset now)
    {
        if (due is null) return DateGroup.NoDate;
        if (due.IsOverdue(now)) return DateGroup.Overdue; // a timed task from today can be, too
        return (due.Day.DayNumber - DateOnly.FromDateTime(now.DateTime).DayNumber) switch
        {
            <= 0 => DateGroup.Today,
            1 => DateGroup.Tomorrow,
            <= SmartLists.UpcomingDays => DateGroup.NextSevenDays,
            _ => DateGroup.Later,
        };
    }

    public static string Name(DateGroup group) => group switch
    {
        DateGroup.NextSevenDays => "Next 7 days",
        DateGroup.NoDate => "No date",
        _ => group.ToString(),
    };
}
