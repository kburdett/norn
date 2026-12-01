using System.Globalization;
using Microsoft.Data.Sqlite;
using Norn.Core.Ics;

namespace Norn.Data;

/// <summary>
/// What a pending change does on the server (design: "Push (outbox)"). Closed (C# 15): every
/// <c>switch</c> over it must handle each case, so adding an operation breaks the build until
/// the code that pushes changes handles it too.
/// </summary>
public closed record OutboxOperation
{
    /// <summary>Upload a task the server doesn't have yet (PUT with If-None-Match: *).</summary>
    public sealed record Create : OutboxOperation;

    /// <summary>Upload a changed task, only if the server still has <paramref name="BaseETag"/> (PUT with If-Match).</summary>
    public sealed record Update(string BaseETag) : OutboxOperation;

    /// <summary>Delete the task, only if the server still has <paramref name="BaseETag"/> (DELETE with If-Match).</summary>
    public sealed record Delete(string BaseETag) : OutboxOperation;

    /// <summary>
    /// Upload to the new list, then delete <paramref name="SourceHref"/> if the server still has
    /// <paramref name="BaseETag"/> there. <paramref name="Uploaded"/> records that the first step is done.
    /// </summary>
    public sealed record Move(string SourceHref, string BaseETag, bool Uploaded) : OutboxOperation;
}

/// <summary>A pending local change, with the item's current local text.</summary>
public sealed record OutboxEntry(
    long Id,
    long ItemId,
    long CalendarId,
    string Href,
    string RawIcs,
    OutboxOperation Operation,
    int Attempts,
    string? LastError);

/// <summary>A pending change, for display.</summary>
public sealed record OutboxSummary(
    string ListName, string? Summary, string? Uid, string Operation, string LocalState, int Attempts, string? LastError, string? NextAttemptAt);

/// <summary>
/// The three versions of a conflicted item, for the three-way merge (M3): what the change was
/// based on, what Norn has now, and what the server has (null if the server deleted it).
/// </summary>
public sealed record ConflictVersions(string? BaseIcs, string LocalIcs, string? ServerETag, string? ServerIcs, string Reason);

/// <summary>One task as the detail pane shows it.</summary>
/// <param name="Task">The parsed fields; null if the text couldn't be read (see <paramref name="ParseError"/>).</param>
public sealed record TaskDetail(long ItemId, TaskFields? Task, string ListName, bool IsReadOnly, string LocalState, string? ParseError)
{
    /// <summary>The pane can change it: a writable list, readable text, and no conflict waiting.</summary>
    public bool IsEditable => !IsReadOnly && Task is not null && LocalState is not ("conflict" or "deleted");
}

/// <summary>An item Norn holds, located by UID.</summary>
public sealed record StoredItem(long Id, long CalendarId, string ListName, string Href, string? ETag, string? Uid, string RawIcs, string LocalState);

public sealed partial class PimStore
{
    /// <summary>Items with this UID, in any list.</summary>
    public IReadOnlyList<StoredItem> FindItemsByUid(string uid)
    {
        using var command = Command("""
            SELECT i.id, i.collection_id, COALESCE(c.display_name, c.href), i.href, i.etag, i.uid, i.raw_ics, i.local_state
            FROM items i JOIN collections c ON c.id = i.collection_id
            WHERE i.uid = $uid AND i.local_state <> 'deleted'
            """, ("$uid", uid));
        using var reader = command.ExecuteReader();
        var items = new List<StoredItem>();
        while (reader.Read())
        {
            items.Add(new StoredItem(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                NullableString(reader, 4), NullableString(reader, 5), reader.GetString(6), reader.GetString(7)));
        }
        return items;
    }

    /// <summary>Calendars of an account, by display name (case-insensitive) or href.</summary>
    public IReadOnlyList<StoredCalendar> FindCalendars(string nameOrHref)
    {
        using var command = Command("""
            SELECT account_id, href FROM collections
            WHERE display_name = $name COLLATE NOCASE OR href = $name
            """, ("$name", nameOrHref));
        using var reader = command.ExecuteReader();
        var keys = new List<(long, string)>();
        while (reader.Read()) keys.Add((reader.GetInt64(0), reader.GetString(1)));
        reader.Close();
        return keys.Select(k => GetCollection(k.Item1, k.Item2)!).ToList();
    }

