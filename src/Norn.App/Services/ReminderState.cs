using System.Text.Json;
using System.Text.Json.Serialization;

namespace Norn.App.Services;

/// <summary>A snoozed reminder: shown again at <see cref="UntilUtc"/>, if the task is still open.</summary>
public sealed class SnoozedReminder
{
    public string Uid { get; set; } = "";

    public DateTimeOffset UntilUtc { get; set; }
}

/// <summary>
/// Reminder bookkeeping, kept only in Norn (decided Dec 2, 2026: dismissing or snoozing never
/// edits the task): when reminders were last checked, so each fires once and those missed while
/// Norn was closed show on start; and the snoozes. A JSON file next to the database.
/// </summary>
public sealed class ReminderState
{
    /// <summary>Reminders up to this time have been shown; null on first run (nothing old is shown).</summary>
    public DateTimeOffset? CheckedUntilUtc { get; set; }

    public List<SnoozedReminder> Snoozes { get; set; } = [];

    /// <summary>Set by <see cref="Load"/>.</summary>
    private JsonFileSaver? _file;

    public static ReminderState Load(string file)
    {
        (ReminderState state, string? problem) = JsonFile.Load(file, ReminderStateJson.Default.ReminderState);
        if (problem is not null) AppLog.For("Norn.Reminders").FileUnreadable(Path.GetFileName(file), problem);
        state._file = new JsonFileSaver(file, "Norn.Reminders");
        return state;
    }

    /// <summary>
    /// Saves the state as it is now, without waiting for the disk. If that fails (logged), the
    /// worst case is a reminder showing twice after a restart.
    /// </summary>
    public Task SaveAsync() => _file?.SaveAsync(JsonSerializer.Serialize(this, ReminderStateJson.Default.ReminderState)) ?? Task.CompletedTask;

    /// <summary>When every save asked for so far has been written.</summary>
    public Task WhenSavedAsync() => _file?.WhenSavedAsync() ?? Task.CompletedTask;
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ReminderState))]
internal sealed partial class ReminderStateJson : JsonSerializerContext;
