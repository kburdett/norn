using System.Globalization;

namespace Norn.Core.Tasks;

/// <summary>
/// One reminder (VALARM) as written: relative to the task's start or due date, or at a fixed
/// time. When it fires is worked out when scheduling (<see cref="Reminders.TriggerAt"/>), so
/// floating times and daylight saving changes come out right.
/// </summary>
/// <param name="Related"><c>START</c> or <c>END</c> (the due date) for a relative reminder; null for a fixed time.</param>
/// <param name="OffsetSeconds">For a relative reminder: seconds after (negative: before) that date.</param>
/// <param name="AbsoluteUtc">For a fixed time: the instant, ISO 8601 UTC.</param>
/// <param name="Action"><c>DISPLAY</c> or <c>AUDIO</c> (both are shown as a notification).</param>
public sealed record TaskAlarm(string? Related, long? OffsetSeconds, string? AbsoluteUtc, string Action);

/// <summary>When reminders fire (design: "Reminders").</summary>
public static class Reminders
{
    /// <summary>
    /// A date-only start or due date counts as 9:00 in the morning for reminders: "30 minutes
    /// before" a task due Friday means 8:30 on Friday, not 23:30 on Thursday.
    /// </summary>
    public static readonly TimeOnly DateOnlyTime = new(9, 0);

    /// <summary>
    /// When <paramref name="alarm"/> fires, given the task's stored start and due values; null if
    /// it can't (a reminder relative to a date the task doesn't have).
    /// </summary>
    public static DateTimeOffset? TriggerAt(
        TaskAlarm alarm, string? due, string? dueUtc, string? start, string? startUtc, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        ArgumentNullException.ThrowIfNull(zone);
        if (alarm.AbsoluteUtc is { } absolute)
            return DateTimeOffset.TryParse(absolute, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at) ? at : null;

        DateTimeOffset? anchor = alarm.Related == "END" ? Instant(due, dueUtc, zone) : Instant(start, startUtc, zone);
        return anchor?.AddSeconds(alarm.OffsetSeconds ?? 0);
    }

    /// <summary>A stored start or due value as an instant: its UTC time, or a wall time in <paramref name="zone"/>.</summary>
    internal static DateTimeOffset? Instant(string? value, string? utc, TimeZoneInfo zone)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (utc is not null && DateTimeOffset.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset instant))
            return instant;

        DateTime wall;
        if (value.Length == 10 && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
            wall = day.ToDateTime(DateOnlyTime);
        else if (value.EndsWith('Z') && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset z))
            return z;
        else if (!DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out wall))
            return null;

        // A wall time skipped by a daylight saving change moves on by the gap.
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// What to show now: reminders that came due after <paramref name="checkedUntil"/> (the last
    /// time Norn looked, so each fires once, including those missed while Norn was closed) up to
    /// <paramref name="now"/>, plus snoozes that have run out. Oldest first.
    /// </summary>
    public static IReadOnlyList<T> Due<T>(IEnumerable<T> items, Func<T, DateTimeOffset?> fireAt, DateTimeOffset checkedUntil, DateTimeOffset now) =>
        items.Select(i => (Item: i, At: fireAt(i)))
            .Where(x => x.At is { } at && at > checkedUntil && at <= now)
            .OrderBy(x => x.At)
            .Select(x => x.Item)
            .ToList();

    /// <summary>The next time anything fires after <paramref name="now"/>, to set the timer for; null if nothing will.</summary>
    public static DateTimeOffset? Next<T>(IEnumerable<T> items, Func<T, DateTimeOffset?> fireAt, DateTimeOffset now) =>
        items.Select(fireAt).Where(at => at > now).Min();
}
