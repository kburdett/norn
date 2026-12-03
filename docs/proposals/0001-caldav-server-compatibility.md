# Proposal 1: CalDAV server compatibility

Date: 2026-12-02

## Status

Proposed, parked. Agreed in outline; not scheduled.

## Summary

Make sure Norn keeps working with the major self-hostable CalDAV servers, not only Nextcloud, in
three parts:

1. **Server diagnostics.** A probe that records what each server supports and how it behaves,
   run on demand. The same identity and capability details go into Norn's diagnostic report.
2. **Quirk profiles.** A fake CalDAV server in the unit tests with a switch for each behavior the
   probe finds. Norn's real sync engine runs against every profile on every test run.
3. **Live matrix.** Integration tests against the real servers in Docker, run on demand, which
   produce a compatibility matrix.

The servers: **Nextcloud**, **Baïkal**, **Radicale**, **Stalwart** and **Cyrus**.

Nothing here runs automatically except the quirk-profile tests, which are ordinary unit tests.
The probe and the live matrix are run by hand, for example before a release or after upgrading a
server image.

## Motivation

Today the sync engine is tested two ways, and neither covers other servers:

- **Unit tests** (`tests/Norn.Sync.Tests`) run against `FakeDavServer`, a handler of canned
  responses. They test Norn's logic, but the responses come from what Nextcloud does.
- **By hand**, against the Nextcloud test server in Docker (`norn-caldav-test`).

CalDAV servers differ in the places Norn depends on most:

- **Discovery:** `.well-known/caldav` redirects, principal URLs, calendar home sets, and
  relative versus absolute hrefs.
- **Incremental sync:** whether `sync-collection` (RFC 6578) is supported, and what happens when
  a sync token expires. Norn already falls back to `calendar-query` when `sync-collection`
  isn't there (`CalDavCalendarSync`), but only mocked tests exercise that path.
- **Writes:** whether a PUT returns an ETag, especially when the server rewrites the body, and
  whether a stale `If-Match` gets 412.
- **Collections:** whether a calendar accepts VTODO (`supported-calendar-component-set`), and
  whether MKCALENDAR works.
- **Fidelity:** what a server keeps, drops or rewrites: X- properties, VALARMs,
  RRULE/EXDATE/RECURRENCE-ID, CATEGORIES, time zones.

These are the bugs users on other servers would hit first, and Nextcloud alone will never show
them.

## The servers

| Server | Implementation | Why it's in |
| --- | --- | --- |
| Nextcloud | sabre/dav plus Nextcloud's apps | The server Norn is used with; the baseline |
| Baïkal | plain sabre/dav | Reference sabre behavior, without Nextcloud's plugins |
| Radicale | independent (Python), minimal and strict | A different code base; strict about what it accepts |
| Stalwart | independent (Rust), new to CalDAV | A different code base, and the newest: most likely to differ |
| Cyrus IMAP | independent (C) | What Fastmail runs; a large hosted user base |

Considered and left out:

- **ownCloud 10:** the same sabre/dav code as Nextcloud, so a heavy container that would find
  little new. ownCloud Infinite Scale has no CalDAV of its own.
- **Hosted services** (Fastmail, iCloud, mailbox.org, Zoho): they can't run in Docker. A
  short manual checklist could cover them later.

Image names and versions are pinned when the work starts. Check at that point that each image
serves CalDAV with VTODO support. For example, Stalwart's CalDAV is recent, and Cyrus's test
images may need CalDAV turned on.

## Part 1: Server diagnostics

### The probe

A new `probe` command in `Norn.Sync.Harness`:

```
Norn.Sync.Harness probe <server-url> --user <name>
```

The password comes from `NORN_PASSWORD` or a prompt, as for the harness's other commands; never
from an argument. The probe writes a report, as JSON for the quirk profiles and as
Markdown for reading:

- **Identity:** the `Server` header, product and version where exposed, and the URLs discovery
  went through.
- **Capabilities:** the `DAV:` header's classes; `supported-report-set` on the calendar home and
  on a calendar; `supported-calendar-component-set` on each calendar; whether `getctag` and
  `sync-token` are present.
- **Behavior**, measured in a scratch list the probe creates and then deletes:
  - whether `.well-known/caldav` redirects, and with which status;
  - whether hrefs come back relative or absolute, and whether they're percent-encoded;
  - `sync-collection` with no token, with a fresh token, and with a made-up token (what an
    expired token looks like: 403 with `valid-sync-token`, 409, or a full resync);
  - whether PUT returns an ETag, and whether it's strong or weak;
  - whether the server rewrites a PUT body, by comparing a GET with what was sent;
  - a stale `If-Match`: 412, or silently overwritten;
  - `If-None-Match: *` on an existing resource;
  - whether MKCALENDAR is allowed, and whether a VTODO-only calendar can be made;
  - DELETE: 204 or 200, and what a sync reports for the deleted item;
  - limits found along the way: maximum resource size, or how many hrefs a
    `calendar-multiget` accepts.
- **Fidelity:** each corpus file is uploaded, read back and compared with the existing corpus
  comparer (`Fidelity/IcsComparer`), listing what changed.

Rules, as for all of Norn's logging: no passwords, auth headers, cookies or task content in the
report. The fidelity section lists property names and kinds of change, not values. Corpus data
is made up, but the probe shouldn't depend on that.

Reports are saved under `tests/compat/reports/<server>-<version>.json` and committed. They're
what the quirk profiles are built from, and they show what changed when a server is upgraded.

### In the app

