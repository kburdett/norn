namespace Norn.Sync.Tests;

/// <summary>Small iCalendar texts for tests.</summary>
internal static class TestIcs
{
    public static string Todo(string uid, string summary, params string[] extra) =>
        string.Join("\r\n", [
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//test//EN",
            "BEGIN:VTODO", $"UID:{uid}", "DTSTAMP:20261127T200000Z", $"SUMMARY:{summary}", .. extra, "END:VTODO",
            "END:VCALENDAR", ""]);
}

/// <summary>A temporary SQLite file, deleted (with its WAL files) on dispose.</summary>
internal sealed class TempDatabase : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "norn-tests", Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        foreach (string? suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(Path + suffix); }
            catch (IOException) { /* best effort */ }
        }
    }
}
