using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.Agent;

/// <summary>
/// The Tasks module's write tools (design: "Huginn", safety rules: write tier). Each change goes
/// through the app's writer (validation, outbox, sync), and is recorded in the agent activity
/// feed with the tasks' text before and after, so the user can undo it there. Deleting, and
/// adding or changing several tasks at once, need the user's confirmation first: see <see cref="BulkTools"/>.
/// </summary>
internal sealed class WriteTools(IAgentWriter writer, TimeProvider clock, ILogger logger)
{
    private const string Clear = "none";

    public IEnumerable<McpServerTool> Tools()
    {
        JsonSerializerOptions json = HuginnJson.Options;
        McpServerToolCreateOptions Options(string name, string title, bool idempotent = false) =>
            new() { Name = name, Title = title, ReadOnly = false, Destructive = false, Idempotent = idempotent, OpenWorld = false, SerializerOptions = json };
        yield return McpServerTool.Create(CreateTask, Options("create_task", "Add a task"));
        yield return McpServerTool.Create(UpdateTask, Options("update_task", "Change a task", idempotent: true));
        yield return McpServerTool.Create(CompleteTask, Options("complete_task", "Complete a task"));
        yield return McpServerTool.Create(MoveTask, Options("move_task", "Move a task to another list", idempotent: true));
    }

