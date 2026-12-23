namespace Norn.Data;

/// <summary>
/// The app's writer connection to <c>pim.db</c>, shared by the user's edits, agents and sync. Each
/// operation has the store to itself and runs on the thread pool, so callers (the UI thread
/// included) wait only for other database work. It's one transaction: saved whole or, if it throws,
/// not at all. Sync takes a turn per step and never holds one during a request, so an edit doesn't
/// wait for the network; an item may therefore change while it's being uploaded, which
/// <see cref="PimStore"/>'s Complete methods allow for.
/// </summary>
/// <param name="store">The store to write to; the writer owns it from now on.</param>
public sealed class StoreWriter(PimStore store) : IAsyncDisposable
{
    // Not disposed: it holds no handle unless AvailableWaitHandle is used, and an operation that
    // arrives after DisposeAsync should find _closed set, not a disposed semaphore.
    private readonly SemaphoreSlim _turn = new(1, 1);
    private bool _closed; // read and written only while holding _turn

    /// <summary>Runs one operation. It must not keep the store, or use it after returning.</summary>
    /// <exception cref="ObjectDisposedException">The writer has been closed.</exception>
    public async Task<T> RunAsync<T>(Func<PimStore, T> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            // Not cancellable once started: a write is finished or never begun.
            return await Task.Run(() => store.AllOrNothing(() => operation(store)), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <inheritdoc cref="RunAsync{T}"/>
    public Task RunAsync(Action<PimStore> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return RunAsync(s =>
        {
            operation(s);
            return true;
        }, cancellationToken);
    }

    /// <summary>Closes the store once the operation in progress, if any, has finished.</summary>
    public async ValueTask DisposeAsync()
    {
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closed) return;
            _closed = true;
            store.Dispose();
        }
        finally
        {
            _turn.Release();
        }
    }
}
