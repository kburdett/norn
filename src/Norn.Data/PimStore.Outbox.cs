using Microsoft.Data.Sqlite;
using Norn.Core.Ics;
using Norn.Core.Tasks;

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
    /// <param name="ReplaceETag">
    /// The version already at the new address that the user chose to replace: the upload goes
    /// ahead only if it's still that one. Null: only if nothing is there.
    /// </param>
    public sealed record Move(string SourceHref, string BaseETag, bool Uploaded, string? ReplaceETag = null) : OutboxOperation;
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
    string? LastError)
{
    /// <summary>The server version the change was made to (for the three-way merge); null for a create.</summary>
    public string? BaseIcs { get; init; }

    /// <summary>The item's UID, which with <see cref="ItemId"/> identifies it once the change has been sent.</summary>
    public string? Uid { get; init; }
}

/// <summary>A pending change, for display.</summary>
public sealed record OutboxSummary(
    string ListName, string? Summary, string? Uid, string Operation, string LocalState, int Attempts, string? LastError, string? NextAttemptAt);

/// <summary>A local version a merge kept aside, and the fields where the server's value was used instead.</summary>
public sealed record ConflictCopy(string LocalIcs, IReadOnlyList<string> Fields);

/// <summary>
/// A conflict that couldn't be merged: what the change was based on, and what the server has now
/// (null if the server deleted it).
/// </summary>
public sealed record ConflictVersions(string? BaseIcs, string? ServerIcs)
{
    /// <summary>The pending change: create, update, delete or move.</summary>
    public string Operation { get; init; } = "update";

    /// <summary>For a move: the server's version is one already at the new address, not a changed old copy.</summary>
    public bool AddressTaken { get; init; }
}

/// <summary>One task as the detail pane shows it.</summary>
/// <param name="Task">The parsed fields; null if the text couldn't be read (see <paramref name="ParseError"/>).</param>
public sealed record TaskDetail(long ItemId, TaskFields? Task, string ListName, bool IsReadOnly, string LocalState, string? ParseError)
{
    /// <summary>The task's current text (for showing a conflict's values beside the kept ones).</summary>
    public string RawIcs { get; init; } = "";

    /// <summary>The list's color from the server, if it has one.</summary>
    public string? ListColor { get; init; }

    /// <summary>The task's list, and its account (a task can move between that account's lists).</summary>
    public long CalendarId { get; init; }

    public long AccountId { get; init; }

    /// <summary>The pane can change it: a writable list, readable text, and no conflict waiting.</summary>
    public bool IsEditable => !IsReadOnly && Task is not null && LocalState is not (LocalStates.Conflict or LocalStates.Deleted);
}

/// <summary>An item Norn holds, located by UID.</summary>
public sealed record StoredItem(long Id, long CalendarId, string ListName, string Href, string? ETag, string? Uid, string RawIcs, string LocalState);

public sealed partial class PimStore
{
    /// <summary>Items with this UID, in any list.</summary>
    public IReadOnlyList<StoredItem> FindItemsByUid(string uid)
    {
        using SqliteCommand command = Command($"""
            {ItemColumns}
            WHERE i.uid = $uid AND i.local_state <> 'deleted'
            """, ("$uid", uid));
        using SqliteDataReader reader = command.ExecuteReader();
        List<StoredItem> items = new();
        while (reader.Read()) items.Add(ReadItem(reader));
        return items;
    }

    /// <summary>Calendars of an account, by display name (case-insensitive) or href.</summary>
    public IReadOnlyList<StoredCalendar> FindCalendars(string nameOrHref)
    {
        using SqliteCommand command = Command($"{CollectionColumns} WHERE display_name = $name COLLATE NOCASE OR href = $name", ("$name", nameOrHref));
        return ReadCollections(command);
    }

    /// <summary>
    /// Adds a task created locally. Its href is <c>&lt;list href&gt;&lt;uid&gt;.ics</c>; the push
    /// uploads it with If-None-Match: *.
    /// </summary>
    public StoredItem RecordLocalCreate(long calendarId, string uid, string rawIcs) => RecordLocalCreates(calendarId, [(uid, rawIcs)])[0];

