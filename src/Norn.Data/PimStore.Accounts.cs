using Microsoft.Data.Sqlite;

namespace Norn.Data;

/// <summary>One sync of one list that changed something or failed, from the sync history (for the Diagnostics page).</summary>
public sealed record SyncLogEntry(string Finished, string? ListName, string Result, string? Detail);

public sealed partial class PimStore
{
    /// <summary>How many syncs the history keeps, over all lists; older ones are dropped as new ones arrive.</summary>
    public const int SyncLogKept = 500;

    /// <summary>The most recent syncs in the history, newest first.</summary>
    public IReadOnlyList<SyncLogEntry> GetSyncLog(int limit = 100)
    {
        using SqliteCommand command = Command("""
            SELECT l.finished, COALESCE(c.display_name, c.href), l.result, l.detail
            FROM sync_log l LEFT JOIN collections c ON c.id = l.collection_id
            ORDER BY l.id DESC LIMIT $limit
            """, ("$limit", limit));
        using SqliteDataReader reader = command.ExecuteReader();
        List<SyncLogEntry> entries = new();
        while (reader.Read())
            entries.Add(new SyncLogEntry(reader.GetString(0), NullableString(reader, 1), reader.GetString(2), NullableString(reader, 3)));
        return entries;
    }

    /// <summary>Local changes not yet on the server for an account (what a rebuild or removal would discard).</summary>
    public int CountPendingChanges(long accountId)
    {
        using SqliteCommand command = Command("""
            SELECT COUNT(*) FROM outbox o JOIN items i ON i.id = o.item_id JOIN collections c ON c.id = i.collection_id
            WHERE c.account_id = $account
            """, ("$account", accountId));
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// "Rebuild from server": forgets everything Norn holds for the account's lists (tasks, pending
    /// changes, conflict copies) and their sync state, so the next sync downloads it all afresh. The
    /// lists themselves and the account stay. Local changes not yet pushed are lost.
    /// </summary>
    public void RebuildAccount(long accountId)
    {
        using StoreTransaction transaction = BeginTransaction();
        DeleteItemsIn(transaction, AccountLists, accountId);
        Execute(transaction, "UPDATE collections SET sync_token = NULL, ctag = NULL, last_synced_at = NULL WHERE account_id = $account",
            ("$account", accountId));
        transaction.Commit();
    }

    /// <summary>
    /// Removes an account and everything Norn holds for it. Returns where its password is kept
    /// (the caller removes it from Credential Manager), or null if none was saved.
    /// </summary>
    public string? DeleteAccount(long accountId)
    {
        string? reference = GetAccounts().FirstOrDefault(a => a.Id == accountId)?.CredentialReference;
        using StoreTransaction transaction = BeginTransaction();
        DeleteItemsIn(transaction, AccountLists, accountId);
        Execute(transaction, "DELETE FROM collections WHERE account_id = $account", ("$account", accountId));
        Execute(transaction, "DELETE FROM accounts WHERE id = $account", ("$account", accountId));
        transaction.Commit();
        return reference;
    }

    /// <summary>
    /// Removes a list that's no longer on the server, with its tasks: unless some were added or
    /// changed here and never sent, which would lose them. A delete has nothing left to delete, and
    /// a move that never got there goes back to the list it came from.
    /// </summary>
    /// <returns>Whether it was removed.</returns>
    public bool RemoveGoneList(long collectionId)
    {
        using StoreTransaction transaction = BeginTransaction();
        UndoMove(UnsentMovesInto(collectionId));
        using SqliteCommand unsent = Command("""
            SELECT EXISTS (SELECT 1 FROM outbox o JOIN items i ON i.id = o.item_id WHERE i.collection_id = $id AND o.op <> 'delete')
            """, ("$id", collectionId));
        bool isRemoved = (long)unsent.ExecuteScalar()! == 0;
        if (isRemoved)
        {
            DeleteItemsIn(transaction, "SELECT $id", collectionId);
            Execute(transaction, "DELETE FROM collections WHERE id = $id", ("$id", collectionId));
        }
        transaction.Commit();
        return isRemoved;
    }

    /// <summary>The tasks moved into a list here but not on the server yet, in the lists they came from.</summary>
    private List<ItemSnapshot> UnsentMovesInto(long collectionId)
    {
        using SqliteCommand command = Command("""
            SELECT i.id, o.source_collection_id, i.uid, i.raw_ics
            FROM outbox o JOIN items i ON i.id = o.item_id
            WHERE i.collection_id = $id AND o.op = 'move' AND o.uploaded = 0 AND o.source_collection_id IS NOT NULL
            """, ("$id", collectionId));
        using SqliteDataReader reader = command.ExecuteReader();
        List<ItemSnapshot> moves = new();
        while (reader.Read()) moves.Add(new ItemSnapshot(reader.GetInt64(0), reader.GetInt64(1), NullableString(reader, 2), reader.GetString(3)));
        return moves;
    }

    /// <summary>The account's principal (who the server says it is), from discovery; null if unknown.</summary>
    public Uri? GetPrincipalUrl(long accountId)
    {
        using SqliteCommand command = Command("SELECT principal_url FROM accounts WHERE id = $id", ("$id", accountId));
        return command.ExecuteScalar() is string url ? new Uri(url) : null;
    }

    /// <summary>Where the server keeps the account's lists, from discovery; null if unknown.</summary>
    public Uri? GetCalendarHomeUrl(long accountId)
    {
        using SqliteCommand command = Command("SELECT calendar_home_url FROM accounts WHERE id = $id", ("$id", accountId));
        return command.ExecuteScalar() is string url ? new Uri(url) : null;
    }

    /// <summary>Renames an account, or changes the user name it signs in with (same server).</summary>
    /// <exception cref="StoreRefusalException">Another account already uses that server and user name.</exception>
    public void UpdateAccount(long accountId, string displayName, string userName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        try
        {
            using SqliteCommand command = Command("UPDATE accounts SET display_name = $name, user_name = $user WHERE id = $id",
                ("$name", displayName.Trim()), ("$user", userName.Trim()), ("$id", accountId));
            command.ExecuteNonQuery();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT: UNIQUE (server_url, user_name)
        {
            throw new StoreRefusalException($"Another account already signs in to this server as {userName.Trim()}.", ex);
        }
    }

    /// <summary>
    /// Deletes the items of the lists that <paramref name="lists"/> selects, given
    /// <paramref name="id"/> as $id. Task rows go explicitly, before the items, so the full-text index's
    /// delete trigger runs for each (cascades alone would leave that to SQLite's trigger rules).
    /// </summary>
    private void DeleteItemsIn(StoreTransaction transaction, string lists, long id)
    {
        string items = $"SELECT id FROM items WHERE collection_id IN ({lists})";
        Execute(transaction, $"DELETE FROM conflict_copies WHERE item_id IN ({items})", ("$id", id));
        Execute(transaction, $"DELETE FROM outbox WHERE item_id IN ({items})", ("$id", id));
        Execute(transaction, $"DELETE FROM tasks WHERE item_id IN ({items})", ("$id", id));
        Execute(transaction, $"DELETE FROM items WHERE id IN ({items})", ("$id", id));
    }

    private const string AccountLists = "SELECT id FROM collections WHERE account_id = $id";
}
