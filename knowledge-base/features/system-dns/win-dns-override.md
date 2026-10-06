---
type: Component
title: Windows adapter-DNS override (system DNS redirection)
description: The Windows form of system-DNS redirection for per-domain exit routing — the default-route adapter's DNS server list pointed at this host via one iphlpapi call, with exact snapshot/restore and state-file crash recovery. No kernel-mode code, no netsh.
tags: [core, net, dns, windows]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-06T12:00:00Z }
sources:
  - id: plan
    resource: plans/archive/features/desktop-platform-parity.md
    title: Feature plan (Windows DNS redirection via iphlpapi)
  - id: component
    resource: src/IdNet.Core/Net/WinDnsOverride.cs
    title: Override install/remove, registry snapshot, state file, IP_ADDR_STRING marshalling
  - id: capture
    resource: src/IdNet.Client.Core/Tunnel/SystemNameservers.cs
    title: Cross-platform upstream capture (Windows branch reads the same adapter list)
---

# Purpose

Per-domain exit routing observes what this machine resolves — which requires system DNS to flow through the client's local forwarding resolver. Windows has no iptables and no pf; its answer is an **adapter-level override**: while rules are active, the network interface that owns the default route gets its statically-configured DNS server list replaced with `127.0.0.1`, so every name lookup on the machine asks our resolver (plan [desktop-platform-parity](../../../plans/archive/features/desktop-platform-parity.md)).

**Now the default path (plan [client-dns-modes](client-dns-modes.md)):** the override is installed for every session in a DoH client DNS mode (`direct-doh` default, `tunnel-doh`), not only while exit-routing observation is wished. The local resolver then binds loopback:53 whenever the override is wanted (not only for observation); a busy :53 degrades that session to `gateway` DNS with a log line. The DoH resolver has no UDP upstreams, so nothing it sends is affected by the override.

# How it works

- **One call, no kernel mode.** The write is a single P/Invoke to iphlpapi's `SetCurrentAddressEntries(ifindex, IP_ADDR_STRING*)` — the same export netsh-class tools use. It updates runtime state AND persists (no follow-up IP renewal needed). Reading the previous list is plain registry: each adapter lives under `HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\<GUID>` keyed by its `InterfaceIdx` DWORD; DNS servers are the `NameServer` REG_MULTI_SZ.
- **Port 53 only.** An interface's DNS server list has NO per-server port — apps always ask `<server>:53`. So the override can only target loopback:53, and while it is live the local resolver binds that port instead of its usual one (the elevated client owns it; a busy port fails the build — a gateway-mode observation session then runs zone-only, a DoH-mode session degrades to `gateway` DNS). `WinDnsOverride.OverridePort = 53` documents this.
- **One adapter at a time.** The default-route owner, resolved by scanning the forward table for prefix-length-0 rows with a real next hop (lowest metric wins) — which works in BOTH TUN-default and LOCAL-default modes because our full tunnel is a /1 split that never touches 0.0.0.0/0 (`WinNetConfig.DefaultRouteEgress`). Multi-NIC hosts whose egress changes mid-session keep the old override until re-setup/teardown (documented v1 limitation, same class as macOS' exit NAT).
- **Exact snapshot + crash-safe restore.** The previous server list is persisted to `%LOCALAPPDATA%\idnet\dns-override.json` BEFORE anything is changed; teardown and `cleanup-routing` restore from it. A missing value in the snapshot means "DHCP-assigned" — restoring an empty static list hands DNS back to DHCP instead of leaving a stale entry.
- **Stale-marker detection.** If a live adapter lists exactly `[127.0.0.1]`, that is our own override surviving a crash + reboot with no state file left: snapshotting it would make "restore" point DNS at this host's dead resolver forever, so the restore falls back to DHCP-assigned instead (documented degradation).
- **Upstream capture reads the same source.** `SystemNameservers.Capture()` on Windows returns that adapter's static IPv4 list in file order — read BEFORE any override is installed, so it IS the original.

# Teardown & crash recovery

`Remove(statePath)` never throws: restore from the state file (or DHCP fallback), then delete the file even if the write failed — a record pointing at nothing must not survive. `WinPlatform.CleanupRouting()` runs it unconditionally alongside route flush + local-exit leftovers, so `idnet-client-win cleanup-routing` recovers a killed run's DNS too.

# Dependencies & scope

- Feeds [exit-node domain routing](../exit-routing/exit-node-domain-routing.md) (the observation pipeline); installed by the Engine only while rules are active and a live forwarding resolver exists (`SetupDnsRedirect(port, escapeNonLocal)` — `escapeNonLocal` is a deliberate no-op here: there is no mDNSResponder indirection on Windows to escape).
- Pure data (state round-trip, marker detection, IP_ADDR_STRING byte layout) is asserted off-Windows by `WinDnsOverrideTests`; the registry read + iphlpapi write need a real machine.
