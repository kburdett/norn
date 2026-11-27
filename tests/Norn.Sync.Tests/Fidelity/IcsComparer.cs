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
/// its own output (ADR 0003).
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
    private static readonly Dictionary<string, string> DefaultValueType = new(StringComparer.Ordinal)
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
        var before = Flatten(Parse(original));
        var after = Flatten(Parse(rewritten));
        var result = new List<IcsDifference>();
        foreach (var path in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            var left = before.GetValueOrDefault(path) ?? [];
            var right = after.GetValueOrDefault(path) ?? [];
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
        var root = new Component("ROOT");
        var stack = new Stack<Component>();
        stack.Push(root);
        foreach (var line in Unfold(text))
        {
            var (name, parameters, value) = ParseLine(line);
            if (name == "BEGIN")
            {
                var child = new Component(value.ToUpperInvariant());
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
        var lines = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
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
            var i = 0;
            while (line[i] != ';' && line[i] != ':') i++;
            var name = line[..i].ToUpperInvariant();
            var parameters = new List<(string, List<string>)>();
            while (line[i] == ';')
            {
                var start = ++i;
                while (line[i] != '=') i++;
                var paramName = line[start..i].ToUpperInvariant();
                i++;
                var values = new List<string>();
                while (true)
                {
                    if (line[i] == '"')
                    {
                        var end = line.IndexOf('"', i + 1);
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
        var kept = parameters.Where(p => !IsDefaultValueType(name, p));
        var paramText = string.Concat(kept
            .Select(p => $";{p.Name}={string.Join(',', p.Values.Select(QuoteIfNeeded))}")
            .Order(StringComparer.Ordinal));
        return $"{name}{paramText}:{NormalizeValue(name, value)}";
    }

    private static bool IsDefaultValueType(string property, (string Name, List<string> Values) parameter) =>
        parameter.Name == "VALUE"
        && parameter.Values.Count == 1
        && DefaultValueType.TryGetValue(property, out var type)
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
        var parts = new List<(string Key, string Value)>();
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq < 0) return value; // Not a well-formed RECUR; compare as written.
            var key = part[..eq].ToUpperInvariant();
            var val = part[(eq + 1)..];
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
        var parts = value.Split(';');
        if (parts.Length != 2) return value;
        var numbers = new string[2];
        for (var i = 0; i < 2; i++)
        {
            if (!decimal.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return value;
            numbers[i] = d.ToString("0.############################", CultureInfo.InvariantCulture);
        }
        return $"{numbers[0]};{numbers[1]}";
    }

    private static Dictionary<string, List<string>> Flatten(Component root)
    {
        var into = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        Walk(root, "", into);
        return into;
    }

    private static void Walk(Component component, string path, Dictionary<string, List<string>> into)
    {
        if (path.Length > 0) into[path] = component.Properties.Select(p => p.Canonical).ToList();
        var counters = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var child in component.Children)
        {
            var key = ValueOf(child, "UID") ?? ValueOf(child, "TZID");
            if (key is null)
            {
                counters[child.Name] = counters.GetValueOrDefault(child.Name) + 1;
                key = "#" + counters[child.Name].ToString(CultureInfo.InvariantCulture);
            }
            if (ValueOf(child, "RECURRENCE-ID") is { } recurrenceId) key += "@" + recurrenceId;
            var childPath = $"{path}/{child.Name}[{key}]";
            while (into.ContainsKey(childPath)) childPath += "~";
            Walk(child, childPath, into);
        }
    }

    private static string? ValueOf(Component component, string property)
    {
        foreach (var (name, value, _) in component.Properties)
        {
            if (name == property) return value;
        }
        return null;
    }

    private static List<string> Minus(List<string> x, List<string> y)
    {
        var remaining = y.GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var s in x)
        {
            if (remaining.TryGetValue(s, out var n) && n > 0) remaining[s] = n - 1;
            else result.Add(s);
        }
        return result;
    }
}
