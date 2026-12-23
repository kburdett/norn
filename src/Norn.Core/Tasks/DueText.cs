using System.Globalization;

namespace Norn.Core.Tasks;

/// <summary>How a due date reads in a list, and whether it's overdue.</summary>
public sealed record DueDisplay(string Text, bool IsOverdue, bool IsToday);

/// <summary>
/// Formats a stored due value for display. A date stays a date; a time is shown in local time
/// (see <see cref="TaskMoment"/>), without seconds.
/// </summary>
public static class DueText
{
    /// <param name="value">The stored value: <c>2026-12-08</c>, <c>2026-12-08T13:00:00</c> or <c>...Z</c>.</param>
    /// <param name="utc">The stored UTC instant, if the value has one.</param>
    /// <param name="now">The current time, in <paramref name="zone"/>.</param>
    /// <param name="zone">The zone to display in.</param>
    /// <param name="culture">Culture for month and day names, and the clock format.</param>
    public static DueDisplay? Describe(string? value, string? utc, DateTimeOffset now, TimeZoneInfo zone, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (string.IsNullOrEmpty(value)) return null;
        TaskMoment? due = TaskMoment.Parse(value, utc, zone);
        if (due is null) return new DueDisplay(value, false, false);

        DateOnly today = DateOnly.FromDateTime(now.DateTime);
        string day = Day(due.Day, today, culture);
        // Tasks.org writes :01 seconds on timed due dates; seconds never show.
        string text = due.LocalTime is { } time ? $"{day}, {time.ToString(culture.DateTimeFormat.ShortTimePattern, culture)}" : day;
        return new DueDisplay(text, due.IsOverdue(now), due.Day == today);
    }

    private static string Day(DateOnly date, DateOnly today, CultureInfo culture)
    {
        int days = date.DayNumber - today.DayNumber;
        return DayText.Near(date, today) ?? days switch
        {
            -1 => "Yesterday",
            > 1 and < 7 => date.ToString("dddd", culture),
            _ when date.Year == today.Year => date.ToString("MMM d", culture),
            _ => date.ToString("MMM d, yyyy", culture),
        };
    }
}
