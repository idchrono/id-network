---
type: Feature
title: Port forwards (Firewall page — mesh → LAN relay)
description: A third Firewall-page rule type on the desktop client — one listen port relayed by a userspace component to one targetIp:port on the host's local network, so mesh peers reach LAN devices through a connected member without OS NAT.
tags: [client, firewall, relay, storage]
status: draft
generated: { by: agent/claude-opus-5-5, at: 2026-10-24T14:39:02Z }
sources:
  - id: rules
    resource: src/IdNet.Core/Net/PortForward.cs
    title: PortForwardRule record + the shared validation truth (IsPortValid, ValidatePort, ValidateTargetIp, TryCanonicalTargetIp)
  - id: relay
    resource: src/IdNet.Core/Net/PortForwarder.cs
    title: The userspace TCP/UDP relay (Apply reconcile, IsOverlaySource source scoping, 64-conn/512-flow caps)
  - id: store
    resource: src/IdNet.Client.Core/Storage/PortForwardStore.cs
    title: port-forwards.json store (watcher hot reload, atomic tmp+move 0600, Changed event, Add/Update/Remove)
  - id: engine
    resource: src/IdNet.Client.Core/Tunnel/Engine.cs
    title: Session wiring — relay starts at connect, reconciles on store.Changed + the 5 s overlay-IP loop, one teardown point
  - id: app
    resource: src/IdNet.Client.Core/App/DesktopApp.cs
    title: Store construction, Engine.Forwards wiring, the Get/Add/Update/RemovePortForwards mutators behind the web API
  - id: endpoints
    resource: src/IdNet.Client.Core/Web/PortForwardsEndpoints.cs
    title: GET/POST/PUT/DELETE /api/port-forwards (409 duplicate listen port, 400 validation, 404 unknown id, 401 unauthenticated)
  - id: ui
    resource: src/IdNet.Client.Core/Web/ui/src/pages/FirewallPage.tsx
    title: The Firewall page's "Port forwards" card + PortForwardModal (client-side validation mirrors the API's 400 messages)
  - id: cli
    resource: src/IdNet.Client.Core/Cli/PortForwardsCommand.cs
    title: port-forwards list|add|update|remove — edits the shared file, a running instance hot-reloads it
  - id: android
    resource: src/IdNet.Client.Droid/PortForwardRules.cs
    title: SharedPreferences store behind the Current accessor + Changed (same Core validation truth)
  - id: vpn
    resource: src/IdNet.Client.Droid/IdNetVpnService.cs
    title: Android relay attach at connect + teardown alongside the tunnel
  - id: plan
    resource: plans/features/port-forwarding.md
    title: Feature plan (decision record: userspace relay chosen over OS DNAT, mesh-scoped bind, one port per rule)
---

# Purpose

Lets a connected desktop client open a service port that **only mesh peers** can reach, with the traffic relayed to a
target in the host's **own local network**: one rule maps exactly one listen port on this host to one
`targetIp:targetPort`. While connected, the client process binds a TCP listener plus a UDP socket **on the node's
overlay IP** and relays every flow to the target — a laptop on the mesh can reach an office printer, NAS or
SSH host that sits behind another member, without any firewall hole or NAT rule on the OS. The enforcement
component (`PortForwarder`) lives in **Core** so desktop clients (via `Engine`) and Android (via `IdNetVpnService`)
share one implementation; the rules themselves are per-machine client state, exactly like access rules
([mesh-access](../../guides/mesh-access.md)).

Managed from the **Firewall** page's third card ("Port forwards" — [desktop-client](../../clients/desktop-client.md))
or the `port-forwards` CLI command; both edit the same `port-forwards.json`, and a running instance applies edits
live without a reconnect.

# What it is — and is not

- **Mesh-scoped exposure only.** Listeners bind on the overlay IP (`100.64.x.y`), never `0.0.0.0` — the port never
  surfaces on LAN/WAN interfaces in scans, and the relay drops any traffic whose source sits outside
  `ExitNode.OverlaySpace` (`100.64.0.0/10`) on both TCP (connection closed on accept) and UDP (datagram dropped).
  A LAN neighbour hitting the overlay IP is a non-mesh source and gets nothing.
