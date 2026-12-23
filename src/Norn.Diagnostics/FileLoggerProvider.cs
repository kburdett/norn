using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Norn.Diagnostics;

/// <summary>
/// Writes log lines to <c>norn-YYYYMMDD.log</c> in a folder, rolling to <c>-1</c>, <c>-2</c> … past
/// a size limit, and deletes files older than a week: when it starts, and each new day.
/// </summary>
/// <remarks>
/// Logging never waits on the disk and never fails the code that logs: a line is formatted and
/// queued, and one background task writes the queue out. Any failure (a full disk, a locked file,
/// a formatter that throws) loses that line, never more. Lines logged after <see cref="Dispose"/>
/// are dropped. If the queue fills faster than the disk keeps up, new lines are dropped and the
/// file says how many.
/// </remarks>
public sealed class FileLoggerProvider : ILoggerProvider
{
    /// <summary>A file this big starts the next numbered one.</summary>
    public const long DefaultMaxBytes = 10 * 1024 * 1024;

    /// <summary>Lines waiting to be written; past this, new ones are dropped (and counted).</summary>
    internal const int QueueCapacity = 10_000;

    private static readonly TimeSpan s_defaultKeepFor = TimeSpan.FromDays(7);
    private static readonly UTF8Encoding s_encoding = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly int s_newLineBytes = s_encoding.GetByteCount(Environment.NewLine);

    /// <summary>How long <see cref="Dispose"/> waits for the queue to be written out.</summary>
    private static readonly TimeSpan s_drainTimeout = TimeSpan.FromSeconds(2);

    private readonly string _folder;
    private readonly TimeProvider _clock;
    private readonly long _maxBytes;
    private readonly TimeSpan _keepFor;
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(
        // Wait, so that TryWrite says when the queue is full (it never waits); with DropWrite it claims success.
        new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly Task _writing;
    private long _dropped;
    private volatile bool _stopped;

    // Used only by the writing task.
    private StreamWriter? _writer;
    private string? _day;
    private long _bytes; // the file's size including what's still buffered (BaseStream.Length isn't)

    public FileLoggerProvider(string folder, TimeProvider? clock = null, long maxBytes = DefaultMaxBytes, TimeSpan? keepFor = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _folder = folder;
        _clock = clock ?? TimeProvider.System;
        _maxBytes = maxBytes;
        _keepFor = keepFor ?? s_defaultKeepFor;
        // The old-file cleanup and every write happen here, off the caller's thread.
        _writing = Task.Run(WriteAllAsync);
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    /// <summary>Queues a line; never blocks and never throws.</summary>
    internal void Enqueue(string line)
    {
        if (_stopped) return;
        if (!_queue.Writer.TryWrite(line)) Interlocked.Increment(ref _dropped);
    }

    /// <summary>Writes out what's queued (waiting briefly), then closes the file. Later lines are dropped.</summary>
    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        _queue.Writer.TryComplete();
        // Bounded, so closing never hangs on a stuck disk; the task swallows its own failures.
        _ = _writing.Wait(s_drainTimeout);
    }

    private async Task WriteAllAsync()
    {
        DeleteOldFiles();
        ChannelReader<string> reader = _queue.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            // Write whatever has queued up, then flush once: one disk write per burst, not per line.
            while (reader.TryRead(out string? line)) Write(line);
            if (Interlocked.Exchange(ref _dropped, 0) is long dropped and > 0)
                Write($"{Timestamp()} WRN Norn.Diagnostics: {dropped.ToString(CultureInfo.InvariantCulture)} log line(s) dropped: logging fell behind");
            Flush();
        }
        Close();
    }

    private void Write(string line)
    {
        try
        {
            StreamWriter writer = WriterForToday();
            writer.WriteLine(line);
            _bytes += s_encoding.GetByteCount(line) + s_newLineBytes;
        }
#pragma warning disable CA1031 // Best effort: a failed write loses the line, never the app (see the class remarks).
        catch (Exception)
#pragma warning restore CA1031
        {
            Close(); // the next line tries a fresh file
        }
    }

    private void Flush()
    {
        try
        {
            _writer?.Flush();
        }
#pragma warning disable CA1031 // Best effort, as in Write.
        catch (Exception)
#pragma warning restore CA1031
        {
            Close();
        }
    }

    private void Close()
    {
        try
        {
            _writer?.Dispose();
        }
#pragma warning disable CA1031, RCS1075 // Closing a file that already failed: nothing more to lose.
        catch (Exception)
#pragma warning restore CA1031, RCS1075
        {
        }
        _writer = null;
    }

    /// <summary>Today's file, or the next numbered one once it's full.</summary>
    private StreamWriter WriterForToday()
    {
        string day = _clock.GetLocalNow().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (_writer is not null && _day == day && _bytes < _maxBytes) return _writer;
        Close();
        if (_day is not null && _day != day) DeleteOldFiles();
        Directory.CreateDirectory(_folder);
        for (int n = 0; ; n++)
        {
            string path = Path.Combine(_folder, n == 0 ? $"norn-{day}.log" : $"norn-{day}-{n.ToString(CultureInfo.InvariantCulture)}.log");
            if (File.Exists(path) && new FileInfo(path).Length >= _maxBytes) continue;
            FileStream stream = new(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _writer = new StreamWriter(stream, s_encoding);
            _bytes = stream.Length;
            _day = day;
            return _writer;
        }
    }

    private void DeleteOldFiles()
    {
        try
        {
            if (!Directory.Exists(_folder)) return;
            DateTime cutoff = (_clock.GetUtcNow() - _keepFor).UtcDateTime;
            foreach (string old in Directory.EnumerateFiles(_folder, "norn-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(old) < cutoff) File.Delete(old);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use or protected: try again tomorrow, or next start.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder can't be listed: nothing to clean up now.
        }
    }

    private string Timestamp() => _clock.GetLocalNow().ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    private static string LevelText(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "   ",
    };

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && !provider._stopped;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            try
            {
                string line = $"{provider.Timestamp()} {LevelText(logLevel)} {category}: {formatter(state, exception)}";
                if (exception is not null) line += Environment.NewLine + exception;
                provider.Enqueue(line);
            }
#pragma warning disable CA1031, RCS1075 // Logging must never fail the caller: a formatter or ToString that throws loses the line.
            catch (Exception)
#pragma warning restore CA1031, RCS1075
            {
            }
        }
    }
}
