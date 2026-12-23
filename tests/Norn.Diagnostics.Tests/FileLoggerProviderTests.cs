using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Norn.Diagnostics.Tests;

/// <summary>The rolling file logger: what it writes where, and that logging never fails the caller.</summary>
public sealed class FileLoggerProviderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "norn-log-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.Zero)) { };

    public FileLoggerProviderTests() => _clock.SetLocalTimeZone(TimeZoneInfo.Utc);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private FileLoggerProvider NewProvider(long maxBytes = FileLoggerProvider.DefaultMaxBytes) => new(_folder, _clock, maxBytes);

    private string[] Files() => Directory.GetFiles(_folder, "norn-*.log").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;

    private string Read(string name) => File.ReadAllText(Path.Combine(_folder, name));

    [Fact]
    public void WritesLevelCategoryAndMessage()
    {
        using (FileLoggerProvider provider = NewProvider())
        {
            provider.CreateLogger("Norn.Sync").LogInformation("Synced {Count} list(s)", 2);
        }

        Assert.Equal(["norn-20261220.log"], Files());
        Assert.Equal("2026-12-20T09:30:00.000+00:00 INF Norn.Sync: Synced 2 list(s)" + Environment.NewLine, Read("norn-20261220.log"));
    }

    [Fact]
    public void AppendsTheExceptionAfterTheMessage()
    {
        using (FileLoggerProvider provider = NewProvider())
        {
            provider.CreateLogger("Norn").LogError(new InvalidOperationException("boom"), "Failed");
        }

        string text = Read("norn-20261220.log");
        Assert.Contains("ERR Norn: Failed" + Environment.NewLine + "System.InvalidOperationException: boom", text, StringComparison.Ordinal);
    }

    [Fact]
    public void StartsANewFileEachDay()
    {
        using (FileLoggerProvider provider = NewProvider())
        {
            ILogger logger = provider.CreateLogger("Norn");
            logger.LogInformation("one");
            SpinUntilWritten("norn-20261220.log");
            _clock.Advance(TimeSpan.FromDays(1));
            logger.LogInformation("two");
        }

        Assert.Equal(["norn-20261220.log", "norn-20261221.log"], Files());
        Assert.Contains("two", Read("norn-20261221.log"), StringComparison.Ordinal);
    }

    [Fact]
    public void RollsToANumberedFileWhenFull()
    {
        using (FileLoggerProvider provider = NewProvider(maxBytes: 100))
        {
            ILogger logger = provider.CreateLogger("Norn");
            // Each line is over 100 bytes, so each fills a file; in one burst or several.
            for (int i = 0; i < 3; i++) logger.LogInformation("line {Number}, long enough on its own to fill a whole 100-byte log file", i);
        }

        Assert.Equal(["norn-20261220-1.log", "norn-20261220-2.log", "norn-20261220.log"], Files());
    }

    [Fact]
    public void DeletesFilesOlderThanAWeek()
    {
        Directory.CreateDirectory(_folder);
        string old = Path.Combine(_folder, "norn-20261201.log");
        string recent = Path.Combine(_folder, "norn-20261218.log");
        string other = Path.Combine(_folder, "crash.log");
        foreach (string path in new[] { old, recent, other }) File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(old, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(recent, new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(other, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));

        NewProvider().Dispose();

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other)); // only Norn's own rolling files
    }

    [Fact]
    public void DeletesOldFilesEachNewDayWhileItRuns()
    {
        Directory.CreateDirectory(_folder);
        string old = Path.Combine(_folder, "norn-20261214.log");
        File.WriteAllText(old, "x");
        File.SetLastWriteTimeUtc(old, new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc)); // six days: kept at the start

        using (FileLoggerProvider provider = NewProvider())
        {
            ILogger logger = provider.CreateLogger("Norn");
            logger.LogInformation("one");
            SpinUntilWritten("norn-20261220.log");
            Assert.True(File.Exists(old));
            _clock.Advance(TimeSpan.FromDays(2));
            logger.LogInformation("two");
        }

        Assert.False(File.Exists(old));
        Assert.Contains("norn-20261222.log", Files());
    }

    [Fact]
    public void LoggingAfterDisposeIsDroppedQuietly()
    {
        FileLoggerProvider provider = NewProvider();
        ILogger logger = provider.CreateLogger("Norn");
        provider.Dispose();

        logger.LogWarning("too late");

        Assert.False(logger.IsEnabled(LogLevel.Warning));
        Assert.False(Directory.Exists(_folder) && Files().Length > 0 && Read(Files()[0]).Contains("too late", StringComparison.Ordinal));
        provider.Dispose(); // twice is fine
    }

    [Fact]
    public void AFormatterThatThrowsLosesOnlyItsLine()
    {
        using (FileLoggerProvider provider = NewProvider())
        {
            ILogger logger = provider.CreateLogger("Norn");
            logger.Log<object?>(LogLevel.Information, default, null, null, (_, _) => throw new FormatException("bad"));
            logger.LogInformation("after");
        }

        Assert.Contains("after", Read("norn-20261220.log"), StringComparison.Ordinal);
    }

    [Fact]
    public void AFolderThatCantBeWrittenNeverFailsTheCaller()
    {
        // The "folder" is a file, so creating the log file fails every time.
        File.WriteAllText(_folder, "not a folder");
        try
        {
            using FileLoggerProvider provider = NewProvider();
            ILogger logger = provider.CreateLogger("Norn");
            for (int i = 0; i < 10; i++) logger.LogError(new IOException("disk"), "Line {Number}", i);
        }
        finally
        {
            File.Delete(_folder);
        }
    }

    [Fact]
    public void AFileInUseLosesItsLinesAndIsWrittenAgainOnceFree()
    {
        Directory.CreateDirectory(_folder);
        string path = Path.Combine(_folder, "norn-20261220.log");
        using (FileStream held = new(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            using FileLoggerProvider locked = NewProvider();
            locked.CreateLogger("Norn").LogInformation("while locked");
        }

        using (FileLoggerProvider free = NewProvider()) free.CreateLogger("Norn").LogInformation("once free");

        string text = Read("norn-20261220.log");
        Assert.Contains("once free", text, StringComparison.Ordinal);
        Assert.DoesNotContain("while locked", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(LogLevel.Trace, "TRC")]
    [InlineData(LogLevel.Debug, "DBG")]
    [InlineData(LogLevel.Warning, "WRN")]
    [InlineData(LogLevel.Critical, "CRT")]
    public void EachLevelHasItsOwnMark(LogLevel level, string mark)
    {
        using (FileLoggerProvider provider = NewProvider()) provider.CreateLogger("Norn").Log(level, "x");
        Assert.Contains($" {mark} Norn: x", Read("norn-20261220.log"), StringComparison.Ordinal);
    }

    [Fact]
    public void WritesEverythingQueuedBeforeDispose()
    {
        using (FileLoggerProvider provider = NewProvider())
        {
            ILogger logger = provider.CreateLogger("Norn");
            for (int i = 0; i < 500; i++) logger.LogInformation("Line {Number}", i);
        }

        string[] lines = File.ReadAllLines(Path.Combine(_folder, "norn-20261220.log"));
        Assert.Equal(500, lines.Length);
        Assert.EndsWith("Line 499", lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void SaysHowManyLinesWereDroppedWhenTheDiskFallsBehind()
    {
        const int Extra = 500;
        using ManualResetEventSlim diskIsBack = new();
        using (FileLoggerProvider provider = new(_folder, new StuckWriterClock(diskIsBack)))
        {
            ILogger logger = provider.CreateLogger("Norn");
            for (int i = 0; i < FileLoggerProvider.QueueCapacity + Extra; i++) logger.LogInformation("Line {Number}", i);
            diskIsBack.Set();
        }

        string[] lines = File.ReadAllLines(Path.Combine(_folder, "norn-20261220.log"));
        int written = lines.Count(l => l.Contains(": Line ", StringComparison.Ordinal));
        int dropped = FileLoggerProvider.QueueCapacity + Extra - written;
        Assert.InRange(dropped, Extra - 1, Extra); // the writer may have taken one line off the queue
        Assert.Contains(lines, l => l.EndsWith($"WRN Norn.Diagnostics: {dropped} log line(s) dropped: logging fell behind", StringComparison.Ordinal));
    }

    /// <summary>Holds up the writing task, which asks the time to pick its file, but not the thread that logs.</summary>
    private sealed class StuckWriterClock(ManualResetEventSlim release) : TimeProvider
    {
        private readonly int _logging = Environment.CurrentManagedThreadId;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow()
        {
            if (Environment.CurrentManagedThreadId != _logging) release.Wait(TimeSpan.FromSeconds(10));
            return new DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.Zero);
        }
    }

    [Fact]
    public void ScopesAreIgnored()
    {
        using FileLoggerProvider provider = NewProvider();
        Assert.Null(provider.CreateLogger("Norn").BeginScope("scope"));
        Assert.False(provider.CreateLogger("Norn").IsEnabled(LogLevel.None));
    }

    /// <summary>Waits (briefly) until the background writer has put something in <paramref name="name"/>.</summary>
    private void SpinUntilWritten(string name)
    {
        string path = Path.Combine(_folder, name);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            try
            {
                return File.Exists(path) && new FileInfo(path).Length > 0;
            }
            catch (IOException)
            {
                return false;
            }
        }, TimeSpan.FromSeconds(5)), $"Nothing was written to {name}.");
    }
}
