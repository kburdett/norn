using Microsoft.Data.Sqlite;
using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Data;

public sealed partial class PimStore
{
    /// <summary>
    /// Writes the columns and reminders that Norn takes from tasks' text. SQLite compiles each of
    /// its statements once, however many tasks it writes, and compiling is most of the work: use
    /// one writer for many tasks.
    /// </summary>
    internal sealed class TaskWriter(SqliteConnection connection, SqliteTransaction transaction) : IDisposable
    {
        private readonly SqliteCommand _deleteTask = Command(connection, transaction, "DELETE FROM tasks WHERE item_id = $id");

        // An upsert, not INSERT OR REPLACE: REPLACE deletes without firing DELETE triggers, which
        // would leave stale entries in the full-text index (tasks_fts).
        private readonly SqliteCommand _upsertTask = Command(connection, transaction, """
            INSERT INTO tasks (item_id, summary, description, status, priority,
                due, due_tzid, due_utc, dtstart, dtstart_tzid, dtstart_utc,
                completed_utc, percent_complete, parent_uid, rrule, categories, sort_order, completed_early,
                geo_lat, geo_lon, location)
            VALUES ($id, $summary, $description, $status, $priority,
                $due, $dueTz, $dueUtc, $start, $startTz, $startUtc,
                $completed, $percent, $parent, $rrule, $categories, $sort, $early,
                $lat, $lon, $location)
            ON CONFLICT (item_id) DO UPDATE SET
                summary = excluded.summary, description = excluded.description, status = excluded.status,
                priority = excluded.priority, due = excluded.due, due_tzid = excluded.due_tzid, due_utc = excluded.due_utc,
                dtstart = excluded.dtstart, dtstart_tzid = excluded.dtstart_tzid, dtstart_utc = excluded.dtstart_utc,
                completed_utc = excluded.completed_utc, percent_complete = excluded.percent_complete,
                parent_uid = excluded.parent_uid, rrule = excluded.rrule, categories = excluded.categories,
                sort_order = excluded.sort_order, completed_early = excluded.completed_early,
                geo_lat = excluded.geo_lat, geo_lon = excluded.geo_lon, location = excluded.location
            """);

        private readonly SqliteCommand _deleteAlarms = Command(connection, transaction, "DELETE FROM alarms WHERE item_id = $id");

        private readonly SqliteCommand _insertAlarm = Command(connection, transaction, """
            INSERT INTO alarms (item_id, position, related, offset_seconds, absolute_utc, action)
            VALUES ($id, $position, $related, $offset, $absolute, $action)
            """);

        /// <summary>Stores an item's task, or that it has none.</summary>
        public void Write(long itemId, TaskFields? task)
        {
            WriteAlarms(itemId, task?.Alarms ?? []);
            if (task is null)
            {
                Run(_deleteTask, ("$id", itemId));
                return;
            }
            Run(_upsertTask,
                ("$id", itemId), ("$summary", task.Summary), ("$description", task.Description),
                ("$status", task.Status), ("$priority", task.Priority),
                ("$due", task.Due?.Value), ("$dueTz", task.Due?.TzId), ("$dueUtc", task.Due?.Utc),
                ("$start", task.Start?.Value), ("$startTz", task.Start?.TzId), ("$startUtc", task.Start?.Utc),
                ("$completed", task.CompletedUtc), ("$percent", task.PercentComplete), ("$parent", task.ParentUid),
                ("$rrule", task.RecurrenceRule),
                ("$categories", task.Categories.Count == 0 ? null : string.Join('\n', task.Categories)),
                ("$sort", task.SortOrder), ("$early", task.SeriesCompletedEarly ? 1 : 0),
                ("$lat", task.Geo?.Latitude), ("$lon", task.Geo?.Longitude), ("$location", task.Location));
        }

        /// <summary>Replaces an item's stored reminders.</summary>
        public void WriteAlarms(long itemId, IReadOnlyList<TaskAlarm> alarms)
        {
            Run(_deleteAlarms, ("$id", itemId));
            for (int i = 0; i < alarms.Count; i++)
            {
                Run(_insertAlarm, ("$id", itemId), ("$position", i), ("$related", alarms[i].Related),
                    ("$offset", alarms[i].OffsetSeconds), ("$absolute", alarms[i].AbsoluteUtc), ("$action", alarms[i].Action));
            }
        }

        public void Dispose()
        {
            _deleteTask.Dispose();
            _upsertTask.Dispose();
            _deleteAlarms.Dispose();
            _insertAlarm.Dispose();
        }

        private static void Run(SqliteCommand command, params ReadOnlySpan<(string Name, object? Value)> parameters)
        {
            SetParameters(command, parameters);
            command.ExecuteNonQuery();
        }

        private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, string sql)
        {
            SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            return command;
        }
    }
}
