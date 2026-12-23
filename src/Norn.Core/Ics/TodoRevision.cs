using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;

namespace Norn.Core.Ics;

/// <summary>What every edit to an item needs: finding its task, and marking the result as a newer version.</summary>
internal static class TodoRevision
{
    /// <summary>
    /// The item's main task: the VTODO without RECURRENCE-ID (overrides of single occurrences share
    /// its UID, RFC 4791 4.1). Null if there's none.
    /// </summary>
    public static Todo? FindMainTodo(Calendar calendar) =>
        calendar.Todos.FirstOrDefault(t => t.RecurrenceIdentifier is null);

    /// <param name="calendar">The item.</param>
    /// <param name="purpose">What the task is needed for, for the error message: "edit", "merge".</param>
    /// <exception cref="FormatException">The item has no main task.</exception>
    public static Todo MainTodo(Calendar calendar, string purpose) =>
        FindMainTodo(calendar) ?? throw new FormatException($"The item has no task (VTODO) to {purpose}.");

    /// <summary>Raises SEQUENCE by one and sets DTSTAMP and LAST-MODIFIED to <paramref name="now"/>.</summary>
    public static void Stamp(Todo todo, DateTimeOffset now)
    {
        todo.Sequence++;
        todo.DtStamp = Utc(now);
        todo.LastModified = Utc(now);
    }

    /// <summary>The instant as a UTC date-time, in whole seconds as iCalendar writes them.</summary>
    public static CalDateTime Utc(DateTimeOffset value)
    {
        DateTime utc = value.UtcDateTime;
        return new CalDateTime(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, utc.Second, "UTC");
    }
}
