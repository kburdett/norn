using System.Globalization;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Norn.Core.Tasks;
using TodoStatus = Norn.Core.Tasks.TodoStatus;

namespace Norn.Core.Ics;

/// <summary>
/// A date or date-time as the item wrote it (design: "What a stored time means"): whether
/// it was a date only, or a date and time, is never lost.
/// </summary>
/// <param name="Value">
/// <c>2026-12-08</c> for a date, <c>2026-12-08T13:00:00</c> for a local or floating date-time,
/// or <c>2026-12-08T18:00:00Z</c> for UTC.
/// </param>
/// <param name="TzId">The TZID, if the value had one.</param>
/// <param name="Utc">The UTC instant (<c>...Z</c>); null for dates, floating times, or a TZID that's neither known nor defined in the item.</param>
public sealed record IcsDateValue(string Value, string? TzId, string? Utc);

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
    public bool IsOpen => TodoStatus.IsOpen(Status);

    /// <summary>Open, or ended early by another app (see <see cref="SeriesCompletedEarly"/>): still something to do.</summary>
    public bool NeedsDoing => IsOpen || SeriesCompletedEarly;

    /// <summary>
    /// A repeating task marked completed while its rule still has dates left: what another app
    /// (usually Thunderbird) leaves when it ends the whole series. Tasks.org would have moved it on
    /// to its next date instead. Thunderbird often adds <c>X-MOZ-GENERATION</c>, but it isn't required.
    /// </summary>
    public bool SeriesCompletedEarly { get; init; }

    /// <summary>It repeats from the day it's completed, not its due date (<see cref="TaskRecurrence.RepeatFromProperty"/>).</summary>
    public bool RepeatsFromCompletion { get; init; }

    /// <summary>The task's coordinates (GEO), if it has them: Tasks.org syncs a location this way.</summary>
    public GeoPoint? Geo { get; init; }

    /// <summary>A place name or address (LOCATION), if another app wrote one.</summary>
    public string? Location { get; init; }

    /// <summary>The reminders Norn can show (display and audio VALARMs with a usable trigger).</summary>
    public IReadOnlyList<TaskAlarm> Alarms { get; init; } = [];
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

        // An item with only overrides of single occurrences is still a task: read the first.
        Todo? todo = TodoRevision.FindMainTodo(calendar) ?? calendar.Todos.FirstOrDefault();
        if (todo is not null) return new ParsedItem(todo.Uid, "VTODO", ToTaskFields(todo));

        CalendarComponent? other = calendar.Children.OfType<CalendarComponent>()
            .FirstOrDefault(c => c.Name is "VEVENT" or "VJOURNAL");
        return new ParsedItem(other?.Properties.Get<string>("UID"), other?.Name, null);
    }

    /// <summary>Whether it's a RELATED-TO that names the task's parent (the default), not a sibling or child.</summary>
    internal static bool IsParentLink(ICalendarProperty property) =>
        property.Name == "RELATED-TO"
        && (property.Parameters.Get("RELTYPE") ?? "PARENT").Equals("PARENT", StringComparison.OrdinalIgnoreCase);

    internal static TaskFields ToTaskFields(Todo todo)
    {
        ICalendarProperty? parent = todo.Properties.FirstOrDefault(IsParentLink);

        string? sortOrderText = todo.Properties.FirstOrDefault(p => p.Name == "X-APPLE-SORT-ORDER")?.Value?.ToString();

        return new TaskFields(
            Summary: todo.Summary,
            Description: todo.Description,
            Status: todo.Status,
            Priority: todo.Priority == 0 ? null : todo.Priority,
            Due: ToDateValue(ItemTimes.Due(todo), todo.Calendar),
            Start: ToDateValue(todo.DtStart, todo.Calendar),
            CompletedUtc: todo.Completed is { } completed ? ToUtc(completed, todo.Calendar) : null,
            PercentComplete: todo.PercentComplete == 0 && !todo.Properties.ContainsKey("PERCENT-COMPLETE") ? null : todo.PercentComplete,
            ParentUid: parent?.Value?.ToString(),
            RecurrenceRule: todo.RecurrenceRule?.ToString(),
            Categories: todo.Categories.ToList(),
            SortOrder: long.TryParse(sortOrderText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long order) ? order : null)
        {
            SeriesCompletedEarly = IsSeriesCompletedEarly(todo),
            RepeatsFromCompletion = TaskRecurrence.RepeatsFromCompletion(todo),
            Geo = todo.GeographicLocation is { } geo && GeoPoint.IsValid(geo.Latitude, geo.Longitude)
                ? new GeoPoint(geo.Latitude, geo.Longitude)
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
    private static List<TaskAlarm> ReadAlarms(Todo todo) =>
        todo.Alarms.Select(ReadAlarm).OfType<TaskAlarm>().ToList();

    /// <summary>
    /// One VALARM as a reminder Norn shows (and can edit); null for one that isn't Norn's: an
    /// email, procedure or location alarm, or a trigger that can't be read. Editing keeps those as
    /// they are (<see cref="TaskEdits.SetReminders"/>).
    /// </summary>
    internal static TaskAlarm? ReadAlarm(Alarm alarm)
    {
        string action = string.IsNullOrEmpty(alarm.Action) ? "DISPLAY" : alarm.Action.ToUpperInvariant();
        if (action is not ("DISPLAY" or "AUDIO") || alarm.Trigger is not { } trigger) return null;
        if (alarm.Properties.ContainsKey("X-APPLE-PROXIMITY")) return null;
        try
        {
            if (trigger.IsRelative && trigger.Duration is { } duration)
            {
                string related = string.Equals(trigger.Related, "END", StringComparison.OrdinalIgnoreCase) ? "END" : "START";
                return new TaskAlarm(related, (long)duration.ToTimeSpanUnspecified().TotalSeconds, null, action);
            }
            if (trigger.DateTime is { } at && ToUtc(at, alarm.Calendar) is { } utc && at.Value.Year >= 1980)
                return new TaskAlarm(null, null, utc, action);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            // A trigger Ical.Net can't turn into a time: not a reminder Norn can show.
        }
        return null;
    }

    private static bool IsSeriesCompletedEarly(Todo todo)
    {
        if (todo.RecurrenceRule is null || todo.Status != TodoStatus.Completed) return false;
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

    private static IcsDateValue? ToDateValue(CalDateTime? value, Ical.Net.Calendar? calendar)
    {
        if (value is null) return null;
        if (!value.HasTime)
            return new IcsDateValue(StoredDate.Day(value.Value), value.TzId, null);

        bool isUtc = value.IsUtc;
        string local = StoredDate.WallTime(value.Value) + (isUtc ? "Z" : "");
        string? tzId = isUtc ? null : value.TzId;
        string? utc = isUtc || tzId is not null ? ToUtc(value, calendar) : null;
        return new IcsDateValue(local, tzId, utc);
    }

    private static string? ToUtc(CalDateTime value, Ical.Net.Calendar? calendar) =>
        ItemTimes.ToUtc(value, calendar) is { } utc ? StoredDate.Instant(utc) : null;
}
