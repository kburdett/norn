using System.Globalization;
using System.Text;
using Norn.Core.Ics;

namespace Norn.Core.Tasks;

/// <summary>What quick add understood from a line of text (design: "Quick add syntax").</summary>
/// <param name="Title">The words that weren't tokens.</param>
/// <param name="List">The list named with <c>#List</c> (its name as Norn knows it), or null.</param>
/// <param name="RecurrenceRule">An RRULE value such as <c>FREQ=WEEKLY;BYDAY=MO</c>, or null.</param>
/// <param name="RepeatFromCompletion"><c>every!</c>: the next date counts from when it's completed.</param>
/// <param name="Priority">RFC 5545 PRIORITY (1 high, 5 medium, 9 low), or null for none (also <c>p1</c>).</param>
public sealed record QuickAddResult(
    string Title,
    TaskDate? Due,
    TaskDate? Start,
    string? RecurrenceRule,
    bool RepeatFromCompletion,
    string? List,
    IReadOnlyList<string> Categories,
    int? Priority)
{
    /// <summary>Reminders (<c>!</c>, <c>!30m</c>, <c>!5pm</c>), in the order typed.</summary>
    public IReadOnlyList<QuickReminder> Reminders { get; init; } = [];
}

/// <summary>
/// A reminder typed in quick add, worked out against the task's dates when it's added
/// (<see cref="Ics.TaskEdits.NewTask(string, QuickAddResult, string, DateTimeOffset)"/>), since
/// the view can still give it a due date (Today).
/// </summary>
/// <param name="OffsetSeconds"><c>!</c> (0) or <c>!30m</c> (-1800): relative to the due date, or the start date if there's no due date.</param>
/// <param name="At"><c>!5pm</c>: that time on the due date's day (else the start date's, else today).</param>
public sealed record QuickReminder(long? OffsetSeconds, TimeOnly? At);

/// <summary>
/// Parses quick add text: a small, predictable grammar, English only. Anything it doesn't
/// recognize stays in the title, and the preview shows what was understood. Phrasing beyond
/// this grammar ("every 2nd Tuesday", several tasks at once) is left to Huginn.
/// </summary>
public static class QuickAdd
{
    private static readonly string[] DayCodes = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    /// <summary>Parses <paramref name="text"/>, resolving dates against <paramref name="today"/>.</summary>
    /// <param name="listNames">The writable lists, for <c>#List</c> (longest name wins, case-insensitive).</param>
    public static QuickAddResult Parse(string text, DateOnly today, IReadOnlyList<string> listNames)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(listNames);
        var tokens = Tokenize(text);
        var title = new List<string>();
        var categories = new List<string>();
        var reminders = new List<QuickReminder>();
        TaskDate? due = null, start = null;
        string? rule = null, list = null;
        var fromCompletion = false;
        int? priority = null;
        var priorityGiven = false;
        DayOfWeek[]? ruleDays = null;

        for (var i = 0; i < tokens.Count;)
        {
            var token = tokens[i];
            if (token.Literal)
            {
                title.Add(token.Text);
                i++;
                continue;
            }

            var word = token.Text;
            var lower = word.ToLowerInvariant();

            if (rule is null && TryRecurrence(tokens, i, out var consumed, out var parsedRule, out var bang, out var days))
            {
                (rule, fromCompletion, ruleDays) = (parsedRule, bang, days);
                i += consumed;
                continue;
            }

            if (start is null && word.StartsWith('{') && TryBraced(tokens, i, today, out consumed, out var startDate))
            {
                start = startDate;
                i += consumed;
                continue;
            }

            if (list is null && word.Length > 1 && word[0] == '#' && TryList(tokens, i, listNames, out consumed, out var name))
            {
                list = name;
                i += consumed;
                continue;
            }

            if (word.Length > 1 && word[0] is '%' or '@')
            {
                var category = word[1..].TrimEnd(',', '.', ';');
                if (category.Length > 0 && !categories.Contains(category, StringComparer.CurrentCultureIgnoreCase))
                    categories.Add(category);
                i++;
                continue;
            }

            if (word[0] == '!' && TryReminder(word) is { } reminder)
            {
                if (!reminders.Contains(reminder)) reminders.Add(reminder);
                i++;
                continue;
            }

            // p1–p4 are the levels as the priority picker numbers them: p1 none … p4 high.
            if (!priorityGiven && lower is "p1" or "p2" or "p3" or "p4")
            {
                priority = Tasks.Priority.ToRfc(lower[1] - '0');
                priorityGiven = true;
                i++;
                continue;
            }

            if (due is null && TryDate(tokens, i, today, out consumed, out var dueDate))
            {
                due = dueDate;
                i += consumed;
                continue;
            }

            title.Add(word);
            i++;
        }

