---
type: Usage
title: Accessing mesh peers (SSH/RDP)
description: 'How members reach each other directly — DNS names, overlay IPs (incl. the server''s own admin UI on its overlay IP), split vs full-tunnel behavior. Every port to every peer is open: the sender-side allow/block rule layer and the port-forward relay left end-to-end with #361.'
tags: [usage, ssh, dns]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-26T09:31:23Z }
sources:
  - id: issue-361
    resource: https://github.com/idchrono/id-network/issues/361
    title: 'Remove per-peer access rules and port forwards end-to-end — the Devices page becomes a pure peer list: the sender-side allow/block layer and the mesh → LAN relay left with their UI, API routes, CLI commands, stores and engine enforcement; every port to every peer is open'
  - id: spec-334
    resource: https://github.com/idchrono/id-network/issues/334
    title: 'Server: restore the always-on embedded exit node — the embedded `server` node is the mesh''s built-in internet exit once approved, and the pre-#189 cleanup note no longer tells operators to flush its chains'
  - id: issue-322
    resource: https://github.com/idchrono/id-network/issues/322
    title: 'macOS: serve the session resolver on loopback:53 and point the system DNS at it so domain rows see real traffic — the troubleshooting check reads the active service''s DNS list instead of a pf anchor'
  - id: spec-254
    resource: https://github.com/idchrono/id-network/issues/254
    title: "macOS DNS redirection moved from an /etc/pf.conf marker block to the runtime rdr anchor com.apple/000.idnet-dns (check it with pfctl -a)"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: spec-186
    resource: https://github.com/idchrono/id-network/issues/186
    title: "UI: LAN badge grey for tcp-transport peers — direct needs UDP on both sides"
  - id: plan-manage-running-client
    resource: https://github.com/idchrono/id-network/issues/73
    title: 'Client UX 3/4: manage the running client from the terminal (token no longer printed; token file for the one-shot commands)'
  - id: plan-state-to-action
    resource: https://github.com/idchrono/id-network/issues/72
    title: 'Client UX 2/4: from state to action — doctor entry, actionable errors, empty states, inline validation'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: plan-lan-direct
    resource: https://github.com/idchrono/id-network/issues/178
    title: 'Data plane: LAN-direct — peers in the same subnet talk directly, bypassing the relay'
---

# Accessing mesh peers

## The capability in one paragraph

