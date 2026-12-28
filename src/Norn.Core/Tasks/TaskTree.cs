namespace Norn.Core.Tasks;

/// <summary>A task in a tree whose parents can be collapsed.</summary>
/// <param name="Subtasks">How many tasks are under it, at any depth.</param>
/// <param name="IsCollapsed">They're left out.</param>
/// <param name="LinesBelow">
/// Which of the tasks it's under have another subtask of their own further down, so that their line
/// goes on past this row: bit 0 for the one at the top level, bit 1 for the one below that, and so on.
/// </param>
public readonly record struct TreeRow<T>(T Item, int Depth, int Subtasks, bool IsCollapsed, ulong LinesBelow = 0);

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

        string?[] uids = items.Select(uid).ToArray();
        string?[] parents = items.Select(parentUid).ToArray();
        HashSet<string> present = uids.OfType<string>().ToHashSet(StringComparer.Ordinal);

        // Children of each UID, by index, in input order.
        Dictionary<string, List<int>> children = new(StringComparer.Ordinal);
        List<int> roots = new();
        for (int i = 0; i < items.Count; i++)
        {
            string? parent = parents[i];
            if (parent is not null && present.Contains(parent) && parent != uids[i])
            {
                if (!children.TryGetValue(parent, out List<int>? list)) children[parent] = list = [];
                list.Add(i);
            }
            else
            {
                roots.Add(i);
            }
        }

        List<(T, int)> result = new(items.Count);
        bool[] visited = new bool[items.Count];

        void Visit(int index, int depth)
        {
            if (visited[index]) return;
            visited[index] = true;
            result.Add((items[index], depth));
            if (uids[index] is { } id && children.TryGetValue(id, out List<int>? kids))
            {
                foreach (int kid in kids) Visit(kid, depth + 1);
            }
        }

        foreach (int root in roots) Visit(root, 0);
        // Anything left is in a cycle with no root; show it rather than lose it.
        for (int i = 0; i < items.Count; i++) Visit(i, 0);
        return result;
    }

    /// <summary>Leaves out everything under a collapsed task. A task with no subtasks can't be collapsed.</summary>
    /// <param name="tree">Each subtask after its parent, as <see cref="Flatten"/> returns them.</param>
    public static IReadOnlyList<TreeRow<T>> Collapse<T>(IReadOnlyList<(T Item, int Depth)> tree, Func<T, bool> isCollapsed)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(isCollapsed);
        List<TreeRow<T>> rows = new(tree.Count);
        for (int i = 0; i < tree.Count; i++)
        {
            (T item, int depth) = tree[i];
            int end = i + 1;
            while (end < tree.Count && tree[end].Depth > depth) end++;
            int subtasks = end - i - 1;
            bool collapsed = subtasks > 0 && isCollapsed(item);
            rows.Add(new TreeRow<T>(item, depth, subtasks, collapsed));
            if (collapsed) i = end - 1;
        }
        AddLines(rows);
        return rows;
    }

    /// <summary>Fills in <see cref="TreeRow{T}.LinesBelow"/>, from the last row up. Levels past the 64th get no line.</summary>
    private static void AddLines<T>(List<TreeRow<T>> rows)
    {
        ulong below = 0;
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            int depth = rows[i].Depth;
            if (depth < 64) below &= (1UL << depth) - 1; // deeper lines start under this row, or a later one
            rows[i] = rows[i] with { LinesBelow = below };
            if (depth is > 0 and <= 64) below |= 1UL << (depth - 1);
        }
    }
}
