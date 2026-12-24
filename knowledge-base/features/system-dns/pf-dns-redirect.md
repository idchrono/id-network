---
type: Component
title: macOS network-service DNS override (system DNS redirection; the pf rdr is retired)
description: 'The macOS form of system-DNS redirection: the session resolver holds loopback :53 (127.0.0.1, else 127.0.0.2–127.0.0.9) and the ACTIVE network service''s DNS server list is pointed at it through networksetup for the session — snapshot first to dns-override.json, restored on teardown, on a failed install and by cleanup-routing — and the install is proven by fresh .idnet probe names resolved through the system resolver (re-issued within the 2 s budget). The pf rdr anchor that did this before #312 is retired; only an older build''s leftover is flushed.'
tags: [core, macos, dns, net]
status: stable
generated: { by: agent/deepseek-flash, at: 2026-12-24T04:10:00+05:00 }
sources:
  - id: spec-495
    resource: https://github.com/idchrono/id-network/issues/495
    title: 'OpenWrt: the DNS redirect proof probes `.invalid`, which dnsmasq answers locally under default `boguspriv` — probe the `.idnet` zone and retry across the dnsmasq restart'
  - id: issue-352-fixed-dns-egress
    resource: https://github.com/idchrono/id-network/issues/352
    title: 'Client: fixed DNS egress — always forward through this device''s resolver (system-only chain), retire the DNS page: the override is installed for every forwarding session, which since #352 is every non-exit session'
  - id: issue-322
    resource: https://github.com/idchrono/id-network/issues/322
    title: 'macOS: serve the session resolver on loopback:53 and point the system DNS at it so domain rows see real traffic — the active-service DNS override, the dns-override.json crash snapshot, the system-resolver proof, and the retirement of the pf rdr'
  - id: issue-312
    resource: https://github.com/idchrono/id-network/issues/312
    title: 'macOS: domain traffic rules are silently inert while route trace and the observation panel report ok — the ordered prove-or-degrade install (pf enabled, main-ruleset anchor points, anchor read-back), the loopback redirect self-test, and the inert-reason layer words'
  - id: issue-254
    resource: https://github.com/idchrono/id-network/issues/254
    title: 'macOS 26 leak guard: the guard, DNS redirect and exit NAT load runtime pf anchors instead of rewriting/reloading /etc/pf.conf'
  - id: plan-135-dns-forwarding
    resource: https://github.com/idchrono/id-network/issues/135
    title: 'DNS forwarding: mixed DoH + plain DNS forwarder list with a one-time rename migration'
  - id: issue-295
    resource: https://github.com/idchrono/id-network/issues/295
    title: 'macOS dns-forwarding: the plain-escape rdr is a Darwin pf syntax error — the escape became a no rdr rule ahead of the rdr'
  - id: impl
    resource: src/IdNet.Core/Net/MacDnsOverride.cs
    title: 'MacDnsOverride — ACTIVE service discovery (route -n get default + networksetup -listnetworkserviceorder), the previous-server snapshot and its 0600 dns-override.json, Install / Reapply / Remove, the networksetup command lines, IsOurMarker, LoadState'
  - id: bind
    resource: src/IdNet.Core/Net/MacResolverBind.cs
    title: 'MacResolverBind — the loopback :53 ladder (127.0.0.1, then 127.0.0.2..127.0.0.9; 127.0.0.53 excluded), no alias is created, all nine held throws the named reason'
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: 'Engine.ProveSystemDnsRedirect — the install-time proof through fresh idnet-probe-<16 hex>.idnet queries via Dns.GetHostAddressesAsync and DnsServer.Counters.Queries (2 s budget, 250 ms attempt window, fresh name re-issued per window, #495), DnsRedirectProven / DnsRedirectFailure and the system-override port selection; ProveLoopbackRedirect (#312) remains for the platforms that translate in the kernel'
  - id: legacy
    resource: src/IdNet.Core/Net/PfDnsRedirect.cs
    title: 'The retired pf form — rdr/escape builders, Plan, Install/InstallWith with its ordered proof; Remove() is its only production caller now (CleanupRouting flushes com.apple/000.idnet-dns and strips a pre-#254 marker block)'
  - id: anchor
    resource: src/IdNet.Core/Net/PfAnchor.cs
    title: The shared runtime anchor — still the load path for the leak guard and exit NAT; the DNS anchor is only flushed through it now
