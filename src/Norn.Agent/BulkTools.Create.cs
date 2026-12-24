using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.Agent;

/// <summary>
/// One task of a create_tasks call. The tasks are a flat list, and a subtask names its parent by
/// key, so they nest to any depth without a schema that refers to itself (not every client reads those).
/// </summary>
public sealed class TaskToAdd
{
    [Description("What needs doing.")]
    public required string Title { get; init; }

    [Description("A short name for this task within this call, such as \"design\", so that its subtasks can refer to it. Only tasks with subtasks need one.")]
    public string? Key { get; init; }

    [Description("Makes it a subtask of the task with this key, which must come earlier in tasks.")]
    public string? ParentKey { get; init; }

    [Description("When it's due, in local time: 2026-12-24 for a day, or 2026-12-24T15:00 for a time.")]
    public string? Due { get; init; }

    [Description("When it starts, in the same form. Until then it's left out of the started view.")]
    public string? Start { get; init; }

    [Description("none, low, medium or high.")]
    public string? Priority { get; init; }

    [Description("Notes.")]
    public string? Notes { get; init; }

    [Description("Categories (tags).")]
    public string[]? Categories { get; init; }

    [Description("How it repeats, as an iCalendar RRULE such as FREQ=WEEKLY;BYDAY=MO. Needs a due date.")]
    public string? Repeat { get; init; }

    [Description(WriteTools.RemindersHelp)]
    public string[]? Reminders { get; init; }

    /// <summary>Anything else the agent sent. It's refused, not ignored: nested subtasks, say, would otherwise be lost silently.</summary>
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? Unknown { get; set; }
}

internal sealed partial class BulkTools
{
    /// <summary>The longest title shown in full in the dialog.</summary>
    private const int MaxShownTitle = 200;

    /// <summary>A task to add, its UID already chosen so that its subtasks can name it.</summary>
    /// <param name="ParentUid">Its parent in the same call; null if it's at the top.</param>
    /// <param name="Depth">How many of the call's tasks it's under.</param>
    private sealed record Planned(WriteTools.NewTask Task, string Uid, string? ParentUid, int Depth);

