---
type: Component
title: System-DNS redirection (IDNETDNS nat chain)
description: Named iptables nat chain redirecting the host's own DNS to the local resolver, with mark + overlay loop avoidance.
tags: [core, linux, dns, iptables]
status: stable
generated: { by: agent/z-ai-glm-5.3-flash, at: 2026-11-11T20:15:00+05:00 }
sources:
  - id: impl
    resource: src/IdNet.Core/Net/DnsRedirect.cs
    title: Command lists + install/remove (pure data is testable)
---

# Purpose

Make the machine use its local resolver (`127.0.0.1:<port>`) for DNS without any resolv.conf surgery — robust against NetworkManager / systemd-resolved churn. Installed ONLY for a session in the `dns-forwarding` [client DNS mode](client-dns-modes.md) (the one mode whose resolver is redirecting); NEVER for a [mesh-only](../exit-routing/mesh-only-mode.md) session, an exit-node session or a `system` session — their resolver is forced zone-only and the host keeps its own DNS untouched, whatever the stored mode says. Removed on disconnect and by crash recovery (`cleanup-routing`). The resolver has no UDP upstreams at all and forwards nothing to :53 unless the user configured a PLAIN entry pointing
at a loopback resolver — and even then the marked-socket escape (SO_MARK 0x4944) sends those dials out the physical
interface, never back into this chain ([client DNS modes](client-dns-modes.md), plan [#135](https://github.com/idchrono/id-network/issues/135)); so no upstream/stub-escape rule exists.

# Design

Named nat chain `IDNETDNS`, filled in this order (flush first so re-install over a crashed run converges):

1. `-m mark --mark 0x4944/0xffffffff -j RETURN` — idnet's OWN marked sockets (`MeshNode.SocketMark`) escape un-redirected.
2. `-d <overlay space> -j RETURN` — loop avoidance: anything of ours bound for the mesh passes through.
3. `udp/tcp --dport 53 -j REDIRECT --to-ports <localPort>` — everything else (the host's real DNS) into the local resolver.

Plus two OUTPUT jump rules, added only when absent (idempotent). Removal deletes jumps, flushes and drops the chain; never throws. The command lists are pure data (`InstallCommands`/`OutputJumps`/`TeardownCommands`) — asserted in `tests/IdNet.Tests/DnsRedirectCommandsTests.cs`; execution needs CAP_NET_ADMIN and is Linux-only (other platforms refuse by name).

A failed install does not converge the session's DNS state: the engine retries it with a short backoff, then on every later policy change without rebuilding an already-healthy resolver ([client-dns-modes](client-dns-modes.md)); dns-forwarding degrades to `system` only once those attempts are exhausted.
