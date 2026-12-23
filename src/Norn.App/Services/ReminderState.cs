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

    private string _file = "";

    public static ReminderState Load(string file)
    {
        (ReminderState state, string? problem) = JsonFile.Load(file, ReminderStateJson.Default.ReminderState);
        if (problem is not null) AppLog.For("Norn.Reminders").FileUnreadable(Path.GetFileName(file), problem);
        state._file = file;
        return state;
    }

    private Task _saving = Task.CompletedTask;

    /// <summary>
    /// Saves the state as it is now, on the thread pool. Saves are written one after another in the
    /// order asked for, so the file ends up with the latest. Called from the UI thread, like
    /// everything that changes the state.
    /// </summary>
    public Task SaveAsync()
    {
        string json = JsonSerializer.Serialize(this, ReminderStateJson.Default.ReminderState);
        return _saving = _saving.ContinueWith(_ => Write(_file, json), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>When every save asked for so far has been written.</summary>
    public Task WhenSavedAsync() => _saving;

    /// <summary>If it fails (logged), the worst case is a reminder showing twice after a restart.</summary>
    private static void Write(string file, string json) => JsonFile.Save(file, json, AppLog.For("Norn.Reminders"));
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ReminderState))]
internal sealed partial class ReminderStateJson : JsonSerializerContext;
