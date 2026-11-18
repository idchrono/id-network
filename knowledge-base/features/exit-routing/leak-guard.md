---
type: Domain
title: Leak guard (OS internet block while the tunnel is the intended path)
description: "OS kill switch — while a full-tunnel connect desire stands, the OS blocks plain internet egress (LAN and the tunnel stay open): desktop firewall blocks (iptables/pf/WFP) and Android's blocking VpnService stub; armed at the Connect press, released only by an explicit Disconnect; the doctor's first layer and the hero's blocked wording."
tags: [client, firewall, leak-guard, linux, macos, windows, android, kill-switch]
status: stable
generated: { by: agent/qwen3.8-flash-next, at: 2026-11-18T17:50:00+05:00 }
sources:
  - id: issue-245
    resource: https://github.com/idchrono/id-network/issues/245
    title: 'Every external host command needs a timeout; iptables -w waits unbounded and hangs Connect — the availability fallback is a bounded `iptables -w 5` and every guard command runs through the bounded ProcessRunner (tree kill + ProcessTimeoutException on expiry)'
  - id: issue-254
    resource: https://github.com/idchrono/id-network/issues/254
    title: 'macOS 26 leak guard: the guard, DNS redirect and exit NAT load runtime pf anchors under the stock com.apple/* wildcard instead of rewriting/reloading /etc/pf.conf'
  - id: issue-180
    resource: https://github.com/idchrono/id-network/issues/180
    title: 'Remove the obsolete advertised LAN subnets feature (wire, API, routing, rules)'
  - id: issue-177
    resource: https://github.com/idchrono/id-network/issues/177
    title: 'macOS guard silently never armed (`pfctl -n` without `-f`) + desktop full-tunnel self-DoS and doctor blind-spot hardening — the validate is anchor load-then-verify since #254; an Install failure is remembered on the intent (`_guardArmError`) and the doctor FAILs it naming the arm error'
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
  - id: issue-246
    resource: https://github.com/idchrono/id-network/issues/246
    title: 'Leak-guard refresh is not atomic: a mid-list iptables failure leaves OUTPUT without DROP (fail-open) — the Linux install becomes a two-chain rotation (candidate filled off-jump, OUTPUT jump swapped in place, both slot names recognized by the doctor and the leftovers probe)'
  - id: seam
    resource: src/IdNet.Client.Core/Platform/ILeakGuard.cs
    title: ILeakGuard — the install/refresh/remove seam (GuardPolicy in IdNet.Core.Net; egress-only invariant in the doc comment)
  - id: linux-guard
    resource: src/IdNet.Core/Net/LeakGuard.cs
    title: Linux chain builders + the atomic rotation install (IDNETGUARD/IDNETGUARD2, IDNETGUARD6/IDNETGUARD62, fwmark exemption, jump attach/teardown, the exec seam) + the GuardPolicy record
  - id: pf-guard
    resource: src/IdNet.Core/Net/PfLeakGuard.cs
    title: macOS pf guard — the rule block, the anchor plan (name, rules, kernel signatures), install via PfAnchor, legacy marker-block strip on Remove
  - id: pf-anchor
    resource: src/IdNet.Core/Net/PfAnchor.cs
    title: the shared runtime pf anchor — Guard/Dns/Nat names under Apple's wildcard, 0600 temp rule file, load + read-back (rules/nat) + verify + flush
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
| Session reaches **Connected** (the StateChanged edge) | **Refresh** = re-converge with what only a live session knows: the TUN interface name (`Engine.TunInterfaceName`) and the pinned DoH provider IPs — the **union** over every DoH provider of the live session (all `DohProviderState.Pins`, plan [#131](https://github.com/idchrono/id-network/issues/131)) through `Engine.DohProviderAddresses` → `GuardPolicy.DoHAddresses`: one ACCEPT rule per provider address (tcp/443), so every provider stays reachable for failover — plus the session's **plain forwarder endpoints** (`Engine.PlainDnsEntries` → `GuardPolicy.PlainDnsAddresses`, plan [#135](https://github.com/idchrono/id-network/issues/135)): one ACCEPT pair **per (address, port)** (udp AND tcp — a truncated answer retries over TCP at the same tuple) for each configured `IPv4:port`, so a mixed list's plain entries pass the guard too; plain addresses are never double-exempted as 443. **#246: the re-converge is atomic** — `LeakGuard.Install` fills the candidate slot off-jump and swaps the OUTPUT jump in place, so a refresh can never downgrade the standing block to fail-open. |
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
| Where | `iptables` chains `IDNETGUARD` (+ `ip6tables` twin `IDNETGUARD6` when ip6tables exists), attached via an OUTPUT jump; the atomic rotation (#246) swaps between the slot pair `IDNETGUARD`↔`IDNETGUARD2` (v6: `IDNETGUARD6`↔`IDNETGUARD62`) — exactly one of each pair is published at a time, the other is the never-published candidate while it is filled; built/stored in `IdNet.Core/Net/LeakGuard.cs`, wired through `LinuxPlatform` | a dedicated runtime pf **anchor** `com.apple/000.idnet` (`PfAnchor`): the rule block is loaded from a 0600 temp file with `pfctl -a com.apple/000.idnet -f <file>` and read back from the kernel (`-s rules` + `-s nat`) before "armed" is reported — a missing signature flushes it and throws. It never writes or reloads `/etc/pf.conf`; a pre-#254 marker block there is legacy cleanup only. The `000.` prefix sorts before Apple's own children of the stock `anchor "com.apple/*"` wildcard, so the block is evaluated first. Built/stored in `IdNet.Core/Net/PfLeakGuard.cs` + `PfAnchor.cs`, wired through `MacPlatform` | current profile's `firewallpolicy` outbound flipped to `blockoutbound` + an `idnet leak guard` rule group of `-Direction Outbound -Action Allow` rules (`WinLeakGuard`), wired through `WinPlatform` | the **VpnService interface itself**: every session Establish bakes `SetBlocking(true)` so the tunnel owns the default route — a dead tunnel black-holes instead of falling back; between sessions a **stub** holds the line (`AndroidPlatform.EnsureGuardStubLocked`: `/32` address — last session's overlay IP, else link-local `169.254.255.1` — default route, no DNS servers), wired through `AndroidPlatform : ILeakGuard` |
| Client exemption | socket fwmark `0x4944` (`MeshNode.SocketMark`) — `-m mark --mark 0x4944/0xffffffff` | no mark/exe match on Darwin → `const` pf tables `<idnetguard>` (server IPs) + `<idnetguard_doh>` (the union of pinned DoH IPs — one entry per provider address) allow the exact control/443 endpoints; plain forwarder entries (plan [#135](https://github.com/idchrono/id-network/issues/135)) need their own `pass out quick … to <addr> port <port>` pairs (both protocols) — not table material, they are emitted per pair into the block | `-Program '<this exe>'` on the group's self rule (WFP process match) | `VpnService.Protect(fd)` — idnet's own control/data sockets (Engine's `ProtectSocket` hook) bypass the tunnel route, so the guard dials the server from behind its own block |
| Interface rule | `-o <tun>` ACCEPT (the tunnel path passes) | `pass out quick on <utunN> keep state` | `-InterfaceAlias '<tun>'` allow rule (the spike: `netsh add rule` has no interface parameter — PowerShell `New-NetFirewallRule` does) | none needed — the session interface IS the tunnel path; the stub has no reader, so anything aimed at it just drops |
| Ordering | every allow first, catch-all `-j DROP` last (top-down evaluation) | first-match inside the `000.idnet` anchor: `pass in quick all keep state` (INPUT + reply states) → allow-passes → explicit `block drop out quick all` (the implicit deny IS the enforcement; the line names it); the anchor itself is evaluated before Apple's children under the wildcard | allow rules + the default block is the profile policy itself; mesh belt `100.64.0.0/10` destination-scoped as well | LAN stays via `ExcludeRoute` per policy CIDR (API 33+ `IpPrefix` overload, skipped with a warning below 33; on real devices the call is currently [inert](../../clients/android-client.md#known-issues--platform-limitations) — the stub then over-blocks, LAN included: fail-safe); IPv6 is not covered — the Android session interface never bakes v6 routes either |
| Undo | `-D OUTPUT -j`, `-F`, `-X` per family — the drain covers BOTH rotation slots of each family (#246), jump-first, so a crash's half-state (a candidate that never got published, or a retired chain the best-effort delete missed) is drained, never doubled | flush the anchor (`pfctl -a com.apple/000.idnet -F all`), then strip a pre-#254 marker block out of `/etc/pf.conf` **once** and reload that file only when the strip changed it — a refused whole-file reload on macOS 26 leaves the old kernel block until reboot | `netsh … firewallpolicy=<snapshot>` restored verbatim (inbound semantics kept as found) + group delete; snapshot = `<config dir>/leak-guard.json` written atomically BEFORE the first mutation, never overwritten once standing | `Remove()` disarms FIRST then closes the stub fd (the gone-hook is armed-gated, so a later Disconnect can never resurrect it); a session interface is closed by the engine's own teardown; re-bakes establish new before releasing old, and a failed re-bake leaves the standing stub untouched (leak-safe) |

**Linux: the atomic rotation (#246, `LeakGuard.RotateInstall`).** A refresh used to be flush-and-refill of the LIVE chain: `-F IDNETGUARD` erased the trailing `-j DROP`, and any later command failing (xtables contention, EPERM) left the OUTPUT jump pointing at a half-populated chain — the block silently failing OPEN under a standing desire. The install is now a two-chain rotation: the candidate (the slot name the jump does NOT live on — `IDNETGUARD2`, v6 `IDNETGUARD62`) is created and filled COMPLETE (`-F`, the full allow-list, `-j DROP` last) while nothing jumps to it; only then is the jump re-pointed IN PLACE (`-R OUTPUT <rulenum> -j <candidate>`, the position parsed from the `iptables -S OUTPUT` dump by the pure `LeakGuard.LiveChain`/`LiveJump`), and the retired chain is flushed + deleted best-effort — the next refresh swaps back. A failure before the re-point leaves the old chain AND the jump exactly as they were (the block stands; the half-filled candidate is inert — the next rotation flushes it, `cleanup-routing` drains it); a jump whose rule position cannot be read fails loudly instead of falling back to `-D`/`-A`, which would re-open the fail-open window. First install keeps the pre-#246 shape (fill, then add the jump last). `IsInstalled` answers a jump to either name, `TeardownCommands(V6)` drain both slots jump-first, and the doctor follows the live jump — `LeakGuardProbe` resolves the chain the OUTPUT jump targets and `LinuxProbe.AssessGuard(…, chain)` judges THAT name (#175's saved-dialect lesson holds across the rotation); `RoutingLeftoversPresent` counts both slot names of each family. The whole rotation is pinned root-free through the class's exec seam — `LeakGuardLinuxTests`' fake process seam scripts the failure at the Nth command (the #246 acceptance criterion).

**Linux: bounded iptables commands (#245, `ProcessRunner`).** Every iptables/ip6tables spawn the guard makes — availability probe, install/refresh/teardown commands — runs through the shared bounded `ProcessRunner` (`src/IdNet.Core/Install/ProcessRunner.cs`, [install-service](../client-updates/install-service.md#the-host-command-seam-processrunner)) under a 10 s bound; on expiry the process tree is killed and the `ProcessTimeoutException` naming the hung command and its bound surfaces as an Install failure (the #177 remembered arm error), never folded into a nonzero "refusal" exit code. That is the fix for the fallback that used to hang Connect: the availability probe is a bare `iptables -S OUTPUT` first, then the retry with `-w 5 -S OUTPUT` — a **bounded 5 s** xtables lock wait — and never a bare `-w`, which waits forever for the lock, so a stuck holder (firewalld, an `iptables-restore` loop) could park the caller indefinitely. The same probe pair drives `HasIp6Tables`, and a timed-out probe reads as a failed probe (fallback / no ip6tables), exactly like a nonzero exit; pinned by `LeakGuardLinuxTests.AvailabilityProbes_LockWaitIsBounded`.

**macOS: the runtime anchor (#254, `PfAnchor`).** The guard's rules are no longer written into `/etc/pf.conf`. `PfLeakGuard.Install` calls `PfLeakGuard.Plan` (anchor name, rule block, required signatures) and `PfAnchor.Apply` loads it: the block goes verbatim into a unique 0600 file in the client config directory (created 0700 — `$XDG_CONFIG_HOME/idnet`, else `~/.config/idnet`), `pfctl -a com.apple/000.idnet -f <file>` loads it, and the kernel is read back with `-s rules` and `-s nat`; every signature must be present (`PfLeakGuard.GuardSignatures`: the catch-all `block drop out quick`, the broadcast allow `to 255.255.255.255/32` and, when the session has a tunnel, `on <tun>`) or the anchor is flushed best-effort and the install throws. The temp file is removed in `finally`, the host's `/etc/pf.conf` is never written or reloaded on this path, and no validate-before-load `pfctl -n -f` step exists any more. The reason is macOS 26: it refuses a whole-file `pfctl -f /etc/pf.conf` on a live pf ("Use of -f option, could result in flushing of rules present in the main ruleset added by the system at startup"), and the host's own file may not parse at all — neither can block the guard here. `PfLeakGuard.IsInstalled` reads the same anchor (`-s rules`, deny signature) instead of scanning the file. The host's file is touched only by the one-time legacy strip in `Remove` (explicit Disconnect and `cleanup-routing`): flush the anchor, strip the `# idnet leak guard begin/end` pair a pre-#254 version may have left, reload the file only when the strip changed it; if macOS 26 refuses that reload, the strip is still on disk but the old kernel block survives until reboot. Everything is pinned off-host through the runner/capture seams (`PfAnchorTests`, `LeakGuardMacTests`); a root run on a live macOS 26 host remains the manual check — this is a HIGH-base platform-integration surface, where a mistake is host state.

**Reboot semantics (accepted gaps, #123 decision record):** Linux and macOS block in kernel structures that do NOT survive reboot — a machine rebooted mid-guard comes up with plain internet until the service reconnects and the Connect press re-arms (window: boot → service start). Windows flips a persistent profile policy: the block SURVIVES reboot (a guarded machine stays blocked until Disconnect/cleanup-routing) — that is why the snapshot file is written before the first mutation. Android's block is interface-bound like the tunnel itself: process death or reboot drops it (a stub cannot outlive the app's VPN slot); the always-on restart / desire restore re-arms on the next service start. Killed-client debris on any desktop platform is drained by `cleanup-routing` (the guard's chains/jump/mark lines are in `NetConfig.RoutingLeftoversPresent`, the macOS pf removals flush the guard anchor and strip any pre-#254 marker block, and `WinLeakGuard.Remove` rides the same cleanup call); Android has nothing to drain — its `CleanupRouting` releases this process's standing stub if one exists.

# Doctor (first layer, never a gate)

`DiagLayer.LeakGuard` **leads** the walk — the one exception to the append-at-end rule (serialization is enum-by-name, so the insert is wire-safe): while the guard holds, "server unreachable" means "LAN only", and no lower gate may hide the verdict. `leak-guard` compares the DesktopApp INTENT (`LeakGuardIntent()`: armed flag + the exact `GuardPolicy` last installed) against the platform probe (`IClientDiagnostics.LeakGuardProbe(expected)` → `LeakGuardObserved(Installed, AllowListMatches, Detail)`, pure parsers `LinuxProbe.AssessGuard` / `MacProbe.ParseGuard` / `WinProbe.ParseGuard`):

* armed + matching → **pass** "leak guard armed: internet blocked, LAN allowed"
* armed + not standing → **fail** "leak guard armed but egress is not blocked — traffic is leaving direct" (the detector this feature exists for)
* arm FAILED (the connect intent requires the guard but Install threw) → **fail** "leak guard required by the connect intent but its install failed — traffic is leaving direct", the hint carrying `Arm error: <message>` (#177: an arm that throws — e.g. the #254 anchor verify coming back short — used to read as a quiet idle pass; the desire + its error now surface verbatim)
* armed + drifted allow-list → **warn** "…stale allow-list — it refreshes on the next session" (drift only ever narrows)
* not armed + standing → **fail** "leak guard debris while disconnected — run cleanup-routing"
* not armed + quiet → **pass**

Android has the intent seam but no `IClientDiagnostics` probe → the check **Skips** ("no leak-guard probe on this platform") rather than guessing — the notification line and the hero wording are Android's report surface.

macOS measures the live kernel, not a file (#254): `MacPlatform.LeakGuardProbe` reads `pfctl -s info` for the pf load state, `pfctl -sr` for the live main ruleset's stock `anchor "com.apple/*"` attachment and `pfctl -a com.apple/000.idnet -s rules` for the anchor's own rules, and `MacProbe.ParseGuard` judges all three — an anchor the main ruleset does not attach is **inert**, so it can never read "installed" (the detail names the host-file fix, `sudo pfctl -n -f /etc/pf.conf`). Allow-list drift is compared against the kernel's own dialect (`pfctl -sr` prints `port = 7098` for the builder's `port 7098`, so the parser folds the equality spacing first, the macOS twin of the #175 iptables-normalization lesson); server/DoH table CONTENTS are invisible to `-s rules`, so only rule presence with the expected port is checked for them. A best-effort `pfctl -n -f /etc/pf.conf` is read-only observation of the **host's** file: only a genuine syntax error (`:N: syntax error` / `Syntax error in config file`) is appended to the detail as host state — the macOS 26 `Use of -f option` warning, an EBUSY and every other failure stay silent, and the fact never flips the guard verdict, because the anchor is what enforces.

Linux compares in the REAL saved dialect (#175): `iptables` stores rules normalized — a host destination gains `/32`, protocol rules gain the explicit `-m tcp`/`-m udp` match module — so `LinuxProbe.AssessGuard` folds both the captured lines and the builder's own fragments through `NormalizeSavedRule` before matching (drop the `-m <match>` pair, strip `/32` from dotted-quad IPv4; every other prefix — `/8`, `/4`, a LAN's `/24` — survives verbatim, and an explicit-`/32` CIDR still matches its saved form). Asking the raw dumps in the install dialect reported every host-IP allow `missing:` on every real host — the probe was right only where nothing was compared.

Suite probes are deliberately originated BY the client process — the guard's mark/program/table exemption covers exactly that traffic, so a standing guard never blinds the doctor (see [diagnostics-doctor](../observability/diagnostics-doctor.md)).

# Operator notes

* **"Restore internet" = press Disconnect**, not "stop the service": stopping/quitting the client leaves the OS block in place (by design — a stopped guard with a standing desire is the leak). If the client is gone entirely: `idnet cleanup-routing` drains it; on Windows it restores the snapshot policy, on Linux deletes the chains/jump, on macOS it flushes the pf anchors and strips any pre-#254 `/etc/pf.conf` marker block (see [deploy-run](../../guides/deploy-run.md)).
* The hero says it too: *"…press Disconnect to restore"*.
* On Android the block IS the always-up tunnel: while it stands without a session the ongoing notification says *"idnet: leak guard active — internet blocked, retrying"* (silent while Connected). A **system revoke** — the VPN flipped off in system settings or an admin policy — is honored as the user intent it is: `OnRevoke` routes through `RequestDisconnect`, clearing the desire and lifting the block (the framework refuses a re-Establish until fresh consent, so no retry loop burns against it). *Always-on VPN* keeps the tunnel itself surviving reboots; the stub's block does not survive process death.
* Android deliberately had no seam until #126 (VpnService owns the device's routes — the desktop firewall machinery would have nothing to lock; the Android translation above is the VpnService-native follow-up that issue tracked).

# Dependencies

* Seam `ILeakGuard` in Client.Core/Platform beside [IClientPlatform](../../../src/IdNet.Client.Core/Platform/IClientPlatform.cs); `GuardPolicy` lives in `IdNet.Core.Net` (the seam takes it — Core never sees Client types, the direction rule).
* LAN truth is computed by the caller (`DesktopApp`): interface-table CIDRs (overlay space skipped) ∪ [routing.json](routing-settings.md) `LocalSubnets`; server addresses resolved NUMERIC (hostnames never reach a rule; resolution failure keeps the guard on its process exemption alone).
* Interaction with the session shape: the guard follows [full tunnel](full-tunnel.md) — a tunnel-target session arms, the "this device" target never does — and since [#172](https://github.com/idchrono/id-network/issues/172) it *yields to* it: the local target also actively restores plain internet from any earlier tunnel-target block (press / routing event / start).
* The convergence trigger for idle target moves is the `RoutingSettings.Changed` event (plan #172): fires at the store's persist choke point and after a successful hot reload — never at construction, never on a corrupt read; an in-process save normally double-fires (own write re-read by the watcher), so subscribers must be idempotent (see [routing-settings](routing-settings.md)).
* The macOS guard, DNS redirect and exit NAT share `PfAnchor` (`src/IdNet.Core/Net/PfAnchor.cs`) — one home for the `com.apple/000.*` anchor names, the 0600 temp rule file, the load + `-s rules`/`-s nat` read-back and the flush; `PfDnsRedirect.EnsurePfEnabled` is their shared pf enable probe (`pfctl -s info`; `pfctl -E` only when disabled).
