using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Evaluation;

namespace Norn.Core.Ics;

/// <summary>
/// What an item's times mean: the instant of a time in any zone, including one only the item
/// itself defines (a VTIMEZONE with a TZID that isn't a known zone's).
/// </summary>
internal static class ItemTimes
{
    /// <summary>More changes than any real zone has had: a limit on a VTIMEZONE's rules.</summary>
    private const int MostChanges = 20_000;

    /// <summary>
    /// When the task is due: DUE, or DTSTART plus DURATION (RFC 5545 allows either). A date plus a
    /// duration is a date.
    /// </summary>
    public static CalDateTime? Due(Todo todo)
    {
        if (todo.Due is { } due) return due;
        if (todo.DtStart is not { } start || todo.Duration is not { } duration || duration.Sign < 0) return null;
        try
        {
            TimeSpan length = duration.ToTimeSpanUnspecified();
            if (!start.HasTime) return new CalDateTime(DateOnly.FromDateTime(start.Value).AddDays((int)length.TotalDays));
            return IsKnownZone(start) ? start.Add(duration) : new CalDateTime(start.Value + length, start.TzId);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException)
        {
            return null; // out of range
        }
    }

    /// <summary>The instant, in UTC; null if the time's zone is neither known nor defined in <paramref name="calendar"/>.</summary>
    public static DateTime? ToUtc(CalDateTime value, Calendar? calendar)
    {
        try
        {
            return value.AsUtc;
        }
        catch (Exception ex) when (IsUnknownZone(ex))
        {
            if (Definition(value.TzId, calendar) is not { } zone || OffsetAt(zone, value.Value) is not { } offset) return null;
            return DateTime.SpecifyKind(value.Value - offset, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// <paramref name="value"/> as a wall time in <paramref name="like"/>'s zone, to compare the two
    /// as they're written. A time that can't be converted (floating, or in an unknown zone) stays as it is.
    /// </summary>
    public static DateTime WallTimeLike(CalDateTime like, CalDateTime value, Calendar? calendar)
    {
        if (!value.HasTime || !like.HasTime || like.TzId is not { } tzId || value.TzId is null || value.TzId == tzId) return value.Value;
        if (ToUtc(value, calendar) is not { } utc) return value.Value;
        if (IsKnownZone(like)) return InZone(utc, tzId);
        if (Definition(tzId, calendar) is not { } zone) return value.Value;

        // The offset depends on the wall time it gives, so settle on one: right after two rounds,
        // except within an hour or so of a change.
        DateTime wall = utc;
        for (int i = 0; i < 2 && OffsetAt(zone, wall) is { } offset; i++) wall = utc + offset;
        return DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
    }

    /// <summary>A UTC time as a wall time in a known zone.</summary>
    public static DateTime InZone(DateTime utc, string tzId) => new CalDateTime(utc, "UTC").ToTimeZone(tzId).Value;

    /// <summary>The time needs no VTIMEZONE to be understood: it's floating, UTC, or in a zone with a known ID.</summary>
    public static bool IsKnownZone(CalDateTime value)
    {
        try
        {
            _ = value.AsUtc;
            return true;
        }
        catch (Exception ex) when (IsUnknownZone(ex))
        {
            return false;
        }
    }

    private static bool IsUnknownZone(Exception ex) => ex is ArgumentException or InvalidOperationException or KeyNotFoundException;

    private static VTimeZone? Definition(string? tzId, Calendar? calendar) =>
        tzId is null ? null : calendar?.TimeZones.FirstOrDefault(z => z.TzId == tzId);

    /// <summary>
    /// The offset a VTIMEZONE gives a wall time: that of its latest change (STANDARD or DAYLIGHT)
    /// at or before it. Null if it defines none, or its rules can't be read.
    /// </summary>
    private static TimeSpan? OffsetAt(VTimeZone zone, DateTime wall)
    {
        try
        {
            (DateTime At, TimeSpan From, TimeSpan To)? latest = null, first = null;
            foreach (VTimeZoneInfo part in zone.Children.OfType<VTimeZoneInfo>())
            {
                if (part.Properties.Get<CalDateTime>("DTSTART") is not { } start
                    || part.Properties.Get<UtcOffset>("TZOFFSETFROM") is not { } from || part.Properties.Get<UtcOffset>("TZOFFSETTO") is not { } to) continue;
                if (first is null || start.Value < first.Value.At) first = (start.Value, from.Offset, to.Offset);
                foreach (DateTime at in Changes(part, start.Value, from.Offset).TakeWhile(at => at <= wall))
                    if (latest is null || at > latest.Value.At) latest = (at, from.Offset, to.Offset);
            }
            // Before the first change, the offset is the one it changed from.
            if (latest is not { } change) return first?.From;
            // A time the clocks skip counts from the offset before the change (RFC 5545 3.3.5).
            return wall < change.At + (change.To - change.From) ? change.From : change.To;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or OverflowException or EvaluationException)
        {
            return null;
        }
    }

    /// <summary>When a STANDARD or DAYLIGHT part takes effect, in order, in the wall time before each change.</summary>
    private static IEnumerable<DateTime> Changes(VTimeZoneInfo part, DateTime start, TimeSpan from)
    {
        Todo probe = new() { DtStart = new CalDateTime(start, null) };
        if (part.Properties.Get<RecurrenceRule>("RRULE")?.ToString() is { } text)
        {
            RecurrenceRule rule = new(text);
            if (rule.Until is { IsUtc: true } until) rule.Until = new CalDateTime(DateTime.SpecifyKind(until.Value + from, DateTimeKind.Unspecified), null);
            probe.RecurrenceRule = rule;
        }
        else
        {
            // A list of dates (RDATE) rather than a rule, or just the one change.
            return part.RecurrenceDates.GetAllDates().Select(d => d.Value).Append(start).Order();
        }
        Calendar calendar = new();
        calendar.Todos.Add(probe);
        return probe.GetOccurrences(probe.DtStart, TaskRecurrence.Patience).Take(MostChanges).Select(o => o.Period.StartTime.Value).Prepend(start);
    }
}
