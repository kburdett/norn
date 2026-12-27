namespace Norn.Core.Tasks;

/// <summary>A list's tasks split into open trees and finished ones (design: "Completed tasks").</summary>
/// <param name="Open">Trees with anything still to do, as a tree (each subtask after its parent).</param>
/// <param name="Completed">Trees that are done top to bottom, the most recently completed first.</param>
/// <param name="Deletable">
/// What "Delete completed" removes: every done task whose subtasks are all done too (so deleting it,
/// which deletes its subtasks, never takes an open task with it). Includes done subtasks of open tasks.
/// </param>
public sealed record CompletedSplit<T>(
    IReadOnlyList<(T Item, int Depth)> Open,
    IReadOnlyList<(T Item, int Depth)> Completed,
    IReadOnlyList<T> Deletable);

public static class CompletedSection
{
    /// <summary>
    /// Splits <paramref name="items"/> by whole trees: a tree moves to the completed section only when
    /// every task in it is done, so an open subtask is never hidden, and a done subtask stays under its
    /// open parent until the parent is done too.
    /// </summary>
    /// <param name="completedAt">When the task was completed (ISO 8601 UTC, sorts as text); null if unknown.</param>
    public static CompletedSplit<T> Split<T>(
        IReadOnlyList<T> items, Func<T, string?> uid, Func<T, string?> parentUid, Func<T, bool> isDone, Func<T, string?> completedAt)
    {
        ArgumentNullException.ThrowIfNull(isDone);
        ArgumentNullException.ThrowIfNull(completedAt);
        IReadOnlyList<(T Item, int Depth)> flat = TaskTree.Flatten(items, uid, parentUid);

        // Each tree is a run in the flattened order, starting at depth 0.
        List<List<(T Item, int Depth)>> trees = new();
        foreach ((T Item, int Depth) entry in flat)
        {
            if (entry.Depth == 0 || trees.Count == 0) trees.Add([]);
            trees[^1].Add(entry);
        }

        List<(T, int)> open = new();
        List<List<(T Item, int Depth)>> completed = new();
        List<T> deletable = new();
        foreach (List<(T Item, int Depth)> tree in trees)
        {
            if (tree.All(e => isDone(e.Item))) completed.Add(tree);
            else open.AddRange(tree);
            AddDeletable(tree, isDone, deletable);
        }

        // Newest completion first; unknown dates last. Stable, so ties keep the list's own order.
        List<(T Item, int Depth)> ordered = completed
            .OrderByDescending(t => completedAt(t[0].Item) ?? "", StringComparer.Ordinal)
            .SelectMany(t => t)
            .ToList();
        return new CompletedSplit<T>(open, ordered, deletable);
    }

    /// <summary>
    /// What's removed on its own, once the user has turned that on: tasks for which <paramref name="isOld"/>
    /// holds (done, long enough ago), if it does for everything under them too. Tops of trees only, as in
    /// <see cref="CompletedSplit{T}.Deletable"/>. Nothing under an open repeating task: its done subtasks
    /// reopen on its next date.
    /// </summary>
    /// <param name="items">One list's tasks.</param>
    /// <param name="isOpenRepeat">The task repeats, and isn't done.</param>
    public static IReadOnlyList<T> Old<T>(
        IReadOnlyList<T> items, Func<T, string?> uid, Func<T, string?> parentUid, Func<T, bool> isOld, Func<T, bool> isOpenRepeat)
    {
        ArgumentNullException.ThrowIfNull(isOld);
        ArgumentNullException.ThrowIfNull(isOpenRepeat);
        IReadOnlyList<(T Item, int Depth)> flat = TaskTree.Flatten(items, uid, parentUid);
        List<(T Item, int Depth)> kept = new();
        for (int i = 0; i < flat.Count; i++)
        {
            if (!isOpenRepeat(flat[i].Item))
            {
                kept.Add(flat[i]);
                continue;
            }
            int depth = flat[i].Depth;
            while (i + 1 < flat.Count && flat[i + 1].Depth > depth) i++;
        }
        List<T> old = new();
        AddDeletable(kept, isOld, old);
        return old;
    }

    /// <summary>The tops of done subtrees within one tree (a done task under a done parent goes with it).</summary>
    private static void AddDeletable<T>(List<(T Item, int Depth)> tree, Func<T, bool> isDone, List<T> deletable)
    {
        for (int i = 0; i < tree.Count; i++)
        {
            (T item, int depth) = tree[i];
            int end = i + 1;
            while (end < tree.Count && tree[end].Depth > depth) end++;
            bool allDone = true;
            for (int j = i; j < end && allDone; j++) allDone = isDone(tree[j].Item);
            if (!allDone) continue;
            deletable.Add(item);
            i = end - 1; // its subtasks go with it
        }
    }
}
