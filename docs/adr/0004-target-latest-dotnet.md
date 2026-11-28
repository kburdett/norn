# 4. Target the latest .NET release

Date: 2026-11-27

## Status

Accepted

## Context

The design started on .NET 10 because it is an LTS release, with the plan to "move to the next
LTS when it ships". That rule predates a change in Microsoft's support policy: since .NET 9,
STS releases are supported for 24 months instead of 18. As a result, .NET 10 (LTS, Nov 2025)
and .NET 11 (STS, Nov 2026) both reach end of support in November 2028. Staying on .NET 10
buys no extra support, and either way Norn must move to .NET 12 (the next LTS, Nov 2027)
before then.

.NET 11 brings C# 15, whose union types and `closed` class hierarchies give exhaustive
`switch` checking. That fits code coming in M1 to M3: outbox operations, sync outcomes,
conflict results. It also brings smaller Native AOT code at interface call sites, and a faster
`dotnet` CLI.

The one real risk was WinUI 3. The Windows App SDK documents ".NET 8 or later" without naming
.NET 11, and the app doesn't exist until M2. A throwaway app
([spikes/WinUiAotCheck](../../spikes/WinUiAotCheck/README.md)) settled it: an unpackaged WinUI 3
app on Windows App SDK 2.7.0 with Mica, NavigationView and ListView, published as Native AOT on
.NET 11, launches and runs with no warnings. Every failure on the way there was a project-setup
issue that happens on .NET 10 as well.

## Decision

- Target the latest .NET release, LTS or STS. Move to each new release once its SDK, the
  Windows App SDK and Norn's dependencies support it, and the tests, the Native AOT fidelity
  run and the WinUI check pass on it.
- Now: .NET 11 (`net11.0`), SDK 11.0.100 via `global.json`, Microsoft.Data.Sqlite 11.0.0, and
  the latest test packages.

## Consequences

- A yearly upgrade each November, instead of every two years. Each one is small if done
  promptly, and the CI, the AOT runner and the WinUI check catch regressions.
- Libraries such as Ical.Net trail new .NET releases. They usually work through older target
  frameworks (Ical.Net targets .NET 8), but each upgrade must confirm it.
- Test tooling follows the same rule. Done the same day: xUnit v2 to `xunit.v3` 4.0 on
  Microsoft Testing Platform. Its Native AOT support (`xunit.v3.aot`) replaced Norn's
  hand-written AOT fidelity runner, so every test now also runs as Native AOT.