Every member of the network gets an overlay IP (`100.64.x.y`) and answers under the DNS name
**`<name>.default.idnet`**, where `<name>` is its sanitized device label (the "Add device" name on the server) —
the single hosted network is `default`. From any connected member you can therefore `ssh user@office-pc.default.idnet`,
run RDP to a peer's overlay IP, or talk arbitrary TCP/UDP — every frame rides the server relay underneath (see
[node-agent.md](../core/node-agent.md)). No router port forwarding, no firewall holes: the encrypted mesh session carries it.
**Every port to every peer is open** — the sender-side allow/block rule layer and the port-forward relay that once added
mesh → LAN/loopback exposure were removed end-to-end by [#361](https://github.com/idchrono/id-network/issues/361);
there is nothing to configure, and reachability between members is unconditional. Revocation is the only member-level
gate: a revoked device stops working entirely ([security-and-limitations.md](../core/security-and-limitations.md)).
This reaches mesh members only — a physical LAN device *behind* a connected member is out of scope (the port-forward
relay that used to bridge it left with #361). Receivers can trust the overlay source: the **inbound source-IP
anti-spoofing** policy ensures every decrypted packet carries only the source its sender is entitled to
([security-and-limitations.md](../core/security-and-limitations.md)), so receiver-side services keyed on the overlay IP
cannot be fooled by a member claiming another's address.

## The server's own admin UI on the mesh

The **server is itself a member** of its base network — via its always-on embedded mesh node (device `server`, no
flag to disable it; plan single-server-mesh-identity made it the server's ONE mesh member; [#189](https://github.com/idchrono/id-network/issues/189)
renamed it from `exit-node`, and [#334](https://github.com/idchrono/id-network/issues/334) restored the exit role on
that same identity — it always advertises the gateway claim and is the mesh's **built-in internet exit** once
approved in Devices). It holds an overlay IP and
serves the **full admin UI there**: any connected member can open `http://<server-ip>:8787` (the same web port as on
loopback). The token gate is identical to loopback: being inside the network buys reachability,
not authorization; every request still needs the admin code ([server.md](../server/server.md)). Revoking that device
in the UI removes this access path while the server's own loopback UI keeps
working either way.

> **Upgrading past #189 — operator cleanup, with the #334 reversal.** An updated server simply starts registering as
> `server` and ignores the old identity file. What the update does NOT do is clean up: revoke the now-stale
> `exit-node` device record in the web UI and remove `<data>/exit-node-key.json` if present. Since
> [#334](https://github.com/idchrono/id-network/issues/334) the server is the built-in exit again, so **do not** flush
> the `IDNET`/`IDFWD` chains as cleanup — the current node's setup converges on those same chains at every start (and
> a running server would simply rebuild them) — and forwarding is wanted again: the installer owns
> `/etc/sysctl.d/90-idnet-server.conf`. A leftover client-style `/etc/sysctl.d/90-idnet.conf` from the exit era is
> inert and may be removed. Approve the `server` device in Devices to make the exit effective; leave it unapproved
> for a coordination-only server.

## Split vs full tunnel

Every client (desktop and Android) connects as a **full tunnel** — the only connection shape ([full tunnel](../features/exit-routing/full-tunnel.md)).
It applies the app groups and the per-domain exit rules (both on Routing → Traffic rules) and an unmatched-traffic target
(auto / a node / this device). Mesh traffic is unaffected by app groups, rules and the target (on Android, apps of a
"this device" group sit outside the tunnel and cannot reach peers at all):

| Session | What reaches peers directly | Notes |
| --- | --- | --- |
| **Full tunnel** | All traffic; non-mesh destinations follow the app groups → domain rules → target order | Mesh traffic is still addressed to the peer (end-to-end encrypted, carried by the server relay). Only *internet* egress changes. On Android the apps of a "this device" group are left out of the tunnel (`AddDisallowedApplication`) and reach no peer. |
| **Full tunnel, target "this device" on Android** | Only the tunnel apps' traffic enters the tunnel at all | The phone restricts the tunnel to the apps of the groups that use the tunnel (`AddAllowedApplication`), so SSH/RDP apps must be in such a group, or they bypass the tunnel entirely (see below). With no app group using the tunnel the connect is a plain full tunnel — every connection goes through it. |

Mesh names resolve wherever the client's own DNS answering reaches: every client answers `*.idnet` from its live
peer list (desktop: the loopback resolver `127.0.0.1:15353`; Android: the in-tunnel responder), and system-wide
resolution is the FIXED shape since [#352](https://github.com/idchrono/id-network/issues/352): every non-exit session
redirects system DNS through that resolver (Linux
`IDNETDNS`, macOS active-service DNS override, Windows adapter override) or points the phone's resolver at the tunnel (`AddDnsServer(127.0.0.1)`) — there is nothing to configure ([client DNS egress](../features/system-dns/client-dns-modes.md)).
An engine-internal `system` session (the exit-role force, a degrade) leaves system DNS untouched — by design —
peers are reachable by their overlay IPs only (a desktop's loopback resolver still answers if you query it
directly).


## Finding peers' addresses

- **Web UI (desktop and the Android shell — the same SPA)** → *Devices* (`#/devices`): a **pure peer list** —
  the search box (name / overlay IP / dns name), the all/online chips and the "online first" sort, then the peers
  table (name / overlay ip / status): name, overlay IP, DNS name riding the name cell as a dim mono suffix,
  online/offline (a peer counts as online while its session is live or has had authenticated traffic within the
  stale-session window), a **LAN** badge on same-local-network peers
  (green while a direct path is possible, grey once either side declared the tcp transport — the tooltip then reads
  "direct needs UDP on both sides", plan #186; the green tooltip adds "direct path active" while traffic really bypasses
  the server — plan #178). The overlay ip cell IS the copy control (click copies it, plan #206). The page carries **no
  row actions and no rule cards**: the Access rules and Port forwards cards and the row's block/unblock toggle left
  with [#361](https://github.com/idchrono/id-network/issues/361), and the view id is `devices` now — an old `#/firewall`
  bookmark lands on it through `store.ts` `LEGACY_PAGES`.
- **CLI**: `idnet-client-linux peers [--web-port N] [--web-host IP] [--web-token T | $IDNET_WEB_TOKEN]` (`idnet-client-mac peers` on macOS — same
  command, shared code) — reads the running instance's web API
  (default port 8788; a generated token is never printed — it lives 0600 in `<config dir>/web-token`, which every
  one-shot command (`peers`, `doctor`, `status`, `connect`, `disconnect`) reads after flag/env; see
  [desktop client — Command-line surface](../clients/desktop-client.md#command-line-surface)).

## What left with #361 — per-peer access rules and port forwards

The two client rule layers are gone end to end — Web UI cards, the `/api/access-rules` and `/api/port-forwards`
areas (both answer the host's unknown-route answer), the `access-rules` and `port-forwards` CLI commands (unknown
commands now), the file-backed stores (`AccessRuleStore` / `PortForwardStore`) and the engine enforcement
(`PeerAccessPolicy` in `MeshNode`, the `PortForwarder` relay) — so every port and every packet between members is
unconditionally available: allow-all with no configurable exceptions. What survives: the router's block-row refusal
(the Traffic table's `block` rows — a routing decision, not a member gate; the old internet filter is those rows, #283).

- **Orphaned files stay.** A client started with old `access-rules.json` / `port-forwards.json` on disk applies
  nothing and starts no relay — the files are never read, never deleted and never cleaned up (the #189/#352
  precedent); remove them by hand if you want them off the disk.
- **Old bookmarks land.** The Devices view id renamed `firewall` → `devices` (`#/devices`); the retired `#/firewall`
  still parses onto it (`LEGACY_PAGES`), like the #351/#352 retired ids.
- **The stats surface left too.** `DropAccessBlocked` is gone from `TrafficStats`, the drops shape of `/api/stats`
  carries no `accessBlocked` (a journal file written by an older build reads the missing member as 0), and the
  peer-path doctor's counters no longer list an `access-blocked` line.

## The LAN-direct lane (plan #178)

Peers whose devices sit in the same local network (both seeing each other's announced RFC1918 endpoints as on-link)
exchange data-plane frames directly instead of through the server — lower latency, no server bandwidth consumed, and
traffic keeps flowing even while the server is down once a session exists (or the outage directory cache can rebuild
it). You see the relation as the **LAN** badge in the Devices list; `idnet-client-linux doctor` names the path per peer
(`online — relay | lan | lan, direct`).

- **Switching it off** (client-local): `idnet-client-linux --direct off …` for a run, or the `direct` key in `routing.json`
  (`off`; anything else keeps the default `lan`). A peer whose *own* client is off never takes the direct path and
  announces no candidates; your badge for it disappears too (the announcement rides the directory).
- **Badge says LAN but the path reads `relay`:** the peer's candidate addresses are not on-link from here (VPN, container
  NAT, another VLAN, or you are the one behind a guest Wi-Fi isolation) or `direct = off` is set locally — both fall back
  to the relay by design, and nothing about the overlay address changes.
- **Badge is grey (plan #186):** one of the two sides runs the tcp data transport (`"Transport": "tcp"` in its
  `routing.json`), where a direct path is impossible by design — the direct copy is UDP-only. Each node declares its
  transport at registration (the directory echoes it to every peer), so the badge says what direct *can* do, not merely
  what subnet the peer is on; the declared value updates when a member reconnects on the other transport. The doctor's
  path words are unchanged (`lan` / `lan, direct` stay path facts — a tcp side never grows them); whether own
  `direct = off` should also grey the badge was deliberately left out of #186 (that state stays a #178 reachability fact).

## Troubleshooting "I can't reach my peer"

1. **Is the tunnel up at all?** Desktop: web UI status / `idnet-client-linux peers`; Android: main screen shows connected + IP.
2. **Is the peer online?** The Devices/Peers panel marks it offline when its session is gone and no authenticated traffic
   arrived within the stale window (default 60 s). An offline peer's overlay IP may already be re-allocated — wait for it
   to reconnect before debugging further.
3. **DNS or IP?** Try the overlay IP directly to separate resolver problems from reachability: if `ssh user@100.64.x.y`
    works but the name doesn't, check that the client's session is forwarding — since [#352](https://github.com/idchrono/id-network/issues/352) every non-exit session is (system-wide `*.idnet` resolution
    installed (`iptables -t nat -nL IDNETDNS` on Linux, `networksetup -getdnsservers <active service>` answering the
    resolver's loopback address on macOS, the adapter DNS lists on Windows; on Android the in-tunnel responder the
    connect bakes).
4. **Android per-app tunnel**: with Full tunnel's target set to "this device" and app groups using the tunnel, the SSH/RDP
   *app itself* must be in such a group (a node or "follow the Connection page target") — otherwise its traffic never
   enters the tunnel and "can't connect" means "never tunneled". Add the app (Routing → Traffic rules → "+ add app") or pick
   auto / a node as the target, which puts every app but the "this device" groups' in the tunnel; an app in a "this device"
   group never reaches peers.
5. **Desktop firewall/iptables**: idnet installs `ip rule` policy routing for full tunnel (Linux slots 96–101); a broken
   state can blackhole overlay traffic — run `idnet-client-linux cleanup-routing`, disconnect, reconnect. The same command
   sweeps stale LAN-direct `/32` escape routes a killed run left (`mesh-direct-routes.json`).

## What this is NOT

- Not scoped access: there is no per-peer rule layer any more ([#361](https://github.com/idchrono/id-network/issues/361)
  removed it) — every member reaches every other member on every port, by design. Revocation is the only member-level
  gate: it removes a device, it does not scope what the remaining devices may talk to. Server-enforced ACLs are future
  work (see [security-and-limitations.md](../core/security-and-limitations.md)).