    [Description("Adds a task, or a subtask of another task. The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<ChangeResult> CreateTask(
        McpServer server,
        [Description("What needs doing.")] string title,
        [Description("The list to add it to: a name or id from list_task_lists. If left out, the first list the user can change, or the parent's list.")] string? list = null,
        [Description("Makes it a subtask of this task: the parent's uid, from search_tasks or an earlier create_task.")] string? parentUid = null,
        [Description("When it's due, in local time: 2026-12-24 for a day, or 2026-12-24T15:00 for a time.")] string? due = null,
        [Description("When it starts, in the same form. Until then it's left out of the started view.")] string? start = null,
        [Description("none, low, medium or high.")] string? priority = null,
        [Description("Notes.")] string? notes = null,
        [Description("Categories (tags).")] string[]? categories = null,
        [Description("How it repeats, as an iCalendar RRULE such as FREQ=WEEKLY;BYDAY=MO or FREQ=MONTHLY;BYMONTHDAY=1. Needs a due date.")] string? repeat = null)
    {
        string arguments = Arguments(w =>
        {
            Put(w, "title", title); Put(w, "list", list); Put(w, "parentUid", parentUid); Put(w, "due", due); Put(w, "start", start);
            Put(w, "priority", priority); Put(w, "notes", notes); Put(w, "categories", categories); Put(w, "repeat", repeat);
        });
        return WriteAsync("create_task", () =>
        {
            NewTask task = ParseNewTask(title, due, start, priority, notes, categories, repeat);
            return s =>
            {
                Destination to = ResolveDestination(s, list, parentUid);
                DateTimeOffset now = clock.GetLocalNow();
                string uid = Guid.NewGuid().ToString("D");
                StoredItem item = s.RecordLocalCreate(to.ListId, uid, task.ToIcs(uid, to.ParentUid, ZoneId, now));
                string description = $"Added “{task.Fields.Title}” to " + (to.Parent is null ? to.ListName : $"{to.Parent} in {to.ListName}");
                return Record(s, server, "create_task", arguments, description, AgentUndo.DeleteCreated,
                    [], s.Snapshot(item.Id, withSubtasks: false), item.Id, now);
            };
        });
    }

    /// <summary>A task to add, once its arguments are checked.</summary>
    internal sealed record NewTask(QuickAddResult Fields, string? Notes)
    {
        public string ToIcs(string uid, string? parentUid, string zone, DateTimeOffset now)
        {
            string raw = TaskEdits.NewTask(uid, Fields, zone, now, parentUid);
            return Notes is null ? raw : TaskEdits.SetDescription(raw, Notes, now);
        }
    }

    internal static NewTask ParseNewTask(
        string? title, string? due, string? start, string? priority, string? notes, string[]? categories, string? repeat)
    {
        string name = Clean(title).Trim();
        if (name.Length == 0) throw new McpException("title is required.");
        TaskDate? dueDate = ParseDate(due, nameof(due), allowClear: false);
        TaskDate? startDate = ParseDate(start, nameof(start), allowClear: false);
        int? rfcPriority = ParsePriority(priority);
        string? rule = ParseRepeat(repeat, dueDate);
        // A repeating task needs a start date (RFC 5545): its due date, as quick add does.
        QuickAddResult fields = new(name, dueDate, startDate ?? (rule is null ? null : dueDate), rule, false, null, Categories(categories), rfcPriority);
        return new NewTask(fields, string.IsNullOrWhiteSpace(notes) ? null : Clean(notes));
    }

    /// <summary>Where new tasks go: a list that can be written to and, for subtasks, the parent in it.</summary>
    /// <param name="Parent">The parent's title, in quotes.</param>
    internal sealed record Destination(long ListId, string ListName, string? ParentUid, string? Parent);

    /// <summary>
    /// The list named, or the parent's, or else the first that can be written to. Refused if tasks
    /// can't be added there. A subtask is always in its parent's list: the link only works within one.
    /// </summary>
    internal static Destination ResolveDestination(PimStore s, string? list, string? parentUid)
    {
        if (parentUid is null)
        {
            long listId = list is null ? FirstWritableList(s) : TaskTools.ResolveList(s, list);
            TaskListSummary target = s.GetTaskLists().First(l => l.Id == listId);
            return target.IsReadOnly ? throw new McpException($"“{target.Name}” is read-only.") : new Destination(listId, target.Name, null, null);
        }

        if (string.IsNullOrWhiteSpace(parentUid)) throw new McpException("parentUid can't be empty: use a uid from search_tasks, or leave it out.");
        StoredItem parent = TaskTools.FindItem(s, parentUid);
        if (list is not null && TaskTools.ResolveList(s, list) != parent.CalendarId)
            throw new McpException($"{Quoted(parent.RawIcs)} is in {parent.ListName}, and subtasks go in their parent's list. Leave list out.");
        if (s.WhyAgentCannot(parent.Id, AgentChange.Edit) is { } why) throw new McpException(why);
        return new Destination(parent.CalendarId, parent.ListName, parentUid, Quoted(parent.RawIcs));
    }

    [Description("Changes a task's title, dates, priority, notes or categories; only what's passed changes. Pass \"none\" to clear due, start or notes, and an empty list to clear categories. Repeat rules and reminders can't be changed yet. The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<ChangeResult> UpdateTask(
        McpServer server,
        [Description("The task's uid, from search_tasks.")] string uid,
        [Description("A new title.")] string? title = null,
        [Description("When it's due, in local time: 2026-12-24 or 2026-12-24T15:00; or none.")] string? due = null,
        [Description("When it starts, in the same form; or none.")] string? start = null,
        [Description("none, low, medium or high.")] string? priority = null,
        [Description("New notes, replacing the old ones; or none.")] string? notes = null,
        [Description("The task's categories, replacing the old ones.")] string[]? categories = null)
    {
        string arguments = Arguments(w =>
        {
            Put(w, "uid", uid); Put(w, "title", title); Put(w, "due", due); Put(w, "start", start);
            Put(w, "priority", priority); Put(w, "notes", notes); Put(w, "categories", categories);
        });
        return WriteAsync("update_task", () =>
        {
            string? newTitle = title is null ? null : Clean(title).Trim();
            if (newTitle is "") throw new McpException("title can't be empty.");
            TaskDate? dueDate = ParseDate(due, nameof(due), allowClear: true);
            TaskDate? startDate = ParseDate(start, nameof(start), allowClear: true);
            int? rfcPriority = priority is null ? null : ParsePriority(priority);
            string[]? tags = categories is null ? null : Categories(categories);
            return s =>
            {
                StoredItem item = TaskTools.FindItem(s, uid);
                DateTimeOffset now = clock.GetLocalNow();
                string raw = item.RawIcs;
                List<string> changed = new();
                if (newTitle is not null) { raw = TaskEdits.Rename(raw, newTitle, now); changed.Add("title"); }
                if (due is not null) { raw = TaskEdits.SetDue(raw, dueDate, ZoneId, now); changed.Add("due date"); }
                if (start is not null) { raw = TaskEdits.SetStart(raw, startDate, ZoneId, now); changed.Add("start date"); }
                if (priority is not null) { raw = TaskEdits.SetPriority(raw, rfcPriority, now); changed.Add("priority"); }
                if (notes is not null) { raw = TaskEdits.SetDescription(raw, IsClear(notes) ? null : Clean(notes), now); changed.Add("notes"); }
                if (tags is not null) { raw = TaskEdits.SetCategories(raw, tags, now); changed.Add("categories"); }
                if (changed.Count == 0) throw new McpException("Nothing to change: pass at least one of title, due, start, priority, notes or categories.");

                IReadOnlyList<ItemSnapshot> before = s.Snapshot(item.Id, withSubtasks: false);
                s.RecordLocalEdit(item.Id, raw);
                string description = $"Changed the {Join(changed)} of {Quoted(before[0].RawIcs)}" + (newTitle is null ? "" : $" (now “{newTitle}”)");
                return Record(s, server, "update_task", arguments, description, AgentUndo.RestoreEdits,
                    before, s.Snapshot(item.Id, withSubtasks: false), item.Id, now);
            };
        });
    }

    [Description("Completes a task. A repeating task moves on to its next date instead, and its completed subtasks reopen with it. The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<ChangeResult> CompleteTask(McpServer server, [Description("The task's uid, from search_tasks.")] string uid)
    {
        string arguments = Arguments(w => Put(w, "uid", uid));
        return WriteAsync("complete_task", () => s =>
        {
            StoredItem item = TaskTools.FindItem(s, uid);
            TaskFields? task = s.GetTaskDetail(item.Id)?.Task;
            if (task is { NeedsDoing: false })
                throw new McpException($"{Quoted(item.RawIcs)} is already {TaskTools.StatusName(task.Status)}.");

            DateTimeOffset now = clock.GetLocalNow();
            IReadOnlyList<ItemSnapshot> before = s.Snapshot(item.Id, withSubtasks: true);
            CompletionOutcome outcome = s.CompleteTask(item.Id, now);
            string description = $"Completed {Quoted(item.RawIcs)}";
            if (outcome == CompletionOutcome.Advanced && s.GetTaskDetail(item.Id)?.Task?.Due is { } next
                && DueText.Describe(next.Value, next.Utc, now, clock.LocalTimeZone, CultureInfo.CurrentCulture) is { } text)
            {
                description += $" (next due {text.Text})";
            }
            return Record(s, server, "complete_task", arguments, description, AgentUndo.RestoreEdits,
                before, s.Snapshot(item.Id, withSubtasks: true), item.Id, now);
        });
    }

    [Description("Moves a task, with its subtasks, to another list of the same account. The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<ChangeResult> MoveTask(
        McpServer server,
        [Description("The task's uid, from search_tasks.")] string uid,
        [Description("The list to move it to: a name or id from list_task_lists.")] string list)
    {
        string arguments = Arguments(w => { Put(w, "uid", uid); Put(w, "list", list); });
        return WriteAsync("move_task", () => s =>
        {
            StoredItem item = TaskTools.FindItem(s, uid);
            long target = TaskTools.ResolveList(s, list);
            if (target == item.CalendarId) throw new McpException($"{Quoted(item.RawIcs)} is already in {item.ListName}.");
            // The store moves the task and then each subtask on its own, so check them all first:
            // a subtask that can't move would otherwise be left behind, with no undo recorded.
            string? why = s.WhyAgentCannot(item.Id, AgentChange.Move, target);
            if (why is not null) throw new McpException(why + " Nothing was changed.");

            DateTimeOffset now = clock.GetLocalNow();
            IReadOnlyList<ItemSnapshot> before = s.Snapshot(item.Id, withSubtasks: true);
            s.MoveTask(item.Id, target);
            IReadOnlyList<ItemSnapshot> after = s.Snapshot(item.Id, withSubtasks: true);
            string listName = s.GetTaskLists().First(l => l.Id == target).Name;
            string description = $"Moved {Quoted(item.RawIcs)} to {listName}" + (before.Count > 1 ? $" with {before.Count - 1} subtask(s)" : "");
            return Record(s, server, "move_task", arguments, description, AgentUndo.MoveBack, before, after, item.Id, now);
        });
    }

    /// <summary>
    /// Checks one tool's arguments (<paramref name="prepare"/>, which returns the write) and runs
    /// its write through the app, both inside the guard, so bad input is logged as a refusal too.
    /// </summary>
    private Task<ChangeResult> WriteAsync(string tool, Func<Func<PimStore, ChangeResult>> prepare) =>
        ToolGuard.RunAsync(logger, tool, ToolGuard.WriteFailed, () => writer.WriteAsync(prepare()));

    /// <summary>Records the change in the activity feed and describes the task as it is now.</summary>
    private ChangeResult Record(
        PimStore s, McpServer server, string tool, string arguments, string description, AgentUndo undo,
        IReadOnlyList<ItemSnapshot> before, IReadOnlyList<ItemSnapshot> after, long itemId, DateTimeOffset now)
    {
        s.RecordAgentActivity(ClientName(server), tool, arguments, description, undo, before, after, now);
        StoredTask task = s.GetTasks(after[0].CalendarId).First(t => t.ItemId == itemId);
        return new ChangeResult(description, TaskTools.Summary(task, now, clock.LocalTimeZone));
    }

    /// <summary>The agent as it named itself ("Claude Code"), for the activity feed and confirmations.</summary>
    internal static string ClientName(McpServer server) =>
        server.ClientInfo is { } info ? (string.IsNullOrWhiteSpace(info.Title) ? info.Name : info.Title) : "An agent";

    private static long FirstWritableList(PimStore s) =>
        s.GetTaskLists().FirstOrDefault(l => !l.IsReadOnly)?.Id
        ?? throw new McpException("There's no list Norn can add tasks to.");

    /// <summary>The IANA zone new times are written in, like the app's (CalDAV clients expect IANA IDs).</summary>
    private string ZoneId => LocalTimes.IanaId(clock.LocalTimeZone);

    /// <summary><c>2026-12-24</c> or <c>2026-12-24T15:00</c> (local time); <c>none</c> clears, where allowed.</summary>
    internal static TaskDate? ParseDate(string? text, string name, bool allowClear)
    {
        if (text is null) return null;
        string value = text.Trim();
        if (allowClear && IsClear(value)) return null;
        string[] formats = ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm"];
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day)) return new TaskDate(day);
        if (DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time))
            return new TaskDate(DateOnly.FromDateTime(time), new TimeOnly(time.Hour, time.Minute));
        throw new McpException($"{name} must be a date (2026-12-24) or a date and local time (2026-12-24T15:00){(allowClear ? ", or none" : "")}, not \"{text}\".");
    }

    internal static int? ParsePriority(string? text) => text?.Trim().ToUpperInvariant() switch
    {
        null or "" or "NONE" => null,
        "LOW" => Priority.ToRfc(Priority.Low),
        "MEDIUM" => Priority.ToRfc(Priority.Medium),
        "HIGH" => Priority.ToRfc(Priority.High),
        _ => throw new McpException($"priority must be none, low, medium or high, not \"{text}\"."),
    };

    /// <summary>A rule Norn can describe in words (so it can show it); a repeating task needs a due date.</summary>
    internal static string? ParseRepeat(string? text, TaskDate? due)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string rule = text.Trim();
        if (rule.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase)) rule = rule[6..];
        rule = rule.ToUpperInvariant();
        if (!rule.StartsWith("FREQ=", StringComparison.Ordinal) && !rule.Contains(";FREQ=", StringComparison.Ordinal)
            || RecurrenceText.Describe(rule, CultureInfo.InvariantCulture) == rule)
        {
            throw new McpException($"Norn can't use the repeat rule \"{text}\". Use an RRULE with FREQ (DAILY, WEEKLY, MONTHLY or YEARLY) and, if needed, INTERVAL, BYDAY, BYMONTHDAY, BYMONTH, COUNT or UNTIL.");
        }
        if (due is null) throw new McpException("A repeating task needs a due date: pass due as well.");
        return rule;
    }

