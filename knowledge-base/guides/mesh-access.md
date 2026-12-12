---
type: Usage
title: Accessing mesh peers (SSH/RDP) and per-peer access rules
description: How members reach each other directly — DNS names, overlay IPs (incl. the server's own admin UI on its overlay IP), split vs full-tunnel behavior — plus the optional sender-side allow/block rule layer on desktop and Android.
tags: [usage, ssh, dns, access-control]
status: stable
generated: { by: agent/qwen4-35b-a3b, at: 2026-12-12T20:54:36+05:00 }
sources:
  - id: spec-334
    resource: https://github.com/idchrono/id-network/issues/334
    title: 'Server: restore the always-on embedded exit node — the embedded `server` node is the mesh''s built-in internet exit once approved, and the pre-#189 cleanup note no longer tells operators to flush its chains'
  - id: issue-322
    resource: https://github.com/idchrono/id-network/issues/322
    title: 'macOS: serve the session resolver on loopback:53 and point the system DNS at it so domain rows see real traffic — the troubleshooting check reads the active service''s DNS list instead of a pf anchor'
  - id: spec-268
    resource: https://github.com/idchrono/id-network/issues/268
    title: "Non-first IP fragments are port-classified as portless (IpV4.DstPort gate) so crafted fragments cannot ride a port-scoped rule"
  - id: spec-254
    resource: https://github.com/idchrono/id-network/issues/254
    title: "macOS DNS redirection moved from an /etc/pf.conf marker block to the runtime rdr anchor com.apple/000.idnet-dns (check it with pfctl -a)"
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: issue-191
    resource: https://github.com/idchrono/id-network/issues/191
    title: 'Port forwards: allow loopback targets (expose the client web UI on 127.0.0.1:8788 to mesh peers)'
  - id: spec-186
    resource: https://github.com/idchrono/id-network/issues/186
    title: "UI: LAN badge grey for tcp-transport peers — direct needs UDP on both sides"
  - id: spec-156
    resource: https://github.com/idchrono/id-network/issues/156
    title: "Web UI: replace every on/off checkbox with the Storybook ui/Switch toggle"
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

# Accessing mesh peers & per-peer access rules (plan `mesh-inter-device-access`)

## The capability in one paragraph

Every member of the network gets an overlay IP (`100.64.x.y`) and answers under the DNS name
**`<name>.default.idnet`**, where `<name>` is its sanitized device label (the "Add device" name on the server) —
the single hosted network is `default`. From any connected member you can therefore `ssh user@office-pc.default.idnet`,
run RDP to a peer's overlay IP, or talk arbitrary TCP/UDP — every frame rides the server relay underneath (see
[node-agent.md](../core/node-agent.md)). No port forwarding, no firewall holes: the encrypted mesh session carries it.
This reaches mesh members only — to reach a physical LAN device *behind* a connected member, use that member's
[port forwards](../features/port-forwarding/port-forwarding.md), which relay a listen port to a LAN target. The same
mechanism reaches a service that listens only on the member itself: a forward targeting loopback (e.g.
`8788 → 127.0.0.1:8788`) exposes the member's own web UI, and any connected peer can open
`http://<name>.default.idnet:8788/?token=<web-token>`. The UI token is the only guard — access rules are
outbound-only, so they can neither admit nor deny this.
Receivers can trust the overlay source: the **inbound source-IP anti-spoofing** policy ensures every decrypted
packet carries only the source its sender is entitled to ([security-and-limitations.md](../core/security-and-limitations.md)),
so services keyed on the overlay IP (port forwards)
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