    /// <summary>
    /// Adds a task created locally. Its href is <c>&lt;list href&gt;&lt;uid&gt;.ics</c>; the push
    /// uploads it with If-None-Match: *.
    /// </summary>
    public StoredItem RecordLocalCreate(long calendarId, string uid, string rawIcs)
    {
        var calendar = GetCalendarById(calendarId);
        EnsureWritable(calendar);
        var href = calendar.Href.TrimEnd('/') + "/" + SafeResourceName(uid) + ".ics";
        var parsed = IcsItemParser.Parse(rawIcs);

        using var transaction = _connection.BeginTransaction();
        long itemId;
        using (var insert = Command("""
            INSERT INTO items (collection_id, href, etag, uid, component, raw_ics, local_state)
            VALUES ($collection, $href, NULL, $uid, $component, $raw, 'new')
            RETURNING id
            """, ("$collection", calendarId), ("$href", href), ("$uid", parsed.Uid), ("$component", parsed.Component), ("$raw", rawIcs)))
        {
            insert.Transaction = transaction;
            itemId = (long)insert.ExecuteScalar()!;
        }
        WriteTask(transaction, itemId, parsed.Task);
        InsertOutbox(transaction, itemId, "create", null, null);
        transaction.Commit();
        return GetItem(itemId);
    }

    /// <summary>
    /// Replaces an item's text with a local edit. The first edit since the last push records the
    /// server version it's based on; later edits fold into the same pending change.
    /// </summary>
    public void RecordLocalEdit(long itemId, string newRawIcs) => RecordLocalEdits([(itemId, newRawIcs)]);

    /// <summary>Several local edits (see <see cref="RecordLocalEdit"/>), all or none.</summary>
    public void RecordLocalEdits(IReadOnlyList<(long ItemId, string NewRawIcs)> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        var prepared = new List<(StoredItem Item, string Raw, ParsedItem Parsed, string? Pending)>();
        foreach (var (itemId, newRawIcs) in edits)
        {
            var item = GetItem(itemId);
            EnsureWritable(GetCalendarById(item.CalendarId));
            EnsureEditable(item);
            prepared.Add((item, newRawIcs, IcsItemParser.Parse(newRawIcs), PendingOperation(itemId)));
        }

        using var transaction = _connection.BeginTransaction();
        foreach (var (item, raw, parsed, pending) in prepared)
        {
            if (pending is null)
                InsertOutbox(transaction, item.Id, "update", item.ETag, item.RawIcs);
            Execute(transaction, """
                UPDATE items SET raw_ics = $raw, uid = $uid, component = $component, parse_error = NULL,
                    local_state = CASE local_state WHEN 'new' THEN 'new' ELSE 'dirty' END
                WHERE id = $id
                """, ("$raw", raw), ("$uid", parsed.Uid), ("$component", parsed.Component), ("$id", item.Id));
            WriteTask(transaction, item.Id, parsed.Task);
        }
        transaction.Commit();
    }

    /// <summary>
    /// Completes a task (<see cref="TaskEdits.Complete"/>). When a recurring task advances to its
    /// next occurrence, its completed subtasks (at any depth, same list) reopen with it, as in
    /// Tasks.org; subtasks with a conflict are left alone.
    /// </summary>
    public CompletionOutcome CompleteTask(long itemId, DateTimeOffset now)
    {
        var item = GetItem(itemId);
        var completion = TaskEdits.Complete(item.RawIcs, now);
        RecordAdvance(item, completion.Ics, reopenSubtasks: completion.Outcome == CompletionOutcome.Advanced, now);
        return completion.Outcome;
    }

    /// <summary>
    /// Applies an edit to the task's current text (a <see cref="TaskEdits"/> method) and records
    /// it. Edits are made to whatever text is stored now, so a field changed in the detail pane
    /// never overwrites other fields a sync brought in since the pane opened.
    /// </summary>
    public void EditTask(long itemId, Func<string, string> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        RecordLocalEdit(itemId, edit(GetItem(itemId).RawIcs));
    }

