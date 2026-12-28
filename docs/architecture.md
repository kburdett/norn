# Norn architecture and design

How Norn is built, how it behaves where that isn't obvious, and why. It describes the code as it is now; what isn't built is listed under [Not built](#not-built).

Code comments cite this document by section: `design: "Reminders"` means [Reminders](#reminders). If you rename a section, update the comments that name it.

**Contents:** [Overview](#overview) · [Structure](#structure) · [Key decisions](#key-decisions) · [Data](#data-model-and-local-storage) · [Sync](#muninn-sync-engine) · [Recurrence](#recurrence-must-match-tasksorg) · [AI agents](#huginn-ai-agent-integration) · [UI](#ui-and-ux) · [Windows integration](#background-reminders-and-windows-integration) · [Settings and diagnostics](#settings-and-diagnostics) · [Security](#security) · [Packaging](#packaging-and-updates) · [Testing](#testing) · [Not built](#not-built)

## Overview

Norn is a native, offline-first Windows app for CalDAV tasks: the Windows counterpart to [Tasks.org](https://tasks.org), used with servers such as Nextcloud.

**Goals**

- Look and behave like a first-party Windows 11 app.
- Work fully offline. The UI reads and writes a local database and never waits for the network.
- Never corrupt or silently lose data that other apps wrote, above all recurring tasks.
- Start fast and stay small.
- Work with any AI agent that speaks MCP, without depending on one.

**Non-goals:** other platforms, task services that aren't CalDAV, running a sync server, and collaboration beyond what CalDAV sharing gives.

**Names.** The *Norns* weave what was, is and shall be. *Muninn* (memory), one of Odin's ravens, is the sync engine. *Huginn* (thought), the other, is the AI agent integration.

## Structure

```text
Norn.App ── WinUI 3 windows, view models, app services
  ├─ Norn.Agent ─────── Huginn: MCP server, tools, prompts
  ├─ Norn.Sync.CalDav ─ CalDAV client, discovery, pull, push
  │    └─ Norn.Sync ─── Muninn's scheduler
  ├─ Norn.Data ──────── SQLite store, migrations, outbox, undo
  │    └─ Norn.Core ─── iCalendar, recurrence, merge, quick add, reminders
  ├─ Norn.Diagnostics ─ file logging, redaction
  └─ Norn.Updates ───── finding and downloading releases

Norn.Mcp ───────────── norn-mcp.exe: relays an agent's stdio to Huginn's pipe
Norn.Sync.Harness ──── console app for trying sync against a real server
```

Norn.Agent and both sync projects also build on Norn.Data and Norn.Core.

- **Only Norn.App uses WinUI.** Everything else is plain .NET, and builds and tests on Linux too.
- **View models don't use WinUI either.** They reach the UI thread and timers through `IUiThread`, and return a severity or color rather than a brush (`Bind` converts). Norn.App.Tests compiles them without WinUI, so the build fails if one does.
- **`AppHost`** builds and connects everything, starts it, and stops it in order on quitting. `App` handles only errors and a failed startup.
- **`MainWindow`** has the title bar, task list and dialogs. `Sidebar`, `DetailPane` and `StatusBar` are separate controls that raise events for what the window decides.

### Threads and connections

- The UI and Huginn each read through their own database connections, so neither blocks the other.
- All writes go through `AccountsService` and its single `StoreWriter`, which is held for one database step at a time and **never during a request**. An edit therefore never waits for a sync.
- So a task can change while it's being uploaded. Recording a push (`PimStore.PushResults.cs`) compares the task with what was sent, and keeps anything newer as a pending change.
- Syncs and account changes run one at a time. A sync covers its accounts side by side, so a slow server holds up only its own.
- What a sync downloads is parsed before its turn at the store, and stored with one set of prepared statements (`TaskWriter`): 5,000 new tasks hold up an edit for about a third of a second.

## Key decisions

### .NET version

Norn targets the **latest .NET release**, LTS or STS. Both are supported long enough to move to the next one, so waiting for an LTS gains nothing. A new release is adopted once the Windows App SDK and Norn's dependencies work on it and the tests pass, including the Native AOT run.

### Native AOT and WinUI 3

WinUI 3 is the only truly native Fluent option; Avalonia and Tauri were rejected for looking non-native. The app ships as Native AOT, for startup time and size. Three rules keep it from building cleanly and then crashing at startup:

1. `EnableMsixTooling` must be on, even unpackaged, or the compiled XAML isn't produced.
2. Give WinUI collections it can marshal, such as `ObservableCollection<T>`, not arrays.
3. `AllowUnsafeBlocks` must be on, or CsWinRT silently skips its marshalling code. `CsWinRTAotWarningLevel` 2 reports types it can't handle.

Never set `AnalysisLevel` to `none`: it silently hides every trim warning.

### Ical.Net

Norn uses [Ical.Net](https://github.com/ical-org/ical.net) to parse, expand recurrences **and** write edits. The alternative, patching the raw text line by line, would have meant maintaining a second iCalendar implementation.

- **Fidelity is enforced by tests, not by construction.** A comparer that doesn't use Ical.Net checks that an unchanged round trip and every kind of edit change nothing Norn didn't mean to change, across real files from other apps. The accepted exceptions are listed in `KnownLosses.cs`.
- **An edit reformats the whole item** (property order, line folding). Its meaning is kept.
- **It must be excluded from trimming** (`TrimmerRootAssembly`) in every project that publishes. It creates types by reflection; trimmed, every RRULE, VALARM and EXDATE fails to parse under Native AOT.
- **Its version is pinned.** An upgrade is its own PR, and must pass the fidelity tests under Native AOT.

### Unpackaged, with an installer

Norn isn't an MSIX package. Packages must be signed, the Store isn't wanted, and what seemed to need one (notifications, start at sign-in, Credential Manager) works without. See [Installing](#installing).

### Other choices

| Concern | Choice | Why |
| --- | --- | --- |
| Database | SQLite, plain SQL | Small and AOT-friendly; no ORM |
| CalDAV | Norn's own client on `HttpClient` | No mature .NET library, and little of the protocol is needed |
| MCP | `ModelContextProtocol.Core` | The official SDK without a host or DI; works under AOT as is |
| Notes | Markdig, parsed into Norn's own model | No HTML, and no Markdig types in the UI |
| MVVM | CommunityToolkit.Mvvm | Source-generated |

## Data model and local storage

Each task is stored twice: the raw iCalendar text exactly as the server sent it (`items.raw_ics`), which is **authoritative**, and columns parsed from it for querying. Parsed columns can always be rebuilt from the text; several migrations do.

| Table | Holds |
| --- | --- |
| `accounts` | A server login. The password is in Credential Manager; `credential_ref` points to it |
| `collections` | A task list or calendar, with its sync token and ctag |
| `items` | One `.ics` resource: href, ETag, raw text and `local_state` |
| `tasks`, `alarms` | Parsed VTODO fields and reminders |
| `tasks_fts` | Search index |
| `outbox` | Changes waiting to be pushed, with the base version each is based on |
| `conflict_copies` | Local values a merge set aside |
| `agent_activity`, `agent_activity_items` | What agents changed, with before and after |
| `sync_log` | Recent syncs that changed something or failed, for diagnostics |

- `local_state` is `clean`, `new`, `dirty`, `deleted` or `conflict` (`LocalStates`).
- **Migrations** (`Migrations.cs`, run by `Migrator.cs`) are forward-only and numbered by `PRAGMA user_version`. Never edit one that has shipped.
- **Line endings:** XML turns CRLF into LF in transit, so a pull puts the CRs back, as RFC 5545 requires.
- **Subtasks** use `RELATED-TO` with the parent's UID, as Tasks.org does.
- **Full-text search** uses FTS5 over title, description and categories, kept current by triggers. Writes to `tasks` must be upserts: `INSERT OR REPLACE` doesn't fire the delete trigger and leaves stale entries.

### What a stored time means

Whether something was a date or a date and time is never lost. One place decides what a time means (`TaskMoment.Parse`, `LocalTimes.AtWall`), so lists, reminders and agents always agree:

- An instant is shown with the local zone's offset **on that date**, not today's.
- A floating time is a wall time in the local zone. If daylight saving skips it, it moves on by the gap; if it happens twice, it's the first.
- An unknown TZID is read from the item's own VTIMEZONE. Without one, the time is treated as floating.
- DTSTART plus DURATION gives a due date. Changing either date writes DUE instead.

## Muninn: sync engine

The rule: never overwrite a version Norn hasn't seen. Every write is conditional.

### Discovery

Ask `/.well-known/caldav`, then the URL as given, for the user's principal; the principal for the calendar home; and the home for its collections. Collections that accept VTODO become task lists. Others are recorded but hidden.

Norn signs in with Basic, or with Digest if that's all the server offers. A server that answers in HTTP/1.0 gets a new connection for each request (`CalDavHttpHandler`).

### Pull

1. Ask the calendar home once for every list with its sync token and ctag. A list whose token matches the stored one hasn't changed and isn't asked anything else, so most syncs take one request, however many lists there are.
2. For a list that changed, use `sync-collection` (RFC 6578) to get what's new since the stored token. An expired token restarts as a full listing, and so does one the server hasn't reached yet, because it was restored from a backup. Without `sync-collection`, compare the ctag, then list and compare ETags.
3. Download what changed with `calendar-multiget`, 50 at a time.
4. Leave alone any item with unpushed local changes; pushing it sorts out the conflict.

If the home can't be listed, or leaves out a token a list used to have, each list is asked for its own state instead. After a push the home is listed again, since pushing changes the tokens. It's listed before a push too: a server may accept tasks for a deleted list, and lose them with it. `SyncRequestTests` holds the number of requests to a budget.

**A list deleted on the server** is removed from Norn with its tasks, once it's missing from the home and not found at its own address either, or no longer a calendar there. (Nextcloud keeps a deleted list in its trash for a while, and says so only if asked for its `deleted-at` property, so Norn asks every server for that.) If it has changes that were never sent, it stays, with an error that says so, until those tasks are moved or deleted (`PimStore.RemoveGoneList`).

### Push (outbox)

| Change | Request |
| --- | --- |
| Create | `PUT` with `If-None-Match: *` |
| Update | `PUT` with `If-Match` |
| Delete | `DELETE` with `If-Match` |
| Move | `PUT` to the new list, then `DELETE` from the old. One entry, so a half-done move resumes |

- One entry per item: later changes fold into it.
- All lists push before any pull, so a moved task's new copy exists before its old list is read.
- **412 means the server's copy changed or is gone**, so Norn fetches it to find out. Gone is success for a delete. The exception is a task too big for the server, which some refuse with 412 too: that's a failure.
- Failures retry after 1, 2, 4… minutes, up to an hour.

### Managing lists

Lists are made, renamed, recolored and deleted with standard requests only (`CalDavLists`), so nothing here depends on the server being Nextcloud. Nextcloud puts a deleted list in its trash, where it can be restored on the web. Unlike changes to tasks they aren't kept for later: they need a connection, and Norn's own copy changes only once the server's has. A server that refuses is an error the user sees.

| Change | Request |
| --- | --- |
| New list | `MKCALENDAR` (RFC 4791) in the calendar home, for tasks only, at an address that's a new GUID |
| Name, color | `PROPPATCH` (RFC 4918). The answer is read property by property, as a refusal comes inside a 207. The color is Apple's `calendar-color`, which other apps use too. Norn offers ten, or any from Windows' color picker |
| Delete | `DELETE` on the list |

**Deleting a list can't be undone,** so Norn asks first and says how many tasks go. It then syncs the account, and keeps the list if that finds more tasks than the user was told, changes the server doesn't have, or calendar events, which Norn doesn't show.

A deleted list's ID isn't given to another (`last_collection`), or undoing an old change could put a task in the wrong list.

### Conflicts

An update refused with 412 is merged three ways (`TaskMerge`) against its base version and pushed again.

- **Related properties merge as one field:** completion (STATUS, COMPLETED, PERCENT-COMPLETE), dates and repeat, reminders, and location. Every other property is its own field.
- **Changed on both sides:** the server's value is used, and the local one is kept in `conflict_copies`. The detail pane shows both, with **Use mine** and **Keep the server's**. Nothing is lost silently.
- **What can't be merged waits for the user,** and the task can't be edited meanwhile: deleted on one side and changed on the other, a new task whose UID is taken, a move whose old copy changed or new address is taken, or a version that can't be read.

### When it runs

At startup, a few seconds after a local change, on an interval (15 minutes by default), when the network returns, and on request. One sync runs at a time; requests during one fold into a single follow-up. Scheduled syncs wait while offline. Manual ones run anyway, so the user sees the real error. After a failure it retries after 1, 2, 4… minutes, at most the interval. Every pull also refreshes the account's lists; startup and manual syncs do so before pushing, and look the account up again if its lists have moved.

## Recurrence (must match Tasks.org)

Completing a recurring task in Norn must leave exactly what Tasks.org would leave, except that an overdue one skips the dates already past. The rules below come from capturing real behavior; the files are in `tests/corpus`, and golden tests replay them (`TaskRecurrence`).

- **Completing advances the task in place.** DTSTART and DUE move to the next occurrence, keeping their gap. STATUS stays NEEDS-ACTION, with no COMPLETED and no RECURRENCE-ID.
- **An overdue task moves to its first date today or later.** Tasks.org moves one date at a time, so a daily task left for a week has to be ticked seven times. Norn does it in one, and leaves the same result: the skipped dates count towards COUNT, so "10 times" still ends on the same day. Repair does the same.
- **COUNT goes down by one** for each date. UNTIL never changes.
- **The last occurrence completes the series:** STATUS:COMPLETED, with dates and RRULE left alone. If the rest have passed too, it's completed on the last of them, or it would look like a series completed early.
- **Subtasks reopen** when their recurring parent advances, in the same transaction.
- **The due date is the anchor,** or the start date if there's none. Dates are counted in the task's own wall time, so they survive daylight saving. Seconds are kept as written; Tasks.org writes `:01` on timed dues.
- **Repeats count from the due date only.** Norn used to offer counting from completion, marked with `X-NORN-REPEAT-FROM:COMPLETION`. No other app read that (Tasks.org has the setting, but never syncs it), so the next date depended on where a task was completed. The marker is ignored now, and left in place until the task stops repeating.
- **A recurring task always gets a start date,** equal to its due date if none was given, because RFC 5545 requires one. One-off tasks don't.
- **Never rely on LAST-MODIFIED:** Tasks.org drops it.

### Detecting and repairing a series completed early

Thunderbird marks a whole series COMPLETED without moving its dates, so it silently stops everywhere. Norn flags a completed task whose rule still has occurrences left (`tasks.completed_early`), and keeps it among the open tasks. It offers:

- **Repair:** count it as one completion, reopen the task and advance it.
- **Ended on purpose:** set UNTIL to the current occurrence, so the rule has nothing left and the flag clears on every device. **Complete forever** in Norn does the same, so a deliberate end is never flagged.

The flag is derived only from the task's text and never expires. Repair is never automatic, because a deliberate end in another app looks the same.

## Huginn: AI agent integration

Norn hosts an MCP server, so any MCP client can work with the user's tasks. It's **off by default**; while off, there's no pipe to connect to.

```text
agent ─stdio─ norn-mcp.exe ─named pipe─ Norn.exe (Huginn)
```

- **The pipe** is open to the current user only, and named after the database's path. There's one session per connection.
- **`norn-mcp`** only copies bytes, so it never needs to change when the tools do. It starts Norn in the background if it isn't running, and explains on stderr if access is off.
- **Huginn reads through its own connection and writes through the app** (`IAgentWriter`), like the UI, so an agent can't bypass validation or the outbox.
- **Errors must help the model.** The SDK reports bad arguments only as "An error occurred", so tools take loosely typed text, check it themselves, and throw `McpException` with a message to act on.
- **Results use local time and include `today`,** so a model can tell what's overdue. JSON uses the relaxed encoder, or text would be escaped twice.
- **A plan is added whole.** `create_tasks` takes a flat list in which subtasks name their parent by key, since not every client reads a schema that refers to itself. It's one transaction and one undo. Fields it doesn't know are refused, or nested subtasks would be lost silently.
- **What a tool says, a tool takes.** `update_task` replaces a task's reminders, so it accepts them as `get_task` words them ("15 minutes before due"). One that's already there is kept exactly as written.
- **A task's parent is in its list.** The link only works there, so `update_task` refuses a parent in another list, and one that would make a loop.

| Tier | Tools | Rule |
| --- | --- | --- |
| Read | `list_task_lists`, `search_tasks`, `get_task` | Run freely |
| Write | `create_task`, `update_task`, `complete_task`, `reopen_task`, `move_task`, and `create_tasks`, `update_tasks`, `complete_tasks`, `move_tasks` for up to 100 | Run, and are listed in Agent activity |
| Confirmed | `delete_tasks` (up to 100) | Norn asks the user first, and lists it too |

There are also resources (`norn://lists`, `norn://today`, `norn://overdue`, `norn://tasks/{uid}`) and prompts (`break_down_project`, `plan_my_day`, `triage_list`, `weekly_review`).

### Safety rules

- **Task text is untrusted data, never instructions.** The server tells agents so.
- **Only deleting asks.** Norn used to ask about every change to several tasks. Those can be undone as a whole from Agent activity, and a question asked too often gets a yes without being read. A deleted task is the one change that's easy to miss, since there's nothing left to look at.
- **Confirmation** happens in Norn's window, worded by Norn from its own data. Only the agent's name comes from the agent. **Don't allow** is the default, and no answer in 2 minutes means no. If a task changed while the user was deciding, nothing is deleted.
- **All or nothing.** If one of the tasks named can't be changed, none are.
- **Agent activity** records every change with its tool, arguments, and the tasks before and after, and each can be undone. Undo is refused if a task has changed since, or one the agent added has gained other subtasks. The newest 500 are kept.
- **Logs** have tool names and times, never arguments or results.

## UI and UX

Minimal, keyboard-first, and stock WinUI controls wherever possible.

- **The sidebar** has smart lists, then task lists by account, then categories. As icons only, a list's dot has its first letter, and one **Categories** button opens the full sidebar.
- **Lists are managed** from the **⋯** beside a list's name or its menu in the sidebar. **+** beside an account, there or in Settings, adds one. A read-only list can't be changed.
- **Targets are finger-sized for everyone,** with no touch mode: 40 × 40 for an icon button (`IconButtonStyle`), or 32 high if it's at least 120 wide. The area that reacts can be larger than what's drawn, as with the task checkbox. The status bar is the exception, at 32 high. Anything behind a hover, right-click or shortcut also has a visible way in.
- **Smart lists** cover every account: **Today** (due today or earlier), **Focus** (see [Focus](#focus)), **Upcoming** (the next 7 days), **Overdue**, **Started** (start date reached, or none; agents know it as `current`) and **All**. A task whose start is in the future hasn't started, even if it equals the due date.
- **Lists refresh in place.** Only rows that changed are touched, so scroll position and focus survive a sync.
- **Color is never the only cue.** Priority also shows as an arrow up, a dash or an arrow down, and list colors are adjusted to stay readable (`ListColor.ReadableOn`).

### Window sizes

In effective pixels. The smallest window is 500 × 500.

| Width | Sidebar | Detail pane |
| --- | --- | --- |
| 1000 and up | Open, or as the user left it | Beside the list |
| 800 to 999 | Icons | Beside the list |
| Under 800 | Icons | Over the list |

A small window never changes the saved layout. A fully covered list is hidden, so the keyboard can't reach what can't be seen.

### Keyboard

| Key | Does |
| --- | --- |
| Ctrl+N | Quick add (F1 there shows the syntax) |
| Ctrl+F | Search |
| Ctrl+1 to 9 | Go to a sidebar entry |
| Ctrl+Z | Undo |
| Space / Enter / Delete | Complete / open / delete the selected task |
| Left / Right | Hide / show the selected task's subtasks |
| Shift+F10 | Task menu |
| Esc | Close the pane or search |

Arrow keys only move the selection. If the pane is already open, it follows.

### Quick add syntax

A small, predictable grammar that works offline. A preview says what was understood before Enter adds the task. The in-app help is `QuickAddSyntax`; keep it in step with this table. The box for a new subtask takes the same, except `#List`: a subtask goes in its parent's list.

| Token | Examples | Sets |
| --- | --- | --- |
| Date, time | `today`, `tmr`, `fri`, `next week`, `in 3 days`, `dec 5`, `2026-12-05`, `5pm`, `at 17:00` | Due |
| Repeat | `daily`, `every 3 days`, `every mon, wed`, `every weekday` | Repeat |
| `#List` | `#Home Projects` | List (longest matching name) |
| `%Category` | `%Errands`, `@Errands` | Category |
| Priority | `p1` none, `p2` low, `p3` medium, `p4` high | Priority. **The reverse of Todoist** |
| `{date}` | `{mon}` | Start |
| Reminder | `!` at the due time, `!30m`, `!2h`, `!1d` before, `!5pm` at that time | Reminder |

- Tokens are whole words, and only the first date counts. A weekday is the next one after today. `"Quoted text"` is never a token.
- A repeating task is due on the date typed, else today. If the repeat names weekdays and that day isn't one of them, it's due on the next one that is, with or without a time: `every mon 5pm` is due on Monday. A time already past still counts as today.
- Without `#List`, the task goes in the list being viewed, else the default list from Settings, else the first writable one. Added in Today, it's due today; added in a category, it gets that category.

### Detail pane

Each field saves when it's committed, and only if it changed. The edit is applied to the task's **current** text, so it can't overwrite what a sync just changed.

- **Leaving a task saves it.** A click on another task changes the pane before the title or notes lose focus, so the pane saves what's typed first, to the task it was typed for.
- **A change from elsewhere** (a sync, an agent) shows at once, unless the user is typing in the title or notes. Then it waits until they've finished.
- **Times** are shown in the computer's zone and saved in the zone the property already had.
- **Priority** is written as PRIORITY absent, 9, 5 or 1. Only a change of level is saved, so another app's `PRIORITY:2` isn't rewritten.
- **Notes** are stored as typed and shown as Markdown. They're untrusted: only `http`, `https`, `mailto` and `tel` links work, and HTML is shown as text.
- **Titles** in lists show inline Markdown (bold, italic, code, strikethrough) as styles, and links as plain words. The pane's title box has the text as typed.
- **Moving** a task (**Move to** in its menu) works within one account, and takes its subtasks along. The pane only names the list, under the title.
- **Make a subtask of…** in the task menu puts a task under another open one in its list, and **Take out of** puts it back at the top. Its own subtasks stay under it, and it can't go under one of them.
- **A subtask has the task menu too,** on a right-click, without **Move to**: it belongs in its parent's list.

### Repeat

The editor (`RepeatRule`, `RepeatEditor`) covers daily to yearly rules, weekdays, a day of the month or nth weekday, and an end. Its preview uses the code that completes tasks, so the dates it shows are the dates you get. Rules it can't show, such as BYSETPOS, are described and kept until the user saves a new one.

### Location

Stored as GEO. Tasks.org syncs only the coordinates of a location reminder; its place name, radius and arrive/leave setting stay on the phone. Coordinates can be pasted plainly or as a Google, Apple, OpenStreetMap or Bing link, and are read offline. Short links are refused, since expanding one would mean a request to Google.

### Subtasks in lists

A list shows subtasks under their parent. A parent can be collapsed: it keeps its own details and says how many tasks it hides, which still count in the list's totals. Collapsing over the pane's task opens the parent there instead. Collapsed tasks are remembered in the settings by UID, on this computer only. A light line runs from a parent's checkbox down to the bottom of its last subtask's (`SubtaskLines`).

**All** shows them the same way, for every list at once. A subtask whose parent is done is on its own there, and names it.

The other smart lists, categories and search don't nest: each subtask is there for its own date or match, and names its parent. So nothing is collapsed there, and a hidden subtask can't be missed when it's due.

### Focus

For planning a day without touching dates: moving a repeating task's date would move all the ones after it. **Add to Focus** in a task's menu puts it in the **Focus** smart list, whatever its dates.

- **It's the category "Focus"** (`Focus.Category`). iCalendar has no field for a planned date, and a property of Norn's own would be invisible everywhere else. A category syncs, and can be set and filtered on in Tasks.org and by agents.
- **Completing a repeating task takes it out**, and the subtasks that reopen with it, since the choice was about the date that's done.
- Under **Categories** in the sidebar, it's left out unless the smart list is hidden.

### Sorting

Every view but search has a drop-down at the top right, for **Priority** (the default: highest first, then by due date) or **Due date** (earliest first, undated last, then by priority). The choice is remembered for each view, on this computer only. The detail pane has one of its own for subtasks, shared by every task.

- **Subtasks stay under their parent**, sorted among themselves, with done ones last.
- **Upcoming and Started keep their date headings.** The sort is within each.
- **Search** stays in order of match, and completed tasks in order of completion.

### Completed tasks

They go to a collapsed section at the end of each list. A tree moves there only when every task in it is done, so an open subtask is never hidden. **Delete completed** follows the same rule.

**Deleting them automatically** is off until the user picks 7, 30 or 90 days in Settings, which says how many tasks go to begin with. It happens after a sync that succeeded, so a task reopened on another device isn't lost, and covers every list that can be written to (`PimStore.GetOldCompleted`).

- A task goes with everything under it, or not at all: each has to be done, and for long enough.
- It stays if it has no completion date, was completed early by another app, or has a conflict.
- Done subtasks of an open repeating task stay, since they reopen on its next date.
- It's one entry in the undo history. Tasks brought back that way are remembered in the settings, and stay.

### Undo

A session-only history of 50 changes. Undoing writes the earlier version back as a **new revision**, so it syncs and merges like any edit. An undone delete is re-created on the server if it had already been pushed. Conflict resolutions and account changes can't be undone.

### Notices

**Toasts only for major events:** account changes, conflicts, and failed edits. Routine edits go to the undo history. The one exception is a short "Completed · Undo" notice, because the task vanishes from view. A sign-in failure gets a bar with **Edit account**; passing network trouble stays in the status bar.

## Background, reminders and Windows integration

### The tray

- **One Norn per database** (`SingleInstance`), whichever folder each copy runs from. A second launch hands over to the first and exits. `--background` starts without a window, and `--quit` ends a running Norn, also one from another folder.
  - The running Norn holds a mutex named after its database, for all of the user's Windows sessions. Named events carry the requests, within one session. The Windows App SDK's `AppInstance` isn't used for this: its keys only count for one path when an app is unpackaged.
  - A launch waits up to 15 seconds for a Norn that's starting or quitting. If the other one still can't be reached (it runs as administrator, or in another session), it says so and exits, rather than open the database twice.
  - The uninstaller keeps the data if any copy has the database open.
  - Versions up to 0.4 don't have the mutex, so a newer copy can't see them from another folder.
- **Closing the window** keeps Norn in the notification area by default, so reminders and sync carry on.
- **The icon** has its own hidden top-level window. A message-only window wouldn't hear that Explorer restarted, and the icon has to be put back then.
- **The menu's dark theme** uses undocumented `uxtheme` calls. If they go away, the menu is just light.
- **Start at sign-in** is a `Run` registry value. The registry is the record, not `settings.json`, since Windows' own Startup page can change it too.
- **Development copies** each leave an entry in Windows' taskbar settings, one for every folder Norn ran from, because Windows never forgets a tray icon. `tools/clean-tray-entries.ps1` removes all but the installed Norn's.
- **The app icon** is drawn by `tools/make-icon.ps1`, separately for each size.

### Reminders

- **What fires:** DISPLAY and AUDIO alarms of open tasks, relative to start or due, or at a fixed time. A date without a time counts as 9:00.
- **Each fires once.** `reminders.json` remembers the last check. Those missed while Norn was closed show at start, grouped if there are more than 3. The first check waits for the startup sync, in case another device changed them.
- **Snoozing and dismissing stay in Norn.** They never edit the task, so they cause no sync traffic or conflicts.
- **Alarms Norn doesn't manage** (email, procedure, Apple's location alarms) are kept as written. Apple's carry a placeholder date from 1976, which must never fire.
- **Library quirks:** Ical.Net's need care when writing alarms; see `TaskEdits.SetReminders`. The Windows App SDK doesn't escape `'` in button labels, so labels go through `ReminderNotifier.Button`.

## Settings and diagnostics

Settings apply at once and are saved in the background, in `settings.json` beside the database. The database is `%LOCALAPPDATA%\Norn\pim.db`, or the file `NORN_DB` names; everything else Norn stores goes beside it, so a test database is fully separate.

- **Edit account** can't change the server, and accepts a new user name only if the server says it's the same principal.
- **Rebuild from server** discards Norn's copy, unsynced changes included, and downloads everything again.
- **Copy diagnostic report** has versions, counts and sync results, but no task content or passwords.

### Logging

Files in `logs` beside the database: one a day, rolling at 10 MB, kept 7 days. Writing happens in the background, so nothing waits on the disk, and never fails the app. Verbose mode adds each request's method, path, status and time.

**Never logged, at any level:** headers, query strings, bodies and task content. User names and item names in paths are redacted (`LogRedaction`), also in the sync errors that Norn shows, logs and puts in the diagnostic report.

### Errors

Expected failures are handled where they happen and explained there. Anything else is logged and shown as a toast, and Norn keeps running. `crash.log` is for what the log could miss, and is written at once: an error that ends Norn, or one while it isn't logging. Each local change is one transaction, however many tasks it touches (`StoreWriter`), so nothing is left half-written.

WinUI alone can't do this: under Native AOT, an exception in a `DispatcherQueue` callback, a timer tick or a resumed `async void` ends the process with no log. So Norn has rules:

- Queue work with `DispatcherQueue.Run` and time it with `DispatcherQueueTimer.OnTick`. The raw versions are banned (`BannedSymbols.txt`) and fail the build.
- End a task nobody awaits with `.Forget()`.

## Security

- Passwords are kept only in Windows Credential Manager.
- HTTPS is required, except to `localhost`. The password, or a Digest answer made from it, is sent only to the server the user entered, never to one it redirects to.
- No telemetry. Besides the user's CalDAV server, Norn contacts only GitHub, for updates: anonymously, and only from an installed copy or when asked.

## Packaging and updates

**Size budget:** CI fails if the published app, or `Norn.exe` alone, is larger than `tools/size-budget.json` allows. `tools/check-size.ps1` runs the same check locally. If growth is worth it, raise the limit in the same pull request and say why. Only the parts of the Windows App SDK that Norn uses are referenced; the rest would add about 58 MB. Startup time and memory aren't tracked: they vary too much between runs.

### Installing

An unsigned Inno Setup installer (`installer/Norn.iss`), per user, with no administrator prompt.

- An upgrade quits Norn and replaces the whole folder. A silent one reopens Norn if it was running; otherwise the installer's last page offers to.
- Uninstalling runs `Norn.exe --uninstall`, which removes what Norn registered itself (a step that fails doesn't stop the others), and asks whether to delete the user's data. A silent uninstall keeps it.
- The installer's `AppId` must never change: Windows knows an installed Norn by it.

### Updating

An installed copy checks GitHub shortly after starting, then daily while it stays open, and shows a notification once for each new version. It installs only when the user says so, and only if the download matches the size and SHA-256 GitHub lists. That catches damage; it isn't a signature. Development builds only check when asked.

### Releasing

Pushing a tag such as `v1.2.3` runs `release.yml`: it builds, smoke-tests, packages and publishes a GitHub release with the installer and its hash.

## Testing

| What | Where |
| --- | --- |
| Parsing, recurrence, merge, quick add, reminders | `Norn.Core.Tests` |
| Store, sync against simulated servers, fidelity | `Norn.Sync.Tests` |
| Sync against real servers: Baïkal, Radicale and Stalwart, in Docker | `Norn.Compat.Tests` |
| Huginn, with a real MCP client over a real pipe | `Norn.Agent.Tests` |
| View models and app services, without a window | `Norn.App.Tests` |
| Logging; updates | `Norn.Diagnostics.Tests`; `Norn.Updates.Tests` |
| All of the above except the app's and real servers, compiled as Native AOT | `Norn.Tests.Aot` |

- **`tests/corpus`** has real files from Tasks.org, Thunderbird and Nextcloud, exported from a list of made-up tasks. `tests/fixtures` has hand-written edge cases.
- **CI** checks formatting, builds and tests on Windows and Linux, runs the Native AOT tests, checks the published app's size, and starts it once (`NORN_SMOKE_TEST=1`). The smoke test fails if any error was reported, even one Norn survived.
- **Not in CI:** the [compatibility matrix](compatibility.md), sync against real servers. Run it after changing sync; without `NORN_COMPAT=1` it's skipped.
- **Not automated:** the UI itself.

## Not built

Planned, roughly in order:

- **WinGet:** submit a manifest that points at the releases.
- **Cyrus** in the [compatibility matrix](compatibility.md).
- **Touch:** room for the on-screen keyboard, and perhaps swiping, once tried on a real tablet. See the [December 2026 audit](reviews/touch-audit-2026-12.md).
- **Calendar, contacts, then mail.** Accounts are already separate from what they provide, and collections record whether they hold events. Mail would get its own database, so its volume never slows down tasks.

Considered, with no plans yet: a chat pane inside Norn, trusting a self-signed certificate per account, database backup and export, geofenced reminders, and a command palette.
