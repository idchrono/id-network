---
type: Component
title: System-DNS redirection on macOS (pf marker block)
description: The pf twin of the Linux IDNETDNS chain — one rdr rule in a managed /etc/pf.conf block redirecting apps' loopback-bound DNS to the local resolver, excluded by sender.
tags: [core, macos, dns, pf]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-06T12:00:00Z }
sources:
  - id: impl
    resource: src/IdNet.Core/Net/PfDnsRedirect.cs
    title: Rule/block builders (pure data) + install/remove via pfctl
---

# Purpose

Make a macOS machine use the local resolver (`127.0.0.1:<port>`) for DNS without resolv.conf surgery — mDNSResponder regenerates that file on network churn, so the rule lives in `/etc/pf.conf` instead (survives it). Installed for every session in a DoH [client DNS mode](client-dns-modes.md) (the default), and in `gateway` mode while [per-domain exit routing](../exit-routing/exit-node-domain-routing.md) wishes observation; removed on disconnect and by crash recovery (`cleanup-routing`). In the DoH modes the resolver has no UDP upstreams, so the 127.0.0.2 sender exclusion is moot there — the rule itself is unchanged; a non-stub host still refuses, which degrades that session to `gateway` DNS. The macOS counterpart of [dns-redirect](dns-redirect.md).

# Design

A marker-delimited block appended to `/etc/pf.conf` (strip-first, so re-install over a crashed run converges), then `pfctl -f /etc/pf.conf`:

```
# idnet dns redirect begin — managed by the idnet client; do not edit between markers
rdr pass out proto { udp, tcp } from not 127.0.0.2 to 127.0.0.0/8 port 53 -> 127.0.0.1 port <localPort>
# idnet dns redirect end
```

One rule does the whole job — loop avoidance is by SENDER, not socket mark (Darwin has no SO_MARK):

- `to 127.0.0.0/8` captures exactly apps → stub resolver (macOS always fronts DNS with mDNSResponder at 127.0.0.53; those packets leave via lo0 in both full-tunnel and split mode, since the loopback /8 route beats the tunnel's /1 defaults).
- `from not 127.0.0.2` excludes THIS CLIENT'S OWN forwards: without a mark they would look like apps' queries (both src 127.0.0.1 → dst stub) and re-redirect into us forever. The forwarding resolver therefore sends from the dedicated loopback source `DnsServer.UpstreamSource` = 127.0.0.2 (`upstreamBind`, passed by the Engine on macOS only).
- The stub daemon's OWN upstream queries go to REAL DNS (non-loopback destinations) and never match a loopback-destination rule — they escape with no extra clause, the same traffic split as Linux' `! -d 127/8 RETURN`.

**Stub hosts only.** When `/etc/resolv.conf` lists real servers directly there is no sender to exclude (apps and this client's forwards share one address) — such a host would loop, so it refuses by name (`Validate`, pure → testable off-macOS). IPv4 parity with Linux: an app talking the v6 stub ([::1]:53) stays unobserved but functional.

Removal strips only the marker block (every other rule byte-for-byte), rewrites and quietly reloads — never throws; a missing block is the expected case. An emptied file is left in place: an inert pf.conf passes all traffic, so there is nothing to roll back. Enabling pf (`pfctl -E`) happens on install when `net.inet.ip.fw.enable` is 0 and stays enabled after removal (harmless with no rules). Side effect worth knowing: if the user had a DORMANT custom /etc/pf.conf, enabling pf activates it too — same blast-radius class as Linux installing iptables rules into a running kernel.

The rule/block builders are pure data asserted in `tests/IdNet.Tests/PfDnsRedirectTests.cs`; execution needs root (the client already is) and shells out to `pfctl` via `MacNetConfig.RunIpc`. The dedicated-source behavior of the resolver itself is covered by `DnsServerTests.Direct_Forwards_Send_From_The_Dedicated_Source_When_Bound`.
