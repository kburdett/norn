using System.Globalization;
using System.Text;

namespace Norn.Core.Tasks;

/// <summary>What a repeat is counted in.</summary>
public enum RepeatUnit
{
    Day,
    Week,
    Month,
    Year,
}

/// <summary>
/// The day of the month a monthly repeat falls on: a numbered day (<paramref name="Weekday"/> is
/// null), or the 2nd Tuesday. -1 is the last.
/// </summary>
public sealed record MonthlyDay(int Number, DayOfWeek? Weekday = null);

/// <summary>
/// A repeat rule as the repeat editor shows it (design: "Repeat"). It covers less than an RRULE:
/// <see cref="Parse"/> returns null for a rule with anything else in it, so none of it is lost unnoticed.
/// </summary>
public sealed record RepeatRule(RepeatUnit Unit, int Interval = 1)
{
    /// <summary>The largest interval and count the editor takes.</summary>
    public const int Most = 999;

    /// <summary>For a weekly repeat: its days, or none for the due date's own.</summary>
    public IReadOnlyList<DayOfWeek> Weekdays { get; init; } = [];

    /// <summary>For a monthly repeat: its day, or null for the due date's own.</summary>
    public MonthlyDay? MonthlyOn { get; init; }

    /// <summary>The last day it can fall on, in the user's zone.</summary>
    public DateOnly? Until { get; init; }

    /// <summary>How many times are left, the current one included (Tasks.org counts it down).</summary>
    public int? Count { get; init; }

    /// <summary>WKST, which decides which weeks "every 2 weeks" means. Not edited, only kept.</summary>
    public string? WeekStart { get; init; }

    /// <summary>The rule, or null if the editor can't show all of it.</summary>
    /// <param name="zone">The user's zone, for the day an end time falls on.</param>
    public static RepeatRule? Parse(string? rrule, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        Dictionary<string, string> parts = new(StringComparer.OrdinalIgnoreCase);
        foreach (string pair in (rrule ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || !parts.TryAdd(pair[..eq], pair[(eq + 1)..].ToUpperInvariant())) return null;
        }

        RepeatUnit? unit = Take(parts, "FREQ") switch
        {
            "DAILY" => RepeatUnit.Day,
            "WEEKLY" => RepeatUnit.Week,
            "MONTHLY" => RepeatUnit.Month,
            "YEARLY" => RepeatUnit.Year,
            _ => null,
        };
        if (unit is null) return null;
        RepeatRule rule = new(unit.Value) { WeekStart = Take(parts, "WKST") };

        if (Take(parts, "INTERVAL") is { } interval)
        {
            if (Number(interval) is not { } n || n is < 1 or > Most) return null;
            rule = rule with { Interval = n };
        }
        if (Take(parts, "COUNT") is { } count)
        {
            if (Number(count) is not { } n || n is < 1 or > Most) return null;
            rule = rule with { Count = n };
        }
        if (Take(parts, "UNTIL") is { } until)
        {
            if (rule.Count is not null || RecurrenceText.UntilDay(until, zone) is not { } day) return null;
            rule = rule with { Until = day };
        }

        if (unit == RepeatUnit.Week && Take(parts, "BYDAY") is { } days)
        {
            int[] indexes = days.Split(',').Select(d => Array.IndexOf(RecurrenceText.DayCodes, d)).ToArray();
            if (indexes.Contains(-1)) return null;
            rule = rule with { Weekdays = indexes.Select(i => (DayOfWeek)i).Distinct().ToList() };
        }
        else if (unit == RepeatUnit.Month && Take(parts, "BYMONTHDAY") is { } monthDay)
        {
            if (Number(monthDay) is not { } n || n is not (-1 or (>= 1 and <= 31))) return null;
            rule = rule with { MonthlyOn = new MonthlyDay(n) };
        }
        else if (unit == RepeatUnit.Month && Take(parts, "BYDAY") is { } nth)
        {
            int weekday = nth.Length > 2 ? Array.IndexOf(RecurrenceText.DayCodes, nth[^2..]) : -1;
            if (weekday < 0 || Number(nth[..^2]) is not { } n || n is not (-1 or (>= 1 and <= 5))) return null;
            rule = rule with { MonthlyOn = new MonthlyDay(n, (DayOfWeek)weekday) };
        }
        return parts.Count == 0 ? rule : null;
    }

    /// <summary>The RRULE value. Its end is a plain date; <see cref="Ics.TaskEdits.SetRepeat"/> writes it as the task's dates are.</summary>
    public string ToRuleText()
    {
        StringBuilder text = new("FREQ=");
        text.Append(Unit switch { RepeatUnit.Day => "DAILY", RepeatUnit.Week => "WEEKLY", RepeatUnit.Month => "MONTHLY", _ => "YEARLY" });
        if (Interval > 1) text.Append(CultureInfo.InvariantCulture, $";INTERVAL={Interval}");
        if (Unit == RepeatUnit.Week && Weekdays.Count > 0)
            text.Append(";BYDAY=").AppendJoin(',', Weekdays.OrderBy(d => ((int)d + 6) % 7).Select(d => RecurrenceText.DayCodes[(int)d]));
        if (Unit == RepeatUnit.Month && MonthlyOn is { } on)
        {
            text.Append(on.Weekday is { } weekday
                ? string.Create(CultureInfo.InvariantCulture, $";BYDAY={on.Number}{RecurrenceText.DayCodes[(int)weekday]}")
                : string.Create(CultureInfo.InvariantCulture, $";BYMONTHDAY={on.Number}"));
        }
        if (Count is { } count) text.Append(CultureInfo.InvariantCulture, $";COUNT={count}");
        if (Until is { } until) text.Append(CultureInfo.InvariantCulture, $";UNTIL={until:yyyyMMdd}");
        if (WeekStart is { } start) text.Append(";WKST=").Append(start);
        return text.ToString();
    }

    /// <summary>Where a task with no date starts: today, or the first of the rule's weekdays after it, as in quick add.</summary>
    public DateOnly FirstDay(DateOnly today)
    {
        if (Unit != RepeatUnit.Week || Weekdays.Count == 0) return today;
        DateOnly day = today;
        while (!Weekdays.Contains(day.DayOfWeek)) day = day.AddDays(1);
        return day;
    }

    private static string? Take(Dictionary<string, string> parts, string name) => parts.Remove(name, out string? value) ? value : null;

    private static int? Number(string text) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) ? n : null;
}
