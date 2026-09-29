---
type: feature
status: completed
created: 2026-09-26
completed: 2026-09-26 (817b6c5)
---

# macOS Client (IdNet.Mac)

## Status: Completed (2026-09-26 — 817b6c5)

## Summary

A macOS client `idnet-mac` (project `src/IdNet.Mac`) for `IdNet.Server`, with the same feature set as the Linux
client: profiles, one-time join-link/config import, connect/disconnect, split and full tunnel, runtime exit-node
selection, per-peer access rules, stats, the one-shot CLI commands and the embedded token-guarded web UI. Instead
of copying the Linux client (the shape the removed 2026-09-23 `IdNet.Mac` had, which is why it was removed), the
OS-neutral client application was first extracted into a shared library **`src/IdNet.Client.Core`** behind one
seam, `IClientPlatform`; `src/IdNet.Client` became its Linux implementation and `src/IdNet.Mac` its Darwin one.

## Context

- `IdNet.Core` already carried the Darwin glue from the removed client — `MacTun` (utun control socket),
  `UtunFraming`, `MacNetConfig` (ifconfig/route, the /1 full-tunnel split) — with off-macOS unit tests, and
  `NetConfig` already dispatched to it on macOS. None of that needed changing.
- The removed client's failure mode was duplication: ~2 800 lines of copied engine/profiles/web UI that drifted
  from the Linux client within weeks. The task plan `rename-client-projects.md` had already identified the fix
  (extract `IdNet.Client.Core` with platform seams) as the prerequisite for the Windows and macOS ports.
- What macOS genuinely cannot do (iptables MASQUERADE for exit-node NAT, cgroup v2 + nftables for extended mode)
  had to be expressible, because the web UI is shared with the Linux binary.

## Scope

**Included:**
- New library `src/IdNet.Client.Core` (namespace kept as `IdNet.Client`, so nothing downstream had to be renamed):
  `ClientHost`, `DesktopApp`, `Engine`, `ProfileStore`, `StatsStore`, `AccessRuleStore`, `ExtendedRules`,
  `DomainRules`, `InstanceSocket`, `AppLog`, `DeepLink`, `Cli/*`, `Web/*` + the embedded SPA
- `Platform/IClientPlatform.cs`: the OS seam (`CreateTun`, `ConfigureInterface`, `SetupFullTunnel`/`Teardown`,
  `InstallDnsRedirect`/`Remove`, `SetupExitNodeNat`, `CreateExtendedMode`, `CleanupRouting`, plus
  `ExitNodeUnsupported`/`ExtendedModeUnsupported` reason strings), `IExtendedModeRuntime`, `TunnelRouting`,
  `DnsCacheEntry`, and `NoClientPlatform` (the test/default layer that refuses by name)
- `ClientHost.RunAsync` — the program above the OS, extracted from the Linux `Program.cs`: one-shot commands,
  single instance + `idnet://` hand-off, service mode, web UI, signal handling, shutdown; a
  `DesktopIntegration` hook carries the Linux tray
- `src/IdNet.Client` reduced to the Linux layer: `LinuxPlatform`, `LinuxExtendedMode` (the engine's former
  extended-mode block), `ProcessWatcher`, `DnsInterceptor`, `DomainRuleEngine`, `AppRules`, `Tray`,
  `TrayIntegration`, and a `Program.cs` that is a usage string plus one call
- New `src/IdNet.Mac` (`AssemblyName idnet-mac`): `MacPlatform` + `Program.cs`
- `MacNetConfig.InstallResolver`/`RemoveResolver`/`ResolverFile` — `/etc/resolver/idnet`, the macOS answer to the
  Linux `IDNETDNS` chain (the only form that can name a non-53 port); wired into `NetConfig.CleanupRouting`
- `/api/state` gained `platform {name, extendedMode, extendedModeReason, exitNode, exitNodeReason}`; the shared
  SPA disables the "extended" radio with the platform's reason on hover
- `scripts/build.sh`: cross-compiles `artifacts/idnet-mac` (osx-arm64) by default, `--no-macos` to skip;
  `scripts/install-service-macos.sh` restored (root LaunchDaemon `network.idnet.mac`, `--config FILE|URL`)
- Tests: `MacPlatformTests` (refusals, full-tunnel input validation, resolver file, `/api/state` capabilities);
  `IdNet.Tests` references all three client projects
- Docs: `knowledge-base/macos-client.md` rewritten (un-deprecated), `desktop-client.md` project-layout note +
  `IClientPlatform` paragraph + the new `/api/state` field, `architecture.md`, `index.md`, `README.md` (layout
  table, "Run — macOS client", DNS section, build/service scripts, roadmap), `mesh-access.md`

**Excluded:**
- The project renames from `rename-client-projects.md` (`IdNet.Client` → `IdNet.LinuxClient`, `IdNet.Droid` →
  `IdNet.DroidClient`, binary `idnet-desktop` → `idnet-linux`) — user-facing names and unit names were left alone
- Exit-node role and extended mode on macOS — refused with a reason, not stubbed
- System-wide DNS takeover on macOS (rewriting every network service's DNS servers); only the `idnet` zone is claimed
- A menu-bar status item, an `idnet://` URL scheme (needs a `.app` bundle), `osx-x64`
- Any protocol, server or Android change

## Acceptance Criteria

- [x] `src/IdNet.Mac` publishes a self-contained single-file `osx-arm64` Mach-O binary (`artifacts/idnet-mac`),
      cross-compiled from a non-macOS host
- [x] The macOS client shares profiles, engine, CLI and web UI with `idnet-desktop` byte-for-byte — no copy
- [x] `IdNet.Client.Core` contains no Linux-only dependency (no `/proc`, cgroups, nftables, iptables, `SO_MARK`)
- [x] `idnet-desktop` behaves exactly as before: profiles, web UI, tray, deep link, single instance, extended
      mode, exit-node selection (unchanged code paths behind `LinuxPlatform`/`LinuxExtendedMode`)
- [x] Extended mode and `--exit-node` are refused on macOS with a platform reason, before any kernel call, and
      the reason reaches the web UI
- [x] Full tunnel on macOS refuses without the resolved server IP + overlay IP (the loop-avoidance inputs)
- [x] `*.idnet` resolves through the client's local resolver on macOS (`/etc/resolver/idnet`), removed on
      disconnect and by `cleanup-routing`
- [x] `scripts/install-service-macos.sh --config FILE|URL` installs/removes the `network.idnet.mac` LaunchDaemon
- [x] Solution builds clean; full test suite green (456 tests, of which `MacPlatformTests` adds 9)
- [x] README + knowledge base reflect the three-project client layout

## Notes

- Every file moved into `IdNet.Client.Core` moved with `git mv`, and all but one are detected as renames at the
  default 50% similarity. The exception is `Cli/CliOptions.cs` (48%): the per-binary usage text left it, so
  `git log --follow` needs `-M40%` to walk past the move on that one file.
- The engine's teardown now captures a `TunnelRouting` snapshot (interface, server IP, overlay IP, local subnets)
  before clearing the session — macOS needs the server IP to remove the escape route, which the Linux path never
  had to carry.
- `IntegrationTests.Session_Recovers_After_Peer_Restart` is timing-flaky under a fully parallel run (it passes in
  isolation and is untouched Core code); unrelated to this work.
