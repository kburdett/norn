using System.Globalization;
using Microsoft.Data.Sqlite;
using Norn.Core.Ics;

namespace Norn.Data;

/// <summary>How an agent's change is undone.</summary>
public enum AgentUndo
{
    /// <summary>Each task's earlier text is written back (an edit or a completion).</summary>
    RestoreEdits,

    /// <summary>The tasks the agent added are deleted.</summary>
    DeleteCreated,

    /// <summary>The tasks go back to the list they were in.</summary>
    MoveBack,

    /// <summary>The tasks the agent deleted are put back.</summary>
    RestoreDeleted,
}

/// <summary>What an agent wants to do to a task, for <see cref="PimStore.WhyAgentCannot"/>.</summary>
public enum AgentChange
{
    Edit,
    Move,
    Delete,
}

/// <summary>A change an AI agent made (design: "Huginn", safety rules).</summary>
/// <param name="Client">The agent, as it named itself ("claude-code").</param>
/// <param name="Arguments">What it asked for, as JSON.</param>
/// <param name="Description">"Added “Book dentist” to Personal".</param>
public sealed record AgentActivity(
    long Id,
    DateTimeOffset At,
    string Client,
    string Tool,
    string Arguments,
    string Description,
    AgentUndo Undo,
    DateTimeOffset? UndoneAt,
    bool Seen);

public sealed partial class PimStore
{
    /// <summary>How many entries are kept; older ones are dropped as new ones arrive.</summary>
    public const int AgentActivityKept = 500;

    /// <summary>
    /// Records an agent's change. <paramref name="before"/> is empty for a task it created;
    /// <paramref name="after"/> is every task it touched, as the change left them.
    /// </summary>
    public long RecordAgentActivity(
        string client, string tool, string arguments, string description, AgentUndo undo,
        IReadOnlyList<ItemSnapshot> before, IReadOnlyList<ItemSnapshot> after, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        Dictionary<long, ItemSnapshot> earlier = before.ToDictionary(s => s.ItemId);
        using StoreTransaction transaction = BeginTransaction();
        long id;
        using (SqliteCommand insert = Command("""
            INSERT INTO agent_activity (at, client, tool, arguments, description, undo)
            VALUES ($at, $client, $tool, $arguments, $description, $undo)
            RETURNING id
            """, ("$at", Format(at)), ("$client", client), ("$tool", tool), ("$arguments", arguments),
            ("$description", description), ("$undo", UndoName(undo))))
        {
            insert.Transaction = transaction.Sqlite;
            id = (long)insert.ExecuteScalar()!;
        }
        for (int i = 0; i < after.Count; i++)
        {
            ItemSnapshot now = after[i];
            earlier.TryGetValue(now.ItemId, out ItemSnapshot? was);
            Execute(transaction, """
                INSERT INTO agent_activity_items (activity_id, position, item_id, uid, calendar_before, raw_before, calendar_after, raw_after)
                VALUES ($activity, $position, $item, $uid, $calendarBefore, $rawBefore, $calendarAfter, $rawAfter)
                """, ("$activity", id), ("$position", i), ("$item", now.ItemId), ("$uid", now.Uid),
                ("$calendarBefore", was?.CalendarId), ("$rawBefore", was?.RawIcs), ("$calendarAfter", now.CalendarId), ("$rawAfter", now.RawIcs));
        }
        Execute(transaction, "DELETE FROM agent_activity WHERE id <= $id - $kept", ("$id", id), ("$kept", AgentActivityKept));
        transaction.Commit();
        return id;
    }