    [Description("Adds several tasks at once, such as a project broken down into subtasks. "
        + "Norn shows the user the whole plan and asks them to allow it first, "
        + "and waits up to 2 minutes for an answer; all the tasks are added, or none. "
        + "For one task, use create_task. "
        + "The change is listed in Norn's agent activity, where the user can undo it as a whole.")]
    private async Task<BulkResult> CreateTasks(
        McpServer server,
        [Description("The tasks, up to 100, in the order to show them, each parent before its subtasks.")] TaskToAdd[] tasks,
        [Description("The list to add them to: a name or id from list_task_lists. "
            + "If left out, the first list the user can change, or the parent's list.")] string? list = null,
        [Description("Adds them under this existing task: its uid, from search_tasks. Leave out to add them at the top of the list.")] string? parentUid = null,
        CancellationToken cancellationToken = default)
    {
        const string Tool = "create_tasks";
        string client = WriteTools.ClientName(server);
        return await ToolGuard.RunAsync(logger, Tool, ToolGuard.WriteFailed, async () =>
        {
            List<Planned> plan = ParsePlan(tasks, clock.LocalTimeZone);
            string arguments = PlanArguments(tasks, list, parentUid);
            WriteTools.Destination to = store.Read(Tool, s => WriteTools.ResolveDestination(s, list, parentUid));
            if (!await AskAsync(Tool, AskToCreate(client, plan, to), cancellationToken).ConfigureAwait(false))
                throw new McpException("The user didn't allow it, so nothing was added. Don't try again unless they ask.");

            return await writer.WriteAsync(s =>
            {
                if (WriteTools.ResolveDestination(s, list, parentUid) != to)
                    throw new McpException("The list or the parent task changed while the user was deciding, so nothing was added. "
                        + "Look at them again before asking.");
                DateTimeOffset now = clock.GetLocalNow();
                string zone = LocalTimes.IanaId(clock.LocalTimeZone);
                IReadOnlyList<StoredItem> added = s.RecordLocalCreates(to.ListId,
                    [.. plan.Select(p => (p.Uid, p.Task.ToIcs(p.Uid, p.ParentUid ?? to.ParentUid, zone, now)))]);
                string description = $"Added {Names([.. plan.Select(p => $"“{p.Task.Fields.Title}”")])} to "
                    + (to.Parent is null ? to.ListName : $"{to.Parent} in {to.ListName}");
                s.RecordAgentActivity(client, Tool, arguments, description, AgentUndo.DeleteCreated,
                    [], [.. added.Select(i => new ItemSnapshot(i.Id, i.CalendarId, i.Uid, i.RawIcs))], now);
                return new BulkResult(description, added.Count, Summaries(s, [.. added.Select(i => i.Id)], now, clock.LocalTimeZone));
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>Checks every task, so a plan with a mistake is refused before the user is asked.</summary>
    private static List<Planned> ParsePlan(TaskToAdd[]? tasks, TimeZoneInfo zone)
    {
        if (tasks is null || tasks.Length == 0) throw new McpException("tasks is required: one or more tasks to add.");
        if (tasks.Length > MaxTasks)
        {
            throw new McpException($"At most {MaxTasks} tasks at a time; this call has {tasks.Length}. "
                + "Add the rest in another call, with parentUid.");
        }

        List<Planned> plan = new();
        Dictionary<string, Planned> byKey = new(StringComparer.Ordinal);
        for (int i = 0; i < tasks.Length; i++)
        {
            string which = $"Task {(i + 1).ToString(CultureInfo.InvariantCulture)}";
            TaskToAdd task = tasks[i] ?? throw new McpException($"{which} is empty. Nothing was added.");
            if (!string.IsNullOrWhiteSpace(task.Title)) which += $" (“{task.Title.Trim()}”)";
            if (task.Unknown is { Count: > 0 } unknown)
            {
                throw new McpException($"{which} has {WriteTools.Join([.. unknown.Keys.Select(k => $"\"{k}\"")])}, which create_tasks doesn't take. "
                    + "For subtasks, list them in tasks too, with parentKey set to their parent's key. Nothing was added.");
            }

            WriteTools.NewTask parsed;
            try
            {
                parsed = WriteTools.ParseNewTask(task.Title, task.Due, task.Start, task.Priority, task.Notes,
                    task.Categories, task.Repeat, task.Reminders, zone);
            }
            catch (McpException e)
            {
                throw new McpException($"{which}: {e.Message} Nothing was added.", e);
            }

            Planned? parent = null;
            if (!string.IsNullOrWhiteSpace(task.ParentKey) && !byKey.TryGetValue(task.ParentKey.Trim(), out parent))
                throw new McpException($"{which} has the parentKey \"{task.ParentKey}\", but no task before it has that key. "
                    + "Put each parent before its subtasks. Nothing was added.");
            Planned planned = new(parsed, Guid.NewGuid().ToString("D"), parent?.Uid, parent is null ? 0 : parent.Depth + 1);
            if (!string.IsNullOrWhiteSpace(task.Key) && !byKey.TryAdd(task.Key.Trim(), planned))
                throw new McpException($"{which} has the key \"{task.Key}\", which an earlier task has too. Nothing was added.");
            plan.Add(planned);
        }
        return plan;
    }

    /// <summary>
    /// The dialog. Unlike the other confirmed tools', its titles are the agent's own words, so each
    /// is kept to one line, in quotes, in the list of tasks: never in the question itself.
    /// </summary>
    private static AgentConfirmation AskToCreate(string client, List<Planned> plan, WriteTools.Destination to)
    {
        string count = Count(plan.Count, "task");
        return new AgentConfirmation(client,
            $"Add {count} to “{to.ListName}”?",
            $"{client} wants to add {(plan.Count == 1 ? "this task" : "these tasks")} to “{to.ListName}”"
            + (to.Parent is null ? "" : $", as {(plan.Count == 1 ? "a subtask" : "subtasks")} of {to.Parent}") + ". You can undo it in Agent activity.",
            [.. plan.Select(PlanLine)],
            $"Add {count}");
    }

    /// <summary>"“Buy seeds” · due Thu, Dec 24, 2026 · with notes", indented under its parent.</summary>
    private static string PlanLine(Planned planned)
    {
        QuickAddResult fields = planned.Task.Fields;
        StringBuilder line = new();
        line.Append(' ', 4 * Math.Min(planned.Depth, 6)).Append(CultureInfo.InvariantCulture, $"“{OneLine(fields.Title)}”");
        if (fields.Due is { } due) line.Append(CultureInfo.InvariantCulture, $" · due {Moment(due)}");
        if (fields.RecurrenceRule is { } rule) line.Append(CultureInfo.InvariantCulture, $" · {RecurrenceText.Describe(rule, CultureInfo.CurrentCulture)}");
        if (planned.Task.Reminders.Count > 0) line.Append(CultureInfo.InvariantCulture, $" · {Count(planned.Task.Reminders.Count, "reminder")}");
        if (planned.Task.Notes is not null) line.Append(" · with notes");
        return line.ToString();
    }

    /// <summary>Text on one line, without line breaks or other control characters, and cut if it's very long.</summary>
    private static string OneLine(string text)
    {
        string line = string.Join(' ', string.Concat(text.Select(c => char.IsControl(c) || char.IsWhiteSpace(c) ? ' ' : c))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= MaxShownTitle) return line;
        int end = char.IsHighSurrogate(line[MaxShownTitle - 1]) ? MaxShownTitle - 1 : MaxShownTitle;
        return line[..end] + "…";
    }

    /// <summary>The call, as JSON, for the activity feed.</summary>
    private static string PlanArguments(TaskToAdd[] tasks, string? list, string? parentUid) => WriteTools.Arguments(w =>
    {
        w.WriteStartArray("tasks");
        foreach (TaskToAdd task in tasks)
        {
            w.WriteStartObject();
            WriteTools.Put(w, "title", task.Title); WriteTools.Put(w, "key", task.Key); WriteTools.Put(w, "parentKey", task.ParentKey);
            WriteTools.Put(w, "due", task.Due); WriteTools.Put(w, "start", task.Start); WriteTools.Put(w, "priority", task.Priority);
            WriteTools.Put(w, "notes", task.Notes); WriteTools.Put(w, "categories", task.Categories); WriteTools.Put(w, "repeat", task.Repeat);
            WriteTools.Put(w, "reminders", task.Reminders);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        WriteTools.Put(w, "list", list); WriteTools.Put(w, "parentUid", parentUid);
    });
}
