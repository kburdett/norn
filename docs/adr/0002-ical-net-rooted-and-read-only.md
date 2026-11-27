# 2. Use Ical.Net excluded from trimming, and read-only

Date: 2026-11-27

## Status

Superseded by [ADR 0003](0003-ical-net-reads-and-writes.md). The trimming findings still
apply; the read-only rule does not.

## Context

Norn ships as a trimmed Native AOT app, and needs an iCalendar parser with a correct RFC 5545
recurrence engine. Ical.Net is the main .NET option. The
[IcalNetAot spike](../../spikes/IcalNetAot/README.md) tested version 5.2.4 against the corpus:

- It has no trim/AOT annotations, and creates data types by reflection. Unrooted, a trimmed
  build fails on VALARM and EXDATE, and a Native AOT build also fails on every RRULE.
- With the assembly rooted, trimmed and Native AOT builds both match JIT output exactly, for
  about 0.5 MB.
- Its recurrence results were correct in every case tried, including DST transitions.
- Its serializer reorders properties, including the parts inside RRULE.

## Decision

- Use Ical.Net, with `<TrimmerRootAssembly Include="Ical.Net" />` in every project that publishes
  (the app, the harness, and any test run as AOT).
- Use it only to **read**: parse items and expand recurrences. Never send its serialized output
  to a server. Norn writes changes by patching the raw iCalendar text, line by line, so
  properties it doesn't touch stay byte-for-byte as they were.
- Keep Ical.Net behind Norn.Core's own types, so it can be replaced or forked later.
- CI runs the corpus tests against a Native AOT build, not only a trimmed one.

## Consequences

- Norn needs its own small iCalendar line patcher (unfold, edit property, refold). This is
  required anyway to keep other clients' properties intact.
- The trim warnings from Ical.Net stay visible in publish output. They must not be suppressed
  globally, because that would also hide warnings from Norn's own code.
- Upgrading Ical.Net means re-running the spike or the AOT corpus tests.
