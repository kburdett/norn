using System.Globalization;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;

namespace Norn.Core.Ics;

/// <summary>
/// A date or date-time as the item wrote it (design: "never lose whether something was date
/// only versus date and time").
/// </summary>
/// <param name="Value">
/// <c>2026-12-08</c> for a date, <c>2026-12-08T13:00:00</c> for a local or floating date-time,
/// or <c>2026-12-08T18:00:00Z</c> for UTC.
/// </param>
/// <param name="TzId">The TZID, if the value had one.</param>
/// <param name="Utc">The UTC instant (<c>...Z</c>); null for dates, floating times, or a TZID that can't be resolved.</param>
public sealed record IcsDateValue(string Value, string? TzId, string? Utc)
{
    public bool IsDateOnly => Value.Length == 10;
}

/// <summary>The VTODO fields Norn stores in columns for querying and display.</summary>
public sealed record TaskFields(
    string? Summary,
    string? Description,
    string? Status,
    int? Priority,
    IcsDateValue? Due,
    IcsDateValue? Start,
    string? CompletedUtc,
    int? PercentComplete,
    string? ParentUid,
    string? RecurrenceRule,
    IReadOnlyList<string> Categories,
    long? SortOrder)
{
    /// <summary>Not completed or cancelled.</summary>
    public bool IsOpen => Tasks.TodoStatus.IsOpen(Status);

    /// <summary>Open, or ended early by another app (see <see cref="SeriesCompletedEarly"/>): still something to do.</summary>
    public bool NeedsDoing => IsOpen || SeriesCompletedEarly;

    /// <summary>
    /// A repeating task marked completed while its rule still has dates left: what another app
    /// (usually Thunderbird) leaves when it ends the whole series (see <see cref="TaskEdits.IsSeriesCompletedEarly"/>).
    /// </summary>
    public bool SeriesCompletedEarly { get; init; }

    /// <summary>The task's coordinates (GEO), if it has them: Tasks.org syncs a location this way.</summary>
    public Tasks.GeoPoint? Geo { get; init; }

    /// <summary>A place name or address (LOCATION), if another app wrote one.</summary>
    public string? Location { get; init; }

    /// <summary>The reminders Norn can show (display and audio VALARMs with a usable trigger).</summary>
    public IReadOnlyList<Tasks.TaskAlarm> Alarms { get; init; } = [];
}

/// <summary>One CalDAV resource, parsed.</summary>
/// <param name="Uid">The UID of its main component.</param>
/// <param name="Component">The main component type, e.g. <c>VTODO</c> or <c>VEVENT</c>.</param>
/// <param name="Task">The task fields, when the main component is a VTODO.</param>
public sealed record ParsedItem(string? Uid, string? Component, TaskFields? Task);

/// <summary>Extracts what Norn stores in columns from an item's raw iCalendar text.</summary>
public static class IcsItemParser
{
    /// <exception cref="FormatException">The text can't be parsed as iCalendar.</exception>
    public static ParsedItem Parse(string rawIcs)
    {
        Ical.Net.Calendar calendar = IcsCodec.Parse(rawIcs);

        // The main component is the one without RECURRENCE-ID; overrides of single occurrences
        // share its UID (RFC 4791 4.1).
        Todo? todo = calendar.Todos.FirstOrDefault(t => t.RecurrenceIdentifier is null) ?? calendar.Todos.FirstOrDefault();
        if (todo is not null) return new ParsedItem(todo.Uid, "VTODO", ToTaskFields(todo));

        CalendarComponent? other = calendar.Children.OfType<CalendarComponent>()
            .FirstOrDefault(c => c.Name is "VEVENT" or "VJOURNAL");
        return new ParsedItem(other?.Properties.Get<string>("UID"), other?.Name, null);
    }

