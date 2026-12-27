using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Norn.Core.Tasks;
using TodoStatus = Norn.Core.Tasks.TodoStatus;

namespace Norn.Core.Ics;

/// <summary>
/// The edits Norn makes to a task's iCalendar text (design: "Ical.Net": through its model). Each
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
        Calendar calendar = new() { ProductId = ProductId };
        calendar.Todos.Add(NewTodo(uid, summary, now));
        return IcsCodec.Serialize(calendar);
    }

    /// <summary>
    /// A new task with the fields quick add understood. Times are written in
    /// <paramref name="localTimeZone"/> (an IANA ID) with its VTIMEZONE; a repeat rule needs a
    /// start date (RFC 5545), which <see cref="QuickAdd"/> supplies.
    /// </summary>
    /// <param name="parentUid">Makes it a subtask of that task, which has to be in the same list.</param>
    public static string NewTask(string uid, QuickAddResult fields, string localTimeZone, DateTimeOffset now, string? parentUid = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(uid);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentException.ThrowIfNullOrEmpty(localTimeZone);
        Calendar calendar = new() { ProductId = ProductId };
        Todo todo = NewTodo(uid, fields.Title, now);
        if (fields.Start is { } start) todo.DtStart = Written(calendar, start, localTimeZone);
        if (fields.Due is { } due) todo.Due = Written(calendar, due, localTimeZone);
        if (fields.RecurrenceRule is { } rule) todo.RecurrenceRule = new RecurrenceRule(rule);
        if (fields.Priority is { } priority) todo.Priority = priority;
        AddCategories(todo, fields.Categories);
        if (parentUid is not null) AddParent(todo, parentUid);
        foreach (TaskAlarm reminder in QuickReminders(fields, localTimeZone, now)) todo.Alarms.Add(NewAlarm(reminder, fields.Title));
        calendar.Todos.Add(todo);
        return IcsCodec.Serialize(calendar);
    }

    private static Todo NewTodo(string uid, string summary, DateTimeOffset now)
    {
        CalDateTime stamp = TodoRevision.Utc(now);
        return new Todo
        {
            Uid = uid,
            Summary = summary,
            Status = TodoStatus.NeedsAction,
            DtStamp = stamp,
            Created = stamp,
            LastModified = stamp,
            Sequence = 0,
        };
    }

    private static void AddParent(Todo todo, string parentUid)
    {
        CalendarProperty parent = new("RELATED-TO", parentUid);
        parent.AddParameter("RELTYPE", "PARENT"); // the default, but Tasks.org writes it out
        todo.Properties.Add(parent);
    }

    /// <summary>Adds the categories as one CATEGORIES property (none: no property).</summary>
    private static void AddCategories(Todo todo, IReadOnlyList<string> categories)
    {
        if (categories.Count == 0) return;
        CalendarProperty property = new("CATEGORIES");
        foreach (string category in categories) property.AddValue(category);
        todo.Properties.Add(property);
    }

    /// <summary>
    /// Quick add's reminders against the task's dates: relative to the due date, else the start
    /// date (none: dropped, as the preview said); a time of day on the due date's day, else the
    /// start date's, else today, as a fixed time.
    /// </summary>
    private static IEnumerable<TaskAlarm> QuickReminders(QuickAddResult fields, string localTimeZone, DateTimeOffset now)
    {
        string? related = fields.Due is not null ? "END" : fields.Start is not null ? "START" : null;
        DateOnly day = fields.Due?.Day ?? fields.Start?.Day ?? DateOnly.FromDateTime(now.DateTime);
        foreach (QuickReminder reminder in fields.Reminders)
        {
            if (reminder.At is { } at)
            {
                DateTime utc = new CalDateTime(day.ToDateTime(at), localTimeZone).AsUtc;
                yield return new TaskAlarm(null, null, StoredDate.Instant(utc), "DISPLAY");
            }
            else if (related is not null)
            {
                yield return new TaskAlarm(related, reminder.OffsetSeconds ?? 0, null, "DISPLAY");
            }
        }
    }

    /// <summary>
    /// <paramref name="value"/>, in the user's zone, as a DATE or as a time in <paramref name="existing"/>'s
    /// zone (see <see cref="SetDate"/>).
    /// </summary>
    /// <param name="existing">The value it replaces, if any.</param>
    private static CalDateTime Written(Calendar calendar, TaskDate value, string localTimeZone, CalDateTime? existing = null)
    {
        if (value.Time is not { } time) return new CalDateTime(value.Day);

        int seconds = 0;
        string zone = localTimeZone;
        if (existing is { HasTime: true })
        {
            // Same time of day as before: keep the original seconds.
            DateTime old = ItemTimes.WallTimeLike(new CalDateTime(existing.Value, localTimeZone), existing, calendar);
            if (old.Hour == time.Hour && old.Minute == time.Minute) seconds = old.Second;
            if (existing is { IsUtc: false, TzId: { } keep } && ItemTimes.IsKnownZone(existing)) zone = keep;
        }
        DateTime wall = value.Day.ToDateTime(new TimeOnly(time.Hour, time.Minute, seconds));
        if (zone != localTimeZone) wall = ItemTimes.InZone(new CalDateTime(wall, localTimeZone).AsUtc, zone);
        AddTimeZone(calendar, zone, wall);
        return new CalDateTime(wall, zone);
    }

    /// <summary>A worked-out time as it can be written: in its own zone if that's a known one, else in the user's.</summary>
    private static CalDateTime Rezoned(Calendar calendar, CalDateTime value, string localTimeZone)
    {
        if (ItemTimes.IsKnownZone(value) || ItemTimes.ToUtc(value, calendar) is not { } utc) return value;
        DateTime wall = ItemTimes.InZone(utc, localTimeZone);
        AddTimeZone(calendar, localTimeZone, wall);
        return new CalDateTime(wall, localTimeZone);
    }

    /// <summary>Adds the zone's VTIMEZONE if the calendar doesn't have it yet (RFC 5545 requires one per TZID).</summary>
    private static void AddTimeZone(Calendar calendar, string zone, DateTime wall)
    {
        if (!calendar.TimeZones.Any(z => z.TzId == zone))
            calendar.AddTimeZone(zone, wall.Date.AddYears(-1), includeHistoricalData: false);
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
        TodoRevision.Stamp(todo, now);
        return IcsCodec.Serialize(calendar);
    }

    /// <summary>Sets or removes the task's coordinates (GEO). A place name another app wrote (LOCATION) is left as it is.</summary>
    public static string SetGeo(string rawIcs, GeoPoint? point, DateTimeOffset now) =>
        Edit(rawIcs, now, todo =>
        {
            if (point is null) RemoveAll(todo, "GEO");
            else todo.GeographicLocation = new GeographicLocation(Math.Round(point.Latitude, 6), Math.Round(point.Longitude, 6));
        });

    /// <summary>
    /// Makes the task's reminders <paramref name="reminders"/> (design: "Reminders"). A VALARM
    /// that's still wanted is kept exactly as written (its UID, sound, any other app's properties);
    /// one that isn't is removed; new ones are added as DISPLAY alarms. Alarms that aren't Norn's
    /// to edit (email, procedure, Apple's location alarms) are left alone.
    /// </summary>
    public static string SetReminders(string rawIcs, IReadOnlyList<TaskAlarm> reminders, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(reminders);
        return Edit(rawIcs, now, todo =>
        {
            List<TaskAlarm> wanted = reminders.ToList();
            foreach (Alarm alarm in todo.Alarms.ToList())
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
    private static Alarm NewAlarm(TaskAlarm reminder, string? summary)
    {
        Alarm alarm = new() { Action = "DISPLAY", Description = string.IsNullOrWhiteSpace(summary) ? "Reminder" : summary };
        if (reminder.AbsoluteUtc is { } absolute)
        {
            DateTimeOffset at = DateTimeOffset.Parse(
                absolute, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
            Trigger fixedTime = new() { DateTime = TodoRevision.Utc(at) };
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
            : size % ReminderText.SecondsPerWeek == 0 ? new Duration(Part(ReminderText.SecondsPerWeek), null, null, null, null)
            : size % TimeSpan.SecondsPerDay == 0 ? new Duration(null, Part(TimeSpan.SecondsPerDay), null, null, null)
            : size % TimeSpan.SecondsPerHour == 0 ? new Duration(null, null, Part(TimeSpan.SecondsPerHour), null, null)
            : size % TimeSpan.SecondsPerMinute == 0 ? new Duration(null, null, null, Part(TimeSpan.SecondsPerMinute), null)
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
        List<string> cleaned = categories.Select(c => c.Trim()).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return Edit(rawIcs, now, todo =>
        {
            // Other clients may have split them over several CATEGORIES lines; replace them all.
            RemoveAll(todo, "CATEGORIES");
            AddCategories(todo, cleaned);
        });
    }

    /// <summary>
    /// Makes the task a subtask of the one with this UID, which has to be in the same list, or of
    /// none (null). Links to siblings and children, which other apps write, are kept.
    /// </summary>
    public static string SetParent(string rawIcs, string? parentUid, DateTimeOffset now) =>
        Edit(rawIcs, now, todo =>
        {
            // Ical.Net removes by equality, and links that differ only in RELTYPE compare equal, so
            // it could take the wrong one: take them all out, and put the others back.
            List<ICalendarProperty> others = todo.Properties.Where(p => p.Name == "RELATED-TO" && !IcsItemParser.IsParentLink(p)).ToList();
            RemoveAll(todo, "RELATED-TO");
            foreach (ICalendarProperty link in others) todo.Properties.Add(link);
            if (parentUid is not null) AddParent(todo, parentUid);
        });

    /// <summary>Sets or clears DUE. See <see cref="SetDate"/>.</summary>
    public static string SetDue(string rawIcs, TaskDate? due, string localTimeZone, DateTimeOffset now) =>
        SetDate(rawIcs, "DUE", due, localTimeZone, now);

    /// <summary>Sets or clears DTSTART. See <see cref="SetDate"/>.</summary>
    public static string SetStart(string rawIcs, TaskDate? start, string localTimeZone, DateTimeOffset now) =>
        SetDate(rawIcs, "DTSTART", start, localTimeZone, now);

    /// <summary>
    /// <paramref name="value"/> is in the user's zone, <paramref name="localTimeZone"/> (an IANA ID
    /// such as <c>America/New_York</c>). A date with no time is written as a DATE. A time keeps the
    /// zone the property already had, converted to it, or else is written in the user's zone; the
    /// zone's VTIMEZONE is added as RFC 5545 requires. A property's zone that isn't a known one
    /// can't be converted to, so the user's replaces it. Keeping the time of day unchanged keeps its
    /// seconds too (Tasks.org writes due times with :01).
    /// </summary>
    private static string SetDate(string rawIcs, string name, TaskDate? value, string localTimeZone, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(localTimeZone);
        return Edit(rawIcs, now, (calendar, todo) =>
        {
            // DURATION would move the due date along with the start: from here on it's a date of its own.
            if (todo.Duration is not null)
            {
                CalDateTime? due = ItemTimes.Due(todo);
                RemoveAll(todo, "DURATION");
                if (due is not null) todo.Due = Rezoned(calendar, due, localTimeZone);
            }

            if (value is null)
            {
                RemoveAll(todo, name);
            }
            else
            {
                CalDateTime written = Written(calendar, value, localTimeZone, name == "DUE" ? todo.Due : todo.DtStart);
                if (name == "DUE") todo.Due = written;
                else todo.DtStart = written;
            }
            TaskRecurrence.MatchUntil(todo, localTimeZone);
        });
    }

    /// <summary>
    /// Makes the task repeat by <paramref name="rule"/>, or not at all (null). A task with no date
    /// becomes due on the rule's first day from <paramref name="today"/>; one with only a due date
    /// starts then too, as RFC 5545 requires a start date. Dates it already has stay, and so do
    /// skipped ones (EXDATE), unless it stops repeating.
    /// </summary>
    /// <param name="localTimeZone">The user's zone (an IANA ID), in which the rule's last day ends.</param>
    public static string SetRepeat(string rawIcs, RepeatRule? rule, DateOnly today, string localTimeZone, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(localTimeZone);
        return Edit(rawIcs, now, todo =>
        {
            if (rule is null)
            {
                RemoveAll(todo, TaskRecurrence.RepeatFromProperty);
                RemoveAll(todo, "RRULE");
                RemoveAll(todo, "RDATE");
                RemoveAll(todo, "EXDATE");
                return;
            }

            if (todo.Due is null && todo.DtStart is null) todo.Due = new CalDateTime(rule.FirstDay(today));
            todo.DtStart ??= todo.Due;
            RecurrenceRule written = new(rule.ToRuleText());
            if (rule.Until is { } until) written.Until = TaskRecurrence.UntilFor(until, (todo.Due ?? todo.DtStart)!, localTimeZone);
            todo.RecurrenceRule = written; // in place: Ical.Net loses a rule that's removed first
        });
    }

    /// <summary>
    /// Completes the task. A one-off task is marked completed; a recurring one advances to its
    /// next occurrence, today or later, or, with none left, completes the series (<see cref="TaskRecurrence"/>).
    /// </summary>
    /// <param name="now">The user's local time.</param>
    /// <remarks>
    /// When the outcome is <see cref="CompletionOutcome.Advanced"/>, the task's subtasks reopen
    /// too (Tasks.org does this); the caller applies <see cref="Reopen"/> to each of them.
    /// </remarks>
    public static TaskCompletion Complete(string rawIcs, DateTimeOffset now)
    {
        CompletionOutcome outcome = CompletionOutcome.Completed;
        string ics = Edit(rawIcs, now, todo =>
        {
            if (todo.RecurrenceRule is not null && TaskRecurrence.AdvancePast(todo, now))
            {
                outcome = CompletionOutcome.Advanced;
                LeaveFocus(todo);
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

    /// <summary>Reopens a completed subtask for its repeating parent's next occurrence, out of <see cref="Focus"/> like its parent.</summary>
    public static string ReopenForNext(string rawIcs, DateTimeOffset now) =>
        Edit(rawIcs, now, todo =>
        {
            LeaveFocus(todo);
            MarkOpen(todo);
        });

    /// <summary>Adds the task to <see cref="Focus"/>, or takes it out. Its other categories are kept.</summary>
    public static string SetFocus(string rawIcs, bool inFocus, DateTimeOffset now) =>
        Edit(rawIcs, now, todo =>
        {
            if (!inFocus)
            {
                LeaveFocus(todo);
                return;
            }
            List<string> categories = todo.Categories.ToList();
            if (categories.Any(Focus.Is)) return;
            RemoveAll(todo, "CATEGORIES");
            AddCategories(todo, [.. categories, Focus.Category]);
        });

    /// <summary>Picking a task to do next was about the occurrence that's done, not the one after.</summary>
    private static void LeaveFocus(Todo todo)
    {
        List<string> categories = todo.Categories.ToList();
        if (!categories.Any(Focus.Is)) return;
        RemoveAll(todo, "CATEGORIES");
        AddCategories(todo, [.. categories.Where(c => !Focus.Is(c))]);
    }

    /// <summary>
    /// Repairs a series completed early (<see cref="TaskFields.SeriesCompletedEarly"/>): the completion
    /// counts as one, so the task reopens at its next occurrence, as if completed in Norn. If none is
    /// left by today, it reopens at the last, for the user to complete: it's never put away unseen.
    /// </summary>
    /// <param name="now">The user's local time.</param>
    public static string RepairEarlyCompletion(string rawIcs, DateTimeOffset now) =>
        Edit(rawIcs, now, todo =>
        {
            TaskRecurrence.AdvancePast(todo, now);
            LeaveFocus(todo);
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
        todo.Status = TodoStatus.Completed;
        todo.Completed = TodoRevision.Utc(now);
        todo.PercentComplete = 100;
    }

    private static void MarkOpen(Todo todo)
    {
        todo.Status = TodoStatus.NeedsAction;
        RemoveAll(todo, "COMPLETED");
        RemoveAll(todo, "PERCENT-COMPLETE");
    }

    /// <summary>Removes every property with this name (Ical.Net's Remove(name) takes only one).</summary>
    private static void RemoveAll(Todo todo, string name)
    {
        foreach (ICalendarProperty property in todo.Properties.Where(p => p.Name == name).ToList()) todo.Properties.Remove(property);
    }

    private static Todo MainTodo(Calendar calendar) => TodoRevision.MainTodo(calendar, "edit");

    private static string Edit(string rawIcs, DateTimeOffset now, Action<Todo> change) =>
        Edit(rawIcs, now, (_, todo) => change(todo));

    /// <summary>For a change that needs the calendar too, e.g. to add a time zone.</summary>
    private static string Edit(string rawIcs, DateTimeOffset now, Action<Calendar, Todo> change)
    {
        Calendar calendar = IcsCodec.Parse(rawIcs);
        Todo todo = MainTodo(calendar);
        change(calendar, todo);
        TodoRevision.Stamp(todo, now);
        return IcsCodec.Serialize(calendar);
    }
}
