using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.Agent;

/// <summary>
/// The Tasks module's read tools and resources (design: "Huginn"). Read tools run freely; they
/// change nothing. Inputs a model can get wrong (list names, views) are strings checked here, so
/// a mistake comes back as a sentence the model can act on, not the SDK's bare "An error
/// occurred".
/// </summary>
internal sealed class TaskTools(HuginnStore store, TimeProvider clock)
{
    private const int MaxResults = 200;

    public IEnumerable<McpServerTool> Tools()
    {
        JsonSerializerOptions json = HuginnJson.Options;
        yield return McpServerTool.Create(ListTaskLists,
            new() { Name = "list_task_lists", Title = "List task lists", ReadOnly = true, SerializerOptions = json });
        yield return McpServerTool.Create(SearchTasks, new() { Name = "search_tasks", Title = "Find tasks", ReadOnly = true, SerializerOptions = json });
        yield return McpServerTool.Create(GetTask, new() { Name = "get_task", Title = "Get a task", ReadOnly = true, SerializerOptions = json });
    }

    public IEnumerable<McpServerResource> Resources()
    {
        JsonSerializerOptions json = HuginnJson.Options;
        yield return McpServerResource.Create(ListsResource,
            new() { UriTemplate = "norn://lists", Name = "lists", Title = "Task lists", MimeType = "application/json", SerializerOptions = json });
        yield return McpServerResource.Create(TodayResource,
            new() { UriTemplate = "norn://today", Name = "today", Title = "Today", MimeType = "application/json", SerializerOptions = json });
        yield return McpServerResource.Create(OverdueResource,
            new() { UriTemplate = "norn://overdue", Name = "overdue", Title = "Overdue", MimeType = "application/json", SerializerOptions = json });
        yield return McpServerResource.Create(TaskResource,
            new() { UriTemplate = "norn://tasks/{uid}", Name = "task", Title = "A task", MimeType = "application/json", SerializerOptions = json });
    }

    [Description("Lists the user's task lists, by account, with how many open tasks each has.")]
    private TaskListInfo[] ListTaskLists() => store.Read("list_task_lists", Lists);

    [Description("Finds tasks. With no arguments, returns open tasks from every list, earliest due first. "
        + "The filters combine. Each result's uid can be passed to get_task.")]
    private TaskResults SearchTasks(
        [Description("Words to find in the title, notes or categories. Every word must match, as a word or the start of one. Best matches come first.")]
        string? query = null,
        [Description("Only this list: its name or id, from list_task_lists.")]
        string? list = null,
        [Description("Only open tasks in this view: today (due today or earlier), focus (picked to do next, whatever their dates: "
            + "those with the Focus category), upcoming (due in the next 7 days, from tomorrow), "
            + "overdue, started (start date reached, or none) or all.")]
        string? view = null,
        [Description("Only tasks with this category.")]
        string? category = null,
        [Description("Include completed and cancelled tasks. Ignored with a view, which only shows open tasks.")]
        bool includeCompleted = false,
        [Description("The most tasks to return, 1 to 200.")]
        int limit = 50) =>
        store.Read("search_tasks", s => Search(s, query, list, view, category, includeCompleted, limit));

    [Description("Gets everything about one task: notes, repeat rule, reminders, location, parent and subtasks.")]
    private TaskDetails GetTask([Description("The task's uid, from search_tasks.")] string uid) =>
        store.Read("get_task", s => Details(s, uid));

    [Description("Every task list, with its account and open-task count.")]
    private string ListsResource() => HuginnJson.Serialize(store.Read("norn://lists", Lists));

    [Description("Open tasks due today or earlier, earliest first.")]
    private string TodayResource() =>
        HuginnJson.Serialize(store.Read("norn://today", s => Search(s, null, null, "today", null, false, MaxResults)));

    [Description("Open tasks past their due date or time, earliest first.")]
    private string OverdueResource() =>
        HuginnJson.Serialize(store.Read("norn://overdue", s => Search(s, null, null, "overdue", null, false, MaxResults)));

    [Description("One task, by uid: everything get_task returns.")]
    private string TaskResource(string uid) => HuginnJson.Serialize(store.Read("norn://tasks", s => Details(s, Uri.UnescapeDataString(uid))));

