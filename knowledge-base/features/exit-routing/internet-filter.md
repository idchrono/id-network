---
type: Domain
title: Internet filter (All / WhiteList / BlackList egress control)
description: 'Client-side per-session Internet filter: mode all refuses every internet destination, whitelist/blacklist judge domain regexes and IP/CIDR lists after the app assignments and before the exit rules; refused flows are answered with TCP RST / ICMP admin-prohibited, LAN/mesh/advertised-LAN and the DNS forwarders are never judged; routing.json block, hot-reloaded, CLI, API slot, doctor check; every platform observes DNS answers — Android through the in-tunnel responder since #160.'
tags: [client, tunnel, firewall, dns]
status: stable
generated: { by: agent/128-qwen3.8-flash-next, at: 2026-11-14T15:20:00+05:00 }
sources:
  - id: issue-180
    resource: https://github.com/idchrono/id-network/issues/180
    title: 'Remove the obsolete advertised LAN subnets feature (wire, API, routing, rules)'
  - id: spec-161
    resource: https://github.com/idchrono/id-network/issues/161
    title: 'Internet filter: All / WhiteList / BlackList client egress control with domain + CIDR lists'
  - id: spec-160
    resource: https://github.com/idchrono/id-network/issues/160
    title: 'Android: DNS observation feeding IpDomainMap (unblock domain-based Internet filter)'
  - id: policy
    resource: src/IdNet.Client.Core/Tunnel/InternetFilterPolicy.cs
    title: Compiled shared policy — verdicts, WantsObservation, fingerprint no-op
  - id: store
    resource: src/IdNet.Client.Core/Storage/RoutingSettings.cs
    title: InternetFilter block — load/validate/SetInternetFilter
  - id: pick
    resource: src/IdNet.Core/Mesh/MeshNode.cs
    title: The filter step in the pick walk + FilterRefuse sink + RefusedFilterBlocked counter
  - id: refuse
    resource: src/IdNet.Client.Core/Tunnel/EgressRefusal.cs
    title: Refusal packet builder (TCP RST, ICMP admin-prohibited)
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Live policy slot, DNS-forwarder exemption, observation wish, FilterInertReason
  - id: cli
    resource: src/IdNet.Client.Core/Cli/InternetFilterCommand.cs
    title: internet-filter list|mode|add|remove
  - id: api
    resource: src/IdNet.Client.Core/Web/Api/RoutingApi.cs
    title: GET/PUT internetFilter slot + check filterErrors/verdict + platform gate
  - id: doctor
    resource: src/IdNet.Client.Core/Diagnostics/Checks/InternetFilterCheck.cs
    title: internet-filter doctor check (guard layer, second)
---

# Purpose

The Internet filter answers "which Internet destinations may this device reach *while connected*" — a client-side,
per-session egress control with three methodologies over two kinds of lists:

| mode | verdict for an Internet destination |
|---|---|
| `off` (absent) | nothing filtered — the feature idle |
| `all` | **refuse every** Internet destination — LAN-only device; the lists are never consulted |
| `whitelist` | allow only what the lists name; everything else refused — **empty lists refuse everything (fail-closed)** |
| `blacklist` | refuse what the lists name; everything else flows |

Lists: **domains** are regexes matched against DNS-observed names (the same `ValidatePattern` grammar as exit rules,
compiled once per apply), **CIDRs** are IPv4 ranges (`a.b.c.d/prefix`, canonicalized + deduped by `Ipv4Cidr`). A CIDR match
short-circuits before the name lookup, so the filter **works without DNS observation for pure-IP traffic**; the domain side
needs the observation the exit rules already drive (see `Engine + observation wish` below).