    /// <summary>The newest agent changes first.</summary>
    public IReadOnlyList<AgentActivity> GetAgentActivity(int limit = 100)
    {
        using SqliteCommand command = Command("""
            SELECT id, at, client, tool, arguments, description, undo, undone_at, seen
            FROM agent_activity ORDER BY id DESC LIMIT $limit
            """, ("$limit", limit));
        using SqliteDataReader reader = command.ExecuteReader();
        List<AgentActivity> entries = new();
        while (reader.Read())
        {
            entries.Add(new AgentActivity(reader.GetInt64(0), ParseTime(reader.GetString(1)), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), ParseUndo(reader.GetString(6)),
                reader.IsDBNull(7) ? null : ParseTime(reader.GetString(7)), reader.GetBoolean(8)));
        }
        return entries;
    }

    /// <summary>Agent changes not yet seen in the activity feed.</summary>
    public int CountUnseenAgentActivity() =>
        Convert.ToInt32(Scalar("SELECT COUNT(*) FROM agent_activity WHERE seen = 0"), CultureInfo.InvariantCulture);

    /// <summary>The activity feed was opened: every entry has been seen.</summary>
    public void MarkAgentActivitySeen()
    {
        using SqliteCommand command = Command("UPDATE agent_activity SET seen = 1 WHERE seen = 0");
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Undoes an agent's change, as a normal local edit (so it syncs). Refused, with a reason to
    /// show, when it was already undone, or when a task it touched has changed since (undoing
    /// would overwrite that later change), or when a task it added has gained subtasks.
    /// </summary>
    /// <exception cref="StoreRefusalException">It can't be undone; the message says why.</exception>
    public void UndoAgentActivity(long activityId, DateTimeOffset now)
    {
        AgentActivity entry = GetAgentActivity(int.MaxValue).FirstOrDefault(a => a.Id == activityId)
            ?? throw new StoreRefusalException("That change is no longer in the activity list.");
        if (entry.UndoneAt is not null) throw new StoreRefusalException("That change has already been undone.");

        using StoreTransaction transaction = BeginTransaction();
        List<AgentActivityItem> items = GetAgentActivityItems(activityId);
        if (entry.Undo == AgentUndo.RestoreDeleted)
        {
            UndoAgentDelete(items, now);
            MarkUndone(activityId, now);
            transaction.Commit();
            return;
        }
        foreach (AgentActivityItem item in items)
        {
            StoredItem? current = ItemExists(item.ItemId) ? GetItem(item.ItemId) : null;
            if (current is null || current.LocalState == LocalStates.Deleted)
            {
                if (entry.Undo == AgentUndo.DeleteCreated) continue; // already gone: nothing to undo
                throw new StoreRefusalException($"{Title(item.RawAfter)} has been deleted since, so this can't be undone.");
            }
            if (current.CalendarId != item.CalendarAfter || !SameContent(current.RawIcs, item.RawAfter))
                throw new StoreRefusalException($"{Title(item.RawAfter)} has changed since, so undoing this would overwrite the later change.");
        }

        switch (entry.Undo)
        {
            case AgentUndo.RestoreEdits:
                RestoreEdits(
                    items.Where(i => i.RawBefore is not null)
                        .Select(i => new ItemSnapshot(i.ItemId, i.CalendarBefore ?? i.CalendarAfter, i.Uid, i.RawBefore!)),
                    now);
                break;
            case AgentUndo.MoveBack:
                UndoMove(items.Where(i => i.CalendarBefore is not null)
                    .Select(i => new ItemSnapshot(i.ItemId, i.CalendarBefore!.Value, i.Uid, i.RawBefore ?? i.RawAfter)));
                break;
            case AgentUndo.DeleteCreated:
                UndoAgentCreate(items);
                break;
        }
        MarkUndone(activityId, now);
        transaction.Commit();
    }

    /// <summary>
    /// Deletes what an agent added. Subtasks it added in the same change go too, but not ones added
    /// since. Every task is checked before any is deleted, so it's undone in full or not at all.
    /// </summary>
    private void UndoAgentCreate(List<AgentActivityItem> items)
    {
        HashSet<long> added = [.. items.Select(i => i.ItemId)];
        bool Remains(AgentActivityItem item) => ItemExists(item.ItemId) && GetItem(item.ItemId).LocalState != LocalStates.Deleted;
        foreach (AgentActivityItem item in items.Where(Remains))
        {
            if (GetItem(item.ItemId).LocalState == LocalStates.Conflict)
                throw new StoreRefusalException($"{Title(item.RawAfter)} has a conflict with the server's version. Resolve it first, then undo this.");
            if (item.Uid is { } uid && Descendants(item.CalendarAfter, uid, completedOnly: false, includeConflicts: true).Any(d => !added.Contains(d.Id)))
                throw new StoreRefusalException($"{Title(item.RawAfter)} has subtasks now, so it isn't deleted. Delete it yourself if you want it gone.");
        }
        foreach (AgentActivityItem item in items.Where(Remains)) // what's left: a read-only list, or a move waiting to be sent
            if (WhyAgentCannot(item.ItemId, AgentChange.Delete) is { } why) throw new StoreRefusalException(why);
        // Deleting a task takes its subtasks along, so what remains is asked again each time.
        foreach (AgentActivityItem item in items)
            if (Remains(item)) DeleteTask(item.ItemId);
    }

    /// <summary>
    /// Puts back what an agent deleted, parents first. Refused if any of it is back already (the
    /// user's own undo, or a task with that UID synced since), or its list is gone.
    /// </summary>
    private void UndoAgentDelete(List<AgentActivityItem> items, DateTimeOffset now)
    {
        Dictionary<long, TaskListSummary> lists = GetTaskLists().ToDictionary(l => l.Id);
        foreach (AgentActivityItem item in items)
        {
            StoredItem? current = ItemExists(item.ItemId) ? GetItem(item.ItemId) : null;
            bool back = current is not null ? current.LocalState != LocalStates.Deleted
                : item.Uid is { } uid && FindItemsByUid(uid).Any(i => i.LocalState != LocalStates.Deleted);
            if (back) throw new StoreRefusalException($"{Title(item.RawAfter)} is back already, so there's nothing to undo.");
            long listId = item.CalendarBefore ?? item.CalendarAfter;
            if (!lists.TryGetValue(listId, out TaskListSummary? list))
                throw new StoreRefusalException($"The list {Title(item.RawAfter)} was in is gone, so it can't be put back.");
            if (list.IsReadOnly)
                throw new StoreRefusalException($"“{list.Name}” is read-only now, so {Title(item.RawAfter)} can't be put back.");
        }
        RestoreDeleted([.. items.Select(i => new ItemSnapshot(i.ItemId, i.CalendarBefore ?? i.CalendarAfter, i.Uid, i.RawBefore ?? i.RawAfter))], now);
    }

    private void MarkUndone(long activityId, DateTimeOffset now)
    {
        using SqliteCommand command = Command("UPDATE agent_activity SET undone_at = $at, seen = 1 WHERE id = $id", ("$at", Format(now)), ("$id", activityId));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Why an agent can't make this change to a task (and the subtasks a move or delete takes
    /// along), in words for the agent; null if it can. A bulk change checks every task first, so
    /// it's made in full or not at all.
    /// </summary>
    public string? WhyAgentCannot(long itemId, AgentChange change, long? targetListId = null)
    {
        StoredItem item = GetItem(itemId);
        List<StoredItem> affected = change == AgentChange.Edit || item.Uid is null ? [item]
            : [item, .. Descendants(item.CalendarId, item.Uid, completedOnly: false, includeConflicts: true)];
        StoredCalendar source = GetCalendarById(item.CalendarId);
        if (source.IsReadOnly) return $"{Title(item.RawIcs)} is in “{source.DisplayName ?? source.Href}”, which is read-only.";
        if (change == AgentChange.Move && targetListId is { } targetId)
        {
            StoredCalendar target = GetCalendarById(targetId);
            if (target.IsReadOnly) return $"“{target.DisplayName ?? target.Href}” is read-only.";
            if (target.AccountId != source.AccountId)
                return $"{Title(item.RawIcs)} is in another account; tasks can only move between lists of the same account.";
        }
        foreach (StoredItem each in affected)
        {
            if (each.LocalState == LocalStates.Deleted) return $"{Title(each.RawIcs)} has been deleted.";
            if (each.LocalState == LocalStates.Conflict)
                return $"{Title(each.RawIcs)} has a conflict with the server's version; the user needs to resolve it in Norn first.";
            if (change != AgentChange.Edit && PendingOperation(each.Id) == "move")
                return $"{Title(each.RawIcs)} has a move waiting to be sent to the server; try again after Norn syncs.";
        }
        return null;
    }

    private sealed record AgentActivityItem(long ItemId, string? Uid, long? CalendarBefore, string? RawBefore, long CalendarAfter, string RawAfter);

    private List<AgentActivityItem> GetAgentActivityItems(long activityId)
    {
        using SqliteCommand command = Command("""
            SELECT item_id, uid, calendar_before, raw_before, calendar_after, raw_after
            FROM agent_activity_items WHERE activity_id = $id ORDER BY position
            """, ("$id", activityId));
        using SqliteDataReader reader = command.ExecuteReader();
        List<AgentActivityItem> items = new();
        while (reader.Read())
        {
            items.Add(new AgentActivityItem(reader.GetInt64(0), NullableString(reader, 1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2), NullableString(reader, 3), reader.GetInt64(4), reader.GetString(5)));
        }
        return items;
    }

    /// <summary>
    /// The same task text, apart from the stamps every save changes (DTSTAMP, LAST-MODIFIED,
    /// SEQUENCE): a sync that only restamps a task doesn't count as a later change.
    /// </summary>
    internal static bool SameContent(string a, string b) => Content(a).SequenceEqual(Content(b), StringComparer.Ordinal);

    private static IEnumerable<string> Content(string rawIcs) =>
        rawIcs.Replace("\r\n ", "", StringComparison.Ordinal).Replace("\r\n\t", "", StringComparison.Ordinal)
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith("DTSTAMP", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("LAST-MODIFIED", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("SEQUENCE", StringComparison.OrdinalIgnoreCase));

    /// <summary>"“Buy milk”", for refusals; "The task" if the text has no title.</summary>
    private static string Title(string rawIcs)
    {
        try
        {
            return IcsItemParser.Parse(rawIcs).Task?.Summary is { Length: > 0 } summary ? $"“{summary}”" : "The task";
        }
        catch (FormatException)
        {
            return "The task";
        }
    }

    private static string UndoName(AgentUndo undo) => undo switch
    {
        AgentUndo.RestoreEdits => "restore-edits",
        AgentUndo.DeleteCreated => "delete-created",
        AgentUndo.MoveBack => "move-back",
        AgentUndo.RestoreDeleted => "restore-deleted",
        _ => throw new ArgumentOutOfRangeException(nameof(undo)),
    };

    private static AgentUndo ParseUndo(string name) => name switch
    {
        "delete-created" => AgentUndo.DeleteCreated,
        "move-back" => AgentUndo.MoveBack,
        "restore-deleted" => AgentUndo.RestoreDeleted,
        _ => AgentUndo.RestoreEdits,
    };

    private static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