    private static TaskFields ToTaskFields(Todo todo)
    {
        ICalendarProperty? parent = todo.Properties
            .Where(p => p.Name == "RELATED-TO")
            .FirstOrDefault(p => (p.Parameters.Get("RELTYPE") ?? "PARENT").Equals("PARENT", StringComparison.OrdinalIgnoreCase));

        string? sortOrderText = todo.Properties.FirstOrDefault(p => p.Name == "X-APPLE-SORT-ORDER")?.Value?.ToString();

        return new TaskFields(
            Summary: todo.Summary,
            Description: todo.Description,
            Status: todo.Status,
            Priority: todo.Priority == 0 ? null : todo.Priority,
            Due: ToDateValue(todo.Due),
            Start: ToDateValue(todo.DtStart),
            CompletedUtc: todo.Completed is { } completed ? ToUtc(completed) : null,
            PercentComplete: todo.PercentComplete == 0 && !todo.Properties.ContainsKey("PERCENT-COMPLETE") ? null : todo.PercentComplete,
            ParentUid: parent?.Value?.ToString(),
            RecurrenceRule: todo.RecurrenceRule?.ToString(),
            Categories: todo.Categories.ToList(),
            SortOrder: long.TryParse(sortOrderText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long order) ? order : null)
        {
            SeriesCompletedEarly = IsSeriesCompletedEarly(todo),
            Geo = todo.GeographicLocation is { } geo && Tasks.GeoPoint.IsValid(geo.Latitude, geo.Longitude)
                ? new Tasks.GeoPoint(geo.Latitude, geo.Longitude)
                : null,
            Location = string.IsNullOrWhiteSpace(todo.Location) ? null : todo.Location,
            Alarms = ReadAlarms(todo),
        };
    }

    /// <summary>
    /// The task's reminders. Email and procedure alarms aren't Norn's to send, and Apple's location
    /// alarms (X-APPLE-PROXIMITY, with a placeholder trigger in 1976) never fire by time. REPEAT and
    /// DURATION (repeat the alarm) aren't used: a snooze does that job.
    /// </summary>
    private static List<Tasks.TaskAlarm> ReadAlarms(Todo todo) =>
        todo.Alarms.Select(ReadAlarm).OfType<Tasks.TaskAlarm>().ToList();

    /// <summary>
    /// One VALARM as a reminder Norn shows (and can edit); null for one that isn't Norn's: an
    /// email, procedure or location alarm, or a trigger that can't be read. Editing keeps those as
    /// they are (<see cref="TaskEdits.SetReminders"/>).
    /// </summary>
    internal static Tasks.TaskAlarm? ReadAlarm(Alarm alarm)
    {
        string action = string.IsNullOrEmpty(alarm.Action) ? "DISPLAY" : alarm.Action.ToUpperInvariant();
        if (action is not ("DISPLAY" or "AUDIO") || alarm.Trigger is not { } trigger) return null;
        if (alarm.Properties.ContainsKey("X-APPLE-PROXIMITY")) return null;
        try
        {
            if (trigger.IsRelative && trigger.Duration is { } duration)
            {
                string related = string.Equals(trigger.Related, "END", StringComparison.OrdinalIgnoreCase) ? "END" : "START";
                return new Tasks.TaskAlarm(related, (long)duration.ToTimeSpanUnspecified().TotalSeconds, null, action);
            }
            if (trigger.DateTime is { } at && ToUtc(at) is { } utc && at.Value.Year >= 1980)
                return new Tasks.TaskAlarm(null, null, utc, action);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            // A trigger Ical.Net can't turn into a time: not a reminder Norn can show.
        }
        return null;
    }

    private static bool IsSeriesCompletedEarly(Todo todo)
    {
        if (todo.RecurrenceRule is null || todo.Status != "COMPLETED") return false;
        try
        {
            return TaskRecurrence.HasOccurrencesLeft(todo);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            // A rule Ical.Net can't expand: don't flag what we can't check.
            return false;
        }
    }

    private static IcsDateValue? ToDateValue(CalDateTime? value)
    {
        if (value is null) return null;
        if (!value.HasTime)
            return new IcsDateValue(value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), value.TzId, null);

        bool isUtc = value.IsUtc;
        string local = value.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) + (isUtc ? "Z" : "");
        string? tzId = isUtc ? null : value.TzId;
        string? utc = isUtc || tzId is not null ? ToUtc(value) : null;
        return new IcsDateValue(local, tzId, utc);
    }

    /// <summary>The UTC instant, or null if the TZID can't be resolved.</summary>
    private static string? ToUtc(CalDateTime value)
    {
        try
        {
            return value.AsUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }
}
