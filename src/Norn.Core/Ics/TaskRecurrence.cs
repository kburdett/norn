using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Evaluation;
using Norn.Core.Tasks;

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
/// <item>Dates are worked out as the task writes them, in its own zone's wall time. A date the clocks
/// skip that day (2:30 when they go from 2:00 to 3:00) is kept as written, so the one after it is right too.</item>
/// </list>
/// </summary>
public static class TaskRecurrence
{
    /// <summary>Norn's marker for "repeat after completion" (Tasks.org doesn't sync its own).</summary>
    public const string RepeatFromProperty = "X-NORN-REPEAT-FROM";

    /// <summary>
    /// For expanding a rule. One can match nothing, such as every second of February 30, and Ical.Net
    /// would try each second up to the year 9999. This is far more tries than a real rule needs, and
    /// takes well under a second; giving up throws an <see cref="EvaluationException"/>.
    /// </summary>
    internal static EvaluationOptions Patience { get; } = new() { MaxUnmatchedIncrementsLimit = 100_000 };

    /// <summary>
    /// The occurrence after the task's current one, or null if the rule has none left. For
    /// repeat-after-completion tasks, <paramref name="completedOn"/> is where counting starts:
    /// the day in <paramref name="zone"/>, the user's, which can be another day in the task's own.
    /// </summary>
    internal static CalDateTime? NextOccurrence(Todo todo, DateOnly? completedOn, TimeZoneInfo zone)
    {
        RecurrenceRule? rule = todo.RecurrenceRule;
        CalDateTime? current = todo.Due ?? todo.DtStart;
        if (rule is null || current is null) return null;
        if (rule.Count == 1) return null; // this is the last, even on a day that isn't one of the rule's

        // Re-anchor at the current occurrence (Tasks.org semantics): the rule's COUNT includes it.
        DateTime anchor = current.Value;
        if (completedOn is { } day && RepeatsFromCompletion(todo))
            anchor = anchor.AddDays(day.DayNumber - LocalDay(current, todo.Calendar, zone).DayNumber);

        // Counted without a zone, so a daylight saving change can't move or repeat a date.
        CalDateTime from = Floating(anchor, current.HasTime);
        Todo probe = new() { DtStart = from, RecurrenceRule = WithFloatingUntil(rule, current, todo.Calendar) };

        // EXDATEs name DTSTART-based instances; the probe counts from DUE, so shift them by the gap.
        CalDateTime first = todo.DtStart ?? current;
        TimeSpan gap = todo.Due is { } due && todo.DtStart is { } start ? due.Value - start.Value : TimeSpan.Zero;
        probe.ExceptionDates.AddRange(todo.ExceptionDates.GetAllDates()
            .Select(d => Floating(ItemTimes.WallTimeLike(first, d, todo.Calendar) + gap, d.HasTime)));

        Calendar calendar = new();
        calendar.Todos.Add(probe);
        try
        {
            CalDateTime? next = probe.GetOccurrences(from, Patience)
                .Select(o => o.Period.StartTime)
                .FirstOrDefault(t => t.Value > anchor);
            return next is null ? null : Rebuild(current, next.Value);
        }
        catch (EvaluationException)
        {
            return null; // it never comes round: every 12 months from February, on the 31st
        }
    }

    /// <summary>The user's day at <paramref name="value"/>; a date, a floating time or one in an unknown zone is that day anywhere.</summary>
    private static DateOnly LocalDay(CalDateTime value, Calendar? calendar, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(value.HasTime && value.TzId is not null && ItemTimes.ToUtc(value, calendar) is { } utc
            ? TimeZoneInfo.ConvertTimeFromUtc(utc, zone)
            : value.Value);

    /// <summary>
    /// The rule with UNTIL as <paramref name="current"/> writes its dates. A plain date ending a
    /// task that has a time (another app's; RFC 5545 wants the same type) includes that whole day.
    /// </summary>
    private static RecurrenceRule WithFloatingUntil(RecurrenceRule rule, CalDateTime current, Calendar? calendar)
    {
        RecurrenceRule copy = Copy(rule);
        if (copy.Until is not { } until) return copy;
        copy.Until = !current.HasTime ? Floating(until.Value, hasTime: false)
            : !until.HasTime ? Floating(until.Value.Date.AddDays(1).AddSeconds(-1), hasTime: true)
            : Floating(ItemTimes.WallTimeLike(current, until, calendar), hasTime: true);
        return copy;
    }

    private static CalDateTime Floating(DateTime value, bool hasTime) =>
        hasTime ? new CalDateTime(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), null) : new CalDateTime(DateOnly.FromDateTime(value));