- **Desktop web UI** → *Devices*: name, overlay IP, DNS name, online/offline (a peer counts as online while its session
  is live or has had authenticated traffic within the stale-session window), a **LAN** badge on same-local-network peers
  (green while a direct path is possible, grey once either side declared the tcp transport — the tooltip then reads
  "direct needs UDP on both sides", plan #186; the green tooltip adds "direct path active" while traffic really bypasses
  the server — plan #178), plus copy buttons for the overlay IP, the
  SSH command (`ssh user@<dns>` — replace `user`), and a per-peer **block/unblock** toggle reflecting the *effective* state
  (a peer covered only by an all-nodes block reads as blocked; toggling it creates a per-peer exception rule). Below that:
  the *Access rules* table: add (node id, or flip **all nodes** on, + allow/block + optional ports) / delete; wildcard rows
  show an **ALL NODES** badge instead of a hex id. Deleting asks a confirmation that names the rule — `delete the <allow|block> rule for
  <peer name or ALL NODES> (<ports>)?` — reusing the table's own peer and port wordings (plan #72).
- **CLI**: `idnet-client-linux peers [--web-port N] [--web-token T | $IDNET_WEB_TOKEN]` (`idnet-client-mac peers` on macOS — same
  command, shared code) — reads the running instance's web API
  (default port 8788; a generated token is never printed — it lives 0600 in `<config dir>/web-token`, which every
  one-shot command (`peers`, `doctor`, `status`, `connect`, `disconnect`) reads after flag/env; see
  [desktop client — Command-line surface](../clients/desktop-client.md#command-line-surface)).
- **Android** → *Peers…* button: same info, copy actions for IP / DNS name / SSH command, block/unblock per row.

## Per-peer access rules — semantics

A rule says what traffic **from this machine to one peer** (identified by its node id hex) — or, with the `"*"` all-nodes
sentinel, **to every mesh peer at once** — may do, optionally restricted to destination port ranges. Rules are enforced on
the sending side only, in `MeshNode.OnTunPacketAsync`, and only for traffic addressed to a specific member
(`directPeerHit`) — exit-gateway routing (full tunnel / DNS via exit) is never rule-checked.

Matching (`PeerAccessPolicy.Evaluate`) picks the most specific applicable rule — node scope first, then ports:

1. A rule applies when its node id matches the peer's (case-insensitive) **or** is the all-nodes sentinel `"*"` — one
   rule covering every mesh peer at once, including devices that join later. Node ids are public-key hex (`[0-9a-f]`), so
   `"*"` can never collide with a real id; hand-edited JSON may pad it with whitespace (matching trims). The sentinel is
   enforced on every platform sharing `PeerAccessPolicy`, Android included — its UI just has no way to create such rules.
2. **An exact-node rule always outranks an all-nodes one, regardless of action**: any applicable exact match decides and
   `"*"` rules are never consulted for that packet; a non-matching exact rule (port miss) does not suppress the fallback.
3. Within each node scope port specificity applies: an explicit range hit beats a wildcard (no ports = every protocol/
   port), and a range rule only matches when the packet carries a TCP/UDP port inside one of its ranges — **portless
   traffic (ICMP, raw IP) can never match a range rule**, and **non-first IP fragments are classified as portless**:
   `IpV4.DstPort` returns null for a non-zero fragment offset — their transport header rode in the first fragment, so
   what sits at the port offset is payload — the stricter classification matching `IpV4.TryFlow`, which means members
   fragmenting real app traffic are judged by wildcard-port rules only (#268). At equal specificity **Block beats
   Allow** (deny on ambiguity). No applicable rule = allowed.

Consequences worth knowing:

- `block` alone for a peer drops everything to it, including ping — the drop is **silent by design** (no ICMP
  unreachable back), so a blocked peer learns nothing about your rules or topology. Dropped packets are counted in the
  client's stats (`DropAccessBlocked`, visible as "lost (local)" in the web UI) but not logged per packet.
- The classic "allow one service" shape is two rules: `block` (wildcard) + `allow --ports 22`. Adding only an allow rule
  changes nothing — absence of a block already means allowed. With `"*"` this generalizes to the first-class **default-deny**
  posture for the whole mesh — one wildcard block plus exact-node allows as exceptions:

  ```bash
  idnet-client-linux access-rules add "*" block          # deny every peer, present and future
  idnet-client-linux access-rules add <nodeId> allow     # exception: this device reaches everything (all ports)
  idnet-client-linux access-rules remove <ruleId>        # delete one rule by its id (`list` prints ids)
  ```

- `access-rules remove "*"` deletes **every all-nodes rule at once** — the CLI's node-id form matches them all. To drop a
  single wildcard rule, pass its rule id; the web UI always deletes by id anyway.
- Rules take effect on the **very next packet** (`PeerAccessPolicy.SetRules` swaps an immutable snapshot under a volatile
  write; no tunnel restart, no reconnect).

### Storage & hot-reload per platform

| Platform | Where rules live | Hot reload |
| --- | --- | --- |
| Desktop, Linux + macOS (web UI / CLI) | `~/.config/idnet/access-rules.json` (mode 600 on POSIX; atomic tmp+move writes) | A `FileSystemWatcher` re-reads the file ~150 ms after any external change — so `idnet-client-linux access-rules add …` (or `idnet-client-mac access-rules add …`) from a second terminal applies to the running instance immediately. Memory is authoritative: a corrupt/partial read keeps the last good list. |
| Android | The shared `access-rules.json` under the app-private files dir (`DesktopApp.AccessRules`, plan android-web-ui-parity); the SPA Firewall page edits it over `/api/*` exactly like desktops | Immediate — the store watcher + API swap the policy in place; no reconnect. |

The CLI's `peers` command talks to the running instance over HTTP (it needs its web token); `access-rules list|add|remove`
edits the JSON file directly, which is why it works even when you want a rule applied *before* starting the client.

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
3. **Did you block it?** `idnet-client-linux access-rules list` / Devices → Access rules (check for an **ALL NODES** row —
   one wildcard rule blocks every peer at once); on Android, Peers… shows the toggle state. Remember portless traffic
   (ping) is dropped by a wildcard *block* even when some ports are allowed — test with an in-range TCP service first
   (`nc -vz peer 22`).
4. **DNS or IP?** Try the overlay IP directly to separate resolver problems from reachability: if `ssh user@100.64.x.y`
   works but the name doesn't, check that the client's session is forwarding — since [#352](https://github.com/idchrono/id-network/issues/352) every non-exit session is (system-wide `*.idnet` resolution
   installed (`iptables -t nat -nL IDNETDNS` on Linux, `networksetup -getdnsservers <active service>` answering the
   resolver's loopback address on macOS, the adapter DNS lists on Windows; on Android the in-tunnel responder the
   connect bakes).
5. **Android per-app tunnel**: with Full tunnel's target set to "this device" and app groups using the tunnel, the SSH/RDP
   *app itself* must be in such a group (a node or "follow the Connection page target") — otherwise its traffic never
   enters the tunnel and "can't connect" means "never tunneled". Add the app (Routing → Traffic rules → "+ add app") or pick
   auto / a node as the target, which puts every app but the "this device" groups' in the tunnel; an app in a "this device"
   group never reaches peers.
6. **Desktop firewall/iptables**: idnet installs `ip rule` policy routing for full tunnel (Linux slots 96–101); a broken
   state can blackhole overlay traffic — run `idnet-client-linux cleanup-routing`, disconnect, reconnect. The same command
   sweeps stale LAN-direct `/32` escape routes a killed run left (`mesh-direct-routes.json`).

## What this is NOT

- Not a security boundary: enforcement lives on the sender's own machine (defense in depth). A compromised or careless
  member bypasses it trivially; server-enforced ACLs are future work (see [security-and-limitations.md](../core/security-and-limitations.md)).
- Not per-receiver policy: rules describe "what *I* send to peer X", not what peer X may receive from anyone.
