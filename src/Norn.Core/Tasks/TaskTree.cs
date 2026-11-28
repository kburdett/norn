namespace Norn.Core.Tasks;

/// <summary>Orders tasks as a tree: each subtask right after its parent, one level deeper.</summary>
public static class TaskTree
{
    /// <summary>
    /// Returns <paramref name="items"/> with every task followed by its subtasks (by
    /// <c>RELATED-TO</c> parent UID), keeping the input order among siblings. A subtask whose
    /// parent isn't in the list is shown at the top level. Cycles can't loop: each task appears once.
    /// </summary>
    public static IReadOnlyList<(T Item, int Depth)> Flatten<T>(
        IReadOnlyList<T> items, Func<T, string?> uid, Func<T, string?> parentUid)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(uid);
        ArgumentNullException.ThrowIfNull(parentUid);

        var uids = items.Select(uid).ToArray();
        var parents = items.Select(parentUid).ToArray();
        var present = uids.OfType<string>().ToHashSet(StringComparer.Ordinal);

        // Children of each UID, by index, in input order.
        var children = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var roots = new List<int>();
        for (var i = 0; i < items.Count; i++)
        {
            var parent = parents[i];
            if (parent is not null && present.Contains(parent) && parent != uids[i])
            {
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                list.Add(i);
            }
            else
            {
                roots.Add(i);
            }
        }

        var result = new List<(T, int)>(items.Count);
        var visited = new bool[items.Count];

        void Visit(int index, int depth)
        {
            if (visited[index]) return;
            visited[index] = true;
            result.Add((items[index], depth));
            if (uids[index] is { } id && children.TryGetValue(id, out var kids))
            {
                foreach (var kid in kids) Visit(kid, depth + 1);
            }
        }

        foreach (var root in roots) Visit(root, 0);
        // Anything left is in a cycle with no root; show it rather than lose it.
        for (var i = 0; i < items.Count; i++) Visit(i, 0);
        return result;
    }
}
