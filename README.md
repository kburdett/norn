# Norn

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

## License

[MIT](LICENSE)