    /// <summary>Whether a completed recurring task still has occurrences left (see <see cref="TaskFields.SeriesCompletedEarly"/>).</summary>
    /// <remarks>Not for a task in a zone Norn doesn't know: ending its series on purpose needs a UTC time for UNTIL.</remarks>
    internal static bool HasOccurrencesLeft(Todo todo) =>
        (todo.Due ?? todo.DtStart) is { } current && ItemTimes.IsKnownZone(current)
        && NextOccurrence(todo, completedOn: null, TimeZoneInfo.Utc) is not null;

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

        // As UntilFor, but exactly at the current occurrence.
        CalDateTime until = !current.HasTime ? new CalDateTime(DateOnly.FromDateTime(current.Value))
            : current.TzId is null ? new CalDateTime(current.Value, null)
            : new CalDateTime(current.AsUtc, "UTC");
        RecurrenceRule ended = Copy(rule);
        ended.Count = null;
        ended.Until = until;
        todo.RecurrenceRule = ended;
    }

    /// <summary>
    /// The end of <paramref name="day"/> in the user's zone, as an UNTIL for a task whose date is
    /// <paramref name="current"/>. RFC 5545: it has DTSTART's value type: a date, a floating time, or UTC when zoned.
    /// </summary>
    internal static CalDateTime UntilFor(DateOnly day, CalDateTime current, string localTimeZone)
    {
        if (!current.HasTime) return new CalDateTime(day);
        DateTime end = day.ToDateTime(new TimeOnly(23, 59, 59));
        return current.TzId is null ? new CalDateTime(end, null) : new CalDateTime(new CalDateTime(end, localTimeZone).AsUtc, "UTC");
    }

    /// <summary>After the task's date gained or lost its time: UNTIL follows, still ending on the same day.</summary>
    internal static void MatchUntil(Todo todo, string localTimeZone)
    {
        if (todo.RecurrenceRule is not { Until: { } until } rule || (todo.Due ?? todo.DtStart) is not { } current || until.HasTime == current.HasTime) return;
        DateTime wall = until.HasTime && until.TzId is not null && ItemTimes.ToUtc(until, todo.Calendar) is { } utc
            ? ItemTimes.InZone(utc, localTimeZone)
            : until.Value;
        RecurrenceRule matched = Copy(rule);
        matched.Until = UntilFor(DateOnly.FromDateTime(wall), current, localTimeZone);
        todo.RecurrenceRule = matched;
    }

    /// <summary>The dates after <paramref name="current"/>, at most <paramref name="most"/>, if each is completed: what the repeat editor shows.</summary>
    public static IReadOnlyList<DateOnly> Upcoming(RepeatRule rule, DateOnly current, int most)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Todo todo = new() { Due = new CalDateTime(current), RecurrenceRule = new RecurrenceRule(rule.ToRuleText()) };
        List<DateOnly> days = [];
        while (days.Count < most && NextOccurrence(todo, completedOn: null, TimeZoneInfo.Utc) is { } next)
        {
            days.Add(DateOnly.FromDateTime(next.Value));
            AdvanceTo(todo, next);
        }
        return days;
    }

    internal static bool RepeatsFromCompletion(Todo todo) =>
        todo.Properties.FirstOrDefault(p => p.Name == RepeatFromProperty)?.Value?.ToString()?.Equals("COMPLETION", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>An independent copy of the rule (Ical.Net's patterns are mutable).</summary>
    private static RecurrenceRule Copy(RecurrenceRule rule) =>
        new(rule.ToString() ?? throw new FormatException("The recurrence rule can't be read."));

    /// <summary>A value of the same type (date or date-time) and zone as <paramref name="like"/>.</summary>
    private static CalDateTime Rebuild(CalDateTime like, DateTime value) =>
        like.HasTime ? new CalDateTime(value, like.TzId) : new CalDateTime(DateOnly.FromDateTime(value));
}
