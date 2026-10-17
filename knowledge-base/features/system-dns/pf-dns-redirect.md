---
type: Component
title: System-DNS redirection on macOS (pf marker block)
description: The pf twin of the Linux IDNETDNS chain — one rdr rule in a managed /etc/pf.conf block redirecting apps' loopback-bound DNS to the local resolver.
tags: [core, macos, dns, pf]
status: stable
generated: { by: agent/z-ai-glm-5.3-flash, at: 2026-10-17T12:00:00Z }
sources:
  - id: impl
    resource: src/IdNet.Core/Net/PfDnsRedirect.cs
    title: Rule/block builders (pure data) + install/remove via pfctl
---

# Purpose

Make a macOS machine use the local resolver (`127.0.0.1:<port>`) for DNS without resolv.conf surgery — mDNSResponder regenerates that file on network churn, so the rule lives in `/etc/pf.conf` instead (survives it). Installed ONLY for a session in the `direct-doh` [client DNS mode](client-dns-modes.md); removed on disconnect and by crash recovery (`cleanup-routing`). The resolver forwards nothing to :53 (DoH is 443), so no sender exclusion is needed and the rule works on every host — the old stub-host restriction died with the forwarding resolver. The macOS counterpart of [dns-redirect](dns-redirect.md).

# Design

A marker-delimited block appended to `/etc/pf.conf` (strip-first, so re-install over a crashed run converges; inserted before the first top-level filter statement — pf enforces rule order), then `pfctl -f /etc/pf.conf`:

```
# idnet dns redirect begin — managed by the idnet client; do not edit between markers
rdr pass on lo0 inet proto { udp, tcp } to 127.0.0.0/8 port 53 -> 127.0.0.1 port <localPort>
# idnet dns redirect end
```

One rule does the whole job — loop avoidance needs no clause at all:

- `to 127.0.0.0/8` captures exactly apps → stub resolver (macOS always fronts DNS with mDNSResponder at 127.0.0.53; those packets leave via lo0 in both full-tunnel and split mode, since the loopback /8 route beats the tunnel's /1 defaults).
- The resolver never sends udp/53 from this machine (its only egress is DoH on 443), so nothing of ours can match the rule and loop back into us — the old `from not 127.0.0.2` sender exclusion (and the dedicated `DnsServer.UpstreamSource` it served) is gone.

Removal strips only the marker block (every other rule byte-for-byte), rewrites and quietly reloads — never throws; a missing block is the expected case. An emptied file is left in place: an inert pf.conf passes all traffic, so there is nothing to roll back. Enabling pf (`pfctl -E`) happens on install when `net.inet.ip.fw.enable` is 0 and stays enabled after removal (harmless with no rules). Side effect worth knowing: if the user had a DORMANT custom /etc/pf.conf, enabling pf activates it too — same blast-radius class as Linux installing iptables rules into a running kernel.

The rule/block builders are pure data asserted in `tests/IdNet.Tests/PfDnsRedirectTests.cs`; execution needs root (the client already is) and shells out to `pfctl` via `MacNetConfig.RunIpc`.