- **Targets on the host's local network.** The target sees the **host's LAN IP as the source** (NAT-like — the
  peer's overlay identity does not survive the relay hop), so the target's own firewall must accept the host, not
  the mesh. Targets are meant to be reachable from the host; **no hairpin forwarding to other mesh peers' overlay
  IPs** by design (peers already reach each other directly — the relay adds LAN reach, not overlay indirection).
  Validation rejects loopback, unspecified, multicast and broadcast targets, but does not exclude the overlay
  range itself — pointing a target at `100.64.x.y` is possible and simply means the relay dials another member
  from the host; treating hairpin as a design intent (not a validation rule) is deliberate for v1.
- **IPv4 targets only in v1** (`ValidateTargetIp` requires `AddressFamily.InterNetwork`); IPv6 is rejected.
- **One port per rule, one target per port.** A rule is exactly one listen port → one `targetIp:port` — no port
  specs or ranges per rule (the "22, 80-90" semantics stay an access-rules thing). Listen ports are unique across
  all rules (a duplicate is refused), and the port is **protocol-agnostic like access rules**: the relay binds
  both TCP and UDP for every rule, so a rule on port 22 forwards SSH and, if a UDP service listens there, that too.
- **No OS DNAT — deliberately.** The relay is a userspace component inside the client process, not iptables/pf/
  `netsh portproxy`. The rejected alternative lost because it has no Android answer without root, Windows'
  `portproxy` has no UDP, it needs 3–4 per-platform rule writers, and kernel rules can outlive a crashed process
  (stale-state risk the userspace option does not have: everything closes with the process/session).

# Rule shape & validation

```json
[{ "Id": "0f2e…", "ListenPort": 6000, "TargetIp": "192.168.1.40", "TargetPort": 6000 }]
```

`PortForwardRule(string Id, int ListenPort, string TargetIp, int TargetPort)` lives in Core (next to the relay)
so desktop and Android share the record. One validation truth serves every surface — the desktop store's API path
and Android's persistence both delegate to `PortForward`, so the exact error messages (`"listen port must be in
1-65535"`, `"target IP must be IPv4"`, …) can never drift between CLI, API and the UI's client-side mirror
(`utils.ts` `validatePortForward`):

- `ListenPort`/`TargetPort` — 1..65535 (`IsPortValid`; `ValidatePort` throws the bare message the CLI/API surface verbatim).
- `TargetIp` — parses as IPv4, not loopback, unspecified (`0.0.0.0`), multicast (`224/4`) or `255.255.255.255`
  (`ValidateTargetIp`); the accepted value is **canonicalized** to the dotted string, so `192.168.001.005` and
  `192.168.1.5` collapse onto one address before storing/dedup. `TryCanonicalTargetIp` is the non-throwing form
  for filtering loaders.
- **Unique listen port across all rules** — the store enforces it on `Add` (returns null → HTTP 409 / CLI error)
  and on `Update` (a merged rule whose listen port collides is discarded — the original stays).

# The store: `~/.config/idnet/port-forwards.json`

Modelled exactly on the access-rules store ([mesh-access](../../guides/mesh-access.md#storage--hot-reload-per-platform)):
`%LOCALAPPDATA%\idnet` on Windows, `~/.config/idnet` elsewhere, next to `access-rules.json`.

- **Memory is authoritative.** A failed or partial disk read keeps the last good list; a missing or corrupt file
  on first start reseeds empty.
- **Hot reload.** A `FileSystemWatcher` (Changed/Created/Renamed — Renamed covers the store's own atomic writes)
  debounces ~150 ms and re-reads. The `Changed` event fires after every content-changing in-memory swap — mutators
  AND external edits alike — so a live relay reconciles without reconnect; own persists round-trip through the
  watcher but don't re-fire (list value-equality).
- **Atomic writes.** tmp+move with mode 0600 on POSIX, so external readers (CLI, hand edits) never see a
  half-written file.
- **Hand edits are safe.** `LoadFile` drops invalid entries (each validated with the shared truth, listen-port
  duplicates skipped) instead of rejecting the file — garbage in a hand edit skips that rule, the good ones load,
  and nothing unvalidated ever reaches the relay.
- `Update` is tri-state like the routing PUT: present args replace, nulls keep, `Updated`/`NotFound`/`Duplicate`
  returned apart (the API maps them to 200/404/409).

# Enforcement: the userspace relay

`PortForwarder` (Core) binds **one `TcpListener` plus one `UdpClient` per rule on the node's current overlay IP**
and relays every accepted flow to the rule's target. The relay is session-owned: it exists only while a session
does, like the routing settings' apply-at-connect discipline.

## Lifecycle (desktop)

1. **At connect** — right after the interface is configured and the overlay IP is confirmed, the engine creates
   the session's relay with three live inputs: a rules accessor (`() => Engine.Forwards` — the store read at every
   apply, so store mutations between applies are seen next time), the bind-IP provider (`() => s.Node.OverlayIp`)
   and the diag sink (`AppLog.Debug` — relay lines already carry the `port-forward:` prefix; repeating UDP receive / flow failures are throttled per rule to one line per 30 s with ` (+N suppressed)`). A failed relay start
   must not kill an otherwise-good connect; it is logged and the next apply retries.
2. **Reconcile on edit** — `PortForwardStore.Changed` → `Apply()` → open/close only the deltas (rule ids tracked
   against the last-applied set; an unchanged (bind IP, rules) pair is a no-op). Adding or removing a rule while
   connected opens/closes the corresponding sockets live — no reconnect.
3. **Rebind on overlay-IP reassignment** — the engine's existing 5 s loop (which already handles re-registration
   effects) calls `Apply()`; the provider now returns the new overlay IP and the listeners rebind. No additional
   timer was added — mesh re-registration can reassign the self overlay IP mid-session, and the relay must follow.
4. **Close at disconnect** — a single teardown point unsubscribes the exact `Changed` delegate **before** disposing
   the relay (a racing edit must not apply onto a disposed relay), then disposes it. Every listener, UDP socket and
   relayed flow closes with the session — FailAsync, Disconnect, Stop, the reconnect unwind and the pump's finally
   all reach this one point. No OS state survives the process.

## Flow handling

- **TCP**: accept → connect to the target → two `CopyToAsync` directions (`Task.WhenAny` — one side closing ends
  the pair). A per-rule connection cap (64) rejects overflow with an immediate close.
- **UDP**: a flow table keyed by (peer addr, peer port) → one outgoing socket per flow toward the target; replies
  map back to the originating peer by flow. Idle flows are evicted (~60 s, swept ≥1/s), and a per-rule cap (~512
  flows) drops overflow datagrams so the table stays bounded. A died outgoing socket is re-opened on the next
  datagram.
- **Source scoping** (`IsOverlaySource`): only `100.64.0.0/10` sources are served; the check is skipped only by the
  test flag so loopback-based tests can exercise the relay.

## Busy ports

If the listen port is already taken (another app on the host), the **rule stays inactive with a diag/log line**
(`"port-forward: rule <id> port N inactive — <reason>"`) — the UI shows only the rules list (no live status badges,
matching the access-rules listing decision), so the log is the feedback. The next apply retries the bind, and a
reconnect retries everything, so a corrective edit (freeing the port or moving the rule to another port) re-applies
without a reconnect.

# Interactions

- **Full tunnel / mesh-only**: unaffected. Forwarding is *ingress from the mesh*, not egress steering — it binds on
  the overlay IP and needs no routes, so it works identically under full-tunnel (default) and mesh-only
  ([mesh-only mode](../exit-routing/mesh-only-mode.md)) sessions, where the host footprint is otherwise zero.
- **Access rules**: unaffected and uninvolved. Access rules are sender-side policy on traffic addressed to a
  *specific member* ([mesh-access](../../guides/mesh-access.md#per-peer-access-rules--semantics)); forwarded
  traffic terminates on the host itself, and the relay's source check (overlay space only) is the scoping decision.
- **The target's own network**: since the relay dials out from the host's LAN IP, LAN-target ACLs must accept the
  host — and the target machine's responses return through the same relay, never out another path.
- **Exit routing / DNS**: no overlap — this feature touches no routing tables, DNS mode or DoH paths.

# Surfaces

- **Web API** (`PortForwardsEndpoints`, [desktop-client](../../clients/desktop-client.md#the-local-web-api-token-gated)):
  `GET /api/port-forwards` (`{forwards}`), `POST /api/port-forwards` (body `{listenPort, targetIp, targetPort}` —
  all three required; 201 `{rule}`, **409** "a forward on listen port N already exists", **400** with the shared
  validation messages), `PUT /api/port-forwards/{id}` (tri-state `{listenPort?, targetIp?, targetPort?}` — absent
  keeps, an empty body is a 400; 200 `{rule}`, 404 unknown id, 409 collision), `DELETE /api/port-forwards/{id}`
  (204 / 404). Token-gated like every other route; 401 unauthenticated.
- **CLI** (`idnet-client-<os> port-forwards`): `list` (table of first-8 id chars, listen, target),
  `add <listenPort> <targetIp> <targetPort>`, `update <id> [--listen N] [--ip X] [--port N]`,
  `remove <id|listenPort>` (a bare number resolves to the rule listening on that port; ids are 32-hex and never
  parse as int). The command edits the shared `port-forwards.json` directly through the same store class — a
  running instance picks every change up within ~150 ms — so it works before the client starts too.
- **Web UI**: the Firewall page's third card ("Port forwards") under the access-rules card, table rows
  `listen → target ip:port` with delete, and a `PortForwardModal` mirroring the access-rule modal (three inputs,
  client-side validation mirroring the API's 400 messages exactly).
- **Android**: enforcement through the shared Core component, **no UI** — the same standing access rules have
  there. `PortForwardRules` persists the JSON array in SharedPreferences (`port_forwards_json`), sanitizes entries
  through the same Core validation, exposes `Current` + `Changed`, and `IdNetVpnService` attaches the relay right
  after the overlay IP is assigned and tears it down alongside the tunnel. Device verification remains
  deployment-time like the rest of the platform features.

# Tests

`PortForwardTests` (Core relay with echo servers on loopback + the `allowLoopbackTests` flag: TCP bidirectional,
UDP per-flow state with injected idle eviction, source filter with the `100.64.5.5`/`100.63.255.255` boundary
pinned, per-rule caps, apply reconcile semantics), `PortForwardStoreTests` (store roundtrip, watcher, duplicate
listen port, hand-edit sanitizing), `DesktopWebApiTests` additions (CRUD roundtrip, duplicate 409, validation 400,
delete-404) and `port-forwards.test.ts` (Vitest, UI wiring). Desktop tests are loopback-bound so no privileges are
needed.
