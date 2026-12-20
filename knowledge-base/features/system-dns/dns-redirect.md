---
type: Component
title: System-DNS redirection (IDNETDNS nat chain)
description: Named iptables nat chain redirecting the host's own DNS to the local resolver, with mark + overlay loop avoidance.
tags: [core, linux, dns, iptables]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-21T01:10:00+05:00 }
sources:
  - id: spec-380
    resource: https://github.com/idchrono/id-network/issues/380
    title: 'OpenWrt client (idnet-client-openwrt) — the OpenWrt system-DNS redirection is the dnsmasq upstream chain, not the IDNETDNS nat chain (cross-link only)'
  - id: issue-352-fixed-dns-egress
    resource: https://github.com/idchrono/id-network/issues/352
    title: 'Client: fixed DNS egress — always forward through this device''s resolver (system-only chain), retire the DNS page: redirection is ALWAYS armed for a forwarding session, which since #352 is every non-exit session'
  - id: impl
    resource: src/IdNet.Core/Net/DnsRedirect.cs
    title: Command lists + install/remove (pure data is testable)
---

# Purpose

Make the machine use its local resolver (`127.0.0.1:<port>`) for DNS without any resolv.conf surgery — robust against NetworkManager / systemd-resolved churn. Installed for EVERY `dns-forwarding` session — since [#352](https://github.com/idchrono/id-network/issues/352) DNS egress is FIXED, so every non-exit session IS one and the redirect is **always armed** (it used to be the mode's opt-in); NEVER for an exit-node session or a `system`-state session — their resolver is forced zone-only and the host keeps its own DNS untouched. Removed on disconnect and by crash recovery (`cleanup-routing`). The resolver has no UDP upstreams at all and forwards nothing to :53 unless a PLAIN entry points
at a loopback resolver — and even then the marked-socket escape (SO_MARK 0x4944) sends those dials out the physical
interface, never back into this chain ([client DNS egress](client-dns-modes.md), plan [#135](https://github.com/idchrono/id-network/issues/135)); so no upstream/stub-escape rule exists.

# Design

Named nat chain `IDNETDNS`, filled in this order (flush first so re-install over a crashed run converges):

1. `-m mark --mark 0x4944/0xffffffff -j RETURN` — idnet's OWN marked sockets (`MeshNode.SocketMark`) escape un-redirected.
2. `-d <overlay space> -j RETURN` — loop avoidance: anything of ours bound for the mesh passes through.
3. `udp/tcp --dport 53 -j REDIRECT --to-ports <localPort>` — everything else (the host's real DNS) into the local resolver.

Plus two OUTPUT jump rules, added only when absent (idempotent). Removal deletes jumps, flushes and drops the chain; never throws. The command lists are pure data (`InstallCommands`/`OutputJumps`/`TeardownCommands`) — asserted in `tests/IdNet.Tests/DnsRedirectCommandsTests.cs`; execution needs CAP_NET_ADMIN and is Linux-desktop-only (other platforms refuse by name). OpenWrt's form of system-DNS redirection is NOT this nat chain: dnsmasq holds `:53` for the LAN, so the redirect is a UCI upstream pointing dnsmasq at the session resolver ([OpenWrt client](../../clients/openwrt-client.md#dns-chain-openwrtdns--openwrtsystemdns), #380).

A failed install does not converge the session's DNS state: the engine retries it with a short backoff, then on every later policy change without rebuilding an already-healthy resolver ([client-dns-modes](client-dns-modes.md)); dns-forwarding degrades to `system` only once those attempts are exhausted.
