using Norn.Core.Ics;

namespace Norn.Sync.Tests.Fidelity;

/// <summary>An iCalendar file to check, named relative to the test output folder.</summary>
public sealed record FidelityInput(string Name, string Text)
{
    public override string ToString() => Name;
}

/// <summary>
/// The fidelity checks from ADR 0003, independent of any test framework, so the same checks
/// run under xUnit (FidelityTests) and as a Native AOT app (Norn.Sync.Tests.Aot).
/// Each check returns a list of failures; empty means it passed.
/// </summary>
public static class FidelityChecks
{
    private static readonly string[] InputFolders = ["corpus", "fixtures"];

    /// <summary>The real captures in <c>corpus/</c> plus the hand-written files in <c>fixtures/</c>.</summary>
    public static IReadOnlyList<FidelityInput> LoadInputs(string baseDirectory) =>
        InputFolders
            .Select(folder => Path.Combine(baseDirectory, folder))
            .Where(Directory.Exists)
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.ics", SearchOption.AllDirectories))
            .Select(path => new FidelityInput(
                Path.GetRelativePath(baseDirectory, path).Replace('\\', '/'),
                File.ReadAllText(path)))
            .OrderBy(i => i.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>Parse and serialize unchanged: nothing may change meaning.</summary>
    public static IReadOnlyList<string> CheckRoundTrip(FidelityInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var output = IcsCodec.Serialize(IcsCodec.Parse(input.Text));
        return Reconcile(input.Name, IcsComparer.Compare(input.Text, output));
    }

    /// <summary>
    /// Apply <paramref name="edit"/> to every task: only the edit's own properties (and
    /// bookkeeping) may change, only on the edited tasks, and the edit must take effect.
    /// </summary>
    public static IReadOnlyList<string> CheckEdit(FidelityInput input, TodoEdit edit)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(edit);

        var calendar = IcsCodec.Parse(input.Text);
        var editedUids = new List<string>();
        foreach (var todo in calendar.Todos)
        {
            if (!edit.Apply(todo)) continue;
            TodoEdits.ApplyBookkeeping(todo);
            editedUids.Add(todo.Uid ?? throw new InvalidOperationException($"{input.Name}: a VTODO has no UID."));
        }
        var diffs = IcsComparer.Compare(input.Text, IcsCodec.Serialize(calendar));

        bool Allowed(IcsDifference d) =>
            editedUids.Any(uid => IsTodo(d.Path, uid))
            && (edit.Properties.Contains(d.Name) || TodoEdits.Bookkeeping.Contains(d.Name));

        var failures = Reconcile(input.Name, diffs.Where(d => !Allowed(d)).ToList());
        foreach (var uid in editedUids)
        {
            if (!diffs.Any(d => IsTodo(d.Path, uid) && edit.Properties.Contains(d.Name)))
                failures.Add($"edit '{edit.Name}' had no effect on VTODO {uid}");
        }
        return failures;
    }

    /// <summary>True if <paramref name="path"/> is the task itself (not one of its alarms).</summary>
    private static bool IsTodo(string path, string uid)
    {
        var last = path[(path.LastIndexOf('/') + 1)..];
        return last == $"VTODO[{uid}]" || last.StartsWith($"VTODO[{uid}@", StringComparison.Ordinal);
    }

    private static List<string> Reconcile(string inputName, IReadOnlyList<IcsDifference> diffs)
    {
        var known = KnownLosses.For(inputName);
        var actual = diffs.Select(d => d.ToString()).ToList();
        var failures = actual.Where(d => !known.Contains(d)).Select(d => $"unexpected change: {d}").ToList();
        failures.AddRange(known.Where(k => !actual.Contains(k))
            .Select(k => $"known loss no longer happens; remove it from KnownLosses: {k}"));
        return failures;
    }
}
