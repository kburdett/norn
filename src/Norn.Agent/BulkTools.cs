using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.Agent;

/// <summary>
/// The Tasks module's confirmed tools (design: "Huginn", safety rules: confirmation tier):
/// deleting, and adding or changing several tasks at once. Each asks the user first, in a dialog Norn
/// words from its own data, then checks nothing changed while they decided, and checks every
/// task before changing any, so a change is made in full or not at all. Like the write tools,
/// each change goes in the agent activity feed with an Undo.
/// </summary>
internal sealed partial class BulkTools(HuginnStore store, IAgentWriter writer, IAgentConfirmer confirmer, TimeProvider clock, ILogger logger)
{
    /// <summary>How many tasks one call may name.</summary>
    internal const int MaxTasks = 100;

    /// <summary>How long the user has to answer before the request is withdrawn (and declined).</summary>
    internal static readonly TimeSpan s_answerTime = TimeSpan.FromMinutes(2);

    public IEnumerable<McpServerTool> Tools()
    {
        JsonSerializerOptions json = HuginnJson.Options;
        McpServerToolCreateOptions Options(string name, string title, bool destructive) =>
            new() { Name = name, Title = title, ReadOnly = false, Destructive = destructive, Idempotent = false, OpenWorld = false, SerializerOptions = json };
        yield return McpServerTool.Create(CreateTasks, Options("create_tasks", "Add several tasks", destructive: false));
        yield return McpServerTool.Create(DeleteTasks, Options("delete_tasks", "Delete tasks", destructive: true));
        yield return McpServerTool.Create(CompleteTasks, Options("complete_tasks", "Complete several tasks", destructive: false));
        yield return McpServerTool.Create(MoveTasks, Options("move_tasks", "Move several tasks", destructive: false));
        yield return McpServerTool.Create(UpdateTasks, Options("update_tasks", "Change several tasks", destructive: false));
    }

