using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;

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
        var stamp = Utc(now);
        var calendar = new Calendar { ProductId = ProductId };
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

    /// <summary>Sets the task's title.</summary>
    public static string Rename(string rawIcs, string summary, DateTimeOffset now) =>
        Edit(rawIcs, now, todo => todo.Summary = summary);

    /// <summary>
    /// Marks a one-off task completed. Completing a recurring task advances it to the next
    /// occurrence instead (design: "Recurrence (must match Tasks.org)"), which comes in M3.
    /// </summary>
    /// <exception cref="NotSupportedException">The task recurs.</exception>
    public static string Complete(string rawIcs, DateTimeOffset now) =>
        Edit(rawIcs, now, todo =>
        {
            if (todo.RecurrenceRule is not null)
                throw new NotSupportedException("Completing a recurring task advances it to the next occurrence, which isn't implemented yet (M3).");
            todo.Status = "COMPLETED";
            todo.Completed = Utc(now);
            todo.PercentComplete = 100;
        });

    private static string Edit(string rawIcs, DateTimeOffset now, Action<Todo> change)
    {
        var calendar = IcsCodec.Parse(rawIcs);
        var todo = calendar.Todos.FirstOrDefault(t => t.RecurrenceIdentifier is null)
            ?? throw new FormatException("The item has no task (VTODO) to edit.");
        change(todo);
        todo.Sequence++;
        todo.DtStamp = Utc(now);
        todo.LastModified = Utc(now);
        return IcsCodec.Serialize(calendar);
    }

    private static CalDateTime Utc(DateTimeOffset value)
    {
        var utc = value.UtcDateTime;
        return new CalDateTime(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, "UTC");
    }
}
