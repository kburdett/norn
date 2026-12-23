using System.Globalization;

namespace Norn.Core.Tasks;

/// <summary>How a day reads next to today, shared by due dates, reminders and quick add's preview.</summary>
internal static class DayText
{
    /// <summary>"Today" or "Tomorrow"; null for any other day.</summary>
    public static string? Near(DateOnly day, DateOnly today) => (day.DayNumber - today.DayNumber) switch
    {
        0 => "Today",
        1 => "Tomorrow",
        _ => null,
    };

    /// <summary>"Today", "Tomorrow", "Fri, Dec 4", or "Mon, Jan 4, 2027" in another year.</summary>
    public static string NearOrDate(DateOnly day, DateOnly today, CultureInfo culture) =>
        Near(day, today) ?? day.ToString(day.Year == today.Year ? "ddd, MMM d" : "ddd, MMM d, yyyy", culture);
}