    /// <summary>Everything the detail pane shows about one task, or null if it's gone.</summary>
    public TaskDetail? GetTaskDetail(long itemId)
    {
        using var command = Command("""
            SELECT i.raw_ics, i.local_state, i.parse_error, c.read_only, COALESCE(c.display_name, c.href)
            FROM items i JOIN collections c ON c.id = i.collection_id
            WHERE i.id = $id AND i.local_state <> 'deleted'
            """, ("$id", itemId));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var parseError = NullableString(reader, 2);
        TaskFields? fields = null;
        if (parseError is null)
        {
            try
            {
                fields = IcsItemParser.Parse(reader.GetString(0)).Task;
            }
            catch (FormatException ex)
            {
                parseError = ex.Message;
            }
        }
        return new TaskDetail(itemId, fields, reader.GetString(4), reader.GetInt64(3) != 0, reader.GetString(1), parseError);
    }

    /// <summary>
    /// Unchecks a completed task (<see cref="TaskEdits.Reopen"/>): it needs doing again, on the
    /// same date. For a series another app completed early, that's what unticking it in
    /// Tasks.org does (capture round 5, task S).
    /// </summary>
    public void ReopenTask(long itemId, DateTimeOffset now) =>
        RecordLocalEdit(itemId, TaskEdits.Reopen(GetItem(itemId).RawIcs, now));

    /// <summary>
    /// Repairs a series another app completed early (<see cref="TaskEdits.RepairEarlyCompletion"/>):
    /// it reopens at its next occurrence, and its completed subtasks reopen with it, as for any
    /// completion that advances.
    /// </summary>
    public void RepairEarlyCompletion(long itemId, DateTimeOffset now)
    {
        var item = GetItem(itemId);
        RecordAdvance(item, TaskEdits.RepairEarlyCompletion(item.RawIcs, now), reopenSubtasks: true, now);
    }

    /// <summary>Keeps a series completed early as ended, on purpose (<see cref="TaskEdits.ConfirmSeriesEnded"/>).</summary>
    public void ConfirmSeriesEnded(long itemId, DateTimeOffset now) =>
        RecordLocalEdit(itemId, TaskEdits.ConfirmSeriesEnded(GetItem(itemId).RawIcs, now));

    private void RecordAdvance(StoredItem item, string newRawIcs, bool reopenSubtasks, DateTimeOffset now)
    {
        var edits = new List<(long, string)> { (item.Id, newRawIcs) };
        if (reopenSubtasks && item.Uid is not null)
        {
            foreach (var sub in CompletedDescendants(item.CalendarId, item.Uid))
                edits.Add((sub.Id, TaskEdits.Reopen(sub.RawIcs, now)));
        }
        RecordLocalEdits(edits);
    }

    private List<StoredItem> CompletedDescendants(long calendarId, string uid)
    {
        using var command = Command("""
            WITH RECURSIVE sub(item_id, uid) AS (
                SELECT i.id, i.uid FROM items i JOIN tasks t ON t.item_id = i.id
                WHERE i.collection_id = $collection AND t.parent_uid = $uid
                UNION
                SELECT i.id, i.uid FROM items i JOIN tasks t ON t.item_id = i.id JOIN sub ON t.parent_uid = sub.uid
                WHERE i.collection_id = $collection)
            SELECT sub.item_id FROM sub JOIN tasks t ON t.item_id = sub.item_id JOIN items i ON i.id = sub.item_id
            WHERE t.status IN ('COMPLETED', 'CANCELLED') AND i.local_state NOT IN ('conflict', 'deleted')
            """, ("$collection", calendarId), ("$uid", uid));
        using var reader = command.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        reader.Close();
        return ids.Select(GetItem).ToList();
    }

