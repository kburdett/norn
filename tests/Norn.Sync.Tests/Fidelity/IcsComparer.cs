using System.Globalization;

namespace Norn.Sync.Tests.Fidelity;

/// <summary>One property that differs between two iCalendar texts.</summary>
/// <param name="Path">The component, e.g. <c>/VCALENDAR[#1]/VTODO[uid]/VALARM[#2]</c>.</param>
/// <param name="Change"><c>-</c> only in the original, <c>+</c> only in the rewritten text.</param>
/// <param name="Property">The property in canonical form (see <see cref="IcsComparer"/>).</param>
public sealed record IcsDifference(string Path, char Change, string Property)
{
    /// <summary>The property name, e.g. <c>SUMMARY</c>.</summary>
    public string Name => Property[..Property.IndexOfAny([';', ':'])];

    public override string ToString() => $"{Path}  {Change} {Property}";
}

/// <summary>
/// Compares two iCalendar texts by meaning. It does not use Ical.Net, so Ical.Net never grades
/// its own output (design: "Ical.Net").
/// </summary>
/// <remarks>
/// <para>Each property is reduced to a canonical form; anything that differs after that is
/// reported. Components are matched by name plus UID, TZID or RECURRENCE-ID (else position).</para>
/// <para>Treated as equivalent, because RFC 5545 makes them so: property order, line folding,
/// the case of property and parameter names, parameter order, parameter quoting (value
/// boundaries are kept: <c>A=1,2</c> is two values, <c>A="1,2"</c> is one), a <c>VALUE</c>
/// parameter equal to the property's default type, the order of RRULE parts (FREQ first) and of
/// values within BY* parts, and the number of decimal places in GEO.</para>
/// <para>Deliberately not treated as equivalent: text escaping, parameter value case, and
/// CATEGORIES split over several lines versus combined. Stricter is safer.</para>
/// </remarks>
public static class IcsComparer
{
    private static readonly Dictionary<string, string> s_defaultValueType = new(StringComparer.Ordinal)
    {
        ["DTSTART"] = "DATE-TIME",
        ["DUE"] = "DATE-TIME",
        ["DTEND"] = "DATE-TIME",
        ["COMPLETED"] = "DATE-TIME",
        ["CREATED"] = "DATE-TIME",
        ["DTSTAMP"] = "DATE-TIME",
        ["LAST-MODIFIED"] = "DATE-TIME",
        ["RECURRENCE-ID"] = "DATE-TIME",
        ["EXDATE"] = "DATE-TIME",
        ["RDATE"] = "DATE-TIME",
        ["TRIGGER"] = "DURATION",
        ["DURATION"] = "DURATION",
        ["URL"] = "URI",
        ["ATTACH"] = "URI",
    };

    public static IReadOnlyList<IcsDifference> Compare(string original, string rewritten)
    {
        Dictionary<string, List<string>> before = Flatten(Parse(original));
        Dictionary<string, List<string>> after = Flatten(Parse(rewritten));
        List<IcsDifference> result = new();
        foreach (string? path in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            List<string> left = before.GetValueOrDefault(path) ?? [];
            List<string> right = after.GetValueOrDefault(path) ?? [];
            result.AddRange(Minus(left, right).Select(p => new IcsDifference(path, '-', p)));
            result.AddRange(Minus(right, left).Select(p => new IcsDifference(path, '+', p)));
        }
        return result;
    }

    private sealed class Component(string name)
    {
        public string Name { get; } = name;
        public List<(string Name, string Value, string Canonical)> Properties { get; } = [];
        public List<Component> Children { get; } = [];
    }

    private static Component Parse(string text)
    {
        Component root = new("ROOT");
        Stack<Component> stack = new();
        stack.Push(root);
        foreach (string line in Unfold(text))
        {
            (string? name, List<(string Name, List<string> Values)>? parameters, string? value) = ParseLine(line);
            if (name == "BEGIN")
            {
                Component child = new(value.ToUpperInvariant());
                stack.Peek().Children.Add(child);
                stack.Push(child);
            }
            else if (name == "END")
            {
                if (stack.Count == 1) throw new FormatException($"END without BEGIN: {line}");
                stack.Pop();
            }
            else
            {
                stack.Peek().Properties.Add((name, value, Canonical(name, parameters, value)));
            }
        }
        return root;
    }

