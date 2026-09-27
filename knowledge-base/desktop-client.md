---
type: Component
title: Linux desktop client (idnet-client-linux)
description: Linux desktop client with profiles, embedded web UI, tray, service mode, runtime exit-node selection, local DNS resolver, and per-app/per-domain extended routing.
tags: [linux, desktop, client]
status: stable
generated: { by: agent/llama-cpp-gmk-128/Qwen3.8-27B-UD-Q8_K_XL, at: 2026-09-27T11:49:46Z }
---

# Linux desktop client (`idnet-client-linux`) — architecture

The `IdNet.Droid` analogue for Linux: one self-contained binary (**`idnet-client-linux`**, `src/IdNet.Client.Linux`) that
reuses `IdNet.Core` unchanged (same handshake, wire protocol, `MeshNode`, `LinuxTun`) and wraps it in one process
with three front doors.

> **Project layout.** Everything described here that is not Linux-specific lives in **`src/IdNet.Client.Core`** —
> `ClientHost` (the program itself: one-shot commands, single instance, service mode, web UI, signals),
> `DesktopApp`, the `Engine` state machine, `ProfileStore`/`StatsStore`/`AccessRuleStore`, the CLI and the web UI
> with its SPA. `src/IdNet.Client.Linux` is its **Linux platform layer** (namespace `IdNet.Client.Linux`): `LinuxPlatform` (TUN, `ip` routing, the
> `IDNETDNS` chain, exit-node NAT), `LinuxExtendedMode` (`ProcessWatcher` + `DnsInterceptor`) and the tray. The
> macOS client ([macos-client.md](macos-client.md)) is the same core with a `MacPlatform`, so the two binaries
> only differ where the operating system does.

