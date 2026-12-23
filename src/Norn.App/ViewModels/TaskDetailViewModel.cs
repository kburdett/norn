using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.App.Services;
using Norn.Core.Ics;
using Norn.Core.Tasks;
using Norn.Data;

namespace Norn.App.ViewModels;

/// <summary>A change to one field: the edit to apply to the task's text.</summary>
public delegate Task SaveField(long itemId, Func<string, DateTimeOffset, string> edit);

/// <summary>
/// The detail pane for one task (design: "Detail pane"). Each field saves when it's committed
/// (focus leaves it, or Enter), and only if it changed: the edit is applied to the task's current
/// text, so it never overwrites other fields.
/// </summary>
public sealed partial class TaskDetailViewModel : ObservableObject
{
    private readonly SaveField _save;
    private readonly string _timeZone;
    private readonly CultureInfo _culture;
    private readonly TimeProvider _clock;
    private string _title;
    private string _description;
    private string _categories;
    private int _priorityLevel;
    private TaskDate? _due;
    private TaskDate? _start;

    public TaskDetailViewModel(TaskDetail detail, SaveField save, string localTimeZone, CultureInfo culture, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(detail);
        _save = save;
        _timeZone = localTimeZone;
        _culture = culture;
        _clock = clock;
        ItemId = detail.ItemId;
        IsEditable = detail.IsEditable;
        ListName = detail.ListName;
        ReadOnlyReason = detail.IsReadOnly ? $"“{detail.ListName}” is read-only, so this task can't be changed."
            : detail.ParseError is not null ? $"Norn couldn't read this task: {detail.ParseError}"
            : "";

        TaskFields? task = detail.Task;
        _title = task?.Summary ?? "";
        _description = (task?.Description ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
        _categories = task is null ? "" : string.Join(", ", task.Categories);
        _priorityLevel = Priority.Level(task?.Priority);
        _due = ToTaskDate(task?.Due);
        _start = ToTaskDate(task?.Start);

        Title = _title;
        Description = _description;
        IsEditingNotes = string.IsNullOrWhiteSpace(_description);
        Categories = _categories;
        PriorityLevel = _priorityLevel;
        (DueDate, DueTime) = ToPickers(_due);
        (StartDate, StartTime) = ToPickers(_start);
        RepeatText = RecurrenceText.Describe(task?.RecurrenceRule, culture);
        Geo = task?.Geo;
        PlaceName = task?.Location ?? "";
        Reminders = task?.Alarms ?? [];
    }

    // ---- Reminders (design: "Reminders") ----

    /// <summary>The task's reminders Norn shows (alarms it doesn't manage, such as email, aren't listed and aren't touched).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemindersText))]
    public partial IReadOnlyList<TaskAlarm> Reminders { get; private set; }

    /// <summary>"None", "15 minutes before due", or "15 minutes before due and 1 more": the row's label.</summary>
    public string RemindersText => ReminderText.Summary(Reminders, TimeZoneInfo.Local, Today, _culture);

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);

    /// <summary>One reminder in words; a relative one says when its date is missing, since it can't fire then.</summary>
    public string DescribeReminder(TaskAlarm reminder)
    {
        ArgumentNullException.ThrowIfNull(reminder);
        string text = ReminderText.Describe(reminder, TimeZoneInfo.Local, Today, _culture);
        return reminder.Related switch
        {
            "END" when _due is null => text + " (no due date)",
            "START" when _start is null => text + " (no start date)",
            _ => text,
        };
    }

    /// <summary>What the quick choices are relative to: the due date, else the start date; null if the task has neither.</summary>
    public string? PresetAnchor => _due is not null ? "END" : _start is not null ? "START" : null;

    /// <summary>The quick choices not already set ("At due time", "15 minutes before due", …); none without a date.</summary>
    public IReadOnlyList<TaskAlarm> Presets => PresetAnchor is { } anchor
        ? ReminderText.PresetOffsets.Select(o => new TaskAlarm(anchor, o, null, "DISPLAY")).Where(p => !Reminders.Contains(p)).ToList()
        : [];

    public Task AddReminderAsync(TaskAlarm reminder) =>
        Reminders.Contains(reminder) ? Task.CompletedTask : SetRemindersAsync(Reminders.Append(reminder).ToList());

