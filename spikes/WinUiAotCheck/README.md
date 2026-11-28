# Spike: WinUI 3 on .NET 11 with Native AOT

Answers "does Norn's UI stack work on .NET 11?" for [ADR 0004](../../docs/adr/0004-target-latest-dotnet.md).
Not part of `Norn.slnx`.

A minimal unpackaged WinUI 3 app using the controls the design calls for: a Mica backdrop, a
NavigationView and a ListView bound to a collection. It writes a marker file and closes itself
after 2 seconds, so it can be checked from a script.

```powershell
dotnet publish spikes/WinUiAotCheck -c Release -o out/winui-check
out/winui-check/WinUiAotCheck.exe out/winui-check/marker.txt   # a window flashes for 2 s
Get-Content out/winui-check/marker.txt   # ok runtime=11.0.0 aot=True items=3
```

If it fails, it writes the unhandled exception to `marker.txt.error.txt`.

## Result (2026-11-27)

Windows App SDK 2.7.0, .NET SDK 11.0.100, Native AOT: **launches and runs, with no warnings**
(4.8 MB exe; about 140 MB of self-contained Windows App SDK runtime alongside it). .NET 10
behaves the same way, including every failure below.

## Rules for Norn.App (M2)

Each of these crashed the app at startup until fixed, on .NET 10 and .NET 11 alike:

1. **`<EnableMsixTooling>true</EnableMsixTooling>`, even unpackaged.** Without it the compiled
   XAML (`.xbf`) and `resources.pri` aren't produced, and the app fails with "Cannot locate
   resource from 'ms-appx:///MainWindow.xaml'".
2. **Pass WinUI collections it can marshal, such as `ObservableCollection<T>`, not arrays.**
   Under Native AOT, CsWinRT only generates marshalling code at build time; `ItemsSource =
   new[] { ... }` fails with "The parameter is incorrect".
3. **`<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`.** CsWinRT's generated marshalling code is
   `unsafe`. Without this the generator silently skips it and the app fails at runtime. The
   warning (CsWinRT1030) only appears with
   **`<CsWinRTAotWarningLevel>2</CsWinRTAotWarningLevel>`**, which Norn.App should set and treat
   as an error.

Also: `dotnet` picks its SDK from the nearest `global.json`, so to try another SDK, run it
from outside the repo.
