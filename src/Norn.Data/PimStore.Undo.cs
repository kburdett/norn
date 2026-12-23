using System.Globalization;
using Microsoft.Data.Sqlite;
using Norn.Core.Ics;

namespace Norn.Data;

/// <summary>An item as it was before a change: enough to put it back (design: "Undo").</summary>
public sealed record ItemSnapshot(long ItemId, long CalendarId, string? Uid, string RawIcs);

public sealed partial class PimStore
{
    /// <summary>The item (and, if asked, its subtasks at any depth) as they are now, parents first.</summary>
    public IReadOnlyList<ItemSnapshot> Snapshot(long itemId, bool withSubtasks)
    {
        StoredItem item = GetItem(itemId);
        List<ItemSnapshot> snapshots = new() { new(item.Id, item.CalendarId, item.Uid, item.RawIcs) };
        if (withSubtasks && item.Uid is not null)
            snapshots.AddRange(Descendants(item.CalendarId, item.Uid, completedOnly: false).Select(s => new ItemSnapshot(s.Id, s.CalendarId, s.Uid, s.RawIcs)));
        return snapshots;
    }

    /// <summary>
    /// Undoes edits: writes each snapshot's text back, as a normal local edit (so it syncs, and
    /// merges like any other edit if the server changed the task meanwhile). Items that are gone,
    /// or already back to that text, are skipped.
    /// </summary>
    public void RestoreEdits(IEnumerable<ItemSnapshot> snapshots, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        List<(long, string)> edits = new();
        foreach (ItemSnapshot snapshot in snapshots)
        {
            if (!ItemExists(snapshot.ItemId)) continue;
            StoredItem item = GetItem(snapshot.ItemId);
            if (item.LocalState is LocalStates.Deleted or LocalStates.Conflict || item.RawIcs == snapshot.RawIcs) continue;
            edits.Add((item.Id, TaskEdits.AsNewRevision(snapshot.RawIcs, item.RawIcs, now)));
        }
        if (edits.Count > 0) RecordLocalEdits(edits);
    }

    /// <summary>
    /// Undoes a delete, parents first. A delete that hasn't been pushed is cancelled: the task
    /// becomes a pending edit again (or, if it was never on the server, it's simply re-added). One
    /// already deleted on the server is re-created there from the snapshot.
    /// </summary>
    public void RestoreDeleted(IEnumerable<ItemSnapshot> snapshots, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        foreach (ItemSnapshot snapshot in snapshots)
        {
            StoredItem? deleted = FindDeleted(snapshot);
            if (deleted is not null)
            {
                // Still waiting to be pushed: turn the delete back into an edit of the old text.
                string restored = TaskEdits.AsNewRevision(snapshot.RawIcs, deleted.RawIcs, now);
                using SqliteTransaction transaction = _connection.BeginTransaction();
                Execute(transaction, "UPDATE outbox SET op = 'update', last_error = NULL, attempts = 0, next_attempt_at = NULL WHERE item_id = $id",
                    ("$id", deleted.Id));
                Execute(transaction, "UPDATE items SET raw_ics = $raw, local_state = 'dirty' WHERE id = $id",
                    ("$raw", restored), ("$id", deleted.Id));
                WriteTask(transaction, deleted.Id, IcsItemParser.Parse(restored).Task);
                transaction.Commit();
            }
            else if (snapshot.Uid is { } uid && FindItemsByUid(uid).Count == 0)
            {
                RecordLocalCreate(snapshot.CalendarId, uid, snapshot.RawIcs);
            }
        }
    }

    /// <summary>
    /// Undoes a move: each item goes back to the list it was in. A move that hasn't been pushed is
    /// cancelled outright (back to its old address, as a pending edit); otherwise it's moved back.
    /// </summary>
    public void UndoMove(IEnumerable<ItemSnapshot> before)
    {
        ArgumentNullException.ThrowIfNull(before);
        foreach (ItemSnapshot snapshot in before)
        {
            if (!ItemExists(snapshot.ItemId)) continue;
            StoredItem item = GetItem(snapshot.ItemId);
            if (item.CalendarId == snapshot.CalendarId) continue;

            (long? source, string? sourceHref, bool uploaded) pending = (null, null, false);
            using (SqliteCommand command = Command("SELECT source_collection_id, source_href, uploaded FROM outbox WHERE item_id = $id AND op = 'move'",
                ("$id", snapshot.ItemId)))
            using (SqliteDataReader reader = command.ExecuteReader())
            {
                if (reader.Read())
                    pending = (reader.IsDBNull(0) ? null : reader.GetInt64(0), NullableString(reader, 1), reader.GetBoolean(2));
            }

            if (pending.source == snapshot.CalendarId && !pending.uploaded && pending.sourceHref is { } oldHref)
            {
                using SqliteTransaction transaction = _connection.BeginTransaction();
                // Nothing was uploaded, so any conflict was about the new address, which no longer matters.
                Execute(transaction, """
                    UPDATE outbox SET op = 'update', source_collection_id = NULL, source_href = NULL, uploaded = 0,
                        conflict_etag = NULL, conflict_ics = NULL, last_error = NULL, attempts = 0, next_attempt_at = NULL WHERE item_id = $id
                    """, ("$id", snapshot.ItemId));
                Execute(transaction, "UPDATE items SET collection_id = $list, href = $href, local_state = 'dirty' WHERE id = $id",
                    ("$list", snapshot.CalendarId), ("$href", oldHref), ("$id", snapshot.ItemId));
                transaction.Commit();
            }
            else
            {
                RecordLocalMove(snapshot.ItemId, snapshot.CalendarId);
            }
        }
    }

    /// <summary>
    /// The snapshot's item, if it's deleted here but the server hasn't been told yet. The UID has
    /// to match: a row's id can be given to a new task, and a task deleted during its first upload
    /// can come back under another id.
    /// </summary>
    private StoredItem? FindDeleted(ItemSnapshot snapshot)
    {
        using SqliteCommand command = Command("""
            SELECT id FROM items
            WHERE local_state = 'deleted' AND uid IS $uid AND (id = $id OR ($uid IS NOT NULL AND collection_id = $collection))
            ORDER BY id = $id DESC LIMIT 1
            """, ("$id", snapshot.ItemId), ("$uid", snapshot.Uid), ("$collection", snapshot.CalendarId));
        return command.ExecuteScalar() is long id ? GetItem(id) : null;
    }

    private bool ItemExists(long itemId)
    {
        using SqliteCommand command = Command("SELECT COUNT(*) FROM items WHERE id = $id", ("$id", itemId));
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }
}
