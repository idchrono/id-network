---
type: Component
title: System-DNS redirection (IDNETDNS nat chain)
description: Named iptables nat chain redirecting the host's own DNS to the local resolver, with mark + overlay loop avoidance.
tags: [core, linux, dns, iptables]
status: stable
generated: { by: agent/opencode-qwen3.8-max, at: 2026-10-14T12:00:00Z }
sources:
  - id: impl
    resource: src/IdNet.Core/Net/DnsRedirect.cs
    title: Command lists + install/remove (pure data is testable)
---

# Purpose

Make the machine use its local resolver (`127.0.0.1:<port>`) for DNS without any resolv.conf surgery — robust against NetworkManager / systemd-resolved churn. Installed for EVERY session in a DoH [client DNS mode](client-dns-modes.md) (`direct-doh` — the default — or `tunnel-doh`), and in `gateway` mode while [per-domain exit routing](../exit-routing/exit-node-domain-routing.md) WISHES observation (rules present, or observe-only [capture mode](../exit-routing/domain-capture-mode.md) with zero rules); NEVER for a [mesh-only](../exit-routing/mesh-only-mode.md) session — its resolver is forced zone-only and the host keeps its own DNS untouched, whatever the stored mode says. Removed on disconnect and by crash recovery (`cleanup-routing`). In the DoH modes the resolver has no UDP upstreams at all (DoH is 443, not redirected); the stub-escape rule below is still derived from the captured upstreams when present.

# Design

Named nat chain `IDNETDNS`, filled in this order (flush first so re-install over a crashed run converges):

1. `-m mark --mark 0x4944/0xffffffff -j RETURN` — idnet's OWN marked sockets (`MeshNode.SocketMark`, incl. the forwarding resolver's upstream socket) escape un-redirected; without it every forwarded query bounces back into this machine forever.
2. `-d <overlay space> -j RETURN` — loop avoidance: the local resolver's own upstream queries go to gateway overlay IPs and must pass through.
3. `! -d 127.0.0.0/8 -j RETURN` (ONLY when every captured upstream is a loopback stub, e.g. systemd-resolved's 127.0.0.53) — that daemon is ALSO a local udp/53 sender: its queries toward REAL DNS must escape, or they bounce back into this machine and it can never reach the internet while we observe (a cross-process loop that made every forwarded query SERVFAIL after timeout; found live on Ubuntu). Non-stub machines keep today's semantics — everything on dport-53 is observed.
4. `udp/tcp --dport 53 -j REDIRECT --to-ports <localPort>` — everything else (the host's real DNS) into the local resolver.

Plus two OUTPUT jump rules, added only when absent (idempotent). Removal deletes jumps, flushes and drops the chain; never throws. The command lists are pure data (`InstallCommands`/`OutputJumps`/`TeardownCommands`) — asserted in `tests/IdNet.Tests/DnsRedirectCommandsTests.cs`; execution needs CAP_NET_ADMIN and is Linux-only (other platforms refuse by name).

A failed install does not converge the session's DNS state: the engine retries it with a short backoff, then on every later policy change without rebuilding an already-healthy resolver ([client-dns-modes](client-dns-modes.md)); DoH mode degrades to gateway only once those attempts are exhausted.