Norn's own discovery records the same identity and capability details for each account. They go
in the diagnostic report (Settings, Copy diagnostic report): server product and version, `DAV:`
classes, supported reports, and whether `sync-collection` is in use or the `calendar-query`
fallback. A bug report from someone on a server nobody tested then says what's different about
it. The data is stored per account, refreshed at each discovery, and logged once at Information
level when it changes.

## Part 2: Quirk profiles

### The fake server

Next to `FakeDavServer` (canned responses), add `FakeCalDavServer`: a small stateful CalDAV
server in memory. It holds calendars and resources, hands out ETags and sync tokens, and answers
PROPFIND, REPORT (`sync-collection`, `calendar-query`, `calendar-multiget`), GET, PUT, DELETE
and MKCALENDAR well enough for Norn's sync engine. It's an `HttpMessageHandler`, like the
existing fake, so it plugs into `CalDavClient` the same way.

Its behavior is set by a `Quirks` record, one switch per difference the probes find. Likely
switches, to be confirmed or replaced by what the reports actually show:

| Switch | Values |
| --- | --- |
| `SyncCollection` | supported; unsupported; supported but tokens expire after N changes |
| `ExpiredTokenResponse` | 403 `valid-sync-token`; 409; silent full resync |
| `EtagOnPut` | always; never; only when the body wasn't changed |
| `RewritesOnPut` | none; reorders properties; drops X- properties; normalizes time zones |
| `StaleIfMatch` | 412; overwrites |
| `Hrefs` | absolute paths; full URLs; percent-encoded differently |
| `WellKnown` | redirect 301; redirect 307; missing |
| `ComponentSet` | VTODO allowed; VEVENT only on the default calendar |
| `DeleteStatus` | 204; 200 |

### The profiles

A profile is a named set of switches matching one server, built from its probe report. For
example, `Profiles.Radicale` or `Profiles.Stalwart`. Each profile records which report it came
from and when.

### The tests

One suite runs Norn's real discovery, pull and push against every profile:

- discovery from the base URL;
- first sync and incremental sync, including an expired token;
- add, edit, complete (including a repeating task), delete and move, through the outbox;
- a conflict (stale ETag);
- a server-side change and a server-side delete arriving in a sync.

They're ordinary xUnit tests in `Norn.Sync.Tests`, run on both CI platforms with everything
else. They take milliseconds and need no Docker. A bug found on one server is fixed once, with a
profile or a switch that keeps it fixed.

## Part 3: Live matrix

### The servers in Docker

`tests/compat/docker-compose.yml` runs all five servers, each pinned to a version and on its own
local port. A setup script per server (`tests/compat/setup/<server>.ps1`) creates a test user
and two task lists; how depends on the server, for example Nextcloud's `occ`, Radicale's
htpasswd file, or Stalwart's admin API. Test passwords are generated by the setup scripts into a
git-ignored `tests/compat/.env`, never committed and never passed as arguments.

### The tests

A separate test project, `tests/Norn.Compat.Tests`, skipped unless `NORN_COMPAT=1` is set, so
`dotnet test` stays Docker-free. For each server it runs the same scenarios as the quirk
profiles, plus the fidelity check, against the real thing:

1. Discovery from the base URL.
2. Upload the corpus through Norn's normal push path.
3. Full sync into a fresh database, then the corpus fidelity check. Known losses are recorded
   per server, as `KnownLosses` does today.
4. A change made directly on the server (a raw PUT) arriving in an incremental sync.
5. Edit, complete a repeating task, and delete, through the outbox.
6. A conflict (412).
7. A reminder (VALARM) round trip.
8. Clean up the lists.

### The matrix

The run writes `docs/compatibility.md`: each server and version, each scenario passed or
failed, and its known losses. "Certified" means that table is green for the pinned versions.

### Running it

On demand only:

```
pwsh tests/compat/up.ps1            # start the servers and run each setup script
pwsh tests/compat/probe.ps1         # Part 1: probe every server, refresh the reports
$env:NORN_COMPAT = '1'; dotnet test tests/Norn.Compat.Tests   # Part 3: the matrix
pwsh tests/compat/down.ps1          # stop and remove the containers
```

## Order of work

1. **Docker compose and setup scripts** for the five servers. Both other parts need them.
2. **The probe** (Part 1), run against all five. Commit the reports.
3. **In-app diagnostics** (Part 1): capabilities recorded at discovery, in the diagnostic report.
4. **`FakeCalDavServer` and the quirk profiles** (Part 2), built from the reports. Fix whatever
   the profiles turn up.
5. **The live matrix** (Part 3) and `docs/compatibility.md`.
6. **Design doc:** a "Server compatibility" section that points here and to the matrix.

Steps 2 and 4 are where most of the findings will come from, Radicale and Stalwart especially.
Expect some sync fixes in between.

## Out of scope

- Hosted services, which can't run in Docker.
- Running the probe or the live matrix in CI. This can be revisited, as a nightly or manual
  workflow on the Linux runner, if the on-demand runs prove their worth.
- More clients in the corpus (Evolution, jtx Board, OpenTasks, Outlook via CalDav Synchronizer).
  That's a separate, worthwhile effort, since compatibility breaks as often over what another
  app wrote as over the server.

## Open questions

- Should the probe run against a user's real server, from the app, so a user can attach the
  report to a bug? If so, the scratch list has to be safe to create and delete on a real
  account. Possibly read-only probing only.
- How should a quirk profile be kept honest when a server is upgraded? For example, the probe
  could compare a new report with the one a profile was built from and flag the differences.
- Cyrus: is a CalDAV-enabled Cyrus image that's practical to run locally available, or does it
  need building?
