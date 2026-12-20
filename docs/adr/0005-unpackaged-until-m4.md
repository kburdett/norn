# 5. Ship Norn.App unpackaged until M4

Date: 2026-11-28

## Status

Accepted. Its end date is lifted (Dec 19, 2026): Norn stays unpackaged for good. Both reasons for
packaging turned out to work without identity (app notifications register their own activator;
start at sign-in is a Run key), MSIX must be signed, and the Store isn't wanted. Norn ships with
a per-user Inno Setup installer; see the design doc's "Installing".

## Context

The design leaned toward a packaged MSIX app, because reminder notifications and the
run-at-startup task need package identity. Both come in M4. M2 (the read-only app) and M3
(editing) need nothing that requires identity.

An unpackaged WinUI 3 app on .NET 11 with Native AOT is verified to work
([spikes/WinUiAotCheck](../../spikes/WinUiAotCheck/README.md)). It runs straight from
`dotnet run` or VS Code, with no certificate, signing or install step. A packaged app needs a
self-signed certificate and a register/install step on every run, which slows the VS Code
development loop.

## Decision

- `Norn.App` is unpackaged (`WindowsPackageType=None`, Windows App SDK self-contained) through
  M2 and M3.
- In M4, add the MSIX manifest, a self-signed certificate and sideload install, when
  notifications and the startup task need them. This answers the design's open question:
  packaged, yes, from M4.
- Until then, app code avoids APIs that only work with package identity. Windows Credential
  Manager (`PasswordVault`) works without it.

## Consequences

- Packaging problems surface in M4 rather than now. The spike's rules (MSIX tooling, AOT-safe
  collections, unsafe blocks) already apply to the unpackaged app, which narrows what can
  differ.
- Data lives in `%LOCALAPPDATA%\Norn` either way, so moving to MSIX doesn't move the database.
