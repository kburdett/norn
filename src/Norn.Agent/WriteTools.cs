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
        yield return McpServerTool.Create(ReopenTask, Options("reopen_task", "Reopen a task"));
        yield return McpServerTool.Create(MoveTask, Options("move_task", "Move a task to another list", idempotent: true));
    }

    [Description("Adds a task, or a subtask of another task. The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<ChangeResult> CreateTask(
        McpServer server,
        [Description("What needs doing.")] string title,
        [Description("The list to add it to: a name or id from list_task_lists. "
            + "If left out, the first list the user can change, or the parent's list.")] string? list = null,
        [Description("Makes it a subtask of this task: the parent's uid, from search_tasks or an earlier create_task.")] string? parentUid = null,
        [Description("When it's due, in local time: 2026-12-24 for a day, or 2026-12-24T15:00 for a time.")] string? due = null,
        [Description("When it starts, in the same form. Until then it's left out of the started view.")] string? start = null,
        [Description("none, low, medium or high.")] string? priority = null,
        [Description("Notes.")] string? notes = null,
        [Description("Categories (tags).")] string[]? categories = null,
        [Description("How it repeats, as an iCalendar RRULE such as FREQ=WEEKLY;BYDAY=MO or FREQ=MONTHLY;BYMONTHDAY=1. "
            + "Needs a due date.")] string? repeat = null,
        [Description(RemindersHelp)] string[]? reminders = null)
    {
        string arguments = Arguments(w =>
        {
            Put(w, "title", title); Put(w, "list", list); Put(w, "parentUid", parentUid); Put(w, "due", due); Put(w, "start", start);
            Put(w, "priority", priority); Put(w, "notes", notes); Put(w, "categories", categories); Put(w, "repeat", repeat);
            Put(w, "reminders", reminders);
        });
        return WriteAsync("create_task", () =>
        {
            NewTask task = ParseNewTask(title, due, start, priority, notes, categories, repeat, reminders, clock.LocalTimeZone);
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
    internal sealed record NewTask(QuickAddResult Fields, string? Notes, IReadOnlyList<TaskAlarm> Reminders)
    {
        public string ToIcs(string uid, string? parentUid, string zone, DateTimeOffset now)
        {
            string raw = TaskEdits.NewTask(uid, Fields, zone, now, parentUid);
            if (Notes is not null) raw = TaskEdits.SetDescription(raw, Notes, now);
            return Reminders.Count == 0 ? raw : TaskEdits.SetReminders(raw, Reminders, now);
        }
    }

    internal static NewTask ParseNewTask(
        string? title, string? due, string? start, string? priority, string? notes, string[]? categories, string? repeat,
        string[]? reminders, TimeZoneInfo zone)
    {
        string name = Clean(title).Trim();
        if (name.Length == 0) throw new McpException("title is required.");
        TaskDate? dueDate = ParseDate(due, nameof(due), allowClear: false);
        TaskDate? startDate = ParseDate(start, nameof(start), allowClear: false);
        int? rfcPriority = ParsePriority(priority);
        string? rule = ParseRepeat(repeat, dueDate);
        // A repeating task needs a start date (RFC 5545): its due date, as quick add does.
        QuickAddResult fields = new(name, dueDate, startDate ?? (rule is null ? null : dueDate), rule, null, Categories(categories), rfcPriority);
        return new NewTask(fields, string.IsNullOrWhiteSpace(notes) ? null : Clean(notes),
            Reminders(reminders, hasDue: fields.Due is not null, hasStart: fields.Start is not null, [], zone));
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

    [Description("Changes a task's title, parent, dates, repeat, reminders, priority, notes or categories; "
        + "only what's passed changes. Pass \"none\" to clear parentUid, due, start, repeat or notes, "
        + "and an empty list to clear reminders or categories. "
        + "To move a task to another list, use move_task. "
        + "The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<ChangeResult> UpdateTask(
        McpServer server,
        [Description("The task's uid, from search_tasks.")] string uid,
        [Description("A new title.")] string? title = null,
        [Description("When it's due, in local time: 2026-12-24 or 2026-12-24T15:00; or none.")] string? due = null,
        [Description("When it starts, in the same form; or none.")] string? start = null,
        [Description("none, low, medium or high.")] string? priority = null,
        [Description("New notes, replacing the old ones; or none.")] string? notes = null,
        [Description("The task's categories, replacing the old ones.")] string[]? categories = null,
        [Description("Text to add on a new line at the end of the notes, keeping what's there.")] string? appendNotes = null,
        [Description("Makes it a subtask of the task with this uid, in the same list, "
            + "along with its own subtasks; or none to take it out from under its parent.")] string? parentUid = null,
        [Description("How it repeats, as an iCalendar RRULE such as FREQ=WEEKLY;BYDAY=MO or FREQ=MONTHLY;BYDAY=2TU; "
            + "or none. A task with no date becomes due on the first day it falls on.")] string? repeat = null,
        [Description("All the task's reminders, replacing the old ones. " + RemindersHelp
            + " To keep one it has, pass it as get_task shows it.")] string[]? reminders = null)
    {
        string arguments = Arguments(w =>
        {
            Put(w, "uid", uid); Put(w, "title", title); Put(w, "due", due); Put(w, "start", start);
            Put(w, "priority", priority); Put(w, "notes", notes); Put(w, "categories", categories);
            Put(w, "appendNotes", appendNotes); Put(w, "parentUid", parentUid); Put(w, "repeat", repeat); Put(w, "reminders", reminders);
        });
        return WriteAsync("update_task", () =>
        {
            string? newTitle = title is null ? null : Clean(title).Trim();
            if (newTitle is "") throw new McpException("title can't be empty.");
            TaskDate? dueDate = ParseDate(due, nameof(due), allowClear: true);
            TaskDate? startDate = ParseDate(start, nameof(start), allowClear: true);
            int? rfcPriority = priority is null ? null : ParsePriority(priority);
            string[]? tags = categories is null ? null : Categories(categories);
            string? added = appendNotes is null ? null : Clean(appendNotes).Trim();
            if (added is "") throw new McpException("appendNotes is empty: pass the text to add, or leave it out.");
            if (added is not null && notes is not null) throw new McpException("Pass notes to replace the notes, or appendNotes to add to them, not both.");
            RepeatRule? rule = repeat is null || IsClear(repeat) ? null : ParseNewRepeat(repeat, clock.LocalTimeZone);
            if (rule is not null && due is not null && dueDate is null) throw new McpException("A repeating task needs a due date, so due can't be none.");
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
                if (added is not null)
                {
                    string old = Fields(raw).Description ?? "";
                    raw = TaskEdits.SetDescription(raw, old + (old.Length == 0 || old.EndsWith('\n') ? "" : "\n") + added, now);
                    changed.Add("notes");
                }
                if (repeat is not null)
                {
                    TaskFields task = Fields(raw);
                    if (rule is not null && !task.NeedsDoing)
                        throw new McpException($"{Quoted(item.RawIcs)} is {TaskTools.StatusName(task.Status)}; reopen it first, with reopen_task.");
                    raw = TaskEdits.SetRepeat(raw, rule, DateOnly.FromDateTime(now.DateTime), ZoneId, now);
                    changed.Add("repeat");
                }
                if (reminders is not null)
                {
                    TaskFields task = Fields(raw); // with its new dates
                    raw = TaskEdits.SetReminders(raw,
                        Reminders(reminders, task.Due is not null, task.Start is not null, task.Alarms, clock.LocalTimeZone),
                        now);
                    changed.Add("reminders");
                }
                List<string> isNow = newTitle is null ? [] : [$"“{newTitle}”"];
                if (parentUid is not null)
                {
                    (string? parent, string where) = ResolveParent(s, item, parentUid);
                    raw = TaskEdits.SetParent(raw, parent, now);
                    changed.Add("parent");
                    isNow.Add(where);
                }
                if (changed.Count == 0) throw new McpException("Nothing to change: pass at least one of the task's fields as well as its uid.");

                IReadOnlyList<ItemSnapshot> before = s.Snapshot(item.Id, withSubtasks: false);
                s.RecordLocalEdit(item.Id, raw);
                string description = $"Changed the {Join(changed)} of {Quoted(before[0].RawIcs)}" + (isNow.Count == 0 ? "" : $" (now {Join(isNow)})");
                return Record(s, server, "update_task", arguments, description, AgentUndo.RestoreEdits,
                    before, s.Snapshot(item.Id, withSubtasks: false), item.Id, now);
            };
        });
    }

    [Description("Completes a task. A repeating task moves on to its next date instead, "
        + "and its completed subtasks reopen with it. "
        + "The change is listed in Norn's agent activity, where the user can undo it.")]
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

    [Description("Reopens a completed or cancelled task, on the same date. "
        + "Its subtasks stay as they are. "
        + "The change is listed in Norn's agent activity, where the user can undo it.")]
    private Task<ChangeResult> ReopenTask(McpServer server, [Description("The task's uid, from search_tasks with includeCompleted.")] string uid)
    {
        string arguments = Arguments(w => Put(w, "uid", uid));
        return WriteAsync("reopen_task", () => s =>
        {
            StoredItem item = TaskTools.FindItem(s, uid);
            if (s.GetTaskDetail(item.Id)?.Task is { NeedsDoing: true }) throw new McpException($"{Quoted(item.RawIcs)} is already open.");

            DateTimeOffset now = clock.GetLocalNow();
            IReadOnlyList<ItemSnapshot> before = s.Snapshot(item.Id, withSubtasks: false);
            s.ReopenTask(item.Id, now);
            return Record(s, server, "reopen_task", arguments, $"Reopened {Quoted(item.RawIcs)}", AgentUndo.RestoreEdits,
                before, s.Snapshot(item.Id, withSubtasks: false), item.Id, now);
        });
    }

    [Description("Moves a task, with its subtasks, to another list of the same account. "
        + "To move it under another task in its list, use update_task. "
        + "The change is listed in Norn's agent activity, where the user can undo it.")]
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
        throw new McpException($"{name} must be a date (2026-12-24) or a date and local time (2026-12-24T15:00)"
            + $"{(allowClear ? ", or none" : "")}, not \"{text}\".");
    }

    internal static int? ParsePriority(string? text) => text?.Trim().ToUpperInvariant() switch
    {
        null or "" or "NONE" => null,
        "LOW" => Priority.ToRfc(Priority.Low),
        "MEDIUM" => Priority.ToRfc(Priority.Medium),
        "HIGH" => Priority.ToRfc(Priority.High),
        _ => throw new McpException($"priority must be none, low, medium or high, not \"{text}\"."),
    };

    /// <summary>The rule for a new task, which needs a due date to repeat from.</summary>
    internal static string? ParseRepeat(string? text, TaskDate? due)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string rule = ParseRule(text);
        return due is null ? throw new McpException("A repeating task needs a due date: pass due as well.") : rule;
    }

    /// <summary>The rule for a task that's already there. As in the detail pane, it's one that Norn can show all of.</summary>
    private static RepeatRule ParseNewRepeat(string text, TimeZoneInfo zone) =>
        RepeatRule.Parse(ParseRule(text), zone)
        ?? throw new McpException($"Norn can't change a task to repeat by \"{text}\". "
            + "Use FREQ (DAILY, WEEKLY, MONTHLY or YEARLY) with, if needed, INTERVAL, COUNT or UNTIL, "
            + "BYDAY for days of the week (WEEKLY) or one such as 2TU or -1FR (MONTHLY), or one BYMONTHDAY (MONTHLY).");

    /// <summary>A rule Norn can describe in words (so it can show it).</summary>
    private static string ParseRule(string text)
    {
        string rule = text.Trim();
        if (rule.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase)) rule = rule[6..];
        rule = rule.ToUpperInvariant();
        if (!rule.StartsWith("FREQ=", StringComparison.Ordinal) && !rule.Contains(";FREQ=", StringComparison.Ordinal)
            || RecurrenceText.Describe(rule, CultureInfo.InvariantCulture) == rule)
        {
            throw new McpException($"Norn can't use the repeat rule \"{text}\". "
                + "Use an RRULE with FREQ (DAILY, WEEKLY, MONTHLY or YEARLY) and, if needed, "
                + "INTERVAL, BYDAY, BYMONTHDAY, BYMONTH, COUNT or UNTIL.");
        }
        return rule;
    }

    /// <summary>What an agent is told about reminders, wherever it can pass them.</summary>
    internal const string RemindersHelp =
        "Each is how long before it's due (or before it starts, if it has no due date), "
            + "such as 15m, 2h, 1d or 1w, or 0m for at that time; or a local time, such as 2026-12-24T09:00.";

    /// <summary>
    /// The reminders an agent asked for. One that matches an <paramref name="existing"/> reminder
    /// (as get_task words it, or by its time) is that reminder, so it's kept exactly as written.
    /// </summary>
    internal static List<TaskAlarm> Reminders(string[]? texts, bool hasDue, bool hasStart, IReadOnlyList<TaskAlarm> existing, TimeZoneInfo zone)
    {
        List<TaskAlarm> reminders = new();
        foreach (string text in (texts ?? []).Where(t => !string.IsNullOrWhiteSpace(t)))
        {
            TaskAlarm? kept = existing.FirstOrDefault(a => string.Equals(TaskTools.Reminder(a, zone), text.Trim(), StringComparison.OrdinalIgnoreCase));
            TaskAlarm reminder = kept ?? ParseReminder(text, hasDue, hasStart, zone);
            reminder = existing.FirstOrDefault(a => a with { Action = reminder.Action } == reminder) ?? reminder;
            if (!reminders.Contains(reminder)) reminders.Add(reminder);
        }
        return reminders;
    }

    /// <summary><c>15m</c>, <c>1 day before due</c>, <c>At start time</c> or <c>2026-12-24T09:00</c>.</summary>
    private static TaskAlarm ParseReminder(string text, bool hasDue, bool hasStart, TimeZoneInfo zone)
    {
        McpException Unclear() => new($"Norn can't use the reminder \"{text}\". {RemindersHelp}");
        string value = text.Trim().ToLowerInvariant();
        if (value.Contains('-', StringComparison.Ordinal))
        {
            TaskDate? at;
            try
            {
                at = ParseDate(text, "reminder", allowClear: false);
            }
            catch (McpException e)
            {
                throw new McpException(Unclear().Message, e);
            }
            if (at?.Time is not { } time) throw Unclear();
            DateTimeOffset instant = LocalTimes.AtWall(at.Day.ToDateTime(time), zone);
            return new TaskAlarm(null, null, instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), "DISPLAY");
        }

        string? anchor = null;
        long seconds = 0;
        if (value is "at due time" or "at start time")
        {
            anchor = value.Split(' ')[1];
        }
        else
        {
            int digits = value.TakeWhile(char.IsAsciiDigit).Count();
            string[] words = value[digits..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (digits is 0 or > 3 || words.Length is 0 or > 3 || (words.Length > 1 && words[1] != "before")) throw Unclear();
            anchor = words.Length == 3 ? words[2] : null;
            long unit = words[0] switch
            {
                "m" or "min" or "mins" or "minute" or "minutes" => TimeSpan.SecondsPerMinute,
                "h" or "hr" or "hrs" or "hour" or "hours" => TimeSpan.SecondsPerHour,
                "d" or "day" or "days" => TimeSpan.SecondsPerDay,
                "w" or "wk" or "wks" or "week" or "weeks" => 7 * TimeSpan.SecondsPerDay,
                _ => throw Unclear(),
            };
            seconds = -unit * int.Parse(value[..digits], CultureInfo.InvariantCulture);
        }
        if (anchor is not (null or "due" or "start")) throw Unclear();
        anchor ??= hasDue ? "due" : "start";
        if (!(anchor == "due" ? hasDue : hasStart))
            throw new McpException($"The reminder \"{text}\" needs the task to have a {(hasStart || anchor == "due" ? "due" : "due or start")} date. "
                + "Pass one, or give the reminder a time of its own, such as 2026-12-24T09:00.");
        return new TaskAlarm(anchor == "due" ? "END" : "START", seconds, null, "DISPLAY");
    }

    /// <summary>
    /// A task's new parent: its UID (null for none), and where that puts the task, in words. Refused
    /// if it's in another list, where the link wouldn't work, or if it's the task itself or under it.
    /// </summary>
    internal static (string? Uid, string Where) ResolveParent(PimStore s, StoredItem item, string parentUid)
    {
        if (string.IsNullOrWhiteSpace(parentUid)) throw new McpException("parentUid can't be empty: use a uid from search_tasks, or none.");
        if (IsClear(parentUid)) return (null, $"at the top of {item.ListName}");
        string task = Quoted(item.RawIcs);
        StoredItem parent = s.FindItemsByUid(parentUid).FirstOrDefault(p => p.CalendarId == item.CalendarId) ?? TaskTools.FindItem(s, parentUid);
        string title = Quoted(parent.RawIcs);
        if (parent.Id == item.Id) throw new McpException($"{task} can't be its own parent.");
        if (parent.CalendarId != item.CalendarId)
            throw new McpException($"{title} is in {parent.ListName}, but {task} is in {item.ListName}, "
                + $"and subtasks go in their parent's list. Move {task} there first, with move_task.");
        if (s.WhyAgentCannot(parent.Id, AgentChange.Edit) is { } why) throw new McpException(why);
        if (s.Snapshot(item.Id, withSubtasks: true).Any(i => i.ItemId == parent.Id))
            throw new McpException($"{title} is under {task}, so it can't be its parent.");
        return (parentUid, $"under {title}");
    }

    private static TaskFields Fields(string rawIcs) =>
        IcsItemParser.Parse(rawIcs).Task ?? throw new McpException("That isn't a task Norn can change.");

    internal static string[] Categories(string[]? categories) =>
        categories is null ? [] : [.. categories.Select(c => Clean(c).Trim()).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Without the control characters iCalendar text can't hold (RFC 5545, 3.3.11), which would make the whole change fail.</summary>
    private static string Clean(string? text) =>
        string.Concat((text ?? "").Where(c => c is '\t' or '\r' or '\n' || (c >= ' ' && c != '\u007f')));

    internal static bool IsClear(string text) => string.Equals(text.Trim(), Clear, StringComparison.OrdinalIgnoreCase);

    internal static string Quoted(string rawIcs) => Title(rawIcs) is { } title ? $"“{title}”" : "the task";

    /// <summary>The title on its own, for a dialog.</summary>
    internal static string Titled(string rawIcs) => Title(rawIcs) ?? "A task Norn can't read";

    private static string? Title(string rawIcs)
    {
        try
        {
            return TaskTitle.Of(IcsItemParser.Parse(rawIcs).Task?.Summary);
        }
        catch (FormatException)
        {
            return null;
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
