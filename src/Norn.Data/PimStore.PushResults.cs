using Microsoft.Data.Sqlite;
using Norn.Core.Ics;

namespace Norn.Data;

/// <summary>
/// What a push did, recorded. The user or an agent may have edited, deleted, moved or undone the
/// item while the request was on its way, so each method compares the item with the entry that was
/// sent, and keeps whatever is newer as a pending change based on what the server has now.
/// </summary>
public sealed partial class PimStore
{
    /// <summary>
    /// The server accepted the change. Stores the new ETag, and the server's copy if it changed
    /// the text on upload (it then returns no ETag, RFC 4791 5.3.4).
    /// </summary>
    public void CompletePush(OutboxEntry entry, string etag, string? serverIcs)
    {
        ArgumentNullException.ThrowIfNull(entry);
        PushedItem? current = FindPushed(entry);
        using SqliteTransaction transaction = _connection.BeginTransaction();
        if (current is null)
        {
            // A new task deleted during its upload: it was removed here as never sent, but the
            // server has it now, so the delete has to be sent too.
            if (entry.Operation is OutboxOperation.Create) InsertSentDelete(transaction, entry, etag, serverIcs);
        }
        else if (current.LocalState == LocalStates.Deleted)
        {
            SetPending(transaction, current, "delete", etag, serverIcs ?? entry.RawIcs);
        }
        else
        {
            // A move that was uploaded by an earlier push kept what it uploaded as its base.
            string sent = entry.Operation is OutboxOperation.Move { Uploaded: true } ? entry.BaseIcs ?? entry.RawIcs : entry.RawIcs;
            bool edited = current.RawIcs != sent && current.RawIcs != serverIcs;
            string text = serverIcs ?? current.RawIcs;
            if (edited && serverIcs is not null)
            {
                MergeResult merge = TaskMerge.Merge(sent, current.RawIcs, serverIcs, _clock.GetUtcNow());
                text = merge.Ics;
                KeepAside(transaction, current.Id, current.RawIcs, merge);
            }
            if (text != current.RawIcs) SetText(transaction, current.Id, text);

            if (current.MovedFrom(entry))
            {
                // Moved during the upload: what was sent is at the old address, so move it from there.
                SetPending(transaction, current, "move", etag, serverIcs ?? sent, entry.CalendarId, entry.Href);
            }
            else if (edited)
            {
                SetPending(transaction, current, "update", etag, serverIcs ?? sent);
            }
            else
            {
                Execute(transaction, "DELETE FROM outbox WHERE item_id = $id", ("$id", current.Id));
            }
            Execute(transaction, "UPDATE items SET etag = $etag, local_state = $state, server_modified = $now WHERE id = $id",
                ("$etag", etag), ("$state", edited || current.MovedFrom(entry) ? LocalStates.Dirty : LocalStates.Clean), ("$now", Now()), ("$id", current.Id));
        }
        transaction.Commit();
    }

    /// <summary>
    /// A move's upload succeeded; only deleting the old copy remains. False if the move was undone
    /// during the upload: the old copy must stay, and the new one is what has to go.
    /// </summary>
    public bool CompleteMoveUpload(OutboxEntry entry, string etag)
    {
        ArgumentNullException.ThrowIfNull(entry);
        PushedItem? current = FindPushed(entry);
        if (current is not { Operation: "move" } || current.MovedFrom(entry)) return false;

        using SqliteTransaction transaction = _connection.BeginTransaction();
        // The base is now what was uploaded, so finishing the move can tell if the task was edited since.
        Execute(transaction, """
            UPDATE outbox SET uploaded = 1, base_ics = $sent, conflict_etag = NULL, attempts = 0, last_error = NULL, next_attempt_at = NULL WHERE item_id = $id
            """, ("$sent", entry.RawIcs), ("$id", current.Id));
        Execute(transaction, "UPDATE items SET etag = $etag WHERE id = $id", ("$etag", etag), ("$id", current.Id));
        transaction.Commit();
        return true;
    }

