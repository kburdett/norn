using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using Norn.Core.Tasks;
using TodoStatus = Norn.Core.Tasks.TodoStatus;

namespace Norn.Core.Ics;

/// <summary>A field both sides changed differently: the server's value won, and the local one is kept.</summary>
/// <param name="Field">The field group's name (see <see cref="TaskMerge.FieldName"/>), e.g. "Title".</param>
/// <param name="Local">The local value as iCalendar lines (empty if removed locally).</param>
/// <param name="Server">The server's value (empty if removed on the server).</param>
public sealed record MergeConflict(string Field, string Local, string Server);

/// <summary>The merged text, and the fields where the server's value replaced a local change.</summary>
public sealed record MergeResult(string Ics, IReadOnlyList<MergeConflict> Conflicts);

/// <summary>
/// Three-way merge of a task (design: "Conflicts"): <c>base</c> is the server version a local
/// change was made to, <c>local</c> is Norn's version, <c>server</c> is the server's version now.
/// Field by field:
/// <list type="bullet">
/// <item>changed on one side only: that side's value;</item>
/// <item>changed on both sides the same way: that value;</item>
/// <item>changed on both sides differently: the server's value, reported as a conflict so the
/// local value can be shown and applied later.</item>
/// </list>
/// Related properties merge as one field so they stay consistent: completion (STATUS, COMPLETED,
/// PERCENT-COMPLETE), schedule (DTSTART, DUE, DURATION, RRULE, RDATE, EXDATE, the repeat-from
/// marker) and reminders (VALARMs). DTSTAMP, LAST-MODIFIED and SEQUENCE are bookkeeping: the result
/// gets a fresh stamp and a SEQUENCE above both sides'. Every other property, X- properties
/// included, is a field of its own, so other apps' data survives a merge. The result is built from
/// the server's calendar, so its other components (time zones, overrides) are kept.
/// </summary>
public static class TaskMerge
{
    private static readonly HashSet<string> s_bookkeeping = new(StringComparer.OrdinalIgnoreCase) { "DTSTAMP", "LAST-MODIFIED", "SEQUENCE" };

