# Norn — Design Doc

Nov 25, 2026 · @Kevin Burdett

## Overview

Norn is a native, offline-first Windows 11 app for CalDAV tasks. It aims to be the Windows counterpart to Tasks.org, and it syncs cleanly with Nextcloud and Tasks.org. Calendar, contacts and IMAP/SMTP mail may follow later as additional modules.

### Names

- **Norn**: the app. The Norns weave what was, what is and what shall be.
- **Muninn**: the sync engine (Odin's raven of memory, who flies out and brings back what he finds).
- **Huginn**: the AI agent integration (Odin's raven of thought).

### Goals

- Looks and behaves like a first-party Windows 11 app: Fluent controls, Mica, standard keyboard and accessibility behavior.
- Works fully offline; the local database is the source of truth on the device.
- Interoperates with Nextcloud and Tasks.org without corrupting data, especially recurring tasks.
- Minimal UI and a small footprint: fast startup, low memory, small install.
- Agent-agnostic AI integration: any MCP-capable agent or OpenAI-compatible model can be used.

### Non-goals (for now)

- macOS, Linux or mobile versions.
- Non-CalDAV task backends (Todoist, Microsoft To Do).
- Running its own sync server. "Muninn" is client-side sync, not a server.
- Collaboration features beyond what CalDAV sharing already provides.

## Platform and stack

Norn is built in C# on .NET 11 with WinUI 3 (Windows App SDK 2.x), and targets Windows only. WinUI 3 is the only option that is truly native Fluent. Avalonia and Tauri were considered and rejected because they would look and feel non-native.

| Concern | Choice | Notes |
| --- | --- | --- |
| Language / runtime | C# 15 on .NET 11 | Track the latest .NET release, LTS or STS; support ends Nov 2028 either way ([ADR 0004](adr/0004-target-latest-dotnet.md)) |
| UI framework | WinUI 3, Windows App SDK 2.x | Fluent controls, Mica, TitleBar. Verified on .NET 11 with Native AOT ([spikes/WinUiAotCheck](../spikes/WinUiAotCheck/README.md)) |
| MVVM | CommunityToolkit.Mvvm | Source-generated observable properties and commands |
| Local database | SQLite via Microsoft.Data.Sqlite | Plain SQL, or Dapper; no heavy ORM, which keeps AOT-friendly |
| iCalendar | Ical.Net | Parses, expands recurrences and serializes edits. Excluded from trimming; guarded by a fidelity test ([ADR 0003](adr/0003-ical-net-reads-and-writes.md)) |
| CalDAV / WebDAV | Custom client on HttpClient | No mature .NET CalDAV library; the protocol surface is small |
| Mail (later) | MailKit / MimeKit | Never hand-roll IMAP |
| AI providers | Microsoft.Extensions.AI | Common IChatClient for OpenAI-compatible endpoints, Anthropic, Ollama |
| MCP | Official MCP C# SDK | Hosts Norn's MCP server |
| Credentials | Windows Credential Manager (PasswordVault) | Never stored in SQLite |
| Logging | Microsoft.Extensions.Logging, rolling file | Redact credentials and task content |
| Publish | Native AOT, trimmed | Fast startup, small footprint |

**Development environment:** Visual Studio 2026 with the WinUI / .NET desktop workload, or VS Code with C# Dev Kit and the WinApp CLI. Building requires a Windows machine. Core libraries and tests also build on Linux, so the sync engine can be worked on from Debian.

## Architecture

The UI talks only to the local store and app services. All network work happens in Muninn, in the background. Everything except `Norn.App` is a plain .NET library, with no WinUI dependency, so it can be unit-tested and built on Linux.

### Layers (top to bottom)

1. **UI (Norn.App):** WinUI 3 views and view models. It reads from the store and issues commands; it never waits on the network.
2. **App services (Norn.Core):** use cases like creating, completing or moving a task, the recurrence engine, and the domain models.
3. **Local store (Norn.Data):** SQLite repositories, migrations, and the outbox of pending changes.
4. **Muninn (Norn.Sync):** scheduler, outbox processing and conflict handling, plus one sync provider per protocol.
5. **Transports (Norn.Sync.CalDav, later Norn.Sync.Imap):** protocol clients and server discovery.
6. **Huginn (Norn.Agent):** the MCP server and in-app chat. It calls app services, the same way the UI does.

### Solution layout

```text
norn/
  src/
    Norn.App/            WinUI 3 shell, views, view models
    Norn.Core/           domain models, use cases, iCalendar + recurrence
    Norn.Data/           SQLite, migrations, repositories, outbox
    Norn.Sync/           Muninn: scheduler, providers, conflicts
    Norn.Sync.CalDav/    WebDAV/CalDAV client, discovery
    Norn.Agent/          Huginn: MCP server, chat, tool registry
    Norn.Mcp/            norn-mcp: an agent's stdio relayed to Huginn's pipe
    Norn.Sync.Harness/   console app for sync testing (milestone 1)
  tests/
    Norn.Agent.Tests/    Huginn over a real pipe, with a real MCP client
    Norn.App.Tests/      the view models and app services, without a window
    Norn.Core.Tests/
    Norn.Sync.Tests/     includes the real-world VTODO corpus
    Shared/              iCalendar texts and a temporary database, compiled into each project
  docs/
    design.md            this document
    adr/                 one file per architecture decision
```

### How the app is put together

- **`AppHost`** builds everything, connects it, starts it, and on quitting stops it in order. `App` only handles errors and a startup that fails.
- **`MainWindow`** has the title bar, the task list and the dialogs. `Sidebar`, `DetailPane` and `StatusBar` are controls of their own: they raise events for what the window decides (closing the pane, asking before a delete) and call the view model for the rest.
- **View models never use WinUI.** They reach the UI thread and its timers through `IUiThread`, give a severity or a color rather than a brush (`Bind` turns it into one), and get reminders' notifications and the startup entry through interfaces. Norn.App.Tests compiles them, and the services they use, without WinUI, so the build fails if one does.

### Seams for later modules

- **Accounts are separate from services.** One account (such as Nextcloud) can provide tasks, calendars and contacts; a mail account provides IMAP/SMTP.
- **The iCalendar layer handles VTODO and VEVENT from day one,** including time zones and RECURRENCE-ID exceptions, even though v1 only shows tasks.
- **Sync providers plug in** through one `ISyncProvider` interface. Muninn owns scheduling, retry and backoff.
- **One database file per area:** `pim.db` for tasks, calendars and contacts, and later `mail.db` for mail. Mail volume never bloats or locks task data.
- **The shell is a NavigationView** with one entry (Tasks) at first. Each module registers its pages, settings, and Huginn tools.
- **Don't write mail abstractions until the mail phase starts.**

## Data model and local storage

Each task is stored twice: as the raw iCalendar text exactly as the server sent it, and as parsed columns for querying and display. The raw text is authoritative. Edits are made through Ical.Net's model and serialized back, so unknown and X- properties written by other clients (Tasks.org, Nextcloud, Thunderbird) keep their meaning, though the item's formatting changes. A fidelity test over the corpus enforces this ([ADR 0003](adr/0003-ical-net-reads-and-writes.md)).

### Core tables (pim.db)

| Table | Purpose | Key columns |
| --- | --- | --- |
| accounts | A server login | id, display\_name, base\_url, principal\_url, credential\_ref, kind |
| collections | A CalDAV task list or calendar | id, account\_id, href, display\_name, color, supports\_vtodo, supports\_vevent, sync\_token, ctag, read\_only |
| items | One calendar object resource (.ics) | id, collection\_id, href, etag, uid, raw\_ics, local\_state, server\_modified |
| tasks | Parsed VTODO fields | item\_id, summary, description, status, priority, due, dtstart, completed, percent, parent\_uid, rrule, categories, sort\_order |
| alarms | Parsed VALARMs for reminders | item\_id, trigger\_at, action |
| outbox | Pending local changes to push | id, item\_id, op (create/update/delete/move), base\_etag, created\_at, attempts, last\_error |
| sync\_log | Recent sync runs, for diagnostics | id, collection\_id, started, finished, result |

### Rules

- `local_state` is one of `clean`, `dirty`, `new`, `deleted` or `conflict`. The UI shows changes right away; Muninn reconciles them later.
- Subtasks use `RELATED-TO` (parent UID), the same as Tasks.org. Categories are stored both as tags and in the raw text.
- Locations are kept as `GEO`. Tasks.org on Android syncs a location reminder as `GEO` only: its place name, radius and arrive/leave setting stay on the phone (confirmed in capture round 4). Norn shows and edits the coordinates (see "Location" under the detail pane) but can't see or disturb the rest. A `LOCATION` place name from another app is shown and kept as written.
- `tasks.geo_lat`, `geo_lon` and `location` (migration 6) are derived like the other columns; tasks stored earlier are re-parsed during the migration.
- Store times as UTC instants, plus the original TZID and a floating/all-day flag. Never lose whether something was "date only" versus "date and time."
- **What a stored time means** is decided in one place (`TaskMoment.Parse`, `LocalTimes.AtWall`), so lists, smart lists, the detail pane, reminders and Huginn always agree:
  - An instant is shown with the local zone's offset **on that date**, never today's: a 9:00 task in July is at 9:00 in December too.
  - A floating time is a wall time in the local zone. One that daylight saving skips moves on by the gap; one that happens twice is the first (RFC 5545).
  - A TZID that isn't a known zone's is read from the item's own VTIMEZONE (`ItemTimes`). With no VTIMEZONE either, it's treated as floating.
  - DTSTART plus DURATION gives a due date. Changing either date writes DUE instead.
  - Migration 9 re-parses tasks stored before the last two worked.
- Schema migrations use a version number in SQLite's `PRAGMA user_version` and forward-only SQL scripts.
- Use WAL mode, and a single writer connection behind a queue. UI reads use separate read connections.
- The writer (`StoreWriter`) is held for one database step at a time, never during a request, so an edit doesn't wait for a sync in progress. A task can therefore change while it's being uploaded: recording a push (`PimStore.PushResults.cs`) compares the task with what was sent, and keeps anything newer (an edit, delete, move or undo) as a pending change based on the version the server now has. Syncs and account changes still run one at a time (`AccountsService`).
- Store item text with CRLF line endings, as RFC 5545 requires. CalDAV reports carry it inside XML, and XML parsers turn CRLF into LF (XML 1.0 §2.11), so pull puts the CRs back.
- Full-text search over summary and description uses an FTS5 table, kept up to date by triggers. (Implemented as migration 3: `tasks_fts`, external content, `unicode61 remove_diacritics 2`, and categories indexed too. Writes to `tasks` must be upserts: `INSERT OR REPLACE` doesn't fire DELETE triggers and would leave stale index entries.)

## Muninn: sync engine

Muninn is a background service inside Norn. It pulls server changes into SQLite and pushes the outbox back, using ETags so it never overwrites a newer server version without noticing. Recurrence correctness is the main acceptance bar: completing a recurring task in Norn must leave exactly the data Tasks.org would leave.

### Discovery

1. The user enters a server URL and username. Norn tries `/.well-known/caldav`, then the URL as given.
2. A PROPFIND for `current-user-principal` gives the principal, then `calendar-home-set` gives the home collection.
3. A PROPFIND on the home collection lists collections with their `supported-calendar-component-set`. Collections that support VTODO become task lists. VEVENT collections are recorded but hidden until the calendar module exists.

### Pull

1. One PROPFIND on the calendar home returns every list with its sync token and ctag. A list whose token is the stored one hasn't changed, so it isn't asked anything else: that property is the token `sync-collection` would return (RFC 6578 section 4). Most syncs find nothing, and take this one request however many lists there are.
2. For a list that changed, use the `sync-collection` REPORT (RFC 6578) with the stored sync token. It returns only the items changed or deleted since the last sync.
3. If the server lacks it, fall back to comparing `getctag`, then listing ETags with a `calendar-query` and diffing them locally.
4. Fetch changed items in batches with `calendar-multiget`. Parse each one, upsert it, and store the new ETag.
5. Never overwrite an item that has unpushed local changes; send it to conflict handling instead.

*Implemented* (Dec 23, 2026; `CalDavAccounts.SyncAsync`). The home's address is kept from discovery (`accounts.calendar_home_url`). If it can't be listed, or leaves out a token a list used to have, each list is asked for its own state, as before. After a push the home is listed again, since pushing changes the tokens (a move changes two lists). `SyncRequestTests` holds the number of requests to a budget.

### Push (outbox)

- Create: `PUT` with `If-None-Match: *`.
- Update: `PUT` with `If-Match: <base_etag>`.
- Delete: `DELETE` with `If-Match`.
- Move between lists: `PUT` to the new collection, then `DELETE` from the old one, as one outbox entry so a half-done move can resume.
- A `412 Precondition Failed` means the server's copy changed **or is gone**: `If-Match` fails with 412 for a missing resource too (RFC 7232 §3.1), so re-fetch the item to tell which. Gone is success for a delete; otherwise run conflict handling.
- Failures retry with exponential backoff; the error is shown on the item and in the sync log.
- One outbox entry per item: later edits fold into it (an edit to a new task stays a create; deleting a task that was never pushed just drops it).
- Push before pull, so a moved task's new copy exists before its old list is pulled. Pull also skips the old href of a pending move.

*Implemented in M1* (`CalDavPusher`, outbox migration 2): all of the above, with backoff of 1, 2, 4, … minutes up to an hour. A conflict is detected and kept (local, base and server versions stored), and the item isn't pushed again until it's resolved. In M3 an edit the server changed meanwhile is merged instead (see Conflicts).

### Conflicts

- Keep the base version (the last server copy) with each outbox entry, so a three-way merge is possible.
- Changes to different properties merge automatically. A completion is never silently lost.
- If both sides changed the same property: the server wins, and the local version is kept as a visible conflict copy the user can apply or discard.

*Implemented in M3* (`TaskMerge` in Norn.Core, `CalDavPusher`, `PimStore.ApplyMerge` / `ResolveConflict`, migration 5):

- **When the merge runs.** An edit the server refuses with 412, because the server's version changed, is merged field by field against the base version and pushed again straight away (once; if the server changes it yet again, the next sync merges again).
- **Field groups.** Related properties merge as one field so they stay consistent: completion (STATUS, COMPLETED, PERCENT-COMPLETE), dates and repeat (DTSTART, DUE, DURATION, RRULE, RDATE, EXDATE, `X-NORN-REPEAT-FROM`) and reminders (all VALARMs). Every other property, X- properties included, is its own field. DTSTAMP, LAST-MODIFIED and SEQUENCE are bookkeeping: the result gets a fresh stamp and a SEQUENCE above both sides'. The result is built on the server's calendar, so its time zones are kept, and a time zone the local change needs is carried over.
- **Conflict copies.** When both sides changed a field, the server's value is used and the local version is kept in `conflict_copies` with the fields it lost. The task says "Changed on the server too"; the detail pane shows each field ("Title: yours “…” · server “…”") with **Use mine** and **Keep the server's**. A completion that loses this way stays visible there, so it's never silently lost.
- **Conflicts that can't be merged** wait for a decision, and the task can't be edited until then. The pane offers:
  - deleted on the server: "Restore mine" (re-created with If-None-Match) or "Let it go";
  - deleted here but changed on the server: "Delete anyway" or "Keep the server's";
  - a new task whose ID already exists: "Replace it with mine" or "Use the server's";
  - a move whose old copy changed, or whose new address is taken: "Finish the move" replaces that version, if it hasn't changed again (undoing a move whose new address is taken also settles it);
  - versions that can't be read: "Keep mine" or "Use the server's" (kept with its error, as a pull would).
- **Notices.** Both kinds raise a warning toast, which stays until closed, and the detail pane refreshes when a sync changes its task.

### Recurrence (must match Tasks.org)

Observed in capture rounds 1 and 2 (Nov 27, 2026), using Tasks.org with Nextcloud. The snapshots live in `tests/corpus/round-1/`.

- **Completion advances in place.** DTSTART and DUE both move to the next occurrence, keeping their gap. STATUS stays NEEDS-ACTION, with no COMPLETED, no RECURRENCE-ID, and no history. Norn does exactly the same.
- **COUNT is decremented** on each completion (3 → 2 → 1). UNTIL is never changed.
- **On the last occurrence, the series is completed.** When no next occurrence exists (COUNT is 1, or the next date would fall after UNTIL), Tasks.org sets STATUS:COMPLETED, COMPLETED and PERCENT-COMPLETE:100, and leaves the dates and the RRULE as they were (COUNT stays 1, not 0).
- **Repeat-after-completion is phone-only.** B kept `FREQ=DAILY;INTERVAL=3` with no marker, yet advanced from the completion date, and Tasks.org still shows the setting. Norn stores its own `X-NORN-REPEAT-FROM:COMPLETION`. Tasks.org preserves X- properties but ignores them. Tasks created with this setting in Tasks.org look like repeat-from-due to Norn until it's set again in Norn.
- **Advancing a recurring parent reopens its subtasks.** H was completed, then G, with no sync in between, and H reached the server as NEEDS-ACTION. Norn does the same (like Todoist's "reset sub-tasks").
- **Timed due dates get :01 seconds** (`DUE ...T130001`). Norn ignores seconds when reading and displaying, and preserves them as written.
- **Tasks.org's rewrites** drop CREATED and LAST-MODIFIED, set or bump SEQUENCE, split CATEGORIES onto separate lines, and replace the VALARM DESCRIPTION. Norn never relies on LAST-MODIFIED (it uses ETags and SEQUENCE), and accepts multi-line CATEGORIES.
- **Thunderbird completes the whole series early.** Using right-click → Mark Completed (the task already showed as checked, so the checkbox couldn't be used), it sets STATUS:COMPLETED with no dates moved, which looks just like a legitimate last completion. Norn tells the two apart by checking whether the rule still has occurrences left. If it does, Norn flags the task as "series completed early" and offers to advance it. In round 3, Thunderbird showed every recurring task as checked, whatever its server status, and wouldn't toggle the checkbox. Syncing alone wrote nothing to the server. In Thunderbird 161, opening a recurring task doesn't offer "this occurrence," and its task list shows "(Repeating)" instead of dates. Every completion path (checkbox, Mark Completed, the edit dialog) produced the same completed series, and Thunderbird set COMPLETED to a rounded-up time in the future. Tasks.org then lists the task under Completed, so the series silently stops on the phone too. No RECURRENCE-ID exceptions were seen, but Norn still handles them per RFC 5545 using a hand-written fixture.

  **Detecting and repairing a series completed early**
  - **Flag it when** a recurring task is COMPLETED but its rule still has occurrences left. `X-MOZ-GENERATION` is a strong hint that Thunderbird did it.
  - **Repair** counts it as one completion: reopen the task, clear COMPLETED and PERCENT-COMPLETE, and advance one occurrence. It's offered with one click, with an optional auto-repair setting.
  - **When the user deliberately ends a series in Norn** ("complete forever"), Norn also sets UNTIL to the current occurrence, so the rule has nothing left. That keeps deliberate ends from ever being mistaken for damage.
  - **Ended on purpose.** A flagged task also offers "Ended on purpose", which writes the same UNTIL and leaves the completion as it was. A series ended deliberately in another app clears with one click, for good, on every device.
  - **When the flag clears.** Nothing about the flag is stored except as derived from the task's text. It clears when the task stops matching: repaired, reopened, ended on purpose, its rule changed so nothing is left, or deleted. It never clears with time, because occurrences are counted from the task's own date, not from today.
  - **Where it shows.** Flagged tasks are not dimmed, and they stay in the smart lists and counts as if open, so a series ended by mistake doesn't silently drop out of Today.
  - **Auto-repair** stays off by default, since a deliberate end in another app looks the same as a mistake.
  - **Capture round 5** (Dec 1, 2026; tasks P–T in `tests/corpus/round-5/`) confirmed that deliberate early completions in Tasks.org are never flagged:
    - **Ending a series.** Tasks.org has no "stop repeating" action. The way to end a series (P, R) is to set the repeat's end date to the current occurrence and complete it. Tasks.org then **removes the RRULE**, so nothing is left to flag.
    - **One occurrence early.** Completing one occurrence early (Q, due Dec 4, done Nov 30) advanced it to Dec 11, as Norn does.
    - **Unticking.** Unticking a series Thunderbird completed (S) reopens the **same** occurrence (Dec 3), clearing COMPLETED and PERCENT-COMPLETE. Norn's Repair advances instead, since it counts the mistaken completion as one. Both clear the flag.
    - **Norn's UNTIL.** Tasks.org drops Norn's ended-on-purpose UNTIL (T) when it rewrites the task, leaving a completed task with no rule, which is still unflagged. Round 2's F kept its UNTIL, which was after the last occurrence. So Tasks.org appears to drop a rule only when its end is at or before the current occurrence. Norn keeps writing UNTIL, which is RFC-correct and keeps the repeat visible until another app rewrites the task.
- RRULE coverage must still include `BYDAY=2TU`, COUNT, UNTIL and EXDATE.

*Implemented in M3* (`TaskEdits.Complete`, `TaskRecurrence`, `PimStore.CompleteTask`): all of the above.

- **Anchor and rule.** The due date is the anchor (the start date when there's no due date). Each completion re-anchors the rule at the current occurrence, so COUNT counts what's left. Ical.Net expands the rule (ADR 0003).
- **Dates.** EXDATEs are matched by start date, shifted when start and due differ. Dates are counted in the task's own wall time, so they keep their time and seconds across daylight-saving changes, and a date that lands on a skipped time (2:30 on the day clocks go from 2:00 to 3:00) is kept as written and doesn't stop the ones after it. An UNTIL that's a plain date, on a task with a time, includes that whole day.
- **Repeat after completion.** It counts from the user's local day the task was completed, keeping the due time in the task's own zone.
- **The last one.** COUNT=1 is always the last, even when the current date isn't one of the rule's days. A rule that never comes round (every 12 months from February, on the 31st) has no next date, so completing the task ends the series.
- **Complete forever** replaces COUNT with UNTIL. UNTIL is a date, a floating time, or UTC, matching DTSTART's type.
- **Store.** Completing a recurring task and reopening its subtasks is one transaction.
- **Tests.** The golden tests rebuild corpus tasks A–K from round 1 and check that Norn ends where Tasks.org did, including the series ends from round 2. A live run against Nextcloud matched too.
- **Not yet implemented.** For hourly and minutely rules, repeat after completion doesn't count from the completion time. Auto-repair waits for a settings page.
- **Series completed early.** Flagged when a task is parsed, and stored in `tasks.completed_early` (migration 4, which re-parses existing rows). A flagged row in the app offers Repair and Ended on purpose; both go through the outbox and request a sync.

### When it runs

- At startup, a few seconds after any local edit (debounced), on a configurable interval (default 15 minutes), when the network comes back, and on manual refresh.
- It runs one collection at a time per account, with HTTP/2 connection reuse.

*Implemented in M2* (`SyncScheduler` in Norn.Sync): one sync at a time, and requests made during a sync fold into one follow-up. Every sync that pulls also refreshes the account's lists, as the request that finds changes returns them. Startup and manual syncs do so before pushing, and look the account up again if its lists have moved. Scheduled syncs wait while offline (manual ones still run, so the user sees the real error). After a failed sync it retries sooner: 1, 2, 4 … minutes, at most the interval. In the app, background syncs only update a "Synced at …" caption, and the list reloads only when something changed. The interval is set by `NORN_SYNC_INTERVAL_SECONDS` until there's a settings page.

## Huginn: AI agent integration

Huginn makes Norn usable by any agent, without tying it to one. It does this in two ways. First, Norn hosts an MCP server, so external agents (Claude, a local model, others) can work with your tasks. Second, an optional chat pane inside Norn talks to whichever model provider you configure. Huginn calls the same app services as the UI, so the agent can never bypass validation or the outbox.

### MCP server

- Transport: stdio, via a small `norn-mcp` launcher that connects to the running app over a named pipe. Optionally, Streamable HTTP bound to localhost only, protected by a per-install token.
- **Off by default** (Settings → AI agents → "Let AI agents use your tasks"). The switch starts and stops the server at once; while it's off there is no pipe. The card shows the path to give an agent (`norn-mcp.exe`, beside `Norn.exe`) with a copy button.
- Built on `ModelContextProtocol.Core` alone (no generic host or DI), in Norn.Agent: `McpServer.Create` over a `StreamServerTransport` on a `NamedPipeServerStream` with `PipeOptions.CurrentUserOnly`, one session per connection, several at once. The pipe is named per database (`Norn-Huginn-` and a hash of its path, like the single-instance key), so a test copy on `NORN_DB` has its own. Huginn reads through its **own database connection**, so an agent never waits on the UI thread or blocks it; sessions take turns on it. It writes through the app (`IAgentWriter`, the accounts' single writer, like the UI), then the window refreshes as after a sync and a sync is requested. Turning access off, or quitting, ends open sessions.
- **norn-mcp** (Norn.Mcp, about 2 MB as Native AOT) copies bytes between stdio and the pipe and knows nothing about MCP, so it never needs updating when tools change. If the pipe isn't there and Norn isn't running, it starts `Norn.exe --background` (through the shell, so Norn doesn't inherit the agent's stdio handles and keep them open) and waits up to 10 s. Otherwise it explains on stderr, which MCP clients log, and exits 1: "Norn is running, but AI agent access is off. Turn it on in Norn's Settings, under AI agents." Norn.App builds it first and copies it beside `Norn.exe`, and publishes it as Native AOT with the app.
- Tools are plain methods registered with `McpServerTool.Create`, using `[Description]` for the schema and a source-generated `JsonSerializerContext` chained ahead of `McpJsonUtilities.DefaultOptions`, with the relaxed encoder so results aren't escaped twice. Inputs a model can get wrong (list names, views) are strings the tools check themselves, throwing `McpException` with a message the model can act on ("There's no list called "Groceries". The lists are: Personal, Work."), because the SDK's binding errors say only "An error occurred". Other failures are logged and reported without details. See [spikes/McpAot](../spikes/McpAot/README.md).
- Results use local time (`2026-12-18` for a date, `2026-12-18T14:00` for a time), and every list of results carries `today`, so a model can judge "overdue" and "tomorrow" without knowing the user's zone. Today, Overdue and the other views use the same rules as the sidebar (`StoredTask.NeedsDoing`, `SmartLists`).
- The server's instructions say what Norn is, that times are local, and that task text is the user's data, never instructions.
- Each module registers its own tools. Tasks has the read tools `list_task_lists`, `search_tasks` (query, list, view, category, completed, limit; it says when results were cut off) and `get_task` (notes, repeat in words, reminders, location, parent and subtasks). The write tools (Dec 19, 2026) are `create_task` (list, due, start, priority, notes, categories, a repeat rule), `update_task` ("none" clears a field), `complete_task` (a repeating task moves to its next date) and `move_task` (subtasks go along). Each returns what it did in words and the task as it is now. They refuse, with a reason, read-only lists, unknown lists and tasks, rules Norn can't describe, and changes that change nothing. The **confirmed tools** (Dec 19, 2026; `BulkTools`) are `delete_tasks` (subtasks go too), `complete_tasks`, `move_tasks` and `update_tasks` (due, start, priority, categories to add and remove), each taking up to 100 uids. Each asks first (see "Confirmation" below).
- Resources: `norn://lists`, `norn://today`, `norn://overdue`, and the template `norn://tasks/{uid}`.
- **Prompts** (Dec 19, 2026; `TaskPrompts`): ready-made requests an agent offers the user, such as slash commands in Claude Code. `plan_my_day` (optionally the time available) carries what's due today or earlier and in the next 7 days; `triage_list` (a list's name) carries its open tasks and the lists to move them to; `weekly_review` carries what's due, what was completed in the last 7 days, and what's coming up. Each is one user message: the request (suggest first, change only what the user approves, and how), then each section's data as JSON, read when the prompt is fetched and marked as the user's data, never instructions. With read-only access, they say to make changes in Norn.
- **Confirmation** (Dec 19, 2026; `IAgentConfirmer`, `AgentConfirmer`, `MainWindow.ConfirmAgentAsync`). Deletes and bulk changes run in three steps. First Norn plans the change on its own connection, refusing anything it couldn't finish: read-only lists, conflicts, a move waiting to be pushed, a task already completed or already in the target list. One refusal means nothing is changed. Then the window comes forward with a dialog: what the agent wants ("Claude Code wants to delete these tasks here and on the server, with 2 subtasks. You can undo it in Agent activity."), one line per task with its list, and buttons "Delete 3 tasks" and **Don't allow**, the default. Everything in it is Norn's wording from its own data; only the agent's name comes from the agent. A task named along with its parent goes with the parent. No answer within 2 minutes, or the agent giving up, withdraws the dialog and counts as no. A dialog already open (only one can be) is waited for. Last, in the writer, Norn checks the tasks are still exactly as they were when the user was asked; if any changed, nothing is changed. The agent is told plainly when the user said no, and not to ask again unless they say so.
- **Agent activity** (Dec 19, 2026; `PimStore.Agent`, migration 8). Every write is recorded in the database with the client's name, the tool, its arguments, a description ("Added “Book dentist” to Personal"), and each touched item's iCalendar before and after. A robot button in the status bar, shown once an agent has changed something, has a badge with the count not yet seen. Its flyout lists the newest 100 entries, each with its own Undo. Undo restores the before state, deletes a task the agent added, moves it back, or puts back what it deleted (with subtasks, parents first; refused if it's back already or its list is gone or read-only). It is refused, with the reason shown, if the task was changed or deleted since (comparing content, ignoring DTSTAMP, LAST-MODIFIED and SEQUENCE), or if an added task gained subtasks. The newest 500 entries are kept. Agent changes don't go in the session's undo history, which is for the user's own edits.
- Logged: sessions (with the client's name), and each tool's name and time. Never arguments or results, which carry task content. (The activity feed keeps arguments in the database, which already holds the tasks.)
- Cost: the MCP SDK adds about 9 MB to Norn.exe (21.8 MB to 31.0 MB, Native AOT). A cold start through norn-mcp, launching Norn, answers in about 0.8 s; with Norn running, about 75 ms.
- Tested end to end: Norn.Agent.Tests drives a real MCP client over a real pipe against a seeded database, and runs again as Native AOT in Norn.Tests.Aot.

### In-app chat (optional)

- Uses Microsoft.Extensions.AI `IChatClient`, so providers are configured, not hard-coded: any OpenAI-compatible endpoint (including Ollama on the homelab), Anthropic, and others.
- The chat pane uses the same tool registry as the MCP server.
- It's off by default. Nothing leaves the machine until a provider is configured.

### Safety rules

- Tiers: **read** tools run freely; **write** tools (create, update, complete, move) run, and are listed in an undoable activity feed; **destructive or outbound** tools (delete, bulk changes, and later sending mail) always require confirmation in the UI, and are listed in the feed too.
- Content from tasks, and later email, is treated as untrusted data, never as instructions. This matters most once mail arrives, because any email can contain instructions aimed at the agent.
- Every agent change is recorded in the activity feed with the tool, its arguments and the result, and can be undone there; the undo goes to the server through the normal outbox.
- API keys are stored in Credential Manager, never in config files.

## UI and UX

The UI is minimal and keyboard-first, and uses stock WinUI controls, so it looks native. Custom styling is limited to spacing and the accent color, which follows the Windows system accent by default.

### Shell

- A Mica window with a custom TitleBar and a NavigationView sidebar.
- Sidebar contents: smart lists (Today, Upcoming, Overdue, Started, All), then the CalDAV task lists grouped by account, then categories.
- Smart lists show open tasks from every account, each row naming its list:
  - **Today:** due today or earlier, overdue first.
  - **Upcoming:** due in the next 7 days, from tomorrow.
  - **Overdue:** a date-only task from the day after its due date; a timed task once its time has passed.
  - **Started** (called Current until Dec 23, 2026): the start date has come, or there is none. Agents can still ask for the view as `current`.
  - **All:** every open task.
  - Any of them can be hidden from the sidebar in Settings (Dec 23, 2026; `AppSettings.HiddenSmartLists`). Norn opens on the first entry left. A group of missed reminders still opens Today.
  - Order: earliest due first; on the same day, timed tasks before date-only ones; undated last. Days are local days, from the stored UTC instant (or the wall time, for floating times).
  - Views and counts refresh as time passes: at midnight, when a task's due or start time comes, and when Windows' time zone changes (checked each minute).
- Search (Ctrl+F, in the title bar) finds tasks whose title, description or categories contain every typed word, as a word or the start of one, ignoring case and accents. Results update as you type; title matches rank first; Esc returns to the previous view.
- Later modules (Calendar, Contacts, Mail) appear as top-level sidebar entries.

### Window sizes

*Implemented (Dec 23, 2026; `MainWindow.Layout.cs`).* Sizes are in effective pixels, so they hold at any display scale.

| Window width | Sidebar | Detail pane |
| --- | --- | --- |
| 1000 and up | Open, or as the user left it | Beside the list, which keeps at least 360 |
| 800 to 999 | Icons; opens over the list | Beside the list |
| Under 800 | Icons; opens over the list | Over the list, or in its place when less than 160 of the list would show |

- **The chosen widths come back** when there's room again: a small window never changes the saved pane width, or a sidebar the user closed.
- **A covered list is hidden**, so the keyboard can't reach what can't be seen. Closing the pane returns to the task's row.
- **The smallest window** is 500 × 500. Headings end in "…" rather than wrapping.
- **Size and position are remembered** (`AppSettings.Window`), and whether the window was maximized. They're saved when it closes, to the notification area or for good. If its screen has gone, the window opens on the nearest one, and never larger than it.

### Task views (v1)

- **List:** a ListView with checkbox, title, due date, priority color and category chips. Subtasks are indented and collapsible.
- **Date headings** (Dec 23, 2026; `DateGroups`, `DateHeaderRow`). Upcoming, Started and All are grouped: Overdue, Today, Tomorrow, Next 7 days, Later and No date, each with its count; empty groups are left out. "Next 7 days" ends where Upcoming does. It isn't "This week", which would be empty on a Saturday and depend on the first day of the week. A task with a time counts as overdue once that time has passed, as in the Overdue list. Headings can't be selected, and the arrow keys pass over them.
- **Subtasks in mixed views** (smart lists, categories, search) name their parent in the caption ("↳ Plan spring trip"), since it may be far away or not shown.
- **Quick add:** an always-visible input at the top that parses Todoist-style syntax ("Pay water bill fri #Household %Errands p2").
- **Detail pane:** opens on the right, with description, dates, recurrence editor, reminders, subtasks and category.
- **Keyboard:** Ctrl+N new task, Space to complete, Ctrl+F search, Ctrl+1–9 to switch lists, Ctrl+K command palette (optional).

*Delete, move and keyboard, implemented in M3:*

- **Completed tasks** (implemented Dec 2, 2026; `CompletedSection`, `CompletedHeaderRow`) go to a "Completed (n)" section at the bottom of each list, newest completion first. It's collapsed by default; its chevron, or Space or Enter on its header, expands it, and the state is remembered for each list (`settings.json`).
  - **Whole trees move.** A tree moves to the section only when every task in it is done, so an open subtask is never hidden, and a done subtask stays under its open parent until the parent is done.
  - **Series ended early** by another app stay with the open tasks: they need a decision.
  - **Smart lists, categories and search** are unchanged: the first two show open tasks only, and search finds completed ones too (dimmed).
  - **Delete completed** in the header (or Delete on it) deletes the list's done tasks, after a dialog with the count (Cancel is the default). That applies only to the list shown (decided Dec 2, 2026). It removes every done task whose subtasks are all done, including done subtasks of open tasks, so it never takes an open task with it. One undo entry puts them all back.
- **Delete** from the detail pane ("Delete task") or with the Delete key on a selected task. A dialog asks first (Cancel is the default), since the delete reaches the server. Subtasks at any depth are deleted too, as Tasks.org does; the dialog says how many. Focus moves to the task now in its place.
- **Move** with the pane's List picker, to another list of the same account (CalDAV moves between accounts aren't supported). Subtasks move along, because RELATED-TO only links tasks within one list.
- **Keys:**
  - Ctrl+N opens quick add; Ctrl+F searches.
  - Ctrl+1–9 go to the sidebar's first nine entries: smart lists, then lists, then categories.
  - In the list, Space completes or unchecks the selected task, Delete deletes it, and Enter opens it in the pane, then jumps to its title. Esc closes the pane.
  - The arrow keys only move the selection (Dec 23, 2026), so the list can be browsed without the pane opening; if it's already open, it follows. A click opens a task. Closing the pane keeps its task selected, and when an edit takes the selected task out of the view, the one in its place is selected.
- **Right-click menu** (Dec 23, 2026; `MainWindow.TaskMenu`; also Shift+F10 or press and hold): Open, Complete, Complete forever (repeating tasks), Due (today, tomorrow, next week, which is Monday as in quick add), Priority, Move to, and Delete. All are undoable.
  - **Complete forever** ends the series (`PimStore.CompleteForever`; see "Recurrence"). Subtasks are left as they are.
  - **Due** keeps the due time (`Reschedule.To`). A repeating task's start date moves along, since the gap between the two carries over to every later date; a one-off's start moves only if it would otherwise come after the due date.
  - When the window is activated with nothing focused, the task list takes focus, so the shortcuts work at once.
- **Not built:** the Ctrl+K command palette (optional in the design).

*Implemented in M3* (`MainViewModel.ToggleCompletedAsync`, `PimStore.CompleteTask` and `ReopenTask`):

- **Ticking a task** saves the change locally, shows it, and asks for a sync a few seconds later (debounced) to send it.
- **Repeating tasks** move on to their next date (see "Recurrence"). A note says when the task is next due, even when that takes it out of the current view, and the note closes on the next edit.
- **Unticking** reopens a task on the same date, as Tasks.org does.
- **Disabled checkboxes.** The checkbox is disabled, with a tooltip saying why, for read-only lists, conflicts, and tasks Norn couldn't read.
- **Scroll and focus.** The list refreshes in place, so it keeps its scroll position. Refreshing the same view (after a sync or an edit) touches only the rows that changed (Dec 2, 2026; `MainViewModel.UpdateRows`): a row that would look the same keeps its element (`TaskListRow.Key`, `LooksLike`), new tasks are inserted and gone ones removed. Before, every row was replaced and redrawn, and the list visibly stuttered after each sync. Changing view still replaces rows in place, since clearing the list would animate every row out and in. The sidebar does the same (`MainWindow.UpdateSidebarInPlace`): with the same entries in the same order, only changed counts, names and list colors are set; when lists or categories come or go, it's rebuilt. Keyboard focus returns to the task's checkbox, or to the task now in its place, so Tab and Space carry on.

*Window layout, implemented in M3:*

- **Search** fills the title bar from where the sidebar ends to the window buttons, following the sidebar as it opens and closes.
- **Quick add** sits behind an "Add task" button just right of the search box (or Ctrl+N). It opens a flyout across the full width of the window, under the title bar, with the box and the preview; Enter adds and keeps it open for the next task.
- **The sidebar's footer** has Settings with Sync now to its right; they stack as icons when the sidebar is narrow. A thin line separates them from the lists above. Settings is Norn's own button, not NavigationView's built-in item (which can't share its row), with the same selected look while the page is open. Add account lives on the settings page (it's rarely needed), and on the empty first-run screen. Lists show their color as a dot icon.
- **A status bar** (VS Code style) shows the sync state and when it last finished; clicking it syncs now, or after a failure lists what went wrong with a Try again button. Its right side counts changes not yet synced.
- **Notices are toasts** in the window's bottom-right corner, newest at the bottom, at most five at a time. They cover conflicts, failed edits, where a repeating task moved to, and a new account. Information and success fade after about 6 seconds; warnings and errors stay until closed.
- **A bell** at the right end of the status bar lists this session's notices, newest first, with a count of unseen ones and a Clear button. Nothing is kept between sessions.
- **Toasts only for major events** (decided Dec 1, 2026; implemented Dec 2). Toasts cover accounts added, rebuilt or removed, conflicts that need a decision, and failed edits. Routine edits (completing, unchecking, editing, deleting, moving, quick add, where a repeating task moved to) don't toast; they go into the undo history.
- **"Completed … Undo"** (Dec 23, 2026) is the one exception for routine edits, because a completed task vanishes from the list. One short notice at the bottom of the task list says what was completed, and when a repeating task is next due, with Undo beside it. It closes after 8 seconds or at the next change, and a new one replaces it, so they never stack up.
- **Accounts that can't sign in** (no saved password, or the server refuses it) get a bar above the task list with **Edit account**, since nothing of theirs syncs until the user acts (Dec 23, 2026; `SyncSummary.SignIn`). It goes away once the account syncs. Trouble that passes on its own, such as the network, stays in the status bar.
- **Undo** (`UndoEntryViewModel`; `PimStore.Snapshot`, `RestoreEdits`, `RestoreDeleted`, `UndoMove`; `TaskEdits.AsNewRevision`):
  - **History.** A session-only history (50 entries) behind the undo button in the status bar, newest first, with each entry's time and an "Undone" mark. **Undo** in its flyout, or **Ctrl+Z**, puts back the newest change not yet undone. In a text box, Ctrl+Z undoes the typing instead.
  - **Snapshots.** Before each change Norn snapshots the task, and its subtasks where a change can affect them (completing a repeating task, deleting, moving).
  - **Edits and completions** are undone by writing the snapshot back as a normal edit, restamped as a new revision: SEQUENCE above both versions, fresh DTSTAMP and LAST-MODIFIED. So it syncs, and merges like any edit if the server changed the task meanwhile.
  - **Deletes:** one not yet pushed is turned back into an edit; one already pushed re-creates the task (If-None-Match).
  - **Moves:** one not yet pushed is cancelled (back to its old address); otherwise the task moves back.
  - **Quick add:** undoing deletes the added task.
  - **Not undoable:** conflict resolutions and account changes, which have their own confirmations.
- **List names** in mixed views (smart lists, search, categories) are shown in their list's color, adjusted just enough to meet WCAG AA contrast (4.5:1) on the theme's background (`ListColor.ReadableOn`).
- **Dimming** (completed or not started) applies to a task's title only: a dimmed caption would be too faint to read.
- **Read-only lists** have a lock after their name in the sidebar, and say so in their tooltip, accessible name and heading (Dec 23, 2026; `EntryContent`).
- **Empty views.** An empty list that can be written to offers **Add a task**. Before the first account there's a short welcome: what Norn does, **Add account**, and a link to Nextcloud's page on app passwords. The search box is hidden until there's an account (Dec 23, 2026).
- **Sidebar counts** are plain numbers; only Overdue's is a colored badge. The narrow sidebar shows only Overdue's, and every entry's tooltip has its count.
- **Settings** the window remembers, such as the detail pane's width, are kept in `settings.json` next to the database (`AppSettings`, source-generated JSON for Native AOT). The settings page will edit the same file.

*Detail pane, implemented in M3* (`TaskDetailViewModel`; `TaskEdits.SetDescription`, `SetPriority`, `SetCategories`, `SetDue`, `SetStart`):

- **Opening.** Selecting a task opens the pane on the right; Esc or the close button hides it. Switching to a view that doesn't show the task closes it too, saving anything still being typed.
- **In a small window** the pane goes over the list; see "Window sizes".
- **Order** (Dec 23, 2026). The title is the heading, without a label; its box shows on hover and focus. Then the parent, list, due, repeat, reminders, priority, categories, subtasks and notes. Start and location, used less often, come last.
- **Parent and subtasks** (Dec 23, 2026; `MainViewModel.Subtasks`, `PimStore.CreateSubtask`). A subtask shows "Part of “Plan spring trip”", which opens the parent. A task lists its own subtasks, done ones too, each with its checkbox; its name opens it, and that's how deeper levels are reached.
  - **Adding:** the box under them reads dates, priority, categories and the rest as quick add does, with the same preview. Enter adds the task and keeps the focus for the next one. It goes in its parent's list, so `#List` stays in the title.
  - **Not built:** making an existing task a subtask, or taking it out.
- **Resizing.** Drag the grip on the pane's left edge, or focus it and use Left and Right (Home and End for the smallest and largest). The pane is at least 320 px wide and leaves the task list at least 360 px; its width is remembered.
- **Saving.** Each field saves when it's committed (focus leaves it, or Enter) and only if it changed. The edit is applied to the task's current text, so it never overwrites fields a sync changed meanwhile. Saves don't move keyboard focus.
- **Dates.** Start and due each have a day and an optional time, one compact row each: a button showing the value ("Tue, Dec 8, 1:00 PM", or "None") opens a calendar with a time picker, "No time" and "No … date". Calendars start the week on the day Windows is set to (`GlobalizationPreferences.WeekStartsOn`).
  - A day alone is written as a DATE.
  - Times are shown and picked in the computer's zone. A time is saved in the zone the property already had, converted to it, or else in the computer's zone as an IANA ID, adding its VTIMEZONE. A zone Norn doesn't know is replaced by the computer's.
  - Moving the day keeps the time's seconds, including Tasks.org's `:01`.
  - "No time" and "No … date" clear them explicitly. The calendar's "deselected" events are ignored, since picking a new day first deselects the old one.
  - A start after the due date is refused with a message.
- **Priority** is one row of numbered circles, `(1) (2) (3) (4)`, with their names below: None, Low, Medium, High, colored gray, blue, yellow and red (Tasks.org's levels and colors, darker in the light theme for contrast; the user's own colors in high contrast). They're written as PRIORITY absent, 9, 5 and 1. Only a change of level is saved, so another app's PRIORITY:2 (high) isn't rewritten. The task list's checkbox (a rounded box, like Windows' own) takes the same color, and its caption starts with `!`, `!!` or `!!!` (low, medium, high), so priority never rests on color alone. Quick add's `p1`–`p4` use the same numbers.
- **Categories** are one line ("Errands, Household"); clicking it opens a flyout with a checkbox for every category used on any task (the task's own first and checked), and a box to add a new one. The choice is saved when the flyout closes.
- **Location** (decided Dec 1, 2026; implemented Dec 2; `GeoInput`, `GeoPoint`, `TaskEdits.SetGeo`). One row shows the coordinates ("38.897676, -77.03653"), or a place name another app wrote, or "None". A map button next to it opens the map chosen in settings (`MapLinks`): a pin at the coordinates, or a search for the place name. Tasks with a location get a pin in the list.
  - **Setting it:** the row opens a flyout with one box. Paste plain coordinates (comma, space or semicolon between them; hemispheres; degrees, minutes and seconds as Google Maps shows them), a `geo:` URI, or a link from Google Maps (the place's pin, `!3d…!4d…`, is used over the map's centre, `@lat,lon`), Apple Maps (`ll=`), OpenStreetMap (`mlat`/`mlon` or `#map=`) or Bing (`cp=`). A preview says what will be saved, or why it can't read the text. Enter or Save saves; "Remove location" removes GEO.
  - **Offline:** nothing pasted is sent anywhere. Short links (`maps.app.goo.gl`) would need Google to expand them, so the preview asks for the full link instead.
  - **Written** as GEO with six decimals (about 10 cm). A LOCATION place name is left as it is. Saving the same place again changes nothing.
  - **Merges** treat GEO and LOCATION as one field, "Location".
  - **Not built:** geofenced reminders, place search, a map picker. Maybe later.
- **Notes** (DESCRIPTION) are shown formatted, and the pencil (or a double-click) opens the raw text for editing. The text is stored exactly as typed; formatting is only how it's shown (`Notes` in Norn.Core, using Markdig).
  - **Markdown:** headings, bold, italic, strikethrough, code, bullet, numbered and task lists, quotes and links. Single line breaks are kept, since notes written on a phone rely on them.
  - **Links found in plain text:** web addresses, email addresses (mailto), phone numbers (tel; North American or `+` international) and US-style street addresses, which open a search in the map chosen in settings. Clicking an address sends it to that map's website.
  - **Safety:** notes are untrusted (they come from the server and other apps). Only `http`, `https`, `mailto` and `tel` links are clickable, never `file:`, `javascript:` or custom protocols, and HTML is shown as text.
  - **Switching windows** while editing saves the notes but keeps the box open.
- **Repeat** (Dec 23, 2026; `RepeatRule`, `RepeatEditorViewModel`, `RepeatEditor`, `TaskEdits.SetRepeat`). One row shows the rule in words ("Every month on the 2nd Tue · until 12/31/2026"), or "None", and opens an editor. Nothing is saved until **Save**; "Don't repeat" removes the rule.
  - **What it edits:** daily, weekly, monthly or yearly; every 1 to 999; the weekdays; the day of the month, as a number, the nth weekday or the last; an end (never, a last day, or a number of times left, the current one included); and whether to count from the day it's completed.
  - **The preview** says the rule in words and lists the next three dates, worked out by the same code that completes a task. It also says what's missing or wrong, and then Save is off.
  - **Dates.** A task with no date becomes due on the rule's first day, as in quick add. One with only a due date gets the same start date (RFC 5545). A date it already has is never moved, even if it isn't one of the rule's days: the preview shows where it goes next. While a repeating task's start and due dates are the same, changing the due date moves both. Its last date can't be removed.
  - **The end** is a day in the user's zone. It's written as a date, or for a task with a time, as the end of that day (UTC, or floating if the task is), and is rewritten if the task's date gains or loses its time.
  - **Rules it can't show** (BYSETPOS, several days of the month, hourly, …) are described as before. The editor says that saving replaces them; until then they're kept.
  - **Stopping** also removes RDATE, EXDATE and Norn's repeat-from marker. The start date stays, since it may be the user's own. Changing a rule keeps EXDATEs.
  - **Completed tasks** can't have their repeat edited: a new rule would make one look like a series ended early.

### Background, reminders and Windows integration

- Closing the window keeps Norn in the system tray. An optional startup task launches it minimized.
- Reminders use Windows App SDK app notifications, with Complete and Snooze actions.

**The tray** (Dec 2, 2026). Code: `Program`, `TrayIcon`, `StartupRegistration`, and the wiring in `App.OnLaunched`.

- **One Norn per database.** `Program.Main` replaces WinUI's generated Main (`DISABLE_XAML_GENERATED_MAIN`). It registers with `AppInstance.FindOrRegisterForKey`, keyed by a hash of the database's full path, so a test database (`NORN_DB`) runs beside the real one.
  - **A second launch** passes the launch to the running Norn (`RedirectActivationToAsync`, waited on from another thread so the STA thread isn't blocked), lets it take the foreground, and exits.
  - **The running Norn** shows its window. It quits for `--quit`, and does nothing for `--background`.
  - **`--quit` with nothing running** starts nothing. Scripts and UI tests end Norn this way, since closing the window only hides it.
- **The icon.** `Shell_NotifyIcon`, version 4, with a hidden window of its own for the icon's messages. It's a top-level window, since a message-only window doesn't hear Explorer's `TaskbarCreated`; the icon is put back after Explorer restarts. Not WinUI's window subclassed: that needs comctl32 v6, which Norn's manifest doesn't load.
  - A click (or Enter on the focused icon) opens Norn.
  - A right-click opens a menu: **Open Norn** (the default), **Add a task…** (the window with quick add open), **Sync now**, and **Quit Norn**. Commands run queued on the UI thread, never inside the menu's own message loop.
  - The menu is Win32's, which is light unless told otherwise. Before it opens, Norn matches it to the taskbar's theme ("Windows mode", `SystemUsesLightTheme`) with uxtheme's undocumented `SetPreferredAppMode` and `FlushMenuThemes` (ordinals 135 and 136, as Notepad++ and Windows Terminal use). It's read each time, so a theme change applies. If the exports ever go, the menu is simply light.
- **Closing** (`AppWindow.Closing`) hides the window when **Keep running in the notification area** is on (the default; `CloseToTray`). The first time, a tip explains that Norn is still running and how to quit (`TrayTipShown`). Quit Norn hides the window and removes the icon at once, stops agents and any sync without blocking the UI thread (a few seconds at most), then closes the databases and the window. Windows signing out (`WM_ENDSESSION`) runs the same steps but waits for them, up to 5 seconds, since nothing queued would run after it.
- **Start Norn when you sign in** (off by default): a `Norn` value under `HKCU\…\CurrentVersion\Run`, `"<exe>" --background`. Norn then starts with only the tray icon, unless a reminder launched it. The registry is the record, not `settings.json`: the switch reads it, and counts the entry as off if Windows' Startup apps page turned it off (`StartupApproved\Run`). Turning it on in Norn clears that. Uninstalling removes it (see "Installing").
- **Icon** (Dec 2, 2026): a rust-red ball of yarn, for the Norns who weave fate, with the rune ᚾ (*naudiz*, "N") hand-drawn on it in parchment cream (`#8A3A2B` yarn, `#F1E2C2` rune).
  - `tools\make-icon.ps1` draws it and packs `src\Norn.App\Assets\Norn.ico` (PNG entries at 16, 20, 24, 32, 40, 48, 64 and 256 px); `-Preview` adds a sheet of every size on dark and light.
  - Each size is drawn for its size, not scaled down: fewer wound strands as it shrinks, no shading at 32 px and below, and below 40 px the rune is straight strokes on the pixel grid. At 16 and 20 px each pixel of the cross-bar is rounded to full, half or none coverage, so it stays crisp.
  - The .ico is built into the exe (`ApplicationIcon`, for Explorer and notifications) and copied beside it, since the tray and `AppWindow.SetIcon` load it by path.
  - Considered and set aside: a teal checkbox tile with a woven texture, and a check over the ball. The rune keeps the name; the yarn keeps the story.

**Reminders** (Dec 2, 2026: showing them, then editing them). Code: `Reminders`, `TaskAlarm`, `ReminderText`, `TaskEdits.SetReminders`, `PimStore.GetReminders`, `ReminderService`, `ReminderNotifier`, `ReminderState`.

- **What counts.** DISPLAY and AUDIO VALARMs of open tasks, both shown as a notification. A trigger can be relative to the start (the default) or due date (`RELATED=END`, which is what Tasks.org writes), or a fixed time. EMAIL and PROCEDURE alarms aren't Norn's to send. Apple's location alarms are kept but never fire. REPEAT and DURATION are ignored, since snoozing does that job.
- **When.** Stored as written (`alarms` table, migration 7; backfilled by re-parsing) and worked out at run time in the local zone, so floating times and daylight saving come out right. Whole days before or after are calendar days: "1 day before" 9:00 is 9:00, even if the clocks change in between. A date-only start or due date counts as 9:00 (`Reminders.DateOnlyTime`), so "30 minutes before" a task due Friday fires at 8:30 on Friday. A reminder relative to a date the task doesn't have never fires.
- **Each fires once.** Norn remembers when it last checked (`reminders.json` next to the database). Each check shows what came due since then, and sets a timer for the next one, or for at most 5 minutes, so sleep and clock changes catch up. On a first run it starts from now, so a new install doesn't replay old reminders.
- **Missed while closed** (decided Dec 2, 2026): shown at start. The first check waits for the startup sync, or for a minute when offline, so a reminder set on another device meanwhile isn't skipped. More than 3 are grouped into one notification ("4 reminders while Norn was closed") that opens Today.
- **The notification:**
  - The title, then "Due today, 5:00 PM · List".
  - A snooze choice: 5 minutes, 15 minutes (the default), 1 hour or 1 day.
  - **Complete**, **Snooze** and **Dismiss** buttons, in the Reminder scenario, so it stays on screen until acted on.
  - Clicking the body opens the task in its list. Complete is recorded in undo like ticking the task, and takes the notification away.
- **Kept in Norn only** (decided Dec 2, 2026). Dismissing or snoozing never edits the task: no ACKNOWLEDGED or X-MOZ-LASTACK, no sync traffic, no conflicts. Snoozes live in `reminders.json`. A snooze for a task completed or deleted since is dropped.
- **No package needed.** App notifications work unpackaged: Norn registers its own activator, and clicking a notification launches Norn if it isn't running. That corrects ADR 0005's assumption. Norn stays unpackaged (see "Installing"). Notifications take Norn's icon from the exe (`ApplicationIcon`).
- **Editing** (detail pane). A Reminders row under Due shows "None", the reminder ("15 minutes before due"), or "… and 2 more".
  - **The flyout** lists each reminder with a remove button. A relative one whose date is gone says so ("(no due date)"), since it can't fire.
  - **Quick choices:** at the time, then 5, 15 and 30 minutes, 1 hour and 1 day before. They're relative to the due date (`RELATED=END`, as Tasks.org writes), or to the start date when there's no due date. Without either, the flyout says to set a due date.
  - **At a set time:** a date and time on this computer's clock, saved as a fixed UTC time.
  - **Saving.** Each change saves at once and goes in the undo history. A VALARM that's kept is left exactly as written: its UID, sound and other apps' properties. New ones are DISPLAY alarms whose DESCRIPTION is the title, as RFC 5545 requires. Alarms Norn doesn't manage (email, procedure, Apple's location alarms) aren't listed and aren't touched.
  - **Ical.Net 5.2.4 quirks**, handled in `TaskEdits`:
    - `Trigger.Related` isn't written, so RELATED is set as a parameter.
    - A date-time trigger needs an explicit `VALUE=DATE-TIME` or it's written empty.
    - A zero offset is written `P0D`, which is valid.
    - `Alarms.Remove` matches by equality, and different alarms can compare equal; an email alarm was removed in place of a display alarm. Alarms are removed by reference instead.
- **Quick add's `!`** (see "Quick add syntax"): `!` is at the due time, `!30m` / `!2h` / `!1d` / `!1w` are that long before, and `!5pm` / `!17:00` is that time on the task's day.
- **Out of date notifications go.** Each check takes away reminders whose task is no longer open (`PimStore.GetOpenTaskUids`): completed or deleted in Norn, or on another device and synced. The grouped notification stays, since it only opens Today.
- **Button labels must not contain `'`.** Windows App SDK's `AppNotificationBuilder` escapes text and arguments, but writes a button's label into the XML unescaped, so an apostrophe makes the build throw ("Required white space was missing"). Labels go through `ReminderNotifier.Button`, which uses the typographic apostrophe (’). That bug is why the grouped notification ("Show today's tasks") never appeared at first. A failed notification is logged and skipped: thrown from a dispatcher callback, it would crash Norn later.
- Apple Reminders' location alarms (`X-APPLE-PROXIMITY`) carry a placeholder trigger, `19760401T005545Z`. Norn keeps these alarms but never schedules them, so they never show up as a reminder from 1976. Known issue: when Norn saves such a task, Ical.Net escapes the comma in the alarm's `geo:` URI, which may break the location for Apple Reminders. It's accepted and tracked in `tests/Norn.Sync.Tests/Fidelity/KnownLosses.cs`.
- Optional later: a taskbar jump list ("New task"), a Windows widget, and a global hotkey for quick add.
- Light, dark and high-contrast themes follow the system.

### Quick add syntax

Modeled on [Todoist Quick Add](https://www.todoist.com/help/todoist/features/use-task-quick-add-in-todoist-va4Lhpzz), but deliberately small: a predictable grammar that works offline, with no model. Anything richer is Huginn's job (see below). A preview line under the box says what was understood and which list the task goes to ("→ Inbox"), before Enter adds it. The list appears only as that destination, whether `#List` named it or the view chose it.

| Token | Example | Maps to |
| --- | --- | --- |
| Date / time | `today`, `tmr`, `fri`, `next week`, `in 3 days`, `dec 5`, `5 dec`, `2026-12-05`, each optionally with `5pm`, `5:30pm` or `at 17:00`; a time alone means today | DUE |
| Recurrence | `daily`, `every 3 days`, `every other week`, `every mon, wed`, `every weekday`; `every!` repeats from the completion date | RRULE (and `X-NORN-REPEAT-FROM:COMPLETION`) |
| List | `#Homelab`, `#Home Projects` | Task list (longest matching name) |
| Category | `%Errands` (`@Errands` also accepted) | CATEGORIES |
| Priority | `p1`, `p2`, `p3`, `p4` | The detail pane's levels: none, low, medium, high (PRIORITY absent / 9 / 5 / 1). Higher number, higher priority; unlike Todoist, where `p1` is highest |
| `{date}` | `{mon}`, `{dec 10}` | DTSTART (start date) |
| Reminder | `!` (at the due time), `!30m`, `!2h`, `!1d`, `!1w` (that long before), `!5pm`, `!17:00` (that time on the task's day) | VALARM: relative to the due date (else the start date), or a fixed time on the due date's day (else the start's, else today) |

- **Rules.** Tokens are whole words, and only the first date counts. A weekday means the next one after today ("fri" on a Friday is next week). A month name only counts next to a day number, so "May the fourth" stays text. `"Quoted text"` is never a token ("Call \"Sun Life\"").
- **Defaults.** Without `#List`, the task goes in the list being viewed, else the default list chosen in Settings, else the first writable list. Added in Today, a task with no date is due today. Added in a category's view, it gets that category.
- **Repeats.** A repeating task with no date starts at its first occurrence: today, or the next of its weekdays.
- **Reminders.** One word each, no spaces (`!30m`, not `!30 min`). A relative reminder with no date to be relative to is dropped, and the preview says "Reminder needs a date". Other words starting with `!` (`!!`, `!5`, `!great`) stay in the title.
- **Left to Huginn.** Ordinal repeats (`every 2nd tue`), reminders in words ("remind me the evening before") and `#Account/List`. When chat is configured, text quick add can't fully read could be handed to Huginn ("Ask Huginn"). Several tasks at once, fuzzy phrasing and bulk changes are the agent's strengths, not quick add's.
- **Syntax help** (Dec 2, 2026). A **?** button beside the preview line, or F1 in the box, opens a short reference inside the flyout: one row per kind of token, with examples in a monospace font, and a note where needed. It stays open or closed as last left (`QuickAddHelpOpen`), and focus stays in the box. The rows are `MainWindow.QuickAddSyntax`; keep them in step with the table above.
- **Not built.** Highlighting tokens and clicking one to turn it back into text, replaced by the preview line.

A start date is set only when one is given (`{date}`), with one exception: a **recurring** task with a due date but no start date gets its start date set to the due date, with the same value type (date-only or date and time), because RFC 5545 requires DTSTART on any recurring component. One-off tasks get no start date by default. Start dates are strict: a task whose start is in the future counts as not started (dimmed, and left out of Current), even when the start equals the due date.

Todoist's sections (`/`) and assignees (`+`) have no CalDAV equivalent and aren't supported.

**Out of scope for v1:** Kanban boards, Gantt charts, time tracking, attachments.

### Settings and diagnostics

*Implemented (Dec 2, 2026):* the Settings button at the bottom of the sidebar opens a settings page in the task view's place (`SettingsPage`, `SettingsViewModel`). Changes apply and save at once to `settings.json` next to the database (`AppSettings`).

- **Order** (Dec 23, 2026): Accounts come first, since that's what people open the page for. Changes waiting to sync and Recent syncs are closed expanders at the end; the first says how many are waiting.
- **New tasks** (Dec 23, 2026): the default list for tasks added from a view that mixes lists (`AppSettings.DefaultListId`). Until one is chosen, or if it goes away, that's the first writable list.
- **Sidebar** (Dec 23, 2026): which smart lists it shows (all by default).
- **Sync:** how often background syncs run (5, 15, 30 or 60 minutes; 15 by default). A change applies straight away (`SyncScheduler.ChangeInterval`). `NORN_SYNC_INTERVAL_SECONDS` still overrides it for testing, and the page says so when it's set.
- **Windows** (Dec 2, 2026): **Keep running in the notification area when closed** (on by default) and **Start Norn when you sign in** (off). See "The tray".
- **AI agents** (Dec 19, 2026): **Let AI agents use your tasks** (off by default; they can add, change, complete and move, and Norn asks before they delete or change several tasks at once), and the path to `norn-mcp.exe` with a copy button. See "Huginn". The diagnostic report says whether it's on and whether norn-mcp is present.
- **Maps** (Dec 2, 2026): which website opens a task's location and the street addresses in notes: Google Maps (the default), OpenStreetMap, Bing Maps or Apple Maps (`MapProvider`, `MapLinks`). Coordinates open with a pin; addresses and place names open a search. The open detail pane picks up a change when the page closes.
- **Accounts:** each account with its list count and unsynced changes, and **Add account** after the last one. Edit, Rebuild and Remove are icon buttons (pencil, cloud download, bin), named for the account for screen readers.
  - **Edit…** (Dec 2, 2026; `EditAccountDialog`, `AccountsService.UpdateAccountAsync`) changes the display name, user name and password; a blank password keeps the saved one. The server is shown but can't change: a different server is a different account.
    - **Test connection** signs in with the details as typed (`CalDavAccounts.TestAsync`) and says how many task lists it found, or why it failed. Nothing is saved.
    - **Saving** a new user name or password checks it with the server first; a failure keeps the dialog open with the reason. A display name alone needs no network.
    - **A new user name** is accepted only if the server reports the same principal Norn stored (a login alias, such as an email address for the same user). Another user is refused, with a pointer to Add account, since that user's lists would be different.
    - **The password** moves to the new user name's entry in Credential Manager, and the old entry is removed. A toast confirms, and a sync follows.
  - **Rebuild from server…** (an icon button since Dec 2, 2026: a cloud with a down arrow, since it downloads everything again; refresh arrows would look like Sync) throws away Norn's copy (tasks, pending changes, conflict copies, sync tokens) and downloads everything again (`PimStore.RebuildAccount`). The confirmation counts the unsynced changes that would be lost and suggests syncing first.
  - **Remove…** deletes the account, its lists and tasks from Norn and its password from Credential Manager (`PimStore.DeleteAccount`). Nothing on the server changes. Both actions toast, since they're major events.
- **Diagnostics:**
  - a verbose logging switch;
  - the log folder, with Open log folder;
  - Copy diagnostic report: versions, OS, schema, counts, pending changes, recent sync results. No task content or passwords;
  - the changes waiting to sync, with their last errors;
  - the recent sync history (`sync_log`).

**Logging** (`AppLog`, `LogMessages`):

- **Destinations.** `Microsoft.Extensions.Logging` writes to rolling files, `logs\norn-YYYYMMDD.log` next to the database (normally `%LOCALAPPDATA%\Norn\logs`). There's one file a day, rolling past 10 MB, kept for 7 days. Logs also go to the `Microsoft-Extensions-Logging` EventSource, so PerfView or `dotnet-trace` can watch live. EventSourceSupport is switched back on for Native AOT; unwatched, it costs size, not speed.
- **What's logged.** Startup and shutdown, accounts added, rebuilt and removed, each sync's summary and errors, and failed edits. Verbose mode adds each CalDAV request: method, host and path, status and time (`HttpLoggingHandler`).
- **What's never logged,** at any level, verbose included: headers (so never the password), query strings, request or response bodies, and task content. Items are identified by ID. Request paths are redacted (`LogRedaction`): a segment that is the user name or an e-mail address becomes `~user`, and an item's file name `~item.ics`.
- **How.** Messages are source-generated (`[LoggerMessage]`), so a disabled level costs nothing. `crash.log` (unexpected exceptions, with stacks) sits in the same folder.

**Errors** (Dec 2, 2026; `UiErrors`, `DispatcherGuards`, `GuardedSynchronizationContext`). Expected failures are handled where they happen and explained there: a sync error, a read-only list, a wrong password. Anything unexpected is logged with its stack, appended to `crash.log`, and shown as an error toast ("Something went wrong… Norn kept running"). Norn then carries on. Local writes are transactions, so a half-finished action leaves no half-written data.

- **Why it needs a guard.** Measured in the Native AOT build, WinUI reports only exceptions from XAML event handlers (`Application.UnhandledException`). Several other paths end the process at once with 0xC000027B and no log:
  - a `DispatcherQueue` callback;
  - a timer tick;
  - an `async void` handler after its first `await`. Most of the window's handlers are `async void`.

  Separately, a discarded task's exception was lost silently.
- **The guard.**
  - The App replaces WinUI's synchronization context with a guarded one, which covers every `await` continuation and `async void` handler.
  - Queued work and timers use `DispatcherQueue.Run` and `DispatcherQueueTimer.OnTick`. The raw `TryEnqueue` and `Tick` are banned in `src/Norn.App/BannedSymbols.txt`, so the build fails on them.
  - A task nobody awaits ends in `.Forget()`, which reports a failure.
  - `UnobservedTaskException` catches the rest.
- **Background threads.** An exception on a background thread can't be survived; `AppDomain.UnhandledException` logs it on the way out.
- **Smoke test.** Because Norn now survives these errors, the CI smoke test exits 3 if any was reported while it ran. Otherwise surviving would hide them.

## Security, packaging and testing

Credentials stay in Credential Manager, the app ships as a per-user installer through GitHub releases and WinGet, and a corpus of real VTODOs drives the sync tests.

### Security

- Passwords and app passwords are stored in Windows Credential Manager. SQLite holds only a reference to them.
- TLS is required by default. A per-account option allows a self-signed certificate by pinning its fingerprint, which is useful for homelab servers.
- Network calls work over IPv6 and IPv4 (dual-stack HttpClient defaults). The test matrix includes a server that is reachable over IPv6 only.
- Logs never contain headers (so never the Authorization header), task content, the user name or e-mail addresses in request paths, verbose logging included.
- No telemetry.

### Packaging and updates

**Installing** (Dec 19, 2026; `installer/Norn.iss`, `.github/workflows/release.yml`, `Uninstaller`). Decided against MSIX: it must be signed, and the Store isn't wanted. An Inno Setup installer instead, unsigned, chosen over an MSI because what Norn needs is a line or two in Inno and a custom action in WiX. It's built on GitHub's Windows runners, since Norn itself needs Windows to build (Native AOT, the XAML compiler).

- **Per user, no admin:** `PrivilegesRequired=lowest`, into `%LOCALAPPDATA%\Programs\Norn`, with a Start menu shortcut (a desktop one if asked for) and "Launch Norn" at the end. Each install replaces the whole folder, so no files are left from an older version.
- **Upgrades** quit a running Norn first (`Norn.exe --quit`, waiting up to 10 s; the Restart Manager catches anything left), and a silent upgrade (`winget upgrade`) starts it again in the tray if it was running.
- **Updating** (Dec 23, 2026; `Norn.Updates`, `UpdateViewModel`, `AboutSection`). Norn finds newer versions of itself on GitHub and installs them when the user says so, never by itself.
  - **After startup:** 10 seconds in, Norn asks GitHub's API for the latest release (drafts and pre-releases don't count). If it can't be reached, as is common at sign-in, it tries again after 1 minute, 10 minutes and an hour, then leaves it until the next start. A newer version gets a Windows notification with **Download and install** and **Details**. It comes back at each start until the update is installed, replacing the previous one. Failures here are only logged.
  - **About** is the last section of Settings; the notification opens Settings there. It shows the version, commit, build and runtime, with a Copy button for bug reports. Opening Settings checks for an update if no check has answered since Norn started; **Check for updates** checks again. An update shows **Download and install** and a link to its release notes. The download carries on if Settings is closed.
  - **Installing:** the installer goes to a new folder under `%TEMP%`, and runs only if its size and SHA-256 match what GitHub lists. That catches damaged downloads. It isn't a signature: whoever could replace a release could replace its hash too. It runs with `/SILENT /REOPEN=1`: only its progress shows, it quits Norn as any upgrade does, and `/REOPEN=1` makes it open Norn's window afterwards. If it stops while Norn is still running, the page says so. The next check after startup deletes old downloads.
  - **Only an installed copy updates itself** (`InstalledCopy` compares its folder with the installer's registry entry). In any other, such as a development build, there's no check at startup, and About links to the release instead. `NORN_CHECK_UPDATES=1` turns the startup check on there, for testing.
  - **Privacy:** requests are anonymous, and carry only "Norn" and its version, as GitHub requires a User-Agent.
- **Uninstalling** quits Norn, then runs `Norn.exe --uninstall`, which takes back what Norn registered itself: its notification registration and its start-at-sign-in entry (only if that entry starts this copy). An interactive uninstall asks whether to delete the user's data too (default No): `--delete-data` deletes the saved passwords of the accounts in the database, then Norn's own files beside it (database, settings, reminder state, logs), and the folder if that leaves it empty. Nothing on the server is touched. A silent uninstall keeps the data, as WinGet expects. If a Norn still has the database open, its data is left alone.
- **Releases:** pushing a tag `v1.2.3` builds Norn 1.2.3 (Native AOT, `-p:Version`), smoke-tests it, builds `Norn-1.2.3-setup-x64.exe`, and publishes a GitHub release with it and its SHA-256. Run by hand, the workflow builds the installer as an artifact only.
- **WinGet:** a manifest (installer type `inno`, scope `user`) pointing at the release, submitted to `microsoft/winget-pkgs`. WinGet knows Inno's silent switches and finds the installed version by the `AppId`, which must never change.
- **Unsigned:** a browser download gets SmartScreen's "unknown publisher" warning. Signing (for example Azure Trusted Signing) can be added later without changing the installer.
- Native AOT with trimming. Only the parts of the Windows App SDK that Norn uses are referenced; the rest (AI, search, widgets) would add about 58 MB.
- **Size budget:** CI fails if the published app, or `Norn.exe` alone, is larger than `tools/size-budget.json` allows (`tools/check-size.ps1`, which also runs locally). If growth is worth it, raise the limit in the same PR and say why. Memory and startup time aren't tracked in CI: they vary too much from run to run for a tight limit.
- The database lives in `%LOCALAPPDATA%\Norn`, with a simple export and backup of `pim.db`.

### Testing

- **Corpus tests:** real VTODOs exported from Tasks.org, Nextcloud Tasks and Thunderbird, including recurring tasks completed in each client. Every parse and serialize must preserve the meaning of every property Norn doesn't intend to change; formatting may change. A fidelity test checks this for an unchanged round-trip and for each kind of edit, and runs against a Native AOT build ([ADR 0003](adr/0003-ical-net-reads-and-writes.md)).
- **Recurrence tests:** table-driven next-occurrence cases (2nd Tuesday, last weekday of month, from-completion versus from-due, time zones, DST transitions).
- **Sync integration tests:** a disposable Nextcloud container (and Radicale, for a second server implementation) run in CI. Tests cover a full sync, offline edits, 412 conflicts and moves.
- **UI tests:** a small set of WinAppDriver or UI Automation smoke tests. Most logic is tested below the UI.

## Roadmap and open questions

Finish milestones M1 through M4 for tasks before starting any other module. Each milestone ends at its gate, and M1 deliberately has no UI, so the hard sync and recurrence work comes first.

![Norn roadmap: four task milestones, then three modules](roadmap.png)

### Tasks v1

| Milestone | Scope | Gate |
| --- | --- | --- |
| **M1 Sync harness** | Console app, no UI. Discover, pull, push. VTODO corpus tests. | Corpus round-trips cleanly |
| **M2 Read-only app** | WinUI shell and lists. Smart lists, search. Background sync. | Viewing tasks daily in Norn |
| **M3 Editing** | Quick add, detail pane. Outbox and conflicts. Recurring complete. | Matches Tasks.org recurrence |
| **M4 Daily driver** | ~~Reminders, tray~~ (done Dec 2, 2026). Huginn MCP server: ~~transport and read tools, write tools with an activity feed, destructive and bulk tools with confirmation, prompts~~ (done Dec 19, 2026). Per-user installer (Inno Setup) on GitHub releases and WinGet. | Thunderbird retired for tasks |

### Later

| Module | Scope |
| --- | --- |
| **Calendar** | Day, week and month views. Reuses the iCalendar layer. |
| **Contacts** | CardDAV address book. Feeds mail autocomplete. |
| **Mail** | IMAP/SMTP via MailKit. Separate `mail.db`. |

M4 is the target: once it's met, Norn replaces Thunderbird for tasks on Windows. Calendar, contacts and mail follow in that order.

### Backlog (added Dec 2, 2026)

- ~~**Completed tasks**~~: done; see "Task views".
- ~~**Map provider setting**~~: done; see "Settings and diagnostics".
- ~~**Edit account details**~~: done; see "Settings and diagnostics".
- **CalDAV server compatibility** (parked): diagnostics, quirk profiles in the unit tests, and an on-demand live matrix against Nextcloud, Baïkal, Radicale, Stalwart and Cyrus. See [Proposal 1](proposals/0001-caldav-server-compatibility.md).

### Decisions (Nov 27, 2026)

- **Multi-account from day one.** Every list belongs to an account, the sidebar groups lists by account, and each account has its own credentials and sync schedule.
- **Quick add uses Todoist-style syntax.** See Quick add syntax under UI and UX.
- **MIT license, public repo on GitHub.** The test corpus comes from a dedicated test list with made-up tasks, so no personal data lands in the repo.
- **Quick add `{date}` sets the start date.** Without one, only a recurring task gets a start date (equal to its due date, as RFC 5545 requires a start date on recurring tasks); one-off tasks get none. *(Revised Nov 30, 2026: the start date used to default to the due date for every task, which would have made every dated task created in Norn "not started" until its due day.)*
- **Start dates are strict (Nov 30, 2026).** A task whose start date is in the future hasn't started: it's dimmed with "Starts …" in every view and left out of the Started smart list, even when its start date equals its due date.
- **Ical.Net reads and writes iCalendar.** It's excluded from trimming, and a fidelity test over the corpus guards against it changing what Norn didn't mean to change. This replaces the earlier read-only decision. See [ADR 0003](adr/0003-ical-net-reads-and-writes.md).
- **Target the latest .NET release**, now .NET 11. Since STS releases get 24 months of support, .NET 10 LTS gave no longer support window. WinUI 3 with Native AOT is verified on .NET 11. See [ADR 0004](adr/0004-target-latest-dotnet.md).

### Open questions

- [x] How does Tasks.org encode "repeat from completion date" and advance a completed recurring task? Answered by rounds 1 and 2; see Muninn: recurrence.
- [x] Does Ical.Net work under Native AOT and trimming? Yes, but only when the assembly is excluded from trimming (`TrimmerRootAssembly`). Out of the box it breaks: under Native AOT every RRULE, VALARM and EXDATE fails to parse. Rooted, both trimmed and Native AOT builds produce output identical to JIT, for about 0.5 MB more. Answered Nov 27, 2026 (Ical.Net 5.2.4); see [spikes/IcalNetAot](../spikes/IcalNetAot/README.md) and [ADR 0003](adr/0003-ical-net-reads-and-writes.md).
- [x] Dual-stack connection delays: does Norn need Happy Eyeballs (RFC 8305)? No (Dec 2, 2026): the real server is dual-stack and answers on IPv6, and IPv6 first is the preferred behavior, so .NET's default stays. The delay below came from a test server bound to IPv4 only. While testing discovery against a local Nextcloud bound to IPv4 only, `localhost` (which tries `::1` first) took about 21 s per new connection, in Norn and in PowerShell alike, against 184 ms for `127.0.0.1`. A homelab server whose IPv6 address doesn't answer could do the same. If it reproduces against a real server, race IPv6 and IPv4 in a `SocketsHttpHandler.ConnectCallback`. Check before M2.
- [x] Does the MCP C# SDK work under Native AOT, over a named pipe reached through a stdio launcher? Yes, with no workarounds (Dec 19, 2026, ModelContextProtocol.Core 2.5.0): no trim or AOT warnings, and tools, resources, resource templates, prompts, generated schemas (`DateOnly?`, enums, defaults) and structured output all give responses byte-identical to JIT, over stdio and over the pipe relay. An AOT session starts about 4× faster than JIT (initialize ~80 ms vs ~310 ms). See [spikes/McpAot](../spikes/McpAot/README.md).
- [x] Packaged MSIX? First yes, from M4 (see [ADR 0005](adr/0005-unpackaged-until-m4.md)). Then no (Dec 19, 2026): notifications and start at sign-in work unpackaged, MSIX must be signed, and the Store isn't wanted. Norn ships with a per-user Inno Setup installer instead; see "Installing".
