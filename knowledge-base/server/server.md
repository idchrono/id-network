---
type: Component
title: Coordination server (CoordinationServer)
description: 'VPS coordination server: registry, IP allocation, registration, UDP + TCP data-link relay, web admin UI with Dashboard, the embedded exit node, SQLite logging/metrics and data-dir backups.'
tags: [server, coordination, registry, backups, exit-node]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-31T22:06:00Z }
sources:
  - id: plan-dashboard-swap
    resource: https://github.com/idchrono/id-network/issues/8
    title: 'Server Dashboard: "swap" host card modelled on "memory" (depends on #6)'
  - id: host-metrics-sampler
    resource: src/IdNet.Server/Metrics/HostMetrics.cs
    title: HostMetricsSampler — /proc/stat CPU deltas, one /proc/meminfo read for RAM (MemTotal − MemAvailable) and swap (SwapTotal − SwapFree), /proc/loadavg, DriveInfo disk; per-field nulls, never throws
  - id: host-sample-store
    resource: src/IdNet.Storage/HostSampleStore.cs
    title: HostSampleStore — host_samples (cpu/ram/disk/swap), Latest(), minute Buckets (avg cpu/ram/swap, max cpu), 7-day prune; an outdated table without the swap columns is dropped and recreated on open
  - id: plan-dashboard-traffic-total
    resource: https://github.com/idchrono/id-network/issues/7
    title: 'Server Dashboard: "total" row in the device traffic table'
  - id: plan-dashboard-ranges
    resource: https://github.com/idchrono/id-network/issues/6
    title: 'Server Dashboard: 5 s host sampling, 1/4/12 h ranges with per-minute buckets, incremental visibility-gated refresh'
  - id: plan-remove-compat
    resource: https://github.com/idchrono/id-network/issues/5
    title: Remove all backward-compatibility and migration code
  - id: admin-ui-style
    resource: src/IdNet.Server/Web/ui/src/style.css
    title: admin SPA styles — client-aligned tokens, prefers-color-scheme light theme, .table-wrap, compact/coarse-pointer id fixes
  - id: responsive-css
    resource: src/IdNet.WebShared/responsive/responsive.css
    title: shared responsive layer (compact/medium zones, touch sizing, sheets, card tables, page menu) imported first by both SPAs
  - id: page-menu
    resource: src/IdNet.WebShared/responsive/PageMenu.tsx
    title: shared compact ☰ page menu, rendered in the admin header over TabBar's exported TABS
  - id: admin-ui-demo
    resource: src/IdNet.Server/Web/ui/demo/plugin.ts
    title: dev-only fixture backend for `npm run dev:demo`
  - id: embedded-exit-node
    resource: src/IdNet.Server/EmbeddedExitNode.cs
    title: EmbeddedExitNode — the server's one embedded mesh member
  - id: program
    resource: src/IdNet.Server/Program.cs
    title: idnet-server wiring — exit-node launch + mesh listener bind/rebind
  - id: webserver
    resource: src/IdNet.Server/Web/WebServer.cs
    title: WebServer.StartMeshListener — the mesh admin listener
  - id: serverlog
    resource: src/IdNet.Server/Logging/ServerLog.cs
    title: ServerLog — Debug/Info/Warn/Error, stdout mirror info+, ring + SQLite store at <data>/idnet.db (Serilog engine via ILogStore); LevelSource
  - id: dashboard-endpoint
    resource: src/IdNet.Server/Web/DashboardEndpoint.cs
    title: GET /api/dashboard?range=1h|4h|12h&since= — gauges from HostSampleStore.Latest(), per-minute history from HostSampleStore.Buckets (block omitted when no sample in the window), per-device current/previous-month traffic rows from MetricsStore, names resolved at read time
  - id: traffic-ledger
    resource: src/IdNet.Core/Coordination/TrafficLedger.cs
    title: TrafficLedger — allocation-free per-node byte tap over ALL relayed frames (+ exit subset mirroring _exitTraffic attribution); TakeDelta drains
  - id: metrics-persisters
    resource: src/IdNet.Server/Metrics/TrafficPersister.cs
    title: TrafficPersister (60 s tick + shutdown flush → traffic_monthly, month = local yyyy-MM; failed writes restored to the ledger) and HostMetricsReporter (5 s whole-host sample → host_samples, 7-day prune throttled to once per 60 s)
  - id: dashboard-page
    resource: src/IdNet.Server/Web/ui/src/components/DashboardPage.tsx
    title: Dashboard tab — 1/4/12 h selector, 5 s visibility-gated polling with since= deltas, time-axis sparklines (cache in dashboardCache.ts + store dashboard slice), #dash-swap card after memory ("no swap configured" at total 0), client-side <tfoot> total row over 2+ traffic rows
  - id: storage
    resource: src/IdNet.Storage/SqliteLogStore.cs
    title: IdNet.Storage — SqliteLogStore / MetricsStore / HostSampleStore sharing <data>/idnet.db in WAL
---

# Coordination server (`CoordinationServer`)

