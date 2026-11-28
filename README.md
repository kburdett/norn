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

## Sync harness

A console app for trying Norn's CalDAV code against a real server (milestone 1):

```sh
# Find the account's task lists
dotnet run --project src/Norn.Sync.Harness -- discover https://cloud.example.com --user alex

# Pull every task list into a local database (repeat to pull only what changed; --full to re-list)
dotnet run --project src/Norn.Sync.Harness -- pull https://cloud.example.com --user alex

# Print what's stored
dotnet run --project src/Norn.Sync.Harness -- tasks
```

The password is read from `NORN_PASSWORD` or prompted for; it's never accepted as an argument.
For Nextcloud, use an app password. HTTPS is required, except to `localhost`. The harness keeps
its own database (`%LOCALAPPDATA%\Norn\harness\pim.db` by default, or `--db <path>`).

## License

[MIT](LICENSE)
