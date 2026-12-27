using System.Globalization;
using Microsoft.Data.Sqlite;
using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.Data;

/// <summary>An account as stored.</summary>
public sealed record StoredAccount(long Id, string DisplayName, Uri ServerUrl, string UserName)
{
    /// <summary>Where the password is kept in the <see cref="ICredentialStore"/>; never the password itself.</summary>
    public string? CredentialReference { get; init; }
}

/// <summary>A CalDAV collection (task list or calendar) as stored, with the sync state Norn last reached.</summary>
public sealed record StoredCalendar(
    long Id,
    long AccountId,
    string Href,
    string? DisplayName,
    string? Color,
    bool SupportsTasks,
    bool SupportsEvents,
    bool IsReadOnly,
    string? SyncToken,
    string? CTag,
    string? LastSyncedAt);

/// <summary>What Norn knows about an item without loading it: enough to decide whether to fetch it.</summary>
public sealed record ItemState(long Id, string Href, string? ETag, string LocalState)
{
    /// <summary>The item has local changes not yet pushed; a pull must not overwrite it.</summary>
    public bool HasLocalChanges => LocalState != LocalStates.Clean;
}

/// <summary>
/// A server copy of an item to store. It's parsed when it's made: make it before taking a turn at
/// the store (see <see cref="StoreWriter"/>), so that edits don't wait for the parsing.
/// </summary>
public sealed record ItemFromServer(string Href, string ETag, string RawIcs)
{
    private readonly (ParsedItem? Item, string? Error) _read = PimStore.TryParse(RawIcs);

    internal ParsedItem? Parsed => _read.Item;

    /// <summary>Why it can't be read, if it can't.</summary>
    internal string? ParseError => _read.Error;
}

/// <summary>A collection's sync state after a pull.</summary>
public sealed record CollectionSyncState(string? SyncToken, string? CTag);

/// <summary>A task row with its list, for display.</summary>
public sealed record StoredTask(
    string ListName,
    string? Summary,
    string? Status,
    int? Priority,
    string? Due,
    string? Start,
    string? RecurrenceRule,
    string? ParentUid,
    string? Uid,
    string Categories,
    string? ParseError,
    string LocalState)
{
    /// <summary>The due date's UTC instant, when it has one (see <c>IcsDateValue</c>).</summary>
    public string? DueUtc { get; init; }

    /// <summary>The list (collection) the task is in.</summary>
    public long CalendarId { get; init; }

    /// <summary>The start date's UTC instant, when it has one (see <c>IcsDateValue</c>).</summary>
    public string? StartUtc { get; init; }

    /// <summary>The stored item, for edits.</summary>
    public long ItemId { get; init; }

    /// <summary>Another app ended this repeating series while it still had dates left (see <c>TaskFields</c>).</summary>
    public bool SeriesCompletedEarly { get; init; }

    /// <summary>The task's list is read-only (shared without write access).</summary>
    public bool IsReadOnly { get; init; }

    /// <summary>A merge kept a local version aside (both sides changed the same field); see <c>ConflictCopy</c>.</summary>
    public bool HasConflictCopy { get; init; }

    /// <summary>The list's color from the server (<c>#RRGGBB</c> or <c>#RRGGBBAA</c>), if it has one.</summary>
    public string? ListColor { get; init; }

    /// <summary>The task has coordinates (GEO) or a place name (LOCATION).</summary>
    public bool HasLocation { get; init; }

    /// <summary>When the task was completed (ISO 8601 UTC), if it is.</summary>
    public string? CompletedUtc { get; init; }

    /// <summary>Not completed or cancelled.</summary>
    public bool IsOpen => TodoStatus.IsOpen(Status);

    /// <summary>
    /// Open, or completed early by another app: smart lists, categories and counts show both, so
    /// a series ended by mistake doesn't silently disappear from Today.
    /// </summary>
    public bool NeedsDoing => IsOpen || SeriesCompletedEarly;

    /// <summary>The user picked it to do next (<see cref="Focus"/>).</summary>
    public bool InFocus => Categories.Split('\n').Any(Focus.Is);

    /// <summary>When it's due, in local time (see <see cref="TaskMoment.Parse"/>).</summary>
    public TaskMoment? DueAt(TimeZoneInfo zone) => TaskMoment.Parse(Due, DueUtc, zone);

    /// <summary>When it starts, in local time (see <see cref="TaskMoment.Parse"/>).</summary>
    public TaskMoment? StartAt(TimeZoneInfo zone) => TaskMoment.Parse(Start, StartUtc, zone);
}