    [Description("Deletes tasks, with their subtasks, here and on the server. Norn asks the user to allow it first, and waits up to 2 minutes for an answer; if they don't allow it, nothing is deleted. The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<BulkResult> DeleteTasks(
        McpServer server,
        [Description("The tasks' uids, from search_tasks (one or more).")] string[] uids,
        CancellationToken cancellationToken)
    {
        string arguments = WriteTools.Arguments(w => WriteTools.Put(w, "uids", uids));
        return RunAsync(server, "delete_tasks", arguments, uids, AgentChange.Delete, withSubtasks: true, null, cancellationToken: cancellationToken,
            ask: (client, targets) =>
            {
                int subtasks = targets.Sum(t => t.Snapshot.Count - 1);
                bool one = targets.Count == 1;
                return new AgentConfirmation(client,
                    one ? "Delete this task?" : $"Delete {targets.Count} tasks?",
                    $"{client} wants to delete {(one ? "this task" : "these tasks")} here and on the server"
                    + (subtasks == 0 ? "." : $", with {Count(subtasks, "subtask")}.") + " You can undo it in Agent activity.",
                    Lines(targets, withSubtasks: true),
                    one ? "Delete task" : $"Delete {targets.Count} tasks");
            },
            apply: (s, targets, now) =>
            {
                foreach (Target target in targets) s.DeleteTask(target.Item.Id);
                int subtasks = targets.Sum(t => t.Snapshot.Count - 1);
                string description = $"Deleted {Names(Titles(targets))}" + (subtasks == 0 ? "" : $" (and {Count(subtasks, "subtask")})");
                List<ItemSnapshot> before = Before(targets);
                return (description, AgentUndo.RestoreDeleted, before, before);
            });
    }

    [Description("Completes several tasks at once. Repeating tasks move on to their next date instead. Norn asks the user to allow it first, and waits up to 2 minutes for an answer. For one task, use complete_task. The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<BulkResult> CompleteTasks(
        McpServer server,
        [Description("The tasks' uids, from search_tasks.")] string[] uids,
        CancellationToken cancellationToken)
    {
        string arguments = WriteTools.Arguments(w => WriteTools.Put(w, "uids", uids));
        return RunAsync(server, "complete_tasks", arguments, uids, AgentChange.Edit, withSubtasks: true, null, cancellationToken: cancellationToken,
            check: (s, target) => s.GetTaskDetail(target.Item.Id)?.Task is { NeedsDoing: false } task
                ? $"{WriteTools.Quoted(target.Item.RawIcs)} is already {TaskTools.StatusName(task.Status)}; leave it out."
                : null,
            ask: (client, targets) => new AgentConfirmation(client,
                $"Complete {Count(targets.Count, "task")}?",
                $"{client} wants to complete {(targets.Count == 1 ? "this task" : "these tasks")}. Repeating tasks move on to their next date. You can undo it in Agent activity.",
                Lines(targets, withSubtasks: false),
                $"Complete {Count(targets.Count, "task")}"),
            apply: (s, targets, now) =>
            {
                List<ItemSnapshot> before = Before(targets);
                foreach (Target target in targets) s.CompleteTask(target.Item.Id, now);
                return ($"Completed {Names(Titles(targets))}", AgentUndo.RestoreEdits, before, After(s, targets));
            });
    }

    [Description("Moves several tasks, with their subtasks, to another list of the same account. Norn asks the user to allow it first, and waits up to 2 minutes for an answer. For one task, use move_task. The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<BulkResult> MoveTasks(
        McpServer server,
        [Description("The tasks' uids, from search_tasks.")] string[] uids,
        [Description("The list to move them to: a name or id from list_task_lists.")] string list,
        CancellationToken cancellationToken)
    {
        string arguments = WriteTools.Arguments(w => { WriteTools.Put(w, "uids", uids); WriteTools.Put(w, "list", list); });
        string listName = "";
        return RunAsync(server, "move_tasks", arguments, uids, AgentChange.Move, withSubtasks: true, s =>
            {
                long id = TaskTools.ResolveList(s, list);
                listName = s.GetTaskLists().First(l => l.Id == id).Name;
                return id;
            }, cancellationToken: cancellationToken,
            check: (s, target) => null,
            ask: (client, targets) =>
            {
                int subtasks = targets.Sum(t => t.Snapshot.Count - 1);
                return new AgentConfirmation(client,
                    $"Move {Count(targets.Count, "task")} to “{listName}”?",
                    $"{client} wants to move {(targets.Count == 1 ? "this task" : "these tasks")}"
                    + (subtasks == 0 ? "" : $", with {Count(subtasks, "subtask")},") + $" to “{listName}”. You can undo it in Agent activity.",
                    Lines(targets, withSubtasks: true),
                    $"Move {Count(targets.Count, "task")}");
            },
            apply: (s, targets, now) =>
            {
                List<ItemSnapshot> before = Before(targets);
                long listId = TaskTools.ResolveList(s, list);
                foreach (Target target in targets) s.MoveTask(target.Item.Id, listId);
                int subtasks = targets.Sum(t => t.Snapshot.Count - 1);
                string description = $"Moved {Names(Titles(targets))} to {listName}" + (subtasks == 0 ? "" : $" (with {Count(subtasks, "subtask")})");
                return (description, AgentUndo.MoveBack, before, After(s, targets));
            });
    }

    [Description("Makes the same change to several tasks at once: their parent, due or start date, priority, or categories; only what's passed changes. Pass \"none\" to clear parentUid, due or start. Norn asks the user to allow it first, and waits up to 2 minutes for an answer. For one task, use update_task. The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<BulkResult> UpdateTasks(
        McpServer server,
        [Description("The tasks' uids, from search_tasks.")] string[] uids,
        [Description("When they're due, in local time: 2026-12-24 or 2026-12-24T15:00; or none.")] string? due = null,
        [Description("When they start, in the same form; or none.")] string? start = null,
        [Description("none, low, medium or high.")] string? priority = null,
        [Description("Categories (tags) to add to each task.")] string[]? addCategories = null,
        [Description("Categories to take off each task.")] string[]? removeCategories = null,
        [Description("Makes them subtasks of the task with this uid, in the same list, along with their own subtasks; or none to take them out from under their parents.")] string? parentUid = null,
        CancellationToken cancellationToken = default)
    {
        string arguments = WriteTools.Arguments(w =>
        {
            WriteTools.Put(w, "uids", uids); WriteTools.Put(w, "due", due); WriteTools.Put(w, "start", start); WriteTools.Put(w, "priority", priority);
            WriteTools.Put(w, "addCategories", addCategories); WriteTools.Put(w, "removeCategories", removeCategories);
            WriteTools.Put(w, "parentUid", parentUid);
        });
        TaskDate? dueDate = null;
        TaskDate? startDate = null;
        int? rfcPriority = null;
        string[] add = [];
        string[] remove = [];
        string? newParent = null;
        string where = "";
        List<string> changes = new();
        List<string> fields = new();

        return RunAsync(server, "update_tasks", arguments, uids, AgentChange.Edit, withSubtasks: false, null, cancellationToken: cancellationToken,
            validate: () =>
            {
                dueDate = WriteTools.ParseDate(due, nameof(due), allowClear: true);
                startDate = WriteTools.ParseDate(start, nameof(start), allowClear: true);
                rfcPriority = priority is null ? null : WriteTools.ParsePriority(priority);
                add = WriteTools.Categories(addCategories);
                remove = WriteTools.Categories(removeCategories);
                if (due is not null) { changes.Add(dueDate is null ? "Clear the due date" : $"Due {Moment(dueDate)}"); fields.Add("due date"); }
                if (start is not null) { changes.Add(startDate is null ? "Clear the start date" : $"Start {Moment(startDate)}"); fields.Add("start date"); }
                if (priority is not null) { changes.Add($"Priority {TaskTools.PriorityName(rfcPriority)}"); fields.Add("priority"); }
                if (add.Length > 0) changes.Add($"Add the {(add.Length == 1 ? "category" : "categories")} {string.Join(", ", add)}");
                if (remove.Length > 0) changes.Add($"Remove the {(remove.Length == 1 ? "category" : "categories")} {string.Join(", ", remove)}");
                if (add.Length > 0 || remove.Length > 0) fields.Add("categories");
                if (parentUid is not null) fields.Add("parent");
                if (fields.Count == 0) throw new McpException("Nothing to change: pass at least one of parentUid, due, start, priority, addCategories or removeCategories.");
            },
            check: (s, target) =>
            {
                if (parentUid is null) return null;
                try
                {
                    (newParent, where) = WriteTools.ResolveParent(s, target.Item, parentUid);
                    return null;
                }
                catch (McpException e)
                {
                    return e.Message;
                }
            },
            ask: (client, targets) => new AgentConfirmation(client,
                $"Change {Count(targets.Count, "task")}?",
                $"{client} wants to change {(targets.Count == 1 ? "this task" : "these tasks")}:\n• {string.Join("\n• ", parentUid is null ? changes : [newParent is null ? "Take out from under the parent task" : $"Move {where}", .. changes])}\nYou can undo it in Agent activity.",
                Lines(targets, withSubtasks: false),
                $"Change {Count(targets.Count, "task")}"),
            apply: (s, targets, now) =>
            {
                List<ItemSnapshot> before = Before(targets);
                string zone = LocalTimes.IanaId(clock.LocalTimeZone);
                foreach (Target target in targets)
                {
                    string raw = target.Item.RawIcs;
                    if (due is not null) raw = TaskEdits.SetDue(raw, dueDate, zone, now);
                    if (start is not null) raw = TaskEdits.SetStart(raw, startDate, zone, now);
                    if (priority is not null) raw = TaskEdits.SetPriority(raw, rfcPriority, now);
                    if (add.Length > 0 || remove.Length > 0)
                    {
                        IReadOnlyList<string> current = s.GetTaskDetail(target.Item.Id)?.Task?.Categories ?? [];
                        List<string> next = current.Where(c => !remove.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
                        next.AddRange(add.Where(a => !next.Contains(a, StringComparer.OrdinalIgnoreCase)));
                        raw = TaskEdits.SetCategories(raw, next, now);
                    }
                    if (parentUid is not null) raw = TaskEdits.SetParent(raw, newParent, now);
                    if (raw != target.Item.RawIcs) s.RecordLocalEdit(target.Item.Id, raw);
                }
                return ($"Changed the {WriteTools.Join(fields)} of {Names(Titles(targets))}", AgentUndo.RestoreEdits, before, After(s, targets));
            });
    }

    // ---- The confirmed change: plan, ask, check, apply, record ----

    /// <summary>A task named in the call, with the items the change touches as they were when the user was asked.</summary>
    private sealed record Target(StoredItem Item, IReadOnlyList<ItemSnapshot> Snapshot);

    private delegate (string Description, AgentUndo Undo, IReadOnlyList<ItemSnapshot> Before, IReadOnlyList<ItemSnapshot> After) Apply(
        PimStore s, IReadOnlyList<Target> targets, DateTimeOffset now);

    /// <param name="withSubtasks">
    /// The change touches the tasks' subtasks, so the record needs them: a move or delete takes them
    /// along, and completing a repeating task reopens them for its next date.
    /// </param>
    private async Task<BulkResult> RunAsync(
        McpServer server, string tool, string arguments, string[]? uids, AgentChange change, bool withSubtasks, Func<PimStore, long>? targetList,
        Func<string, IReadOnlyList<Target>, AgentConfirmation> ask, Apply apply, Func<PimStore, Target, string?>? check = null,
        Action? validate = null, CancellationToken cancellationToken = default)
    {
        string[] named = [];
        string client = WriteTools.ClientName(server);

        List<Target> Plan(PimStore s)
        {
            long? listId = targetList?.Invoke(s);
            List<Target> targets = named.Select(uid => TaskTools.FindItem(s, uid)).DistinctBy(i => i.Id)
                .Select(item => new Target(item, s.Snapshot(item.Id, withSubtasks))).ToList();
            if (change != AgentChange.Edit)
            {
                // A task whose parent is named too goes along with it.
                HashSet<long> covered = targets.SelectMany(t => t.Snapshot.Skip(1)).Select(i => i.ItemId).ToHashSet();
                targets.RemoveAll(t => covered.Contains(t.Item.Id));
            }
            foreach (Target target in targets)
            {
                if (change == AgentChange.Move && listId == target.Item.CalendarId)
                    throw new McpException($"{WriteTools.Quoted(target.Item.RawIcs)} is already in {target.Item.ListName}; leave it out.");
                string? why = s.WhyAgentCannot(target.Item.Id, change, listId) ?? check?.Invoke(s, target);
                if (why is not null) throw new McpException(why + (targets.Count > 1 ? " Nothing was changed." : ""));
            }
            return targets;
        }

        return await ToolGuard.RunAsync(logger, tool, ToolGuard.WriteFailed, async () =>
        {
            // Bad input is checked inside the guard, so it's logged as a refusal like any other.
            validate?.Invoke();
            named = Uids(uids);
            List<Target> planned = store.Read(tool, Plan);
            if (!await AskAsync(tool, ask(client, planned), cancellationToken).ConfigureAwait(false))
                throw new McpException("The user didn't allow it, so nothing was changed. Don't try again unless they ask.");

            return await writer.WriteAsync(s =>
            {
                DateTimeOffset now = clock.GetLocalNow();
                List<Target> current = Plan(s);
                if (!SameTargets(planned, current))
                    throw new McpException("The tasks changed while the user was deciding, so nothing was changed. Look at them again before asking.");
                (string description, AgentUndo undo, IReadOnlyList<ItemSnapshot> before, IReadOnlyList<ItemSnapshot> after) = apply(s, current, now);
                s.RecordAgentActivity(client, tool, arguments, description, undo, before, after, now);
                List<TaskSummary> tasks = undo == AgentUndo.RestoreDeleted ? [] : Summaries(s, [.. current.Select(t => t.Item.Id)], now, clock.LocalTimeZone);
                return new BulkResult(description, current.Count, tasks);
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>Asks the user; no answer within <see cref="s_answerTime"/> is a no.</summary>
    private async Task<bool> AskAsync(string tool, AgentConfirmation request, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = new(s_answerTime, clock);
        using CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            bool allowed = await confirmer.ConfirmAsync(request, either.Token).ConfigureAwait(false);
            if (!allowed) logger.ToolDeclined(tool);
            return allowed;
        }
        catch (OperationCanceledException e) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.ToolDeclined(tool);
            throw new McpException($"The user didn't answer within {s_answerTime.TotalMinutes:0} minutes, so nothing was changed.", e);
        }
    }

    private static string[] Uids(string[]? uids)
    {
        string[] named = (uids ?? []).Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        if (named.Length == 0) throw new McpException("uids is required: one or more uids from search_tasks.");
        if (named.Length > MaxTasks) throw new McpException($"At most {MaxTasks} tasks at a time; this call named {named.Length}.");
        return named;
    }

    /// <summary>The same tasks, with the same text, in the same lists as when the user was asked.</summary>
    private static bool SameTargets(List<Target> planned, List<Target> current) =>
        planned.Count == current.Count
        && planned.Zip(current).All(p => p.First.Item.Id == p.Second.Item.Id
            && p.First.Snapshot.Count == p.Second.Snapshot.Count
            && p.First.Snapshot.Zip(p.Second.Snapshot).All(s => s.First.ItemId == s.Second.ItemId
                && s.First.CalendarId == s.Second.CalendarId && s.First.RawIcs == s.Second.RawIcs));

    private static List<ItemSnapshot> Before(IReadOnlyList<Target> targets) =>
        [.. targets.SelectMany(t => t.Snapshot).DistinctBy(i => i.ItemId)];

    private static List<ItemSnapshot> After(PimStore s, IReadOnlyList<Target> targets) =>
        [.. targets.SelectMany(t => s.Snapshot(t.Item.Id, withSubtasks: t.Snapshot.Count > 1)).DistinctBy(i => i.ItemId)];

    /// <summary>The tasks as they are now, in the order given.</summary>
    private static List<TaskSummary> Summaries(PimStore s, IReadOnlyList<long> itemIds, DateTimeOffset now, TimeZoneInfo zone)
    {
        HashSet<long> ids = [.. itemIds];
        Dictionary<long, StoredTask> tasks = s.GetTasks().Where(t => ids.Contains(t.ItemId)).ToDictionary(t => t.ItemId);
        return [.. itemIds.Where(tasks.ContainsKey).Select(id => TaskTools.Summary(tasks[id], now, zone))];
    }

    /// <summary>"“Buy milk” · Personal · with 2 subtasks", one per task, for the dialog.</summary>
    private static List<string> Lines(IReadOnlyList<Target> targets, bool withSubtasks) =>
        [.. targets.Select(t => $"{WriteTools.Quoted(t.Item.RawIcs)} · {t.Item.ListName}"
            + (withSubtasks && t.Snapshot.Count > 1 ? $" · with {Count(t.Snapshot.Count - 1, "subtask")}" : ""))];

    /// <summary>"“Buy milk”", "2 tasks: “Buy milk” and “Call Mom”", "5 tasks: “A”, “B”, “C” and 2 more".</summary>
    private static string Names(List<string> names)
    {
        if (names.Count == 1) return names[0];
        List<string> shown = names.Count <= 4 ? names : [.. names.Take(3), $"{names.Count - 3} more"];
        return $"{names.Count} tasks: {WriteTools.Join(shown)}";
    }

    private static List<string> Titles(IReadOnlyList<Target> targets) => [.. targets.Select(t => WriteTools.Quoted(t.Item.RawIcs))];

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    /// <summary>"Thu, Dec 24, 2026" or "Thu, Dec 24, 2026, 3:00 PM", in the user's culture.</summary>
    private static string Moment(TaskDate date)
    {
        string day = date.Day.ToString("ddd, MMM d, yyyy", CultureInfo.CurrentCulture);
        return date.Time is { } time ? $"{day}, {time.ToString("t", CultureInfo.CurrentCulture)}" : day;
    }
}
