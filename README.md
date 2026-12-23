# Norn

[![CI](https://github.com/kburdett/norn/actions/workflows/ci.yml/badge.svg)](https://github.com/kburdett/norn/actions/workflows/ci.yml)

A native, offline-first Windows 11 app for CalDAV tasks — the Windows counterpart to
[Tasks.org](https://tasks.org), syncing cleanly with Nextcloud.

> **Status:** early development. Sync, the task views, editing, reminders, the tray and AI agent
> access (MCP) work; see the roadmap in the design doc.

See [docs/design.md](docs/design.md) for the design, and [docs/adr/](docs/adr/) for
architecture decisions.

## Installing

Norn runs on Windows 11 (or Windows 10 version 1809 or later), x64.

1. Download `Norn-<version>-setup-x64.exe` from the [latest release](https://github.com/kburdett/norn/releases/latest).
2. Run it. It installs for your account only, with no administrator prompt, into
   `%LOCALAPPDATA%\Programs\Norn`, and adds Norn to the Start menu.

The installer isn't signed yet, so Windows may show "Windows protected your PC": choose
**More info**, then **Run anyway**. To check the download first, compare its hash with the
`.sha256` file beside it in the release:

```powershell
Get-FileHash .\Norn-0.1.0-setup-x64.exe -Algorithm SHA256
```

- **Updating:** Norn asks GitHub for a newer release shortly after it starts, and shows a Windows
  notification if there is one. **Download and install** there, or at the bottom of Settings, does the
  rest: Norn closes, updates and opens again. You can also run a newer
  installer yourself. Your tasks and settings stay.
- **Silent install:** `Norn-<version>-setup-x64.exe /VERYSILENT /SUPPRESSMSGBOXES`.
- **Uninstalling:** Settings > Apps > Installed apps > Norn > Uninstall. Norn asks whether to
  delete your data too: its copy of your tasks, its settings, and your saved account passwords.
  Your tasks on your server are never touched. Changes Norn hasn't synced yet are lost if you
  delete the data. A silent uninstall keeps the data.
- **AI agents:** the MCP launcher is `norn-mcp.exe` beside `Norn.exe`. Turn on access, and copy
  its path, in Norn's Settings under AI agents.
## Building

Requires the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).
Everything except the WinUI app (`Norn.App`) also builds on Linux.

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
tasks, read-only: smart lists (Today, Upcoming, Overdue, Started, All), your task lists, categories, and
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