    /// <summary>A reminder at a set time: <paramref name="day"/> and <paramref name="time"/> on this computer's clock.</summary>
    public Task AddReminderAtAsync(DateOnly day, TimeOnly time)
    {
        DateTime wall = day.ToDateTime(time);
        if (TimeZoneInfo.Local.IsInvalidTime(wall)) wall = wall.AddHours(1); // skipped by a daylight saving change
        DateTime utc = TimeZoneInfo.ConvertTimeToUtc(wall, TimeZoneInfo.Local);
        return AddReminderAsync(new TaskAlarm(null, null, utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), "DISPLAY"));
    }

    public Task RemoveReminderAsync(TaskAlarm reminder)
    {
        List<TaskAlarm> list = Reminders.ToList();
        return list.Remove(reminder) ? SetRemindersAsync(list) : Task.CompletedTask;
    }

    private async Task SetRemindersAsync(IReadOnlyList<TaskAlarm> reminders)
    {
        Reminders = reminders;
        await _save(ItemId, (raw, now) => TaskEdits.SetReminders(raw, reminders, now));
    }

    // ---- Location (design: "Location") ----

    /// <summary>The task's coordinates (GEO).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocationText), nameof(MapLink), nameof(HasMapLink), nameof(HasGeo))]
    public partial GeoPoint? Geo { get; set; }

    /// <summary>A place name or address (LOCATION) another app wrote; shown, not edited.</summary>
    public string PlaceName { get; }

    public bool HasPlaceName => PlaceName.Length > 0;

    public bool HasGeo => Geo is not null;

    /// <summary>"38.897684, -77.036574", the place name if there are no coordinates, or "None".</summary>
    public string LocationText => Geo?.ToString() ?? (HasPlaceName ? PlaceName : "None");

    /// <summary>Opens the location in the chosen map: the coordinates, or else a search for the place name.</summary>
    public Uri? MapLink => Geo is { } geo ? MapLinks.Point(geo, Maps) : HasPlaceName ? MapLinks.Search(PlaceName, Maps) : null;

    public bool HasMapLink => MapLink is not null;

    /// <summary>"Open in OpenStreetMap": the map button's tooltip and name.</summary>
    public string MapLinkTip { get; } = "Open in " + MapLinks.Name(Maps);

    private static MapProvider Maps => AppSettings.Current.MapProvider;

    /// <summary>What the location box would save, as it's typed: the coordinates, or why it can't be read.</summary>
    public static (GeoPoint? Point, string Message) ReadLocation(string text)
    {
        if (GeoInput.TryParse(text, out GeoPoint? point, out GeoInputProblem problem)) return (point, point!.ToString());
        return (null, problem switch
        {
            GeoInputProblem.Empty => "Paste coordinates or a link from a map.",
            GeoInputProblem.ShortLink => "Short links need Google to read them. Open it in a browser and copy the full link instead.",
            _ => "Couldn't find coordinates in that. Try “38.8977, -77.0365” or a link from Google Maps or OpenStreetMap.",
        });
    }

    /// <summary>Saves the pasted location; false (nothing saved) if no coordinates could be read from it.</summary>
    public async Task<bool> CommitLocationAsync(string text)
    {
        if (ReadLocation(text).Point is not { } point) return false;
        await SetGeoAsync(point);
        return true;
    }

    public Task RemoveLocationAsync() => SetGeoAsync(null);

    private async Task SetGeoAsync(GeoPoint? point)
    {
        // Compared as saved (six decimals), so pasting the same place again changes nothing.
        static GeoPoint? Rounded(GeoPoint? p) => p is null ? null : new GeoPoint(Math.Round(p.Latitude, 6), Math.Round(p.Longitude, 6));
        GeoPoint? value = Rounded(point);
        if (value == Rounded(Geo)) return;
        Geo = value;
        await _save(ItemId, (raw, now) => TaskEdits.SetGeo(raw, value, now));
    }

    public long ItemId { get; }

    /// <summary>The task's text the pane shows (kept current by the pane's own saves), so a sync that changed it can be noticed.</summary>
    public string SourceIcs { get; set; } = "";

    // ---- Categories (picker) ----

    /// <summary>"Errands, Household", or "None": the category row's label.</summary>
    public string CategoriesText => string.IsNullOrWhiteSpace(Categories) ? "None" : Categories;

    /// <summary>The task's categories, one per entry.</summary>
    public IReadOnlyList<string> CategoryList =>
        Categories.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Saves the categories chosen in the picker (in the order given).</summary>
    public Task CommitCategoryListAsync(IEnumerable<string> categories) => CommitCategoriesAsync(string.Join(", ", categories));

    // ---- List (move) ----

    /// <summary>The lists this task can move to: its account's writable lists (and its own).</summary>
    public IReadOnlyList<TaskListViewModel> MoveTargets { get; private set; } = [];

    /// <summary>The task's list, as an index into <see cref="MoveTargets"/>.</summary>
    public int ListIndex { get; private set; } = -1;

    /// <summary>More than one list to choose from.</summary>
    public bool CanMove => IsEditable && MoveTargets.Count > 1;

    public void SetMoveTargets(IReadOnlyList<TaskListViewModel> lists, long currentListId)
    {
        ArgumentNullException.ThrowIfNull(lists);
        MoveTargets = lists;
        ListIndex = lists.ToList().FindIndex(l => l.Id == currentListId);
    }

    // ---- Conflicts (design: "Conflicts") ----

    /// <summary>A merge used the server's values for fields changed here too; the local ones are kept.</summary>
    public bool HasConflictCopy { get; private set; }

    /// <summary>One line per field: "Title: yours “Pay the bill today” · server “Pay water bill”".</summary>
    public string ConflictCopyText { get; private set; } = "";

    /// <summary>A conflict that couldn't be merged; the task can't be edited until it's resolved.</summary>
    public bool HasBlockedConflict { get; private set; }

    public string BlockedTitle { get; private set; } = "";

    public string BlockedMessage { get; private set; } = "";

    /// <summary>The button that pushes the local change anyway ("Restore mine", "Delete anyway", …).</summary>
    public string KeepMineLabel { get; private set; } = "Keep mine";

    /// <summary>The button that takes the server's version ("Let it go", "Keep the server's", …).</summary>
    public string UseServerLabel { get; private set; } = "Use the server's";

    /// <summary>A move can only be finished, not undone from here.</summary>
    public bool CanUseServer { get; private set; } = true;

    /// <summary>Fills in the conflict section from the store's records for this task.</summary>
    public void SetConflicts(ConflictCopy? copy, ConflictVersions? blocked, string currentIcs, CultureInfo culture)
    {
        if (copy is not null)
        {
            HasConflictCopy = true;
            ConflictCopyText = string.Join("\n", copy.Fields.Select(field =>
                $"{field}: yours “{TaskMerge.DescribeField(copy.LocalIcs, field, culture)}” · server “{TaskMerge.DescribeField(currentIcs, field, culture)}”"));
        }

        if (blocked is null) return;
        HasBlockedConflict = true;
        bool gone = blocked.ServerIcs is null;
        (BlockedTitle, BlockedMessage, KeepMineLabel, UseServerLabel, CanUseServer) = (blocked.Operation, gone) switch
        {
            ("create" or "update", true) => ("Deleted on the server",
                "You changed this task here, but it was deleted on the server (by another app or device).", "Restore mine", "Let it go", true),
            ("create", false) => ("Already on the server",
                "A task with the same ID already exists on the server.", "Replace it with mine", "Use the server's", true),
            ("delete", _) => ("Changed on the server",
                "You deleted this task, but it was changed on the server.", "Delete anyway", "Keep the server's", true),
            ("move", _) => ("Changed in its old list",
                "This task was changed in its old list after you moved it. Finishing the move replaces that version.", "Finish the move", "", false),
            _ => ("Changed here and on the server",
                "Norn couldn't merge the two versions.", "Keep mine", "Use the server's", true),
        };
    }

    public bool IsEditable { get; }

    /// <summary>Why the pane is read-only; empty when it isn't.</summary>
    public string ReadOnlyReason { get; }

    public bool HasReadOnlyReason => ReadOnlyReason.Length > 0;

    public string ListName { get; }

    /// <summary>"Every week on Mon"; empty for a one-off task.</summary>
    public string RepeatText { get; }

    public bool HasRepeat => RepeatText.Length > 0;

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial string Description { get; set; }

    /// <summary>Comma-separated, as typed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CategoriesText), nameof(CategoryList))]
    public partial string Categories { get; set; }

    /// <summary>1 none, 2 low, 3 medium, 4 high (see <see cref="Priority"/>).</summary>
    [ObservableProperty]
    public partial int PriorityLevel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDueDate), nameof(DueText))]
    public partial DateTimeOffset? DueDate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDueTime), nameof(DueText))]
    public partial TimeSpan? DueTime { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStartDate), nameof(StartText))]
    public partial DateTimeOffset? StartDate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStartTime), nameof(StartText))]
    public partial TimeSpan? StartTime { get; set; }

    /// <summary>"Fri, Dec 4, 5:00 PM", or "None": the compact date button's label.</summary>
    public string DueText => DateLabel(DueDate, DueTime);

    public string StartText => DateLabel(StartDate, StartTime);

    private string DateLabel(DateTimeOffset? date, TimeSpan? time)
    {
        if (date is not { } d) return "None";
        string day = d.Date.Year == Today.Year ? d.ToString("ddd, MMM d", _culture) : d.ToString("ddd, MMM d, yyyy", _culture);
        return time is { } t ? $"{day}, {TimeOnly.FromTimeSpan(t).ToString("t", _culture)}" : day;
    }

    public bool HasDueDate => DueDate is not null;

    public bool HasStartDate => StartDate is not null;

    public bool HasDueTime => DueTime is not null;

    public bool HasStartTime => StartTime is not null;

    /// <summary>Why the last change couldn't be saved (e.g. start after due); empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string Problem { get; set; } = "";

    public bool HasProblem => Problem.Length > 0;

    public async Task CommitTitleAsync(string text)
    {
        string title = text.Trim();
        if (title.Length == 0)
        {
            Title = _title; // a task needs a title: put the old one back
            return;
        }
        if (title == _title) return;
        _title = title;
        await _save(ItemId, (raw, now) => TaskEdits.Rename(raw, title, now));
    }

    /// <summary>
    /// The notes box is showing (raw text, for editing) rather than the formatted notes. Empty
    /// notes start in the box, so there's somewhere to type.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartEditingNotes))]
    public partial bool IsEditingNotes { get; set; }

    /// <summary>The pencil shows: the notes are formatted and can be edited.</summary>
    public bool CanStartEditingNotes => IsEditable && !IsEditingNotes;

    /// <summary>The notes, formatted (Markdown and links), for when they aren't being edited.</summary>
    public IReadOnlyList<NoteBlock> NoteBlocks => Notes.Parse(Description, Maps);

    /// <param name="keepEditing">Save, but leave the box open (focus went to another window, not elsewhere in Norn).</param>
    public async Task CommitDescriptionAsync(string text, bool keepEditing = false)
    {
        // WinUI's TextBox separates lines with \r; notes are stored with \n.
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        IsEditingNotes = keepEditing || string.IsNullOrWhiteSpace(text);
        Description = text;
        OnPropertyChanged(nameof(NoteBlocks));
        if (text == _description) return;
        _description = text;
        await _save(ItemId, (raw, now) => TaskEdits.SetDescription(raw, text, now));
    }

    public async Task CommitCategoriesAsync(string text)
    {
        List<string> list = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string normalized = string.Join(", ", list);
        Categories = normalized;
        if (normalized == _categories) return;
        _categories = normalized;
        await _save(ItemId, (raw, now) => TaskEdits.SetCategories(raw, list, now));
    }

    public async Task CommitPriorityAsync(int level)
    {
        if (_applying) return;
        // Only a change of level is saved, so a PRIORITY:2 from another app isn't rewritten as 1.
        if (level is < Priority.None or > Priority.High || level == _priorityLevel) return;
        _priorityLevel = level;
        PriorityLevel = level;
        int? priority = Priority.ToRfc(level);
        await _save(ItemId, (raw, now) => TaskEdits.SetPriority(raw, priority, now));
    }

    /// <summary>
    /// Set while this class updates the picker properties itself: the pickers raise change
    /// events when their bound value changes, and those aren't the user picking anything.
    /// </summary>
    private bool _applying;

    private void Apply(Action update)
    {
        _applying = true;
        try
        {
            update();
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>
    /// The user picked a due day. A null from the calendar is ignored: picking a new day first
    /// deselects the old one, and that isn't a request to clear it (<see cref="ClearDueAsync"/> is).
    /// </summary>
    public Task PickDueDateAsync(DateTimeOffset? date) =>
        _applying || date is null ? Task.CompletedTask : CommitDueAsync(date, DueTime);

    /// <summary>"No date": removes the due date (and its time).</summary>
    public Task ClearDueAsync() => CommitDueAsync(null, null);

    /// <summary>"No date": removes the start date (and its time).</summary>
    public Task ClearStartAsync() => CommitStartAsync(null, null);

    /// <summary>The user picked a due time (null: no time, just the day).</summary>
    public Task PickDueTimeAsync(TimeSpan? time) =>
        _applying || DueDate is null ? Task.CompletedTask : CommitDueAsync(DueDate, time);

    public Task PickStartDateAsync(DateTimeOffset? date) =>
        _applying || date is null ? Task.CompletedTask : CommitStartAsync(date, StartTime);

    public Task PickStartTimeAsync(TimeSpan? time) =>
        _applying || StartDate is null ? Task.CompletedTask : CommitStartAsync(StartDate, time);

    private async Task CommitDueAsync(DateTimeOffset? date, TimeSpan? time)
    {
        TaskDate? due = FromPickers(date, time);
        if (due != _due && StartsAfter(_start, due))
        {
            Problem = "The due date can't be before the start date.";
            due = _due;
        }
        else if (due != _due)
        {
            Problem = "";
        }
        Apply(() => (DueDate, DueTime) = ToPickers(due));
        if (due == _due) return;
        _due = due;
        await _save(ItemId, (raw, now) => TaskEdits.SetDue(raw, due, _timeZone, now));
    }

    private async Task CommitStartAsync(DateTimeOffset? date, TimeSpan? time)
    {
        TaskDate? start = FromPickers(date, time);
        if (start != _start && StartsAfter(start, _due))
        {
            Problem = "The start date can't be after the due date.";
            start = _start;
        }
        else if (start != _start)
        {
            Problem = "";
        }
        Apply(() => (StartDate, StartTime) = ToPickers(start));
        if (start == _start) return;
        _start = start;
        await _save(ItemId, (raw, now) => TaskEdits.SetStart(raw, start, _timeZone, now));
    }

    /// <summary>Start after due: compared by day, and by time too when both have one.</summary>
    internal static bool StartsAfter(TaskDate? start, TaskDate? due)
    {
        if (start is null || due is null) return false;
        if (start.Day != due.Day) return start.Day > due.Day;
        return start.Time is { } s && due.Time is { } d && s > d;
    }

    private static TaskDate? FromPickers(DateTimeOffset? date, TimeSpan? time) =>
        date is { } d ? new TaskDate(DateOnly.FromDateTime(d.Date), time is { } t ? TimeOnly.FromTimeSpan(t) : null) : null;

    private static (DateTimeOffset?, TimeSpan?) ToPickers(TaskDate? value) =>
        value is null ? (null, null)
            : (new DateTimeOffset(value.Day.ToDateTime(TimeOnly.MinValue)), value.Time?.ToTimeSpan());

    /// <summary>The date as written: its wall-clock day and time (in its own zone, or floating).</summary>
    private static TaskDate? ToTaskDate(IcsDateValue? value)
    {
        if (value is null || value.Value.Length < 10) return null;
        if (!DateOnly.TryParseExact(value.Value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day)) return null;
        if (value.IsDateOnly) return new TaskDate(day);
        if (value.Value.Length < 16 || !TimeOnly.TryParseExact(value.Value[11..16], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly time))
            return new TaskDate(day);

        // A UTC time ("...Z") is shown in local time.
        if (value.Value.EndsWith('Z') && DateTimeOffset.TryParse(value.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset utc))
        {
            DateTimeOffset local = utc.ToLocalTime();
            return new TaskDate(DateOnly.FromDateTime(local.DateTime), new TimeOnly(local.Hour, local.Minute));
        }
        return new TaskDate(day, time);
    }
}