1. **Profiles + embedded local web UI** (Kestrel, the same token-gated pattern as the server's admin UI) — the
   primary way to manage the client: import a web-UI one-time join link (or a config file), switch profiles,
   connect/disconnect, watch devices and logs.
2. **Optional tray icon** (`libappindicator3` via P/Invoke) — open web UI / connect-toggle / quit; icon state
   mirrors the tunnel state. Skipped automatically when there is no `DISPLAY`/`WAYLAND_DISPLAY` (headless).
3. **Service mode** — `idnet-client-linux --config FILE|URL` imports the config (fetching the link over HTTP, burning it
   on the server) and connects immediately; the same binary then runs unattended as a systemd service with nothing
   else to configure.
4. **`idnet://` deep link** (URL scheme) — the join page's "Open in idnet app" button; single-instance via
   `~/.config/idnet/ctl.sock` (see below).

No protocol code lives in this project; `Engine` is a state machine (`Idle → Connecting → Connected`) that runs
exactly the lifecycle the CLI's `up` runs: TUN create → register → wait for overlay IP (15 s deadline) →
`ip addr/route` on the TUN → optional full-tunnel policy routing → overlay-IP reassignment watch (a server restart
resets its allocator; the interface is reconfigured when the IP changes) → teardown on stop (full-tunnel rules
removed, TUN closed). The TUN/routing helpers were factored out of the CLI into **`IdNet.Core/NetConfig.cs`** so
`idnet` and `idnet-client-linux` share one implementation (table 200, `fwmark` 99, priority 100). The `Engine` itself
never calls the kernel directly — it goes through **`IClientPlatform`** (`CreateTun`, `ConfigureInterface`,
`SetupFullTunnel`/`TeardownFullTunnel`, `InstallDnsRedirect`/`RemoveDnsRedirect`, `SetupExitNodeNat`,
`CreateExtendedMode`, `CleanupRouting`), of which `LinuxPlatform` is a thin forwarder to exactly the helpers
listed here. A platform that lacks a feature says so by name (`ExitNodeUnsupported` / `ExtendedModeUnsupported`)
and the engine refuses that connect with the reason before touching anything; on Linux both are supported.

## Configuration storage (`ProfileStore`)

Named profiles persist as one JSON object at **`~/.config/idnet/profiles.json`**
(`{"profiles":[…],"active":"<id>","mode":"split|full"}`) created **0600** — a profile is credential
material (it carries the device's private key + network PSK). Missing or corrupt file → reseeded with one empty
profile, so the UI always has something to select (the Droid behaviour).

The store also keeps the **last UI selection**: `active` is the profile id to connect with next and `mode` is the
connection mode. A reopened web UI (or the tray's connect) restores both, so the user picks nothing twice. A
dangling selection (its profile deleted) falls back to the first profile on load. The selected exit-node gateway
is **not** persisted — it resets to auto-pick on every start (Android does persist its choice; see
[android-client.md](./android-client.md)).

Machine-local routing settings live in a separate file, **`~/.config/idnet/routing.json`** (`{"LocalSubnets":[…]}`,
0600) — owned by `RoutingSettings`, not the profile store. The LAN-bypass subnets (CIDRs that stay on the physical
interface even in full-tunnel / extended mode: LAN, printer, NAS…) used to be a per-profile field; they have no
server-side meaning and are configured only locally now, so they moved out of `profiles.json` into this file and
apply to **every** profile. Missing/corrupt file → the default `192.168.1.0/24`; an explicit list — even empty
("route everything through the mesh") — is respected as-is. On first start after upgrading, a pre-move
`profiles.json` that still carries per-profile `LocalSubnets` seeds this file once (order-preserving deduped union
across all profiles) so an upgrade never silently drops the machine's LAN bypass; it never overwrites an existing
file. The web UI edits them on its Routing page (`GET/PUT /api/routing`); they are read at connect time, so a change
applies to the next connection.

A `Profile` is field-for-field the Android client's (minus the Android-only per-app allowlist, which has no Linux
equivalent) plus a stable `Id` the API addresses it by:

- **Connection**: `Name`, `Host`, `TcpPort`/`UdpPort` (default 7443), `PskHex`, `Stealth`. **No mode field** —
  full tunnel is a connection-time selection (`ConnMode.Split`/`Full`, the store's `mode`), never a property of a
  profile; pre-mode files with a per-profile `FullTunnel` key load fine (ignored) and the key is dropped on the
  next save.
  No DNS fields (plan server-controlled-dns — the server is the DNS authority; old profiles with `dns`/`doh*`
  keys are ignored on load and dropped on the next save; see [the DNS section](#dns-plan-server-controlled-dns)).
  And no local-subnet field: LAN bypass moved to machine-local routing settings (`routing.json`, above) — a body or
  file `localSubnets` key is likewise ignored on load and dropped on the next save.
- **Identity (import-only)**: `NodeKeyHex` (the server-minted private key), `ClientId` (revocation target in the
  server's `clients.json`), `Network` (hosted network id), `DeviceName` (the DNS label). A hand edit — profile `PUT`
  or the web form — **cannot change these**: `UpsertProfile` overwrites them with the stored values, so editing a
  profile can never change *who* the device is. A profile missing a node key or network (a pre-per-client profile
  left on disk) can no longer connect — Connect refuses it with a hint to re-import a fresh config (the local
  keypair at `~/.config/idnet/key.json` is gone with the legacy flow).

**Import** comes in two shapes and both end in the same path: `POST /api/import` (raw body = a config JSON
verbatim) or `POST /api/import-link { "url": "http://…/join/…" }` (the one-time link — the server's web UI is the
primary path; the link is fetched via Core's `ClientConfig.FetchAsync`, which burns it on the server). The config is
parsed via `ClientConfig.Parse` (same validation as the CLI — it must carry `nodeKeyHex` + `clientId` + `network`,
the removed legacy form fails), copied, and the imported profile is made the active one. Re-importing the same
device — matched by `ClientId`, else by `NodeKeyHex` — **updates the existing profile in place** (same `Id`), so a
re-issued config for a device never accumulates duplicates. New names get `-2`, `-3`… suffixes on collision.
Deleting a profile that the live tunnel is using is refused (disconnect first). A 404 link fetch maps to
"join link is expired, already used, or unknown — generate a new one in the server web ui" (HTTP 400).

## The local web API (token-gated)

Embedded Kestrel, **127.0.0.1:8788** by default (`--web [PORT]`, `--web off`, `--web-host HOST`, `--web-token CODE`
— default token is random, printed to stdout/journal at start: `web ui : http://127.0.0.1:8788/?token=…`). Same
contract style as the server UI: Bearer token on `Authorization`, with a **`?token=` query fallback** because
`EventSource` cannot set headers (the SSE stream uses it). Null JSON properties are omitted.

| endpoint | what it does |
|---|---|
 | `GET /api/state` | `state` (`idle`/`connecting`/`connected`), `status`, active `profile`, `fullTunnel`, `stealth`, `overlayIp`, `subnet`, `serverVersion`, `nodeId`, `appVersion`, `platform` (`name`, `extendedMode`/`exitNode` capability booleans + `…Reason` strings — the SPA is shared with `idnet-client-mac`, so it asks the running platform what it can do), `peers[]` (`nodeId`,`name`,`overlayIp`,`gateway`,`version`), `gateways[]` (same shape — the advertised exit-nodes, live from `MeshNode.GetAvailableGateways()`), `activeGateway` (the node id currently routing traffic: preferred if set and alive, else auto-picked; null when none) |
| `GET /api/stats` | `{txBps, rxBps}` (6 s average), `session?` (live: `profile`,`host`,`network`,`fullTunnel`,`stealth`,`startedUtc`,`uptimeSec`, `txBytes`/`rxBytes`/`txPackets`/`rxPackets` since session start, `udpTxBytes`/`udpRxBytes`, `drops`), `cumulative` (lifetime: same traffic fields + `udpTxBytes`/`udpRxBytes` + `controlDrops`, `sessions`, `drops`), `drops[]` (`atUtc`,`reason`,`detail`,`linkUptimeSec`,`downtimeSec?`,`reconnectAttempt`), `sessions[]` (history, ≤200: `…endReason`,`txBytes…`) |
 | `POST /api/connect` | `{profileId?, fullTunnel?}` → 202 when starting; `fullTunnel` is the mode for THIS connection, absent = the persisted mode; the persisted `extended` mode also applies (single-profile connects only); **409** + `error` for bad/missing profile, empty or non-hex PSK, no host, or "already connected — disconnect first" |
| `POST /api/disconnect` | 202; teardown is async, the UI follows state via SSE |
 | `GET /api/profiles` | `{profiles:[…], activeId, mode}` — `activeId`/`mode` are the persisted selection (see above; `mode` = `split`/`full`/`extended`) |
 | `POST /api/selection` | `{profileId?, mode?}` — persist the selection (target = profile id, mode = `split`/`full`/`extended`); the UI calls it on every dropdown/radio change so a reopened window restores both → 200 `{ok}`; **400** unknown target; **409** mode change while the tunnel is active (disconnect first — the mode radios are disabled in the UI then) |
| `POST /api/profiles` | create (name+host required; 201); `PUT /api/profiles/{id}` update (identity fields preserved; 404 unknown); `DELETE /api/profiles/{id}` (204; 404; 500-refusal when the tunnel is on it). Profiles carry no mode — a body `fullTunnel` is ignored |
 | `GET /api/gateways` | `{gateways:[{nodeIdHex,name,overlayIp,version}], activeGateway}` — the exit-nodes currently advertised in the mesh (live snapshot; empty when disconnected or none present) and which one is routing traffic now |
 | `POST /api/gateway/select` | `{nodeIdHex?}` → 200 `{ok}` — switch the preferred exit-node **at runtime, no reconnect**: null/absent clears it back to auto-pick; the node id must be in the current gateway list (**400** otherwise). Triggers immediate re-routing of traffic + a per-client DNS policy update from the server (see [Exit-node selection](#exit-node-selection)) |
| `POST /api/import` | raw body = one-time config JSON → 201 + the resulting profile; 400 on parse errors |
| `POST /api/import-link` | `{ "url": "http://…/join/…" }` → fetches the config (burning the link), imports → 201 + the resulting profile; 400 with the fetch/parse error (404 link → "expired, already used, or unknown") |
 | `GET /api/logs` | `{lines}` — ring buffer (500 lines) of the app log, which is also mirrored to stderr (the journal) |
 | `GET/PUT /api/routing` | machine-local routing settings: `GET` `{localSubnets:[…]}`; `PUT {localSubnets:[…]}` replaces the whole list (entries trimmed, empties dropped — a bad CIDR is kept and rejected per-entry by the kernel at connect time) → 200 `{ok}`. Persisted to `routing.json`, applied at connect |
 | `GET/POST/PUT/DELETE /api/domain-rules` | extended-mode domain rules: `GET` `{rules:[{id,pattern,type,enabled}]}`; `POST` `{pattern, type: include\|exclude}` → 201; `PUT /{id}` toggles `enabled`; `DELETE /{id}` → 204 (404 unknown) |
| `GET /api/dns-cache` | `{entries:[{ip,domain,expiresUtc}]}` — the `DnsInterceptor`'s resolved-IP cache; empty until the interceptor runs (see Extended mode); shown on the web UI's Routing page as a live table with remaining TTL |
| `GET /api/events` | SSE: initial `state` snapshot (plus a `stats` snapshot when a session is live), then `state` on every transition, `presence` (`joined`/`name`/`overlayIp`) on joins/leaves, `log` on each new line, `stats` on every change worth showing (~1 Hz while a session is live); 15 s `: ping` keepalive |

Static SPA (`index.html` + `app.js` + `style.css`) is served from **embedded resources** through a flat catch-all
route (no traversal) so the single-file publish stays intact; the UI auto-consumes `?token=` from the tray's
`xdg-open` link. The page splits into four views behind a nav bar — **Connection** (the connection card with
profiles + mode radios, the Exit Node panel while connected, and Statistics), **Routing** (local subnets — the LAN
bypass list — plus domain rules + the live DNS cache; what used to be the "Extended Mode" section minus app rules),
**Firewall** (mesh devices + per-peer access rules) and **Logs**; Connection is the default on load and after every
token entry. All views share one SSE stream, so log lines, stats and peer updates keep flowing while another page
is shown.

## DNS (plan server-controlled-dns)

The client has **no DNS settings of its own** — the **server** is the mesh's DNS authority and delivers its
endpoint (the gateway's overlay IP + port) to every member: inside `Registered` at (re)registration and as a
`DnsPolicy` frame when it changes (the built-in gateway joins the default network, so the endpoint appears and
disappears with its presence). The client does two things with the policy:

- **Local resolver** — every live session runs Core's `DnsServer` on **`127.0.0.1:15353`**
  (`Engine.LocalDnsPort`, loopback only, torn down **before** the node on stop; deliberately not 5353 — that port is commonly taken, e.g. by Chrome/mDNS on macOS):
  - **`<device>.<network>.idnet`** answers from the **live mesh peer list** (Core's `MeshDeviceDirectory` — a client
    has no server registry to read, so only the peers we can actually reach resolve; names matched through
    `DnsServer.NormalizeName` on both sides, network-strict; a peer without an overlay IP doesn't resolve).
  - **foreign names** are forwarded as plain UDP **to the delivered endpoint**. The gateway's overlay IP is
    mesh-routable in every mode, so the forwarding socket is unmarked (`socketMark: 0`) — no special routing.
    Without a policy (server without DNS, or no gateway registered) the resolver runs **zone-only** and foreign
    names get REFUSED (the existing no-upstream behavior).
- **System redirection** — while a policy is active, an `IDNETDNS` nat chain (Core's `DnsRedirect`; needs
  root/CAP_NET_ADMIN) REDIRECTs the host's own DNS (udp/tcp 53) to `127.0.0.1:15353`. A leading
  `-d 100.64.0.0/10 -j RETURN` is loop avoidance: the resolver's own upstream queries (destined for the overlay
  space) must not re-enter the redirect. The chain is installed when a policy arrives, removed on a null policy,
  on disconnect, and by `cleanup-routing`.

The policy is applied on a worker thread (`Engine.EnsureLocalDns`, serialized with in-flight teardowns by
`_dnsGate`) and **hot-swaps mid-session**: a new endpoint rebinds the resolver's upstream, a cleared policy
removes the redirection and leaves the zone-only resolver. Everything DNS is **best effort** — a bind failure
(port taken) or an iptables failure logs and continues; the tunnel never comes down over DNS.

## Exit-node selection

Any mesh member can advertise itself as an exit-node (`--exit-node` on this client, see [node-agent.md](./node-agent.md));
full-tunnel clients then choose which one to route through — and **switch at runtime without reconnecting**. The
server stays a pure relay; the selection is per-client state:

- **Discovery** — gateways arrive with `PeerJoined`/peer refreshes (`Register.Gateway` flag); Core keeps them in
  `_gateways`, exposed as `MeshNode.GetAvailableGateways()` (node id, hostname, overlay IP, client version) and
  surfaced by the Engine to `/api/state` + `/api/gateways`. The web UI shows an "Exit Node" panel while connected:
  a dropdown ("auto (first available)" or one entry per gateway) plus a status line; picking one POSTs
  `/api/gateway/select`.
- **Routing** — `MeshNode.PickExitPeer()` resolves internet-bound traffic as *preferred* (if set and still alive)
  → anchored gateway → first available → none. `SetPreferredGateway(nodeIdHex?)` changes the preference live, fires
  `GatewaySelectionChanged`, and sends a `SelectGateway` control message to the server — no tunnel teardown.
- **DNS follows the selection** — on `SelectGateway` the server stores the per-client preference (`Member.PreferredGatewayNodeId`)
  and pushes that client a fresh `DnsPolicy` pointing at the chosen gateway's overlay IP (falling back to the
  network-wide endpoint when cleared/unknown), so foreign-name forwarding goes through the selected exit-node. The
  local resolver hot-swaps as usual via `EnsureLocalDns`.
- **Fallback** — if the preferred gateway leaves, `_preferredGatewayNodeId` is cleared on its `PeerLeft`, traffic
  re-picks (anchor → first available) and the UI's status line reflects it; a single-gateway mesh behaves exactly
  as before when no preference is set. The choice is session-local: not persisted in `profiles.json`.

## Extended mode (per-app and per-domain routing) — done 2026-09-24

A third connection mode — `ConnMode.Extended`, the web UI's "extended" radio (persisted with the selection,
like split/full). Only *marked* traffic is routed into the mesh; everything else stays untouched. On connect,
`ConnectParams.ExtendedMode` switches `NetConfig.SetupExtendedRouting` (on stop, `TeardownExtendedRouting`,
which runs first inside setup — idempotent) in place of the plain split routing:

- **table 200** gets `100.64.0.0/16` + `default`, the local-subnet bypasses (`to <cidr> lookup main`; machine-local,
  from `routing.json` — not per profile), the mesh's own fwmark rule, and a **`fwmark 0x4950` → table 200** rule for marked packets.
- **nftables `inet idnet`** (Core's `AppRouting`) — two marking chains set mark `0x4950` (`AppRouting.Mark`,
  distinct from the data-plane fwmark 99):
  - *per-app* — nftables has no PID matching, so app traffic is marked by **cgroup v2 membership**: matched
    processes are moved into `/sys/fs/cgroup/idnet/apps` and one static rule marks every socket whose first cgroup
    path component is `idnet`: chain `idnet_app_mark` (hook output, prio 98) with
    `socket cgroupv2 level 1 "idnet" meta mark set 0x4950`.
  - *per-domain* — interval set `idnet_domain_ips` (`ipv4_addr`) marked by chain `idnet_domain_mark` (prio 97),
    per-element `timeout <ttl>s` eviction: the kernel expires an entry when its DNS record does.
- **DNS interception** — with enabled domain rules and a server DNS policy, connect also starts a `DnsInterceptor`
  on `127.0.0.1:1053` plus the `IDNET_EXT_DNS` nat chain that REDIRECTs *marked* port-53 traffic to it (installed
  **before** the local resolver's own redirect, so marked queries reach the interceptor first). Include-matches
  resolve through mesh-DNS; excludes and no-match go through the real system resolver (`/etc/resolv.conf`, Core's
  `SystemDns`). Resolved include-domain IPs enter `idnet_domain_ips` with their actual answer TTL (clamped
  30 s–86400 s); a background loop evicts expired cache entries. The interceptor's own upstream sockets carry mark
  **`0x4951`** (`AppRouting.InternalMark`) and are exempted from the system-DNS redirect chain, so excluded domains
  resolve off-mesh. A late-arriving or updated DNS policy activates/re-points domain rules mid-session (via
  `EnsureLocalDns`, under `_dnsGate`).
- **Rule management** — `AppRule` (`name`/`exePath?`, persisted at `~/.config/idnet/app-rules.json`) and
  `DomainRule` (`pattern` `example.com` exact / `.example.com` zone, `include`/`exclude`, persisted at
  `~/.config/idnet/domain-rules.json`). Domain rules keep full CRUD — the API above plus the web UI's Routing page
  (rule table with enable/disable/delete and a live DNS cache viewer: resolved IPs + remaining TTL from
  `/api/dns-cache`, polled every 5 s while connected in extended mode, refreshed on connect/disconnect state
  events). **App-rule management left the web surface** (d8cce2a): no UI block, no `/api/app-rules` or
  `/api/processes` endpoints, and `DesktopApp`'s app-rule CRUD/`AppRulesChanged` are gone — rules in
  `app-rules.json` are now managed by hand-editing the file (there is no CLI subcommand for them), while the runtime
  below applies whatever enabled rules it finds on disk at connect time. `DomainRuleEngine` orders matching
  exclude-first, then include by specificity.

**Runtime wiring**: on connect the Engine starts a `ProcessWatcher` that every 2 s converges the cgroup leaf's
membership onto "PIDs matching any enabled rule" — moving matched PIDs into `/sys/fs/cgroup/idnet/apps`,
remembering each PID's origin cgroup and restoring it when the process stops matching or on disconnect (stale
members from a crashed run are healed back to root). Rules are snapshotted at connect time; mid-session edits apply
on the next connect. Everything is best effort: without root/cgroup v2 per-app rules log as inactive while domain
routing keeps working, and if `127.0.0.1:1053` is taken no redirect is left pointing at a dead port (plan
[`extended-mode`](../plans/archive/features/extended-mode.md)).

## Traffic and link statistics (`StatsStore`)

A `StatsStore` (owned by `DesktopApp`, wired to the `Engine`) samples the active session's
`MeshNode.GetTrafficStats()` once per second and maintains three things:

- **Current speed** — a 7-sample (1 s) sliding window = a 6 s span; `txBps`/`rxBps` are the byte delta over the
  actual span (0 until ≥0.5 s of window exists — no number rather than a noisy one).
- **Live session** — counters since session start (a fresh `MeshNode` per session, so its raw totals are already
  session-scoped).
- **Lifetime cumulative + history** — delta-once totals accumulated across sessions, persisted to
  **`~/.config/idnet/stats.json`** (`{"version":1,"cumulative":{…},"sessions":[…],"drops":[…]}`), atomic
  tmp+rename, 0600, lists capped at 200 entries (the cumulative is unbounded; a wrong `version` reseeds fresh).
  Flushed every 10 s when the counters moved, on session start/end, on drop/restore, and once more in
  `Shutdown` — a crash loses at most one flush interval.

Counted (`TrafficStats`, raised by `MeshNode`):

- `tunTx`/`tunRx` bytes+packets — at the TUN boundary (what the OS handed us / what we handed the OS);
- `udpTx`/`udpRx` bytes — data-plane wire bytes (envelope + AEAD on top of the TUN bytes);
- **locally-observable loss only** — `dropNoPeer` (no peer for the destination), `dropNoExit` (full tunnel, no
  exit advertised), `dropUnroutable` (split mode, off-mesh destination), `dropQueueOverflow`, `rxAuthFailed`
  (AEAD/replay failures on the data plane), `staleSessions` (dead-peer session teardowns). End-to-end UDP loss is
  not measurable in this protocol (there is no ACK), so it is *not* faked — the UI says so instead.
- **Control link** — `MeshNode.LinkLost`/`LinkRestored` (stable reason codes `link-dead`/`no-reply`/`read-error`/
  `server-closed`, detail text, link uptime before the drop, reconnect attempt #) are forwarded by the `Engine`
  into the store: each drop is one `drops[]` row; `downtimeSec` is filled when the reconnect re-registers
  (downtime = restore − loss). `controlDrops` counts them. A failed reconnect (server still down) is backoff
  retrying with **no** extra drop rows — the read phase only runs on a live channel, so a disposed stream can't
  fabricate `read-error` events.

## In-session auto-reconnect

A TUN device can die mid-session (fd read error, interface reset): the pump task exits and — before this was added — nobody observed it, so the engine kept reporting Connected over a dead tunnel. `Engine` now supervises every session:

- **Detection** — each session's TUN pump is exposed as `MeshNode.TunPump`;
  `WatchForTunnelDeath` arms on the task and fires when it exits without cancellation.
- **Re-establishment** (`ReconnectAsync`) — captures the dying session's immutable params first, tears it down
  (stats record end reason "tunnel lost"), then reconnects with the same profile: status
  `reconnecting… (attempt N/10)`, up to `MeshNode.MaxReconnectAttempts` attempts at `MeshNode.ReconnectBackoff`
  backoff (1 s → 30 s capped, ≈3 minutes). Because `Connect()` returns before registration settles, each attempt is
  judged by waiting for the new session to actually reach Connected (`AwaitSessionSettledAsync`) **and** verifying
  its TUN pump has not already faulted (`CurrentTunDead`): a pump death that lands mid-loop would otherwise be
  swallowed by `ArmReconnect`'s idempotent re-arm, leaving "Connected" over a dead data plane. Such an attempt is
  counted as failed and retried.
- **Exhaustion** — state Idle + status "error: reconnect failed after 10 attempts — press Connect". The shared
  counter resets only when a re-established session reaches Connected, so a session that dies immediately cannot
  mint fresh 10-attempt windows forever.
- **User intent wins** — `DisconnectAsync`, `Shutdown` and any new user-initiated `Connect` cancel the loop first;
  no reconnect attempt survives an intentional disconnect.

Unchanged: control-link flaps still ride Core's supervisor (`LinkLost`/`LinkRestored` in stats), and overlay-IP
reassignment (a server restart resets its allocator) still uses the interface-reconfigure path inside `PumpAsync`.

## Service mode (headless)

```
idnet-client-linux --config /etc/idnet/office.json [--full-tunnel] [--stealth] [--web off] [--no-tray]
idnet-client-linux --config 'http://vps.example.com:8787/join/AbC…' [--full-tunnel]   # the one-time join link
```

`--config FILE|URL` (a bare positional path/url works too) is the whole setup: it imports the profile, connects,
and on a failed initial connect **stays up** — the web UI can fix the profile (bad PSK/host) and retry without
restarting the service. A `http://`/`https://` value is a join link, fetched (and thereby consumed) over HTTP;
anything else is a config file. `--full-tunnel` picks the mode for that connection (and persists it as the selected
mode, so the web UI's mode radio shows full afterwards); the profile itself carries no mode. Without a display the
tray simply doesn't start. `cleanup-routing` subcommand = crash recovery for leftover full-tunnel rules (also wired
as the systemd `ExecStopPost`).

## Deep link (`idnet://`) + single instance

The join page's "Open in idnet app" button fires `idnet://join?url=<…/join/<token>/config>`. The desktop client is
the URL-scheme handler, but the scheme handler **spawns a fresh process** — so the client enforces one owner:

- On start it tries to bind **`~/.config/idnet/ctl.sock`** (honors `XDG_CONFIG_HOME`). Bound = this process owns the
  instance. A stale socket from a crash is probed (a live listener accepts the probe) and replaced.
- A second process **carrying a URL** (deep link / `--config URL`) sends the URL over the socket (one UTF-8 line,
  ≤4 KB) and exits 0; the owning instance fetches + imports it and logs the result (visible live in its web UI's log
  tail over SSE). A running instance **only imports — it never auto-connects**, so a hand-off can't yank a live
  session. A second process **without** a URL exits with a clear "already running" error (instead of a TUN/port
  clash).
- A **fresh** instance with a URL imports **and auto-connects** (the `--config URL` semantics) — that's the
  "open the link on a machine with nothing running" path.
- The socket is unlinked on shutdown.

**URL-scheme registration (Linux)** — `scripts/url-scheme.sh`: writes
`~/.local/share/applications/idnet.desktop` (`Exec=idnet-client-linux %u`, `MimeType=x-scheme-handler/idnet;`,
`NoDisplay=true`), then `update-desktop-database` + `xdg-mime default`. `--remove` unregisters. After that, a
browser link tap routes straight to the running (or fresh) client.

`scripts/install-service.sh desktop --config FILE` installs it: unit `idnet-client-linux.service`, `User=root` (TUN +
routing need `CAP_NET_ADMIN`; `setcap cap_net_admin+ep` on the binary is the unprivileged alternative for
interactive use), `Restart=always`, `KillSignal=SIGINT` (graceful teardown), `ExecStopPost` cleanup-routing, and
the `tun` module load at boot. The UI token is printed to the journal:
`journalctl -u idnet-client-linux | grep 'web ui'`.

## MVP limits

- One tunnel at a time (one `Engine`); multiple networks = multiple profiles, not concurrent sessions.
- Extended mode's per-app side needs root (cgroup writes) + cgroup v2; sockets already open in long-running apps
  keep their old cgroup until they make new connections; app/domain rule edits mid-session apply on the next
  connect (rules are snapshotted at connect time). The nft level match assumes `/sys/fs/cgroup/idnet/...` sits at
  hierarchy depth 1.
- Tray via `libappindicator3` only (GNOME/KDE ship it as `libayatana-appindicator3`); no DBus menu, no system-tray
  fallback. No polkit agent yet — non-root interactive use means pre-granted `CAP_NET_ADMIN`.
- The `IDNETDNS` redirection (see above) needs root/CAP_NET_ADMIN like the rest of the client; without it the local
  resolver still answers on `127.0.0.1:15353` but the host has to point its resolver at it manually. Android's
  `VpnService` points the phone's resolver at the server's endpoint instead — it has no iptables equivalent.
