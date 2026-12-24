using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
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

    [Description("Deletes tasks, with their subtasks, here and on the server. Norn asks the user to allow it first, "
        + "and waits up to 2 minutes for an answer; if they don't allow it, nothing is deleted. "
        + "The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<BulkResult> DeleteTasks(
        McpServer server,
        [Description("The tasks' uids, from search_tasks (one or more).")] string[] uids,
        CancellationToken cancellationToken)
    {
        string arguments = WriteTools.Arguments(w => WriteTools.Put(w, "uids", uids));
        return RunAsync(server, "delete_tasks", arguments, uids, () => new Delete(), cancellationToken);
    }

    [Description("Completes several tasks at once. Repeating tasks move on to their next date instead. "
        + "Norn asks the user to allow it first, and waits up to 2 minutes for an answer. For one task, use complete_task. "
        + "The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<BulkResult> CompleteTasks(
        McpServer server,
        [Description("The tasks' uids, from search_tasks.")] string[] uids,
        CancellationToken cancellationToken)
    {
        string arguments = WriteTools.Arguments(w => WriteTools.Put(w, "uids", uids));
        return RunAsync(server, "complete_tasks", arguments, uids, () => new Complete(), cancellationToken);
    }

    [Description("Moves several tasks, with their subtasks, to another list of the same account. "
        + "Norn asks the user to allow it first, and waits up to 2 minutes for an answer. For one task, use move_task. "
        + "The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<BulkResult> MoveTasks(
        McpServer server,
        [Description("The tasks' uids, from search_tasks.")] string[] uids,
        [Description("The list to move them to: a name or id from list_task_lists.")] string list,
        CancellationToken cancellationToken)
    {
        string arguments = WriteTools.Arguments(w => { WriteTools.Put(w, "uids", uids); WriteTools.Put(w, "list", list); });
        return RunAsync(server, "move_tasks", arguments, uids, () => new Move(list), cancellationToken);
    }

    [Description("Makes the same change to several tasks at once: their parent, due or start date, priority, or categories; "
        + "only what's passed changes. Pass \"none\" to clear parentUid, due or start. "
        + "Norn asks the user to allow it first, and waits up to 2 minutes for an answer. For one task, use update_task. "
        + "The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<BulkResult> UpdateTasks(
        McpServer server,
        [Description("The tasks' uids, from search_tasks.")] string[] uids,
        [Description("When they're due, in local time: 2026-12-24 or 2026-12-24T15:00; or none.")] string? due = null,
        [Description("When they start, in the same form; or none.")] string? start = null,
        [Description("none, low, medium or high.")] string? priority = null,
        [Description("Categories (tags) to add to each task.")] string[]? addCategories = null,
        [Description("Categories to take off each task.")] string[]? removeCategories = null,
        [Description("Makes them subtasks of the task with this uid, in the same list, along with their own subtasks; "
            + "or none to take them out from under their parents.")] string? parentUid = null,
        CancellationToken cancellationToken = default)
    {
        string arguments = WriteTools.Arguments(w =>
        {
            WriteTools.Put(w, "uids", uids); WriteTools.Put(w, "due", due); WriteTools.Put(w, "start", start); WriteTools.Put(w, "priority", priority);
            WriteTools.Put(w, "addCategories", addCategories); WriteTools.Put(w, "removeCategories", removeCategories);
            WriteTools.Put(w, "parentUid", parentUid);
        });
        return RunAsync(server, "update_tasks", arguments, uids,
            () => new Update(due, start, priority, addCategories, removeCategories, parentUid, clock.LocalTimeZone), cancellationToken);
    }

    // ---- The confirmed change: plan, ask, check, apply, record ----

    /// <param name="arguments">The call's arguments, as JSON, for the activity feed.</param>
    /// <param name="prepare">Reads the arguments. Called inside the guard, so bad input is logged as a refusal like any other.</param>
    private Task<BulkResult> RunAsync(
        McpServer server, string tool, string arguments, string[]? uids, Func<Operation> prepare, CancellationToken cancellationToken) =>
        ToolGuard.RunAsync(logger, tool, ToolGuard.WriteFailed, async () =>
        {
            string client = WriteTools.ClientName(server);
            Operation operation = prepare();
            string[] named = Uids(uids);
            (List<Target> planned, AgentConfirmation question) = store.Read(tool, s =>
            {
                List<Target> targets = Plan(s, operation, named);
                return (targets, operation.Ask(s, client, targets));
            });
            if (!await AskAsync(tool, question, cancellationToken).ConfigureAwait(false))
                throw new McpException("The user didn't allow it, so nothing was changed. Don't try again unless they ask.");

            return await writer.WriteAsync(s =>
            {
                DateTimeOffset now = clock.GetLocalNow();
                List<Target> current = Plan(s, operation, named);
                if (!SameTargets(planned, current))
                {
                    throw new McpException("The tasks changed while the user was deciding, so nothing was changed. "
                        + "Look at them again before asking.");
                }
                string description = operation.Apply(s, current, now);
                bool deleted = operation.Undo == AgentUndo.RestoreDeleted;
                List<ItemSnapshot> before = Before(current);
                s.RecordAgentActivity(client, tool, arguments, description, operation.Undo, before, deleted ? before : After(s, current), now);
                List<TaskSummary> tasks = deleted ? [] : Summaries(s, [.. current.Select(t => t.Item.Id)], now, clock.LocalTimeZone);
                return new BulkResult(description, current.Count, tasks);
            }).ConfigureAwait(false);
        });

    /// <summary>The tasks to change, as they are now. Refused if any of them can't be: it's all or nothing.</summary>
    private static List<Target> Plan(PimStore s, Operation operation, string[] uids)
    {
        long? listId = operation.TargetList(s)?.Id;
        List<Target> targets = uids.Select(uid => TaskTools.FindItem(s, uid)).DistinctBy(i => i.Id)
            .Select(item => new Target(item, s.Snapshot(item.Id, operation.TouchesSubtasks))).ToList();
        if (operation.Change != AgentChange.Edit)
        {
            // A task whose parent is named too goes along with it.
            HashSet<long> covered = targets.SelectMany(t => t.Snapshot.Skip(1)).Select(i => i.ItemId).ToHashSet();
            targets.RemoveAll(t => covered.Contains(t.Item.Id));
        }
        foreach (Target target in targets)
        {
            if (listId == target.Item.CalendarId)
                throw new McpException($"{WriteTools.Quoted(target.Item.RawIcs)} is already in {target.Item.ListName}; leave it out.");
            string? why = s.WhyAgentCannot(target.Item.Id, operation.Change, listId) ?? operation.WhyNot(s, target);
            if (why is not null) throw new McpException(why + (targets.Count > 1 ? " Nothing was changed." : ""));
        }
        return targets;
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
}
