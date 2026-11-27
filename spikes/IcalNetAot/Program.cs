// Exercises the parts of Ical.Net Norn depends on and prints a deterministic report.
// Run it JIT, then trimmed / Native AOT, and diff the reports: any difference is a finding.
//
// Usage: IcalNetAot <corpus-dir>

using System.Text;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;

var corpusDir = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "corpus");
#if TRIM_PROBE
// Deliberately trim-unsafe: proves the publish surfaces trim warnings (expect IL2057).
if (args.Length > 1) _ = Activator.CreateInstance(Type.GetType(args[1])!);
#endif
var report = new StringBuilder();
var failures = 0;

void Section(string title) => report.AppendLine().AppendLine($"=== {title} ===");

void Run(string name, Action action)
{
    try { action(); }
    catch (Exception ex)
    {
        failures++;
        report.AppendLine($"  !! {name}: {ex.GetType().Name}: {ex.Message}");
    }
}

static string Dt(CalDateTime? d) => d is null
    ? "-"
    : $"{d.Value:yyyy-MM-dd HH:mm:ss} tz={d.TzId ?? "floating"} hasTime={d.HasTime}";

// 1. Parse every corpus file, dump the fields Norn cares about, and round-trip it.
foreach (var file in Directory.EnumerateFiles(corpusDir, "*.ics", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
{
    var rel = Path.GetRelativePath(corpusDir, file).Replace('\\', '/');
    Section(rel);
    Run(rel, () =>
    {
        var text = File.ReadAllText(file);
        var cal = Calendar.Load(text)!;
        report.AppendLine($"  timezones={cal.TimeZones.Count} todos={cal.Todos.Count()}");

        foreach (var todo in cal.Todos.OrderBy(t => t.Uid, StringComparer.Ordinal))
        {
            report.AppendLine($"  [{todo.Uid}] {todo.Summary}");
            report.AppendLine($"    status={todo.Status} priority={todo.Priority} percent={todo.PercentComplete} seq={todo.Sequence}");
            report.AppendLine($"    dtstart={Dt(todo.DtStart)}");
            report.AppendLine($"    due={Dt(todo.Due)}");
            report.AppendLine($"    completed={Dt(todo.Completed)}");
            report.AppendLine($"    rrule={todo.RecurrenceRule?.ToString() ?? "-"}");
            report.AppendLine($"    categories={string.Join(",", todo.Categories)}");
            report.AppendLine($"    related-to={string.Join(",", todo.Properties.Where(p => p.Name == "RELATED-TO").Select(p => p.Value))}");
            report.AppendLine($"    x-props={string.Join(",", todo.Properties.Where(p => p.Name.StartsWith("X-", StringComparison.Ordinal)).Select(p => p.Name).Order(StringComparer.Ordinal))}");
            report.AppendLine($"    alarms={string.Join(" | ", todo.Alarms.Select(a => $"{a.Action} {a.Trigger?.Duration?.ToString() ?? Dt(a.Trigger?.DateTime)}"))}");

            if (todo.RecurrenceRule is not null && todo.DtStart is not null)
            {
                var next = todo.GetOccurrences(todo.DtStart).Take(4).Select(o => Dt(o.Period.StartTime));
                report.AppendLine($"    next={string.Join(" ; ", next)}");
            }
        }

        var serialized = new CalendarSerializer().SerializeToString(cal)!;
        if (Environment.GetEnvironmentVariable("SPIKE_DUMP_DIR") is { } dumpDir)
        {
            var dumpPath = Path.Combine(dumpDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dumpPath)!);
            File.WriteAllText(dumpPath, serialized);
        }
        var reparsed = Calendar.Load(serialized)!;
        report.AppendLine($"  roundtrip: byteExact={serialized == text} reparsedTodos={reparsed.Todos.Count()} len {text.Length}->{serialized.Length}");
    });
}

// 2. Hand-written recurrence cases the corpus does not cover (design.md: RRULE coverage).
Section("recurrence cases");
var cases = new (string Name, string Rule, string Start, string? Extra)[]
{
    ("2nd Tuesday",        "FREQ=MONTHLY;BYDAY=2TU",              "DTSTART;TZID=America/New_York:20261208T130000", null),
    ("last weekday",       "FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1", "DTSTART;VALUE=DATE:20261130", null),
    ("COUNT=3",            "FREQ=DAILY;COUNT=3",                  "DTSTART;VALUE=DATE:20261201", null),
    ("UNTIL",              "FREQ=WEEKLY;UNTIL=20261231",          "DTSTART;VALUE=DATE:20261203", null),
    ("EXDATE",             "FREQ=WEEKLY",                         "DTSTART;VALUE=DATE:20261201", "EXDATE;VALUE=DATE:20261208"),
    ("DST spring forward", "FREQ=DAILY;COUNT=3",                  "DTSTART;TZID=America/New_York:20270313T023000", null),
    ("DST fall back",      "FREQ=DAILY;COUNT=3",                  "DTSTART;TZID=America/New_York:20261031T013000", null),
};
foreach (var c in cases)
{
    Run(c.Name, () =>
    {
        var ics = string.Join("\r\n",
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Norn//Spike//EN",
            "BEGIN:VTODO", "UID:case@norn.invalid", "DTSTAMP:20261127T200000Z", c.Start,
            $"RRULE:{c.Rule}", c.Extra ?? "SUMMARY:case", "END:VTODO", "END:VCALENDAR", "");
        var todo = Calendar.Load(ics)!.Todos.Single();
        var occ = todo.GetOccurrences(todo.DtStart).Take(5).Select(o => Dt(o.Period.StartTime));
        report.AppendLine($"  {c.Name}: {string.Join(" ; ", occ)}");
    });
}

// 3. Build a task in code and serialize it (the create path).
Section("build + serialize");
Run("build", () =>
{
    var todo = new Todo
    {
        Uid = "built@norn.invalid",
        Summary = "Pay water bill",
        DtStart = new CalDateTime(2026, 12, 4),
        Due = new CalDateTime(2026, 12, 4),
        Priority = 5,
    };
    todo.Categories.Add("Household");
    todo.RecurrenceRule = new RecurrencePattern("FREQ=MONTHLY;BYMONTHDAY=4");
    todo.AddProperty("X-NORN-REPEAT-FROM", "COMPLETION");
    var cal = new Calendar();
    cal.Todos.Add(todo);
    var text = new CalendarSerializer().SerializeToString(cal)!;
    foreach (var line in text.Split("\r\n").Where(l => !l.StartsWith("DTSTAMP", StringComparison.Ordinal)))
        report.AppendLine($"  {line}");
});

// 4. Fidelity: does Ical.Net preserve the meaning of every property it was not asked to change?
//    Compared with Fidelity.Diff, which does not use Ical.Net.
var editedProps = new HashSet<string>(StringComparer.Ordinal)
    { "SUMMARY", "STATUS", "COMPLETED", "PERCENT-COMPLETE", "SEQUENCE", "DTSTAMP", "LAST-MODIFIED" };
var fidelityInputs = Directory.EnumerateFiles(corpusDir, "*.ics", SearchOption.AllDirectories)
    .Order(StringComparer.Ordinal)
    .Select(f => (Name: Path.GetRelativePath(corpusDir, f).Replace('\\', '/'), Text: File.ReadAllText(f)))
    .Append((Name: Synthetic.Name, Text: Synthetic.Text));
foreach (var (name, text) in fidelityInputs)
{
    Section($"fidelity: {name}");
    Run(name, () =>
    {
        var roundTrip = new CalendarSerializer().SerializeToString(Calendar.Load(text)!)!;
        var rtDiff = Fidelity.Diff(text, roundTrip, new HashSet<string>());
        report.AppendLine($"  round-trip: {rtDiff.Count} differences");
        foreach (var d in rtDiff) report.AppendLine($"    {d}");

        // A realistic Norn edit: complete every task.
        var cal = Calendar.Load(text)!;
        foreach (var todo in cal.Todos)
        {
            todo.Summary += " *";
            todo.Status = "COMPLETED";
            todo.Completed = new CalDateTime(2026, 11, 28, 12, 0, 0, "UTC");
            todo.PercentComplete = 100;
            todo.Sequence++;
        }
        var edited = new CalendarSerializer().SerializeToString(cal)!;
        var edDiff = Fidelity.Diff(text, edited, editedProps);
        var unexpected = edDiff.Where(d => !d.StartsWith("(expected)", StringComparison.Ordinal)).ToList();
        report.AppendLine($"  edit: {unexpected.Count} unexpected, {edDiff.Count - unexpected.Count} expected");
        foreach (var d in unexpected) report.AppendLine($"    {d}");
        if (name == Synthetic.Name)
            foreach (var d in edDiff.Except(unexpected)) report.AppendLine($"    {d}");

        if (Environment.GetEnvironmentVariable("SPIKE_DUMP_DIR") is { } dumpDir && name == Synthetic.Name)
        {
            Directory.CreateDirectory(Path.Combine(dumpDir, "synthetic"));
            File.WriteAllText(Path.Combine(dumpDir, "synthetic", "input.ics"), text);
            File.WriteAllText(Path.Combine(dumpDir, "synthetic", "roundtrip.ics"), roundTrip);
            File.WriteAllText(Path.Combine(dumpDir, "synthetic", "edited.ics"), edited);
        }
    });
}

report.AppendLine().AppendLine($"failures={failures}");
Console.Write(report.ToString());
return failures == 0 ? 0 : 1;
