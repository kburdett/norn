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
        // 1: accounts, collections, items, parsed tasks, sync log. Outbox (M3) and alarms (M4)
        // come in later migrations.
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
    ];
}
