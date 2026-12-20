using Microsoft.Data.Sqlite;
using Norn.Core.Tasks;

namespace Norn.Data;

/// <summary>A reminder of an open task, with what's needed to work out when it fires and to show it.</summary>
public sealed record ReminderSource(
    long ItemId, string Uid, string? Summary, string ListName,
    string? Due, string? DueUtc, string? Start, string? StartUtc, TaskAlarm Alarm)
{
    /// <summary>When it fires in <paramref name="zone"/>; null if it can't (no date to be relative to).</summary>
    public DateTimeOffset? FireAt(TimeZoneInfo zone) => Reminders.TriggerAt(Alarm, Due, DueUtc, Start, StartUtc, zone);
}

public sealed partial class PimStore
{
    /// <summary>
    /// The reminders of every open task (design: "Reminders"). Completed and cancelled tasks don't
    /// remind; nor do tasks that couldn't be read or are deleted locally.
    /// </summary>
    public IReadOnlyList<ReminderSource> GetReminders()
    {
        using SqliteCommand command = Command("""
            SELECT i.id, i.uid, t.summary, COALESCE(c.display_name, c.href), t.due, t.due_utc, t.dtstart, t.dtstart_utc,
                   a.related, a.offset_seconds, a.absolute_utc, a.action
            FROM alarms a
            JOIN items i ON i.id = a.item_id
            JOIN tasks t ON t.item_id = i.id
            JOIN collections c ON c.id = i.collection_id
            WHERE COALESCE(t.status, '') NOT IN ('COMPLETED', 'CANCELLED') AND i.local_state <> 'deleted' AND i.uid IS NOT NULL
            ORDER BY i.id, a.position
            """);
        using SqliteDataReader reader = command.ExecuteReader();
        List<ReminderSource> reminders = new();
        while (reader.Read())
        {
            TaskAlarm alarm = new(
                NullableString(reader, 8), reader.IsDBNull(9) ? null : reader.GetInt64(9), NullableString(reader, 10), reader.GetString(11));
            reminders.Add(new ReminderSource(
                reader.GetInt64(0), reader.GetString(1), NullableString(reader, 2), reader.GetString(3),
                NullableString(reader, 4), NullableString(reader, 5), NullableString(reader, 6), NullableString(reader, 7), alarm));
        }
        return reminders;
    }

    /// <summary>
    /// The UIDs of open tasks (not completed, cancelled or deleted): a reminder notification for
    /// any other task is out of date and is taken away.
    /// </summary>
    public IReadOnlySet<string> GetOpenTaskUids()
    {
        using SqliteCommand command = Command("""
            SELECT i.uid
            FROM items i
            JOIN tasks t ON t.item_id = i.id
            WHERE COALESCE(t.status, '') NOT IN ('COMPLETED', 'CANCELLED') AND i.local_state <> 'deleted' AND i.uid IS NOT NULL
            """);
        using SqliteDataReader reader = command.ExecuteReader();
        HashSet<string> uids = new(StringComparer.Ordinal);
        while (reader.Read()) uids.Add(reader.GetString(0));
        return uids;
    }
}
