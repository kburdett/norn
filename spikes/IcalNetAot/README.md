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
