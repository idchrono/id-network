---
type: Domain
title: Leak guard (OS internet block while the tunnel is the intended path)
description: Desktop firewall kill switch — while a full-tunnel connect desire stands, the OS blocks the host's plain internet egress (LAN and the tunnel stay open); armed at the Connect press, released only by an explicit Disconnect, surviving crashes; the doctor's first layer and the hero's blocked wording.
tags: [client, firewall, leak-guard, linux, macos, windows, kill-switch]
status: stable
generated: { by: agent/qwen3.8-flash, at: 2026-11-10T15:40:00+05:00 }
sources:
  - id: issue-123
    resource: https://github.com/idchrono/id-network/issues/123
    title: 'Leak guard: OS-firewall internet block while the tunnel is the intended path (desktop)'
  - id: seam
    resource: src/IdNet.Client.Core/Platform/ILeakGuard.cs
    title: ILeakGuard — the install/refresh/remove seam (GuardPolicy in IdNet.Core.Net; egress-only invariant in the doc comment)
  - id: linux-guard
    resource: src/IdNet.Core/Net/LeakGuard.cs
    title: Linux chain builders (IDNETGUARD/IDNETGUARD6, fwmark exemption, jump attach/teardown) + the GuardPolicy record
  - id: pf-guard
    resource: src/IdNet.Core/Net/PfLeakGuard.cs
    title: macOS pf marker block (const tables, pass/block order, pfctl -n validate-then-load, byte-identical restore)
  - id: win-guard
    resource: src/IdNet.Core/Net/WinLeakGuard.cs
    title: Windows profile-policy flip + idnet-guard-* allow rules (one PowerShell -EncodedCommand) + the restore snapshot file
  - id: lifecycle
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: the lifecycle region — arm at RequestConnect, refresh at the Connected edge, remove at RequestDisconnect / target switch; LeakGuardQualifies / LeakGuardIntent
  - id: check
    resource: src/IdNet.Client.Core/Diagnostics/Checks/LeakGuardCheck.cs
    title: the leak-guard doctor check — the verdict table
---

# Purpose

