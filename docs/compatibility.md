# CalDAV server compatibility

| Server | Version tested | Works | To know |
| --- | --- | --- | --- |
| Nextcloud | 35.0.4 | Yes, and used daily | Use an [app password](https://docs.nextcloud.com/server/latest/user_manual/en/session_management.html). A deleted list stays in Nextcloud's trash for a while, and can be restored there |
| Baïkal | 0.13.1 | Yes | Works with its default sign-in, Digest, and with Basic |
| Radicale | 3.9.4 | Yes | |
| Stalwart | 1.3.2 | Yes | Refuses tasks over 512 KB; Norn says so on the task |

They are checked by a **compatibility matrix**: the same tests, run by Norn's real sync code against each real server. They were last run in December 2026.

## What the matrix checks

On every server:

- **Signing in:** finding the lists from the server's address alone, and telling a wrong password from other problems.
- **Norn's changes reach other apps:** new, edited, completed, reopened, repeating, moved and deleted tasks.
- **Other apps' changes reach Norn,** new and renamed lists included, with one request when nothing changed.
- **Managing lists:** those made, renamed, recolored and deleted in Norn reach other apps, and one with calendar events isn't deleted. Changes to a list deleted elsewhere aren't lost.
- **Conflicts:** edits on both sides merge or keep both values, and nothing is deleted that Norn hasn't seen.
- **Nothing is lost:** every file in `tests/corpus` and `tests/fixtures` goes from another app to the server, through an edit in Norn, and back.
- **Trouble:** a server restored from a backup, a task too big for the server, and file names Norn wouldn't choose.

The other app is plain HTTP that shares no code with Norn.

## Run it

You need Docker. From the repository's root:

```powershell
docker compose -f tests/compat/compose.yaml up -d --build --wait
$env:NORN_COMPAT = "1"
dotnet test --project tests/Norn.Compat.Tests
docker compose -f tests/compat/compose.yaml down
```

It takes about 40 seconds once the images are built, most of it for Nextcloud. Without `NORN_COMPAT=1` these tests are skipped, so `dotnet test` needs no Docker. **CI doesn't run the matrix.** Run it after changing `Norn.Sync.CalDav`, and before a release.

The servers listen only on this PC, set themselves up, and forget everything when they stop.

- **After a run that was interrupted,** start the servers again with `--force-recreate`: leftover lists make later runs fail.
- **"Only one usage of each socket address"** in a Radicale test is Windows running short of ports after many runs in a row, not a problem in Norn. Wait two minutes.

**To test a newer version,** change it in `tests/compat` (`compose.yaml` for Radicale, the `Dockerfile` for the others) and in the table above; a test checks that they agree. **To add a server,** add it to `compose.yaml`, `CompatServer` and `CompatTests`.

## How the servers differ

What Norn has to allow for. Each of the first six stopped sync from working properly until December 2026, and also has a unit test that needs no server.

| Server | What it does | What Norn does |
| --- | --- | --- |
| Baïkal | Accepts only Digest sign-in unless told otherwise | Signs in with Digest if the server doesn't offer Basic |
| Radicale | Answers in HTTP/1.0 and closes the connection without saying so. .NET sends the next request on it anyway, which fails | Uses a new connection for each request to such a server |
| Baïkal, Nextcloud, Stalwart | After being restored from a backup, answer "nothing changed" to a sync token from before it, with that token or (Nextcloud) their own | Lists everything again |
| Nextcloud | Keeps listing a deleted list, as an ordinary one, until its trash is emptied. It says the list is deleted only if asked for its own `deleted-at` property too | Asks every server for that property, and treats the list as gone |
| Nextcloud | Accepts tasks for a deleted list, which go when its trash is emptied | Looks which lists there are before sending changes, and keeps those it can't send, with an error on the list |
| Stalwart | Refuses a task that's too big with 412, which otherwise means a conflict | Reads the reason, and reports a task that's too big |
| Stalwart | Allows 1,000 requests a minute, and 100 before signing in. The matrix turns these limits off | Sends few requests, and retries later. Not tested |
| Radicale | Stores a task's properties in another order, and adds time zones that are named but not defined | Compares ETags, not text |
| All | Refuse a UID already in the list with 409 (Radicale) or 403 (Stalwart), or accept it (Baïkal) | Never reuses a UID within a list |
| All | Answer 412 (Baïkal) or 404 (the others) when deleting something already gone | Treats both as done |
| All | Write the same address differently: `a%40b`, `a@b`, `%c3` or `%C3` | Uses each address just as the server lists it, and gives its own files plain names |
