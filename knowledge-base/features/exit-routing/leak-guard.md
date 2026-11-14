---
type: Domain
title: Leak guard (OS internet block while the tunnel is the intended path)
description: OS kill switch — while a full-tunnel connect desire stands, the OS blocks plain internet egress (LAN and the tunnel stay open): desktop firewall blocks (iptables/pf/WFP) and Android's blocking VpnService stub; armed at the Connect press, released only by an explicit Disconnect; the doctor's first layer and the hero's blocked wording.
tags: [client, firewall, leak-guard, linux, macos, windows, android, kill-switch]
status: stable
generated: { by: agent/175-qwen3.8-flash-next, at: 2026-11-14T15:20:00+05:00 }
sources:
  - id: issue-180
    resource: https://github.com/idchrono/id-network/issues/180
    title: 'Remove the obsolete advertised LAN subnets feature (wire, API, routing, rules)'
  - id: issue-177
    resource: https://github.com/idchrono/id-network/issues/177
    title: 'macOS guard silently never armed (`pfctl -n` without `-f`) + desktop full-tunnel self-DoS and doctor blind-spot hardening — the validate is `-n -f <path>`; an Install failure is remembered on the intent (`_guardArmError`) and the doctor FAILs it naming the arm error'
  - id: issue-175-doctor-dialect
    resource: https://github.com/idchrono/id-network/issues/175
    title: 'Linux leak-guard probe compared the `iptables -S` dump against install-dialect fragments — every host-IP allow read "missing" forever (doctor warn on healthy hosts); `LinuxProbe.NormalizeSavedRule` now folds the saved dialect back before comparing'
  - id: issue-168
    resource: https://github.com/idchrono/id-network/issues/168
    title: 'Leak guard opens plain internet during the reconnect banner''s disconnect→connect gap — keepLeakGuard keeps the block through the automated reconnect (desktop) and keeps the VpnService alive (Android)'
  - id: issue-148
    resource: https://github.com/idchrono/id-network/issues/148
    title: 'Service start never runs cleanup-routing despite docs; stale prio-100 rule degrades a new session to guard-on-no-tunnel'
  - id: issue-172
    resource: https://github.com/idchrono/id-network/issues/172
    title: 'Leak guard must yield to exit-node "this device" — an idle target switch, a local-target press and a local-target start all converge a standing block away'
  - id: dns-doh-failover-cache
    resource: https://github.com/idchrono/id-network/issues/131
    title: 'Client resolver: DNS response cache + ordered multi-provider DoH failover via DnsForwarder'
  - id: issue-123
    resource: https://github.com/idchrono/id-network/issues/123
    title: 'Leak guard: OS-firewall internet block while the tunnel is the intended path (desktop)'
  - id: issue-147
    resource: https://github.com/idchrono/id-network/issues/147
    title: 'Leak guard v4 chain lacks the loopback-dst exception: dns-forwarding redirect dropped when system DNS is not loopback'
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
    title: the lifecycle region — arm at RequestConnect, refresh at the Connected edge, remove at RequestDisconnect / target switch (engine OR routing event) / press or start under a local target (`ReconcileLeakGuardForLocalTarget`, latched `_guardBlockMayStand`); LeakGuardQualifies / LeakGuardIntent
  - id: tunnel-api
    resource: src/IdNet.Client.Core/Web/Api/TunnelApi.cs
    title: POST /api/disconnect's optional {"keepLeakGuard":true} payload (read raw, malformed = plain Disconnect)
  - id: reconnect-ui
    resource: src/IdNet.Client.Core/Web/ui/src/reconnect.ts
    title: the reconnect banner's thunk — the disconnect half sends keepLeakGuard, the connect half re-arms over the standing block
  - id: droid-dispatcher
    resource: src/IdNet.Client.Droid/ApiDispatcher.cs
    title: the /api/disconnect intercept parses the same flag and mirrors it into the STOP intent's KEEP_LEAK_GUARD extra
  - id: check
    resource: src/IdNet.Client.Core/Diagnostics/Checks/LeakGuardCheck.cs
    title: the leak-guard doctor check — the verdict table
  - id: issue-126
    resource: https://github.com/idchrono/id-network/issues/126
    title: 'Android leak guard: keep a blocking VpnService established across network handovers'
  - id: android-guard
    resource: src/IdNet.Client.Droid/AndroidPlatform.cs
    title: the Android seam — blocking guard-stub bake/re-bake (EnsureGuardStubLocked), the AndroidTun gone-hook hold, disarm-first Remove, stub retire in Establish
  - id: android-service
    resource: src/IdNet.Client.Droid/IdNetVpnService.cs
    title: the guard's Android shell surface — the blocked-state notification line and OnRevoke as user intent
