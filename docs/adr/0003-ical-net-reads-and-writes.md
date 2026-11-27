# 3. Use Ical.Net to read and write iCalendar

Date: 2026-11-27

## Status

Accepted. Supersedes [ADR 0002](0002-ical-net-rooted-and-read-only.md).

## Context

ADR 0002 limited Ical.Net to reading. Norn would write changes by patching the raw iCalendar
text line by line, so that properties written by other clients could not be damaged. That
means maintaining a second iCalendar implementation (a line patcher and value formatting)
next to Ical.Net.

The [IcalNetAot spike](../../spikes/IcalNetAot/README.md) then measured whether Ical.Net
itself keeps the meaning of what it isn't asked to change. A comparer that doesn't use
Ical.Net checked two scenarios, an unchanged round-trip and an edit that completes every
task, across the real corpus (Tasks.org, Thunderbird and Nextcloud, including Tasks.org
location reminders) and a hand-written edge-case file:

- **Real corpus:** every VTODO property kept its meaning in both scenarios, including `X-`
  properties, CATEGORIES split over several lines, alarms, RELATED-TO, and Tasks.org's `:01`
  seconds and `GEO`. An edit changed only the properties that were set. The one change
  anywhere was the order of RRULE parts inside VTIMEZONE, which RFC 5545 treats as equivalent.
- **Edge cases:** an unknown component, unknown parameters, `X-` properties with parameters,
  escaped text and long UTF-8 lines were all kept. The changes were equivalent rewrites (RRULE
  part order, GEO precision, a default `VALUE` dropped, name case), plus **one real loss**: a
  multi-valued parameter on an `X-` property (`OTHER=1,2`) comes back as one quoted value
  (`OTHER="1,2"`).
- Results are identical under JIT and Native AOT, with the assembly excluded from trimming.

## Decision

- Norn uses Ical.Net for everything iCalendar: parsing, recurrence expansion, and
  serializing edits back to the server. There is no separate raw-text patcher.
- **Fidelity is enforced by a test, not by construction.** The spike's comparer becomes a
  regression test in `Norn.Sync.Tests`. It runs over every corpus file and the edge-case file,
  checking an unchanged round-trip and each kind of edit Norn makes. Any property whose meaning
  changes and that wasn't meant to fails the test. CI runs it against a Native AOT build.
- `<TrimmerRootAssembly Include="Ical.Net" />` in every project that publishes, until Ical.Net
  is trim-safe (upstream [PR #977](https://github.com/ical-org/ical.net/pull/977)).
- Pin the Ical.Net version. An upgrade must pass the fidelity and recurrence tests before it
  merges.
- Norn still stores the raw text exactly as the server sent it (the `items.raw_ics` column).
  It serves as the base version for three-way merges, and for diagnostics.

## Consequences

- Much less iCalendar code to write and maintain in M1.
- **Every Norn edit reformats the whole item**: properties in Ical.Net's order, its line
  folding. Other clients compare ETags and reparse, so this is harmless to them, but the server
  copy no longer looks like what the last client wrote, and diffs in the sync log show the
  reformatting. The corpus gate changes from "byte-for-byte except Norn's changes" to "same
  meaning except Norn's changes".
- **Known loss:** a multi-valued parameter on an `X-` property is rewritten as a single quoted
  value. None has been seen in real task data. If one turns up, fix it upstream or work around
  it before relying on that property.
- Norn depends on Ical.Net's model for properties it doesn't understand. A future version
  could change that; the pinned version and the fidelity test are the guard.
- Coverage of Tasks.org-specific properties is limited to what's been captured so far
  (location reminders). New capture rounds should be added to the corpus as Norn adopts more
  Tasks.org features.
