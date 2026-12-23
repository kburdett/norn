using Microsoft.Data.Sqlite;

namespace Norn.Data;

public sealed partial class PimStore
{
    /// <summary>As deep as <see cref="Descendants"/> follows subtasks (links from a server can form a loop).</summary>
    private const int MaxSubtaskDepth = 50;

    /// <summary>
    /// <see cref="CountSubtasks"/> for every task at once, by item id; tasks with none are left out.
    /// One query and a walk in memory, where asking per task takes a recursive query each.
    /// </summary>
    public IReadOnlyDictionary<long, int> CountAllSubtasks()
    {
        // Deleted and conflicted tasks aren't counted, but they are walked through: their own
        // subtasks still go along with the parent.
        using SqliteCommand command = Command("""
            SELECT i.id, i.collection_id, i.uid, t.parent_uid, i.local_state NOT IN ('deleted', 'conflict')
            FROM items i JOIN tasks t ON t.item_id = i.id
            """);
        using SqliteDataReader reader = command.ExecuteReader();
        List<Node> tasks = new();
        while (reader.Read())
            tasks.Add(new Node(reader.GetInt64(0), reader.GetInt64(1), NullableString(reader, 2), NullableString(reader, 3), reader.GetBoolean(4)));

        // A parent link only works within one list, so it's looked up by list and UID.
        ILookup<(long, string?), Node> children = tasks.Where(t => t.ParentUid is not null).ToLookup(t => (t.CollectionId, t.ParentUid));
        Dictionary<long, int> counts = new();
        foreach (Node task in tasks)
        {
            int count = Count(task, children);
            if (count > 0) counts[task.Id] = count;
        }
        return counts;
    }

    /// <summary>Walks down level by level, counting each task once however many ways lead to it.</summary>
    private static int Count(Node top, ILookup<(long, string?), Node> children)
    {
        if (top.Uid is null || !children.Contains((top.CollectionId, top.Uid))) return 0;
        HashSet<long> seen = new();
        List<Node> level = [top];
        int count = 0;
        for (int depth = 0; depth < MaxSubtaskDepth && level.Count > 0; depth++)
        {
            List<Node> next = new();
            foreach (Node child in level.Where(t => t.Uid is not null).SelectMany(t => children[(t.CollectionId, t.Uid)]))
            {
                if (!seen.Add(child.Id)) continue;
                next.Add(child);
                if (child.Counts) count++;
            }
            level = next;
        }
        return count;
    }

    private readonly record struct Node(long Id, long CollectionId, string? Uid, string? ParentUid, bool Counts);
}
