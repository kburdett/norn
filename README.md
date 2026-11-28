# Norn

[![CI](https://github.com/kburdett/norn/actions/workflows/ci.yml/badge.svg)](https://github.com/kburdett/norn/actions/workflows/ci.yml)

A native, offline-first Windows 11 app for CalDAV tasks — the Windows counterpart to
[Tasks.org](https://tasks.org), syncing cleanly with Nextcloud.

> **Status:** early development (milestone 1: sync engine and recurrence, no UI yet).

See [docs/design.md](docs/design.md) for the design, and [docs/adr/](docs/adr/) for
architecture decisions.

## Building

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
Everything except the WinUI app (`Norn.App`, coming in a later milestone) also builds on Linux.

```sh
dotnet build
dotnet test
```

The iCalendar fidelity checks ([ADR 0003](docs/adr/0003-ical-net-reads-and-writes.md)) also run as
a Native AOT app. This needs Visual Studio Build Tools with the C++ workload:

```sh
dotnet publish tests/Norn.Sync.Tests.Aot -c Release -r win-x64 -o out/fidelity-aot
out/fidelity-aot/Norn.Sync.Tests.Aot.exe
```

## Sync harness

A console app for trying Norn's CalDAV code against a real server (milestone 1):

```sh
dotnet run --project src/Norn.Sync.Harness -- discover https://cloud.example.com --user alex
```

The password is read from `NORN_PASSWORD` or prompted for; it's never accepted as an argument.
For Nextcloud, use an app password. HTTPS is required, except to `localhost`.

## License

[MIT](LICENSE)