    /// <summary>
    /// The server deleted the item (or no longer had it). If the delete was undone meanwhile, the
    /// task stays, to be uploaded again as a new one.
    /// </summary>
    public void CompleteDelete(OutboxEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (FindPushed(entry) is not { } current) return;
        using SqliteTransaction transaction = _connection.BeginTransaction();
        if (current.LocalState == LocalStates.Deleted)
        {
            Execute(transaction, "DELETE FROM items WHERE id = $id", ("$id", current.Id));
        }
        else
        {
            SetPending(transaction, current, "create", null, null);
            Execute(transaction, "UPDATE items SET etag = NULL, local_state = 'new' WHERE id = $id", ("$id", current.Id));
        }
        transaction.Commit();
    }

    /// <summary>
    /// The server's version changed (or vanished) since the change was made. Keeps the local text,
    /// the base version and the server's version side by side for the three-way merge, and
    /// stops pushing this item until it's resolved. False if the change was itself replaced or
    /// undone meanwhile: there is no conflict yet, and the next push finds out where it stands.
    /// </summary>
    public bool MarkConflict(OutboxEntry entry, string? serverETag, string? serverIcs, string reason)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (FindPushed(entry) is not { } current) return false;
        bool stands = entry.Operation switch
        {
            OutboxOperation.Create => current.Operation == "create" && !current.MovedFrom(entry),
            OutboxOperation.Update => current.Operation is "update" or "delete",
            OutboxOperation.Delete => current.Operation == "delete",
            OutboxOperation.Move => current.Operation == "move" && !current.MovedFrom(entry),
        };
        if (!stands) return false;

