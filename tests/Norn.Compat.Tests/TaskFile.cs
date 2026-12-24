namespace Norn.Compat.Tests;

/// <summary>
/// A file from <c>tests/corpus</c> or <c>tests/fixtures</c>, split into one calendar per task, as a
/// server stores them. Split as text, so every property goes to the server as the app wrote it.
/// </summary>
internal sealed record TaskFile(string Name, IReadOnlyDictionary<string, string> Tasks)
{
    public static IReadOnlyList<TaskFile> All { get; } =
    [
        .. new[] { "corpus", "fixtures" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, folder), "*.ics", SearchOption.AllDirectories))
            .Select(path => new TaskFile(Path.GetRelativePath(AppContext.BaseDirectory, path).Replace('\\', '/'), Split(File.ReadAllLines(path))))
            .Where(f => f.Tasks.Count > 0)
            .OrderBy(f => f.Name, StringComparer.Ordinal),
    ];

    private static Dictionary<string, string> Split(string[] lines)
    {
        List<string> header = [], timeZones = [];
        Dictionary<string, List<string>> tasks = new(StringComparer.Ordinal); // a task's changed occurrences share its UID
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i] is "BEGIN:VCALENDAR" or "END:VCALENDAR" or "") continue;
            if (!lines[i].StartsWith("BEGIN:", StringComparison.Ordinal))
            {
                header.Add(lines[i]);
                continue;
            }
            int end = Array.IndexOf(lines, "END:" + lines[i]["BEGIN:".Length..], i);
            string[] component = lines[i..(end + 1)];
            if (lines[i] == "BEGIN:VTIMEZONE") timeZones.AddRange(component);
            if (lines[i] == "BEGIN:VTODO")
            {
                string uid = component.First(l => l.StartsWith("UID:", StringComparison.Ordinal))["UID:".Length..];
                if (!tasks.TryGetValue(uid, out List<string>? sameUid)) tasks[uid] = sameUid = [];
                sameUid.AddRange(component);
            }
            i = end;
        }
        return tasks.ToDictionary(
            t => t.Key, t => string.Join("\r\n", ["BEGIN:VCALENDAR", .. header, .. timeZones, .. t.Value, "END:VCALENDAR", ""]),
            StringComparer.Ordinal);
    }
}
