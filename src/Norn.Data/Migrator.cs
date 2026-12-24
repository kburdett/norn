using System.Globalization;
using Microsoft.Data.Sqlite;
using Norn.Core.Ics;

namespace Norn.Data;

/// <summary>
/// Brings a database up to the latest schema: runs the <see cref="Migrations"/> it hasn't had, each
/// in a transaction, and fills in new columns from the tasks' text.
/// </summary>
internal static class Migrator
{
    /// <returns>The version it started from, or null if there was nothing to do.</returns>
    public static int? Run(SqliteConnection connection)
    {
        using SqliteCommand versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version";
        int version = Convert.ToInt32(versionCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version > Migrations.All.Count)
        {
            throw new InvalidOperationException(
                $"The database is from a newer version of Norn (schema {version}; this version knows up to {Migrations.All.Count}).");
        }

        for (int next = version + 1; next <= Migrations.All.Count; next++)
        {
            using SqliteTransaction transaction = connection.BeginTransaction();
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            // PRAGMA can't take a parameter; the value is an integer we control.
            command.CommandText = Migrations.All[next - 1] + $"\nPRAGMA user_version = {next.ToString(CultureInfo.InvariantCulture)};";
            command.ExecuteNonQuery();
            if (next == Migrations.CompletedEarly) BackfillCompletedEarly(connection, transaction);
            if (next == Migrations.Location) BackfillLocation(connection, transaction);
            if (next == Migrations.Alarms) BackfillAlarms(connection, transaction);
            if (next == Migrations.Dates) BackfillDates(connection, transaction);
            transaction.Commit();
        }
        return version < Migrations.All.Count ? version : null;
    }

    /// <summary>Fills in the alarms table for tasks stored before migration 7.</summary>
    private static void BackfillAlarms(SqliteConnection connection, SqliteTransaction transaction)
    {
        using PimStore.TaskWriter writer = new(connection, transaction);
        // Only items with a VALARM can have one: no need to parse the rest.
        foreach ((long itemId, TaskFields task) in ParseStored(connection, transaction, "i.raw_ics LIKE '%BEGIN:VALARM%'"))
            if (task.Alarms.Count > 0) writer.WriteAlarms(itemId, task.Alarms);
    }

    /// <summary>
    /// Works out the dates Norn couldn't read before migration 9: a due date given as a DURATION,
    /// and times in a zone only the item defines.
    /// </summary>
    private static void BackfillDates(SqliteConnection connection, SqliteTransaction transaction)
    {
        List<(long Id, TaskFields Task)> found = ParseStored(connection, transaction, """
            (t.due IS NULL AND i.raw_ics LIKE '%DURATION%')
            OR (t.due_tzid IS NOT NULL AND t.due_utc IS NULL) OR (t.dtstart_tzid IS NOT NULL AND t.dtstart_utc IS NULL)
            """);

        using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE tasks SET due = $due, due_tzid = $dueTz, due_utc = $dueUtc, dtstart_utc = $startUtc WHERE item_id = $id";
        SqliteParameter id = update.Parameters.Add("$id", SqliteType.Integer);
        SqliteParameter due = update.Parameters.Add("$due", SqliteType.Text);
        SqliteParameter dueTz = update.Parameters.Add("$dueTz", SqliteType.Text);
        SqliteParameter dueUtc = update.Parameters.Add("$dueUtc", SqliteType.Text);
        SqliteParameter startUtc = update.Parameters.Add("$startUtc", SqliteType.Text);
        foreach ((long itemId, TaskFields task) in found)
        {
            id.Value = itemId;
            due.Value = (object?)task.Due?.Value ?? DBNull.Value;
            dueTz.Value = (object?)task.Due?.TzId ?? DBNull.Value;
            dueUtc.Value = (object?)task.Due?.Utc ?? DBNull.Value;
            startUtc.Value = (object?)task.Start?.Utc ?? DBNull.Value;
            update.ExecuteNonQuery();
        }
    }

    /// <summary>Fills in the location columns for tasks stored before migration 6.</summary>
    private static void BackfillLocation(SqliteConnection connection, SqliteTransaction transaction)
    {
        // Only items that mention GEO or LOCATION can have either: no need to parse the rest.
        List<(long Id, TaskFields Task)> found = ParseStored(connection, transaction, "i.raw_ics LIKE '%GEO%' OR i.raw_ics LIKE '%LOCATION%'");

        using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE tasks SET geo_lat = $lat, geo_lon = $lon, location = $location WHERE item_id = $id";
        SqliteParameter id = update.Parameters.Add("$id", SqliteType.Integer);
        SqliteParameter lat = update.Parameters.Add("$lat", SqliteType.Real);
        SqliteParameter lon = update.Parameters.Add("$lon", SqliteType.Real);
        SqliteParameter location = update.Parameters.Add("$location", SqliteType.Text);
        foreach ((long itemId, TaskFields task) in found.Where(f => f.Task.Geo is not null || f.Task.Location is not null))
        {
            id.Value = itemId;
            lat.Value = (object?)task.Geo?.Latitude ?? DBNull.Value;
            lon.Value = (object?)task.Geo?.Longitude ?? DBNull.Value;
            location.Value = (object?)task.Location ?? DBNull.Value;
            update.ExecuteNonQuery();
        }
    }

    /// <summary>Flags completed repeating tasks stored before migration 4 (only those can be flagged).</summary>
    private static void BackfillCompletedEarly(SqliteConnection connection, SqliteTransaction transaction)
    {
        List<(long Id, TaskFields Task)> found = ParseStored(connection, transaction, "t.status = 'COMPLETED' AND t.rrule IS NOT NULL");

        using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE tasks SET completed_early = 1 WHERE item_id = $id";
        SqliteParameter id = update.Parameters.Add("$id", SqliteType.Integer);
        foreach ((long itemId, _) in found.Where(f => f.Task.SeriesCompletedEarly))
        {
            id.Value = itemId;
            update.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Parses the stored tasks a migration has new columns for. One that can't be read now (it could
    /// when it was stored) is left out, so its new columns stay empty.
    /// </summary>
    /// <param name="where">Which tasks, as SQL over items (i) and tasks (t); always a constant.</param>
    private static List<(long Id, TaskFields Task)> ParseStored(SqliteConnection connection, SqliteTransaction transaction, string where)
    {
        using SqliteCommand select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = $"SELECT i.id, i.raw_ics FROM items i JOIN tasks t ON t.item_id = i.id WHERE {where}";
        using SqliteDataReader reader = select.ExecuteReader();
        List<(long, TaskFields)> found = new();
        while (reader.Read())
        {
            try
            {
                if (IcsItemParser.Parse(reader.GetString(1)).Task is { } task) found.Add((reader.GetInt64(0), task));
            }
            catch (FormatException)
            {
                // Left out, as described above.
            }
        }
        return found;
    }
}
