using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Norn.Core.Tasks;

namespace Norn.Core.Ics;

/// <summary>
/// The edits Norn makes to a task's iCalendar text (ADR 0003: through Ical.Net's model). Each
/// takes the item's current text and returns the new text. Every edit bumps SEQUENCE and sets
/// DTSTAMP and LAST-MODIFIED; nothing else changes unless the edit says so.
/// </summary>
public static class TaskEdits
{
    /// <summary>PRODID for objects Norn creates. Edits keep the creating client's PRODID.</summary>
    public const string ProductId = "-//Norn//Norn//EN";

    /// <summary>A new task (one VTODO in its own VCALENDAR, as CalDAV stores it).</summary>
    public static string NewTask(string uid, string summary, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(uid);
        ArgumentNullException.ThrowIfNull(summary);
        CalDateTime stamp = Utc(now);
        Calendar calendar = new() { ProductId = ProductId };
        calendar.Todos.Add(new Todo
        {
            Uid = uid,
            Summary = summary,
            Status = "NEEDS-ACTION",
            DtStamp = stamp,
            Created = stamp,
            LastModified = stamp,
            Sequence = 0,
        });
        return IcsCodec.Serialize(calendar);
    }

    /// <summary>
    /// A new task with the fields quick add understood. Times are written in
    /// <paramref name="localTimeZone"/> (an IANA ID) with its VTIMEZONE; a repeat rule needs a
    /// start date (RFC 5545), which <see cref="Tasks.QuickAdd"/> supplies.
    /// </summary>
    public static string NewTask(string uid, Tasks.QuickAddResult fields, string localTimeZone, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(uid);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentException.ThrowIfNullOrEmpty(localTimeZone);
        CalDateTime stamp = Utc(now);
        Calendar calendar = new() { ProductId = ProductId };
        Todo todo = new()
        {
            Uid = uid,
            Summary = fields.Title,
            Status = "NEEDS-ACTION",
            DtStamp = stamp,
            Created = stamp,
            LastModified = stamp,
            Sequence = 0,
        };
        if (fields.Start is { } start) todo.DtStart = Written(calendar, start, localTimeZone, seconds: 0);
        if (fields.Due is { } due) todo.Due = Written(calendar, due, localTimeZone, seconds: 0);
        if (fields.RecurrenceRule is { } rule) todo.RecurrenceRule = new RecurrenceRule(rule);
        if (fields.RepeatFromCompletion) todo.Properties.Add(new CalendarProperty(TaskRecurrence.RepeatFromProperty, "COMPLETION"));
        if (fields.Priority is { } priority) todo.Priority = priority;
        if (fields.Categories.Count > 0)
        {
            CalendarProperty property = new("CATEGORIES");
            foreach (string category in fields.Categories) property.AddValue(category);
            todo.Properties.Add(property);
        }
        foreach (TaskAlarm reminder in QuickReminders(fields, localTimeZone, now)) todo.Alarms.Add(NewAlarm(reminder, fields.Title));
        calendar.Todos.Add(todo);
        return IcsCodec.Serialize(calendar);
    }