---

# Purpose

Make a macOS machine's ordinary name lookups reach the session resolver, so `domain` rows see real traffic. macOS
fronts every lookup with **mDNSResponder**, which resolves through the DNS servers of the **active network service** (and
sends those queries to those servers, not to loopback). Since spec [#322](https://github.com/idchrono/id-network/issues/322)
the client therefore points that service's DNS server list at this host's resolver for the length of the session — the
same shape Windows shipped long ago ([win-dns-override](win-dns-override.md)) and the one proven live on the reporting
host: with the active service's DNS set to `127.0.0.1`, observation went live — `forwardedQueries` and `mappedNames`
moved, the observation ring filled with real names, and a saved `domain` row answered `row #N → gateway <node>`.

A network service's DNS server list carries **no per-server port** — every app asks `<server>:53` — so a redirecting
session's resolver must hold loopback **:53** ([MacResolverBind](#the-bind-ladder-macresolverbind)). The override is
installed while a forwarding session runs ([`dns-forwarding`](client-dns-modes.md) — since [#352](https://github.com/idchrono/id-network/issues/352)
every non-exit session, so the install is always armed; `SetupDnsRedirect` / `SetupDnsRedirectWithPlainEscape`, which
now do the same thing on macOS); it is restored on
disconnect, on a failed apply, and by `cleanup-routing` after a crash, from a state file written before anything changed.

**The pf form it replaced is retired.** [#312](https://github.com/idchrono/id-network/issues/312) proved with pf alone
that a loaded `rdr` is not evidence of observation, and [#322](https://github.com/idchrono/id-network/issues/322)
established on macOS 26 why it can never be: a child anchor loaded under `com.apple/*` is stored and read back but never
evaluated (`pfctl -s Anchors` does not even list it), and an **attached** `rdr` that does translate a direct loopback
query still misses mDNSResponder, which queries its own upstreams. `PfDnsRedirect` no longer runs on the observation
path; the anchor it used to load is only flushed as upgrade debris.

# The service override (`MacDnsOverride`)

Install/restore is pure data over one exec seam, so the whole sequence is provable off-macOS: the command lines are
`networksetup`, `route`, `dscacheutil` and `killall`, and `MacDnsOverride.ExecOverride` replaces the child process in
tests — no test runs the tools or touches a real network service.

- **The active service.** `MacDnsOverride.ActiveService()` reads `route -n get default` (`-n` keeps the output numeric,
  so a dead network cannot hang on the gateway's reverse lookup), takes its `interface:` line, then maps the device to its
  **enabled** network service from `networksetup -listnetworkserviceorder` (`ParseServiceOrder` — a `(*)` line opens a
  disabled service, which is never a target). No default route (`route` exits non-zero) or no enabled service on that
  device (offline, utun-only, stale route) means **nothing to override**: a no-op, never a throw. A failed
  service-order *read* does throw — a broken tool is not a missing network. Only the active service is touched, so a
  per-interface resolver or another VPN's scoped settings are left alone.
- **Port 53 only.** `MacDnsOverride.OverridePort = 53`, and `Install` refuses any other port by name before reading
  anything: a service's list has no port field, so a resolver anywhere else is not what this override can point at.
- **Snapshot before the first write.** `networksetup -getdnsservers "<service>"` answers either the static server list or
  the tool's "There aren't any DNS Servers set…" sentence — the latter records an **empty** list and is restored as the
  tool's `Empty` keyword (back to DHCP/automatic), never as an empty static list. Any other answer makes the read throw,
  naming the answer's first line, rather than recording a guessed "original". The snapshot is `{"services":[{"name":"Wi-Fi","previous":["1.1.1.1"]}]}`
  (`name` — restore survives device renames — plus the previous list), written **atomically to a 0600 file before the
  first `-setdnsservers`**; a write failure refuses to change system DNS at all. A service already recorded **wins over a
  live re-read**, so a retry or a run after a crash can never record our own loopback address as "the original"; a live
  list that is exactly one address from the bind ladder with no record at all (`IsOurMarker`: `127.0.0.1`..`127.0.0.9`)
  is a lost-state crash and is recorded as empty — restoring it would point DNS at this host's dead resolver forever.
- **Apply.** One `networksetup -setdnsservers "<service>" <bound address>` call writes the whole list (never a
  half-written list), then the resolver cache is flushed best-effort (`dscacheutil -flushcache` + `killall -HUP mDNSResponder`).
  A non-zero set restores the service's previous list quietly, keeps the state file for `cleanup-routing`, and rethrows
  the tool's error — a failed set is not a promise that nothing changed.
- **Restore.** `Remove(statePath)` sets every saved service back to its recorded list **by name** (empty → `Empty`), flushes
  and deletes the state file. It is best effort by contract and never throws; a missing or corrupt file is simply
  "nothing to restore" and is deleted either way, so no record can point at a resolver that is gone.
- **Network change.** `MacDnsOverride.Reapply(statePath, target)` follows the default route: the same service is re-pointed
  at the bound address; a new service is snapshotted and persisted (together with the still-recorded ones, so a crash
  mid-reapply loses no recovery memory), pointed at the resolver, and then the services that lost the default route get
  their own servers back — the state file ends up listing exactly the services currently overridden. No active service at
  all restores every saved service and deletes the file. `MacPlatform.WatchNetworkChanges` calls
  `ReapplyDnsOverride()` before forwarding each monitor event to the host (only while this process holds an override), so
  a Wi-Fi ↔ Ethernet handover moves the override with the route; a failed re-apply logs and leaves the snapshot for
  `cleanup-routing`.

# The bind ladder (`MacResolverBind`)

`MacResolverBind.Select(port = 53)` picks the loopback address the resolver can actually hold, in attempt order:
`127.0.0.1`, then `127.0.0.2`..`127.0.0.9` (`Candidates`). macOS routes all of 127/8 to `lo0`, so **no alias is
created** — nothing is added to the system and nothing must be removed on teardown (`IsMarkerAlias: false`,
`ReuseAddress: false`; macOS keeps a wildcard holder and a specific-address bind in mutual conflict, so reuse buys
nothing). **`127.0.0.53` is deliberately not a candidate**: it is mDNSResponder's own stub address, and answering from it
would feed the stub's queries back into itself. Probes are throwaway UDP binds closed immediately (`BindProbeOverride`
scripts them in tests); the real bind follows moments later from `DnsServer` with the same address.

With all nine held, `Select` throws `loopback :53 is taken on every alias — tried: <every attempt>` — the engine's
existing resolver-build failure path: **no DNS setting is changed**, and a `doh` session degrades with that reason in the
log.

# The system-path proof

A stored DNS server list proves nothing by itself (that was #312's lesson), so the install is proven through the path
that matters — the OS's own resolver. `Engine.EnsureLocalDns` sees `IClientPlatform.DnsRedirectUsesSystemResolver`
(macOS: `true`), binds the resolver on the ladder's pick at port 53, hands **that same address** to
`SetupDnsRedirect(53, address)`, and then calls `Engine.ProveSystemDnsRedirect`:

- resolve **fresh** `idnet-probe-<16 hex>.idnet` names through `System.Net.Dns.GetHostAddressesAsync` — mDNSResponder
  on macOS, dnsmasq on OpenWrt, never this process's socket — within a 2 s budget; a failing lookup is not a failure of
  the proof. The probe sits inside the session resolver's own `.idnet` zone, which every forwarding resolver must forward:
  OpenWrt's stock dnsmasq (`option boguspriv '1'` + `rfc6761.conf`) answers `.invalid` locally without forwarding, so a
  `.invalid` probe never reached the session resolver (#495);
- each fresh name gets a 250 ms attempt window (`SystemDnsProbeAttemptWindow`); when the window closes without a counter
  rise, another fresh name is re-issued until the deadline, so a transient resolver restart window cannot fail the
  proof. The attempt lookup is bounded by a linked token (session cancellation still aborts immediately) and an
  abandoned lookup's fault is observed, never left unobserved;
- the session resolver must **count** a query (`DnsServer.Counters.Queries`) within the same budget. A counter, not a
  successful answer: NXDOMAIN, REFUSED and a forwarded answer all count;
- on success `Session.DnsRedirectProven` is set and `DnsObservationStatus.ObservationActive` can be true;
- on a miss (no fresh `.idnet` probe counted across the whole budget) the previous servers are restored **immediately**
  (`RemoveRedirect`), `Session.DnsRedirectFailure` keeps the layer word `system DNS does not reach the session resolver`
  with the probe's detail, and the session degrades to `system` — no install retry, because the override was installed
  and the OS still answered elsewhere; retrying the same install cannot change that (only the fresh probe queries
  re-issue within the budget). The degraded frame's reason then reads `the system DNS redirection is not proven: system
  DNS does not reach the session resolver (…)`.

`Engine.ProveLoopbackRedirect` (#312's dial of the OS stub at `127.0.0.53:53`) stays in the tree behind its
`LoopbackProbeSender` seam — no production adapter takes that path today (the seam drives it in tests, and a future macOS
adapter that still translated in the kernel would); the real macOS adapter is decided by `DnsRedirectUsesSystemResolver`
before it.

# The provider chain never resolves into itself

The `system` entry of the forwarder chain must expand from the machine's **real** servers — a chain that dialled the
override's loopback address would loop. The engine therefore expands `system` at connect (`DetectSystemDns`, before any
override exists), and `MacPlatform.DetectSystemDns` keeps it truthful afterwards:

- while `dns-override.json` yields any recorded server, that snapshot stands in for the live answer (a later read — a
  re-apply, the doctor's alias probe — sees the real servers, not `127.0.0.1`), attributed to the service they belong
  to and filtered through the forwarder grammar; a service with no static servers contributes nothing (its DHCP servers
  were never ours to name);
- without a record, the live `scutil --dns` answer is filtered of the override's own `127.0.0.1`..`127.0.0.9` markers
  (`IsDnsOverrideMarker`).

# The retired pf form (history)

Before #322 the macOS observation redirect was a pf `rdr`: [#254](https://github.com/idchrono/id-network/issues/254)
loaded it into the runtime anchor `com.apple/000.idnet-dns` instead of editing `/etc/pf.conf`, with the plain-escape pair
of [#295](https://github.com/idchrono/id-network/issues/295) for a mixed forwarder list:

```
# idnet dns redirect begin — managed by the idnet client; do not edit between markers
# (the next line appeared only when the forwarder list carried a plain entry)
no rdr on lo0 inet proto { udp, tcp } from any port 53500:53515 to 127.0.0.0/8 port 53
rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port <localPort>
# idnet dns redirect end
```

and `PfDnsRedirect.Install`/`InstallWith` proved the pf layer in order (pf reports `Status: Enabled` after at most one
`-E`; the live main ruleset's `pfctl -s rules` attaches both stock `com.apple/*` anchor points,
`MissingAppleAnchorPoints`; the `-s rules`/`-s nat` read-back carries the `rdr` signatures) before loading it, with
#312's loopback self-test as the fourth layer. Those members still exist and are still pinned by
`tests/IdNet.Tests/PfDnsRedirectTests.cs` (the block shapes, the proof order, each failing layer), but **nothing on the
macOS observation path calls them**: `MacPlatform.SetupDnsRedirect` is the service override. `PfDnsRedirect.Remove()` is
its only production caller now, from `MacPlatform.CleanupRouting`, and `EnsurePfEnabled` is still shared by the leak
guard and exit-NAT roles.

# Removal and pf debris

- **Disconnect** (`Engine` teardown → `MacPlatform.TeardownDnsRedirect`): `MacDnsOverride.Remove(DnsOverrideStatePath)` —
  every recorded service restored by name, cache flushed, `dns-override.json` deleted.
- **`cleanup-routing`** (`MacPlatform.CleanupRouting`): the pre-#322 host-state drain, then `PfDnsRedirect.Remove()` — which
  flushes `com.apple/000.idnet-dns` (`pfctl -a com.apple/000.idnet-dns -F all`) so an older build's anchor does not outlive
  the upgrade, and strips a **pre-#254** marker block out of `/etc/pf.conf` (every other rule byte-for-byte, reloading the
  file only when the strip changed it) — then `MacDnsOverride.Remove` restores a killed session's servers from the state
  file.
- The current path writes no `/etc/resolver` file, does not touch `resolv.conf`, and writes no `/etc/pf.conf` rule.

# Interface

| member | notes |
|---|---|
| `MacDnsOverride.OverridePort` | `53` — the only target a network-service DNS list can name |
| `MacDnsOverride.Install(localPort, statePath, target?)` | snapshot → state file (0600, atomic) → `-setdnsservers` → flush; `target` = the bind ladder's pick; no active service = no-op; a failed set restores and rethrows |
| `MacDnsOverride.Reapply(statePath, target)` | follow the default route: re-point, move to a new service (restoring the old), or restore everything when offline; returns whether anything was applied |
| `MacDnsOverride.Remove(statePath)` | restore every saved service by name, flush, delete the file; never throws |
| `MacDnsOverride.ActiveService()`, `LoadState`, `SerializeState`, `IsOurMarker`, `TryParseDnsServers`, `ParseDefaultRouteInterface`, `ParseServiceOrder`, `SelectServiceForDevice`, `ExecOverride` | the live reads, the pinned state shape and the pure parsers; `ExecOverride` is the one side-effecting seam |
| `MacResolverBind.Select(port)` / `Candidates` / `BindProbeOverride` | the loopback :53 ladder and its probe seam |
| `IClientPlatform.DnsRedirectUsesSystemResolver` (DIM, macOS `true`) | selects port 53 + the macOS ladder + the system-path proof; default `false` keeps every other platform's proof |
| `Engine.ProveSystemDnsRedirect(s, liveDns)` / `SystemDnsProbeSender` / `SystemDnsProbeAttemptWindow` | the proof above (fresh `.idnet` names, 250 ms attempt window, re-issued within the 2 s budget) and its scripted sender; sets `DnsRedirectProven`, throws the layer word on a miss |
| `MacPlatform.DnsRedirectUsesSystemResolver`, `DnsOverrideStatePath` (`dns-override.json`), `ReapplyDnsOverride`, `DetectSystemDns`, `RecordedPreviousDns`, `IsDnsOverrideMarker` | the platform glue: the state path every caller shares, the network-change re-apply, and the truthful `system`-alias answer |

# Verification

`MacDnsOverrideTests` pins the pure surface and the whole sequence over the exec seam: port 53 only, the default-route and
service-order parsers (disabled services, a service without a hardware line), the "There aren't any DNS Servers set…"
answer as an empty list, the pinned `networksetup` command lines and the quoted service name through the runner tokenizer,
the state file's JSON shape and its invalid/missing cases, `IsOurMarker`, install (snapshot → state file before the write →
set → flush), a wrong port changing nothing, no active service as a no-op, a second install keeping the recorded original,
a stale marker without a record restoring as automatic DNS, a failed set restoring and rethrowing, a failed service-order
read throwing, re-apply (same service / new service / offline), restore by name and its never-throws contract, and a
"no pf command is ever produced" pin. `MacResolverBindTests` pins the ladder order, plain-loopback first, a held loopback
moving to the next alias, a non-default port riding every attempt, and all nine held throwing the named reason with
nothing changed. `MacPlatformTests` covers the platform glue: the shared state path across install/teardown, a network-change
re-apply firing before the host callback, `cleanup-routing` restoring a crashed override and flushing the legacy anchor,
and the recorded-servers substitution in `DetectSystemDns` (our marker always dropped, a torn file as "nothing recorded").
The engine half is in `ClientDnsModesTests`: a system-override session binding the ladder's pick and pointing the override
at exactly it, a probe the resolver counts as proven on the first try (a fresh `idnet-probe-<16 hex>.idnet` name, never
`.invalid`, #495), a sender that drops the first query and delivers a later fresh probe still proving the redirect within
the 2 s budget (every name distinct and in `.idnet`), a missed system-path proof restoring the previous
servers at once and degrading with the layer word on the frame after re-issuing more than one fresh `.idnet` probe, the
`system` entry expanding from the real servers and
never containing the override address, the ladder moving the resolver and the system DNS to `127.0.0.2`, and an exhausted
ladder changing no DNS and degrading with its own reason. Still manual: the deployment check on a real Mac (after connect
`networksetup -getdnsservers <active service>` answers the loopback address, a fresh `dscacheutil` name appears in
`dns.recent`, a saved `domain → gateway` row steers the flow; after disconnect the previous servers are back) — a
HIGH-base platform-integration surface.
