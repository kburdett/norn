using System.Globalization;

namespace Norn.Core.Tasks;

/// <summary>How a due date reads in a list, and whether it's overdue.</summary>
public sealed record DueDisplay(string Text, bool IsOverdue, bool IsToday);

/// <summary>
/// Formats a stored due value for display (design: "never lose whether something was date only
/// versus date and time"). A date stays a date. A time with a known instant is shown in local
/// time; a floating time is shown as written.
/// </summary>
public static class DueText
{
    /// <param name="value">The stored value: <c>2026-12-08</c>, <c>2026-12-08T13:00:00</c> or <c>...Z</c>.</param>
    /// <param name="utc">The stored UTC instant, if the value has one.</param>
    /// <param name="now">The current time, in the zone to display in.</param>
    /// <param name="culture">Culture for month and day names, and the clock format.</param>
    public static DueDisplay? Describe(string? value, string? utc, DateTimeOffset now, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (string.IsNullOrEmpty(value)) return null;
        var today = DateOnly.FromDateTime(now.DateTime);

        if (value.Length == 10)
        {
            if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return new DueDisplay(value, false, false);
            return new DueDisplay(Day(date, today, culture), date < today, date == today);
        }

        DateTime local;
        if (utc is not null && DateTimeOffset.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant))
            local = instant.ToOffset(now.Offset).DateTime;
        else if (DateTime.TryParseExact(value.TrimEnd('Z'), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
            local = wall; // floating: the same wall time wherever you are
        else
            return new DueDisplay(value, false, false);

        var day = DateOnly.FromDateTime(local);
        // Tasks.org writes :01 seconds on timed due dates; seconds never show.
        var time = local.ToString(culture.DateTimeFormat.ShortTimePattern, culture);
        return new DueDisplay($"{Day(day, today, culture)}, {time}", local < now.DateTime, day == today);
    }

    private static string Day(DateOnly date, DateOnly today, CultureInfo culture)
    {
        var days = date.DayNumber - today.DayNumber;
        return days switch
        {
            0 => "Today",
            1 => "Tomorrow",
            -1 => "Yesterday",
            > 1 and < 7 => date.ToString("dddd", culture),
            _ when date.Year == today.Year => date.ToString("MMM d", culture),
            _ => date.ToString("MMM d, yyyy", culture),
        };
    }
}
