using System.Globalization;

namespace Norn.Core.Tasks;

/// <summary>Reminders in words, for the detail pane and quick add's preview (design: "Reminders"). English only.</summary>
public static class ReminderText
{
    /// <summary>The unit TimeSpan has no constant for.</summary>
    internal const long SecondsPerWeek = 7 * TimeSpan.SecondsPerDay;

    /// <summary>
    /// The choices the detail pane offers, relative to the due date (or the start date, for a task
    /// with no due date): at the time, then 5, 15 and 30 minutes, 1 hour and 1 day before.
    /// </summary>
    public static IReadOnlyList<long> PresetOffsets { get; } =
    [
        0,
        -5 * TimeSpan.SecondsPerMinute,
        -15 * TimeSpan.SecondsPerMinute,
        -30 * TimeSpan.SecondsPerMinute,
        -TimeSpan.SecondsPerHour,
        -TimeSpan.SecondsPerDay,
    ];

    /// <summary>"15 minutes before due", "At start time", "1 day after due", or a fixed time: "Fri, Dec 5, 9:00 AM" (in <paramref name="zone"/>).</summary>
    public static string Describe(TaskAlarm alarm, TimeZoneInfo zone, DateOnly today, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(culture);
        if (alarm.AbsoluteUtc is { } absolute)
        {
            if (!StoredDate.TryInstant(absolute, out DateTimeOffset at)) return absolute;
            DateTimeOffset local = TimeZoneInfo.ConvertTime(at, zone);
            return $"{DayText.NearOrDate(DateOnly.FromDateTime(local.DateTime), today, culture)}, {local.ToString("t", culture)}";
        }
        return Relative(alarm.OffsetSeconds ?? 0, alarm.Related == "END" ? "due" : "start");
    }

    /// <summary>"At due time", "30 minutes before due", "2 hours after start".</summary>
    public static string Relative(long offsetSeconds, string anchor)
    {
        if (offsetSeconds == 0) return $"At {anchor} time";
        return $"{Amount(Math.Abs(offsetSeconds))} {(offsetSeconds < 0 ? "before" : "after")} {anchor}";
    }

    /// <summary>The reminder row's label: "None", the one reminder, or "15 minutes before due and 1 more".</summary>
    public static string Summary(IReadOnlyList<TaskAlarm> alarms, TimeZoneInfo zone, DateOnly today, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(alarms);
        return alarms.Count switch
        {
            0 => "None",
            1 => Describe(alarms[0], zone, today, culture),
            var n => $"{Describe(alarms[0], zone, today, culture)} and {n - 1} more",
        };
    }

    /// <summary>"1 week", "2 days", "1 hour", "90 minutes": the largest whole unit (minutes, at least).</summary>
    internal static string Amount(long seconds)
    {
        static string Count(long n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";
        if (seconds % SecondsPerWeek == 0) return Count(seconds / SecondsPerWeek, "week");
        if (seconds % TimeSpan.SecondsPerDay == 0) return Count(seconds / TimeSpan.SecondsPerDay, "day");
        if (seconds % TimeSpan.SecondsPerHour == 0) return Count(seconds / TimeSpan.SecondsPerHour, "hour");
        if (seconds >= TimeSpan.SecondsPerMinute) return Count((seconds + (TimeSpan.SecondsPerMinute / 2)) / TimeSpan.SecondsPerMinute, "minute");
        return Count(seconds, "second");
    }
}