    internal static TaskListInfo[] Lists(PimStore s) =>
        [.. s.GetTaskLists().Select(l => new TaskListInfo(l.Id, l.Name, l.AccountName, l.Color, l.IsReadOnly, l.OpenTasks))];

    internal TaskResults Search(PimStore s, string? query, string? list, string? view, string? category, bool includeCompleted, int limit)
    {
        if (limit is < 1 or > MaxResults) throw new McpException($"limit must be from 1 to {MaxResults}.");
        SmartList? kind = ParseView(view);
        long? listId = list is null ? (long?)null : ResolveList(s, list);
        category = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        DateTimeOffset now = clock.GetLocalNow();
        TimeZoneInfo zone = clock.LocalTimeZone;

        IEnumerable<StoredTask> tasks;
        if (!string.IsNullOrWhiteSpace(query))
        {
            tasks = s.SearchTasks(query, limit: 1000).Where(t => listId is null || t.CalendarId == listId); // best match first
        }
        else
        {
            IReadOnlyList<StoredTask> all = s.GetTasks(listId);
            tasks = all.Where(t => t.NeedsDoing).OrderBy(t => t.DueAt(zone) is null)
                .ThenBy(t => t.DueAt(zone)?.SortKey ?? DateTime.MaxValue)
                .ThenBy(t => t.Summary, StringComparer.CurrentCultureIgnoreCase)
                .Concat(all.Where(t => !t.NeedsDoing).OrderByDescending(t => t.CompletedUtc, StringComparer.Ordinal));
        }

        List<StoredTask> matches = tasks
            .Where(t => t.Uid is not null)
            .Where(t => kind is { } k
                ? SmartLists.Includes(k, t.NeedsDoing, t.InFocus, t.DueAt(zone), t.StartAt(zone), now)
                : includeCompleted || t.NeedsDoing)
            .Where(t => category is null || SplitCategories(t.Categories).Contains(category, StringComparer.OrdinalIgnoreCase))
            .ToList();
        List<TaskSummary> shown = matches.Take(limit).Select(t => Summary(t, now, zone)).ToList();
        return new TaskResults(Iso(DateOnly.FromDateTime(now.DateTime)), shown.Count, matches.Count > shown.Count, shown);
    }

    private TaskDetails Details(PimStore s, string uid)
    {
        StoredItem item = FindItem(s, uid);
        TaskDetail? detail = s.GetTaskDetail(item.Id);
        if (detail?.Task is not { } task)
            throw new McpException($"Norn can't read the task with uid \"{uid}\": its text on the server isn't valid iCalendar.");

        DateTimeOffset now = clock.GetLocalNow();
        DateOnly today = DateOnly.FromDateTime(now.DateTime);
        TimeZoneInfo zone = clock.LocalTimeZone;
        TaskMoment? due = TaskMoment.Parse(task.Due?.Value, task.Due?.Utc, zone);
        bool open = task.NeedsDoing;

        TaskLink? parent = null;
        if (task.ParentUid is { } parentUid && s.FindItemsByUid(parentUid) is [StoredItem parentItem, ..]
            && s.GetTaskDetail(parentItem.Id)?.Task is { } parentTask)
        {
            parent = new TaskLink(parentUid, TaskTitle.Of(parentTask.Summary), StatusName(parentTask.Status));
        }
        List<TaskLink> subtasks = s.GetTasks(detail.CalendarId)
            .Where(t => t.ParentUid == uid && t.Uid is not null)
            .Select(t => new TaskLink(t.Uid!, TaskTitle.Of(t.Summary), StatusName(t.Status)))
            .ToList();

        return new TaskDetails(
            uid,
            TaskTitle.Of(task.Summary),
            detail.ListName,
            detail.CalendarId,
            Moment(due),
            Moment(TaskMoment.Parse(task.Start?.Value, task.Start?.Utc, zone)),
            PriorityName(task.Priority),
            StatusName(task.Status),
            open && due is not null && due.IsOverdue(now),
            string.IsNullOrEmpty(task.RecurrenceRule) ? null
                : RecurrenceText.Describe(task.RecurrenceRule, CultureInfo.CurrentCulture, zone),
            task.Categories,
            string.IsNullOrEmpty(task.Description) ? null : task.Description,
            [.. task.Alarms.Select(a => Reminder(a, zone))],
            task.Location,
            task.Geo is { } geo ? string.Create(CultureInfo.InvariantCulture, $"{geo.Latitude},{geo.Longitude}") : null,
            task.PercentComplete,
            task.CompletedUtc,
            parent,
            subtasks,
            detail.LocalState != LocalStates.Clean,
            detail.IsReadOnly);
    }