    private static List<string> Unfold(string text)
    {
        List<string> lines = new();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line[0] is ' ' or '\t' && lines.Count > 0) lines[^1] += line[1..];
            else lines.Add(line);
        }
        return lines;
    }

    private static (string Name, List<(string Name, List<string> Values)> Parameters, string Value) ParseLine(string line)
    {
        try
        {
            int i = 0;
            while (line[i] != ';' && line[i] != ':') i++;
            string name = line[..i].ToUpperInvariant();
            List<(string, List<string>)> parameters = new();
            while (line[i] == ';')
            {
                int start = ++i;
                while (line[i] != '=') i++;
                string paramName = line[start..i].ToUpperInvariant();
                i++;
                List<string> values = new();
                while (true)
                {
                    if (line[i] == '"')
                    {
                        int end = line.IndexOf('"', i + 1);
                        values.Add(line[(i + 1)..end]);
                        i = end + 1;
                    }
                    else
                    {
                        start = i;
                        while (line[i] != ';' && line[i] != ':' && line[i] != ',') i++;
                        values.Add(line[start..i]);
                    }
                    if (line[i] != ',') break;
                    i++;
                }
                parameters.Add((paramName, values));
            }
            return (name, parameters, line[(i + 1)..]);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            throw new FormatException($"Malformed content line: {line}", ex);
        }
    }

    private static string Canonical(string name, List<(string Name, List<string> Values)> parameters, string value)
    {
        IEnumerable<(string Name, List<string> Values)> kept = parameters.Where(p => !IsDefaultValueType(name, p));
        string paramText = string.Concat(kept
            .Select(p => $";{p.Name}={string.Join(',', p.Values.Select(QuoteIfNeeded))}")
            .Order(StringComparer.Ordinal));
        return $"{name}{paramText}:{NormalizeValue(name, value)}";
    }

    private static bool IsDefaultValueType(string property, (string Name, List<string> Values) parameter) =>
        parameter.Name == "VALUE"
        && parameter.Values.Count == 1
        && s_defaultValueType.TryGetValue(property, out string? type)
        && string.Equals(parameter.Values[0], type, StringComparison.OrdinalIgnoreCase);

    private static string QuoteIfNeeded(string value) =>
        value.AsSpan().IndexOfAny(",;:") >= 0 ? $"\"{value}\"" : value;

    private static string NormalizeValue(string name, string value) => name switch
    {
        "RRULE" or "EXRULE" => NormalizeRecur(value),
        "GEO" => NormalizeGeo(value),
        _ => value,
    };

    private static string NormalizeRecur(string value)
    {
        List<(string Key, string Value)> parts = new();
        foreach (string part in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq < 0) return value; // Not a well-formed RECUR; compare as written.
            string key = part[..eq].ToUpperInvariant();
            string val = part[(eq + 1)..];
            if (key.StartsWith("BY", StringComparison.Ordinal))
                val = string.Join(',', val.Split(',').Order(StringComparer.Ordinal));
            parts.Add((key, val));
        }
        return string.Join(';', parts
            .OrderBy(p => p.Key == "FREQ" ? 0 : 1)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{p.Key}={p.Value}"));
    }

    private static string NormalizeGeo(string value)
    {
        string[] parts = value.Split(';');
        if (parts.Length != 2) return value;
        string[] numbers = new string[2];
        for (int i = 0; i < 2; i++)
        {
            if (!decimal.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal d)) return value;
            numbers[i] = d.ToString("0.############################", CultureInfo.InvariantCulture);
        }
        return $"{numbers[0]};{numbers[1]}";
    }

    private static Dictionary<string, List<string>> Flatten(Component root)
    {
        Dictionary<string, List<string>> into = new(StringComparer.Ordinal);
        Walk(root, "", into);
        return into;
    }

    private static void Walk(Component component, string path, Dictionary<string, List<string>> into)
    {
        if (path.Length > 0) into[path] = component.Properties.Select(p => p.Canonical).ToList();
        Dictionary<string, int> counters = new(StringComparer.Ordinal);
        foreach (Component child in component.Children)
        {
            string? key = ValueOf(child, "UID") ?? ValueOf(child, "TZID");
            if (key is null)
            {
                counters[child.Name] = counters.GetValueOrDefault(child.Name) + 1;
                key = "#" + counters[child.Name].ToString(CultureInfo.InvariantCulture);
            }
            if (ValueOf(child, "RECURRENCE-ID") is { } recurrenceId) key += "@" + recurrenceId;
            string childPath = $"{path}/{child.Name}[{key}]";
            while (into.ContainsKey(childPath)) childPath += "~";
            Walk(child, childPath, into);
        }
    }

    private static string? ValueOf(Component component, string property)
    {
        foreach ((string? name, string? value, string _) in component.Properties)
        {
            if (name == property) return value;
        }
        return null;
    }

    private static List<string> Minus(List<string> x, List<string> y)
    {
        Dictionary<string, int> remaining = y.GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        List<string> result = new();
        foreach (string s in x)
        {
            if (remaining.TryGetValue(s, out int n) && n > 0) remaining[s] = n - 1;
            else result.Add(s);
        }
        return result;
    }
}
