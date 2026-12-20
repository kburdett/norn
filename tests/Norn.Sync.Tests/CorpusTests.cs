namespace Norn.Sync.Tests;

/// <summary>
/// Sanity checks that the captured VTODO corpus is present and well-formed.
/// Round-trip and recurrence tests will build on these files.
/// </summary>
public class CorpusTests
{
    public static TheoryData<string> CorpusFiles()
    {
        TheoryData<string> data = new();
        foreach (string path in Directory.EnumerateFiles(CorpusRoot, "*.ics", SearchOption.AllDirectories))
        {
            data.Add(Path.GetRelativePath(CorpusRoot, path));
        }
        return data;
    }

    private static string CorpusRoot => Path.Combine(AppContext.BaseDirectory, "corpus");

    [Fact]
    public void CorpusIsCopiedToOutput()
    {
        Assert.NotEmpty(CorpusFiles());
    }

    [Theory]
    [MemberData(nameof(CorpusFiles))]
    public void CorpusFileIsAVCalendarWithTasks(string relativePath)
    {
        string text = File.ReadAllText(Path.Combine(CorpusRoot, relativePath));

        Assert.StartsWith("BEGIN:VCALENDAR", text, StringComparison.Ordinal);
        Assert.Contains("END:VCALENDAR", text, StringComparison.Ordinal);
        Assert.Contains("BEGIN:VTODO", text, StringComparison.Ordinal);
    }
}
