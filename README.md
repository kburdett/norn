# Norn

[![CI](https://github.com/kburdett/norn/actions/workflows/ci.yml/badge.svg)](https://github.com/kburdett/norn/actions/workflows/ci.yml)

A native, offline-first Windows 11 app for CalDAV tasks — the Windows counterpart to
[Tasks.org](https://tasks.org), syncing cleanly with Nextcloud.

> **Status:** early development (milestone 1: sync engine and recurrence, no UI yet).

See [docs/design.md](docs/design.md) for the design, and [docs/adr/](docs/adr/) for
architecture decisions.

## Building

Requires the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).
Everything except the WinUI app (`Norn.App`, coming in a later milestone) also builds on Linux.

```sh
dotnet build
dotnet test
```

Tests use xUnit v3 on Microsoft Testing Platform. Every test also runs as a Native AOT app, the
way Norn ships, which catches trimming problems (see
[ADR 0003](docs/adr/0003-ical-net-reads-and-writes.md)). This needs Visual Studio Build Tools
with the C++ workload:

```sh
dotnet publish tests/Norn.Tests.Aot -c Release -r win-x64 -o out/tests-aot
out/tests-aot/Norn.Tests.Aot.exe
```

## Running the app

```sh
dotnet run --project src/Norn.App
```

Milestone 2: add a CalDAV account (for Nextcloud, use an app password), and the app shows your
tasks, read-only: smart lists (Today, Upcoming, Overdue, All), your task lists, categories, and
search (Ctrl+F). It syncs at startup, every 15 minutes, when the network comes back, and when
you press Sync. The password is kept in Windows Credential Manager (Web
Credentials, under "Norn CalDAV …"), never in Norn's database. `NORN_SYNC_INTERVAL_SECONDS`
changes the interval (until there's a settings page).

Data lives in `%LOCALAPPDATA%\Norn\pim.db`. To look at another database, such as the sync
harness's, set `NORN_DB`:

```powershell
$env:NORN_DB = "$env:LOCALAPPDATA\Norn\harness\pim.db"; dotnet run --project src/Norn.App
```

`Norn.App` is Windows-only (WinUI 3). On Linux, build `Norn.CrossPlatform.slnf`, which leaves it out.

## Sync harness

A console app for trying Norn's CalDAV code against a real server (milestone 1):

```sh
# Find the account's task lists
dotnet run --project src/Norn.Sync.Harness -- discover https://cloud.example.com --user alex

# Pull every task list into a local database (repeat to pull only what changed; --full to re-list)
dotnet run --project src/Norn.Sync.Harness -- pull https://cloud.example.com --user alex

# Print what's stored (--uids shows each task's UID)
dotnet run --project src/Norn.Sync.Harness -- tasks

# Change tasks locally, then push them (or sync: push, then pull)
dotnet run --project src/Norn.Sync.Harness -- add --list Inbox --summary "Pay water bill"
dotnet run --project src/Norn.Sync.Harness -- edit <uid> --summary "New title"
dotnet run --project src/Norn.Sync.Harness -- complete <uid>     # one-off tasks; recurring is M3
dotnet run --project src/Norn.Sync.Harness -- delete <uid>
dotnet run --project src/Norn.Sync.Harness -- move <uid> --list Work
dotnet run --project src/Norn.Sync.Harness -- outbox             # what's waiting, conflicts, retries
dotnet run --project src/Norn.Sync.Harness -- sync https://cloud.example.com --user alex
```

Every write is conditional (`If-Match` / `If-None-Match`), so Norn never overwrites a version it
hasn't seen. If the server's copy changed first, the task is marked as a conflict (`!` in
`tasks`) and kept, not pushed; resolving conflicts comes in milestone 3.

The password is read from `NORN_PASSWORD` or prompted for; it's never accepted as an argument.
For Nextcloud, use an app password. HTTPS is required, except to `localhost`. The harness keeps
its own database (`%LOCALAPPDATA%\Norn\harness\pim.db` by default, or `--db <path>`).

## License

[MIT](LICENSE)