    internal static TaskSummary Summary(StoredTask t, DateTimeOffset now, TimeZoneInfo zone)
    {
        TaskMoment? due = t.DueAt(zone);
        return new TaskSummary(
            t.Uid!,
            TaskTitle.Of(t.Summary),
            t.ListName,
            Moment(due),
            Moment(t.StartAt(zone)),
            PriorityName(t.Priority),
            StatusName(t.Status),
            t.NeedsDoing && due is not null && due.IsOverdue(now),
            t.RecurrenceRule is not null,
            SplitCategories(t.Categories),
            t.ParentUid);
    }

    private static SmartList? ParseView(string? view)
    {
        if (string.IsNullOrWhiteSpace(view)) return null;
        string name = view.Trim();
        if (name.Equals("current", StringComparison.OrdinalIgnoreCase)) return SmartList.Started; // its name until Dec 2026
        return name.All(char.IsLetter) && Enum.TryParse<SmartList>(name, ignoreCase: true, out SmartList kind)
            ? kind
            : throw new McpException($"\"{view}\" isn't a view. Use today, focus, upcoming, overdue, started or all.");
    }

    /// <summary>The task with this uid, for any tool that takes one.</summary>
    internal static StoredItem FindItem(PimStore s, string uid) =>
        string.IsNullOrWhiteSpace(uid) ? throw new McpException("uid is required: use one from search_tasks.")
        : s.FindItemsByUid(uid) is [StoredItem item, ..] ? item
        : throw new McpException($"There's no task with uid \"{uid}\". It may have been deleted; search_tasks finds current ones.");

    /// <summary>A list by id, or by name when only one list has it.</summary>
    internal static long ResolveList(PimStore s, string list)
    {
        IReadOnlyList<TaskListSummary> lists = s.GetTaskLists();
        string text = list.Trim();
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && lists.Any(l => l.Id == id)) return id;

        List<TaskListSummary> named = lists.Where(l => string.Equals(l.Name, text, StringComparison.OrdinalIgnoreCase)).ToList();
        return named.Count switch
        {
            1 => named[0].Id,
            0 => throw new McpException($"There's no list called \"{text}\". The lists are: "
                + $"{string.Join(", ", lists.Select(l => l.Name).Distinct(StringComparer.Ordinal))}."),
            _ => throw new McpException($"Several lists are called \"{text}\": "
                + string.Join("; ", named.Select(l => $"id {l.Id.ToString(CultureInfo.InvariantCulture)} in {l.AccountName}"))
                + ". Pass the id instead."),
        };
    }

    internal static string Reminder(TaskAlarm alarm, TimeZoneInfo zone)
    {
        if (alarm.AbsoluteUtc is null) return ReminderText.Relative(alarm.OffsetSeconds ?? 0, alarm.Related == "END" ? "due" : "start");
        return DateTimeOffset.TryParse(alarm.AbsoluteUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at)
            ? "At " + TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture)
            : "At " + alarm.AbsoluteUtc;
    }

    internal static string[] SplitCategories(string categories) => categories.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    internal static string? Moment(TaskMoment? moment) => moment switch
    {
        null => null,
        { LocalTime: { } time } => time.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture),
        _ => Iso(moment.Day),
    };

    internal static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static string PriorityName(int? rfc) => Priority.Level(rfc) switch
    {
        Priority.High => "high",
        Priority.Medium => "medium",
        Priority.Low => "low",
        _ => "none",
    };

    internal static string StatusName(string? status) => status?.ToUpperInvariant() switch
    {
        TodoStatus.Completed => "completed",
        TodoStatus.Cancelled => "cancelled",
        TodoStatus.InProcess => "in-process",
        _ => "open",
    };
}
