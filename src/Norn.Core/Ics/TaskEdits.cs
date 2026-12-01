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
        var outcome = CompletionOutcome.Completed;
        var ics = Edit(rawIcs, now, todo =>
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
            var completedOn = todo.Completed is { } done ? DateOnly.FromDateTime(done.AsUtc.Add(now.Offset)) : DateOnly.FromDateTime(now.DateTime);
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
        todo.Properties.Remove("COMPLETED");
        todo.Properties.Remove("PERCENT-COMPLETE");
    }

    private static Todo MainTodo(Calendar calendar) =>
        calendar.Todos.FirstOrDefault(t => t.RecurrenceIdentifier is null)
            ?? throw new FormatException("The item has no task (VTODO) to edit.");

    private static string Edit(string rawIcs, DateTimeOffset now, Action<Todo> change)
    {
        var calendar = IcsCodec.Parse(rawIcs);
        var todo = MainTodo(calendar);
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