    private static readonly Dictionary<string, string> s_groups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["STATUS"] = Field.Completion,
        ["COMPLETED"] = Field.Completion,
        ["PERCENT-COMPLETE"] = Field.Completion,
        ["DTSTART"] = Field.Schedule,
        ["DUE"] = Field.Schedule,
        ["DURATION"] = Field.Schedule,
        ["RRULE"] = Field.Schedule,
        ["RDATE"] = Field.Schedule,
        ["EXDATE"] = Field.Schedule,
        [TaskRecurrence.RepeatFromProperty] = Field.Schedule,
        ["SUMMARY"] = Field.Title,
        ["DESCRIPTION"] = Field.Notes,
        ["PRIORITY"] = Field.Priority,
        ["CATEGORIES"] = Field.Categories,
        ["RELATED-TO"] = Field.Parent,
        ["GEO"] = Field.Location,
        ["LOCATION"] = Field.Location,
    };

    /// <summary>The field groups' names, as shown to the user and stored with a conflict copy.</summary>
    private static class Field
    {
        public const string Completion = "Completion";
        public const string Schedule = "Dates and repeat";
        public const string Title = "Title";
        public const string Notes = "Notes";
        public const string Priority = "Priority";
        public const string Categories = "Categories";
        public const string Parent = "Parent task";
        public const string Location = "Location";
        public const string Reminders = "Reminders";
    }

    /// <summary>The user-facing name of the field a property belongs to ("Title", "Dates and repeat", or the property's own name).</summary>
    public static string FieldName(string propertyName) => s_groups.TryGetValue(propertyName, out string? group) ? group : propertyName;

    /// <summary>
    /// A field's value in words, for showing a conflict: "Pay water bill", "High priority",
    /// "Due 2026-12-04 · Every week", "Completed", "2 reminders", "(none)". Times are in <paramref name="zone"/>.
    /// </summary>
    public static string DescribeField(string ics, string field, TimeZoneInfo zone, System.Globalization.CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(culture);
        TaskFields task;
        Todo todo;
        try
        {
            todo = MainTodo(IcsCodec.Parse(ics));
            task = IcsItemParser.ToTaskFields(todo);
        }
        catch (FormatException)
        {
            return "(unreadable)";
        }

        static string OrNone(string? text) => string.IsNullOrWhiteSpace(text) ? "(none)" : text;
        return field switch
        {
            Field.Title => OrNone(task.Summary),
            Field.Notes => task.Description is { Length: > 80 } notes ? notes[..80] + "…" : OrNone(task.Description),
            Field.Priority => Priority.Describe(Priority.Level(task.Priority)),
            Field.Categories => task.Categories.Count == 0 ? "(none)" : string.Join(", ", task.Categories),
            Field.Completion => task.Status switch { TodoStatus.Completed => "Completed", TodoStatus.Cancelled => "Cancelled", _ => "Not completed" },
            Field.Schedule => OrNone(string.Join(" · ", new[]
            {
                task.Start is { } s ? "Starts " + DescribeDate(s, zone) : null,
                task.Due is { } d ? "Due " + DescribeDate(d, zone) : null,
                task.RecurrenceRule is { } r ? RecurrenceText.Describe(r, culture, zone, task.RepeatsFromCompletion) : null,
            }.Where(p => p is not null))),
            Field.Reminders => todo.Alarms.Count switch { 0 => "(none)", 1 => "1 reminder", var n => $"{n} reminders" },
            Field.Parent => OrNone(task.ParentUid),
            Field.Location => OrNone(string.Join(" · ", new[] { task.Geo?.ToString(), task.Location }.Where(p => p is not null))),
            _ => OrNone(string.Join(", ", todo.Properties.Where(p => FieldName(p.Name) == field).Select(p => p.Value?.ToString()))),
        };
    }

    /// <summary>"2026-12-04" or "2026-12-04 17:00", with seconds if there are any: they can be all that differs.</summary>
    private static string DescribeDate(IcsDateValue value, TimeZoneInfo zone) => TaskMoment.Parse(value.Value, value.Utc, zone) switch
    {
        null => value.Value,
        { LocalTime: { } time } =>
            time.ToString(time.Second == 0 ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
        TaskMoment moment => moment.Day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <exception cref="FormatException">One of the versions can't be parsed.</exception>
    public static MergeResult Merge(string? baseIcs, string localIcs, string serverIcs, DateTimeOffset now)
    {
        Todo? baseTodo = baseIcs is null ? null : MainTodo(IcsCodec.Parse(baseIcs));
        Todo local = MainTodo(IcsCodec.Parse(localIcs));
        Calendar serverCalendar = IcsCodec.Parse(serverIcs);
        Todo server = MainTodo(serverCalendar);
        Calendar localCalendar = (Calendar)local.Parent!;

        Dictionary<string, List<string>> baseFields = Fields(baseTodo);
        Dictionary<string, List<string>> localFields = Fields(local);
        Dictionary<string, List<string>> serverFields = Fields(server);
        List<MergeConflict> conflicts = new();

        IEnumerable<string> names = localFields.Keys.Concat(serverFields.Keys).Concat(baseFields.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal);
        foreach (string field in names)
        {
            string b = Text(baseFields, field);
            string l = Text(localFields, field);
            string s = Text(serverFields, field);
            if (l == s || l == b) continue; // the server's value stands
            if (s == b)
            {
                TakeLocal(server, local, field, serverCalendar, localCalendar);
                continue;
            }
            conflicts.Add(new MergeConflict(field, l, s)); // both changed: server wins, local kept aside
        }

        server.Sequence = Math.Max(local.Sequence, server.Sequence);
        TodoRevision.Stamp(server, now);
        return new MergeResult(IcsCodec.Serialize(serverCalendar), conflicts);
    }

    /// <summary>
    /// "Use mine" for a conflict copy: puts <paramref name="localIcs"/>'s values for
    /// <paramref name="fields"/> into <paramref name="currentIcs"/> (everything else stays as it is now).
    /// </summary>
    public static string ApplyLocal(string currentIcs, string localIcs, IReadOnlyCollection<string> fields, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(fields);
        Calendar calendar = IcsCodec.Parse(currentIcs);
        Todo current = MainTodo(calendar);
        Todo local = MainTodo(IcsCodec.Parse(localIcs));
        foreach (string field in fields) TakeLocal(current, local, field, calendar, (Calendar)local.Parent!);
        TodoRevision.Stamp(current, now);
        return IcsCodec.Serialize(calendar);
    }

    /// <summary>Replaces <paramref name="field"/> in <paramref name="target"/> with <paramref name="source"/>'s, copying any time zone it needs.</summary>
    private static void TakeLocal(Todo target, Todo source, string field, Calendar targetCalendar, Calendar sourceCalendar)
    {
        if (field == Field.Reminders)
        {
            foreach (Alarm alarm in target.Alarms.ToList()) target.Alarms.Remove(alarm);
            foreach (Alarm alarm in source.Alarms) target.Alarms.Add(alarm.Copy<Alarm>()!);
            return;
        }

        foreach (ICalendarProperty property in target.Properties.Where(p => FieldName(p.Name) == field).ToList()) target.Properties.Remove(property);
        foreach (ICalendarProperty property in source.Properties.Where(p => FieldName(p.Name) == field))
        {
            target.Properties.Add(property.Copy<CalendarProperty>());
            if (property.Parameters.Get("TZID") is { } tzId && !targetCalendar.TimeZones.Any(z => z.TzId == tzId)
                && sourceCalendar.TimeZones.FirstOrDefault(z => z.TzId == tzId) is { } zone)
            {
                targetCalendar.TimeZones.Add(zone.Copy<VTimeZone>()!);
            }
        }
    }

    /// <summary>Each field's properties, serialized and sorted (so order and line folding don't matter).</summary>
    private static Dictionary<string, List<string>> Fields(Todo? todo)
    {
        Dictionary<string, List<string>> fields = new(StringComparer.OrdinalIgnoreCase);
        if (todo is null) return fields;
        PropertySerializer properties = new();
        foreach (ICalendarProperty property in todo.Properties)
        {
            if (s_bookkeeping.Contains(property.Name) || property.Name.Equals("UID", StringComparison.OrdinalIgnoreCase)) continue;
            Add(fields, FieldName(property.Name), properties.SerializeToString(property) ?? "");
        }
        ComponentSerializer components = new();
        foreach (Alarm alarm in todo.Alarms) Add(fields, Field.Reminders, components.SerializeToString(alarm) ?? "");
        return fields;
    }

    private static void Add(Dictionary<string, List<string>> fields, string field, string text)
    {
        if (!fields.TryGetValue(field, out List<string>? list)) fields[field] = list = [];
        list.Add(text.TrimEnd('\r', '\n'));
    }

    private static string Text(Dictionary<string, List<string>> fields, string field) =>
        fields.TryGetValue(field, out List<string>? values) ? string.Join("\r\n", values.Order(StringComparer.Ordinal)) : "";

    private static Todo MainTodo(Calendar calendar) => TodoRevision.MainTodo(calendar, "merge");
}
