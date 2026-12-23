using Microsoft.Data.Sqlite;

namespace Norn.Data;

public sealed partial class PimStore
{
    /// <summary>The transaction in progress, if any.</summary>
    private StoreTransaction? _transaction;

    /// <summary>
    /// Runs several changes as one: all of them are saved or, if this throws, none.
    /// <see cref="StoreWriter"/> does this for each operation.
    /// </summary>
    public T AllOrNothing<T>(Func<T> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        using StoreTransaction transaction = BeginTransaction();
        T result = changes();
        transaction.Commit();
        return result;
    }

    /// <summary>
    /// Starts a transaction, or joins the one in progress: a change made of other changes is then
    /// saved as a whole, when the outermost commits.
    /// </summary>
    private StoreTransaction BeginTransaction() => new(this);

    private sealed class StoreTransaction : IDisposable
    {
        private readonly PimStore _store;
        private readonly StoreTransaction? _outer; // null for the outermost
        private bool _committed;
        private bool _partFailed;

        public StoreTransaction(PimStore store)
        {
            _store = store;
            _outer = store._transaction;
            Sqlite = _outer?.Sqlite ?? store._connection.BeginTransaction();
            if (_outer is null) store._transaction = this;
        }

        public SqliteTransaction Sqlite { get; }

        /// <summary>Saves the changes, or leaves that to the transaction this one joined.</summary>
        public void Commit()
        {
            if (_outer is null)
            {
                // SQLite has the failed part's changes still: saving the rest would save half of it.
                if (_partFailed) throw new InvalidOperationException("Part of this change failed, so none of it was saved.");
                Sqlite.Commit();
            }
            _committed = true;
        }

        /// <summary>Without <see cref="Commit"/>, undoes everything, the changes of the transaction this one joined included.</summary>
        public void Dispose()
        {
            if (_outer is not null)
            {
                if (!_committed) _outer._partFailed = true;
                return;
            }
            _store._transaction = null;
            Sqlite.Dispose();
        }
    }
}
