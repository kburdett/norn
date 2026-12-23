namespace Norn.Tests;

/// <summary>A temporary SQLite file, deleted (with its WAL files) on dispose.</summary>
internal sealed class TempDatabase : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "norn-tests", Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(Path + suffix); }
            catch (IOException) { /* best effort */ }
        }
    }
}
