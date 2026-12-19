using System.Globalization;

namespace Norn.Data;

/// <summary>How an agent's change is undone.</summary>
public enum AgentUndo
{
    /// <summary>Each task's earlier text is written back (an edit or a completion).</summary>
    RestoreEdits,

    /// <summary>The task the agent added is deleted.</summary>
    DeleteCreated,

    /// <summary>The tasks go back to the list they were in.</summary>
    MoveBack,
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
        var earlier = before.ToDictionary(s => s.ItemId);
        using var transaction = _connection.BeginTransaction();
        long id;
        using (var insert = Command("""
            INSERT INTO agent_activity (at, client, tool, arguments, description, undo)
            VALUES ($at, $client, $tool, $arguments, $description, $undo)
            RETURNING id
            """, ("$at", Format(at)), ("$client", client), ("$tool", tool), ("$arguments", arguments),
            ("$description", description), ("$undo", UndoName(undo))))
        {
            insert.Transaction = transaction;
            id = (long)insert.ExecuteScalar()!;
        }
        for (var i = 0; i < after.Count; i++)
        {
            var now = after[i];
            earlier.TryGetValue(now.ItemId, out var was);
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
        using var command = Command("""
            SELECT id, at, client, tool, arguments, description, undo, undone_at, seen
            FROM agent_activity ORDER BY id DESC LIMIT $limit
            """, ("$limit", limit));
        using var reader = command.ExecuteReader();
        var entries = new List<AgentActivity>();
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
        using var command = Command("UPDATE agent_activity SET seen = 1 WHERE seen = 0");
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Undoes an agent's change, as a normal local edit (so it syncs). Refused, with a reason to
    /// show, when it was already undone, or when a task it touched has changed since (undoing
    /// would overwrite that later change), or when a task it added has gained subtasks.
    /// </summary>
    /// <exception cref="InvalidOperationException">It can't be undone; the message says why.</exception>
    public void UndoAgentActivity(long activityId, DateTimeOffset now)
    {
        var entry = GetAgentActivity(int.MaxValue).FirstOrDefault(a => a.Id == activityId)
            ?? throw new InvalidOperationException("That change is no longer in the activity list.");
        if (entry.UndoneAt is not null) throw new InvalidOperationException("That change has already been undone.");

        var items = GetAgentActivityItems(activityId);
        foreach (var item in items)
        {
            var current = ItemExists(item.ItemId) ? GetItem(item.ItemId) : null;
            if (current is null || current.LocalState == "deleted")
            {
                if (entry.Undo == AgentUndo.DeleteCreated) continue; // already gone: nothing to undo
                throw new InvalidOperationException($"{Title(item.RawAfter)} has been deleted since, so this can't be undone.");
            }
            if (current.CalendarId != item.CalendarAfter || !SameContent(current.RawIcs, item.RawAfter))
                throw new InvalidOperationException($"{Title(item.RawAfter)} has changed since, so undoing this would overwrite the later change.");
        }

        switch (entry.Undo)
        {
            case AgentUndo.RestoreEdits:
                RestoreEdits(items.Where(i => i.RawBefore is not null).Select(i => new ItemSnapshot(i.ItemId, i.CalendarBefore ?? i.CalendarAfter, i.Uid, i.RawBefore!)), now);
                break;
            case AgentUndo.MoveBack:
                UndoMove(items.Where(i => i.CalendarBefore is not null).Select(i => new ItemSnapshot(i.ItemId, i.CalendarBefore!.Value, i.Uid, i.RawBefore ?? i.RawAfter)));
                break;
            case AgentUndo.DeleteCreated:
                foreach (var item in items.Where(i => ItemExists(i.ItemId) && GetItem(i.ItemId).LocalState != "deleted"))
                {
                    if (CountSubtasks(item.ItemId) > 0)
                        throw new InvalidOperationException($"{Title(item.RawAfter)} has subtasks now, so it isn't deleted. Delete it yourself if you want it gone.");
                    DeleteTask(item.ItemId);
                }
                break;
        }

        using var command = Command("UPDATE agent_activity SET undone_at = $at, seen = 1 WHERE id = $id", ("$at", Format(now)), ("$id", activityId));
        command.ExecuteNonQuery();
    }

    private sealed record AgentActivityItem(long ItemId, string? Uid, long? CalendarBefore, string? RawBefore, long CalendarAfter, string RawAfter);

    private List<AgentActivityItem> GetAgentActivityItems(long activityId)
    {
        using var command = Command("""
            SELECT item_id, uid, calendar_before, raw_before, calendar_after, raw_after
            FROM agent_activity_items WHERE activity_id = $id ORDER BY position
            """, ("$id", activityId));
        using var reader = command.ExecuteReader();
        var items = new List<AgentActivityItem>();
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
            return Norn.Core.Ics.IcsItemParser.Parse(rawIcs).Task?.Summary is { Length: > 0 } summary ? $"“{summary}”" : "The task";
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
        _ => throw new ArgumentOutOfRangeException(nameof(undo)),
    };

    private static AgentUndo ParseUndo(string name) => name switch
    {
        "delete-created" => AgentUndo.DeleteCreated,
        "move-back" => AgentUndo.MoveBack,
        _ => AgentUndo.RestoreEdits,
    };

    private static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