    /// <summary>
    /// Deletes an item locally. A task the server never had is simply removed; otherwise it's
    /// hidden and the push deletes it on the server.
    /// </summary>
    public void RecordLocalDelete(long itemId)
    {
        var item = GetItem(itemId);
        EnsureWritable(GetCalendarById(item.CalendarId));
        EnsureEditable(item);

        var pending = PendingOperation(itemId);
        using var transaction = _connection.BeginTransaction();
        switch (pending)
        {
            case "create":
                Execute(transaction, "DELETE FROM items WHERE id = $id", ("$id", itemId));
                break;
            case "move":
                throw new InvalidOperationException("This task has a move waiting to be pushed. Push it first, then delete.");
            case "update":
                Execute(transaction, "UPDATE outbox SET op = 'delete' WHERE item_id = $id", ("$id", itemId));
                Execute(transaction, "UPDATE items SET local_state = 'deleted' WHERE id = $id", ("$id", itemId));
                break;
            default:
                InsertOutbox(transaction, itemId, "delete", item.ETag, item.RawIcs);
                Execute(transaction, "UPDATE items SET local_state = 'deleted' WHERE id = $id", ("$id", itemId));
                break;
        }
        transaction.Commit();
    }

    /// <summary>
    /// Moves an item to another list locally. The push uploads it there, then deletes the old copy.
    /// </summary>
    public void RecordLocalMove(long itemId, long targetCalendarId)
    {
        var item = GetItem(itemId);
        var source = GetCalendarById(item.CalendarId);
        var target = GetCalendarById(targetCalendarId);
        EnsureWritable(source);
        EnsureWritable(target);
        EnsureEditable(item);
        if (source.Id == target.Id) return;
        if (source.AccountId != target.AccountId)
            throw new InvalidOperationException("Moving a task between accounts isn't supported.");

        var newHref = target.Href.TrimEnd('/') + "/" + item.Href[(item.Href.LastIndexOf('/') + 1)..];
        var pending = PendingOperation(itemId);
        using var transaction = _connection.BeginTransaction();
        switch (pending)
        {
            case "create":
                break; // Not on the server yet: it will simply be created in the new list.
            case "move":
                throw new InvalidOperationException("This task already has a move waiting to be pushed. Push it first.");
            case "update":
                Execute(transaction, "UPDATE outbox SET op = 'move', source_collection_id = $source, source_href = $href WHERE item_id = $id",
                    ("$source", source.Id), ("$href", item.Href), ("$id", itemId));
                break;
            default:
                InsertOutbox(transaction, itemId, "move", item.ETag, item.RawIcs, source.Id, item.Href);
                break;
        }
        Execute(transaction, """
            UPDATE items SET collection_id = $target, href = $href,
                local_state = CASE local_state WHEN 'new' THEN 'new' ELSE 'dirty' END
            WHERE id = $id
            """, ("$target", target.Id), ("$href", newHref), ("$id", itemId));
        transaction.Commit();
    }

