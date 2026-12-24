using System.Globalization;

namespace Norn.Core.Tasks;

/// <summary>
/// Describes an RRULE in words for the detail pane: "Every 2 weeks on Mon, Thu", "Every month on
/// the 2nd Tue · until Dec 31, 2026". English sentences, with day and month names from the culture.
/// </summary>
public static class RecurrenceText
{
    /// <summary>The rule parts <see cref="Describe"/> can put in words.</summary>
    private static readonly HashSet<string> s_known = new(
        ["FREQ", "INTERVAL", "BYDAY", "BYMONTHDAY", "BYMONTH", "COUNT", "UNTIL", "WKST"], StringComparer.OrdinalIgnoreCase);

    /// <summary>RFC 5545's weekdays, indexed by <see cref="DayOfWeek"/>.</summary>
    internal static string[] DayCodes { get; } = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    /// <summary>The rule in words, or the rule itself if it uses parts this doesn't describe.</summary>
    /// <param name="zone">The user's zone: an end written as a UTC time can fall on another day there. Null: the day as written.</param>
    /// <param name="afterCompletion">It counts from the day the task is completed.</param>
    public static string Describe(string? rrule, CultureInfo culture, TimeZoneInfo? zone = null, bool afterCompletion = false)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (string.IsNullOrWhiteSpace(rrule)) return "";
        Dictionary<string, string> parts = new(StringComparer.OrdinalIgnoreCase);
        foreach (string pair in rrule.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0) return rrule;
            parts[pair[..eq]] = pair[(eq + 1)..];
        }

        if (!parts.TryGetValue("FREQ", out string? freq) || parts.Keys.Any(k => !s_known.Contains(k))) return rrule;

        int interval = parts.TryGetValue("INTERVAL", out string? i) && int.TryParse(i, CultureInfo.InvariantCulture, out int n) && n > 1 ? n : 1;
        string? unit = freq.ToUpperInvariant() switch
        {
            "MINUTELY" => "minute",
            "HOURLY" => "hour",
            "DAILY" => "day",
            "WEEKLY" => "week",
            "MONTHLY" => "month",
            "YEARLY" => "year",
            _ => null,
        };
        if (unit is null) return rrule;

        string text = interval == 1 ? $"Every {unit}" : $"Every {interval} {unit}s";

        if (parts.TryGetValue("BYMONTH", out string? months))
        {
            List<string?> names = months.Split(',').Select(m => int.TryParse(m, CultureInfo.InvariantCulture, out int mm) && mm is >= 1 and <= 12
                ? culture.DateTimeFormat.GetAbbreviatedMonthName(mm) : null).ToList();
            if (names.Contains(null)) return rrule;
            text += " in " + string.Join(", ", names);
        }

        if (parts.TryGetValue("BYDAY", out string? days))
        {
            List<string?> described = days.Split(',').Select(d => Day(d, culture)).ToList();
            if (described.Contains(null)) return rrule;
            bool ordinal = described.Count == 1 && (char.IsDigit(described[0]![0]) || described[0]!.StartsWith("last", StringComparison.Ordinal));
            text += " on " + (ordinal ? "the " : "") + string.Join(", ", described);
        }

        if (parts.TryGetValue("BYMONTHDAY", out string? monthDays))
        {
            List<string?> described = monthDays.Split(',')
                .Select(d => int.TryParse(d, CultureInfo.InvariantCulture, out int md) && md != 0 && Math.Abs(md) <= 31
                ? (md == -1 ? "last day" : md < 0 ? $"{Ordinal(-md)} to last day" : Ordinal(md)) : null).ToList();
            if (described.Contains(null)) return rrule;
            text += " on the " + string.Join(", ", described);
        }

        if (afterCompletion) text += " after completion";

        // Tasks.org counts COUNT from the current occurrence (it's decremented on each completion).
        if (parts.TryGetValue("COUNT", out string? c) && int.TryParse(c, CultureInfo.InvariantCulture, out int count))
            text += count == 1 ? " · last time" : $" · {count} times left";

        if (parts.TryGetValue("UNTIL", out string? until) && UntilDay(until, zone ?? TimeZoneInfo.Utc) is { } end)
            text += " · until " + end.ToString(culture.DateTimeFormat.ShortDatePattern, culture);

        return text;
    }

    /// <summary>The day an UNTIL value (a date, a floating time or a UTC one) falls on in <paramref name="zone"/>.</summary>
    internal static DateOnly? UntilDay(string value, TimeZoneInfo zone)
    {
        if (DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime utc))
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));
        return value.Length >= 8 && DateOnly.TryParseExact(value[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day)
            ? day : null;
    }

    /// <summary>"Mon", or "2nd Tue" / "last Fri" for an ordinal BYDAY.</summary>
    private static string? Day(string value, CultureInfo culture)
    {
        if (value.Length < 2) return null;
        string code = value[^2..].ToUpperInvariant();
        int index = Array.IndexOf(DayCodes, code);
        if (index < 0) return null;
        string name = culture.DateTimeFormat.AbbreviatedDayNames[index];
        string prefix = value[..^2];
        if (prefix.Length == 0) return name;
        if (!int.TryParse(prefix, CultureInfo.InvariantCulture, out int ordinal) || ordinal == 0) return null;
        return ordinal == -1 ? $"last {name}" : ordinal < 0 ? $"{Ordinal(-ordinal)} to last {name}" : $"{Ordinal(ordinal)} {name}";
    }

    /// <summary>"1st", "22nd".</summary>
    public static string Ordinal(int n) => (n % 100) switch
    {
        11 or 12 or 13 => $"{n}th",
        _ => (n % 10) switch { 1 => $"{n}st", 2 => $"{n}nd", 3 => $"{n}rd", _ => $"{n}th" },
    };
}
