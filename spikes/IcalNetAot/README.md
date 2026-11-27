# Spike: Ical.Net under trimming / Native AOT

Answers the design doc's open question, "Does Ical.Net work under Native AOT and trimming?"
Not part of `Norn.slnx`.

The app parses every file in `tests/corpus/`, dumps the fields Norn uses, expands
recurrences (corpus tasks plus hand-written 2nd-Tuesday, last-weekday, COUNT, UNTIL,
EXDATE and both DST transitions), round-trips each file through the serializer, and builds
a task in code. It prints a deterministic report, so builds can be compared by diffing it.

## Running

```powershell
# Baseline (JIT)
dotnet run --project spikes/IcalNetAot -c Release -- tests/corpus > jit.txt

# Trimmed (no C++ tools needed); add -p:RootIcalNet=true to test the workaround
dotnet publish spikes/IcalNetAot -c Release -r win-x64 --self-contained `
  -p:PublishTrimmed=true -p:TrimMode=full -o out/trimmed
out/trimmed/IcalNetAot.exe tests/corpus > trimmed.txt

# Native AOT (needs the MSVC linker: VS "Desktop development with C++")
dotnet publish spikes/IcalNetAot -c Release -r win-x64 -p:PublishAot=true -o out/aot
```

Set `SPIKE_DUMP_DIR` to write each re-serialized file there for diffing.
Build with `-p:DefineConstants=TRIM_PROBE` to plant a known trim-unsafe call (IL2057), which
proves trim warnings are actually being reported.

## Findings (2026-11-27, Ical.Net 5.2.4, .NET SDK 10.0.404)

| Build | Trim warnings | Runtime | Report vs JIT |
| --- | --- | --- | --- |
| JIT | n/a | OK | baseline |
| Trimmed | 7 (all inside Ical.Net) | **8 failures**: `MissingMethodException` creating `Trigger` (any VALARM) and `PeriodList` (EXDATE/RDATE) | differs |
| Trimmed, Ical.Net rooted | 11 (same patterns, more code kept) | OK | **identical** |
| Native AOT | 7 (same as trimmed; no AOT-specific IL3xxx) | **16 failures**: also `RecurrencePattern`, so every RRULE breaks | differs |
| Native AOT, Ical.Net rooted | 11 | OK, 5.9 MB exe (vs 5.4 MB unrooted) | **identical** |

- **Ical.Net is not trim/AOT-annotated** (no `IsTrimmable`/`IsAotCompatible`). Its
  serialization layer creates types with `Activator.CreateInstance` and reflects over
  `GetMethods`/`GetInterfaces` (IL2070/2072/2075/2077/2080/2087).
- **Rooting the assembly fixes both** (`<TrimmerRootAssembly Include="Ical.Net" />`), for
  about 0.2 MB trimmed or 0.5 MB with Native AOT. Its dependency NodaTime trims cleanly.
- **Native AOT fails worse than trimming** when unrooted: AOT also drops `RecurrencePattern`'s
  constructor, which the IL trimmer happened to keep. Passing a trimmed build is not proof
  that AOT works; test the real AOT build.
- On Windows, Native AOT needs VS Build Tools with the C++ workload, **and**
  `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer` on PATH (for `vswhere.exe`).
  Without it the link step fails with "'vswhere.exe' is not recognized".
- **Recurrence is correct** in every case tried, including the nonexistent 02:30 on
  spring-forward day (moved to 03:30, per RFC 5545).
- **Re-serializing is not byte-exact**: Ical.Net reorders properties, and the parts inside
  RRULE. The meaning is preserved, but writing its output back would churn every task on the
  server. This confirms the design: Norn reads with Ical.Net and patches the raw text itself.
- `RecurrenceRules` (plural) is obsolete in 5.2; use `RecurrenceRule`.
- Pitfall: `AnalysisLevel=none` sets the ILLink warning level to 0 and **silently hides every
  trim warning**. Never use it in Norn projects.

## Fidelity: does Ical.Net keep the meaning of what it wasn't asked to change?

> This check now lives in the test suite (`tests/Norn.Sync.Tests/Fidelity`, plus the Native
> AOT runner `tests/Norn.Sync.Tests.Aot`), with a stricter comparer. It found one more loss
> that the spike missed: Apple Reminders' `X-APPLE-STRUCTURED-LOCATION;VALUE=URI` value gets
> its comma escaped. See `KnownLosses.cs`.

`Fidelity.cs` compares two iCalendar texts with its own small parser (not Ical.Net). It
ignores property order, line folding, name case and parameter quoting, and reports every
property whose meaning changed, appeared or vanished. Two scenarios per input: an unchanged
round-trip, and an edit that completes every task (SUMMARY, STATUS, COMPLETED,
PERCENT-COMPLETE, SEQUENCE). Inputs: the corpus files, plus a **hand-written** file of
edge cases (`Synthetic` in `Fidelity.cs`). The results are identical under JIT and rooted Native AOT.

**Real corpus (Tasks.org, Thunderbird, Nextcloud):** the only change in every file is the
order of RRULE parts inside VTIMEZONE (`BYMONTH=11;BYDAY=1SU` becomes `BYDAY=1SU;BYMONTH=11`),
which RFC 5545 treats as equivalent. Every VTODO property keeps its meaning, in both
scenarios: `X-NORN-TEST`, `X-MOZ-GENERATION`, CATEGORIES split over several lines, Tasks.org's
VALARM description, `:01` seconds, and `RELATED-TO;RELTYPE=PARENT`. Edits changed only the
properties that were set. DTSTAMP and LAST-MODIFIED are not touched automatically.

**Synthetic edge cases:**

| Change | Meaning preserved? |
| --- | --- |
| RRULE parts reordered (`BYDAY=MO,WE;WKST=SU;COUNT=10` becomes `WKST=SU;COUNT=10;BYDAY=MO,WE`) | Yes (FREQ stays first, as RFC 5545 requires) |
| `GEO:40.7128;-74.0060` becomes `GEO:40.712800;-74.006000` | Yes (same number) |
| `DUE;VALUE=DATE-TIME;TZID=...` loses `VALUE=DATE-TIME` | Yes (it's the default) |
| `x-lowercase-prop` becomes `X-LOWERCASE-PROP` | Yes (names are case-insensitive) |
| `X-TEST-PARAMS;OTHER=1,2` becomes `OTHER="1,2"` | **No**: two parameter values become one value containing a comma |

Preserved: an unknown component (`BEGIN:X-NORN-UNKNOWN`), `X-` properties with parameters,
unknown parameters on standard properties (`LOCATION;X-CUSTOM-PARAM=keep`), quoted parameters
containing `:` and `;`, escaped text, multiple CATEGORIES/COMMENT/RELATED-TO lines, absolute
and relative alarms, an undefined TZID, floating times, and `X-APPLE-SORT-ORDER` /
`X-OC-HIDESUBTASKS`. Long UTF-8 lines with emoji are refolded at 75 octets without splitting
characters. Every line is rewritten in alphabetical property order, so any edit reformats
the whole item.

**Round 4, Tasks.org location reminder** (`round-4/00-location-reminder.ics`, added
2026-11-27): no differences in meaning, either unchanged or edited. `GEO:38.897684;-77.036574`
comes back byte-for-byte (Tasks.org already writes 6 decimal places). Tasks.org syncs a
location reminder as a bare `GEO` property only: no place name, radius, or arrive/leave
trigger reaches the server. **Confirmed device-only** (Tasks.org on Android): switching the
reminder from arrival to departure uploaded nothing (the export was identical, DTSTAMP and
SEQUENCE unchanged). A title edit afterwards did upload (`01-departure-and-title-edit.ics`:
new SUMMARY, new DTSTAMP, SEQUENCE 0 to 1), still with no arrive/leave data. Tasks.org reads
Apple Reminders' location alarms (`X-APPLE-PROXIMITY`, `X-APPLE-STRUCTURED-LOCATION`) but
doesn't act on them, and never writes them (per its own tests).

**Gap:** apart from location, the corpus tasks contain no Tasks.org-specific properties
(Tasks.org wrote none for these tasks), so the synthetic file only probes the *kinds* of
things clients write. Captures of Tasks.org's other features would close the gap.

**Pitfall found while building the comparer:** stripping parameter quotes made `OTHER=1,2`
and `OTHER="1,2"` look equal. The comparer now keeps value boundaries. Inspect the raw output
too, not just the comparer's verdict.
