---
type: task
status: draft
created: 2026-09-24
---

# Rename Client Projects + Extract IdNet.Client.Core

> **Partly done (2026-09-26, plan `macos-client`).** The extraction half shipped: `src/IdNet.Client.Core` exists
> with the shared client logic and the `IClientPlatform` / `IExtendedModeRuntime` seams, `src/IdNet.Client` is now
> only the Linux layer, and `src/IdNet.Mac` is the first second implementation. The namespace was deliberately
> kept as `IdNet.Client` so nothing downstream had to move at the same time. **What remains is the renames** —
> `IdNet.Client` → `IdNet.LinuxClient` (binary `idnet-desktop` → `idnet-linux`), `IdNet.Droid` →
> `IdNet.DroidClient`, the shared namespace → `IdNet.Client.Core` — and their build/deploy/doc fallout.

## Summary

Restructure the client projects for multi-platform consistency ahead of the Windows client (`IdNet.WinClient`, plan `windows-client.md`) and a future `IdNet.MacClient`: rename `IdNet.Client` → `IdNet.LinuxClient` (binary `idnet-desktop` → `idnet-linux`), rename `IdNet.Droid` → `IdNet.DroidClient` (folder/project/namespace only — Android package id and APK artifact name stay), and extract the platform-neutral client logic (`Engine`, `DesktopApp`, `ProfileStore`, `StatsStore`, `AppLog`, `DeepLink`, Web UI) into a new shared library `IdNet.Client.Core` so each platform client keeps only its OS-specific layer.

## Context

Today the desktop client lives in `src/IdNet.Client` (assembly `idnet-desktop`, namespace `IdNet.Client`) and targets Linux exclusively, while the Android client is `src/IdNet.Droid`. A Windows port would duplicate ~80% of the code (engine lifecycle, profiles, stats, log, embedded web UI, config import) unless the shared part is extracted first.

`IdNet.Core` already holds the protocol (`MeshNode`) and some platform glue (`LinuxTun`/`Tun.cs`, `MacTun`/`MacNetConfig`, `NetConfig`, `SocketMarking`, `DnsServer`, `DnsRedirect`, `ExitNode`). The new `IdNet.Client.Core` sits between: client-application logic that is OS-neutral, consuming `IdNet.Core`.

Touch points for the rename (from a repo-wide search):
- `IdNet.slnx` — project path entry
- `scripts/build.sh`, `scripts/install-service-linux.sh`, `scripts/deploy-client-exit.sh`, `scripts/url-scheme.sh` — binary name, systemd unit names, paths
- `README.md`, `knowledge-base/*.md` — documentation
- `tests/IdNet.Tests/*` — `using IdNet.Client;` references and `ProjectReference`
- `src/IdNet.Server/Program.cs`, `src/IdNet.Server/IdNet.Server.csproj` — comments only
- Android: `scripts/build.sh` (`ANDROID_PROJ`), `src/IdNet.Droid/README.md`, knowledge-base — project paths and namespaces

## Scope

**Included:**
- `git mv src/IdNet.Client src/IdNet.LinuxClient`; project file → `IdNet.LinuxClient.csproj`; namespace `IdNet.Client` → `IdNet.LinuxClient`; assembly name `idnet-desktop` → `idnet-linux`
- `git mv src/IdNet.Droid src/IdNet.DroidClient`; project file → `IdNet.DroidClient.csproj`; namespace `IdNet.Droid` → `IdNet.DroidClient`
- ~~New `src/IdNet.Client.Core/` library with the shared client logic~~ — **done 2026-09-26** (`ClientHost`, `Engine`, `DesktopApp`, `ProfileStore`, `StatsStore`, `AccessRuleStore`, `AppLog`, `DeepLink`, `Cli/`, `Web/`)
- ~~Platform seams in `IdNet.Client.Core`~~ — **done 2026-09-26**: `IClientPlatform` (TUN creation, interface addressing, full-tunnel routing, system-DNS redirect, exit-node NAT, extended mode, cleanup) + `IExtendedModeRuntime`; implemented by `LinuxPlatform` and `MacPlatform`. The instance socket stayed shared (a Unix socket works on both); a Windows port will need a seam for it.
- Rename the shared namespace `IdNet.Client` → `IdNet.Client.Core` (deliberately deferred in the extraction so the move and the rename were separate diffs)
- Update all build/deploy artifacts to the new names: systemd unit (`idnet-linux.service`), deploy scripts, `url-scheme.sh`, README, knowledge-base docs, test project references
- Extended mode code (`AppRules`, `DomainRules`, `DomainRuleEngine`, `ProcessWatcher`, `DnsInterceptor`) stays in `IdNet.LinuxClient`; `IdNet.Client.Core` exposes the hook points `Engine` needs (the `Session.Watcher`/`Session.Interceptor` slots) without Linux dependencies

