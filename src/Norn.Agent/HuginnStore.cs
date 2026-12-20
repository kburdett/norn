using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using Norn.Data;

namespace Norn.Agent;

/// <summary>
/// Huginn's own connection to the database, so agents never wait on (or for) the UI thread.
/// A <see cref="PimStore"/> is used from one thread at a time; sessions take turns here. Reads
/// see what the app and sync last committed (WAL).
/// </summary>
internal sealed class HuginnStore : IDisposable
{
    private readonly Lock _gate = new();
    private readonly ILogger _logger;
    private PimStore? _store;

    public HuginnStore(string database, ILogger logger)
    {
        _store = PimStore.Open(database);
        _logger = logger;
    }

    /// <summary>
    /// Runs one tool's read. A refusal (<see cref="McpException"/>) reaches the agent as it is;
    /// anything else is logged and reported without details, which could include task content.
    /// </summary>
    public T Read<T>(string tool, Func<PimStore, T> read)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            lock (_gate)
            {
                return read(_store ?? throw new McpException("Norn is closing."));
            }
        }
        catch (McpException)
        {
            _logger.ToolRefused(tool);
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.ToolFailed(tool, e);
            throw new McpException("Norn couldn't read your tasks just now. The details are in Norn's log.", e);
        }
        finally
        {
            long milliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _logger.ToolCalled(tool, milliseconds);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _store?.Dispose();
            _store = null;
        }
    }
}