---

# Purpose

When the tunnel is the intended internet path, a dead tunnel must NOT silently hand the host its physical route back: the user chose "internet through the mesh", so between sessions the honest state is **no internet, LAN only**. The leak guard enforces exactly that in the OS — on the desktops in the firewall (never with routing tricks, so the block survives the client's own death), on Android as a **blocking VpnService interface** (the tunnel's own default route, a black-hole stub between sessions — process-bound, see [Per-platform mechanics](#per-platform-mechanics)): while the connect desire stands, plain internet egress is blocked; the tunnel rides an explicit exception; the LAN keeps working; and the machine stays reachable **from** the LAN.

This is a leak-prevention feature with a user-visible contract: pressing **Connect** arms the block before the first dial (no window between press and first packet where a plain route would be the honest one), and pressing **Disconnect** is the only intent that restores plain internet.

# The invariant (every line of code here follows it)

* **Egress only.** The block lives in the OUTPUT/outbound direction. INPUT is never touched: a guarded machine is still reachable FROM the LAN (shares, SSH, the web UI keep answering).
* **LAN stays.** Directly-connected v4/v6 subnets ∪ `Routing.LocalSubnets` are on the allow-list — broadcast (255.255.255.255/32), multicast (224.0.0.0/4), DHCP renew (udp 67→68), and v6 link-local/ND (`fe80::/10`, `ff00::/8`) always pass.
* **The client itself must keep working.** idnet's own control/data sockets ride the platform's process-identity exemption, so the tunnel can dial the server from behind its own block.
* **System DNS passes the Linux guard.** Besides `-o lo`, the v4 chain accepts loopback-destination egress not yet riding lo (`-d 127.0.0.0/8 ! -o lo`): under `dns-forwarding`, `DnsRedirect`'s REDIRECT rewrites unmarked apps' `:53` queries to `127.0.0.1:<localPort>` **before** filter/OUTPUT evaluates, and the output interface stays the physical NIC until after the guard — `-o lo` alone never matches the rewritten query and it would hit the DROP (#147). The `! -o lo` guard keeps resolver-stub hosts (`127.0.0.53`) on the unchanged `-o lo` path; the v6 chain needs no twin because `DnsRedirect` installs v4-only rules.
* **Failures keep the block; only user intent lifts it.** Session drops, connect failures, retries and even process death never remove it — the strict block is deliberate ("block + retry forever"). `Doctor` distinguishes the states, never auto-fixes. The reconnect banner's disconnect half is deliberately NOT that intent (`keepLeakGuard`, see [Lifecycle](#lifecycle-connect-desire)) — between its two halves the tunnel is down and the desire stands, which is precisely the window the guard exists to hold.
* **"This device" means plain internet — actively** (#172). The local unmatched-traffic target is not merely *never guarded*: every convergence point (press, routing change, start) LIFTS a block an earlier tunnel-target desire left standing, and the `leakGuard` `/api/state` flag converges with OS reality instead of a stale "armed" memory — the `_guardBlockMayStand` latch (true at process start and after an Install, false after a lift was attempted) keeps that lift idempotent and silent on a clean seam, so the repeated `RoutingSettings.Changed` events one save produces cost at most one OS Remove.

# Lifecycle (= the connect desire)

| Event | Guard action (DesktopApp, plan #123) |
|---|---|
| **Connect pressed** (validation passed, before `Engine.Connect` dials) | **Install** — qualification: platform has the seam && the unmatched-traffic target is not "this device" (`Routing.DefaultExitNodeId != Gateway.Local`). Install failure logs an error and the connect proceeds — and since [#177](https://github.com/idchrono/id-network/issues/177) the failure is **remembered on the intent** (`DesktopApp._guardArmError`, cleared by the next arm attempt, a lift or a removal), so the doctor reports it as its own fail verdict instead of the gap hiding behind a quiet "not armed" pass. NOT qualified (#172): the press **LIFTS** a standing block (a predecessor's or an earlier tunnel-target desire's) instead of merely skipping the arm — every desired-state retry funnels through the same convergence. |
| Session reaches **Connected** (the StateChanged edge) | **Refresh** = re-converge with what only a live session knows: the TUN interface name (`Engine.TunInterfaceName`) and the pinned DoH provider IPs — the **union** over every DoH provider of the live session (all `DohProviderState.Pins`, plan [#131](https://github.com/idchrono/id-network/issues/131)) through `Engine.DohProviderAddresses` → `GuardPolicy.DoHAddresses`: one ACCEPT rule per provider address (tcp/443), so every provider stays reachable for failover — plus the session's **plain forwarder endpoints** (`Engine.PlainDnsEntries` → `GuardPolicy.PlainDnsAddresses`, plan [#135](https://github.com/idchrono/id-network/issues/135)): one ACCEPT pair **per (address, port)** (udp AND tcp — a truncated answer retries over TCP at the same tuple) for each configured `IPv4:port`, so a mixed list's plain entries pass the guard too; plain addresses are never double-exempted as 443. |
| **Target switch off the tunnel path** (gateway → "this device") | **Remove** — internet restored. Two event halves (#172): a live flip lands via the engine's StateChanged, and an IDLE flip (the picker persists routing.json with no session at all) lands on the `RoutingSettings.Changed` subscription — DesktopApp re-evaluates the guard on every settled routing change, removal latched. Switching back re-arms at the next Connected edge / press; the event half NEVER installs (that stays the session edge). |
| **Disconnect pressed** | **Remove** — the canonical restore-internet action, executed before the async engine teardown. |
| Reconnect banner's drop half (`POST /api/disconnect {"keepLeakGuard":true}`) | **Nothing** — the automated disconnect→connect is NOT the "stop" intent (the user pressed "reconnect", the desire to ride the tunnel never changed): the block stands through the gap and the follow-up Connect press re-installs it (idempotent converge). Absent/garbage body = a plain Disconnect. On Android the VpnService also **stays** — its interface IS the hold, StopSelf would drop it (the gone-hook re-bakes the stub as the session falls); only a plain STOP stops self. |
| Session dies / retries / budget exhausted | **Nothing** — the block stands (the `/api/state` overlay says so, see below). |
| Process killed / crashes | **Nothing in-process** — the OS state persists by design; the leftovers are drained at the next start: the `--config` service start runs the `cleanup-routing` drain automatically before auto-connect (plan [#148](https://github.com/idchrono/id-network/issues/148)); EVERY start (any mode, #172) additionally runs `ReconcileLeakGuardForLocalTarget()` before the service connect / desire-restore can dial — target-gated: with `ExitNodes.Default = "local"` any standing block is debris and goes, with a tunnel intent NOTHING is touched; and the one-shot `cleanup-routing` command drains by hand any time (see [desktop client](../../clients/desktop-client.md)). A corrupt Windows snapshot keeps the block (leak-safe) but deletes the file. On Android the interface dies with the process — the always-on restart re-arms on the next service start. |

The SAME table drives Android (#126) — its seam implementation translates the actions: Install/Refresh = the blocking guard stub (or the live session interface, which is the block by construction), Remove = drop the stub, and every session-interface death while armed immediately re-bakes the stub (the gone-hook), so handovers and exhausted budgets keep the hold without any DesktopApp change.

`GET /api/state` carries `leakGuard` (the lifecycle truth; `false`/absent only on guard-less hosts — Android has carried the seam since #126 and reports it like the desktops do), and, while the block stands and no session holds, the status projection replaces the engine's exhausted-budget "press Connect" text with **"leak guard active — internet blocked, retrying"**; the Connection hero shows **"connection lost — internet stays blocked by the leak guard (LAN only); retries continue, press Disconnect to restore"** whenever `leakGuard && state != connected` — and says NOTHING while Connected with the guard working (the guard is silent when it does its job). On Android the same wording rides the ongoing notification (see Operator notes).

# Per-platform mechanics

| | Linux | macOS | Windows | Android (#126) |
|---|---|---|---|---|
| Where | `iptables` chains `IDNETGUARD` (+ `ip6tables` twin `IDNETGUARD6` when ip6tables exists), attached via `-A OUTPUT -j IDNETGUARD`; built/stored in `IdNet.Core/Net/LeakGuard.cs`, wired through `LinuxPlatform` | a marker block in `/etc/pf.conf` (`PfLeakGuard`), validated with **`pfctl -n -f <path>`** first — the `-f` is NOT optional: `pfctl -n <path>` (no `-f`) rejects the bare path with "filename required with -f option", which is exactly how every macOS guard **silently never armed** until [#177](https://github.com/idchrono/id-network/issues/177) (the throw landed in the arm-failure log, the connect proceeded, the doctor stayed blind) — and byte-identical restore on any failure (the #46 rule), wired through `MacPlatform` | current profile's `firewallpolicy` outbound flipped to `blockoutbound` + an `idnet leak guard` rule group of `-Direction Outbound -Action Allow` rules (`WinLeakGuard`), wired through `WinPlatform` | the **VpnService interface itself**: every session Establish bakes `SetBlocking(true)` so the tunnel owns the default route — a dead tunnel black-holes instead of falling back; between sessions a **stub** holds the line (`AndroidPlatform.EnsureGuardStubLocked`: `/32` address — last session's overlay IP, else link-local `169.254.255.1` — default route, no DNS servers), wired through `AndroidPlatform : ILeakGuard` |
| Client exemption | socket fwmark `0x4944` (`MeshNode.SocketMark`) — `-m mark --mark 0x4944/0xffffffff` | no mark/exe match on Darwin → `const` pf tables `<idnetguard>` (server IPs) + `<idnetguard_doh>` (the union of pinned DoH IPs — one entry per provider address) allow the exact control/443 endpoints; plain forwarder entries (plan [#135](https://github.com/idchrono/id-network/issues/135)) need their own `pass out quick … to <addr> port <port>` pairs (both protocols) — not table material, they are emitted per pair into the block | `-Program '<this exe>'` on the group's self rule (WFP process match) | `VpnService.Protect(fd)` — idnet's own control/data sockets (Engine's `ProtectSocket` hook) bypass the tunnel route, so the guard dials the server from behind its own block |
| Interface rule | `-o <tun>` ACCEPT (the tunnel path passes) | `pass out quick on <utunN> keep state` | `-InterfaceAlias '<tun>'` allow rule (the spike: `netsh add rule` has no interface parameter — PowerShell `New-NetFirewallRule` does) | none needed — the session interface IS the tunnel path; the stub has no reader, so anything aimed at it just drops |
| Ordering | every allow first, catch-all `-j DROP` last (top-down evaluation) | first-match: `pass in quick all keep state` (INPUT + reply states) → allow-passes → explicit `block drop out quick all` (the implicit deny IS the enforcement; the line names it) | allow rules + the default block is the profile policy itself; mesh belt `100.64.0.0/10` destination-scoped as well | LAN stays via `ExcludeRoute` per policy CIDR (API 33+ `IpPrefix` overload, skipped with a warning below 33; on real devices the call is currently [inert](../../clients/android-client.md#known-issues--platform-limitations) — the stub then over-blocks, LAN included: fail-safe); IPv6 is not covered — the Android session interface never bakes v6 routes either |
| Undo | `-D OUTPUT -j`, `-F`, `-X` per family — converge-first installs, so a crash's half-state is rewritten, never doubled | strip the marker block, reload `pf.conf` only when it owned something | `netsh … firewallpolicy=<snapshot>` restored verbatim (inbound semantics kept as found) + group delete; snapshot = `<config dir>/leak-guard.json` written atomically BEFORE the first mutation, never overwritten once standing | `Remove()` disarms FIRST then closes the stub fd (the gone-hook is armed-gated, so a later Disconnect can never resurrect it); a session interface is closed by the engine's own teardown; re-bakes establish new before releasing old, and a failed re-bake leaves the standing stub untouched (leak-safe) |

**Reboot semantics (accepted gaps, #123 decision record):** Linux and macOS block in kernel structures that do NOT survive reboot — a machine rebooted mid-guard comes up with plain internet until the service reconnects and the Connect press re-arms (window: boot → service start). Windows flips a persistent profile policy: the block SURVIVES reboot (a guarded machine stays blocked until Disconnect/cleanup-routing) — that is why the snapshot file is written before the first mutation. Android's block is interface-bound like the tunnel itself: process death or reboot drops it (a stub cannot outlive the app's VPN slot); the always-on restart / desire restore re-arms on the next service start. Killed-client debris on any desktop platform is drained by `cleanup-routing` (the guard's chains/jump/mark lines are in `NetConfig.RoutingLeftoversPresent`, the marker-block detectors and `WinLeakGuard.Remove` ride the same cleanup call); Android has nothing to drain — its `CleanupRouting` releases this process's standing stub if one exists.

# Doctor (first layer, never a gate)

`DiagLayer.LeakGuard` **leads** the walk — the one exception to the append-at-end rule (serialization is enum-by-name, so the insert is wire-safe): while the guard holds, "server unreachable" means "LAN only", and no lower gate may hide the verdict. `leak-guard` compares the DesktopApp INTENT (`LeakGuardIntent()`: armed flag + the exact `GuardPolicy` last installed) against the platform probe (`IClientDiagnostics.LeakGuardProbe(expected)` → `LeakGuardObserved(Installed, AllowListMatches, Detail)`, pure parsers `LinuxProbe.AssessGuard` / `MacProbe.ParseGuard` / `WinProbe.ParseGuard`):

* armed + matching → **pass** "leak guard armed: internet blocked, LAN allowed"
* armed + not standing → **fail** "leak guard armed but egress is not blocked — traffic is leaving direct" (the detector this feature exists for)
* arm FAILED (the connect intent requires the guard but Install threw) → **fail** "leak guard required by the connect intent but its install failed — traffic is leaving direct", the hint carrying `Arm error: <message>` (#177: a failed macOS arm — see the `pfctl -n -f` story below — read as a quiet idle pass; the desire + its error now surface verbatim)
* armed + drifted allow-list → **warn** "…stale allow-list — it refreshes on the next session" (drift only ever narrows)
* not armed + standing → **fail** "leak guard debris while disconnected — run cleanup-routing"
* not armed + quiet → **pass**

Android has the intent seam but no `IClientDiagnostics` probe → the check **Skips** ("no leak-guard probe on this platform") rather than guessing — the notification line and the hero wording are Android's report surface.

Linux compares in the REAL saved dialect (#175): `iptables` stores rules normalized — a host destination gains `/32`, protocol rules gain the explicit `-m tcp`/`-m udp` match module — so `LinuxProbe.AssessGuard` folds both the captured lines and the builder's own fragments through `NormalizeSavedRule` before matching (drop the `-m <match>` pair, strip `/32` from dotted-quad IPv4; every other prefix — `/8`, `/4`, a LAN's `/24` — survives verbatim, and an explicit-`/32` CIDR still matches its saved form). Asking the raw dumps in the install dialect reported every host-IP allow `missing:` on every real host — the probe was right only where nothing was compared.

Suite probes are deliberately originated BY the client process — the guard's mark/program/table exemption covers exactly that traffic, so a standing guard never blinds the doctor (see [diagnostics-doctor](../observability/diagnostics-doctor.md)).

# Operator notes

* **"Restore internet" = press Disconnect**, not "stop the service": stopping/quitting the client leaves the OS block in place (by design — a stopped guard with a standing desire is the leak). If the client is gone entirely: `idnet cleanup-routing` drains it; on Windows it restores the snapshot policy, on Linux deletes the chains/jump, on macOS strips the pf block (see [deploy-run](../../guides/deploy-run.md)).
* The hero says it too: *"…press Disconnect to restore"*.
* On Android the block IS the always-up tunnel: while it stands without a session the ongoing notification says *"idnet: leak guard active — internet blocked, retrying"* (silent while Connected). A **system revoke** — the VPN flipped off in system settings or an admin policy — is honored as the user intent it is: `OnRevoke` routes through `RequestDisconnect`, clearing the desire and lifting the block (the framework refuses a re-Establish until fresh consent, so no retry loop burns against it). *Always-on VPN* keeps the tunnel itself surviving reboots; the stub's block does not survive process death.
* Android deliberately had no seam until #126 (VpnService owns the device's routes — the desktop firewall machinery would have nothing to lock; the Android translation above is the VpnService-native follow-up that issue tracked).

# Dependencies

* Seam `ILeakGuard` in Client.Core/Platform beside [IClientPlatform](../../../src/IdNet.Client.Core/Platform/IClientPlatform.cs); `GuardPolicy` lives in `IdNet.Core.Net` (the seam takes it — Core never sees Client types, the direction rule).
* LAN truth is computed by the caller (`DesktopApp`): interface-table CIDRs (overlay space skipped) ∪ [routing.json](routing-settings.md) `LocalSubnets`; server addresses resolved NUMERIC (hostnames never reach a rule; resolution failure keeps the guard on its process exemption alone).
* Interaction with the session shape: the guard follows [full tunnel](full-tunnel.md) — a tunnel-target session arms, the "this device" target never does — and since [#172](https://github.com/idchrono/id-network/issues/172) it *yields to* it: the local target also actively restores plain internet from any earlier tunnel-target block (press / routing event / start).
* The convergence trigger for idle target moves is the `RoutingSettings.Changed` event (plan #172): fires at the store's persist choke point and after a successful hot reload — never at construction, never on a corrupt read; an in-process save normally double-fires (own write re-read by the watcher), so subscribers must be idempotent (see [routing-settings](routing-settings.md)).