Runs on the VPS. Its jobs: keep the member directory, hand out overlay IPs, help nodes discover endpoints, relay encrypted frames as a fallback, and (via the host) run the web admin UI. It also runs ONE **embedded mesh node**: the always-on **exit node** (device `exit-node`) — the mesh's internet exit, which necessarily *decrypts the network's exit traffic* (and only that; see below), and the overlay IP the web admin UI also answers on. DNS is none of the server's business — each client resolves the `idnet.` zone itself ([client DNS modes](../features/system-dns/client-dns-modes.md)). Source: `src/IdNet.Core/Coordination/CoordinationServer.cs`, driven by the **`idnet-server`** binary (`src/IdNet.Server/Program.cs`).

> **Single network (current):** the server hosts **exactly one** network — the implicit `default` (`100.64.0.0/16`, PSK persisted in `<data>/networks.json`). Network create/rename/delete are gone (`INetworkAdmin` deleted; `/api/networks*` answer 404/405), client routes are flat (`/api/clients`, [web-api-contract.md](web-api-contract.md)), and a `Register` naming anything but `default` is refused with `single-network server — re-import a config from the server web ui (network '…' is not hosted)`. An old `networks.json` with created rows still loads: the `default` row's PSK is used and the created rows are ignored with a logged warning (`networks file: ignored N created network row(s) …`) — restored old backups never crash the new build, but clients of a created network must re-import a config from the web UI (their PSK is no longer hosted). Everything below describes this one network's shape.

> **Clients** are managed through the web UI (`--web`) and stored in `<data>/clients.json` (`ClientStore`, `Registry.cs` `IClientAdmin`): each record is a server-minted node key (fingerprint `nodeIdHex` + `pubKeyHex`, no secrets in the file). Registration admits a recorded node only if the record is not revoked, the pubkey matches, and the MAC verifies against **the network's PSK** (the config the UI generated carries that PSK). There is no per-client secret — the node key is the identity, the network PSK is the shared authorization + stealth key (stealth stays a property of the shared PSK: one `StealthBox` per server). **Every** join requires a record: an unrecorded keypair is refused. See [wire-protocol.md](../core/wire-protocol.md) and [web-api-contract.md](web-api-contract.md).

## Lifecycle & ports

```csharp
var store    = new NetworkStore(path /*null = in-memory*/, defaultPsk);
var network  = store.Snapshot();                    // exactly one hosted network: 'default'
var clients  = new ClientStore(clientsPath, network.Psk, tcpPort, udpPort);
var server   = new CoordinationServer(network, tcpPort /*0=ephemeral*/, udpPort, clients.FindByNodeId);
server.Start();                 // binds TCP listener + starts accept loop and UDP relay loop
exitNode = EmbeddedExitNode.Launch(...); // always-on embedded exit node — the server's ONE mesh member:
                                         // internet exit + the overlay IP the web UI's mesh listener binds
// ... server.TcpPort / server.UdpPort expose the actual bound ports ...
await exitNode.DisposeAsync();  // the exit leaves the mesh first (clean PeerLeft), then the rest
await server.DisposeAsync();    // cancels loops, stops listeners
```

**Per-client exit-node preference.** A client may send a `select-gateway` control message with its preferred
exit-node's node id (or null to clear); the server stores it on that member (`Member.PreferredGatewayNodeId`) so the
preference survives reconnects and shows in the UI. No reply frame is sent and no DNS follows the selection — each
client resolves names per its own [DNS mode](../features/system-dns/client-dns-modes.md). The server stays stateless
beyond that single field: no per-client routing happens here (the server never sees data-plane packets). See
[node-agent.md](../core/node-agent.md) for the client side of the switch.

