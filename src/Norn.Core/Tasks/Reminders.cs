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
            return StoredDate.TryInstant(absolute, out DateTimeOffset at) ? at : null;

        DateTimeOffset? anchor = alarm.Related == "END" ? Instant(due, dueUtc, zone) : Instant(start, startUtc, zone);
        if (anchor is not { } from) return null;

        // Whole days are days on the calendar, whatever the clocks do in between: "1 day before" 9:00 is 9:00.
        long seconds = alarm.OffsetSeconds ?? 0;
        long days = seconds / TimeSpan.SecondsPerDay;
        try
        {
            if (days != 0) from = LocalTimes.AtWall(TimeZoneInfo.ConvertTime(from, zone).DateTime.AddDays(days), zone);
            return from.AddSeconds(seconds % TimeSpan.SecondsPerDay);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // before the first year there is, or after the last
        }
    }

    /// <summary>
    /// A stored start or due value as an instant: the same moment as shown, with a date-only value at
    /// <see cref="DateOnlyTime"/> in <paramref name="zone"/>.
    /// </summary>
    internal static DateTimeOffset? Instant(string? value, string? utc, TimeZoneInfo zone)
    {
        if (TaskMoment.Parse(value, utc, zone) is not { } moment) return null;
        return moment.At ?? LocalTimes.AtWall(moment.Day.ToDateTime(DateOnlyTime), zone);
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