Active while a **full-tunnel session runs**, on every platform — Android included (its on-fd responder observes answers
since [#160](https://github.com/idchrono/id-network/issues/160), below). It is deliberately *not* a
[leak guard](leak-guard.md) (which blocks ALL direct egress at the OS) and deliberately client-side (no server involvement).

# Where it sits in the pick

Inside the tunnel data path ([full tunnel — the rule order](full-tunnel.md)): app assignments (step 1, **bypass** the filter)
→ **filter (step 2)** → exit rules → advertised LAN → auto. The step never chooses a gateway: it only vetoes. Three
families are never judged (`FilterBlocks` guard): the overlay space, the LAN subnets, and any advertised-LAN range — LAN
and mesh reachability survive every mode, `all` included. The session's own name resolution is exempt too
([exemptions](#exemptions)).

A refused flow is **actively refused**, not silently dropped: [EgressRefusal](../../../src/IdNet.Client.Core/Tunnel/EgressRefusal.cs)
answers on the TUN with a TCP **RST + ACK** (ports/addresses swapped, `seq = request ack`, RFC 1071 checksums) or — for
non-TCP — **ICMP type 3 code 1** (admin prohibited) quoting the packet's header; inbound RSTs, ICMP errors, non-IPv4,
fragments and truncated headers are never answered (no error storms, no cycles). Every refusal bumps the session counter
`RefusedFilterBlocked` → cumulative `refusedFilter` in `/api/stats` drops — the UI tile and the doctor details read it.

# Storage — routing.json

```json
"InternetFilter": { "Mode": "whitelist", "Domains": ["^mail\\."], "Cidrs": ["10.0.0.0/8"] }
```

The block is omitted while off (pre-feature files keep their byte shape), the absent key reads as off, and
`SetInternetFilter(mode, domains, cidrs)` validates the WHOLE prospective block before writing (per-entry wording
`domain #N: …` / `cidr #N: '<x>' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'`, `unknown internet-filter mode
'<x>' — use all, whitelist, blacklist or off`), persists atomically and applies the live policy before returning; `"off"`
clears the lists with the block. Hot reload is the store's usual [watcher](routing-settings.md) — a hand edit or CLI write
lands in the running session within ~150 ms, verdicts flip on the **next packet** (no reconnect, no tunnel churn: the
policy object is shared and re-read live, like the exit rules).

# Engine + observation wish

`Engine.InternetFilter` (the shared `InternetFilterPolicy`) is handed to the session at connect — exit-node sessions get
`null` (they forward for others and never filter their own traffic, the spec's rule). Like the exit rules, a filter with
domain entries **wishes** DNS observation (`WantsObservation`): `EnsureLocalDns` arms the local resolver when the rules
block *or* the filter wants it. Since #160 the **recording** gate reads that same combined wish too — desktop answers
forwarded by the resolver and Android answers forwarded by the on-fd responder reach the `IpDomainMap` (before the fix a
filter-only wish armed the resolver but its record gate checked only the exit-rules wish, silently throwing the answers
away). A `dns-forwarding` session with domain rules and no running resolver (system DNS mode, or
a degraded session) leaves the domain side **inert**: the engine says so once per apply in the log, in
`DnsStatus.FilterInertReason` (the 1 Hz frame), in the CLI `list` note and in the doctor — while CIDR rules keep enforcing.

<a id="exemptions"></a>
# Exemptions

A filter may never isolate the machine from the DNS it needs to reach what it allows: every address in
`Engine.DohProviderAddresses` (the pinned DoH provider IPs ∪ the plain forwarder endpoints of the *session*) is exempt from
the verdict — under a whitelist those are the only DNS-shaped egress that passes besides observation itself. LAN/mesh/
advertised-LAN never reach the verdict at all (guard above); the DoH provider exemption is deliberately address-level so a
refused app cannot poison names by dialling the resolver directly through the tunnel.

# API (`/api/routing`, `/api/state`)

GET always carries `internetFilter: {mode, domains, cidrs}`. PUT accepts `internetFilter` **per key tri-state** (present
replaces the whole block, absent keeps it — same convention as the DNS keys); validation mirrors the store's wordings, a
400 saves nothing. A domain-blind platform (the generic `FilterDomainsUnsupported` member — no platform sets it since
#160) 400s a write carrying `domains` with its reason.
`POST /api/routing/check` grows `internetFilter` (draft validation → `filterErrors: [{field, index, message}]`, plus
`internetFilter: {verdict}` when `ip` and/or `domain` are given). `/api/state.platform` surfaces `filterDomains` +
`filterDomainsReason`. Refusals count in `/api/stats` `drops.refusedFilter`.

# Android (domain filtering live since #160)

The VpnService session answers the phone's lookups inside the tunnel, and the on-fd `TunDnsResponder` now feeds its
forwarded answers (NOERROR A records, TTL = max of the A TTLs — the desktop `DnsServer` semantics) into the session's
IP→domain map through the sink the engine hands every one-shot platform at
`IClientPlatform.AnnounceConnect(..., onObservedAnswer)`; the sink itself gates on the live combined wish, so the
platform just forwards whatever its resolver produces. `AndroidPlatform`'s v1 override of
`IClientPlatform.FilterDomainsUnsupported` is therefore **gone** (interface default `null`): the API accepts domain
entries, the UI shows the lists unlocked, and the domain side enforces through the identical verdict hook — the pick
step and refusal sink are platform-free (sink → map → verdict proven by `AndroidDnsObservationTests`, the responder's
answer hook by `TunDnsResponderTests`, the shapes by `InternetFilterAndroidTests`). A `system`-mode phone builds no
responder at Establish, so its sink never fires: domain entries are inert with the honest `FilterInertReason`, exactly
like a degraded desktop session.

# CLI

`idnet-client internet-filter list | mode all|whitelist|blacklist|off | add <entry> | remove <entry>` — edits the same
routing.json (hot-reloaded by a running instance, no reconnect). `add` auto-classifies: a dotted-quad before the slash is
CIDR intent (a broken prefix gets the CIDR error, never a silent regex), anything else joins the domain list; `remove`
takes the exact text from whichever list holds it (canonical CIDR equivalents included); `list` prints mode, counts, both
lists and the inert-domain note when names cannot be observed.

# Doctor

The `internet-filter` check (guard layer, directly after `leak-guard`, never a gate) reports mode, list sizes, the live
inert reason and the refusal counter with its sample-window growth: skip when off, warn when domains are inert or the
filter stands with no applying session, pass when it enforces.

# See also

[full tunnel — the rule order](full-tunnel.md) ·
[routing settings store](routing-settings.md) ·
[exit-node domain routing](exit-node-domain-routing.md) ·
[leak guard](leak-guard.md) ·
[android client](../../clients/android-client.md)