When the tunnel is the intended internet path, a dead tunnel must NOT silently hand the host its physical route back: the user chose "internet through the mesh", so between sessions the honest state is **no internet, LAN only**. The leak guard enforces exactly that in the OS firewall (never with routing tricks, so it survives the client's own death): while the connect desire stands, plain internet egress is blocked; the tunnel rides an explicit exception; the LAN keeps working; and the machine stays reachable **from** the LAN.

This is a leak-prevention feature with a user-visible contract: pressing **Connect** arms the block before the first dial (no window between press and first packet where a plain route would be the honest one), and pressing **Disconnect** is the only intent that restores plain internet.

# The invariant (every line of code here follows it)

* **Egress only.** The block lives in the OUTPUT/outbound direction. INPUT is never touched: a guarded machine is still reachable FROM the LAN (shares, SSH, the web UI keep answering).
* **LAN stays.** Directly-connected v4/v6 subnets ∪ `Routing.LocalSubnets` are on the allow-list — broadcast (255.255.255.255/32), multicast (224.0.0.0/4), DHCP renew (udp 67→68), and v6 link-local/ND (`fe80::/10`, `ff00::/8`) always pass.
* **The client itself must keep working.** idnet's own control/data sockets ride the platform's process-identity exemption, so the tunnel can dial the server from behind its own block.
* **Failures keep the block; only user intent lifts it.** Session drops, connect failures, retries and even process death never remove it — the strict block is deliberate ("block + retry forever"). `Doctor` distinguishes the states, never auto-fixes.

# Lifecycle (= the connect desire)

| Event | Guard action (DesktopApp, plan #123) |
|---|---|
| **Connect pressed** (validation passed, before `Engine.Connect` dials) | **Install** — qualification: platform has the seam && route mode Full && not mesh-only && the unmatched-traffic target is not "this device" (`Routing.DefaultExitNodeId != Gateway.Local`). Install failure logs an error and the connect proceeds; the doctor reports the gap. |
| Session reaches **Connected** (the StateChanged edge) | **Refresh** = re-converge with what only a live session knows: the TUN interface name (`Engine.TunInterfaceName`) and the pinned DoH provider IPs (`Engine.DohProviderAddresses`). |
| Live **target/mode switch off the tunnel path** (gateway → "this device", route mode → mesh; the engine fires StateChanged) | **Remove** — internet restored while the session lives. Switching back re-arms at the next Connected edge / press. |
| **Disconnect pressed** | **Remove** — the canonical restore-internet action, executed before the async engine teardown. |
| Session dies / retries / budget exhausted | **Nothing** — the block stands (the `/api/state` overlay says so, see below). |
| Process killed / crashes | **Nothing in-process** — the OS state persists by design; `cleanup-routing` at the next start drains the leftovers (see [desktop client](../../clients/desktop-client.md)). A corrupt Windows snapshot keeps the block (leak-safe) but deletes the file. |

`GET /api/state` carries `leakGuard` (the lifecycle truth; `false`/absent on guard-less hosts — Android has no seam and never arms) and, while the block stands and no session holds, the status projection replaces the engine's exhausted-budget "press Connect" text with **"leak guard active — internet blocked, retrying"**; the Connection hero shows **"connection lost — internet stays blocked by the leak guard (LAN only); retries continue, press Disconnect to restore"** whenever `leakGuard && state != connected` — and says NOTHING while Connected with the guard working (the guard is silent when it does its job).

# Per-platform mechanics

| | Linux | macOS | Windows |
|---|---|---|---|
| Where | `iptables` chains `IDNETGUARD` (+ `ip6tables` twin `IDNETGUARD6` when ip6tables exists), attached via `-A OUTPUT -j IDNETGUARD`; built/stored in `IdNet.Core/Net/LeakGuard.cs`, wired through `LinuxPlatform` | a marker block in `/etc/pf.conf` (`PfLeakGuard`), loaded with `pfctl -n` validation first and byte-identical restore on any failure (the #46 rule), wired through `MacPlatform` | current profile's `firewallpolicy` outbound flipped to `blockoutbound` + an `idnet leak guard` rule group of `-Direction Outbound -Action Allow` rules (`WinLeakGuard`), wired through `WinPlatform` |
| Client exemption | socket fwmark `0x4944` (`MeshNode.SocketMark`) — `-m mark --mark 0x4944/0xffffffff` | no mark/exe match on Darwin → `const` pf tables `<idnetguard>` (server IPs) + `<idnetguard_doh>` (pinned DoH IPs) allow the exact control/443 endpoints | `-Program '<this exe>'` on the group's self rule (WFP process match) |
| Interface rule | `-o <tun>` ACCEPT (the tunnel path passes) | `pass out quick on <utunN> keep state` | `-InterfaceAlias '<tun>'` allow rule (the spike: `netsh add rule` has no interface parameter — PowerShell `New-NetFirewallRule` does) |
| Ordering | every allow first, catch-all `-j DROP` last (top-down evaluation) | first-match: `pass in quick all keep state` (INPUT + reply states) → allow-passes → explicit `block drop out quick all` (the implicit deny IS the enforcement; the line names it) | allow rules + the default block is the profile policy itself; mesh belt `100.64.0.0/10` destination-scoped as well |
| Undo | `-D OUTPUT -j`, `-F`, `-X` per family — converge-first installs, so a crash's half-state is rewritten, never doubled | strip the marker block, reload `pf.conf` only when it owned something | `netsh … firewallpolicy=<snapshot>` restored verbatim (inbound semantics kept as found) + group delete; snapshot = `<config dir>/leak-guard.json` written atomically BEFORE the first mutation, never overwritten once standing |

**Reboot semantics (accepted gaps, #123 decision record):** Linux and macOS block in kernel structures that do NOT survive reboot — a machine rebooted mid-guard comes up with plain internet until the service reconnects and the Connect press re-arms (window: boot → service start). Windows flips a persistent profile policy: the block SURVIVES reboot (a guarded machine stays blocked until Disconnect/cleanup-routing) — that is why the snapshot file is written before the first mutation. Killed-client debris on any platform is drained by `cleanup-routing` (the guard's chains/jump/mark lines are in `NetConfig.RoutingLeftoversPresent`, the marker-block detectors and `WinLeakGuard.Remove` ride the same cleanup call).

# Doctor (first layer, never a gate)

`DiagLayer.LeakGuard` **leads** the walk — the one exception to the append-at-end rule (serialization is enum-by-name, so the insert is wire-safe): while the guard holds, "server unreachable" means "LAN only", and no lower gate may hide the verdict. `leak-guard` compares the DesktopApp INTENT (`LeakGuardIntent()`: armed flag + the exact `GuardPolicy` last installed) against the platform probe (`IClientDiagnostics.LeakGuardProbe(expected)` → `LeakGuardObserved(Installed, AllowListMatches, Detail)`, pure parsers `LinuxProbe.AssessGuard` / `MacProbe.ParseGuard` / `WinProbe.ParseGuard`):

* armed + matching → **pass** "leak guard armed: internet blocked, LAN allowed"
* armed + not standing → **fail** "leak guard armed but egress is not blocked — traffic is leaving direct" (the detector this feature exists for)
* armed + drifted allow-list → **warn** "…stale allow-list — it refreshes on the next session" (drift only ever narrows)
* not armed + standing → **fail** "leak guard debris while disconnected — run cleanup-routing"
* not armed + quiet → **pass**

Suite probes are deliberately originated BY the client process — the guard's mark/program/table exemption covers exactly that traffic, so a standing guard never blinds the doctor (see [diagnostics-doctor](../observability/diagnostics-doctor.md)).

# Operator notes

* **"Restore internet" = press Disconnect**, not "stop the service": stopping/quitting the client leaves the OS block in place (by design — a stopped guard with a standing desire is the leak). If the client is gone entirely: `idnet cleanup-routing` drains it; on Windows it restores the snapshot policy, on Linux deletes the chains/jump, on macOS strips the pf block (see [deploy-run](../../guides/deploy-run.md)).
* The hero says it too: *"…press Disconnect to restore"*.
* Android deliberately has no seam — VpnService already holds the device's routes; the guard is desktop-only.

# Dependencies

* Seam `ILeakGuard` in Client.Core/Platform beside [IClientPlatform](../../../src/IdNet.Client.Core/Platform/IClientPlatform.cs); `GuardPolicy` lives in `IdNet.Core.Net` (the seam takes it — Core never sees Client types, the direction rule).
* LAN truth is computed by the caller (`DesktopApp`): interface-table CIDRs (overlay space skipped) ∪ [routing.json](routing-settings.md) `LocalSubnets`; server addresses resolved NUMERIC (hostnames never reach a rule; resolution failure keeps the guard on its process exemption alone).
* Mode interaction: the guard follows [route modes](route-modes.md) — Full tunnel arms, Mesh only and the "this device" target never do.
