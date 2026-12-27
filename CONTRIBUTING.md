# Contributing to Norn

Thanks for your interest. Norn is a small project with one maintainer, so replies may take a while.

## Ways to help

- **Report a problem**, especially a task that looks different in another app after Norn changed it.
- **Try another CalDAV server** than [the ones Norn is tested with](docs/compatibility.md). Whether it works for you is useful either way.
- **Share a task file from another app.** Norn's tests use real `.ics` files. Ones from apps they don't cover yet (Apple Reminders, Evolution, jtx Board) are welcome. Use made-up tasks: the files are public.
- **Fix something.** For anything larger than a small fix, please open an issue first, so you don't spend time on something that doesn't fit.

## Report a problem

[Open an issue](https://github.com/kburdett/norn/issues) with:

- what you did, what you expected, and what happened;
- your CalDAV server and its version, and any other apps that use the same tasks;
- the diagnostic report: **Settings > Diagnostics > Copy diagnostic report**. It has no task content or passwords.

Issues are public. Look over logs, screenshots and `.ics` files before attaching them.

**Security problems:** please don't put the details in a public issue. Open one that only says you've found a security problem, and we'll arrange a private way to share it.

## Set up

You need:

- the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0), at least the version in `global.json`;
- Windows, for the app itself. Everything else also builds and tests on Linux;
- Visual Studio Build Tools with the C++ workload, only for Native AOT builds.

```sh
dotnet build
dotnet test
```

On Linux, use the solution filter that leaves the app out:

```sh
dotnet build Norn.CrossPlatform.slnf
dotnet test --solution Norn.CrossPlatform.slnf
```

VS Code works with the recommended extensions. After changing the SDK version, run **Developer: Reload Window**.

### Run the app on test data

Set `NORN_DB`, so your changes stay away from your real tasks. Settings and logs go beside that file.

```powershell
$env:NORN_DB = "$env:LOCALAPPDATA\Norn\dev\pim.db"
dotnet run --project src/Norn.App
```

Use a separate list or account on your server too: Norn syncs whatever you change.

| Variable | Does |
| --- | --- |
| `NORN_DB` | Uses another database |
| `NORN_SYNC_INTERVAL_SECONDS` | Syncs more often (10 or more) |
| `NORN_CHECK_UPDATES=1` | Checks for updates at startup in a development build |
| `NORN_SMOKE_TEST=1` | Opens the window, then quits; the exit code isn't 0 if anything went wrong |

### Clean up the taskbar settings

Windows lists every folder Norn has run from under **Taskbar** > **Other system tray icons**, and never forgets one. To remove all but the installed Norn (add `-WhatIf` to only see which):

```powershell
./tools/clean-tray-entries.ps1
```

### Try sync without the app

The sync harness runs Norn's sync code from the console, with its own database:

```sh
dotnet run --project src/Norn.Sync.Harness -- sync https://cloud.example.com --user alex
dotnet run --project src/Norn.Sync.Harness -- tasks --uids
dotnet run --project src/Norn.Sync.Harness -- help
```

It asks for the password, or reads `NORN_PASSWORD`.

### Test sync against real servers

If you change how Norn syncs, run the [compatibility matrix](docs/compatibility.md#run-it) too. It needs Docker, and CI doesn't run it.

## Make a change

Skim [Architecture and design](docs/architecture.md) first. These rules matter most:

- **Never lose data.** A change to how tasks are written needs a test. Fidelity tests check that nothing else in the task changed.
- **Match Tasks.org** when completing repeating tasks.
- **The UI never waits for the network**, and view models don't use WinUI.
- **Never log task content, passwords or headers.**
- **Never edit a database migration that has shipped.** Add a new one.
- **Update the architecture doc** in the same pull request if you change something it describes.

Then:

1. Branch from `main`.
2. Make the change, with tests.
3. Check it as CI will. Warnings are errors, and the first command lists C# lines over 160 characters: there should be none.

   ```sh
   git grep -nP "(*UTF)^[^\r]{161,}" -- "*.cs"
   dotnet format Norn.slnx --verify-no-changes
   dotnet build -c Release
   dotnet test -c Release
   ```

4. Open a pull request that says what changes for the user and how you tested it. Add a screenshot if it's visible.

To update a branch, rebase it onto `main` rather than merging `main` in.

### Native AOT

Norn ships as Native AOT, where code that works in a normal build can still fail. CI runs the tests that way. To do it yourself, for example after adding a package or touching serialization:

```sh
dotnet publish tests/Norn.Tests.Aot -c Release -r win-x64 -o out/tests-aot
out/tests-aot/Norn.Tests.Aot.exe
```

If linking fails because `vswhere.exe` isn't found, add `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer` to your `PATH`.

### Dependencies

Norn stays small, so a new package needs a good reason and must work under Native AOT. CI also fails if the app outgrows its [size budget](docs/architecture.md#packaging-and-updates). Versions are in `Directory.Packages.props`. Ical.Net is pinned on purpose: see [Ical.Net](docs/architecture.md#icalnet).

## License

By contributing, you agree that your work is released under the [MIT license](LICENSE).
