using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Norn.App.Services;

/// <summary>
/// Norn's logging (design: "Diagnostics"): rolling text files in a <c>logs</c> folder next to the
/// database (<c>%LOCALAPPDATA%\Norn\logs</c> normally), one file a day, at most 10 MB each, kept for
/// 7 days; and the <c>Microsoft-Extensions-Logging</c> EventSource, for a live trace tool.
/// </summary>
/// <remarks>
/// What's logged: sync results and errors, push outcomes, HTTP requests (method, host, path,
/// status, time; verbose only), conflicts and failures. What's never logged: passwords or any
/// header, query strings, and task content (titles, notes): items are identified by their IDs.
/// </remarks>
public static class AppLog
{
    private static ILoggerFactory? s_factory;

    /// <summary>The folder the log files are in.</summary>
    public static string Folder => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(AppPaths.Database)) ?? ".", "logs");

    /// <summary>Verbose: also log each HTTP request (Debug level). Off by default.</summary>
    public static bool Verbose { get; private set; }

    /// <summary>Sets up logging once, at startup.</summary>
    public static void Start(bool verbose)
    {
        Verbose = verbose;
        s_factory = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Debug)
            .AddFilter((_, level) => level >= (Verbose ? LogLevel.Debug : LogLevel.Information))
            .AddProvider(new FileLoggerProvider(Folder))
            .AddEventSourceLogger());
    }

    /// <summary>Turns verbose logging on or off (from the settings page; takes effect at once).</summary>
    public static void SetVerbose(bool verbose) => Verbose = verbose;

    public static ILogger For(string category) => (s_factory ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance).CreateLogger(category);

    public static void Stop() => s_factory?.Dispose();
}

/// <summary>Writes log lines to <c>norn-YYYYMMDD.log</c>, rolling to <c>-1</c>, <c>-2</c> … past 10 MB; deletes files older than 7 days.</summary>
internal sealed partial class FileLoggerProvider : ILoggerProvider
{
    private const long MaxBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan s_keepFor = TimeSpan.FromDays(7);

    private readonly string _folder;
    private readonly Lock _lock = new();
    private StreamWriter? _writer;
    private string? _path;

    public FileLoggerProvider(string folder)
    {
        _folder = folder;
        try
        {
            Directory.CreateDirectory(folder);
            foreach (string old in Directory.EnumerateFiles(folder, "norn-*.log"))
                if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow - s_keepFor) File.Delete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Logging is best-effort: never stop the app over it.
        }
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal void Write(string line)
    {
        lock (_lock)
        {
            try
            {
                StreamWriter writer = WriterFor(DateTime.Now);
                writer.WriteLine(line);
                writer.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort, as above.
            }
        }
    }

    /// <summary>Today's file, or the next numbered one once it's full.</summary>
    private StreamWriter WriterFor(DateTime now)
    {
        if (_writer is not null && _path is not null && _path.Contains(now.ToString("yyyyMMdd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            && _writer.BaseStream.Length < MaxBytes)
        {
            return _writer;
        }
        _writer?.Dispose();
        string day = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        for (int n = 0; ; n++)
        {
            string path = Path.Combine(_folder, n == 0 ? $"norn-{day}.log" : $"norn-{day}-{n.ToString(CultureInfo.InvariantCulture)}.log");
            if (File.Exists(path) && new FileInfo(path).Length >= MaxBytes) continue;
            _path = path;
            _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
            return _writer;
        }
    }

    public void Dispose()
    {
        lock (_lock) _writer?.Dispose();
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            string level = logLevel switch
            {
                LogLevel.Trace => "TRC",
                LogLevel.Debug => "DBG",
                LogLevel.Information => "INF",
                LogLevel.Warning => "WRN",
                LogLevel.Error => "ERR",
                LogLevel.Critical => "CRT",
                _ => "   ",
            };
            string line = $"{DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture)} {level} {category}: {formatter(state, exception)}";
            if (exception is not null) line += Environment.NewLine + exception;
            provider.Write(line);
        }
    }
}

/// <summary>
/// Logs each CalDAV request at Debug (verbose only): method, host and path, status and time.
/// Never headers (so never the password), query strings or bodies.
/// </summary>
internal sealed partial class HttpLoggingHandler(ILogger logger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        string target = request.RequestUri is { } uri ? uri.Host + uri.AbsolutePath : "?";
        try
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (logger.IsEnabled(LogLevel.Debug))
                logger.Request(request.Method.Method, target, (int)response.StatusCode, (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return response;
        }
        catch (HttpRequestException ex)
        {
            logger.RequestFailed(request.Method.Method, target, ex.Message);
            throw;
        }
    }
}
