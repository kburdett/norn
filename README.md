# Norn

[![CI](https://github.com/kburdett/norn/actions/workflows/ci.yml/badge.svg)](https://github.com/kburdett/norn/actions/workflows/ci.yml)

**Norn is a native Windows app for your CalDAV tasks.** It keeps your to-do lists on your PC in sync with your own server, such as Nextcloud, and so with [Tasks.org](https://tasks.org) on your phone.

![Norn showing tasks from three lists sorted by priority, with subtasks under their parent and one task's details open beside them](docs/images/tasks.png)

## What it's for

Tasks.org is a great way to use CalDAV tasks on Android. Norn is meant to be its counterpart on Windows:

- **Works offline.** Tasks live in a local database, and changes sync when you're connected.
- **Careful with your data.** Norn never overwrites a change it hasn't seen, keeps what other apps wrote, and completes repeating tasks so that Tasks.org and other apps agree on what's next.
- **Everything you'd expect:** lists, subtasks, repeats, reminders, priorities, categories, notes, search, undo and keyboard shortcuts.
- **Yours.** No Norn account and no telemetry. Free and open source.
- **Works with AI agents, if you want.** Turn it on, and agents that support MCP, such as Claude Code, can work with your tasks. They can break a project down into tasks and subtasks, and rework the plan later. Norn asks you before they delete anything, and lists every change they make, so you can undo it.

Add a task by typing it the way you'd say it. Norn shows what it understood before you press Enter:

![Quick add, reading "Pick up seedlings sat 10am #Garden %Errands p3 !1h" as a date, category, priority, reminder and list](docs/images/quick-add.png)

> **Status:** early, but usable every day. Norn is used with Nextcloud every day, and [tested with it, Baïkal, Radicale and Stalwart](docs/compatibility.md). Other CalDAV servers should work but haven't been tested, and [reports are welcome](CONTRIBUTING.md#report-a-problem).

## Install

You need 64-bit (x64) Windows 11, or Windows 10 version 1809 or later, and a CalDAV account.

1. Download `Norn-<version>-setup-x64.exe` from the [latest release](https://github.com/kburdett/norn/releases/latest).
2. Run it. It installs for your account only and needs no administrator rights.
3. Open Norn and choose **Add account**. For Nextcloud, use an [app password](https://docs.nextcloud.com/server/latest/user_manual/en/session_management.html).

**Windows may say "Windows protected your PC"**, because the installer isn't signed. Choose **More info**, then **Run anyway**. To check the download first, compare its hash with the `.sha256` file in the release:

```powershell
Get-FileHash .\Norn-*-setup-x64.exe -Algorithm SHA256
```

**Updating:** Norn tells you when there's a new version, and installs it when you say so.

**Uninstalling:** use Windows' Settings > Apps > Installed apps. Norn asks whether to delete its data too, including any changes it hasn't synced yet. Tasks on your server are never touched.

**Silent install:** add `/VERYSILENT /SUPPRESSMSGBOXES`.

### Connect an AI agent

In Norn, open **Settings > AI agents** and turn on **Let AI agents use your tasks**. Then add the `norn-mcp.exe` path shown there to your agent as a stdio MCP server.

Your agent may also offer Norn's prompts: break down a project, plan my day, triage a list, and weekly review.

## Documentation

- **[Architecture and design](docs/architecture.md):** how Norn is built, how sync and repeating tasks work, and why.
- **[Contributing](CONTRIBUTING.md):** reporting problems, building from source, and sending changes.

## License

[MIT](LICENSE)