    /// <summary>
    /// Quick add's reminders against the task's dates: relative to the due date, else the start
    /// date (none: dropped, as the preview said); a time of day on the due date's day, else the
    /// start date's, else today, as a fixed time.
    /// </summary>
    private static IEnumerable<Tasks.TaskAlarm> QuickReminders(Tasks.QuickAddResult fields, string localTimeZone, DateTimeOffset now)
    {
        string? related = fields.Due is not null ? "END" : fields.Start is not null ? "START" : null;
        DateOnly day = fields.Due?.Day ?? fields.Start?.Day ?? DateOnly.FromDateTime(now.DateTime);
        foreach (QuickReminder reminder in fields.Reminders)
        {
            if (reminder.At is { } at)
            {
                DateTime utc = new CalDateTime(day.ToDateTime(at), localTimeZone).AsUtc;
                yield return new Tasks.TaskAlarm(null, null, utc.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture), "DISPLAY");
            }
            else if (related is not null)
            {
                yield return new Tasks.TaskAlarm(related, reminder.OffsetSeconds ?? 0, null, "DISPLAY");
            }
        }
    }

    /// <summary>
    /// <paramref name="value"/> as a DATE, or as a time in <paramref name="zone"/>, adding that
    /// zone's VTIMEZONE to the calendar if it isn't there yet (RFC 5545 requires one per TZID).
    /// </summary>
    private static CalDateTime Written(Calendar calendar, TaskDate value, string zone, int seconds)
    {
        if (value.Time is not { } time) return new CalDateTime(value.Day);
        if (!calendar.TimeZones.Any(z => z.TzId == zone))
            calendar.AddTimeZone(zone, value.Day.AddYears(-1).ToDateTime(TimeOnly.MinValue), includeHistoricalData: false);
        return new CalDateTime(value.Day.ToDateTime(new TimeOnly(time.Hour, time.Minute, seconds)), zone);
    }

    /// <summary>
    /// An earlier version of a task (<paramref name="earlierIcs"/>) brought back as a new
    /// revision: its content, with a SEQUENCE above both versions' and a fresh DTSTAMP and
    /// LAST-MODIFIED, so other clients see it as newer, not stale (undo).
    /// </summary>
    public static string AsNewRevision(string earlierIcs, string currentIcs, DateTimeOffset now)
    {
        Todo current = MainTodo(IcsCodec.Parse(currentIcs));
        Calendar calendar = IcsCodec.Parse(earlierIcs);
        Todo todo = MainTodo(calendar);
        todo.Sequence = Math.Max(todo.Sequence, current.Sequence);
        Stamp(todo, now);
        return IcsCodec.Serialize(calendar);
    }

    /// <summary>Sets or removes the task's coordinates (GEO). A place name another app wrote (LOCATION) is left as it is.</summary>
    public static string SetGeo(string rawIcs, Tasks.GeoPoint? point, DateTimeOffset now) =>
        Edit(rawIcs, now, todo =>
        {
            if (point is null) RemoveAll(todo, "GEO");
            else todo.GeographicLocation = new Ical.Net.DataTypes.GeographicLocation(Math.Round(point.Latitude, 6), Math.Round(point.Longitude, 6));
        });

    /// <summary>
    /// Makes the task's reminders <paramref name="reminders"/> (design: "Reminders"). A VALARM
    /// that's still wanted is kept exactly as written (its UID, sound, any other app's properties);
    /// one that isn't is removed; new ones are added as DISPLAY alarms. Alarms that aren't Norn's
    /// to edit (email, procedure, Apple's location alarms) are left alone.
    /// </summary>
    public static string SetReminders(string rawIcs, IReadOnlyList<Tasks.TaskAlarm> reminders, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(reminders);
        return Edit(rawIcs, now, todo =>
        {
            List<TaskAlarm> wanted = reminders.ToList();
            foreach (Alarm? alarm in todo.Alarms.ToList())
            {
                if (IcsItemParser.ReadAlarm(alarm) is not { } existing) continue;
                int match = wanted.IndexOf(existing);
                if (match >= 0) wanted.RemoveAt(match);
                else RemoveExactly(todo, alarm);
            }
            foreach (TaskAlarm reminder in wanted) todo.Alarms.Add(NewAlarm(reminder, todo.Summary));
        });
    }

    /// <summary>
    /// Removes this alarm and no other. Ical.Net's Alarms.Remove matches by equality, and two
    /// different alarms can compare equal (an EMAIL and a DISPLAY alarm did), so it can remove the
    /// wrong one.
    /// </summary>
    private static void RemoveExactly(Todo todo, Alarm alarm)
    {
        IList<ICalendarObject> children = (IList<ICalendarObject>)todo.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (!ReferenceEquals(children[i], alarm)) continue;
            children.RemoveAt(i);
            return;
        }
    }

    /// <summary>
    /// A DISPLAY alarm. RFC 5545 requires DISPLAY alarms to have a DESCRIPTION: the task's title.
    /// A relative trigger uses the largest whole unit ("-P1D", "-PT15M"), as Tasks.org writes them.
    /// RELATED and VALUE are set as parameters: in Ical.Net 5.2.4, Trigger.Related isn't written,
    /// and a date-time trigger without VALUE=DATE-TIME is written empty.
    /// </summary>
    private static Alarm NewAlarm(Tasks.TaskAlarm reminder, string? summary)
    {
        Alarm alarm = new() { Action = "DISPLAY", Description = string.IsNullOrWhiteSpace(summary) ? "Reminder" : summary };
        if (reminder.AbsoluteUtc is { } absolute)
        {
            DateTimeOffset at = DateTimeOffset.Parse(absolute, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
            Trigger fixedTime = new() { DateTime = Utc(at) };
            fixedTime.Parameters.Set("VALUE", "DATE-TIME");
            alarm.Trigger = fixedTime;
            return alarm;
        }

        long seconds = reminder.OffsetSeconds ?? 0;
        int sign = seconds < 0 ? -1 : 1;
        long size = Math.Abs(seconds);
        int? Part(long unit) => (int)(sign * size / unit);
        // At the time itself: Ical.Net writes any zero duration as "P0D" (valid RFC 5545; others often write "PT0S").
        Duration duration = size == 0 ? Duration.Zero
            : size % 604800 == 0 ? new Duration(Part(604800), null, null, null, null)
            : size % 86400 == 0 ? new Duration(null, Part(86400), null, null, null)
            : size % 3600 == 0 ? new Duration(null, null, Part(3600), null, null)
            : size % 60 == 0 ? new Duration(null, null, null, Part(60), null)
            : new Duration(null, null, null, null, Part(1));
        Trigger trigger = new(duration);
        if (reminder.Related == "END") trigger.Parameters.Set("RELATED", "END");
        alarm.Trigger = trigger;
        return alarm;
    }

    /// <summary>Sets the task's title.</summary>
    public static string Rename(string rawIcs, string summary, DateTimeOffset now) =>
        Edit(rawIcs, now, todo => todo.Summary = summary);

    /// <summary>Sets the task's description (notes); empty removes it.</summary>
    public static string SetDescription(string rawIcs, string? description, DateTimeOffset now) =>
        Edit(rawIcs, now, todo =>
        {
            if (string.IsNullOrEmpty(description)) RemoveAll(todo, "DESCRIPTION");
            else todo.Description = description;
        });

    /// <summary>
    /// Sets PRIORITY (RFC 5545: 1 highest … 9 lowest, 0 none). Null or 0 removes it, as Tasks.org
    /// leaves "no priority".
    /// </summary>
    public static string SetPriority(string rawIcs, int? priority, DateTimeOffset now)
    {
        if (priority is < 0 or > 9) throw new ArgumentOutOfRangeException(nameof(priority), priority, "PRIORITY is 0 to 9.");
        return Edit(rawIcs, now, todo =>
        {
            if (priority is null or 0) RemoveAll(todo, "PRIORITY");
            else todo.Priority = priority.Value;
        });
    }

    /// <summary>Replaces the task's categories (one CATEGORIES property; empty removes them).</summary>
    public static string SetCategories(string rawIcs, IReadOnlyList<string> categories, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(categories);
        List<string> cleaned = categories.Select(c => c.Trim()).Where(c => c.Length > 0).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
        return Edit(rawIcs, now, todo =>
        {
            // Other clients may have split them over several CATEGORIES lines; replace them all.
            RemoveAll(todo, "CATEGORIES");
            if (cleaned.Count > 0)
            {
                CalendarProperty property = new("CATEGORIES");
                foreach (string category in cleaned) property.AddValue(category);
                todo.Properties.Add(property);
            }
        });
    }

    /// <summary>Sets or clears DUE. See <see cref="SetDate"/>.</summary>
    public static string SetDue(string rawIcs, TaskDate? due, string localTimeZone, DateTimeOffset now) =>
        SetDate(rawIcs, "DUE", due, localTimeZone, now);

    /// <summary>Sets or clears DTSTART. See <see cref="SetDate"/>.</summary>
    public static string SetStart(string rawIcs, TaskDate? start, string localTimeZone, DateTimeOffset now) =>
        SetDate(rawIcs, "DTSTART", start, localTimeZone, now);

    /// <summary>
    /// A date with no time is written as a DATE. A time is written in the zone the property
    /// already had, or else in <paramref name="localTimeZone"/> (an IANA ID such as
    /// <c>America/New_York</c>), with its VTIMEZONE added as RFC 5545 requires. Keeping the
    /// time of day unchanged keeps its seconds too (Tasks.org writes due times with :01).
    /// </summary>
    private static string SetDate(string rawIcs, string name, TaskDate? value, string localTimeZone, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(localTimeZone);
        Calendar calendar = IcsCodec.Parse(rawIcs);
        Todo todo = MainTodo(calendar);
        CalDateTime? existing = name == "DUE" ? todo.Due : todo.DtStart;

        CalDateTime? written = null;
        if (value is not null)
        {
            // Same time of day as before: keep the original seconds. A zoned time keeps its zone.
            int seconds = value.Time is { } time && existing is { HasTime: true } old && TimeOnly.FromTimeSpan(old.Value.TimeOfDay) is var t
                && t.Hour == time.Hour && t.Minute == time.Minute ? t.Second : 0;
            string zone = existing is { HasTime: true, IsUtc: false, TzId: { } keep } ? keep : localTimeZone;
            written = Written(calendar, value, zone, seconds);
        }

        if (name == "DUE")
        {
            if (written is null) RemoveAll(todo, "DUE");
            else todo.Due = written;
        }
        else
        {
            if (written is null) RemoveAll(todo, "DTSTART");
            else todo.DtStart = written;
        }

        Stamp(todo, now);
        return IcsCodec.Serialize(calendar);
    }

    /// <summary>
    /// Completes the task. A one-off task is marked completed; a recurring one advances to its
    /// next occurrence, or, on its last, completes the series (<see cref="TaskRecurrence"/>).
    /// <paramref name="now"/>'s offset decides the completion day for repeat-after-completion.
    /// </summary>
    /// <remarks>
    /// When the outcome is <see cref="CompletionOutcome.Advanced"/>, the task's subtasks reopen
    /// too (Tasks.org does this); the caller applies <see cref="Reopen"/> to each of them.
    /// </remarks>
    public static TaskCompletion Complete(string rawIcs, DateTimeOffset now)
    {
        CompletionOutcome outcome = CompletionOutcome.Completed;
        string ics = Edit(rawIcs, now, todo =>
        {
            if (todo.RecurrenceRule is not null
                && TaskRecurrence.NextOccurrence(todo, DateOnly.FromDateTime(now.DateTime)) is { } next)
            {
                TaskRecurrence.AdvanceTo(todo, next);
                outcome = CompletionOutcome.Advanced;
                return;
            }

            if (todo.RecurrenceRule is not null) outcome = CompletionOutcome.SeriesCompleted;
            MarkCompleted(todo, now);
        });
        return new TaskCompletion(ics, outcome);
    }

    /// <summary>
    /// Completes a recurring task for good: the rule ends at the current occurrence (UNTIL) and
    /// the series is completed. For a one-off task this is the same as <see cref="Complete"/>.
    /// </summary>
    public static string CompleteForever(string rawIcs, DateTimeOffset now) =>
        Edit(rawIcs, now, todo =>
        {
            TaskRecurrence.EndAtCurrent(todo);
            MarkCompleted(todo, now);
        });

    /// <summary>Marks a completed (or cancelled) task as needing action again.</summary>
    public static string Reopen(string rawIcs, DateTimeOffset now) =>
        Edit(rawIcs, now, MarkOpen);

    /// <summary>
    /// A recurring task that's marked completed while its rule still has occurrences left: what
    /// Thunderbird and some other clients do when you tick off a repeating task (corpus round 1,
    /// task K). Tasks.org would have advanced it instead. Thunderbird's <c>X-MOZ-GENERATION</c>
    /// often comes with it, but isn't required.
    /// </summary>
    public static bool IsSeriesCompletedEarly(string rawIcs) =>
        IcsItemParser.Parse(rawIcs).Task?.SeriesCompletedEarly == true;

    /// <summary>
    /// Repairs a series completed early (<see cref="IsSeriesCompletedEarly"/>): the completion
    /// counts as one, so the task reopens at its next occurrence, as if completed in Tasks.org.
    /// The completion day is the day it was marked completed, when the task says.
    /// </summary>
    public static string RepairEarlyCompletion(string rawIcs, DateTimeOffset now) =>
        Edit(rawIcs, now, todo =>
        {
            DateOnly completedOn = todo.Completed is { } done ? DateOnly.FromDateTime(done.AsUtc.Add(now.Offset)) : DateOnly.FromDateTime(now.DateTime);
            if (TaskRecurrence.NextOccurrence(todo, completedOn) is { } next)
                TaskRecurrence.AdvanceTo(todo, next);
            MarkOpen(todo);
        });

    /// <summary>
    /// Keeps a series completed early as ended, on purpose: sets UNTIL to the current occurrence
    /// (as <see cref="CompleteForever"/> does) so the rule has nothing left and it's no longer
    /// flagged, here or on any other device running Norn. The completion itself is left as it was.
    /// </summary>
    public static string ConfirmSeriesEnded(string rawIcs, DateTimeOffset now) =>
        Edit(rawIcs, now, TaskRecurrence.EndAtCurrent);

    private static void MarkCompleted(Todo todo, DateTimeOffset now)
    {
        todo.Status = "COMPLETED";
        todo.Completed = Utc(now);
        todo.PercentComplete = 100;
    }

    private static void MarkOpen(Todo todo)
    {
        todo.Status = "NEEDS-ACTION";
        RemoveAll(todo, "COMPLETED");
        RemoveAll(todo, "PERCENT-COMPLETE");
    }

    /// <summary>Removes every property with this name (Ical.Net's Remove(name) takes only one).</summary>
    private static void RemoveAll(Todo todo, string name)
    {
        foreach (ICalendarProperty? property in todo.Properties.Where(p => p.Name == name).ToList()) todo.Properties.Remove(property);
    }

    private static Todo MainTodo(Calendar calendar) =>
        calendar.Todos.FirstOrDefault(t => t.RecurrenceIdentifier is null)
            ?? throw new FormatException("The item has no task (VTODO) to edit.");

    private static string Edit(string rawIcs, DateTimeOffset now, Action<Todo> change)
    {
        Calendar calendar = IcsCodec.Parse(rawIcs);
        Todo todo = MainTodo(calendar);
        change(todo);
        Stamp(todo, now);
        return IcsCodec.Serialize(calendar);
    }

    private static void Stamp(Todo todo, DateTimeOffset now)
    {
        todo.Sequence++;
        todo.DtStamp = Utc(now);
        todo.LastModified = Utc(now);
    }

    private static CalDateTime Utc(DateTimeOffset value)
    {
        DateTime utc = value.UtcDateTime;
        return new CalDateTime(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, "UTC");
    }
}
