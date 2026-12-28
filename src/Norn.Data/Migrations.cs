namespace Norn.Data;

/// <summary>
/// Forward-only schema migrations for <c>pim.db</c> (design: "Data model and local storage").
/// Migration N moves the database from <c>PRAGMA user_version</c> N-1 to N. Never edit a
/// migration that has shipped; add a new one.
/// </summary>
internal static class Migrations
{
    public static readonly IReadOnlyList<string> All =
    [
        // 1: accounts, collections, items, parsed tasks, sync log.
        """
        CREATE TABLE accounts (
            id                INTEGER PRIMARY KEY,
            display_name      TEXT NOT NULL,
            kind              TEXT NOT NULL DEFAULT 'caldav',
            server_url        TEXT NOT NULL,
            user_name         TEXT NOT NULL,
            principal_url     TEXT,
            calendar_home_url TEXT,
            credential_ref    TEXT,
            UNIQUE (server_url, user_name)
        );

        CREATE TABLE collections (
            id              INTEGER PRIMARY KEY,
            account_id      INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            href            TEXT NOT NULL,
            display_name    TEXT,
            color           TEXT,
            supports_vtodo  INTEGER NOT NULL,
            supports_vevent INTEGER NOT NULL,
            read_only       INTEGER NOT NULL,
            sync_token      TEXT,   -- the token Norn last synced to, not what discovery reported
            ctag            TEXT,   -- likewise, for servers without sync-collection
            last_synced_at  TEXT,
            UNIQUE (account_id, href)
        );

        CREATE TABLE items (
            id              INTEGER PRIMARY KEY,
            collection_id   INTEGER NOT NULL REFERENCES collections(id) ON DELETE CASCADE,
            href            TEXT NOT NULL,
            etag            TEXT,
            uid             TEXT,
            component       TEXT,
            raw_ics         TEXT NOT NULL,  -- exactly as the server sent it; authoritative
            local_state     TEXT NOT NULL DEFAULT 'clean'
                            CHECK (local_state IN ('clean', 'dirty', 'new', 'deleted', 'conflict')),
            parse_error     TEXT,
            server_modified TEXT,           -- when Norn last stored the server's copy
            UNIQUE (collection_id, href)
        );
        CREATE INDEX items_uid ON items(uid);

        CREATE TABLE tasks (
            item_id          INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
            summary          TEXT,
            description      TEXT,
            status           TEXT,
            priority         INTEGER,
            due              TEXT,  -- 2026-12-08, 2026-12-08T13:00:00, or ...Z
            due_tzid         TEXT,
            due_utc          TEXT,  -- null for dates, floating times, unknown TZIDs
            dtstart          TEXT,
            dtstart_tzid     TEXT,
            dtstart_utc      TEXT,
            completed_utc    TEXT,
            percent_complete INTEGER,
            parent_uid       TEXT,
            rrule            TEXT,
            categories       TEXT,  -- one per line
            sort_order       INTEGER
        );
        CREATE INDEX tasks_parent_uid ON tasks(parent_uid);

        CREATE TABLE sync_log (
            id            INTEGER PRIMARY KEY,
            collection_id INTEGER REFERENCES collections(id) ON DELETE SET NULL,
            started       TEXT NOT NULL,
            finished      TEXT,
            result        TEXT,
            detail        TEXT
        );
        """,

        // 2: the outbox of local changes waiting to be pushed (design: "Push (outbox)"). One entry
        // per item: further edits fold into it. A move is one entry that remembers whether its
        // upload is done, so a half-finished move resumes. A conflict keeps the server's copy
        // beside the base copy, for the three-way merge.
        """
        CREATE TABLE outbox (
            id                   INTEGER PRIMARY KEY,
            item_id              INTEGER NOT NULL UNIQUE REFERENCES items(id) ON DELETE CASCADE,
            op                   TEXT NOT NULL CHECK (op IN ('create', 'update', 'delete', 'move')),
            base_etag            TEXT,     -- the server version the change is based on (null for create)
            base_ics             TEXT,     -- that version's text, for the three-way merge
            source_collection_id INTEGER REFERENCES collections(id) ON DELETE SET NULL,  -- move: where it was
            source_href          TEXT,     -- move: its old href, deleted once the upload succeeds
            uploaded             INTEGER NOT NULL DEFAULT 0,  -- move: the new copy is on the server
            created_at           TEXT NOT NULL,
            attempts             INTEGER NOT NULL DEFAULT 0,
            last_error           TEXT,
            next_attempt_at      TEXT,
            conflict_etag        TEXT,     -- conflict: the server's version (null if the server deleted it)
            conflict_ics         TEXT
        );
        CREATE INDEX outbox_source ON outbox(source_collection_id, source_href);
        """,

        // 3: full-text search over tasks (design: "Data model and local storage"),
        // in an FTS5 table kept up to date by triggers. External content: the text lives in
        // `tasks`; the index holds only tokens. unicode61 with remove_diacritics finds "café"
        // from "cafe". Rows already present are indexed by 'rebuild'.
        """
        CREATE VIRTUAL TABLE tasks_fts USING fts5(
            summary, description, categories,
            content = 'tasks', content_rowid = 'item_id',
            tokenize = 'unicode61 remove_diacritics 2'
        );

        CREATE TRIGGER tasks_fts_insert AFTER INSERT ON tasks BEGIN
            INSERT INTO tasks_fts (rowid, summary, description, categories)
            VALUES (new.item_id, new.summary, new.description, new.categories);
        END;

        CREATE TRIGGER tasks_fts_delete AFTER DELETE ON tasks BEGIN
            INSERT INTO tasks_fts (tasks_fts, rowid, summary, description, categories)
            VALUES ('delete', old.item_id, old.summary, old.description, old.categories);
        END;

        CREATE TRIGGER tasks_fts_update AFTER UPDATE ON tasks BEGIN
            INSERT INTO tasks_fts (tasks_fts, rowid, summary, description, categories)
            VALUES ('delete', old.item_id, old.summary, old.description, old.categories);
            INSERT INTO tasks_fts (rowid, summary, description, categories)
            VALUES (new.item_id, new.summary, new.description, new.categories);
        END;

        INSERT INTO tasks_fts (tasks_fts) VALUES ('rebuild');
        """,

        // 4: repeating tasks another app completed while dates were left (design: "Detecting and
        // repairing a series completed early"). Existing rows are filled in by PimStore, which
        // re-parses them: the check needs the recurrence rule expanded, which SQL can't do.
        """
        ALTER TABLE tasks ADD COLUMN completed_early INTEGER NOT NULL DEFAULT 0;
        """,

        // 5: conflict copies (design: "Conflicts"). When a merge finds both sides changed the same
        // field, the server's value is used and the local version is kept here, with the fields it
        // lost, until the user applies or discards it.
        """
        CREATE TABLE conflict_copies (
            item_id    INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
            local_ics  TEXT NOT NULL,
            fields     TEXT NOT NULL,  -- field names (TaskMerge.FieldName), one per line
            created_at TEXT NOT NULL
        );
        """,

        // 6: location (design: "Location"): coordinates (GEO) and a place name (LOCATION). Existing
        // rows are filled in by PimStore, which re-parses them.
        """
        ALTER TABLE tasks ADD COLUMN geo_lat REAL;
        ALTER TABLE tasks ADD COLUMN geo_lon REAL;
        ALTER TABLE tasks ADD COLUMN location TEXT;
        """,

        // 7: reminders (design: "Reminders"): each task's display and audio VALARMs, as written
        // (relative to start or due, or a fixed time). When they fire is worked out at run time.
        // Existing rows are filled in by PimStore, which re-parses them.
        """
        CREATE TABLE alarms (
            item_id        INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
            position       INTEGER NOT NULL,
            related        TEXT,     -- START or END; NULL for a fixed time
            offset_seconds INTEGER,
            absolute_utc   TEXT,
            action         TEXT NOT NULL,
            PRIMARY KEY (item_id, position)
        );
        """,

        // 8: agent activity (design: "Huginn", safety rules): every change an AI agent made, with
        // what it asked for, and each task's text before and after, so the change can be undone
        // (and undo can tell whether the task has changed since). Kept across restarts.
        """
        CREATE TABLE agent_activity (
            id          INTEGER PRIMARY KEY,
            at          TEXT NOT NULL,
            client      TEXT NOT NULL,     -- the agent, as it named itself
            tool        TEXT NOT NULL,
            arguments   TEXT NOT NULL,     -- JSON, as the agent sent them
            description TEXT NOT NULL,     -- "Added “Book dentist” to Personal"
            undo        TEXT NOT NULL,     -- restore-edits, delete-created, move-back or restore-deleted
            undone_at   TEXT,
            seen        INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE agent_activity_items (
            activity_id     INTEGER NOT NULL REFERENCES agent_activity(id) ON DELETE CASCADE,
            position        INTEGER NOT NULL,
            item_id         INTEGER NOT NULL,   -- no reference: the item may be deleted later
            uid             TEXT,
            calendar_before INTEGER,            -- NULL (and raw_before) for a task the agent created
            raw_before      TEXT,
            calendar_after  INTEGER NOT NULL,
            raw_after       TEXT NOT NULL,
            PRIMARY KEY (activity_id, position)
        );
        """,

        // 9: no new columns. Migrator re-parses the tasks whose dates it couldn't fully read before:
        // due dates given as a DURATION, and times in a zone only the item defines.
        "",

        // 10: the highest ID a list has had. SQLite would give it to the next new list once that one
        // is gone, and undo, agent activity and settings would take the new list for the old one.
        """
        CREATE TABLE IF NOT EXISTS last_collection (id INTEGER NOT NULL);
        INSERT INTO last_collection (id)
            SELECT MAX(COALESCE((SELECT MAX(id) FROM collections), 0),
                       COALESCE((SELECT MAX(MAX(COALESCE(calendar_before, 0), calendar_after)) FROM agent_activity_items), 0))
            WHERE NOT EXISTS (SELECT 1 FROM last_collection);
        CREATE TRIGGER IF NOT EXISTS collections_last AFTER INSERT ON collections
            BEGIN UPDATE last_collection SET id = MAX(id, NEW.id); END;
        """,

        // 11: syncs that found nothing are no longer in the history. Drops the ones there, as
        // versions 0.4 and up worded them, then as older ones did.
        """
        DELETE FROM sync_log WHERE result = 'ok' AND (detail LIKE 'No changes (%'
            OR detail LIKE '%: listed %, downloaded %, added 0, updated 0, deleted 0, kept local changes 0, parse errors 0');
        """,
    ];

    /// <summary>The migration that added <c>tasks.completed_early</c>, which needs existing rows re-parsed.</summary>
    public const int CompletedEarly = 4;

    /// <summary>The migration that added the location columns, which need existing rows re-parsed.</summary>
    public const int Location = 6;

    /// <summary>The migration that added the alarms table, which needs existing rows re-parsed.</summary>
    public const int Alarms = 7;

    /// <summary>The migration that re-parses tasks with dates Norn couldn't read before.</summary>
    public const int Dates = 9;
}
