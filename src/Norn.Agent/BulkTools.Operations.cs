using ModelContextProtocol;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.Agent;

internal sealed partial class BulkTools
{
    /// <summary>A task named in the call, with the items the change touches, as they are before it.</summary>
    private sealed record Target(StoredItem Item, IReadOnlyList<ItemSnapshot> Snapshot);

    /// <summary>
    /// What one tool does to the tasks named. It holds only the call's arguments, and looks up the
    /// rest each time, since the user can take minutes to answer.
    /// </summary>
    private abstract class Operation
    {
        public abstract AgentChange Change { get; }

        public abstract AgentUndo Undo { get; }

        /// <summary>
        /// The change touches the tasks' subtasks, so the record needs them: a move or delete takes them
        /// along, and completing a repeating task reopens them for its next date.
        /// </summary>
        public virtual bool TouchesSubtasks => true;

        /// <summary>The list the tasks go to, if they move.</summary>
        public virtual TaskListSummary? TargetList(PimStore s) => null;

        /// <summary>Why this task can't be changed this way, beyond <see cref="PimStore.WhyAgentCannot"/>; null if it can.</summary>
        public virtual string? WhyNot(PimStore s, Target target) => null;

        /// <summary>Makes the change.</summary>
        /// <returns>What was done, for the agent and the activity feed: "Deleted “Buy milk”".</returns>
        public abstract string Apply(PimStore s, IReadOnlyList<Target> targets, DateTimeOffset now);
    }

    private sealed class Delete : Operation
    {
        public override AgentChange Change => AgentChange.Delete;

        public override AgentUndo Undo => AgentUndo.RestoreDeleted;

        /// <summary>What to ask the user.</summary>
        public static AgentConfirmation Question(string client, IReadOnlyList<Target> targets)
        {
            int subtasks = Subtasks(targets);
            string what = targets.Count == 1 ? "task" : $"{targets.Count} tasks";
            return new AgentConfirmation(client,
                targets.Count == 1 ? "Delete this task?" : $"Delete {what}?",
                $"{client} wants to delete {(targets.Count == 1 ? "this task" : "these tasks")} here and on the server"
                + (subtasks == 0 ? "." : $", with {Count(subtasks, "subtask")}.") + " You can undo it in Agent activity.",
                [.. targets.Select(t => new AgentConfirmationTask(WriteTools.Titled(t.Item.RawIcs),
                    t.Item.ListName + (t.Snapshot.Count > 1 ? $" · with {Count(t.Snapshot.Count - 1, "subtask")}" : "")))],
                $"Delete {what}");
        }

        public override string Apply(PimStore s, IReadOnlyList<Target> targets, DateTimeOffset now)
        {
            foreach (Target target in targets) s.DeleteTask(target.Item.Id);
            int subtasks = Subtasks(targets);
            return $"Deleted {Names(Titles(targets))}" + (subtasks == 0 ? "" : $" (and {Count(subtasks, "subtask")})");
        }
    }

    private sealed class Complete : Operation
    {
        public override AgentChange Change => AgentChange.Edit;

        public override AgentUndo Undo => AgentUndo.RestoreEdits;

        public override string? WhyNot(PimStore s, Target target) =>
            s.GetTaskDetail(target.Item.Id)?.Task is { NeedsDoing: false } task
                ? $"{WriteTools.Quoted(target.Item.RawIcs)} is already {TaskTools.StatusName(task.Status)}; leave it out."
                : null;

        public override string Apply(PimStore s, IReadOnlyList<Target> targets, DateTimeOffset now)
        {
            foreach (Target target in targets) s.CompleteTask(target.Item.Id, now);
            return $"Completed {Names(Titles(targets))}";
        }
    }

    /// <param name="list">The list's name or id, as the agent gave it.</param>
    private sealed class Move(string list) : Operation
    {
        public override AgentChange Change => AgentChange.Move;

        public override AgentUndo Undo => AgentUndo.MoveBack;

        public override TaskListSummary TargetList(PimStore s)
        {
            long id = TaskTools.ResolveList(s, list);
            return s.GetTaskLists().First(l => l.Id == id);
        }

        public override string Apply(PimStore s, IReadOnlyList<Target> targets, DateTimeOffset now)
        {
            TaskListSummary to = TargetList(s);
            foreach (Target target in targets) s.MoveTask(target.Item.Id, to.Id);
            int subtasks = Subtasks(targets);
            return $"Moved {Names(Titles(targets))} to {to.Name}" + (subtasks == 0 ? "" : $" (with {Count(subtasks, "subtask")})");
        }
    }

