using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;

namespace Norn.Core.Ics;

/// <summary>What completing a task did.</summary>
public enum CompletionOutcome
{
    /// <summary>A one-off task: now completed.</summary>
    Completed,

    /// <summary>A recurring task moved on to its next occurrence (still open).</summary>
    Advanced,

    /// <summary>A recurring task's last occurrence: the whole series is now completed.</summary>
    SeriesCompleted,
}

/// <summary>The task's new text after <see cref="TaskEdits.Complete"/>, and what completing it did.</summary>
public sealed record TaskCompletion(string Ics, CompletionOutcome Outcome);

/// <summary>
/// Recurring completion, matching Tasks.org (design: "Recurrence (must match Tasks.org)", observed
/// in capture rounds 1 and 2):
/// <list type="bullet">
/// <item>Completion advances in place: DUE moves to the next occurrence and DTSTART keeps its
/// distance from it. STATUS stays NEEDS-ACTION; no COMPLETED, no RECURRENCE-ID, no history.</item>
/// <item>The due date is the anchor (the start date if there's no due date). Each completion
/// re-anchors the rule at the current occurrence, so COUNT counts what's left: it's decremented
/// on each completion, and UNTIL is never changed.</item>
/// <item>No next occurrence (COUNT is 1, or the next date would pass UNTIL): the series is
/// completed. STATUS:COMPLETED, COMPLETED and PERCENT-COMPLETE:100; dates and RRULE unchanged.</item>
/// <item>Repeat after completion (<c>X-NORN-REPEAT-FROM:COMPLETION</c>): the next occurrence is
/// counted from the completion date, keeping the due date's time of day.</item>
/// </list>
/// </summary>
public static class TaskRecurrence
{
    /// <summary>Norn's marker for "repeat after completion" (Tasks.org doesn't sync its own).</summary>
    public const string RepeatFromProperty = "X-NORN-REPEAT-FROM";

    /// <summary>
    /// The occurrence after the task's current one, or null if the rule has none left. For
    /// repeat-after-completion tasks, <paramref name="completedOn"/> is where counting starts.
    /// </summary>
    internal static CalDateTime? NextOccurrence(Todo todo, DateOnly? completedOn)
    {
        RecurrenceRule? rule = todo.RecurrenceRule;
        CalDateTime? current = todo.Due ?? todo.DtStart;
        if (rule is null || current is null) return null;

        // Re-anchor at the current occurrence (Tasks.org semantics): the rule's COUNT includes it.
        CalDateTime anchor = completedOn is { } day && RepeatsFromCompletion(todo)
            ? WithDay(current, day)
            : current;

        Todo probe = new() { DtStart = anchor, RecurrenceRule = Copy(rule) };

        // EXDATEs name DTSTART-based instances; the probe counts from DUE, so shift them by the gap.
        TimeSpan gap = todo.Due is { } due && todo.DtStart is { } start ? due.Value - start.Value : TimeSpan.Zero;
        probe.ExceptionDates.AddRange(todo.ExceptionDates.GetAllDates().Select(d => Rebuild(d, d.Value + gap)));

        Calendar calendar = new();
        calendar.Todos.Add(probe);
        CalDateTime? next = probe.GetOccurrences(anchor)
            .Select(o => o.Period.StartTime)
            .FirstOrDefault(t => t.Value > anchor.Value);
        if (next is null) return null;

        // Keep the anchor's exact time of day (including any seconds, e.g. Tasks.org's :01).
        return current.HasTime
            ? new CalDateTime(next.Value.Date + current.Value.TimeOfDay, current.TzId)
            : new CalDateTime(DateOnly.FromDateTime(next.Value));
    }

    /// <summary>Whether a completed recurring task still has occurrences left (see <see cref="TaskEdits.IsSeriesCompletedEarly"/>).</summary>
    internal static bool HasOccurrencesLeft(Todo todo) => NextOccurrence(todo, completedOn: null) is not null;

    /// <summary>Moves DUE (or DTSTART) to <paramref name="next"/>, keeping DTSTART's distance from DUE, and counts one off COUNT.</summary>
    internal static void AdvanceTo(Todo todo, CalDateTime next)
    {
        if (todo.Due is { } due)
        {
            TimeSpan gap = due.Value - (todo.DtStart?.Value ?? due.Value);
            if (todo.DtStart is { } start)
                todo.DtStart = Rebuild(start, next.Value - gap);
            todo.Due = next;
        }
        else
        {
            todo.DtStart = next;
        }

        if (todo.RecurrenceRule is { Count: { } count } rule && count > 1)
        {
            RecurrenceRule counted = Copy(rule);
            counted.Count = count - 1;
            todo.RecurrenceRule = counted;
        }
    }

    /// <summary>Ends the rule at the current occurrence (UNTIL, replacing any COUNT).</summary>
    internal static void EndAtCurrent(Todo todo)
    {
        CalDateTime? current = todo.Due ?? todo.DtStart;
        if (todo.RecurrenceRule is not { } rule || current is null) return;

        // RFC 5545: UNTIL has DTSTART's value type: a date, a floating time, or UTC when zoned.
        CalDateTime until = !current.HasTime ? new CalDateTime(DateOnly.FromDateTime(current.Value))
            : current.TzId is null ? new CalDateTime(current.Value, null)
            : new CalDateTime(current.AsUtc, "UTC");
        RecurrenceRule ended = Copy(rule);
        ended.Count = null;
        ended.Until = until;
        todo.RecurrenceRule = ended;
    }

    internal static bool RepeatsFromCompletion(Todo todo) =>
        todo.Properties.FirstOrDefault(p => p.Name == RepeatFromProperty)?.Value?.ToString()?.Equals("COMPLETION", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary><paramref name="value"/> moved to <paramref name="day"/>, same time of day, zone and type.</summary>
    private static CalDateTime WithDay(CalDateTime value, DateOnly day) =>
        value.HasTime
            ? new CalDateTime(day.ToDateTime(TimeOnly.FromTimeSpan(value.Value.TimeOfDay)), value.TzId)
            : new CalDateTime(day);

    /// <summary>An independent copy of the rule (Ical.Net's patterns are mutable).</summary>
    private static RecurrenceRule Copy(RecurrenceRule rule) =>
        new(rule.ToString() ?? throw new FormatException("The recurrence rule can't be read."));

    /// <summary>A value of the same type (date or date-time) and zone as <paramref name="like"/>.</summary>
    private static CalDateTime Rebuild(CalDateTime like, DateTime value) =>
        like.HasTime ? new CalDateTime(value, like.TzId) : new CalDateTime(DateOnly.FromDateTime(value));
}
