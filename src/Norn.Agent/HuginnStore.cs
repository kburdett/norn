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
    /// Runs one tool's read, in turn with other sessions' (see <see cref="ToolGuard"/> for what the
    /// agent is told if it's refused or fails).
    /// </summary>
    public T Read<T>(string tool, Func<PimStore, T> read) =>
        ToolGuard.Run(_logger, tool, ToolGuard.ReadFailed, () =>
        {
            lock (_gate)
            {
                return read(_store ?? throw new McpException("Norn is closing."));
            }
        });

    public void Dispose()
    {
        lock (_gate)
        {
            _store?.Dispose();
            _store = null;
        }
    }
}