    /// <summary>The same new values for every task. An argument that's null leaves its field as it is.</summary>
    private sealed class Update : Operation
    {
        private readonly bool _setsDue;
        private readonly bool _setsStart;
        private readonly bool _setsPriority;
        private readonly TaskDate? _due;
        private readonly TaskDate? _start;
        private readonly int? _priority;
        private readonly string[] _add;
        private readonly string[] _remove;
        private readonly string? _parentUid;
        private readonly string _zone;

        /// <summary>The fields changed, for the activity feed ("due date").</summary>
        private readonly List<string> _fields = new();

        /// <exception cref="McpException">An argument isn't valid, or there's nothing to change.</exception>
        public Update(
            string? due, string? start, string? priority, string[]? addCategories, string[]? removeCategories, string? parentUid, TimeZoneInfo zone)
        {
            (_setsDue, _setsStart, _setsPriority) = (due is not null, start is not null, priority is not null);
            _due = WriteTools.ParseDate(due, nameof(due), allowClear: true);
            _start = WriteTools.ParseDate(start, nameof(start), allowClear: true);
            _priority = priority is null ? null : WriteTools.ParsePriority(priority);
            _add = WriteTools.Categories(addCategories);
            _remove = WriteTools.Categories(removeCategories);
            _parentUid = parentUid;
            _zone = LocalTimes.IanaId(zone);

            if (_setsDue) _fields.Add("due date");
            if (_setsStart) _fields.Add("start date");
            if (_setsPriority) _fields.Add("priority");
            if (SetsCategories) _fields.Add("categories");
            if (_parentUid is not null) _fields.Add("parent");
            if (_fields.Count == 0)
            {
                throw new McpException("Nothing to change: pass at least one of parentUid, due, start, priority, "
                    + "addCategories or removeCategories.");
            }
        }

        public override AgentChange Change => AgentChange.Edit;

        public override AgentUndo Undo => AgentUndo.RestoreEdits;

        public override bool TouchesSubtasks => false;

        private bool SetsCategories => _add.Length > 0 || _remove.Length > 0;

        public override string? WhyNot(PimStore s, Target target)
        {
            if (_parentUid is null) return null;
            try
            {
                WriteTools.ResolveParent(s, target.Item, _parentUid);
                return null;
            }
            catch (McpException e)
            {
                return e.Message;
            }
        }

        public override string Apply(PimStore s, IReadOnlyList<Target> targets, DateTimeOffset now)
        {
            foreach (Target target in targets)
            {
                string raw = Edited(s, target.Item, now);
                if (raw != target.Item.RawIcs) s.RecordLocalEdit(target.Item.Id, raw);
            }
            return $"Changed the {WriteTools.Join(_fields)} of {Names(Titles(targets))}";
        }

        private string Edited(PimStore s, StoredItem item, DateTimeOffset now)
        {
            string raw = item.RawIcs;
            if (_setsDue) raw = TaskEdits.SetDue(raw, _due, _zone, now);
            if (_setsStart) raw = TaskEdits.SetStart(raw, _start, _zone, now);
            if (_setsPriority) raw = TaskEdits.SetPriority(raw, _priority, now);
            if (SetsCategories)
            {
                IReadOnlyList<string> current = s.GetTaskDetail(item.Id)?.Task?.Categories ?? [];
                List<string> next = current.Where(c => !_remove.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
                next.AddRange(_add.Where(a => !next.Contains(a, StringComparer.OrdinalIgnoreCase)));
                raw = TaskEdits.SetCategories(raw, next, now);
            }
            if (_parentUid is not null) raw = TaskEdits.SetParent(raw, WriteTools.IsClear(_parentUid) ? null : _parentUid, now);
            return raw;
        }
    }

    // ---- How the tasks are put into words ----

    private static int Subtasks(IReadOnlyList<Target> targets) => targets.Sum(t => t.Snapshot.Count - 1);

    /// <summary>"“Buy milk”", "2 tasks: “Buy milk” and “Call Mom”", "5 tasks: “A”, “B”, “C” and 2 more".</summary>
    private static string Names(List<string> names)
    {
        if (names.Count == 1) return names[0];
        List<string> shown = names.Count <= 4 ? names : [.. names.Take(3), $"{names.Count - 3} more"];
        return $"{names.Count} tasks: {WriteTools.Join(shown)}";
    }

    private static List<string> Titles(IReadOnlyList<Target> targets) => [.. targets.Select(t => WriteTools.Quoted(t.Item.RawIcs))];

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";
}