    /// <summary>Several new tasks in one list (see <see cref="RecordLocalCreate"/>), all or none. They're uploaded in this order.</summary>
    public IReadOnlyList<StoredItem> RecordLocalCreates(long calendarId, IReadOnlyList<(string Uid, string RawIcs)> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        StoredCalendar calendar = GetCalendarById(calendarId);
        EnsureWritable(calendar);
        List<long> ids = new();
        using (StoreTransaction transaction = BeginTransaction())
        {
            foreach ((string uid, string rawIcs) in tasks)
            {
                string href = calendar.Href.TrimEnd('/') + "/" + SafeResourceName(uid) + ".ics";
                ParsedItem parsed = IcsItemParser.Parse(rawIcs);
                using SqliteCommand insert = Command("""
                    INSERT INTO items (collection_id, href, etag, uid, component, raw_ics, local_state)
                    VALUES ($collection, $href, NULL, $uid, $component, $raw, 'new')
                    RETURNING id
                    """, ("$collection", calendarId), ("$href", href), ("$uid", parsed.Uid), ("$component", parsed.Component), ("$raw", rawIcs));
                insert.Transaction = transaction.Sqlite;
                long itemId = (long)insert.ExecuteScalar()!;
                WriteTask(transaction, itemId, parsed.Task);
                InsertOutbox(transaction, itemId, "create", null, null);
                ids.Add(itemId);
            }
            transaction.Commit();
        }
        return [.. ids.Select(GetItem)];
    }

    /// <summary>Adds a task under another, in the same list: RELATED-TO only links tasks within one.</summary>
    /// <exception cref="StoreRefusalException">The parent can't be changed, or has no UID to link to.</exception>
    public StoredItem CreateSubtask(long parentItemId, string uid, QuickAddResult fields, string localTimeZone, DateTimeOffset now)
    {
        StoredItem parent = GetItem(parentItemId);
        EnsureEditable(parent);
        if (parent.Uid is not { } parentUid) throw new StoreRefusalException("This task has no ID, so it can't have subtasks.");
        return RecordLocalCreate(parent.CalendarId, uid, TaskEdits.NewTask(uid, fields, localTimeZone, now, parentUid));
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
        List<(StoredItem Item, string Raw, ParsedItem Parsed, string? Pending)> prepared = new();
        foreach ((long itemId, string newRawIcs) in edits)
        {
            StoredItem item = GetItem(itemId);
            EnsureWritable(GetCalendarById(item.CalendarId));
            EnsureEditable(item);
            prepared.Add((item, newRawIcs, IcsItemParser.Parse(newRawIcs), PendingOperation(itemId)));
        }

        using StoreTransaction transaction = BeginTransaction();
        foreach ((StoredItem item, string raw, ParsedItem parsed, string? pending) in prepared)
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
        StoredItem item = GetItem(itemId);
        TaskCompletion completion = TaskEdits.Complete(item.RawIcs, now);
        RecordAdvance(item, completion.Ics, reopenSubtasks: completion.Outcome == CompletionOutcome.Advanced, now);
        return completion.Outcome;
    }