    internal static string[] Categories(string[]? categories) =>
        categories is null ? [] : [.. categories.Select(c => Clean(c).Trim()).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Without the control characters iCalendar text can't hold (RFC 5545, 3.3.11), which would make the whole change fail.</summary>
    private static string Clean(string? text) =>
        string.Concat((text ?? "").Where(c => c is '\t' or '\r' or '\n' || (c >= ' ' && c != '\u007f')));

    internal static bool IsClear(string text) => string.Equals(text.Trim(), Clear, StringComparison.OrdinalIgnoreCase);

    internal static string Quoted(string rawIcs)
    {
        try
        {
            return $"“{TaskTools.Title(IcsItemParser.Parse(rawIcs).Task?.Summary)}”";
        }
        catch (FormatException)
        {
            return "the task";
        }
    }

    /// <summary>"title", "title and due date", "title, due date and priority".</summary>
    internal static string Join(List<string> parts) =>
        parts.Count == 1 ? parts[0] : string.Join(", ", parts[..^1]) + " and " + parts[^1];

    /// <summary>The arguments as the agent sent them, as JSON (written by hand: no reflection under Native AOT).</summary>
    internal static string Arguments(Action<Utf8JsonWriter> write)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter w = new(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    internal static void Put(Utf8JsonWriter w, string name, string? value)
    {
        if (value is not null) w.WriteString(name, value);
    }

    internal static void Put(Utf8JsonWriter w, string name, string[]? values)
    {
        if (values is null) return;
        w.WriteStartArray(name);
        foreach (string value in values) w.WriteStringValue(value);
        w.WriteEndArray();
    }
}