        using SqliteTransaction transaction = _connection.BeginTransaction();
        bool goneOnBothSides = current.Operation == "delete" && serverIcs is null;
        if (goneOnBothSides)
        {
            Execute(transaction, "DELETE FROM items WHERE id = $id", ("$id", current.Id));
        }
        else
        {
            Execute(transaction, """
                UPDATE outbox SET conflict_etag = $etag, conflict_ics = $ics, last_error = $reason WHERE item_id = $id
                """, ("$etag", serverETag), ("$ics", serverIcs), ("$reason", reason), ("$id", current.Id));
            Execute(transaction, "UPDATE items SET local_state = 'conflict' WHERE id = $id", ("$id", current.Id));
        }
        transaction.Commit();
        return !goneOnBothSides;
    }

    /// <summary>
    /// The server's version changed and the three-way merge produced <paramref name="merge"/>: the
    /// item now holds the merged text, based on the server's version, ready to push again. If the
    /// merge used the server's value for fields the local change had also changed, the local
    /// version is kept as a conflict copy. Returns the entry to push, or null if the item changed
    /// after the merge was made: it's left alone, and the next push merges what it holds then.
    /// </summary>
    public OutboxEntry? ApplyMerge(OutboxEntry entry, string serverETag, string serverIcs, MergeResult merge)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(merge);
        if (FindPushed(entry) is not { Operation: "update" } current || current.RawIcs != entry.RawIcs) return null;

        using SqliteTransaction transaction = _connection.BeginTransaction();
        SetText(transaction, current.Id, merge.Ics);
        Execute(transaction, "UPDATE items SET etag = $etag, local_state = 'dirty' WHERE id = $id", ("$etag", serverETag), ("$id", current.Id));
        SetPending(transaction, current, "update", serverETag, serverIcs);
        KeepAside(transaction, current.Id, entry.RawIcs, merge);
        transaction.Commit();
        return entry with { RawIcs = merge.Ics, Operation = new OutboxOperation.Update(serverETag), Attempts = 0, LastError = null, BaseIcs = serverIcs };
    }

    /// <summary>The push failed for a reason that may pass; retry after an increasing delay.</summary>
    public void RecordPushFailure(OutboxEntry entry, string error, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (FindPushed(entry) is not { } current) return;
        int attempts = entry.Attempts + 1;
        TimeSpan delay = TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, attempts - 1)));
        using SqliteCommand command = Command("""
            UPDATE outbox SET attempts = $attempts, last_error = $error, next_attempt_at = $next WHERE item_id = $id
            """, ("$attempts", attempts), ("$error", error), ("$next", Format(now + delay)), ("$id", current.Id));
        command.ExecuteNonQuery();
    }

    /// <summary>An item whose change was sent, as it is now.</summary>
    private sealed record PushedItem(long Id, long CalendarId, string Href, string RawIcs, string LocalState, string? Operation)
    {
        /// <summary>Whether it has another address than the one <paramref name="entry"/> was sent to.</summary>
        public bool MovedFrom(OutboxEntry entry) => CalendarId != entry.CalendarId || Href != entry.Href;
    }

    /// <summary>
    /// The item <paramref name="entry"/> was made from, or null if it's gone. The id isn't enough:
    /// SQLite gives a deleted row's id to the next new one. An undone quick add that was redone has
    /// a new id at the same address.
    /// </summary>
    private PushedItem? FindPushed(OutboxEntry entry)
    {
        using SqliteCommand command = Command("""
            SELECT i.id, i.collection_id, i.href, i.raw_ics, i.local_state, o.op
            FROM items i LEFT JOIN outbox o ON o.item_id = i.id
            WHERE (i.id = $id AND i.uid IS $uid) OR (i.collection_id = $collection AND i.href = $href)
            ORDER BY i.id = $id AND i.uid IS $uid DESC
            LIMIT 1
            """, ("$id", entry.ItemId), ("$uid", entry.Uid), ("$collection", entry.CalendarId), ("$href", entry.Href));
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read()
            ? new PushedItem(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), NullableString(reader, 5))
            : null;
    }

    /// <summary>Makes <paramref name="op"/>, based on the given server version, the item's pending change, to push at once.</summary>
    private void SetPending(SqliteTransaction transaction, PushedItem item, string op, string? baseETag, string? baseIcs,
        long? sourceCalendarId = null, string? sourceHref = null) =>
        Execute(transaction, """
            UPDATE outbox SET op = $op, base_etag = $etag, base_ics = $ics, source_collection_id = $source, source_href = $sourceHref,
                uploaded = 0, conflict_etag = NULL, conflict_ics = NULL, last_error = NULL, attempts = 0, next_attempt_at = NULL
            WHERE item_id = $id
            """, ("$op", op), ("$etag", baseETag), ("$ics", baseIcs), ("$source", sourceCalendarId), ("$sourceHref", sourceHref), ("$id", item.Id));

    private void SetText(SqliteTransaction transaction, long itemId, string ics)
    {
        ParsedItem parsed = IcsItemParser.Parse(ics);
        Execute(transaction, "UPDATE items SET raw_ics = $raw, parse_error = NULL WHERE id = $id", ("$raw", ics), ("$id", itemId));
        WriteTask(transaction, itemId, parsed.Task);
    }

    /// <summary>Keeps the local version as a conflict copy, if the merge gave the server any field both sides changed.</summary>
    private void KeepAside(SqliteTransaction transaction, long itemId, string localIcs, MergeResult merge)
    {
        if (merge.Conflicts.Count == 0) return;
        Execute(transaction, """
            INSERT INTO conflict_copies (item_id, local_ics, fields, created_at) VALUES ($id, $local, $fields, $now)
            ON CONFLICT (item_id) DO UPDATE SET local_ics = excluded.local_ics, fields = excluded.fields, created_at = excluded.created_at
            """, ("$id", itemId), ("$local", localIcs), ("$fields", string.Join('\n', merge.Conflicts.Select(c => c.Field))), ("$now", Now()));
    }

    /// <summary>A task that is on the server but was deleted here: hidden, with its delete waiting to be pushed.</summary>
    private void InsertSentDelete(SqliteTransaction transaction, OutboxEntry entry, string etag, string? serverIcs)
    {
        string text = serverIcs ?? entry.RawIcs;
        ParsedItem parsed = IcsItemParser.Parse(text);
        long itemId;
        // Under its old id if that's still free, which is how Undo finds it.
        using (SqliteCommand insert = Command("""
            INSERT INTO items (id, collection_id, href, etag, uid, component, raw_ics, local_state)
            VALUES (CASE WHEN EXISTS (SELECT 1 FROM items WHERE id = $id) THEN NULL ELSE $id END,
                $collection, $href, $etag, $uid, $component, $raw, 'deleted')
            RETURNING id
            """, ("$id", entry.ItemId), ("$collection", entry.CalendarId), ("$href", entry.Href), ("$etag", etag),
            ("$uid", parsed.Uid), ("$component", parsed.Component), ("$raw", text)))
        {
            insert.Transaction = transaction;
            itemId = (long)insert.ExecuteScalar()!;
        }
        WriteTask(transaction, itemId, parsed.Task);
        InsertOutbox(transaction, itemId, "delete", etag, text);
    }
}