**Excluded:**
- The Windows client itself (`IdNet.WinClient`) — separate plan `windows-client.md`
- Android package id `network.idnet.app`, `AndroidManifest` identity, APK artifact name (`idnet-android.apk`) — untouched, so installed apps and updates keep working
- `IdNet.Core`, `IdNet.Server` internals (comments referencing old names updated, no logic changes)
- Any behavioral changes — pure rename + extraction

## Acceptance Criteria

- [ ] `IdNet.slnx` builds clean with `src/IdNet.LinuxClient` and `src/IdNet.Client.Core`
- [ ] `git log --follow` shows renames, not delete+add, for every moved file
- [ ] Binary output is `artifacts/idnet-linux`; all scripts/systemd units reference the new name
- [ ] `scripts/build.sh` builds the Android APK from `src/IdNet.DroidClient` with unchanged package id and APK name
- [ ] `tests/IdNet.Tests` pass (references updated to `IdNet.Client.Core` / `IdNet.LinuxClient`)
- [ ] `IdNet.Client.Core` has no Linux-specific dependencies (no `/proc`, `nftables`, Unix sockets, `SO_MARK` in its own code — only behind the platform abstractions)
- [ ] `IdNet.LinuxClient` behaves exactly as before: profiles, web UI, deep link, single instance, extended mode, exit-node selection
- [ ] README + knowledge-base docs reflect the new project layout

## Approach

1. **Extract first, rename second** (smaller diffs per commit):
   a. Create `src/IdNet.Client.Core`, `git mv` the shared files there, introduce the platform abstractions (e.g. `ITunFactory`, `INetConfig`, `IInstanceChannel`, optional `IExtendedModeHooks`), keep namespace `IdNet.Client` temporarily so callers compile unchanged.
   b. `git mv src/IdNet.Client src/IdNet.LinuxClient`, rename namespaces (`IdNet.Client` → `IdNet.LinuxClient` for the OS layer; shared code settles on namespace `IdNet.Client.Core`), assembly `idnet-desktop` → `idnet-linux`, update slnx/tests.
   c. `git mv src/IdNet.Droid src/IdNet.DroidClient`, rename namespace + csproj, update `scripts/build.sh` and docs.
2. **Deploy artifacts**: install-service/deploy scripts, url-scheme.sh, systemd unit name — sed-style rename with a repo-wide grep verification afterwards.
3. **Docs**: README, knowledge-base (desktop-client.md, android-client.md, architecture.md).
4. Verify: full `dotnet build` + test suite, Android compile check (`dotnet build src/IdNet.DroidClient -c Release`).

## Risks & Open Questions

- Systemd unit rename (`idnet-desktop.service` → `idnet-linux.service`) breaks existing installations until re-run of `install-service-linux.sh`; the installer already handles legacy-unit replacement (the desktop role removes a running container client install in place) — extend the same pattern.
- Namespace churn in tests: `using IdNet.Client;` appears in several test files; decide whether tests reference `IdNet.Client.Core` (shared logic) or `IdNet.LinuxClient` (platform layer) per file.
- The abstraction seam for extended mode must not regress the in-progress `extended-mode` plan (its remaining wires touch `Engine`/`Session` which move to `IdNet.Client.Core`).
