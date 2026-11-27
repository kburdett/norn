// Semantic comparison of two iCalendar texts, independent of Ical.Net.
//
// Each text is unfolded and parsed into a tree of components. Every property becomes a
// canonical string: upper-case name, parameters sorted by name with quotes removed, then the
// value exactly as written. Components are matched by path (name plus UID/TZID/RECURRENCE-ID,
// or position). Differences in order, folding, name case and parameter quoting are therefore
// ignored. Anything else that changed, appeared or vanished is reported.

internal static class Fidelity
{
    private sealed record Prop(string Name, List<(string Name, string Value)> Params, string Value)
    {
        public string Canonical =>
            Name + string.Concat(Params.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => $";{p.Name}={p.Value}")) + ":" + Value;
    }

    private sealed class Comp(string name)
    {
        public string Name { get; } = name;
        public List<Prop> Props { get; } = [];
        public List<Comp> Children { get; } = [];
    }

    /// <summary>Returns one line per difference; names in <paramref name="expected"/> are tagged "(expected)".</summary>
    public static List<string> Diff(string original, string rewritten, IReadOnlySet<string> expected)
    {
        var a = Flatten(Parse(original));
        var b = Flatten(Parse(rewritten));
        var result = new List<string>();
        foreach (var path in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal))
        {
            var left = a.GetValueOrDefault(path) ?? [];
            var right = b.GetValueOrDefault(path) ?? [];
            foreach (var p in MultisetMinus(left, right)) result.Add(Line(path, '-', p, expected));
            foreach (var p in MultisetMinus(right, left)) result.Add(Line(path, '+', p, expected));
        }
        return result;
    }

    private static string Line(string path, char sign, string prop, IReadOnlySet<string> expected)
    {
        var name = prop.Split(';', ':')[0];
        return $"{(expected.Contains(name) ? "(expected) " : "")}{path}  {sign} {prop}";
    }

    private static List<string> MultisetMinus(List<string> x, List<string> y)
    {
        var remaining = y.GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
        var result = new List<string>();
        foreach (var s in x)
        {
            if (remaining.TryGetValue(s, out var n) && n > 0) remaining[s] = n - 1;
            else result.Add(s);
        }
        return result;
    }

    private static Comp Parse(string text)
    {
        var root = new Comp("ROOT");
        var stack = new Stack<Comp>();
        stack.Push(root);
        foreach (var line in Unfold(text))
        {
            var p = ParseLine(line);
            if (p.Name == "BEGIN")
            {
                var c = new Comp(p.Value.ToUpperInvariant());
                stack.Peek().Children.Add(c);
                stack.Push(c);
            }
            else if (p.Name == "END") stack.Pop();
            else stack.Peek().Props.Add(p);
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
            if ((line[0] == ' ' || line[0] == '\t') && lines.Count > 0) lines[^1] += line[1..];
            else lines.Add(line);
        }
        return lines;
    }

    private static Prop ParseLine(string line)
    {
        var i = 0;
        while (i < line.Length && line[i] != ';' && line[i] != ':') i++;
        var name = line[..i].ToUpperInvariant();
        var ps = new List<(string, string)>();
        while (i < line.Length && line[i] == ';')
        {
            var s = ++i;
            while (line[i] != '=') i++;
            var pname = line[s..i].ToUpperInvariant();
            i++;
            var vals = new List<string>();
            while (true)
            {
                if (line[i] == '"')
                {
                    var e = line.IndexOf('"', i + 1);
                    vals.Add(line[(i + 1)..e]);
                    i = e + 1;
                }
                else
                {
                    s = i;
                    while (line[i] != ';' && line[i] != ':' && line[i] != ',') i++;
                    vals.Add(line[s..i]);
                }
                if (line[i] != ',') break;
                i++;
            }
            // Keep value boundaries: unquoted a,b is two values; quoted "a,b" is one value.
            ps.Add((pname, string.Join(",", vals.Select(v => v.Contains(',') ? $"\"{v}\"" : v))));
        }
        return new Prop(name, ps, i < line.Length ? line[(i + 1)..] : "");
    }

    private static Dictionary<string, List<string>> Flatten(Comp root)
    {
        var into = new Dictionary<string, List<string>>();
        Walk(root, "", into);
        return into;
    }

    private static void Walk(Comp c, string path, Dictionary<string, List<string>> into)
    {
        if (path.Length > 0) into[path] = c.Props.Select(p => p.Canonical).ToList();
        var counters = new Dictionary<string, int>();
        foreach (var ch in c.Children)
        {
            var key = ch.Props.FirstOrDefault(p => p.Name is "UID" or "TZID")?.Value;
            if (key is null)
            {
                counters[ch.Name] = counters.GetValueOrDefault(ch.Name) + 1;
                key = "#" + counters[ch.Name];
            }
            var rid = ch.Props.FirstOrDefault(p => p.Name == "RECURRENCE-ID")?.Value;
            if (rid is not null) key += "@" + rid;
            var childPath = $"{path}/{ch.Name}[{key}]";
            while (into.ContainsKey(childPath)) childPath += "~";
            Walk(ch, childPath, into);
        }
    }
}

