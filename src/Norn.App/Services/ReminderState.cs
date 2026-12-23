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

    private static string FilePath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(AppPaths.Database)) ?? ".", "reminders.json");

    public static ReminderState Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize(File.ReadAllText(FilePath), ReminderStateJson.Default.ReminderState) ?? new ReminderState()
                : new ReminderState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.For("Norn.Reminders").FileUnreadable("reminders.json", ex.Message);
            return new ReminderState();
        }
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
        return _saving = _saving.ContinueWith(_ => Write(json), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>When every save asked for so far has been written.</summary>
    public Task WhenSavedAsync() => _saving;

    /// <summary>Written through a temporary file, so a crash never leaves half a file.</summary>
    private static void Write(string json)
    {
        try
        {
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Worst case a reminder shows twice after a restart.
            AppLog.For("Norn.Reminders").FileNotSaved("reminders.json", ex.Message);
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ReminderState))]
internal sealed partial class ReminderStateJson : JsonSerializerContext;
