using System.Globalization;
using Norn.Core.Tasks;

namespace Norn.Data;

/// <summary>Deleting tasks some time after they're completed (design: "Completed tasks").</summary>
public sealed partial class PimStore
{
    /// <summary>
    /// The tasks completed before <paramref name="cutoff"/> that can go, each with everything under it, in
    /// every list that can be written to (<see cref="CompletedSection.Old"/>). Not one without a completion
    /// date, a series another app completed early, one with a conflict, or one in <paramref name="keep"/>.
    /// </summary>
    /// <param name="keep">UIDs of tasks the user brought back.</param>
    /// <returns>Their items, to delete.</returns>
    public IReadOnlyList<long> GetOldCompleted(DateTimeOffset cutoff, IReadOnlyCollection<string> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        HashSet<string> kept = keep.ToHashSet(StringComparer.Ordinal);
        return GetTasks()
            .Where(t => !t.IsReadOnly)
            .GroupBy(t => t.CalendarId)
            .SelectMany(list => CompletedSection.Old(list.ToList(), t => t.Uid, t => t.ParentUid, IsOld,
                t => t is { NeedsDoing: true, RecurrenceRule: not null }))
            .Select(t => t.ItemId)
            .ToList();

        bool IsOld(StoredTask task) =>
            task is { NeedsDoing: false, ParseError: null, HasConflictCopy: false } && task.LocalState != LocalStates.Conflict
            && (task.Uid is null || !kept.Contains(task.Uid))
            && DateTimeOffset.TryParse(task.CompletedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset completed)
            && completed < cutoff;
    }

    /// <summary>Deletes them, all at once.</summary>
    /// <returns>What was deleted, to put it back.</returns>
    public IReadOnlyList<ItemSnapshot> DeleteOldCompleted(DateTimeOffset cutoff, IReadOnlyCollection<string> keep)
    {
        using StoreTransaction transaction = BeginTransaction();
        List<ItemSnapshot> deleted = new();
        foreach (long item in GetOldCompleted(cutoff, keep))
        {
            deleted.AddRange(Snapshot(item, withSubtasks: true));
            DeleteTask(item);
        }
        transaction.Commit();
        return deleted;
    }
}