/// <summary>A task list for the sidebar: its account, name and color.</summary>
/// <param name="OpenTasks">How many of its tasks need doing (<see cref="StoredTask.NeedsDoing"/>).</param>
public sealed record TaskListSummary(long Id, long AccountId, string AccountName, string Name, string? Color, bool IsReadOnly, int OpenTasks);

/// <summary>What a list holds, as of its last sync.</summary>
/// <param name="Tasks">Its tasks, done ones included.</param>
/// <param name="Others">What Norn keeps but doesn't show, such as calendar events.</param>
/// <param name="Unsent">Changes to its tasks that aren't on the server yet.</param>
public sealed record ListContents(int Tasks, int Others, int Unsent);

/// <summary>What <see cref="PimStore.ApplyPull"/> did.</summary>
public sealed record PullApplied(int Added, int Updated, int Deleted, int SkippedLocalChanges, int ParseErrors);

/// <summary>
/// The local store for tasks, calendars and contacts (<c>pim.db</c>). The raw iCalendar text is
/// authoritative; parsed columns are derived from it.
/// </summary>
/// <remarks>
/// One connection, used from one thread at a time. The app opens one for writing, behind
/// <see cref="StoreWriter"/>, and others for reading.
/// </remarks>
public sealed partial class PimStore : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly TimeProvider _clock;

    private PimStore(SqliteConnection connection, TimeProvider clock, int? upgradedFrom)
    {
        _connection = connection;
        _clock = clock;
        UpgradedFrom = upgradedFrom;
    }

    /// <summary>
    /// The schema version this open upgraded the database from (0: a new database), or null if
    /// it was already current. For the log.
    /// </summary>
    public int? UpgradedFrom { get; }

    /// <summary>Opens (creating if needed) the database at <paramref name="path"/> and migrates it.</summary>
    /// <param name="clock">For the times it records, and the user's time zone; the system clock if not given.</param>
    public static PimStore Open(string path, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is not null) Directory.CreateDirectory(directory);

        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, "PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;");
            int? upgradedFrom = Migrator.Run(connection);
            return new PimStore(connection, clock ?? TimeProvider.System, upgradedFrom);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>The schema version (<c>PRAGMA user_version</c>).</summary>
    public int SchemaVersion => Convert.ToInt32(Scalar("PRAGMA user_version"), CultureInfo.InvariantCulture);

    public static int LatestSchemaVersion => Migrations.All.Count;

    public StoredAccount UpsertAccount(Uri serverUrl, string userName, Uri? principalUrl, Uri? calendarHomeUrl)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        ArgumentException.ThrowIfNullOrEmpty(userName);
        string displayName = $"{userName}@{serverUrl.Host}";
        using SqliteCommand command = Command("""
            INSERT INTO accounts (display_name, server_url, user_name, principal_url, calendar_home_url)
            VALUES ($name, $server, $user, $principal, $home)
            ON CONFLICT (server_url, user_name) DO UPDATE SET
                principal_url = excluded.principal_url,
                calendar_home_url = excluded.calendar_home_url
            RETURNING id
            """,
            ("$name", displayName), ("$server", serverUrl.AbsoluteUri), ("$user", userName),
            ("$principal", principalUrl?.AbsoluteUri), ("$home", calendarHomeUrl?.AbsoluteUri));
        long id = (long)command.ExecuteScalar()!;
        return GetAccounts().Single(a => a.Id == id);
    }

    /// <summary>Every account, in display order.</summary>
    public IReadOnlyList<StoredAccount> GetAccounts()
    {
        using SqliteCommand command = Command("SELECT id, display_name, server_url, user_name, credential_ref FROM accounts ORDER BY display_name");
        using SqliteDataReader reader = command.ExecuteReader();
        List<StoredAccount> accounts = new();
        while (reader.Read())
        {
            accounts.Add(new StoredAccount(reader.GetInt64(0), reader.GetString(1), new Uri(reader.GetString(2)), reader.GetString(3))
            {
                CredentialReference = NullableString(reader, 4),
            });
        }
        return accounts;
    }

    /// <summary>Records where the account's password is kept (see <see cref="ICredentialStore"/>).</summary>
    public void SetCredentialReference(long accountId, string reference)
    {
        using SqliteCommand command = Command("UPDATE accounts SET credential_ref = $ref WHERE id = $id", ("$ref", reference), ("$id", accountId));
        command.ExecuteNonQuery();
    }

    /// <summary>An account's collections (task lists and calendars).</summary>
    public IReadOnlyList<StoredCalendar> GetCalendars(long accountId)
    {
        using SqliteCommand command = Command($"{CollectionColumns} WHERE account_id = $account ORDER BY display_name", ("$account", accountId));
        return ReadCollections(command);
    }

    /// <summary>Adds or updates a collection's metadata. Its sync state is left as it was.</summary>
    public StoredCalendar UpsertCollection(
        long accountId, string href, string? displayName, string? color,
        bool supportsTasks, bool supportsEvents, bool isReadOnly)
    {
        using (SqliteCommand command = Command("""
            INSERT INTO collections (id, account_id, href, display_name, color, supports_vtodo, supports_vevent, read_only)
            VALUES ((SELECT id + 1 FROM last_collection), $account, $href, $name, $color, $tasks, $events, $ro)
            ON CONFLICT (account_id, href) DO UPDATE SET
                display_name = excluded.display_name,
                color = excluded.color,
                supports_vtodo = excluded.supports_vtodo,
                supports_vevent = excluded.supports_vevent,
                read_only = excluded.read_only
            """,
            ("$account", accountId), ("$href", href), ("$name", displayName), ("$color", color),
            ("$tasks", supportsTasks), ("$events", supportsEvents), ("$ro", isReadOnly)))
        {
            command.ExecuteNonQuery();
        }
        return GetCollection(accountId, href)!;
    }

    public StoredCalendar? GetCollection(long accountId, string href)
    {
        using SqliteCommand command = Command($"{CollectionColumns} WHERE account_id = $account AND href = $href", ("$account", accountId), ("$href", href));
        return ReadCollections(command).SingleOrDefault();
    }

    /// <summary>What's in a list, for deleting it (design: "Managing lists").</summary>
    public ListContents GetListContents(long listId)
    {
        using SqliteCommand command = Command($"""
            SELECT COALESCE(SUM({IsListed}), 0), COALESCE(SUM(i.component <> 'VTODO' AND i.parse_error IS NULL), 0),
                   (SELECT COUNT(*) FROM outbox o JOIN items c ON c.id = o.item_id WHERE c.collection_id = $list)
            FROM items i WHERE i.collection_id = $list
            """, ("$list", listId));
        using SqliteDataReader reader = command.ExecuteReader();
        reader.Read();
        return new ListContents(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    private const string CollectionColumns = """
        SELECT id, account_id, href, display_name, color, supports_vtodo, supports_vevent, read_only,
               sync_token, ctag, last_synced_at
        FROM collections
        """;

    private static List<StoredCalendar> ReadCollections(SqliteCommand command)
    {
        using SqliteDataReader reader = command.ExecuteReader();
        List<StoredCalendar> collections = new();
        while (reader.Read())
        {
            collections.Add(new StoredCalendar(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), NullableString(reader, 3), NullableString(reader, 4),
                reader.GetBoolean(5), reader.GetBoolean(6), reader.GetBoolean(7),
                NullableString(reader, 8), NullableString(reader, 9), NullableString(reader, 10)));
        }
        return collections;
    }

    /// <summary>Every item Norn has for the collection, keyed by href.</summary>
    public IReadOnlyDictionary<string, ItemState> GetItemStates(long collectionId)
    {
        using SqliteCommand command = Command(
            "SELECT id, href, etag, local_state FROM items WHERE collection_id = $collection",
            ("$collection", collectionId));
        using SqliteDataReader reader = command.ExecuteReader();
        Dictionary<string, ItemState> states = new(StringComparer.Ordinal);
        while (reader.Read())
        {
            ItemState state = new(reader.GetInt64(0), reader.GetString(1), NullableString(reader, 2), reader.GetString(3));
            states[state.Href] = state;
        }
        return states;
    }

    /// <summary>
    /// Stores a pull's results in one transaction: server copies, deletions, and the collection's
    /// new sync state. The sync state only advances if everything else was stored, so an
    /// interrupted pull simply repeats. Items with local changes are never overwritten or deleted.
    /// </summary>
    public PullApplied ApplyPull(
        long collectionId,
        IReadOnlyCollection<ItemFromServer> changed,
        IReadOnlyCollection<string> deletedHrefs,
        CollectionSyncState newState)
    {
        ArgumentNullException.ThrowIfNull(changed);
        ArgumentNullException.ThrowIfNull(deletedHrefs);
        ArgumentNullException.ThrowIfNull(newState);

        IReadOnlyDictionary<string, ItemState> existing = GetItemStates(collectionId);
        // A task moved away locally is still on the server here until push deletes it; don't
        // bring it back.
        HashSet<string> movedAway = PendingMoveSources(collectionId);
        int added = 0, updated = 0, deleted = 0, skipped = 0, parseErrors = 0;
        string now = Now();

        using StoreTransaction transaction = BeginTransaction();
        using TaskWriter tasks = new(_connection, transaction.Sqlite);
        using SqliteCommand upsert = Command("""
            INSERT INTO items (collection_id, href, etag, uid, component, raw_ics, local_state, parse_error, server_modified)
            VALUES ($collection, $href, $etag, $uid, $component, $raw, 'clean', $error, $now)
            ON CONFLICT (collection_id, href) DO UPDATE SET
                etag = excluded.etag, uid = excluded.uid, component = excluded.component,
                raw_ics = excluded.raw_ics, parse_error = excluded.parse_error,
                server_modified = excluded.server_modified
            RETURNING id
            """);
        upsert.Transaction = transaction.Sqlite;
        foreach (ItemFromServer item in changed)
        {
            existing.TryGetValue(item.Href, out ItemState? current);
            if (current is { HasLocalChanges: true } || movedAway.Contains(item.Href))
            {
                skipped++;
                continue;
            }

            if (item.ParseError is not null) parseErrors++;
            SetParameters(upsert,
                ("$collection", collectionId), ("$href", item.Href), ("$etag", item.ETag),
                ("$uid", item.Parsed?.Uid), ("$component", item.Parsed?.Component), ("$raw", item.RawIcs),
                ("$error", item.ParseError), ("$now", now));
            long itemId = (long)upsert.ExecuteScalar()!;

            tasks.Write(itemId, item.Parsed?.Task);
            if (current is null) added++;
            else updated++;
        }

        using SqliteCommand delete = Command("DELETE FROM items WHERE id = $id");
        delete.Transaction = transaction.Sqlite;
        foreach (string href in deletedHrefs)
        {
            if (!existing.TryGetValue(href, out ItemState? current)) continue;
            if (current.HasLocalChanges)
            {
                skipped++;
                continue;
            }
            SetParameters(delete, ("$id", current.Id));
            deleted += delete.ExecuteNonQuery();
        }

        using (SqliteCommand state = Command("""
            UPDATE collections SET sync_token = $token, ctag = $ctag, last_synced_at = $now WHERE id = $id
            """, ("$token", newState.SyncToken), ("$ctag", newState.CTag), ("$now", now), ("$id", collectionId)))
        {
            state.Transaction = transaction.Sqlite;
            state.ExecuteNonQuery();
        }

        transaction.Commit();
        return new PullApplied(added, updated, deleted, skipped, parseErrors);
    }

    /// <summary>Forgets a collection's sync state, so the next pull fetches everything.</summary>
    public void ResetSyncState(long collectionId)
    {
        using SqliteCommand command = Command("UPDATE collections SET sync_token = NULL, ctag = NULL WHERE id = $id", ("$id", collectionId));
        command.ExecuteNonQuery();
    }

    /// <summary>Adds a sync of one list to the history, which keeps the last <see cref="SyncLogKept"/>.</summary>
    public void LogSync(long? collectionId, DateTimeOffset started, string result, string? detail)
    {
        using StoreTransaction transaction = BeginTransaction();
        Execute(transaction, """
            INSERT INTO sync_log (collection_id, started, finished, result, detail)
            VALUES ($collection, $started, $finished, $result, $detail)
            """,
            ("$collection", collectionId), ("$started", Format(started)), ("$finished", Now()),
            ("$result", result), ("$detail", detail));
        Execute(transaction, "DELETE FROM sync_log WHERE id <= (SELECT MAX(id) FROM sync_log) - $kept", ("$kept", SyncLogKept));
        transaction.Commit();
    }

    /// <summary>
    /// Every list that holds tasks, grouped by account, with how many of its tasks need doing
    /// (<see cref="StoredTask.NeedsDoing"/>, as the smart lists count them).
    /// </summary>
    public IReadOnlyList<TaskListSummary> GetTaskLists()
    {
        using SqliteCommand command = Command($"""
            SELECT c.id, a.id, a.display_name, COALESCE(c.display_name, c.href), c.color, c.read_only,
                   (SELECT COUNT(*) FROM items i LEFT JOIN tasks t ON t.item_id = i.id
                    WHERE i.collection_id = c.id AND {IsListed} AND {NeedsDoing})
            FROM collections c JOIN accounts a ON a.id = c.account_id
            WHERE c.supports_vtodo = 1
            ORDER BY a.display_name, a.id, COALESCE(c.display_name, c.href) COLLATE NOCASE
            """);
        using SqliteDataReader reader = command.ExecuteReader();
        List<TaskListSummary> lists = new();
        while (reader.Read())
        {
            lists.Add(new TaskListSummary(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                NullableString(reader, 4), reader.GetBoolean(5), reader.GetInt32(6)));
        }
        return lists;
    }

    /// <summary>
    /// Stored tasks with their list name, ordered for display: open before completed, then by
    /// due date as the user sees it (<see cref="TaskMoment.SortKey"/>; undated last), then title.
    /// All lists, or only <paramref name="calendarId"/>.
    /// </summary>
    public IReadOnlyList<StoredTask> GetTasks(long? calendarId = null)
    {
        using SqliteCommand command = Command($"""
            {TaskColumns}
            FROM items i
            JOIN collections c ON c.id = i.collection_id
            LEFT JOIN tasks t ON t.item_id = i.id
            WHERE {IsListed}
              AND ($calendar IS NULL OR i.collection_id = $calendar)
            ORDER BY 1, t.status = 'COMPLETED', t.summary
            """, ("$calendar", calendarId));

        // SQL can't compare a date, a floating time and an instant: only the zone says which comes
        // first. Consecutive tasks of one list and state are sorted, keeping the order by title.
        TimeZoneInfo zone = _clock.LocalTimeZone;
        List<StoredTask> sorted = new();
        List<StoredTask> run = new();
        foreach (StoredTask task in ReadTasks(command))
        {
            if (run.Count > 0 && (run[0].ListName != task.ListName || run[0].Status == TodoStatus.Completed != (task.Status == TodoStatus.Completed)))
            {
                sorted.AddRange(run.OrderBy(t => t.DueAt(zone)?.SortKey ?? DateTime.MaxValue));
                run.Clear();
            }
            run.Add(task);
        }
        sorted.AddRange(run.OrderBy(t => t.DueAt(zone)?.SortKey ?? DateTime.MaxValue));
        return sorted;
    }

    /// <summary>
    /// Tasks whose title, description or categories contain every word of <paramref name="query"/>,
    /// as a word or the start of one, ignoring case and accents (FTS5; design: "Data model and local storage").
    /// Best matches first, title matches weighing most.
    /// </summary>
    public IReadOnlyList<StoredTask> SearchTasks(string query, int limit = 200)
    {
        string? match = FullTextQuery(query);
        if (match is null) return [];
        using SqliteCommand command = Command($"""
            {TaskColumns}
            FROM tasks_fts f
            JOIN tasks t ON t.item_id = f.rowid
            JOIN items i ON i.id = t.item_id
            JOIN collections c ON c.id = i.collection_id
            WHERE tasks_fts MATCH $match AND i.local_state <> 'deleted'
            ORDER BY bm25(tasks_fts, 10.0, 1.0, 5.0)
            LIMIT $limit
            """, ("$match", match), ("$limit", limit));
        return ReadTasks(command);
    }

    /// <summary>
    /// Turns typed text into an FTS5 query: each word quoted (so FTS5's operators and
    /// punctuation are just text) and matched as a prefix. Null if there are no words.
    /// </summary>
    internal static string? FullTextQuery(string? text)
    {
        if (text is null) return null;
        List<string> words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Replace("\"", "", StringComparison.Ordinal))
            .Where(w => w.Length > 0)
            .Select(w => $"\"{w}\"*")
            .ToList();
        return words.Count == 0 ? null : string.Join(' ', words);
    }

    // Conditions for SQL over items (i) and tasks (t, which has no row for a task Norn couldn't read).

    /// <summary><see cref="GetTasks"/> returns the item: a task, or one Norn couldn't read, that isn't deleted.</summary>
    private const string IsListed = "((i.component = 'VTODO' OR i.parse_error IS NOT NULL) AND i.local_state <> 'deleted')";

    /// <summary><see cref="StoredTask.IsOpen"/>.</summary>
    private const string IsOpen = $"(COALESCE(t.status, '') NOT IN ('{TodoStatus.Completed}', '{TodoStatus.Cancelled}'))";

    /// <summary><see cref="StoredTask.NeedsDoing"/>.</summary>
    private const string NeedsDoing = $"({IsOpen} OR t.completed_early = 1)";

    private const string TaskColumns = """
        SELECT COALESCE(c.display_name, c.href), t.summary, t.status, t.priority, t.due, t.dtstart, t.rrule,
               t.parent_uid, i.uid, COALESCE(t.categories, ''), i.parse_error, i.local_state, t.due_utc, i.collection_id, t.dtstart_utc,
               i.id, COALESCE(t.completed_early, 0), c.read_only, EXISTS (SELECT 1 FROM conflict_copies cc WHERE cc.item_id = i.id), c.color,
               t.geo_lat IS NOT NULL OR t.location IS NOT NULL, t.completed_utc
        """;

    private static List<StoredTask> ReadTasks(SqliteCommand command)
    {
        using SqliteDataReader reader = command.ExecuteReader();
        List<StoredTask> tasks = new();
        while (reader.Read())
        {
            tasks.Add(new StoredTask(
                reader.GetString(0), NullableString(reader, 1), NullableString(reader, 2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3), NullableString(reader, 4), NullableString(reader, 5),
                NullableString(reader, 6), NullableString(reader, 7), NullableString(reader, 8),
                reader.GetString(9), NullableString(reader, 10), reader.GetString(11))
            {
                DueUtc = NullableString(reader, 12),
                CalendarId = reader.GetInt64(13),
                StartUtc = NullableString(reader, 14),
                ItemId = reader.GetInt64(15),
                SeriesCompletedEarly = reader.GetInt64(16) != 0,
                IsReadOnly = reader.GetInt64(17) != 0,
                HasConflictCopy = reader.GetInt64(18) != 0,
                ListColor = NullableString(reader, 19),
                HasLocation = !reader.IsDBNull(20) && reader.GetInt64(20) != 0,
                CompletedUtc = NullableString(reader, 21),
            });
        }
        return tasks;
    }

    public void Dispose() => _connection.Dispose();

    /// <summary>The server's text, parsed, or why it can't be read.</summary>
    internal static (ParsedItem? Parsed, string? Error) TryParse(string rawIcs)
    {
        try
        {
            return (IcsItemParser.Parse(rawIcs), null);
        }
        catch (FormatException ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>Stores what one item says of its task (null: it isn't one Norn can read). For many, use one <see cref="TaskWriter"/>.</summary>
    private void WriteTask(StoreTransaction transaction, long itemId, TaskFields? task)
    {
        using TaskWriter writer = new(_connection, transaction.Sqlite);
        writer.Write(itemId, task);
    }

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        SqliteCommand command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    /// <summary>Sets a command's parameters: always the same ones, in the same order, however often it's run.</summary>
    private static void SetParameters(SqliteCommand command, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        for (int i = 0; i < parameters.Length; i++)
        {
            object value = parameters[i].Value ?? DBNull.Value;
            if (i < command.Parameters.Count) command.Parameters[i].Value = value;
            else command.Parameters.AddWithValue(parameters[i].Name, value);
        }
    }

    private object? Scalar(string sql)
    {
        using SqliteCommand command = Command(sql);
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string? NullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private string Now() => Format(_clock.GetUtcNow());

    private static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