- **TCP** (control + [data-links](#tcp-data-links)): `AcceptLoopAsync` accepts a connection per node and hands it to a fire-and-forget `HandleControlAsync`; a connection whose first frame is a `data-link` hello becomes that node's data-link instead of a control session (same port, no extra listener).
- **UDP** (data/relay + whoami): one `UdpLoopAsync`.
Both default to port `7443` in `idnet-server`; open both protocols in the firewall.
- **TCP** (public downloads, optional): a second Kestrel app (`DownloadsServer`) bound to all interfaces on its own port — `--dl [PORT]` / `IDNET_DL=1` + `IDNET_DL_PORT`, default **8789**, off unless enabled for manual runs. It serves ONLY `/downloads/*` (client artifacts, published from the admin UI through the `/api/downloads` write routes) and is the server's ONE public HTTP surface by design: no admin route can reach it, while the web UI stays loopback-only. The same catalog also feeds each `Registered.Update` self-update announcement (re-read from the mutable `DownloadsState` holder — a publish switches what clients hear without a restart), and every live member is pushed an `update-notify` control frame when it moves: on `DownloadsState.Changed` (publish / delete-latest fallback) and on `PublicAddress.Changed` (`BaseUrl` re-stamp) via `PushUpdate` in `Program.cs`, so connected clients learn new offers without waiting for their next re-registration; the Downloads card on the loopback plane reads the catalog and IS the publish/rollback surface. Details: [downloads endpoint](../features/client-updates/downloads-endpoint.md).

## Web UI (generated single-file pages)

The admin SPA (`/`), the join page and the downloads index are **React 19 + TypeScript + Vite single-file builds** —
sources in `src/IdNet.Server/Web/ui/`, generated trio committed into `src/IdNet.Server/Web/static/{index,join,downloads}.html`
(JS+CSS inlined by `vite-plugin-singlefile`) and embedded flat via `EmbeddedUi`. C# no longer substitutes templates:
the join route serves its bytes verbatim after the dead-link 404 check (the page reads its token client-side from
`location.pathname`), and the downloads index is a static shell that renders live `/downloads/manifest.json` in the
browser. **Rebuild**: `scripts/ui-build.sh` (Node.js 20+; builds BOTH the server and the client UI) — dotnet builds never
invoke Node, so commit the regenerated files together with any `Web/ui` change or binaries keep shipping the old UI.

**Theme.** `Web/ui/src/style.css` defines the same token names and values as the client SPA: colour tokens (`--bg`,
`--panel`, `--panel-2`, `--line`, `--text`, `--dim`, `--accent(-dim)`, `--warn(-dim)`, `--err(-dim)`, `--on-accent`,
`--on-err`, `--backdrop`, `--shadow`) plus the scheme-independent spacing/type/card metrics (`--s1…--s6`, `--fs-sm…--fs-xl`,
`--r-card`). Dark is the default (`color-scheme: dark`); a `@media (prefers-color-scheme: light)` block swaps the colour
tokens, so the admin SPA follows the OS setting. The join-link QR stays a literal white square in both themes so phones can
scan it. The join and downloads pages keep their own self-contained styling.

**Phones and tablets.** The admin SPA imports the shared responsive layer `src/IdNet.WebShared/responsive/responsive.css`
first in `index.tsx` (the same file the client uses; full description in
[desktop-client → Responsive layout](../clients/desktop-client.md#responsive-layout-phones-tablets-touch)):

- **compact (<600 px)**: the `.tab-bar`, `<h1>` and the token button give way to the shared ☰ `PageMenu` (items = the
  exported `TABS`: Dashboard, Devices, Backups, Downloads, Proxy, Logs; footer = **change token**) in a sticky header; every table
  (clients, backups, downloads artifacts) renders as cards — `table.rt` + ARIA roles + `td[data-label]`, icon buttons with
  a `.btn-label`, pinned by `src/__tests__/responsive-conventions.test.tsx` (rowSpan-aware for the Downloads version cell);
  modals are full-screen sheets with a sticky action bar (the inner `.card` of an action/device-added modal is flattened
  into the sheet); toasts go full width.
- **medium (600–1199 px)**: tables stay tables with tighter padding and scroll inside their `.table-wrap`; `main` is a
  `minmax(0, 1fr)` grid track, so nowrap log lines or a wide table scroll in their own box instead of widening the page.
- **coarse pointer** (any width): ≥40/44 px tap targets and 16 px form fonts (incl. `#logs-paste`).
- **wide (≥1200 px)**: unchanged.

`npm run dev:demo` in `Web/ui` serves the admin SPA from fixtures for layout work (open `http://localhost:5173/`, token
`demo`; `demo/plugin.ts`, loaded only when `demo/dev.mjs` sets `IDNET_UI_DEMO=1`, so builds and tests never include it;
artifact uploads and backup archives answer stub payloads).

## Logging

`ServerLog` writes `debug | info | warn | error` lines to a 500-entry ring (the admin Logs tab default view,
`GET /api/logs`) and persists them through the shared `ILogStore` seam into **`<data>/idnet.db`** — a SQLite database
in WAL mode (`SqliteLogStore`, table `logs`; 7-day retention pruned at open and each UTC day rollover; no daily size
cap). The same file also holds `traffic_monthly` and `host_samples` (own store instances per table; see
[Dashboard](#dashboard-traffic--host-metrics)). Info and above still mirror to stdout (journald); debug never leaves
for the journal. Level precedence: `--log-level LEVEL` > env `IDNET_LOG_LEVEL` > `<data>/settings.json` (`"logLevel"`)
> code default `debug`; flag/env are hard overrides for the boot, an invalid value exits 2 before the data dir is
touched. The level is **realtime**: `GET/PUT /api/logs/level` moves the switch without a restart and persists via
`SettingsStore` (source shown in the UI), and `POST /api/logs/clean` + `GET /api/logs/archive` cover on-demand pruning
and gzipped exports. Every diag channel — CoordinationServer telemetry (presence evictions, data-link refusals, the
minute `dropped=` stats), public-address detection, the embedded exit node's bootstrap — goes to `ServerLog.Debug`
unconditionally, so it is in the database and the Logs tab but never in the journal. There is no separate verbose switch. Details: [logging](../features/observability/file-logging.md),
level switch procedure: [deploy-run](../guides/deploy-run.md#log-level).

## Dashboard (traffic + host metrics)

Plan sqlite-storage-and-server-dashboard added the admin SPA's **Dashboard** tab — the **first and default landing
tab** (`TABS[0]`, not persisted; every reload lands there) — fed by one endpoint, `GET /api/dashboard`
([contract](web-api-contract.md#get-apidashboard--host-gauges--per-device-monthly-traffic)):

* **Traffic accounting.** A `TrafficLedger` tap sits in **both relay paths** of `CoordinationServer`
  (`UdpLoopAsync` after `RelayTo`, `DataLinkLoopAsync` same) — allocation-free atomic counters attributing **tx on the
  sender / rx on the receiver for EVERY frame the server relays**, plus an internet-exit subset (`exit_tx`/`exit_rx`)
  attributed exactly like the pre-existing `_exitTraffic` client↔gateway pair accounting (which is untouched — the
  Devices column and `GET /api/clients` behave as before). Member/gateway classification mirrors registration and
  departure under the registry gate so it can never diverge.
* **Persistence.** `TrafficPersister` drains the ledger deltas every **60 s** (same cadence as the stats loop) and
  UPSERTs them into `traffic_monthly(node_id, month, tx, rx, exit_tx, exit_rx)` in `<data>/idnet.db`; a final flush
  runs at shutdown; failed writes are restored to the ledger for retry. Month keys are `"yyyy-MM"` computed once per
  tick in **server local time** (raw bookkeeping stays UTC elsewhere). Traffic therefore **survives restarts**; the
  rollup table is never pruned.
* **Host metrics.** `HostMetricsSampler` reads whole-host Linux figures — CPU % from `/proc/stat` deltas, RAM and
  swap from ONE `/proc/meminfo` read per sample (RAM `MemTotal − MemAvailable`; swap used `SwapTotal − SwapFree`, plan
  [#8](https://github.com/idchrono/id-network/issues/8)), load avg from `/proc/loadavg`, disk free/total via `DriveInfo`
  on the data-dir mount. Any unreadable source nulls just that field; off-Linux everything is null and nothing throws.
  Swap specifics: a host with no swap reports `SwapTotal: 0 kB` → total **0** / used **0** (not null); used needs both
  keys and `SwapFree ≤ SwapTotal`, otherwise it is null; a missing or malformed swap key nulls only the swap fields,
  never RAM. `SwapFree` excludes `SwapCached`, so "used" matches `free(1)` and slightly overstates pressure on hosts
  with a large swap cache.
  `HostMetricsReporter` samples every **5 s** into `host_samples` (`ts_utc, cpu_pct, ram_used, ram_total, disk_free,
  disk_total, swap_used, swap_total`; its own cadence, no longer tied to the persister's 60 s heartbeat) and keeps
  **7 days** of raw rows; the retention prune runs at most once per 60 s (the first tick prunes; the throttle is
  stamped on the attempt, so a failing prune warns once per interval).
* **`host_samples` schema upgrades: drop and recreate, never migrate.** On open, `HostSampleStore` probes
  `pragma_table_info('host_samples')`; a table that exists but lacks either swap column (written by an older build) is
  **dropped** (its index goes with it) and recreated with the full schema — there is no `ALTER TABLE` / migration path
  (all migration code went in #5). This is acceptable because the table is a disposable rolling 7-day window, not a
  record of anything durable: the first start after the upgrade only loses host history, so the Dashboard sparklines
  start empty and refill. A fresh DB is created with the full schema directly; a current table is left untouched.
* **The endpoint answer**: `GET /api/dashboard?range=1h|4h|12h[&since=…]` →
  `{ generatedAtUtc, host?, traffic: { currentMonth, previousMonth, rows[] } }` — the newest raw sample drives the
  gauges (incl. `swapUsedBytes` / `swapTotalBytes`); `history[]` is the selected range aggregated into per-minute
  buckets (avg CPU + peak `cpuMaxPct`, avg RAM, avg swap used; `rangeHours`, `bucketSeconds` = 60), and `since=` returns only the buckets from the cursor's minute on. No sample in
  the window → the whole `host` block is omitted, never faked. Rows union node ids seen in either month, missing
  side zeroed; device names resolve at read time from the client records so renames never rewrite history. The SPA
  footnote states the honest scope plainly: **only traffic relayed through this server is counted — direct
  peer-to-peer transfers are not visible here** (client-reported totals over the control channel were explicitly
  rejected as out of scope).
* **Dashboard refresh (SPA).** A **1 h / 4 h / 12 h** selector (default 1 h) picks the range. The minute-bucket history
  is cached in the admin store (`dashboardCache.ts`), so it survives tab switches: the first load of a range is a full
  request, later ones are `since=` deltas (re-sending the still-filling minute), a narrower range is sliced locally and
  only widening past the cached range triggers one more full request. The tab polls every **5 s**, only while it is
  mounted and the document is visible (becoming visible fires an immediate delta); one request in flight at a time.
  Sparklines sit on a time axis over the selected range — minutes the sampler missed show as gaps (a line breaks when
  points are > 2 buckets apart) — and the CPU label's peak comes from `cpuMaxPct`.
* **Swap card (SPA).** The host row's `#dash-swap` card (`<h2>swap</h2>`, plan
  [#8](https://github.com/idchrono/id-network/issues/8)) sits right after `#dash-ram` (memory) and is cloned from it,
  branching on `host.swapTotalBytes`: **> 0** → `used / total` (`formatBytes`) plus a time-axis sparkline of
  `history[].swapUsedBytes` labelled `swap used over the last … — peak …`; **0** → a muted `no swap configured` line
  and no sparkline (stating why there is no number, layout stays stable); **null / omitted** (unknown) → `— / —` like
  the other null gauges, also without a sparkline.
* **Traffic table total row (SPA).** With **2+ device rows**, the per-device traffic table (`#traffic`) gets a
  `<tfoot>` row labelled **`total`** (`tr.dash-total`: bold, heavier top rule; on compact cards the footer is shown as
  one more card with the rule on its top edge). It is summed **client-side** in `DashboardPage.tsx` — exact byte sums
  of tx/rx and exit tx/rx per month (current and previous) over all rows, rendered by the same month cell as the
  device rows (exit sub-line only when an exit counter is non-zero; an all-zero month shows `↑— ↓—`). No API change:
  `GET /api/dashboard` is untouched. With 0 or 1 device the total is omitted.


## Embedded exit node (`EmbeddedExitNode`)

The server **always** joins its own mesh exactly once, in the **exit role** (plan server-embedded-exit-node — there
is no flag or toggle; the removal of the earlier flag-coupled built-in gateway in `f1a6e45` was deliberately reversed;
plan single-server-mesh-identity then made this node the server's ONLY mesh member by absorbing the earlier
self-node). A full [node-agent](../core/node-agent.md) (`MeshNode`) runs inside the `idnet-server` process, registers
as device **`exit-node`** with `Register.Gateway=true`, and makes the server host the mesh's internet exit:
full-tunnel members' non-mesh frames ride client → server public socket → relay → loopback data-link → embedded
node → TUN → MASQUERADE → WAN; return traffic re-enters via conntrack.

- **Identity.** `<data>/exit-node-key.json` (mode 0600 atomic write) holds the exit node's X25519 private key —
  credential material, inside the data dir so backups carry it. The record is ensured through
  `ClientStore.EnsureClient` (first run mints a device record named `exit-node`; an active name-holder forces one
  suffixed retry, and the winning name is persisted). The loader never overwrites a corrupt file; revocation
  recovery re-runs `EnsureClient` with the persisted keypair (same node id and IP).
- **Transport.** Relay-only **tcp data-link over loopback** (`DataTransport.Tcp`) — its endpoint
  must never be direct-targetable, and loopback candidates are already skipped by peers. No new ports: tunneled DNS
  is just ordinary traffic (client-side [DNS modes](../features/system-dns/client-dns-modes.md)). TUN name pattern `idnetE%d` (distinct from a same-host client's `idnet%d`).
- **Mesh listener.** Once registered, a second Kestrel host binds the SAME admin surface to the exit node's overlay
  IP (`WebServer.StartMeshListener`; the loopback host keeps its own bind) — any peer can open the admin UI at
  **`http://<exit-ip>:8787`** ([mesh-access](../guides/mesh-access.md)). An overlay-IP reassignment rebinds it (see
  IP reassignment below); status via [`GET /api/server/mesh`](web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-admin).
- **Host shape + NAT.** `GatewayIface` (`src/IdNet.Server/Net/GatewayIface.cs`) applies the exit variant's address +
  overlay-subnet route only — never a default route or DNS — and `ExitNode.SetupNat()` (idempotent `IDNET`/`IDFWD`
  iptables chains, MASQUERADE over `100.64.0.0/10`) runs after the overlay IP is up. An iptables failure is logged,
  not fatal: exit egress is non-functional but the node stays registered (diagnosable). `ip_forward=1` is persisted
  at install time in `/etc/sysctl.d/90-idnet.conf` (`scripts/install-service-linux.sh server`), so a reboot restores
  forwarding; NAT re-applies at every startup.
- **No DNS.** The node serves no DNS — the mesh's names are resolved client-side (each client answers `*.idnet`
  from its own directory view; plan dns-two-mode-unification removed the server-side resolver, the `Dns`
  capability bit and every `DnsPolicy` push). Exit egress carries :53 like any other tunneled traffic in the
  default `system` mode.
- **Stealth.** The node holds the network PSK; members seal their frames unconditionally while the embedded exit
  itself stays plain on loopback, so the relay path opens/re-seals for the gateway either way (pinned by a test: a
  stealth client reaches the embedded exit over the relay).
- **IP reassignment.** The node watches `MeshNode.OverlayIp` (the client Engine's discipline): a (re)registration
  that assigns a new address re-applies the host shape and re-registers, so the directory stays truthful, and
  raises `OverlayIpChanged` so the web mesh listener rebinds to the new address too
  (best-effort — a failed rebind logs and the loopback UI is unaffected). Restart re-registration gets the previous
  overlay IP back (lease persistence seeds the allocator).
- **Status.** Read-only via [`GET /api/server/mesh`](web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-admin)
  — the merged single-node view (`state`: up/starting/disabled, `overlayIp` while up, `port` while the mesh listener
  is bound, `reason` when disabled). No control surface exists.
- **Never fatal.** Every failure path (no `/dev/net/tun`, refused join, registration timeout, NAT failure) logs an
  `[exit-node]` reason and leaves coordination running.
- **Revocation consequence.** Revoking the `exit-node` device record evicts the live session and the mesh loses BOTH
  the exit (egress) AND mesh admin from inside the network — the UI's mesh listener has no overlay IP to
  bind — until the record is re-added (recovery re-uses the persisted keypair — same node id and IP). The server's
  own loopback admin keeps working throughout.
- **Trust note.** Opening full-tunnel frames is the essence of the exit role: the server now decrypts the network's
  **exit** traffic (and sees DNS queries). Peer-to-peer traffic stays end-to-end — the server holds no peer session
  keys, only its own exit-node identity. [security-and-limitations.md](../core/security-and-limitations.md).

External exit nodes keep working alongside the embedded one — `idnet-client-linux --exit-node` on any host is just
another gateway in the directory (see [node-agent.md](../core/node-agent.md#multiple-exit-nodes--selection)); a
deployment that wants a blind server simply doesn't use the embedded exit for full tunnel (the node still exists).

## Proxies on the mesh IP (SOCKS5 + HTTP, optional)

The server runs two optional forward proxies bound to the embedded exit node's overlay IP — **SOCKS5** (default port
**1080**) and an **HTTP proxy** (`Proxy-Authorization: Basic`, default port **3128**), each with its own enable toggle,
letting mesh peers route internet traffic through the server. Only overlay-space sources are accepted; destinations
are restricted to the public internet (no loopback, RFC1918, overlay, or the server's own addresses). Authentication
is one shared username/password pair for both protocols (RFC 1929 / Basic); the password is stored as PBKDF2-SHA256.
Per-device access control supports an allow-list mode. Configured via `GET/PUT /api/proxy` and the admin UI's **Proxy** tab; persisted in `<data>/proxy.json`.
Details: [socks-proxy.md](socks-proxy.md).

The proxy depends on the **inbound source-IP anti-spoofing** policy (`InboundSourcePolicy`) to ensure the overlay
source IP of every decrypted packet actually belongs to its sender — without it, any member could impersonate another
and pass the device gate. See [security-and-limitations.md](../core/security-and-limitations.md).

## Registry

In-memory, guarded by `_gate`:

```csharp
Dictionary<string /*nodeIdHex*/, Member> _members;
class Member { string NodeIdHex, PubKeyHex, OverlayIp; TcpClient? ControlConn; IPEndPoint? ObservedUdp;
               byte[]? DataToken /*fresh per registration*/; DataLink? DataLink /*bound tcp data-link*/; }
uint _nextIp;   // monotonic counter into 100.64.0.0/16
```

`ObservedUdp` is each member's public UDP endpoint as seen by the server (from `WhoAmI`, or from the source of any frame it relays). It is what peers use to reach that member directly, and where relayed frames are forwarded. Because it is *observed*, it only works if the server sees the member's real egress address: a node whose traffic is source-rewritten before reaching the server (e.g. NAT or port-forwarding in front of its host) gets a poisoned entry, and both direct path and relay fail for that node until it connects through an unrewritten path.

## Overlay IP allocation

Sequential from a counter, **seeded from persisted assignments** at startup:
```csharp
// On construction: seed _nextIp past any existing lease so new clients never collide
foreach (var (_, ip) in assignedIps?.Invoke() ?? [])
    if (TryParseOverlay(ip, out var n) && n > _nextIp) _nextIp = n;

uint n = ++_nextIp;                       // first assignment → 100.64.0.1
return $"100.64.{(n >> 8) & 0xFF}.{n & 0xFF}";
```
A re-registering member (same `nodeIdHex`) keeps its previously assigned IP (`AddMemberLocked` only runs for new ids). Freed IPs are **not** recycled in this MVP — the counter is monotonic.

### Static IP lease persistence

After allocating an IP at registration, the server calls `_persistAssignedIp(nodeIdHex, ip)` (wired to `ClientStore.SetAssignedIp`) so the assignment survives restarts and long disconnections. At startup, `assignedIps` (wired to `ClientStore.GetAssignedIps`) seeds the allocator past existing leases. The persistence lives in `<data>/clients.json` alongside the client records.

## Registration flow

1. Node sends `Register{NodeIdHex, PubKeyHex, Hostname, AuthMac, Network}` over TCP (clients arrive sealed from the first frame; the embedded exit node's loopback link is plain — the server sniffs the first frame and follows the connection's mode).
2. `netId = Network` (a required field of `Register`). The server pins the network: **anything other than `default`** (an empty id included) is refused (`single-network server — re-import a config from the server web ui (network '…' is not hosted)`). Membership resolution:
   - **Recorded client** (a `clientLookup(NodeIdHex)` record exists — wired from `ClientStore.FindByNodeId`): admit only if the record is **not revoked** (`client revoked (c-…)`), the **pubkey matches** (`key mismatch for client c-…`), and the MAC verifies against **the network's PSK** (`VerifyNetworkMac(net.Psk, …)`; the generated config carries exactly that PSK).
   - **Unrecorded**: reject `unknown client for network 'default' — add it via the web ui`.
   Any failure ⇒ a `RegisterRejected{Reason}` is sent and the connection closed (never a silent hang).
3. Create-or-reuse the `Member`, bind its live `ControlConn`.
4. Reply `Registered{AssignedIp, Peers[], …, DataToken}` — a snapshot of everyone *except* the newcomer, plus a fresh 32-byte data-link token (hex) that replaces the previous registration's (see [TCP data-links](#tcp-data-links)).
5. Broadcast `PeerJoined` to all other members so their directories stay fresh.

On TCP disconnect (`HandleControlAsync` finally), the member is removed and `PeerLeft` is broadcast. **Revoke** (web UI) marks the record revoked, evicts the live session the same way (`EvictMember`), and makes the next (re)registration hit step 2's revoked branch — the config stops working.

## Backups (data-dir snapshot, web-UI managed)

`idnet-server` wires a **`BackupService`** (`src/IdNet.Server/Backup/BackupService.cs`) over the data dir. A backup is a
single **tar.gz snapshot** of the whole credential-bearing data dir — `networks.json` (incl. the `default` network's
PSK), `clients.json`, the embedded exit node's key file (`exit-node-key.json`), and the `backups.json`
manifest — **minus the backup directory itself** (so a snapshot never nests its predecessors), **minus the
root-level `security.json`**: the base32 TOTP secret must not ride in downloadable archives (plan
admin-public-exposure-hardening task 02), so restoring any archive brings the web admin up with **2FA OFF** —
re-enroll via the Security tab or clear state with `--web-totp-reset` — and **minus the live SQLite store
`idnet.db`, `idnet.db-wal`, `idnet.db-shm`** (plan sqlite-storage-and-server-dashboard): a hot WAL database cannot be
archived consistently, and logs/traffic-metrics are not credential material, so restoring comes up with **empty logs
and empty traffic/host history** (the current month's counters restart accumulating from zero). It is a **full credential
dump**: restoring it is restoring the entire server's identity, so the download is Bearer-gated and served
`no-store`. The tar is written by the dependency-free **`TarGz`** writer (`src/IdNet.Server/Backup/TarGz.cs`, ustar
records, deterministic member order, no external `tar` binary).

The **web UI is the only control surface** (there is no CLI backup command): configure (enabled / interval in
hours 1–8760 / retention 1–100 / optional target dir), **Create now**, and download/delete archives. Endpoints
(`GET/PATCH /api/backups[/config]`, `POST /api/backups`, `GET/DELETE /api/backups/{fileName}`) — see
[web-api-contract.md](web-api-contract.md). Behavior:

- Settings persist to `<data>/backups.json` before the response; a scheduler loop creates a snapshot every
  `IntervalHours` while enabled (re-reading the config every 60 s while disabled) and prunes to the newest `Keep`.
- The **manifest** (`backups.json`) rows carry `fileName` / `createdAtUtc` / `sizeBytes` / `sha256` and are
  **reconciled against the directory on load** — an archive deleted out-of-band (or a dir restored from an older
  backup) is reflected, not trusted blindly. Archives are newest-first in the listing.
- A write in progress goes to `<name>.part` (never looks like a finished archive) and is renamed into place on
  success; `running` in the config response is true while a snapshot is in flight (the UI keeps its button off).
- The `Completed` event (result + optional error) drives the web UI's SSE toast; the UI refetches
  `GET /api/backups` after.

**Restore is a deploy-side operation, not a server API**: `scripts/deploy-server.sh <host> --restore FILE`
uploads the archive over ssh stdin — stop the unit, **safety-copy** the data dir to `/var/lib/idnet.pre-restore-<stamp>`,
extract the archive into it, fix ownership (the service user from the installed unit), start. Restoring an *older*
backup is supported (it is just a newer copy of an older state). See [deploy-run.md](../guides/deploy-run.md).


## UDP loop: whoami + relay

```csharp
switch (env.Type) {
  case WhoAmI:   reply WhoAmIResp(EncodeEndpoint(remote)); RecordObserved(srcId, remote); break;
  default:       // any peer-directed frame → record sender, then forward verbatim to dstId's endpoint
                 if (dstId.Length == 16) { RecordObserved(env.SrcId, remote); RelayTo(dstId, datagram); }
}
```

`RelayTo` looks up `FindByNodeId(dstId)` and hands the original datagram to `Deliver(target, datagram)`: the target's [data-link](#tcp-data-links) when one is bound (non-blocking enqueue), else `_udp.Send(datagram, target.ObservedUdp)`. If the destination has neither, the frame is dropped (it will be re-sent once endpoints propagate). Because relay also reveals the sender's address, `RecordObserved` runs on every relayed frame too.

### Endpoint propagation
When a member's observed UDP endpoint becomes newly known or changes, `RecordObserved` **re-broadcasts** its directory entry as `PeerJoined`. That is how peers learn reachable addresses and can switch from relay to direct — no extra message type needed. When the endpoint changed from a previously KNOWN one (not a first observation), it additionally fans out exactly ONE `PunchHint{FromNodeIdHex, Endpoints=[observed]}` to the network's members with live control connections — never self-directed; the in-lock "changed" comparison is the dedupe, so steady-state WhoAmI probes stay silent. Clients append the hint's endpoints and opportunistically re-handshake, which un-sticks peers blackholing a stale candidate after a member restarts (plan stale-endpoint-handshake-deadlock).

### Stealth (the shared PSK)
Stealth is ALWAYS ON in current builds: every client seals its control TCP and UDP datagrams (see [PROTOCOL.md](../core/PROTOCOL.md)) — there is no per-client switch. The server keeps dual-mode acceptance only because the embedded exit node talks plain over loopback: `TryParseAnyNetwork` tries the plain magic first, then the hosted network's `StealthBox`, on an incoming datagram (a sealed envelope carries no network id), and the control listener sniffs the first body byte (`{` = plain JSON). An AEAD open under the wrong key is cryptographically negligible, and there is exactly one box (keyed from the shared network PSK), so the cost is O(1) per datagram. This is why stealth is a property of the shared PSK, not of individual clients: every client of the network shares its PSK, so a peer can open another peer's sealed datagram. Minted configs carry no `stealth` field (an unknown key in a request body or config is ignored), and startup logs `stealth    : clients seal control + UDP unconditionally; plain (unsealed) mode is the embedded exit node's loopback link`.

## TCP data-links

Plan tcp-data-transport: a node running the **tcp** transport carries all its data-plane frames over a second TCP connection to the control port instead of UDP; the server relays them exactly like UDP datagrams. Wire format and refusal rules: [PROTOCOL.md](../core/PROTOCOL.md#tcp-data-link-optional-data-plane-transport); client side: [node-agent.md](../core/node-agent.md#data-plane-transport-udp--tcp-data-link).

- **Capability.** `OnRegister` mints `Member.DataToken` (32 random bytes) on every registration and sends it lowercase-hex in `Registered.DataToken`. The token is a required field of `Registered`; a node on the tcp transport always gets one.
- **Accept** (`AcceptDataLinkAsync`). A `DataLinkHello` is honoured only as the FIRST frame of a connection (after any other frame → close). The node is looked up by its id in the (single) member store and the token compared with `CryptographicOperations.FixedTimeEquals` against the current registration's; unknown node / mismatch / non-hex → diag `data-link: … refused — …` and close (no reply). Success → `DataLinkAccepted` written through the connection's mode-aware stream (sealed when the hello was), then the connection leaves the control loop.
- **Bind** (`DataLinkLoopAsync`). The link replaces (and closes) any previous link of that member and clears `ObservedUdp`; when an endpoint was known, `PeerJoined` is re-broadcast so peers drop the stale UDP address. The member's `DataLink` object owns a bounded `Channel` (1024 frames, `DropOldest`) and a single writer task (`DataLinkFraming.WriteAsync` on the raw socket) — enqueue never blocks, so a stalled consumer only loses its OWN oldest frames and never stalls relay to other members.
- **Read loop.** Raw `DataLinkFraming.ReadAsync` frames; each refreshes `LastSeenUtc`; `TryParseAnyNetwork` (plain or any network's stealth box); a `srcId` other than the bound node → dropped (anti-spoof); `WhoAmI` ignored; everything else → `RelayTo` + `AccountExitTraffic` (+ the additive `TrafficLedger.Tap` byte counter — see [Dashboard](#dashboard-traffic--host-metrics)), i.e. the UDP default branch incl. the same-network check. EOF / protocol error / reset → unbind (only if still the current link).
- **Teardown.** `RemoveMember` (leave, presence reap, revoke/eviction) and `DisposeAsync` close the member's link.
- **Visibility.** The per-minute stats diag gains `data-link: rx=… relayed=… dropped=…` (dropped also counts queue overflow); `MemberSnapshot.Transport` and the web API's `DeviceStatus.Transport` read `tcp` while a link is bound, else `udp` — the admin UI shows a `tcp` badge ([web-api-contract.md](web-api-contract.md#get-apiclients--configured-clients-iclientadmingetclients--live-presence)).
- **Load.** Every tcp node's traffic, exit traffic included, transits the server, with one extra TCP connection per tcp node — size VPS bandwidth/CPU accordingly ([deploy-run.md](../guides/deploy-run.md#tcp-data-plane-transport)).

## Hole-punch signaling (`OnPunchRequest`)
A node sends `PunchRequest{ToNodeIdHex}`; the server forwards a `PunchHint` (carrying the requester's observed endpoints) to the target's control connection, so both sides can attempt simultaneous direct UDP toward each other. This is best-effort signaling only — there is no full ICE/port-prediction state machine yet ([security-and-limitations.md](../core/security-and-limitations.md)). `RecordObserved`'s endpoint-change fan-out (see Endpoint propagation) is a second, automatic producer of the same hint type; no client ever sends `PunchRequest`.

## Concurrency & robustness notes
- Registry mutations take `_gate`; broadcasts (`SafeSendAsync`) swallow per-peer send failures (a vanished peer is cleaned up by its own read loop).
- The server holds no peer session keys — relayed bytes between members are opaque ciphertext. Its embedded exit node holds its OWN identity and necessarily opens the network's exit traffic (see [security-and-limitations.md](../core/security-and-limitations.md)).
- **Single instance; the member directory is in-memory**: the hosted network's PSK persists in
  `networks.json` across restarts (and is covered by [backups](#backups-data-dir-snapshot-web-ui-managed)),
  but the live member directory, leases and punch hints do not — a restart forces all nodes to re-register and
  re-handshake.

## Presence notifications (`PresenceChanged`)

The server raises `event Action<MeshPresence>` on genuine membership transitions: `Joined=true` when a member is **first admitted** (not on reconnects), `false` when its control connection drops (`RemoveMember`). A `MeshPresence(NodeIdHex, Name, OverlayIp, Joined)` carries the member's **device name** as `Name`. `idnet-server` subscribes and prints `[mesh] + <name> joined (<ip>)` / `[mesh] - <name> left`, falling back to a short node id when no name is known. This is separate from directory/endpoint broadcasts: `RecordObserved` rebroadcasts `PeerJoined` purely to propagate addresses, which does **not** fire this event — so each join is announced exactly once.

## Device naming & the initial roster

A member's display name is its **device name** — the `name` from its web-UI config (sent in `Register.Hostname`) — stored on the server's `Member` and carried in every directory entry (`PeerEntry.Hostname`). It becomes the DNS label `<name>.default.idnet` (normalized, collisions suffixed with a short node id). When a node registers, the `Registered.Peers` snapshot lists all already-connected members (with names + overlay IPs), so a joining client can show the full current roster.