    /// <summary>
    /// Pending changes for items now in <paramref name="calendarId"/>, oldest first, skipping
    /// conflicts and changes waiting out a retry delay.
    /// </summary>
    public IReadOnlyList<OutboxEntry> GetPendingChanges(long calendarId, DateTimeOffset now)
    {
        using var command = Command("""
            SELECT o.id, o.item_id, i.collection_id, i.href, i.raw_ics, o.op, o.base_etag, o.source_href, o.uploaded,
                   o.attempts, o.last_error
            FROM outbox o JOIN items i ON i.id = o.item_id
            WHERE i.collection_id = $collection AND i.local_state <> 'conflict'
              AND (o.next_attempt_at IS NULL OR o.next_attempt_at <= $now)
            ORDER BY o.id
            """, ("$collection", calendarId), ("$now", Format(now)));
        using var reader = command.ExecuteReader();
        var entries = new List<OutboxEntry>();
        while (reader.Read())
        {
            var baseETag = NullableString(reader, 6);
            OutboxOperation operation = reader.GetString(5) switch
            {
                "create" => new OutboxOperation.Create(),
                "update" => new OutboxOperation.Update(baseETag!),
                "delete" => new OutboxOperation.Delete(baseETag!),
                "move" => new OutboxOperation.Move(reader.GetString(7), baseETag!, reader.GetBoolean(8)),
                var other => throw new InvalidOperationException($"Unknown outbox operation '{other}'."),
            };
            entries.Add(new OutboxEntry(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3),
                reader.GetString(4), operation, reader.GetInt32(9), NullableString(reader, 10)));
        }
        return entries;
    }

    /// <summary>
    /// The server accepted the change. Stores the new ETag, and the server's copy if it changed
    /// the text on upload (it then returns no ETag, RFC 4791 5.3.4).
    /// </summary>
    public void CompletePush(OutboxEntry entry, string etag, string? serverIcs)
    {
        ArgumentNullException.ThrowIfNull(entry);
        using var transaction = _connection.BeginTransaction();
        Execute(transaction, "DELETE FROM outbox WHERE id = $id", ("$id", entry.Id));
        Execute(transaction, """
            UPDATE items SET etag = $etag, local_state = 'clean', server_modified = $now, raw_ics = COALESCE($raw, raw_ics)
            WHERE id = $id
            """, ("$etag", etag), ("$now", Now()), ("$raw", serverIcs), ("$id", entry.ItemId));
        if (serverIcs is not null) WriteTask(transaction, entry.ItemId, IcsItemParser.Parse(serverIcs).Task);
        transaction.Commit();
    }

    /// <summary>A move's upload succeeded; only deleting the old copy remains.</summary>
    public void CompleteMoveUpload(OutboxEntry entry, string etag)
    {
        ArgumentNullException.ThrowIfNull(entry);
        using var transaction = _connection.BeginTransaction();
        Execute(transaction, "UPDATE outbox SET uploaded = 1, attempts = 0, last_error = NULL, next_attempt_at = NULL WHERE id = $id", ("$id", entry.Id));
        Execute(transaction, "UPDATE items SET etag = $etag WHERE id = $id", ("$etag", etag), ("$id", entry.ItemId));
        transaction.Commit();
    }

    /// <summary>The server deleted the item (or no longer had it).</summary>
    public void CompleteDelete(OutboxEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        using var command = Command("DELETE FROM items WHERE id = $id", ("$id", entry.ItemId));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The server's version changed (or vanished) since the change was made. Keeps the local text,
    /// the base version and the server's version side by side for the three-way merge (M3), and
    /// stops pushing this item until it's resolved.
    /// </summary>
    public void MarkConflict(OutboxEntry entry, string? serverETag, string? serverIcs, string reason)
    {
        ArgumentNullException.ThrowIfNull(entry);
        using var transaction = _connection.BeginTransaction();
        Execute(transaction, """
            UPDATE outbox SET conflict_etag = $etag, conflict_ics = $ics, last_error = $reason WHERE id = $id
            """, ("$etag", serverETag), ("$ics", serverIcs), ("$reason", reason), ("$id", entry.Id));
        Execute(transaction, "UPDATE items SET local_state = 'conflict' WHERE id = $id", ("$id", entry.ItemId));
        transaction.Commit();
    }

    /// <summary>The versions kept for a conflicted item, or null if it isn't in conflict.</summary>
    public ConflictVersions? GetConflict(long itemId)
    {
        using var command = Command("""
            SELECT o.base_ics, i.raw_ics, o.conflict_etag, o.conflict_ics, o.last_error
            FROM outbox o JOIN items i ON i.id = o.item_id
            WHERE o.item_id = $id AND i.local_state = 'conflict'
            """, ("$id", itemId));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new ConflictVersions(NullableString(reader, 0), reader.GetString(1), NullableString(reader, 2), NullableString(reader, 3), reader.GetString(4))
            : null;
    }

    /// <summary>The push failed for a reason that may pass; retry after an increasing delay.</summary>
    public void RecordPushFailure(OutboxEntry entry, string error, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var attempts = entry.Attempts + 1;
        var delay = TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, attempts - 1)));
        using var command = Command("""
            UPDATE outbox SET attempts = $attempts, last_error = $error, next_attempt_at = $next WHERE id = $id
            """, ("$attempts", attempts), ("$error", error), ("$next", Format(now + delay)), ("$id", entry.Id));
        command.ExecuteNonQuery();
    }

    /// <summary>Lets every waiting change retry now (e.g. a manual sync).</summary>
    public void RetryNow()
    {
        using var command = Command("UPDATE outbox SET next_attempt_at = NULL");
        command.ExecuteNonQuery();
    }

    /// <summary>All pending changes, for display.</summary>
    public IReadOnlyList<OutboxSummary> GetOutbox()
    {
        using var command = Command("""
            SELECT COALESCE(c.display_name, c.href), t.summary, i.uid, o.op, i.local_state, o.attempts, o.last_error, o.next_attempt_at
            FROM outbox o
            JOIN items i ON i.id = o.item_id
            JOIN collections c ON c.id = i.collection_id
            LEFT JOIN tasks t ON t.item_id = i.id
            ORDER BY o.id
            """);
        using var reader = command.ExecuteReader();
        var rows = new List<OutboxSummary>();
        while (reader.Read())
        {
            rows.Add(new OutboxSummary(reader.GetString(0), NullableString(reader, 1), NullableString(reader, 2), reader.GetString(3),
                reader.GetString(4), reader.GetInt32(5), NullableString(reader, 6), NullableString(reader, 7)));
        }
        return rows;
    }

    private HashSet<string> PendingMoveSources(long calendarId)
    {
        using var command = Command(
            "SELECT source_href FROM outbox WHERE op = 'move' AND source_collection_id = $collection",
            ("$collection", calendarId));
        using var reader = command.ExecuteReader();
        var hrefs = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) hrefs.Add(reader.GetString(0));
        return hrefs;
    }

    private string? PendingOperation(long itemId)
    {
        using var command = Command("SELECT op FROM outbox WHERE item_id = $id", ("$id", itemId));
        return command.ExecuteScalar() as string;
    }

    private void InsertOutbox(SqliteTransaction transaction, long itemId, string op, string? baseETag, string? baseIcs,
        long? sourceCalendarId = null, string? sourceHref = null)
    {
        Execute(transaction, """
            INSERT INTO outbox (item_id, op, base_etag, base_ics, source_collection_id, source_href, created_at)
            VALUES ($item, $op, $etag, $ics, $source, $sourceHref, $now)
            """,
            ("$item", itemId), ("$op", op), ("$etag", baseETag), ("$ics", baseIcs),
            ("$source", sourceCalendarId), ("$sourceHref", sourceHref), ("$now", Now()));
    }

    private StoredItem GetItem(long itemId)
    {
        using var command = Command("""
            SELECT i.id, i.collection_id, COALESCE(c.display_name, c.href), i.href, i.etag, i.uid, i.raw_ics, i.local_state
            FROM items i JOIN collections c ON c.id = i.collection_id WHERE i.id = $id
            """, ("$id", itemId));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException($"No item {itemId.ToString(CultureInfo.InvariantCulture)}.");
        return new StoredItem(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
            NullableString(reader, 4), NullableString(reader, 5), reader.GetString(6), reader.GetString(7));
    }

    private StoredCalendar GetCalendarById(long calendarId)
    {
        using var command = Command("SELECT account_id, href FROM collections WHERE id = $id", ("$id", calendarId));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException($"No list {calendarId.ToString(CultureInfo.InvariantCulture)}.");
        var (accountId, href) = (reader.GetInt64(0), reader.GetString(1));
        reader.Close();
        return GetCollection(accountId, href)!;
    }

    private static void EnsureWritable(StoredCalendar calendar)
    {
        if (calendar.IsReadOnly)
            throw new InvalidOperationException($"'{calendar.DisplayName ?? calendar.Href}' is read-only.");
    }

    private static void EnsureEditable(StoredItem item)
    {
        if (item.LocalState == "conflict")
            throw new InvalidOperationException("This task has a conflict with the server's version, which must be resolved first (M3).");
        if (item.LocalState == "deleted")
            throw new InvalidOperationException("This task has been deleted.");
    }

    /// <summary>A safe resource name from a UID (CalDAV servers vary in what they accept).</summary>
    private static string SafeResourceName(string uid) =>
        string.Concat(uid.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));

    private void Execute(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }
}