/// <summary>
/// Hand-written, NOT captured from any client. Constructs that real clients write, chosen to
/// probe what a parse-and-reserialize library might lose or normalize.
/// </summary>
internal static class Synthetic
{
    public const string Name = "synthetic/edge-cases.ics";

    public static readonly string Text = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Norn//Synthetic edge cases//EN
        X-CAL-LEVEL;X-P=1:calendar-level x-prop
        BEGIN:VTIMEZONE
        TZID:America/New_York
        BEGIN:STANDARD
        TZNAME:EST
        TZOFFSETFROM:-0400
        TZOFFSETTO:-0500
        DTSTART:20071104T020000
        RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU
        END:STANDARD
        BEGIN:DAYLIGHT
        TZNAME:EDT
        TZOFFSETFROM:-0500
        TZOFFSETTO:-0400
        DTSTART:20070311T020000
        RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU
        END:DAYLIGHT
        END:VTIMEZONE
        BEGIN:VTODO
        UID:synthetic-1@norn.invalid
        DTSTAMP:20261127T200000Z
        CREATED:20261127T200000Z
        LAST-MODIFIED:20261127T200000Z
        SEQUENCE:3
        SUMMARY;LANGUAGE=en-US:Comma\, semicolon\; backslash\\ and newline\nsecond line
        DESCRIPTION;ALTREP="https://example.invalid/d;x=1":A folded description that is
          long enough to need folding\, with an escaped comma.
        COMMENT:Ünïcödé çhàràctérs and emoji 😀🎉 long enough to exceed seventy-five octets 😀🎉😀🎉
        COMMENT:second comment
        LOCATION;X-CUSTOM-PARAM=keep:Kitchen
        GEO:40.7128;-74.0060
        CATEGORIES:Errands,Home\,Garden
        CATEGORIES:Norn-Test
        CLASS:PRIVATE
        URL:https://example.invalid/task/1
        ATTACH;FMTTYPE=text/plain:https://example.invalid/a.txt
        RELATED-TO;RELTYPE=PARENT:parent@norn.invalid
        RELATED-TO;RELTYPE=SIBLING:sibling@norn.invalid
        DTSTART;TZID=America/New_York:20261210T090000
        DUE;VALUE=DATE-TIME;TZID=America/New_York:20261210T170000
        PRIORITY:5
        PERCENT-COMPLETE:40
        STATUS:IN-PROCESS
        RRULE:FREQ=WEEKLY;BYDAY=MO,WE;WKST=SU;COUNT=10
        EXDATE;TZID=America/New_York:20261216T090000,20261223T090000
        X-APPLE-SORT-ORDER:123456
        X-OC-HIDESUBTASKS:1
        X-TEST-PARAMS;X-PARAM="a:b";OTHER=1,2:value\, with comma
        x-lowercase-prop:keep
        BEGIN:VALARM
        TRIGGER;VALUE=DATE-TIME:20261210T130000Z
        ACTION:DISPLAY
        DESCRIPTION:Absolute alarm
        X-WR-ALARMUID:alarm-1
        END:VALARM
        BEGIN:VALARM
        TRIGGER;RELATED=END:-PT30M
        ACTION:DISPLAY
        DESCRIPTION:Relative alarm
        END:VALARM
        BEGIN:X-NORN-UNKNOWN
        X-INNER:unknown component content
        END:X-NORN-UNKNOWN
        END:VTODO
        BEGIN:VTODO
        UID:synthetic-2@norn.invalid
        DTSTAMP:20261127T200000Z
        SUMMARY:Undefined TZID and floating time
        DTSTART;TZID=Europe/Berlin:20261210T090000
        DUE:20261210T170000
        COMPLETED:20261201T100000Z
        STATUS:COMPLETED
        END:VTODO
        END:VCALENDAR

        """.Replace("\n", "\r\n", StringComparison.Ordinal);
}
