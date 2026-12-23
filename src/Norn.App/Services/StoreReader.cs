using Norn.Data;

namespace Norn.App.Services;

/// <summary>
/// A connection of its own for reading <c>pim.db</c> off the UI thread. A <see cref="PimStore"/>
/// can only do one thing at a time, so reads run one after another, in the order asked for.
/// Called from the UI thread; what's passed in runs on the thread pool.
/// </summary>
public sealed partial class StoreReader(string path, TimeProvider clock) : IAsyncDisposable
{
    private PimStore? _store; // touched only by the queued work, never two at once
    private Task _last = Task.CompletedTask;
    private bool _closed;

    /// <summary>Runs <paramref name="read"/> after the reads before it. The first one opens the connection.</summary>
    /// <exception cref="ObjectDisposedException">The reader has been closed.</exception>
    public Task<T> ReadAsync<T>(Func<PimStore, T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        ObjectDisposedException.ThrowIf(_closed, this);
        // Whether the read before it failed is that caller's business.
        Task<T> next = _last.ContinueWith(_ => read(_store ??= PimStore.Open(path, clock)),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        _last = next;
        return next;
    }

    /// <summary>Accepts no more reads, and closes the connection once the last one has finished.</summary>
    public ValueTask DisposeAsync()
    {
        _closed = true;
        _last = _last.ContinueWith(_ =>
        {
            _store?.Dispose();
            _store = null;
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return new ValueTask(_last);
    }
}