        // A repeating task with no date starts at its first occurrence: today, or the next of its days.
        if (rule is not null && due is null)
            due = new TaskDate(ruleDays is { Length: > 0 } ? NextOf(today, ruleDays, includeToday: true) : today);
        else if (rule is not null && due is { Time: null } && ruleDays is { Length: > 0 } && !ruleDays.Contains(due.Day.DayOfWeek))
            due = new TaskDate(NextOf(due.Day, ruleDays, includeToday: true));

        // RFC 5545 requires DTSTART on a recurring component: a repeating task with a due date and
        // no start gets start = due, with the same value type (design: "Quick add syntax").
        if (rule is not null && start is null && due is not null) start = due;

        return new QuickAddResult(string.Join(' ', title), due, start, rule, fromCompletion, list, categories, priority) { Reminders = reminders };
    }

    /// <summary>
    /// <c>!</c> (at the due time), <c>!30m</c>, <c>!2h</c>, <c>!1d</c>, <c>!1w</c> (that long
    /// before), or <c>!5pm</c>, <c>!17:00</c> (that time on the task's day). One word, no spaces.
    /// </summary>
    private static QuickReminder? TryReminder(string word)
    {
        var rest = word[1..].ToLowerInvariant().TrimEnd(',');
        if (rest.Length == 0) return new QuickReminder(0, null);

        var digits = rest.TakeWhile(char.IsAsciiDigit).Count();
        if (digits is > 0 and <= 3 && int.TryParse(rest[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
        {
            long? unit = rest[digits..] switch
            {
                "m" or "min" or "mins" or "minute" or "minutes" => 60,
                "h" or "hr" or "hrs" or "hour" or "hours" => 3600,
                "d" or "day" or "days" => 86400,
                "w" or "wk" or "wks" or "week" or "weeks" => 604800,
                _ => null,
            };
            if (unit is { } seconds) return new QuickReminder(-n * seconds, null);
        }

        return TryTime([new Token(rest, Literal: false)], 0, out _) is { } at ? new QuickReminder(null, at) : null;
    }

    /// <summary>The preview under the box: "Due Fri, Dec 4, 5:00 PM · Every week · %Errands · High priority". The list isn't included: the app shows where the task goes ("→ Inbox") whether or not #List named it.</summary>
    public static string Describe(QuickAddResult result, DateOnly today, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(culture);
        var parts = new List<string>();
        if (result.Due is { } due) parts.Add("Due " + DateText(due, today, culture));
        if (result.Start is { } start && result.Start != result.Due) parts.Add("Starts " + DateText(start, today, culture));
        if (result.RecurrenceRule is { } rule)
            parts.Add(RecurrenceText.Describe(rule, culture) + (result.RepeatFromCompletion ? " after completion" : ""));
        parts.AddRange(result.Categories.Select(c => "%" + c));
        if (result.Priority is { } p) parts.Add(Tasks.Priority.Describe(Tasks.Priority.Level(p)));
        var anchor = result.Due is not null ? "due" : result.Start is not null ? "start" : null;
        foreach (var reminder in result.Reminders)
        {
            if (reminder.At is { } at) parts.Add("Reminder at " + at.ToString("t", culture));
            else if (anchor is null) parts.Add("Reminder needs a date");
            else parts.Add("Reminder " + (reminder.OffsetSeconds is null or 0 ? $"at {anchor} time" : ReminderText.Relative(reminder.OffsetSeconds.Value, anchor)));
        }
        return string.Join(" · ", parts);
    }

    private static string DateText(TaskDate date, DateOnly today, CultureInfo culture)
    {
        var day = date.Day == today ? "Today"
            : date.Day == today.AddDays(1) ? "Tomorrow"
            : date.Day.ToString(date.Day.Year == today.Year ? "ddd, MMM d" : "ddd, MMM d, yyyy", culture);
        return date.Time is { } time ? $"{day}, {time.ToString("t", culture)}" : day;
    }

    // ---- Tokens ----

    private readonly record struct Token(string Text, bool Literal);

    /// <summary>Words split on whitespace; "quoted text" is one literal token, never a keyword.</summary>
    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var c in text)
        {
            if (c == '"')
            {
                if (quoted) tokens.Add(new Token(current.ToString(), Literal: true));
                else if (current.Length > 0) tokens.Add(new Token(current.ToString(), Literal: false));
                current.Clear();
                quoted = !quoted;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0) tokens.Add(new Token(current.ToString(), Literal: false));
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        if (current.Length > 0) tokens.Add(new Token(current.ToString(), Literal: quoted));
        return tokens;
    }

    private static string? Word(List<Token> tokens, int index) =>
        index < tokens.Count && !tokens[index].Literal ? tokens[index].Text.ToLowerInvariant().TrimEnd(',') : null;

    // ---- Lists ----

    /// <summary><c>#Name</c>, where the name may continue over several words ("#Home Projects").</summary>
    private static bool TryList(List<Token> tokens, int index, IReadOnlyList<string> listNames, out int consumed, out string? name)
    {
        consumed = 0;
        name = null;
        foreach (var candidate in listNames.OrderByDescending(n => n.Length))
        {
            var words = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0 || index + words.Length > tokens.Count) continue;
            var typed = string.Join(' ', tokens.Skip(index).Take(words.Length).Select(t => t.Text))[1..];
            if (typed.Equals(candidate, StringComparison.OrdinalIgnoreCase))
            {
                (consumed, name) = (words.Length, candidate);
                return true;
            }
        }
        return false;
    }

    // ---- Dates ----

    /// <summary><c>{date}</c>: a start date, which may span words ("{dec 5}", "{mon 9am}").</summary>
    private static bool TryBraced(List<Token> tokens, int index, DateOnly today, out int consumed, out TaskDate? date)
    {
        consumed = 0;
        date = null;
        var end = index;
        while (end < tokens.Count && !tokens[end].Text.EndsWith('}')) end++;
        if (end == tokens.Count) return false;
        var inner = string.Join(' ', tokens.Skip(index).Take(end - index + 1).Select(t => t.Text)).Trim('{', '}');
        var innerTokens = Tokenize(inner);
        if (innerTokens.Count == 0 || !TryDate(innerTokens, 0, today, out var used, out date) || used != innerTokens.Count) return false;
        consumed = end - index + 1;
        return true;
    }

    /// <summary>A day phrase, optionally followed by a time; or a time alone (today).</summary>
    private static bool TryDate(List<Token> tokens, int index, DateOnly today, out int consumed, out TaskDate? date)
    {
        date = null;
        if (TryDay(tokens, index, today, out consumed, out var day))
        {
            var time = TryTime(tokens, index + consumed, out var timeWords);
            consumed += timeWords;
            date = new TaskDate(day, time);
            return true;
        }
        if (TryTime(tokens, index, out consumed) is { } alone)
        {
            date = new TaskDate(today, alone);
            return true;
        }
        consumed = 0;
        return false;
    }

    private static bool TryDay(List<Token> tokens, int index, DateOnly today, out int consumed, out DateOnly day)
    {
        consumed = 1;
        day = today;
        var word = Word(tokens, index);
        if (word is null) return false;

        switch (word)
        {
            case "today" or "tod":
                return true;
            case "tomorrow" or "tmr" or "tmrw":
                day = today.AddDays(1);
                return true;
            case "next" when Word(tokens, index + 1) == "week":
                consumed = 2;
                day = NextOf(today, [DayOfWeek.Monday], includeToday: false);
                return true;
            case "in" when int.TryParse(Word(tokens, index + 1), CultureInfo.InvariantCulture, out var n) && n is > 0 and < 1000:
                var unit = Word(tokens, index + 2);
                consumed = 3;
                if (unit is "day" or "days") { day = today.AddDays(n); return true; }
                if (unit is "week" or "weeks") { day = today.AddDays(7 * n); return true; }
                if (unit is "month" or "months") { day = today.AddMonths(n); return true; }
                consumed = 1;
                return false;
        }

        // A weekday: the next one after today ("fri" on a Friday means next Friday, as in Todoist).
        if (DayOfWeekFrom(word) is { } weekday)
        {
            day = NextOf(today, [weekday], includeToday: false);
            return true;
        }

        // 2026-12-05
        if (DateOnly.TryParseExact(word, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso))
        {
            day = iso;
            return true;
        }

        // "dec 5" or "5 dec" (a month name needs a day number next to it, so "may" stays a word).
        if (MonthFrom(word) is { } month && DayNumber(Word(tokens, index + 1)) is { } d1)
        {
            consumed = 2;
            return TryMonthDay(today, month, d1, out day);
        }
        if (DayNumber(word) is { } d2 && MonthFrom(Word(tokens, index + 1)) is { } month2)
        {
            consumed = 2;
            return TryMonthDay(today, month2, d2, out day);
        }
        return false;
    }

    /// <summary>The next <paramref name="month"/>/<paramref name="dayOfMonth"/> on or after today.</summary>
    private static bool TryMonthDay(DateOnly today, int month, int dayOfMonth, out DateOnly day)
    {
        day = today;
        for (var year = today.Year; year <= today.Year + 1; year++)
        {
            if (dayOfMonth > DateTime.DaysInMonth(year, month)) continue;
            var candidate = new DateOnly(year, month, dayOfMonth);
            if (candidate >= today)
            {
                day = candidate;
                return true;
            }
        }
        return false;
    }

    /// <summary>"5pm", "5:30pm", "5 pm", "17:00", each optionally after "at". Returns the words used.</summary>
    private static TimeOnly? TryTime(List<Token> tokens, int index, out int consumed)
    {
        consumed = 0;
        var offset = Word(tokens, index) == "at" ? 1 : 0;
        var word = Word(tokens, index + offset);
        if (word is null) return null;

        var meridiem = Word(tokens, index + offset + 1) is "am" or "pm" ? Word(tokens, index + offset + 1) : null;
        string digits;
        if (word.EndsWith("am", StringComparison.Ordinal) || word.EndsWith("pm", StringComparison.Ordinal))
        {
            meridiem = word[^2..];
            digits = word[..^2];
        }
        else
        {
            digits = word;
        }

        var parts = digits.Split(':');
        if (parts.Length > 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hour)) return null;
        var minute = 0;
        if (parts.Length == 2 && (parts[1].Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minute) || minute > 59))
            return null;

        if (meridiem is not null)
        {
            if (hour is < 1 or > 12) return null;
            hour = hour % 12 + (meridiem == "pm" ? 12 : 0);
        }
        else if (parts.Length != 2 || hour > 23)
        {
            return null; // a bare number ("5") isn't a time: it could be part of the title
        }

        consumed = offset + 1 + (meridiem is not null && !word.EndsWith(meridiem, StringComparison.Ordinal) ? 1 : 0);
        return new TimeOnly(hour, minute);
    }

    // ---- Recurrence ----

    /// <summary>
    /// "daily", "weekly", "monthly", "yearly"; or "every"/"every!" followed by "day", "3 days",
    /// "other week", "mon, wed", "mon and thu", "weekday" or "weekend".
    /// </summary>
    private static bool TryRecurrence(List<Token> tokens, int index, out int consumed, out string? rule, out bool fromCompletion, out DayOfWeek[]? days)
    {
        consumed = 0;
        rule = null;
        fromCompletion = false;
        days = null;
        var word = Word(tokens, index);
        if (word is null) return false;

        var simple = word switch { "daily" => "DAILY", "weekly" => "WEEKLY", "monthly" => "MONTHLY", "yearly" or "annually" => "YEARLY", _ => null };
        if (simple is not null)
        {
            (consumed, rule) = (1, "FREQ=" + simple);
            return true;
        }
        if (word is not ("every" or "every!")) return false;
        fromCompletion = word == "every!";

        var next = index + 1;
        var interval = 1;
        if (Word(tokens, next) == "other")
        {
            interval = 2;
            next++;
        }
        else if (int.TryParse(Word(tokens, next), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 1 and < 1000)
        {
            interval = n;
            next++;
        }

        var unit = Word(tokens, next) switch
        {
            "day" or "days" => "DAILY",
            "week" or "weeks" => "WEEKLY",
            "month" or "months" => "MONTHLY",
            "year" or "years" => "YEARLY",
            _ => null,
        };
        if (unit is not null)
        {
            consumed = next + 1 - index;
            rule = "FREQ=" + unit + (interval > 1 ? $";INTERVAL={interval}" : "");
            return true;
        }

        // Weekdays: "every mon", "every mon, wed and fri", "every weekday", "every weekend".
        var picked = new List<DayOfWeek>();
        var at = next;
        if (Word(tokens, at) is "weekday" or "weekdays")
        {
            picked.AddRange([DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday]);
            at++;
        }
        else if (Word(tokens, at) is "weekend" or "weekends")
        {
            picked.AddRange([DayOfWeek.Saturday, DayOfWeek.Sunday]);
            at++;
        }
        else
        {
            while (Word(tokens, at) is { } w)
            {
                var names = w.Split(',', StringSplitOptions.RemoveEmptyEntries);
                if (names.Length == 0 || names.Any(name => DayOfWeekFrom(name) is null)) break;
                picked.AddRange(names.Select(name => DayOfWeekFrom(name)!.Value));
                at++;
                if (Word(tokens, at) == "and" && Word(tokens, at + 1) is { } after && DayOfWeekFrom(after) is not null) at++;
            }
        }
        if (picked.Count == 0) return false;

        days = picked.Distinct().ToArray();
        var byDay = string.Join(',', days.OrderBy(d => ((int)d + 6) % 7).Select(d => DayCodes[(int)d]));
        consumed = at - index;
        rule = "FREQ=WEEKLY" + (interval > 1 ? $";INTERVAL={interval}" : "") + ";BYDAY=" + byDay;
        return true;
    }

    // ---- Names ----

    private static DayOfWeek? DayOfWeekFrom(string? word) => word switch
    {
        "mon" or "monday" => DayOfWeek.Monday,
        "tue" or "tues" or "tuesday" => DayOfWeek.Tuesday,
        "wed" or "wednesday" => DayOfWeek.Wednesday,
        "thu" or "thur" or "thurs" or "thursday" => DayOfWeek.Thursday,
        "fri" or "friday" => DayOfWeek.Friday,
        "sat" or "saturday" => DayOfWeek.Saturday,
        "sun" or "sunday" => DayOfWeek.Sunday,
        _ => null,
    };

    private static readonly string[] MonthNames =
        ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];

    /// <summary>A month by its full name, its first three letters, or "sept".</summary>
    private static int? MonthFrom(string? word)
    {
        if (word is null) return null;
        if (word == "sept") return 9;
        var index = Array.FindIndex(MonthNames, n => n == word || (word.Length == 3 && n.StartsWith(word, StringComparison.Ordinal)));
        return index < 0 ? null : index + 1;
    }

    private static int? DayNumber(string? word)
    {
        if (word is null) return null;
        var digits = word.EndsWith("st", StringComparison.Ordinal) || word.EndsWith("nd", StringComparison.Ordinal)
            || word.EndsWith("rd", StringComparison.Ordinal) || word.EndsWith("th", StringComparison.Ordinal) ? word[..^2] : word;
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var d) && d is >= 1 and <= 31 ? d : null;
    }

    /// <summary>The first of <paramref name="days"/> after (or on) <paramref name="from"/>.</summary>
    private static DateOnly NextOf(DateOnly from, IReadOnlyCollection<DayOfWeek> days, bool includeToday)
    {
        for (var i = includeToday ? 0 : 1; i <= 7; i++)
        {
            var candidate = from.AddDays(i);
            if (days.Contains(candidate.DayOfWeek)) return candidate;
        }
        return from;
    }
}