    /// <summary>
    /// Completes a repeating task for good (<see cref="TaskEdits.CompleteForever"/>): it doesn't
    /// move on, and its rule ends at the current date. Subtasks are left as they are.
    /// </summary>
    public void CompleteForever(long itemId, DateTimeOffset now) =>
        RecordLocalEdit(itemId, TaskEdits.CompleteForever(GetItem(itemId).RawIcs, now));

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
        using SqliteCommand command = Command("""
            SELECT i.raw_ics, i.local_state, i.parse_error, c.read_only, COALESCE(c.display_name, c.href), c.id, c.account_id, c.color
            FROM items i JOIN collections c ON c.id = i.collection_id
            WHERE i.id = $id AND i.local_state <> 'deleted'
            """, ("$id", itemId));
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        string? parseError = NullableString(reader, 2);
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
        return new TaskDetail(itemId, fields, reader.GetString(4), reader.GetInt64(3) != 0, reader.GetString(1), parseError)
        {
            RawIcs = reader.GetString(0),
            CalendarId = reader.GetInt64(5),
            AccountId = reader.GetInt64(6),
            ListColor = NullableString(reader, 7),
        };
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
        StoredItem item = GetItem(itemId);
        RecordAdvance(item, TaskEdits.RepairEarlyCompletion(item.RawIcs, now), reopenSubtasks: true, now);
    }

    /// <summary>Keeps a series completed early as ended, on purpose (<see cref="TaskEdits.ConfirmSeriesEnded"/>).</summary>
    public void ConfirmSeriesEnded(long itemId, DateTimeOffset now) =>
        RecordLocalEdit(itemId, TaskEdits.ConfirmSeriesEnded(GetItem(itemId).RawIcs, now));

    private void RecordAdvance(StoredItem item, string newRawIcs, bool reopenSubtasks, DateTimeOffset now)
    {
        List<(long, string)> edits = new() { (item.Id, newRawIcs) };
        if (reopenSubtasks && item.Uid is not null)
        {
            foreach (StoredItem sub in CompletedDescendants(item.CalendarId, item.Uid))
                edits.Add((sub.Id, TaskEdits.ReopenForNext(sub.RawIcs, now)));
        }
        RecordLocalEdits(edits);
    }

    private List<StoredItem> CompletedDescendants(long calendarId, string uid) => Descendants(calendarId, uid, completedOnly: true);

    /// <summary>
    /// The task's subtasks at any depth, in its list (RELATED-TO links by UID within a list), deepest
    /// last. Those already deleted are left out, and so are those with a conflict unless
    /// <paramref name="includeConflicts"/> (to refuse a change that would leave one behind).
    /// </summary>
    private List<StoredItem> Descendants(long calendarId, string uid, bool completedOnly, bool includeConflicts = false)
    {
        using SqliteCommand command = Command($"""
            WITH RECURSIVE sub(item_id, uid, depth) AS (
                SELECT i.id, i.uid, 1 FROM items i JOIN tasks t ON t.item_id = i.id
                WHERE i.collection_id = $collection AND t.parent_uid = $uid
                UNION
                SELECT i.id, i.uid, sub.depth + 1 FROM items i JOIN tasks t ON t.item_id = i.id JOIN sub ON t.parent_uid = sub.uid
                WHERE i.collection_id = $collection AND sub.depth < 50)
            SELECT sub.item_id FROM sub JOIN tasks t ON t.item_id = sub.item_id JOIN items i ON i.id = sub.item_id
            WHERE i.local_state <> 'deleted' {(includeConflicts ? "" : "AND i.local_state <> 'conflict'")}
              {(completedOnly ? $"AND NOT {IsOpen}" : "")}
            ORDER BY sub.depth
            """, ("$collection", calendarId), ("$uid", uid));
        using SqliteDataReader reader = command.ExecuteReader();
        List<long> ids = new();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        reader.Close();
        return ids.Distinct().Select(GetItem).ToList();
    }

    /// <summary>
    /// Makes a task a subtask of another in its list, or of none (null). Its own subtasks stay under it.
    /// </summary>
    /// <exception cref="StoreRefusalException">The other isn't in the same list any more, or is under the task itself.</exception>
    public void SetParent(long itemId, long? parentItemId, DateTimeOffset now)
    {
        using StoreTransaction transaction = BeginTransaction(); // so that no sync changes either in between
        StoredItem item = GetItem(itemId);
        string? parentUid = null;
        if (parentItemId is { } parentId)
        {
            StoredItem parent = GetItem(parentId);
            if (parent.Uid is null || parent.LocalState == LocalStates.Deleted || parent.CalendarId != item.CalendarId)
                throw new StoreRefusalException("That task isn't in the same list any more.");
            if (parent.Id == item.Id || (item.Uid is { } uid
                && (parent.Uid == uid || Descendants(item.CalendarId, uid, completedOnly: false, includeConflicts: true).Any(d => d.Id == parent.Id))))
                throw new StoreRefusalException("A task can't go under itself or one of its own subtasks.");
            parentUid = parent.Uid;
        }
        RecordLocalEdit(itemId, TaskEdits.SetParent(item.RawIcs, parentUid, now));
        transaction.Commit();
    }

    /// <summary>Every category used on any task (open or completed), for the category picker, sorted.</summary>
    public IReadOnlyList<string> GetCategoryNames()
    {
        using SqliteCommand command = Command("""
            SELECT t.categories FROM tasks t JOIN items i ON i.id = t.item_id
            WHERE t.categories IS NOT NULL AND i.local_state <> 'deleted'
            """);
        using SqliteDataReader reader = command.ExecuteReader();
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            foreach (string name in reader.GetString(0).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                names.Add(name);
        return names.Order(StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>How many subtasks (any depth) a delete or move would take along.</summary>
    public int CountSubtasks(long itemId)
    {
        StoredItem item = GetItem(itemId);
        return item.Uid is null ? 0 : Descendants(item.CalendarId, item.Uid, completedOnly: false).Count;
    }

    /// <summary>
    /// Deletes a task and its subtasks (as Tasks.org does), locally; the push deletes them on the
    /// server. All of them, or none if any can't be deleted.
    /// </summary>
    public void DeleteTask(long itemId)
    {
        using StoreTransaction transaction = BeginTransaction();
        StoredItem item = GetItem(itemId);
        List<StoredItem> subtasks = item.Uid is null ? [] : Descendants(item.CalendarId, item.Uid, completedOnly: false);
        foreach (StoredItem sub in Enumerable.Reverse(subtasks)) RecordLocalDelete(sub.Id);
        RecordLocalDelete(itemId);
        transaction.Commit();
    }

    /// <summary>
    /// Moves a task and its subtasks to another list of the same account. They move together, or
    /// not at all, because a subtask's link to its parent (RELATED-TO) only works within one list.
    /// </summary>
    public void MoveTask(long itemId, long targetCalendarId)
    {
        using StoreTransaction transaction = BeginTransaction();
        StoredItem item = GetItem(itemId);
        List<StoredItem> subtasks = item.Uid is null ? [] : Descendants(item.CalendarId, item.Uid, completedOnly: false);
        RecordLocalMove(itemId, targetCalendarId);
        foreach (StoredItem sub in subtasks) RecordLocalMove(sub.Id, targetCalendarId);
        transaction.Commit();
    }

    /// <summary>
    /// Deletes an item locally. A task the server never had is simply removed; otherwise it's
    /// hidden and the push deletes it on the server.
    /// </summary>
    public void RecordLocalDelete(long itemId)
    {
        StoredItem item = GetItem(itemId);
        EnsureWritable(GetCalendarById(item.CalendarId));
        EnsureEditable(item);

        string? pending = PendingOperation(itemId);
        using StoreTransaction transaction = BeginTransaction();
        switch (pending)
        {
            case "create":
                Execute(transaction, "DELETE FROM items WHERE id = $id", ("$id", itemId));
                break;
            case "move":
                throw new StoreRefusalException("This task has a move waiting to be pushed. Push it first, then delete.");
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
        StoredItem item = GetItem(itemId);
        StoredCalendar source = GetCalendarById(item.CalendarId);
        StoredCalendar target = GetCalendarById(targetCalendarId);
        EnsureWritable(source);
        EnsureWritable(target);
        EnsureEditable(item);
        if (source.Id == target.Id) return;
        if (source.AccountId != target.AccountId)
            throw new StoreRefusalException("Moving a task between accounts isn't supported.");

        string newHref = target.Href.TrimEnd('/') + "/" + item.Href[(item.Href.LastIndexOf('/') + 1)..];
        string? pending = PendingOperation(itemId);
        using StoreTransaction transaction = BeginTransaction();
        switch (pending)
        {
            case "create":
                break; // Not on the server yet: it will simply be created in the new list.
            case "move":
                throw new StoreRefusalException("This task already has a move waiting to be pushed. Push it first.");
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
    public IReadOnlyList<OutboxEntry> GetPendingChanges(long calendarId, DateTimeOffset now) => PendingChanges(calendarId, now, id: null);

    /// <summary>One of <see cref="GetPendingChanges"/> as it is now, or null if there's no longer anything to push.</summary>
    public OutboxEntry? GetPendingChange(long calendarId, long id, DateTimeOffset now) => PendingChanges(calendarId, now, id).SingleOrDefault();

    private List<OutboxEntry> PendingChanges(long calendarId, DateTimeOffset now, long? id)
    {
        using SqliteCommand command = Command("""
            SELECT o.id, o.item_id, i.collection_id, i.href, i.raw_ics, o.op, o.base_etag, o.source_href, o.uploaded,
                   o.attempts, o.last_error, o.base_ics, i.uid, o.conflict_etag
            FROM outbox o JOIN items i ON i.id = o.item_id
            WHERE i.collection_id = $collection AND i.local_state <> 'conflict'
              AND (o.next_attempt_at IS NULL OR o.next_attempt_at <= $now)
              AND ($id IS NULL OR o.id = $id)
            ORDER BY o.id
            """, ("$collection", calendarId), ("$now", Format(now)), ("$id", id));
        using SqliteDataReader reader = command.ExecuteReader();
        List<OutboxEntry> entries = new();
        while (reader.Read())
        {
            string? baseETag = NullableString(reader, 6);
            OutboxOperation operation = reader.GetString(5) switch
            {
                "create" => new OutboxOperation.Create(),
                "update" => new OutboxOperation.Update(baseETag!),
                "delete" => new OutboxOperation.Delete(baseETag!),
                "move" => new OutboxOperation.Move(reader.GetString(7), baseETag!, reader.GetBoolean(8), NullableString(reader, 13)),
                var other => throw new InvalidOperationException($"Unknown outbox operation '{other}'."),
            };
            entries.Add(new OutboxEntry(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3),
                reader.GetString(4), operation, reader.GetInt32(9), NullableString(reader, 10))
            { BaseIcs = NullableString(reader, 11), Uid = NullableString(reader, 12) });
        }
        return entries;
    }

    /// <summary>The local version kept aside by a merge, or null if there is none.</summary>
    public ConflictCopy? GetConflictCopy(long itemId)
    {
        using SqliteCommand command = Command("SELECT local_ics, fields FROM conflict_copies WHERE item_id = $id", ("$id", itemId));
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read()
            ? new ConflictCopy(reader.GetString(0), reader.GetString(1).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            : null;
    }

    /// <summary>"Use mine": puts the kept local values back for the fields the merge gave to the server.</summary>
    public void ApplyConflictCopy(long itemId, DateTimeOffset now)
    {
        using StoreTransaction transaction = BeginTransaction();
        ConflictCopy copy = GetConflictCopy(itemId) ?? throw new StoreRefusalException("This task has no conflict copy.");
        RecordLocalEdit(itemId, TaskMerge.ApplyLocal(GetItem(itemId).RawIcs, copy.LocalIcs, copy.Fields, now));
        DiscardConflictCopy(itemId);
        transaction.Commit();
    }

    /// <summary>"Discard": keeps the merged version and forgets the local values.</summary>
    public void DiscardConflictCopy(long itemId)
    {
        using SqliteCommand command = Command("DELETE FROM conflict_copies WHERE item_id = $id", ("$id", itemId));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Resolves a conflict that can't be merged: the server deleted a task that was changed here,
    /// a task deleted here was changed on the server, a new task's address was taken, or a move's
    /// old copy changed. <paramref name="keepMine"/>: push the local change anyway (re-based on the
    /// server's current version, or re-created if the server deleted it). Otherwise take the
    /// server's version (or its deletion) and drop the local change.
    /// </summary>
    /// <exception cref="StoreRefusalException">The item has no conflict, or it's a move and the server's version was chosen.</exception>
    public void ResolveConflict(long itemId, bool keepMine)
    {
        string op;
        string? conflictETag, conflictIcs;
        using (SqliteCommand command = Command("""
            SELECT o.op, o.conflict_etag, o.conflict_ics FROM outbox o JOIN items i ON i.id = o.item_id
            WHERE o.item_id = $id AND i.local_state = 'conflict'
            """, ("$id", itemId)))
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new StoreRefusalException("This task has no conflict to resolve.");
            (op, conflictETag, conflictIcs) = (reader.GetString(0), NullableString(reader, 1), NullableString(reader, 2));
        }
        bool serverGone = conflictIcs is null;

        using StoreTransaction transaction = BeginTransaction();
        if (keepMine)
        {
            switch (op)
            {
                case "delete" when serverGone:
                    Execute(transaction, "DELETE FROM items WHERE id = $id", ("$id", itemId)); // already gone: done
                    break;
                case "delete":
                    Rebase(transaction, itemId, conflictETag, conflictIcs, LocalStates.Deleted);
                    break;
                case "create" or "update" when serverGone:
                    // Re-create it: upload as new (If-None-Match: *).
                    Execute(transaction, """
                        UPDATE outbox SET op = 'create', base_etag = NULL, base_ics = NULL, conflict_etag = NULL, conflict_ics = NULL,
                            last_error = NULL, attempts = 0, next_attempt_at = NULL WHERE item_id = $id
                        """, ("$id", itemId));
                    Execute(transaction, "UPDATE items SET etag = NULL, local_state = 'new' WHERE id = $id", ("$id", itemId));
                    break;
                case "create":
                    Execute(transaction, "UPDATE outbox SET op = 'update' WHERE item_id = $id", ("$id", itemId));
                    Rebase(transaction, itemId, conflictETag, conflictIcs, LocalStates.Dirty);
                    break;
                case "move":
                    // Uploaded: the old copy changed, so delete the version it has now. Not yet: there's
                    // a version at the new address, whose ETag is kept for the upload to replace it.
                    Execute(transaction, """
                        UPDATE outbox SET base_etag = CASE WHEN uploaded THEN COALESCE(conflict_etag, base_etag) ELSE base_etag END,
                            conflict_etag = CASE WHEN uploaded THEN NULL ELSE conflict_etag END, conflict_ics = NULL,
                            last_error = NULL, attempts = 0, next_attempt_at = NULL WHERE item_id = $id
                        """, ("$id", itemId));
                    Execute(transaction, "UPDATE items SET local_state = 'dirty' WHERE id = $id", ("$id", itemId));
                    break;
                default: // update
                    Rebase(transaction, itemId, conflictETag, conflictIcs, LocalStates.Dirty);
                    break;
            }
        }
        else
        {
            if (op == "move")
                throw new StoreRefusalException("A move can only be finished; edit or move the task again to change it.");
            if (serverGone)
            {
                Execute(transaction, "DELETE FROM items WHERE id = $id", ("$id", itemId));
            }
            else
            {
                // Stored as a pull would: a version that can't be read is kept with its error.
                (ParsedItem? parsed, string? parseError) = TryParse(conflictIcs!);
                Execute(transaction, "DELETE FROM outbox WHERE item_id = $id", ("$id", itemId));
                Execute(transaction, """
                    UPDATE items SET raw_ics = $raw, etag = $etag, uid = $uid, component = $component, parse_error = $error,
                        local_state = 'clean' WHERE id = $id
                    """, ("$raw", conflictIcs), ("$etag", conflictETag), ("$uid", parsed?.Uid), ("$component", parsed?.Component),
                    ("$error", parseError), ("$id", itemId));
                WriteTask(transaction, itemId, parsed?.Task);
            }
        }
        transaction.Commit();
    }

    /// <summary>Points the pending change at the server's current version, so the next push is accepted.</summary>
    private void Rebase(StoreTransaction transaction, long itemId, string? etag, string? ics, string state)
    {
        Execute(transaction, """
            UPDATE outbox SET base_etag = $etag, base_ics = $ics, conflict_etag = NULL, conflict_ics = NULL,
                last_error = NULL, attempts = 0, next_attempt_at = NULL WHERE item_id = $id
            """, ("$etag", etag), ("$ics", ics), ("$id", itemId));
        Execute(transaction, "UPDATE items SET local_state = $state WHERE id = $id", ("$state", state), ("$id", itemId));
    }

    /// <summary>The versions kept for a conflicted item, or null if it isn't in conflict.</summary>
    public ConflictVersions? GetConflict(long itemId)
    {
        using SqliteCommand command = Command("""
            SELECT o.base_ics, o.conflict_ics, o.op, o.uploaded
            FROM outbox o JOIN items i ON i.id = o.item_id
            WHERE o.item_id = $id AND i.local_state = 'conflict'
            """, ("$id", itemId));
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read()
            ? new ConflictVersions(NullableString(reader, 0), NullableString(reader, 1))
            {
                Operation = reader.GetString(2),
                AddressTaken = reader.GetString(2) == "move" && !reader.GetBoolean(3),
            }
            : null;
    }

    /// <summary>Lets every waiting change retry now (e.g. a manual sync).</summary>
    public void RetryNow()
    {
        using SqliteCommand command = Command("UPDATE outbox SET next_attempt_at = NULL");
        command.ExecuteNonQuery();
    }

    /// <summary>All pending changes, for display.</summary>
    public IReadOnlyList<OutboxSummary> GetOutbox()
    {
        using SqliteCommand command = Command("""
            SELECT COALESCE(c.display_name, c.href), t.summary, i.uid, o.op, i.local_state, o.attempts, o.last_error, o.next_attempt_at
            FROM outbox o
            JOIN items i ON i.id = o.item_id
            JOIN collections c ON c.id = i.collection_id
            LEFT JOIN tasks t ON t.item_id = i.id
            ORDER BY o.id
            """);
        using SqliteDataReader reader = command.ExecuteReader();
        List<OutboxSummary> rows = new();
        while (reader.Read())
        {
            rows.Add(new OutboxSummary(reader.GetString(0), NullableString(reader, 1), NullableString(reader, 2), reader.GetString(3),
                reader.GetString(4), reader.GetInt32(5), NullableString(reader, 6), NullableString(reader, 7)));
        }
        return rows;
    }

    private HashSet<string> PendingMoveSources(long calendarId)
    {
        using SqliteCommand command = Command(
            "SELECT source_href FROM outbox WHERE op = 'move' AND source_collection_id = $collection",
            ("$collection", calendarId));
        using SqliteDataReader reader = command.ExecuteReader();
        HashSet<string> hrefs = new(StringComparer.Ordinal);
        while (reader.Read()) hrefs.Add(reader.GetString(0));
        return hrefs;
    }

    private string? PendingOperation(long itemId)
    {
        using SqliteCommand command = Command("SELECT op FROM outbox WHERE item_id = $id", ("$id", itemId));
        return command.ExecuteScalar() as string;
    }

    private void InsertOutbox(StoreTransaction transaction, long itemId, string op, string? baseETag, string? baseIcs,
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
        using SqliteCommand command = Command($"{ItemColumns} WHERE i.id = $id", ("$id", itemId));
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read()) throw new StoreRefusalException("This task no longer exists.");
        return ReadItem(reader);
    }

    private const string ItemColumns = """
        SELECT i.id, i.collection_id, COALESCE(c.display_name, c.href), i.href, i.etag, i.uid, i.raw_ics, i.local_state
        FROM items i JOIN collections c ON c.id = i.collection_id
        """;

    private static StoredItem ReadItem(SqliteDataReader reader) => new(
        reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
        NullableString(reader, 4), NullableString(reader, 5), reader.GetString(6), reader.GetString(7));

    private StoredCalendar GetCalendarById(long calendarId)
    {
        using SqliteCommand command = Command($"{CollectionColumns} WHERE id = $id", ("$id", calendarId));
        return ReadCollections(command).SingleOrDefault() ?? throw new StoreRefusalException("This list no longer exists.");
    }

    private static void EnsureWritable(StoredCalendar calendar)
    {
        if (calendar.IsReadOnly)
            throw new StoreRefusalException($"'{calendar.DisplayName ?? calendar.Href}' is read-only.");
    }

    private static void EnsureEditable(StoredItem item)
    {
        if (item.LocalState == LocalStates.Conflict)
            throw new StoreRefusalException("This task has a conflict with the server's version, which must be resolved first.");
        if (item.LocalState == LocalStates.Deleted)
            throw new StoreRefusalException("This task has been deleted.");
    }

    /// <summary>A safe resource name from a UID (CalDAV servers vary in what they accept).</summary>
    private static string SafeResourceName(string uid) =>
        string.Concat(uid.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));

    private void Execute(StoreTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using SqliteCommand command = Command(sql, parameters);
        command.Transaction = transaction.Sqlite;
        command.ExecuteNonQuery();
    }
}
