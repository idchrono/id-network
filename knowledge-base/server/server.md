---
type: Component
title: Coordination server (CoordinationServer)
description: 'VPS coordination server: registry, IP allocation, registration, UDP + TCP data-link relay, web admin UI (Overview · Logs · Access · Maintenance), the embedded mesh node as the mesh''s built-in internet exit (always-claimed gateway role, effective on approval), SQLite logging/metrics, data-dir backups and its own self-update from GitHub Releases (it hosts no client downloads).'
tags: [server, coordination, registry, backups, mesh-node]
status: stable
generated: { by: agent/96-qwen4-35b-a3b, at: 2026-12-31T22:30:21+00:00 }
---

# Coordination server (`CoordinationServer`)

Runs on the VPS. Its jobs: keep the member directory, hand out overlay IPs, learn each node's public UDP endpoint, relay encrypted data-plane frames between members (the data plane is relay-first — the only bypass is the [LAN-direct lane](../core/PROTOCOL.md#lan-direct-data-plane): same-subnet members exchanging bare frames on their shared LAN, which this server never sees), and (via the host) run the web admin UI. It also runs ONE **embedded mesh node** (device `server`) — the admin UI's overlay host and the mesh's **built-in internet exit**: it advertises the gateway claim on every registration and forwards + MASQUERADEs full-tunnel members' traffic out this host, while the effective role stays `claim && approval` — the operator approves the `server` device record in Devices, and until then the node is a plain member. External `idnet-client-linux --exit-node` hosts remain supported exits alongside it. DNS is none of the server's business — each client resolves the `idnet.` zone itself ([client DNS modes](../features/system-dns/client-dns-modes.md)). Source: `src/IdNet.Core/Coordination/CoordinationServer.cs` — a façade over the collaborators `ServerContext` / `RegistryGate` / `UdpRelay` / `DataLinkServer` / `ControlConnectionHandler` (see [Structure](#structure)) — driven by the **`idnet-server`** binary (`src/IdNet.Server/Program.cs`).

> **Single network (current):** the server hosts **exactly one** network — the implicit `default` (`100.64.0.0/16` over IPv4 plus a random UULA /48 over IPv6; `<data>/networks.json` holds its id / name / subnet / ipv6Subnet). Network create/rename/delete are gone (`INetworkAdmin` deleted; `/api/networks*` answer 404/405), client routes are flat (`/api/clients`, [web-api-contract.md](web-api-contract.md)), and a `Register` naming anything but `default` is refused silently (log: `single-network server — network '…' is not hosted`). A `networks.json` in any other shape — e.g. one from before per-client keys that still carries the removed network-secret field, or extra created rows — loads and is **rewritten at boot** to the current single row, so no old secret stays on disk; a corrupt file is a startup error and is never overwritten. The /48 is the ONE field read back rather than rewritten: a persisted value wins forever (re-minting would move every device's v6 address across a restart), a file without it gets a fresh random one minted at boot, and a bad entry fails fast at startup like the v4 CIDR's. Everything below describes this one network's shape.

> **Clients** are managed through the web UI (`--web-port`) and stored in `<data>/clients.json` (`ClientStore`, `Registry.cs` `IClientAdmin`): each record is a server-minted node key (fingerprint `nodeIdHex` + `pubKeyHex`, no secrets in the file). Every connection starts with a **Noise IK handshake** that proves the client's node key to the **server static key** (`<data>/server-key.json`, `ServerKeyStore`: minted on first boot with mode 0600, loaded on later boots, a corrupt file is a startup error — never silently re-minted, which would invalidate every config; its public half is logged at startup as `server key : <hex>` and stamped into every minted config as `serverPubHex`). Registration admits a recorded node only if the record exists, is not revoked, its pubkey is the proven key, and the handshake's timestamp is newer than the last accepted one or an unseen stamp inside its 5-minute past window (an already-accepted stamp is a replay); anything else closes the connection silently. There is no shared secret — each client's control, UDP and data-link traffic is sealed under its own session keys ([PROTOCOL.md](../core/PROTOCOL.md#session-layer-client--server)). **Every** join requires a record: an unrecorded keypair is refused. See [wire-protocol.md](../core/wire-protocol.md) and [web-api-contract.md](web-api-contract.md).

## Structure

`CoordinationServer.cs` is the façade: the ctor wiring, the public surface (the registry events, the bound ports, the management plane — `EvictMember` / `UpdateGatewayApproval` / the traffic reads — and the internal test seams `IgnoreRekeys` / `RekeyGrace` / `MemberSendGate` / `DataLinkQueuedBytes` / `AccountExitTraffic` / `UdpDroppedCount` / `RekeyCount` / `Flood`), startup (`Start`), the TCP accept loop, the presence reaper, the departure orchestrator (`RemoveMember`), the log sinks and the source-scan-pinned pieces (the `GetTimestamp()`/`GetElapsedTime()` clock reads, the two timeout declarations, no direct `DateTime.UtcNow` read — a source-scan test pins the file). The state and the loops live in collaborators that reference **only** the shared context plus their ctor collaborators/seams — never back to the façade:

| file | owns |
|---|---|
| `ServerContext.cs` | the shared state — the `Net` registry + the ONE `Gate` lock (the former `_gate`), the UDP-session views (`UdpByEndpoint` / `ActiveUdp`), the replay table (`LastHandshakeTs`), the relay/link counters, the exit-traffic ledger + its `ExitTrafficGate`, the flood guard, the clock, the host-wired lookups and the event-raise seams — plus `Touch` (the liveness stamps) and `RaiseRegistryPresence` |
| `RegistryGate.cs` | the `Gate`-guarded registry mutations: the first-join entry creation (address: persisted → lease → allocator), the directory-name assignment, the lease/allocator pair, the UDP-session view install/close, the preferred-gateway selection and the directory-entry projection |
| `UdpRelay.cs` | the datagram receive loop (`UdpLoopAsync` — WhoAmI answers + the relay branch), the session lookup (`FindUdpSession` + the trial), the relay re-seal (`RelayTo` → `Deliver`, transport-aware: data-link first, then UDP), the observed-endpoint record (`RecordObserved`) and the per-exit byte accounting (`AccountExitTraffic`) |
| `DataLinkServer.cs` | the TCP data-link plane: the `DataLink` send-queue type (bounded, drop-oldest, byte-capped — moved here with the plane that owns it), the hello validation (`AcceptDataLinkAsync`) and the accepted-link read loop (`DataLinkLoopAsync`) |
| `ControlConnectionHandler.cs` | one connection's whole life: the bounded first-frame read, the data-link hello trial, the Noise IK handshake budget, the registration admission (`OnRegister`), the sealed-session frame loop and the in-session rekey (`OnRekeyAsync`) |

## Lifecycle & ports

```csharp
var store     = new NetworkStore(path /*null = in-memory*/);
var network   = store.Snapshot();                   // exactly one hosted network: 'default'
var serverKey = ServerKeyStore.LoadOrMint(serverKeyPath, out var minted); // <data>/server-key.json
var clients   = new ClientStore(clientsPath, serverKey.Public, tcpPort, udpPort); // stamps serverPubHex into minted configs
var replayFloor = ReplayFloorStore.Open(Path.Combine(dataDir, ReplayFloorStore.FileName)); // <data>/replay-floor.json (0600) — the persisted handshake replay table, loaded before the port accepts
var server    = new CoordinationServer(network, serverKey, tcpPort /*0=ephemeral*/, udpPort, clients.FindByNodeId, replayFloor: replayFloor);
server.Start();                 // binds TCP listener + starts accept loop and UDP relay loop
serverNode = EmbeddedServerNode.Launch(...); // always-on embedded mesh node — the server's ONE mesh member:
                                             // the overlay IP the web UI's mesh listener binds, plus the built-in exit (gateway claim always on; effective on approval; NAT for the process lifetime)
// ... server.TcpPort / server.UdpPort expose the actual bound ports ...
using var cts = new CancellationTokenSource(); // ONE token for every stop signal
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); }; // Ctrl+C — SIGINT, SIGQUIT on Unix
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; ServerLog.Info("SIGTERM received — shutting down"); cts.Cancel(); }); // the client's pattern (ClientHost); Windows too, no OS guard
// the wait wakes on cts, then the finally — the same orderly path for all three signals:
await serverNode.DisposeAsync();  // the node leaves the mesh first (clean PeerLeft), then the rest
await server.DisposeAsync();    // cancels loops, stops listeners
ServerLog.Info("stopped.");     // the orderly path completed — the last line before ServerLog.Shutdown()'s drain
```

**Orderly shutdown — every stop signal runs it.** SIGTERM is what `kill <pid>`, `systemctl kill` and container runtimes send. The handler cancels the same CTS as Ctrl+C after logging `SIGTERM received — shutting down`, so **SIGINT, SIGQUIT and SIGTERM all run the one orderly path**: the embedded node leaves the mesh first, then the web hosts, the self-update checker, the security service, the coordination server — flushing the replay floor's dirty stamps on the way out — and the traffic persister's final flush, then the `stopped.` Info line and `ServerLog.Shutdown()`'s drain — exit 0. The registration is the client's cross-platform pattern (`PosixSignalRegistration`, as in `ClientHost`), supported on Windows too (console control events), with no OS guard. The unit's `KillSignal=SIGINT` stays — both signals now take the same path. A shutdown that hangs now hangs on SIGTERM too: the supervisor's stop timeout (`TimeoutStopSec = 10`) and SIGKILL end it exactly as they end a hung SIGINT shutdown.

**Per-client exit-node preference.** A client may send a `select-gateway` control message with its preferred
exit-node's node id (or null to clear); the server stores it on that member (`Member.PreferredGatewayNodeId`) so the
preference survives reconnects and shows in the UI. No reply frame is sent and no DNS follows the selection — each
client resolves names per its own fixed [DNS egress](../features/system-dns/client-dns-modes.md). The server stays stateless
beyond that single field: no per-client routing happens here (the CoordinationServer relays data-plane frames without
inspecting them; the exit role, when approved, runs in the embedded node, not in this relay path). See
[node-agent.md](../core/node-agent.md) for the client side of the switch.

**CLI.** `idnet-server` takes exactly the values that must exist before the process can start:
`--tcp PORT` · `--udp PORT` · `--data DIR` · `--web-port [PORT]` (bare = 8787) · `--log-level LEVEL` (default **warn**) · `--web-totp-reset` · `-h/--help` · `-v/--version`,
plus the `install-service` / `restore` / `uninstall-service` subcommands (`publish-release` was removed: it now answers `unknown command 'publish-release' (clients are added through the web ui, not the CLI)`, exit 2). Every surviving `IDNET_*` env var stays a boot-time hard override over the
persisted setting (installer units depend on them). Gone (unknown first arg → exit 2 + usage): the networks-path flag (the store is always `<data>/networks.json`), the web-bind
flag/env, the public-IP flag, the trust-proxy flag, the flood-guard switch, the downloads enable/dir flags, the built-in TLS deploy pins (`--tls-domain` / `--tls-email` / `--tls-ca-staging`, env `IDNET_TLS_*` — removed with the subsystem), and the admin-token flag (the code resolves env `IDNET_WEB_TOKEN` >
0600 `<data>/web-token` file > generated — argv is never a token source); renamed: `--web` → `--web-port`. **Retired but tolerated:** `--public-url URL` (its value consumed) and the env vars `IDNET_DL`, `IDNET_DL_DIR`, `IDNET_PUBLIC_URL`, `IDNET_DL_PORT` are accepted and ignored with one startup Warn each — "`<name>` is ignored: the server no longer hosts client downloads — clients update from GitHub Releases (remove it from the unit, or re-run install-service --force)" — so an older unit keeps starting instead of crash-looping. `Program.cs` also runs `SelfReplace.CleanupLeftovers(Environment.ProcessPath)` first thing, deleting a `<binary>.new` a crashed [self-update](../features/server-web-ui/server-self-update.md) left behind.
Everything else moved into Web UI settings persisted in `<data>/settings.json` — see below.

- **TCP** (control + [data-links](#tcp-data-links)): `AcceptLoopAsync` accepts a connection per node and hands it to a fire-and-forget `ControlConnectionHandler.HandleControlAsync`; a connection whose first frame is a `data-link` hello becomes that node's data-link instead of a control session (same port, no extra listener).
- **UDP** (data/relay + whoami): one `UdpRelay.UdpLoopAsync`.
Both default to port `7443` in `idnet-server`; open both protocols in the firewall.
- **Loop resilience**: the three fire-and-forget loops — the TCP `AcceptLoopAsync`, the UDP `UdpLoopAsync` and the presence reaper `PresenceReaperAsync` — end only on cancel/dispose (the `MeshNode.UdpReceiveLoopAsync` pattern). A transient fault (a socket error, a throwing host callback, a throwing event subscriber on one member's eviction) earns ONE throttled always-on Warn keyed `loop|accept` / `loop|udp-receive` / `loop|udp-body[|<node-id-8>]` / `loop|reaper[|<node-id-8>]` (the per-key throttle with the suppressed-count fold-in); the accept and UDP-receive loops then back off 100 ms and go on, and the reaper guards each member's eviction individually, so one fault skips that member and the sweep continues. A process-global **`task:`** channel exists: `UnobservedTaskLogging` (`src/IdNet.Core/Logging/UnobservedTaskLogging.cs`) subscribes ONCE at startup — server `Program.cs` (→ `ServerLog`) and client `ClientHost.RunAsync` (→ `AppLog`) — turning every faulted fire-and-forget task into exactly one `task: unobserved task fault — <type>: <message>` Warn before `SetObserved()`, instead of letting it vanish on the finalizer thread.
- **Web admin** (optional, `--web-port [PORT]`, env `IDNET_WEB=1` + `IDNET_WEB_PORT`): Kestrel serving the SPA, REST + SSE and the token/2FA gate. The **bind address is a Web UI setting**: the primary listener binds `127.0.0.1` unless the `webHost` key in `<data>/settings.json` (written by the bind section of the overview **server access** panel, `GET/PUT /api/settings/bind`) names another IP literal; a Kestrel listener cannot rebind, so a saved value applies at the **next start** and the card reports `restartRequired`; a garbage value reads as unset (one Warn, loopback stands). `PUT` validates the address on save: beyond any loopback address and `0.0.0.0` it accepts `::` only where IPv6 is available, and any other address only when an interface of this host carries it and it is not the node's own overlay IP (the mesh listener serves that one) — anything else is a `400` leaving the store untouched. A saved non-loopback address the host can no longer bind at boot does not exit the process: one Error line `web bind: cannot listen on <ip>:<port> (<reason>) — serving the admin ui on 127.0.0.1; fix or clear the bind address on the server access card, then restart`, the primary listener falls back to `127.0.0.1` (banner, `ssh -L` hint and beyond-loopback Warn follow the effective host) and `GET /api/settings/bind` reports `bindError` while the saved value is still that failed address; only a failure of the loopback fallback itself (the port is taken) stays fatal (exit 1). Leaving loopback logs one startup Warn while the UI speaks plain HTTP — put TLS in front (the built-in TLS or a reverse proxy; trust-proxy setting below) — and an Info instead when the built-in TLS serves https. The **built-in TLS** (`tls.enabled` + `tls.certPath`/`tls.keyPath`, restart-applied like `webHost`, the Access page's transport security card, `GET/PUT /api/settings/tls`) makes the primary listener serve https on the same bind and port with the operator's own PEM pair — validated fail-closed at startup (missing/unparseable/expired → one Error naming the class, exit 1, never a plain-http fallback), a daily recheck Warns inside the 14-day expiry window, and the join link/admin origin follow the scheme natively; the mesh listener never takes it (it stays http — its traffic rides the mesh's end-to-end encrypted sessions). The server node's overlay IP is the second listener, and a wildcard primary bind covers it (no second socket — `WebServer.MainCovers`).
- **No public downloads.** The server hosted client artifacts at `/downloads/*` on the web host (an index, `manifest.json`, `/{version}/{file}`) with an admin publish/rollback surface and announced that root to clients as their update source; all of it was removed — the routes, the catalog, `publish-release`, the public update source, the `Registered.Update` announcement and the per-deployment update-signing key. Clients update from the [official update feed](../features/client-updates/official-update-feed.md) (GitHub Releases) only. Every `/downloads/*` path now falls through to the static catch-all and answers `404`, and `/api/downloads/{**rest}` answers `404 "not found"` through an explicit map. The server updates **itself** from the same feed: the Maintenance page's **Server updates** card ([server self-update](../features/server-web-ui/server-self-update.md)).

### Settings persisted by the Web UI (`settings.json`)

`<data>/settings.json` (`SettingsStore`, shared with the desktop clients — one versioned JSON doc, atomic 0600 saves, a corrupt file moved aside to `settings.json.corrupt` rather than bricking boot) carries the settings the Web UI edits; the server's other state keeps its own files (`clients.json`, `security.json`, `backups.json`, `replay-floor.json`, `web-token`). Keys: `logLevel`, plus the additions `webHost` (bind, **restart-applied** — validated on save against this host's addresses and the IPv6 availability, and a boot that cannot bind it falls back to loopback with a `bindError`), `tls.enabled` / `tls.certPath` / `tls.keyPath` (the built-in TLS, **restart-applied** — validated fail-closed at the next start), `publicIpPin`, `trustProxy[]` (all **live**). The retired downloads keys `downloadsEnabled`, `downloadsDir` and `publicDownloadsUrl` (`SettingsStore.RetiredServerKeys`) are `Forget()`-ed at boot, so the next save drops them from the file. Precedence is uniform: **env hard-override > settings > default** — an `IDNET_*` env var set at boot freezes its setting for the process (PUT may still persist; the card names the env source), while a UI write takes effect immediately where the mechanism allows and survives restarts where it doesn't. API: [web-api-contract](web-api-contract.md#get--put-apisettingsbind--admin-bind-address).

**Public address (`publicIpPin`).** `PublicAddress` (`src/IdNet.Server/Net/PublicAddress.cs`) holds the WAN address
stamped into new client configs. It has two sources: the pin (env `IDNET_PUBLIC_IP` > `publicIpPin`), then an IP-echo
probe (`http`) at startup and every ~10 min. Client traffic is never a source:
a client datagram's source address is the client's, not
the server's, so `Program.cs` no longer wires `CoordinationServer`'s optional `endpointObserved` callback. With neither source the
address is unknown (`source: none`) and minted configs fall back to the request's `Host` header. When the first refresh
pass ends that way, `StartRefreshLoop` logs exactly one Warn:
`public address: unknown — set the public IP on the Server access card (or IDNET_PUBLIC_IP); new join links fall back to the address you browse from`.
Later passes stay silent. A server without egress internet needs the pin. API:
[`GET /api/server/address`](web-api-contract.md#get-apiserveraddress--the-auto-detected-wan-address-admin).

### Directory rules

The server works with two dirs: the data dir and the backup dir (`backups.json` `directory`, default
`<data>/backups`). `DirectoryOverlap` (`src/IdNet.Server/Maintenance/DirectoryOverlap.cs`) enforces the one rule
between them:

| Rule | Why |
|---|---|
| The backup dir may not be the data dir or one of its parents. | The archive walk skips the backup dir, so every archive would be empty. |

A backup dir **inside** the data dir stays allowed (the default `<data>/backups` is one). Paths are compared as full
paths with a trailing separator — case-insensitive on Windows, case-sensitive elsewhere; symlinks are not resolved.

- **API.** `PATCH /api/backups/config` answers `400` for a `directory` that breaks the rule. Nothing is saved
  ([contract](web-api-contract.md#patch-apibackupsconfig--save-the-settings)).
- **A value already persisted** (saved before this check) does not stop the boot. `Program.cs` logs one Warn
  `[config] directory overlap: <reason>` (`DirectoryOverlap.Describe(dataDir, backupDir)`), and a path that cannot be
  checked at all logs `[config] directory overlap check skipped: …` instead. Every backup run then fails before it
  writes anything (`POST /api/backups` → `409` `backup dir rejected: <reason>`; a scheduled run logs the failure).

### Server admission hardening (`FloodGuard`)

A token-bucket budget sits in front of the pre-auth surfaces of the coordination ports — every gate answers at the same point where the request would have been processed, and every refusal keeps the silent shape:

| gate | where | default (per source / global) | over budget |
|---|---|---|---|
| new TCP connections | accept loop, before the session object exists | 5/s burst 20 · global 100/s burst 200 | socket closed with **zero bytes written** |
| IK handshakes (m1) | before `ControlSession.Accept` — the m1's DH cost is never paid | 3/s burst 20 | same silent close |
| rekeys | per live session, before the rekey DH work | 2/min burst 4 | silently ignored — the server keeps the session and sends no `rekey-ok`; the client gives up after `RekeyTimeout` (30 s, `rekey-timeout`) and reconnects with a full handshake |
| UDP trial decryptions | datagrams from endpoints with no known session (one token per unmapped-source datagram, before any AEAD open) | 50/s burst 100 · global 1000/s burst 2000 | dropped, never answered |

The five families of always-on log lines about **unauthenticated** connections (`connection from`, no-first-frame, malformed, handshake failed, closed-before-register, refused handshake/rekey) are additionally throttled per source into 1-minute windows with a `(+N suppressed)` fold-in on the next emitted line; authenticated traffic never logs through the throttle. Buckets refill continuously (classic token bucket, monotonic clock); idle source tables evict after 30 minutes and are size-capped.

**Always on** — the old `on|off` switch (and `FloodGuardOptions.Enabled`) are gone; the gate is constructed unconditionally in the `CoordinationServer` ctor and rides on `ServerContext.Flood` — its call sites are the façade's accept loop (new connections), the control handler's handshake/rekey gates and the UDP relay's trial budget. The rates live in `FloodGuardOptions` (constructor seam `CoordinationServer(…, floodGuard:)`); refusal counters (`AcceptRefused`, `HandshakeRefused`, `RekeyRefused`, `UdpTrialGuarded`) sit on the internal `Flood` test seam. Defaults are home-lab-generous — a router reboot reconnecting a whole family must fit; pin exact numbers with soak evidence before shipping tighter ones. Source: `src/IdNet.Core/Coordination/FloodGuard.cs`.

### Public update source (retired)

The server announces no downloads root: the `PublicDownloadsSource` (`--public-url` pin > the stored `publicDownloadsUrl` >
the mesh root `http://{overlayIp}:{web}/downloads/`) in `Registered.Update`, the `update-notify` push and the update-signing
public key in join configs and registrations are all retired. `CoordinationServer`
never sets `Registered.Update` or `Registered.UpdateSignPublicHex` and never sends `update-notify` (the frames stay in
the protocol, receive-only — [wire protocol](../core/wire-protocol.md)), and the startup banner prints no `updates`
or `downloads` line. The retired inputs are tolerated (see the CLI paragraph above). How an existing deployment moves
over — the last publish through the old server, the one-time `install-server.sh --force`, the leftovers to delete —
is in [deploy-run](../guides/deploy-run.md#moving-to-github-only-updates).

## Web UI (generated single-file pages)

The admin SPA (`/`) and the join page are **React 19 + TypeScript + Vite single-file builds** —
sources in `src/IdNet.Server/Web/ui/`, the generated pair committed into `src/IdNet.Server/Web/static/{index,join}.html`
(JS+CSS inlined by `vite-plugin-singlefile`) and embedded flat via `EmbeddedUi`; the dir also carries a static
`favicon.ico` — the flat catch-all serves it at `/favicon.ico` (`image/x-icon` by extension), so browser
tabs show an icon instead of a silent 404 on every open. Every reusable part of them renders through
[`@idnet/ui`](../../packages/ui/README.md) (atoms, forms, status, containers, overlays, shell, the LogConsole family and
the `fmtBytes`/`fmtRate`/`relTime` helpers); `ui/src` keeps pages and page-level composition only, and the root
Storybook (`npm run storybook`) exposes one `ui/<Name>` entry per primitive — 44 titles, every state under both
themes. C# no longer substitutes templates:
the join route serves its bytes verbatim for **any** token — dead links included, the page itself probes
`GET /join/<token>/status` (non-consuming) and renders the reason instead of the old bare 404 (the route
404s only when join links are not wired) — the page reads its token client-side from `location.pathname` (the public downloads index that used to be the
third page was removed). **Rebuild**: `scripts/ui-build.sh` (Node.js 20+; builds BOTH the server and the client UI) — the two `Web/ui`
apps and `packages/ui` are npm workspaces of the root `package.json` (single root `package-lock.json`; the per-app
lockfiles are gone), so the script runs one `npm ci` at the repo root plus `npm run build --workspace
@idnet/server-ui|@idnet/client-ui`; dotnet builds never invoke Node, so commit the regenerated files together with any
`Web/ui` change or binaries keep shipping the old UI. Known quirk: the committed `join.html` carries
stray double-CR bytes — a Linux rebuild shows a 1-line-per-file CR-only diff there; expected, don't "fix".

**Theme.** The token set lives in `packages/ui/src/themes.css` (`@idnet/ui`, the one home shared with the client SPA
): colour tokens (`--bg`, `--panel`, `--panel-2`,
`--line`, `--text`, `--dim`, `--accent(-dim)`, `--warn(-dim)`, `--err(-dim)`, `--on-accent`, `--on-err`, `--tx`,
`--backdrop`, `--shadow`) plus the scheme-independent spacing/type/card metrics (`--s1…--s6`, `--fs-sm…--fs-xl`,
`--r-card`) and the modal/card width token
`--w-card: 480px` (the client value winning over the server's 460). Dark is the default (`:root`); a `@media (prefers-color-scheme: light)` block on
`:root:not([data-theme])` swaps the colour tokens, so the admin SPA follows the OS setting, and a
`data-theme="light"|"dark"` attribute pins any subtree (the local Storybook's theme switch uses it; the apps set
none). Everything the two SPAs shared now lives in `@idnet/ui/ui.css`, and the drifted
pairs are merged into one look there: flat `Badge` (the server's 1 px border is gone), a **frameless** `Table` with `th`/`td` on
spacing tokens and no `th` background (the Devices and Dashboard tables sit inside a `Card page` strip instead),
`.net-head`/`header` on the client token metrics (server `h2` 16 → 15 px, header side padding 18 → 16 px), and the
client toast behaviour for both apps (info hides at 4.2 s, identical repeats fold to `×N`, errors stay until their `×`,
the stack is `aria-live`); the nav strip + compact ☰ menu CSS (unified) and the two `.sparkline` rules
live there too. The entry imports `themes.css` → `ui.css` → `responsive.css` → `style.css` (the LogConsole family brings
its own component-local sheet in through the components), and `style.css` is **page layout only** — there is
no `button.wide` and no `.card .field` twin, and the surviving same-selector rules are the documented host
margins/gaps (`.sparkline`, `.row-actions button`). The width scale next to `--w-card`: `--w-field: 560px` caps a stacked form, and the inline-control clamp pair `--w-control-min: 220px` … `--w-control: 340px` bounds inline selects — together with the admin SPA riding the **layout-grid contract** (kit `RowsGrid`/`GridToolbar`/`ModalFooter`, the shared `td.row-actions` track, `--s1…--s6` as the only spacing rhythm, the raw-px rhythm sweep with an empty allow-list in `src/IdNet.Server/Web/ui/src/__tests__/layout-grid-sweep.test.tsx`; the full contract is written once in [desktop-client](../clients/desktop-client.md)). The join-link QR stays a literal white square in both themes
so phones can scan it. The join page imports `themes.css` from its `.tsx` entry, so its
inline sheet keeps layout with **no palette** and follows the OS into light; it uses only the kit atoms it needs
(`CopyButton`, `MonoBlock`, `Text`) and no app stylesheet.

**Honest states.** The SPA is built to say when it is
lying: SSE is still the cache-invalidation freshness source, but while the stream is down the clients table refetches
on its 30 s tick and marks every status cell **stale** until a refetch lands (never "online" on old data); a failing
dashboard/mesh poll keeps the last numbers under a `stale — <reason>` line (`#dash-stale` / `#mesh-stale`); the Logs follow polls the **committed**
filters and shows a dim "tail paused — retrying…" line after two consecutive poll failures (details in
[file-logging](../features/observability/file-logging.md)). Auth copy tells the truth: a `401` with a stored login
session (2FA) reads "session expired — sign in again", with a bare token "token rejected — enter a valid admin
token", a failed `GET /api/auth/status` re-probes on token sign-in and re-renders the gate with the code field, and
the gate hint names the real credential homes (env `IDNET_WEB_TOKEN` or the generated `web-token` file in the data
dir). Destructive/losing actions warn first: the Access page's 2FA section says disabling 2FA signs out every session including
this one, and closing the "device added" card before the device joined asks — the link is the device's only copy.
Inputs survive refreshes: the Backups form re-seeds only while pristine (a dirty form keeps edits until save or an
explicit **discard**), publishing unlocks the upload section again on success, deleting a release disables its
button in flight, and every non-revoked device row offers **regenerate join link** (`POST /api/clients/{id}/join-link`,
[contract](web-api-contract.md#post-apiclientsclientidjoin-link--re-issue-or-replace-a-join-link-iclientadminrotateclientidentity)):
a never-connected row re-mints silently, a row whose identity was already used asks first — the kit `danger` confirm says the current config
stops working immediately, the session drops and the device stays offline until it imports the new link (name and
overlay IP unchanged) — and only the confirmed request carries `{"replace":true}`; the link card that follows repeats the
replacement in a warn line, and when that card's countdown expires it offers no re-issue — its line reads "expired —
regenerate the join link from the device row" and carries no button, because the bodyless re-issue a replaced device
would earn is refused `409` every time. The server's embedded `server` row offers no such action at all.

**From state to action.** The SPA says
what is wrong and puts the next action beside it. A device row the server has **never** seen (`everConnected == false`
— the record never had a registration persist an overlay IP; offline, not revoked) reads **waiting to
join** — a Badge beside the dot instead of the misleading "offline"; the
wording stays honest and never claims the one-time join link still works. The zero-device clients empty state carries
the **+ add device** button itself (the same `AddDeviceCard` modal as the head button —
the tab's only one, the head button hiding while the empty state
offers it), and the traffic
table's zero-device empty state reads the plain sentence again — a "**+ add your first device**" CTA onto the device list (Overview)
would have pointed at the list right above it. The add-device
card is a real `<form>` — **Enter** submits
exactly like OK. An **expired** "device added" card is no longer a dead end: the countdown line points at a
**regenerate join link** button beside *copy*, which runs the same `POST /api/clients/{id}/join-link` as the row
action and replaces the card with the fresh link (keyed on the new token so the countdown restarts) — on the plain
card only; the expired replacement card carries no button and its line points at the device row's confirmed
replace path. The Backups form
validates interval / keep / directory **inline before the PATCH** (same bounds, operator words — the number inputs'
min/max don't fire outside a `<form>`), a 409 "a backup is already running" from **Create now** keeps the button
disabled (a backup *is* running) until a `running:false` payload lands, and the page intro now **names the restore
command** (`sudo idnet-server restore <archive>.tar.gz` on the host) and the sealed-archive decrypt step. The
2FA section's (Access page) open setup panel carries its own **Generate new QR** (re-mints through the same setup call without
cancelling out), a failed confirm adds a stale-QR hint under the QR beside the server's verbatim line, and a failed
status GET offers **Retry**. (The Maintenance page's downloads section of that era — its update-source copy row —
was removed with the feature.) And a shared `#/logs?…` link now opens the **Logs** tab at boot, filters
restored — the one override of the Overview landing (see [Dashboard](#dashboard-traffic--host-metrics)).

**Device tools and mesh tiles.** The dashboard now
answers the landing-page question without page switches: a **mesh-summary strip** above the host grid — three stacked
kit `StatTile`s — `#dash-devices` (`N online / M total`, from the SSE-fed client store,
revoked excluded exactly like the Devices filter), `#dash-mesh` (the embedded node's state word `up` / `joining` /
`disabled`, the `reason` while disabled — no
overlay-IP detail line; the mesh card, now on this same tab, states the address once — read from `GET /api/server/mesh` on
MeshAccessCard's exact cadence, mount + every 30 s while the tab is mounted; a failed fetch leaves the tile on `…`;
no SSE event exists for node state, so the tile polls)
and `#dash-uptime` (human uptime — "3 d 4 h" / "4 h 12 m" / "7 m" — the `GET /api/auth/status` `uptimeSeconds`
snapshot advanced against the probe's received time, re-rendered by the tab's 5 s tick; `…` until the first answer).
Summary numbers only — the tiles complement the full cards (host gauges, and Mesh access on
this same tab), never duplicate them. The
header's `#ver` renders the server's **build stamp** from the same auth-status probe (the kit `AppHeader` `version`
prop), and the SSE-down connection indicator reads **"live data paused — retrying"** — the warn disc stays, the label
now says what is actually paused (pushed events) while the polling feeds keep working. On the **Devices** tab a
toolbar sits above the table: a **search** box (case-insensitive name or overlay-IP fragment, client-side linear
filter; a no-match search says "no devices match the search", distinct from the zero-device state) and an **online
first** toggle (default on — online → waiting to join → offline, a stable sort so creation order survives inside each
group; toggling off restores plain creation order). Row tools: the overlay IP **is** a kit `CopyButton` — the address itself is
the copy control (kit
`.copy-plain`: dotted underline, 1500 ms "copied" flip; a device with no address stays a plain
"—"), the relative
"last seen" carries the full timestamp as its `title`, a **traffic** action scrolls onto the per-device traffic table —
directly below this device list, so the jump is in-page — and outlines the device's
row (keyed on `nodeIdHex`; the table itself when the device has no traffic row yet), and a
**rename** action opens a kit `Modal` prefilled with the current name — `PATCH /api/clients/{id}` ([contract](web-api-contract.md#patch-apiclientsclientid--rename--gateway-approval-iclientadminrenameclient--setapprovedgateway)); a `204`
closes the card, toasts and refreshes the table from the refetched truth, a 4xx surfaces the server's wording in the
sticky toast and keeps the card open. Revoked devices, kept by the API for audit, no longer vanish without a trace:
a collapsed **`revoked (N)`** `<details>` below the table lists name + revoked badge + last-seen (or added) date,
absent entirely when there are none. The list **pages client-side** (on a phone it was one ~8 500 px column of
cards): the first page is 20 rows, under the table `#clients-page` reads **showing 20 of N** with a **show more**
button that grows it by another page, and the line disappears once nothing is hidden; the slice runs AFTER filter +
sort, so a search narrowing below the page always shows its match. On card widths (`< 840`, the kit's `.wide`
conversion) each card's action buttons sit in a fixed 3-column grid (`#clients td.row-actions`), so every card with
the same action set gets the same height and the buttons keep their slots. The **public join page** helps the visitor too (the public `/downloads/` index it once shared that role with was
removed — install commands live in [`INSTALL.md`](../../INSTALL.md) and the static GitHub Release scripts under
`install/`, [install and update](../features/client-updates/install-service.md#github-release-install-scripts-and-installmd)):
the live join page offers **`INSTALL.md` on GitHub as the not-installed fallback** (`#get-app`, opened in a new tab) —
"Don't have the idnet app on this device yet? Download it". Host-side, the startup banner gained the tunnel line
`(remote access: ssh -L <port>:127.0.0.1:<port> <host>  then open http://127.0.0.1:<port>)` under the `web ui` line while the bind is loopback
(`<host>` is a literal the operator replaces); with a non-loopback bind (the Web UI bind setting) the banner prints the exposure Warn instead, and
`Web/static/favicon.ico` ends the per-page-load silent 404.

**Texts, columns and hierarchy.** The last Server-UX pass
deduped texts and columns and put every fact in one place. **Devices** table re-cut: the columns read name / status /
overlay ip / last seen / version / actions, and the two that earned no column — **exit traffic** and **created** — now
live in an expandable per-row detail line, collapsed by default, toggled by the row's **details** / **hide details**
action (`tr.client-detail`, a full-width cell; local row state, nothing fetched or persisted). The revoke success toast
went past tense (**revoked <name>**). **The per-device traffic table moved off the Dashboard onto Devices** (below the
device list, where the rows read next to the devices they belong to): the tab renders the same store `dashboard` slice,
fires exactly one full `GET /api/dashboard` load per mount while the slice is empty (a `#/logs?…` boot never mounts the
dashboard; a load failure stays silent there — the Dashboard names its poll failures in its own stale line) and hands
the 5 s polling cadence back to the Dashboard whenever the Overview page mounts; its zero-traffic state is the plain sentence
(the old CTA would point at the list right above). The **MeshAccessCard moved the other way, onto the Dashboard**, so
the Overview landing answers "where am I in the mesh" with the full card (its admin URL + copy button), while the
`#dash-mesh` tile keeps only the state word and the disabled reason — the overlay address is stated exactly once, and
the card's own reminder line reads only "full admin on the mesh — sign in with the same token as loopback." (its old internet-exit half is now the dedicated exit line above it). Tab order is now
frequency-of-use: **Dashboard, Devices, Logs, Security, Downloads, Backups** (`TABS`, both forms; the Downloads tab
and its later Maintenance section were removed). **Backups** saves a partial PATCH: the
body carries **only the fields that differ** from the loaded snapshot (the server's partial body keeps the rest), and
an unchanged form toasts **nothing to save** without a round trip; the full credential-dump warning appears **once**
— the tab's intro paragraph owns it, the "create now" and "download" tooltips name only their action.
The sha cells have
one implementation — the kit **`ShaCell`** (`packages/ui/src/components/ShaCell.tsx`: 16-char mono prefix + `copy the full
sha-256`, the whole 64-char hash reaching the clipboard through kit `copyText` and never rendered as text): the
**Backups** table passes `onCopied` so the page toasts **sha-256 copied** only after the write actually landed (without
`onCopied` the button flips its own label to "copied"; the Downloads table and the public index that also used it are
gone). One word per
concept: **`ui/src/glossary.ts`** pins `ADMIN_TOKEN_TERM` — the gate subtitle + placeholder, the 401 gate copy and the
Security page all name the credential the **admin token**; the file's exception list keeps the server's own masked
`admin code` log/banner wording deliberately out of the sweep ([web-admin-public-exposure](../guides/web-admin-public-exposure.md)),
and the Access page's 2FA state word renders on the kit `Badge`. The
"device added" card dropped its "Its private key is no longer shown in this ui" sentence — the card never shows one.

**Phones and tablets.** The admin SPA imports the shared responsive layer `@idnet/ui/responsive.css` in `index.tsx` right
after `ui.css` (the same kit sheet the client uses, kit P0; full description in
[desktop-client → Responsive layout](../clients/desktop-client.md#responsive-layout-phones-tablets-touch)):

- **compact (<600 px)**: the `.tab-bar` strip (one kit `NavBar` renders both forms — `components/NavBar.tsx`
  is a thin wrapper that still exports `TABS`), `<h1>` and the token
  button give way to the same `NavBar`'s compact ☰ form (`menu` + `menuInto` portal into the `<header>`, items = the
  exported `TABS`: **Overview, Logs, Access, Maintenance** (four task-oriented pages — Overview = Dashboard + Devices, Access = two-factor, Maintenance = the Server updates card then backups then the temporary-files card, Logs unchanged — so every capability stays one click away; the old frequency-of-use order within a page is kept); footer = **change token**) in a sticky header; every table
  (clients, backups) renders as cards — `table.rt` + ARIA roles + `td[data-label]`, emitted by the
  kit `Table`/`Td` family (no app file writes those attributes), icon buttons with
  a `.btn-label`, pinned by `src/__tests__/responsive-conventions.test.tsx`;
  the kit `Modal` becomes a full-screen sheet with a sticky `ModalFooter` action bar (its bodies are kit components now, so
  the old "flatten the inner `.card`" rule is gone); toasts go full width.
- **medium (600–1199 px)**: tables stay tables with tighter padding and scroll inside their `.table-wrap`; `main` is a
  `minmax(0, 1fr)` grid track, so a wide table scrolls in its own box instead of widening the page (log lines no
  longer need that box — they wrap at the console edge.)
  `#clients` is the `.rt.wide` case (its `details / traffic / rename / revoke` column clipped at 768 px): cards up
  to <840 px, and 840–1199.98 its actions column pins to the scroller's right edge behind a `var(--shadow)` seam — pinned in
  `src/__tests__/responsive-conventions.test.tsx`, physical check the demo fixture at 601/768/900 px.
- **coarse pointer** (any width): ≥40/44 px tap targets and 16 px form fonts — from the shared layer alone, which also
  covers every `details > summary` (the revoked / older-releases disclosures included) and the plain
  `a[download]` / `a.ghost` anchors (the Backups "download" link); the server's
  id-specific half of that zone (the old `#logs-level` block) was dropped, the select rendering off
  `ui.css`'s element-level rules.
- **wide (≥1200 px)**: unchanged.

`npm run dev:demo` in `Web/ui` serves the admin SPA from fixtures for layout work (deps install once at the repo
root — `npm ci`, the app is an npm workspace; open `http://localhost:5173/`, token
`demo`; `demo/plugin.ts`, loaded only when `demo/dev.mjs` sets `IDNET_UI_DEMO=1`, so builds and tests never include it;
backup archives answer stub payloads; the downloads-source fixture and its `IDNET_UI_DEMO_PINNED` switch left with
the feature, and `IDNET_UI_DEMO_SERVERUPDATE=current|available|error|unavailable|updating` demos the Server
updates card — [control center](../features/server-web-ui/control-center.md)). The two fixtures make the 2FA section (Access page) and
the join page auditable: `/api/security/*` answers the real `SecurityStatus` + TOTP setup/confirm/disable shapes
(the 2FA section walks disabled → pending → enabled → disabled; codes are not checked, setup while enabled mirrors the real
409), and the PUBLIC `GET /join/{token}` (serves the dev join bundle in place of the token URL — the browser keeps
the URL, `join.tsx` reads the token from it and probes `<path>/status`) + `GET /join/{token}/status`
(`{live, reason}` from an in-memory store) work end to end: seeded **`/join/demo-link-live`** (live shell) and
**`/join/demo-link-expired`** (dead-link card), any other token answers `unknown`, and `POST /api/clients` now
returns **201** with the real `…/join/{token}` joinLink format minting a fresh live token.

## Logging

`ServerLog` writes `debug | info | warn | error` lines to a 500-entry ring (the admin Logs tab default view,
`GET /api/logs`) and persists them through the shared `ILogStore` seam into **`<data>/idnet.db`** — a SQLite database
in WAL mode (`SqliteLogStore`, table `logs`; 7-day retention pruned at open and each UTC day rollover; no daily size
cap). The same file also holds `traffic_monthly` and `host_samples` (own store instances per table; see
[Dashboard](#dashboard-traffic--host-metrics)). An open failure there is **never fatal**:
`ServerLog.Initialize` is total — a corrupted
`idnet.db`, root ownership left by a manual `sudo` run, a lock held by a stray process or a full disk while the WAL
is set up leaves the run in the pre-attach posture (no writer, `Store` null, journald + the 500-entry ring only,
which `GET /api/logs` already serves) with exactly one Warn naming the file and the cause, and the run continues;
nothing is repaired or quarantined (the same file holds the two tables above, so the operator decides), and a restart
after the file is fixed re-attaches the store. Info and above still mirror to stdout (journald); debug never leaves
for the journal. Level precedence: `--log-level LEVEL` > env `IDNET_LOG_LEVEL` > `<data>/settings.json` (`"logLevel"`)
> built-in default **`warn`** (the server ships quiet — debug is opt-in; the client binaries keep `debug` via `AppLog.ClientDefaultLevel`); flag/env are hard overrides for the boot, an invalid value exits 2 before the data dir is
touched. The level is **realtime**: `GET/PUT /api/logs/level` moves the switch without a restart and persists via
`SettingsStore` (source shown in the UI), and `POST /api/logs/clean` + `GET /api/logs/archive` cover on-demand pruning
and gzipped exports. Every diag channel — CoordinationServer telemetry (presence evictions, data-link refusals, the
minute `dropped=` stats), public-address detection, the embedded server node's bootstrap — goes to `ServerLog.Debug`
unconditionally, so it is in the database and the Logs tab but never in the journal. There is no separate verbose switch. Details: [logging](../features/observability/file-logging.md),
level switch procedure: [deploy-run](../guides/deploy-run.md#log-level).

## Dashboard (traffic + host metrics)

The admin SPA's **Dashboard** — the host-metrics + mesh-summary + device-traffic slice, together with the device list, folded onto the **Overview** page — which is the **first and default landing
tab** (`TABS[0]`, not persisted; a reload lands here — the one boot-time override is a shared `#/logs?…` link, which
boots the SPA straight on the **Logs** tab with the shared filters restored) — fed by one endpoint, `GET /api/dashboard`
([contract](web-api-contract.md#get-apidashboard--host-gauges--per-device-monthly-traffic)). The
endpoint's `traffic` half renders on the **Devices** tab
(below the device list — see the total-row bullet); the Dashboard keeps the mesh-summary strip, the host cards and the
MeshAccessCard:

* **Traffic accounting.** A `TrafficLedger` tap sits in **both relay paths** of the coordination server
  (`UdpRelay.UdpLoopAsync` after `RelayTo`, `DataLinkServer.DataLinkLoopAsync` same) — allocation-free atomic counters attributing **tx on the
  sender / rx on the receiver for EVERY frame the server relays**, plus an internet-exit subset (`exit_tx`/`exit_rx`)
  attributed exactly like the pre-existing `ExitTraffic` client↔gateway pair accounting (which the ledger never
  replaces — the Devices exit-traffic figure and `GET /api/clients` behave as before; that pair's
  counter update is atomic, see [Per-client sessions](#per-client-sessions-no-shared-key)). Member/gateway classification mirrors registration and
  departure under the registry gate so it can never diverge.
* **Persistence.** `TrafficPersister` drains the ledger deltas every **60 s** (same cadence as the stats loop) and
  UPSERTs them into `traffic_monthly(node_id, month, tx, rx, exit_tx, exit_rx)` in `<data>/idnet.db`; a final flush
  runs at shutdown; failed writes are restored to the ledger for retry. Month keys are `"yyyy-MM"` computed once per
  tick in **server local time** (raw bookkeeping stays UTC elsewhere). Traffic therefore **survives restarts**; the
  rollup table is never pruned.
* **Host metrics.** `HostMetricsSampler` reads whole-host Linux figures — CPU % from `/proc/stat` deltas, RAM and
  swap from ONE `/proc/meminfo` read per sample (RAM `MemTotal − MemAvailable`; swap used `SwapTotal − SwapFree`), load avg from `/proc/loadavg`, disk free/total via `DriveInfo`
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
  **dropped** (its index goes with it) and recreated with the full schema — there is no `ALTER TABLE` / migration path.
  This is acceptable because the table is a disposable rolling 7-day window, not a
  record of anything durable: the first start after the upgrade only loses host history, so the Dashboard sparklines
  start empty and refill. A fresh DB is created with the full schema directly; a current table is left untouched.
* **The endpoint answer**: `GET /api/dashboard?range=1h|4h|12h[&since=…]` →
  `{ generatedAtUtc, host?, traffic: { currentMonth, previousMonth, rows[] } }` — the newest raw sample drives the
  gauges (incl. `swapUsedBytes` / `swapTotalBytes`); `history[]` is the selected range aggregated into per-minute
  buckets (avg CPU + peak `cpuMaxPct`, avg RAM, avg swap used; `rangeHours`, `bucketSeconds` = 60), and `since=` returns only the buckets from the cursor's minute on. No sample in
  the window → the whole `host` block is omitted, never faked. Rows union node ids seen in either month, missing
  side zeroed; device names resolve at read time from the client records so renames never rewrite history. Counted
  is what the server relays — all client↔client and exit traffic EXCEPT LAN-direct transfers, which cross neither
  the relay nor these counters (restored footnote: "direct peer-to-peer transfers are not visible here"; client-reported
  totals over the control channel were explicitly rejected as out of scope).
* **Dashboard refresh (SPA).** A **1 h / 4 h / 12 h** selector (default 1 h) picks the range. The minute-bucket history
  is cached in the admin store (`dashboardCache.ts`), so it survives tab switches: the first load of a range is a full
  request, later ones are `since=` deltas (re-sending the still-filling minute), a narrower range is sliced locally and
  only widening past the cached range triggers one more full request. The tab polls every **5 s**, only while it is
  mounted and the document is visible (becoming visible fires an immediate delta); one request in flight at a time.
  The **Devices** tab reads the same store slice and
  fires exactly **one** full load per mount while it is empty — the traffic rows are month totals, so no polling lives
  there; the 5 s cadence belongs to the Dashboard alone.
  Sparklines sit on a time axis over the selected range — minutes the sampler missed show as gaps (a line breaks when
  points are > 2 buckets apart), and a bucket whose
  **value** is missing plots as a hole the same way: the series passes `null` straight through to the kit `Sparkline`,
  which breaks the polyline at it — a missing bucket is a gap, not a cliff to zero (the peak labels keep
  zero-coalescing; only the plotted series changed) — and the CPU label's peak comes from `cpuMaxPct`. The chart is the kit presentational
  `Sparkline` (adopted —
   the page's hand-rolled `Spark` is gone; its time axis, gap
  break and isolated-point tick are exactly the primitive's) and the host cards are the kit `StatTile` in its `stacked`
  variant (decision 7), the `.dash-card`/`.dash-val` rules retiring with the markup.
* **Swap card (SPA).** The host row's `#dash-swap` card (`<h2>swap</h2>`) sits right after `#dash-ram` (memory) and is cloned from it,
  branching on `host.swapTotalBytes`: **> 0** → `used / total` (`fmtBytes` from `@idnet/ui`) plus a time-axis sparkline of
  `history[].swapUsedBytes` labelled `swap used over the last … — peak …`; **0** → a muted `no swap configured` line
  and no sparkline (stating why there is no number, layout stays stable); **null / omitted** (unknown) → `— / —` like
  the other null gauges, also without a sparkline.
* **Traffic table total row (SPA).** The per-device traffic table (`#traffic`) sits on the **Overview** page below the
  device list (kept together with the list on Overview; the ClientsTable
  **traffic** action now scrolls to it in-page). With **2+ device rows** it gets a
  `<tfoot>` row labelled **`total`** (`tr.dash-total`: bold, heavier top rule; on compact cards the footer is shown as
  one more card with the rule on its top edge). It is summed **client-side** in `DevicesPage.tsx` — exact byte sums
  of tx/rx and exit tx/rx per month (current and previous) over all rows, rendered by the same month cell as the
  device rows (exit sub-line only when an exit counter is non-zero; an all-zero month shows `↑— ↓—`). No API change:
  `GET /api/dashboard` is untouched. With 0 or 1 device the total is omitted.


## Embedded mesh node (`EmbeddedServerNode`)

The server **always** joins its own mesh exactly once, as the mesh's **built-in internet exit** — there is no
flag or toggle. This node is the server's ONLY mesh member
(it absorbed the earlier self-node). A full
[node-agent](../core/node-agent.md) (`MeshNode`) runs inside the `idnet-server` process with
`MeshNode.Options(AdvertiseGateway: true, FullTunnel: false)`, registers as device **`server`**, holds the overlay
address the admin UI's mesh listener binds, and forwards + NATs full-tunnel members' internet traffic out this host.
The gateway *claim* is advertised on every registration; the *effective* role is **claim && approval**
— the operator approves the `server` device record in
Devices, and until then the node is a plain member everywhere (directory entry, clients routing, inbound anti-spoof).
Full-tunnel members send their non-mesh traffic to whichever approved gateway they select; with no gateway approved
or up, they drop it per their leak guard (see
[node-agent.md](../core/node-agent.md#multiple-exit-nodes--selection)). External `idnet-client-linux --exit-node`
hosts remain supported exits alongside the built-in one.

- **Gateway claim & approval.** `AdvertiseGateway: true` is unconditional; `FullTunnel: false` stays — the
  node forwards members' packets, it never routes its own host's traffic through the tunnel. The claim makes the
  directory entry readable as a gateway only after approval: `PATCH /api/clients/{id} {"approvedGateway":true}` (the
  Devices row's **approve gateway** action) flips the live entry and every client's routing table without a
  reconnect ([live flip](web-api-contract.md#patch-apiclientsclientid--rename--gateway-approval-iclientadminrenameclient--setapprovedgateway)).
  A freshly installed or upgraded server logs the "gateway claim without approval" Warn at registration and
  waits for that approval — the role is never auto-approved, so the next start cannot undo an operator's revoke.
- **Exit NAT (`IDNET`/`IDFWD`, v6 twins `IDNET6`/`IDFWD6`).** After the overlay IP is up, the node runs
  [`ExitNode.SetupNat`](../core/node-agent.md#exit-node--full-tunnel): `ip_forward=1` at runtime and idempotent
  `IDNET` (MASQUERADE for `100.64.0.0/10`) / `IDFWD` (FORWARD accept + conntrack return) chains, re-converging on
  every start, plus their ip6tables twins for the UULA `fc00::/7` — but **only on a host with a v6 uplink** (the
  `ip -6 route show default` probe). Success logs one Info line `[server-node] nat on: forwarding + MASQUERADE for 100.64.0.0/10 enabled`.
  The setup is **process-scoped and never gated on approval** — approval gates discovery/routing, not host plumbing
  — and its failure is **non-fatal**: an Error (`[server-node] nat off: <reason> — egress is broken, the node stays
  up`) is recorded as `ServerNodeState.ExitNat`, the node still registers and turns Up, and `exitNat` on
  [`GET /api/server/mesh`](web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-and-exit-admin) surfaces the
  degradation. A host with **no v6 uplink** refuses the v6 half cleanly: the node's NAT seam returns the named reason
  (`ExitNode.V6RefusedReason`), logged as one Warn (`[server-node] <reason>`) while the v4 NAT stands and the node
  stays Up — mesh v6 egress drops, never half-works. On a non-Linux host (the server is Linux-only; the branch exists for tests) the node logs a Warn and
  runs as a plain member with no NAT. Shutdown runs `ExitNode.TeardownNat` once, best-effort and never throwing
  (both families' chains); a crash that leaves the chains re-converges on the next start, and the uninstaller drains them.
- **Forwarding persistence (installer).** `idnet-server install-service` writes its OWN
  `/etc/sysctl.d/90-idnet-server.conf` (`net.ipv4.ip_forward=1`, 0644, idempotent) and applies the runtime value
  best-effort, so forwarding survives a reboot and a service restart. The file is deliberately not the client's
  `/etc/sysctl.d/90-idnet.conf`: the client uninstall removes that one. `uninstall-service` deletes the server
  drop-in, reverts `net.ipv4.ip_forward=0` only when that drop-in existed (its presence is the ownership proof),
  then runs the exit-NAT teardown after `systemctl disable --now`.
- **Identity.** `<data>/server-node-key.json` (mode 0600 atomic write) holds the node's X25519 private key —
  credential material, inside the data dir so backups carry it. The record is ensured through
  `ClientStore.EnsureClient` (first run mints a device record named `server`; an active name-holder forces one
  suffixed self-name `server-<8 hex>` retry, and the winning name is persisted). The loader never overwrites a
  corrupt file; revocation recovery re-runs `EnsureClient` with the persisted keypair (same node id and IP).
  The admin API refuses to revoke this record:
  `DELETE /api/clients/{clientId}` on it answers `409` "the server's embedded node is not a device — it cannot be
  revoked" before `RevokeClient` runs, the same `IsEmbeddedServerNode` guard as the join-link route
  ([contract](web-api-contract.md#delete-apiclientsclientid--revoke-iclientadminrevokeclient)).
  **The device (`exit-node` → `server`) and key file were renamed WITHOUT migration**: an upgraded deployment simply
  ignores a leftover `<data>/exit-node-key.json` (byte-untouched) and registers a fresh identity; the stale
  `exit-node` device record and key file are operator cleanup, not startup work. The optional forwarding drop-in
  from the exit era (`sysctl.d/90-idnet.conf`) is not read by this server — `install-service` owns the server's own
  `90-idnet-server.conf` — and the `IDNET`/`IDFWD` chains an older exit left are simply converged by the setup
  above (flush + refill), not treated as debris the built-in exit must step around.
- **Transport.** **tcp data-link over loopback** (`DataTransport.Tcp`) — its frames ride the link to
  our own server, which relays them like every other member's; no UDP presence on loopback. No new ports: tunneled DNS
  is just ordinary traffic (client-side [DNS egress](../features/system-dns/client-dns-modes.md)). TUN name pattern `idnetE%d` (distinct from a same-host client's `idnet%d`).
- **Mesh listener.** Once registered, a second Kestrel host binds the SAME admin surface to the node's overlay
  IP (`WebServer.StartMeshListener`; the primary host keeps its own bind, and a wildcard primary bind covers this
  endpoint instead of opening a second socket) — any peer can open the admin UI at
  **`http://<server-ip>:8787`** ([mesh-access](../guides/mesh-access.md)); the mesh listener stays plain HTTP even
  when the built-in TLS is enabled (its traffic rides the mesh's end-to-end encrypted sessions — the one exception: a
  wildcard primary bind + TLS lets the primary cover this endpoint with https, `WebServer.MainCovers`); every bind / rebind / stop raises
  `WebServer.MeshListenerChanged` (the mesh downloads-root re-announcement is [retired](#public-update-source-retired)).
  An overlay-IP reassignment rebinds it (see
  IP reassignment below); status via [`GET /api/server/mesh`](web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-and-exit-admin).
- **Host shape + exit NAT.** `ServerNodeIface` (`src/IdNet.Server/Net/ServerNodeIface.cs`) applies the address +
  overlay-subnet route only — never a default route or DNS (`FullTunnel: false`); a dual-stack session carries the
  /128 overlay IPv6 + the network's /48 route through the same call (`NetConfig.ConfigureInterface`'s v6 half, best
  effort). The forwarding half lives one step
  later: the exit NAT above installs `IDNET`/`IDFWD` and the runtime `ip_forward` value; nothing here writes
  persistence (the installer's drop-in does). Both are skipped entirely under a TUN override, so tests never touch
  host routing or iptables.
- **No DNS.** The node serves no DNS — the mesh's names are resolved client-side (each client answers `*.idnet`
  from its own directory view; the server-side resolver, the `Dns`
  capability bit and every `DnsPolicy` push are gone). The exit role adds no DNS service either: foreign lookups ride the
  tunnel as ordinary traffic.
- **Session.** The node dials the server over loopback with the **same** Noise IK handshake as every client (its own
  record, the server public key); there is no plain mode. Its frames ride its own session's link keys, so the relay
  opens a member's frame with the member's session and re-seals it for the node's (pinned by a test: a UDP client
  reaches the embedded node on its data-link through the session relay).
- **IP reassignment.** The node watches `MeshNode.OverlayIp` **and** `MeshNode.OverlayIpv6` (the client Engine's
  discipline): a (re)registration that assigns a new address re-applies the host shape and re-registers, so the
  directory stays truthful, and raises `OverlayIpChanged` so the web mesh listener rebinds to the new address too
  (best-effort — a failed rebind logs and the primary admin UI is unaffected). Restart re-registration gets the previous
  overlay IP back (lease persistence seeds the allocator); the /128 is re-sequenced by the restarted allocator, so the
  watch compares both families and re-applies when either moves.
- **Status.** Read-only via [`GET /api/server/mesh`](web-api-contract.md#get-apiservermesh--the-embedded-nodes-status-and-exit-admin)
  — the merged single-node view (`state`: up/starting/disabled, `overlayIp` while up, `port` while the mesh listener
  is bound, `reason` when disabled, `gateway` = up AND the record approved, `exitNat: {ok, reason?}` once the NAT step
  ran). No control surface exists here; the Devices table's gateway approval is the runtime control of the role.
- **Never fatal.** Every failure path (no `/dev/net/tun`, refused join, registration timeout) logs a
  `[server-node]` reason and leaves coordination running. A refused join or a silent server is not
  terminal: the node retries the join
  on the client supervisor's backoff ladder (`MeshNode.ReconnectBackoff` — 1 s doubling to 30 s) until
  it succeeds or the server stops, every attempt a fresh `MeshNode` on the same TUN. Between attempts
  the status surface reads disabled carrying the LAST failure's reason (no new fields on
  `GET /api/server/mesh`), `Startup` has already settled, and a late success binds the mesh listener
  through the same `OverlayIpChanged` rebind hook a reassignment rides. The missing-tun failure stays
  terminal — no registration attempt is ever made.
- **Revocation consequence.** Revoking the `server` device record evicts the live session and the mesh loses mesh
  admin from inside the network — the UI's mesh listener has no overlay IP to
  bind — until the record is re-added (recovery re-uses the persisted keypair — same node id and IP). The server's
  own admin UI keeps working throughout. Revoking only the **gateway approval** is the narrower control: the node
  keeps its record, overlay address and mesh listener, and only the exit role goes inert.
- **Trust — the built-in exit.** With the `server` record approved the server is a decryption point again:
  traffic a full-tunnel member sends to the exit opens at this host and leaves through its interface, exactly like an
  external gateway. It still holds no peer session keys, so ordinary member-to-member traffic stays end-to-end; only
  what a member sends to the exit is readable here. An operator who wants coordination-only revokes the gateway
  approval in Devices — the role goes inert immediately while forwarding/NAT stays installed
  ([security-and-limitations.md](../core/security-and-limitations.md#exit-traffic-trust-the-built-in-exit-and-external-exit-nodes)).

## Registry

In-memory, guarded by the registry gate — `ServerContext.Gate` (the former `_gate`), mutations riding `RegistryGate`:

```csharp
Dictionary<string /*nodeIdHex*/, Member> Net.Members;   // on ServerContext.Net
class Member { string NodeIdHex, PubKeyHex, OverlayIp; TcpClient? ControlConn; IPEndPoint? ObservedUdp;
               byte[]? DataToken /*fresh per registration*/; DataLink? DataLink /*bound tcp data-link*/;
               bool GatewayClaimed /*verbatim registration claim*/, ApprovedGateway /*record half*/;
               bool IsGateway => GatewayClaimed && ApprovedGateway; /*the effective role everything reads*/ }
uint Net.NextHost;   // monotonic counter into 100.64.0.0/16
```

`ObservedUdp` is each member's public UDP endpoint as seen by the server (from `WhoAmI`, or from the source of any frame it relays — only frames that open under the member's CURRENT session count). It is where relayed frames for that member are forwarded (unless a data-link is bound) and what the dashboard shows; peers never learn it — the directory carries no addresses. `UdpRelay.RecordObserved` only updates the field: nothing is re-broadcast. Observation happens strictly **after authentication**: `UdpRelay.UdpLoopAsync` reports a remote source only once its datagram has opened under a live session and passed the src-id anti-spoof gate — garbage, probes and any traffic from an unregistered host are never observed at all, and an attacker who knows node ids can no longer shove a member's relay target around with unauthenticated packets from spoofed sources. The field never feeds the server's own public address: client traffic is not an address source (see [Public address](#settings-persisted-by-the-web-ui-settingsjson)). Because it is *observed*, it follows a restarted member's new port on its first `WhoAmI` or relayed frame — and it only works if the server's reply to that source reaches the member: a node whose traffic is source-rewritten in a way that does not route back (e.g. an asymmetric port-forward in front of its host) gets a useless entry, and relay to it fails until it connects through a symmetric path. The field moves only on datagrams sealed under the member's own session keys, so knowing a node id is not enough to redirect it (see [security-and-limitations.md](../core/security-and-limitations.md#relay-target-is-bound-to-the-session)).

## Overlay IP allocation

Sequential from a counter, **seeded from persisted assignments** at startup:
```csharp
// On construction: seed NextHost past any existing lease so new clients never collide
foreach (var (_, ip) in assignedIps?.Invoke() ?? [])
    if (TryParseOverlay(ip, out var n) && n > NextHost) NextHost = n;

uint n = ++NextHost;                     // first assignment → 100.64.0.1
return $"100.64.{(n >> 8) & 0xFF}.{n & 0xFF}";
```
A re-registering member (same `nodeIdHex`) keeps its previously assigned IP (`RegistryGate.AddMemberLocked` only runs for new ids). Freed IPs are **not** recycled in this MVP — the counter is monotonic.

**The v6 half is allocated beside it** (`AllocateV6`, the twin of `AllocateIp`): a /128 from the network's random UULA
/48, sequential in the subnet's low-order 32 bits (the first joiner gets base+1, exhaustion throws), on its own counter
`NextV6Host`. Every member gets one — a reused or persisted v4 assignment carries no v6 half yet, so the /128 is
allocated (or lease-reused) at that registration. The short lease that survives a quick reconnect carries **both**
halves (`(Ip, IpV6, Ts)`), and the /48 itself is minted once and persisted in `networks.json` (`ipv6Subnet` — the one
read-back field, the `server-key.json` pattern; a pre-dual-stack file gets a fresh random /48 written at boot), so it
never moves across a restart. Addresses are therefore **not portable across servers** — the same as v4 today
([overlay addressing](../core/architecture.md#overlay-addressing)).

### Static IP lease persistence

The assigned IP is written back through `ServerContext.PersistAssignedIp` (wired to `ClientStore.SetAssignedIp`) so the assignment survives restarts and long disconnections — but only when it actually **changed**, after the member is bound, and **outside the registry lock**. `RegistryGate.AddMemberLocked` reports through its `out bool persist` whether the new member's address differs from the record's persisted one; `ControlConnectionHandler.OnRegister` carries that out of the `Gate` bind hold and invokes the write once the hold is released — synchronously for this registration, so a stalled disk delays only this join's m2, never the relay or any other join (every relayed frame, device-list read and registration takes the registry gate). A reconnect reusing its address writes nothing, and `SetAssignedIp` is itself a no-op when the stored address already equals `ip`, so the whole `clients.json` is never rewritten for a join that changed nothing. A failed write is caught and logged as ONE throttled Warn — key `persist|assigned-ip`, `registration: node=<id8> overlay IP <ip> not persisted (<exception>: <message>) — kept in memory, retried at the next join` — while the registration proceeds: the address stays leased in memory, the member keeps its bound connection, and the next join retries the write. `ClientStore.PersistCount` (internal test seam) counts completed `clients.json` writes and proves the no-op. At startup, `assignedIps` (wired to `ClientStore.GetAssignedIps`) seeds the allocator past existing leases. The persistence lives in `<data>/clients.json` alongside the client records.

## Registration flow

1. `ControlConnectionHandler.HandleControlAsync` reads the connection's first `[4-byte len][body]` (1..65535 bytes, bounded by the 30 s first-frame timeout — `no first frame within 30s — closing`). A body that opens as a sealed `data-link` hello under some active session's link key becomes a [data-link](#tcp-data-links); anything else must be the session handshake's **m1** (`ControlSession.Accept` with the server key). An m1 that does not authenticate (wrong server key, garbage, plain JSON) → Info `handshake failed (…) — closing silently`.
2. `ControlConnectionHandler.OnRegister` checks, in order: the m1 payload is a `Register` whose `NodeIdHex` / `PubKeyHex` name the proven key; `Network` = `default`; a record exists for fingerprint(key) (`clientLookup`, wired from `ClientStore.FindByNodeId`), is **not revoked** and stores that pubkey; the m1's TAI64N passes the future-skew bound — not more than `Tai64N.MaxFutureSkew` = 5 min ahead of the server clock (checked FIRST so a far-future stamp can never reach the floor) — and is newer than the last accepted for that node — or an **unseen** stamp strictly inside its 5-minute past window, an admitted in-window stamp never rewinding the floor; any stamp already accepted for that node is a replay (`ServerContext.LastHandshakeTs`: one `Tai64NReplayFloor` per node — the floor plus up to 64 accepted in-window stamps — checked and advanced under the registry gate, shared with rekey, and persisted through `ReplayFloorStore` — see [Handshake replay floor persistence](#handshake-replay-floor-persistence-replay-floorjson)). A pre-auth m1 whose payload is not a decodable `register` (including one whose `"t"` is not the first property) is refused silently as `m1 payload is not a register frame`. Any failure ⇒ `incoming.Abort()`: the socket closes **without a byte written**, the server logs Info `tcp: <remote> node=<id8> refused silently — <reason>` (`unknown client key — add it via the web ui`, `client revoked (c-…)`, `key mismatch for client c-…`, `handshake timestamp too far in the future (client clock more than 5 min ahead)`, `replayed or stale handshake …`, `single-network server — network '…' is not hosted`, `register names another identity than the handshake key`) and raises `RegistrationRefused`. No refusal message exists (`rejected` / `RegisterRejected` are deleted).
3. Create-or-reuse the `Member`, bind its live `ControlConn`, close any older live connection of that node and retire its session (its UDP/link keys stop opening immediately).
4. Derive the session keys and install the member's UDP/link session **before** m2 goes out (a `WhoAmI` sent the instant the client reads m2 must open), then answer **m2** carrying `Registered{AssignedIp, Peers[], …, DataToken}` — a snapshot of everyone *except* the newcomer, plus a fresh 32-byte data-link token (hex) that replaces the previous registration's (see [TCP data-links](#tcp-data-links)). The member's send gate is held from inside the lock until m2 is written, so broadcasts queue behind it. **Gate discipline:** every `SendGate` hold acquires *inside* the `try`, records the hold in a local flag, and the `finally` releases **only** a gate that flag says this call actually took — so a cancelled or faulting acquisition surfaces as itself and can never leave the `finally` releasing a gate it never held (a stray `Release` on a free gate throws `SemaphoreFullException`; releasing a gate another sender holds admits a second writer into the same length-prefixed control stream). That shape covers registration (when the in-lock `Wait(0)` finds the gate busy, the `WaitAsync` moves inside the try around the m2 write), `ControlConnectionHandler.OnRekeyAsync` (the `rekey-ok` write + tcp send-key switch) and its `SendOnGateAsync` (the replies and pongs that would otherwise interleave frames). Normal-path ordering is unchanged.
   **Gateway role = claim && approval (migration (a)):** the registration's `gateway: true` claim is stored verbatim on the member (`GatewayClaimed`), but the effective role — what `PeerEntry.Gateway`, the traffic accounting, the directory and the `exit` badge show — additionally requires the device record's **`ApprovedGateway`** flag, captured in the same validation lock as the record check. An unapproved claim logs one Warn (`gateway claim without approval — role stays plain member until approved in the web ui`) and otherwise registers as a plain member; m2 echoes the verdict as `Registered.GatewayApproved` (only when the registration claimed: true = effective, false = awaiting approval; absent = no claim — an old client ignores it, an old server never sends it).
5. Broadcast `PeerJoined` to all other members so their directories stay fresh.

Afterwards the control loop reads sealed frames from the session (a bad tag / seq gap closes the connection) and answers `rekey-init` (`ControlConnectionHandler.OnRekeyAsync`): the m1 must authenticate, prove the session's own key, belong to the member's current session and carry a stamp that first passes the future-skew bound (a stamp more than 5 min ahead is refused `rekey refused — rekey timestamp too far in the future (client clock more than 5 min ahead); closing` **without installing or storing anything**, so the replay floor stays unpoisoned and the next honest rekey succeeds; the connection itself still closes, as every refused rekey does) and is then newer than the last accepted one — or an unseen stamp strictly inside its 5-minute past window, never rewinding the floor; an already-accepted stamp is a replay and is refused (same replay table); it then installs the new UDP/link receive keys (the old ones open for `RekeyGrace` = 10 s), arms the new tcp receive key, writes `rekey-ok` and switches the tcp send key in one gate hold, and switches the UDP/link send keys when the client's first frame under the new tcp key arrives. A refused rekey is logged (`rekey refused — …; closing`) and closes the connection ([PROTOCOL.md](../core/PROTOCOL.md#rekey-rekey-init--rekey-ok)).

On TCP disconnect (`ControlConnectionHandler.HandleControlAsync` finally), the member is removed, its session closed and `PeerLeft` is broadcast. **Revoke** (web UI) marks the record revoked, evicts the live session the same way (`EvictMember`), and makes the next handshake hit step 2's revoked branch — dropped silently; the client shows "the server did not accept the connection — the device may be revoked, or the config is outdated / the server key changed; import a new config".

**Gateway approval flips live**: `ClientStore.ClientGatewayApprovalChanged` (fired by the store after the record persists) is wired in `Program.cs` exactly like `ClientRevoked` to `CoordinationServer.UpdateGatewayApproval(nodeIdHex, approved)` — it flips the live member's approval half, mirrors the role into the traffic ledger and re-broadcasts the member's directory entry (`PeerJoined`) + `GatewayPresenceChanged`, so approve/de-approve takes effect on a running session without a reconnect (no-op `false` when the member is not live).

### Handshake replay floor persistence (`replay-floor.json`)

The replay table of step 2 persists through **`ReplayFloorStore`** (`src/IdNet.Core/Coordination/ReplayFloorStore.cs`) — one JSON document at `<data>/replay-floor.json`, shape `{ "<nodeIdHex>": { "floor": "<tai64n-hex>", "seen": ["<tai64n-hex>", …] } }`, written through `ServiceFiles.WriteSecretFile` (0600, atomic tmp+move — the `ServerKeyStore`/`ClientStore` pattern). `Program.cs` opens it **before** constructing the `CoordinationServer`, and the constructor seeds the loaded tables into `ServerContext.LastHandshakeTs` before the control port accepts, so a restart does not reopen the replay window.

- **Flush.** Both admission points (registration and rekey) mark the node dirty (`MarkDirty`); a background loop writes the dirty marks every `ReplayFlushInterval` (default 30 s — `ReplayFloorStore.DefaultFlushInterval`, a test seam) and the clean shutdown (`DisposeAsync`) flushes once more — awaiting the throttle loop first, so the shutdown snapshot is the last word on disk and no older tick's write can land after it. Admissions still in flight between that final flush and the member closes mark dirty too late: they ride the crash-window residual (see the replay residual in [security-and-limitations.md](../core/security-and-limitations.md#residual-risks-of-the-session-layer)) exactly like an un-flushed tick. Each pass serializes the **whole** live document under the registry gate (the tables are not thread-safe) and writes it **outside** the gate, so a slow disk stalls neither admission nor relay. The file is always written FROM the live tables, never merged with an older document.
- **Pruned on save.** Stamps at or older than `floor − window` are dropped (the window rule refuses them anyway) and the floor is always kept, so the document stays inside the 64-stamps-per-node cap.
- **A failed write keeps the snapshot owed** — memory stays authoritative and the next pass retries the whole document.
- **Self-heal on load** (the `SettingsStore` pattern, stance for stance): a missing file is an empty table; an unreadable, corrupt or wrong-shaped document is quarantined to `<path>.corrupt` (best effort) and read as empty, surfaced once through the coordination server's log channel — `replay floor store '<path>' was unreadable or corrupt — quarantined to '<path>.corrupt', starting with an empty table` (`RecoveredFromCorruptFile`) — never a startup refusal.
- **Not the live membership**: a restart still forces re-registration (unchanged semantics). The file is replay state, not a credential — but as an ordinary data-dir file it rides every backup snapshot like the rest.
- **Test seams**: `ReplayFlushInterval` (the throttle) and `ReplayFloorStore.Open(path, writer)` (a counter wrapped around `WriteSecretFile`).

## Backups (data-dir snapshot, web-UI managed)

`idnet-server` wires a **`BackupService`** (`src/IdNet.Server/Backup/BackupService.cs`) over the data dir. A backup is a
single **tar.gz snapshot** of the whole credential-bearing data dir — the **server static key** (`server-key.json`:
restoring it keeps every issued config working), `networks.json`, `clients.json`, the embedded server node's key file
(`server-node-key.json`; an older `exit-node-key.json`, if still on disk, rides the snapshot too — harmless), and the `backups.json`
manifest — **minus the backup directory itself** (so a snapshot never nests its predecessors), **minus the
root-level `security.json`**: the base32 TOTP secret must not ride in downloadable archives, so restoring any archive brings the web admin up with **2FA OFF** —
re-enroll via the Access page (2FA) or clear state with `--web-totp-reset` — **minus the root-level `tls/` directory**
(the built-in TLS's certificate/key pair — the private key never rides a
downloadable archive, so a restored archive never re-imports a stale private key; the operator places the pair on the host) — **minus the root-level
`bundle-extract/` directory** (the single-file host's payload extract cache under `DOTNET_BUNDLE_EXTRACT_BASE_DIR` —
regenerable, never a credential) — and **minus the live SQLite store
`idnet.db`, `idnet.db-wal`, `idnet.db-shm`**: a hot WAL database cannot be
archived consistently, and logs/traffic-metrics are not credential material, so restoring comes up with **empty logs
and empty traffic/host history** (the current month's counters restart accumulating from zero). It is a **full credential
dump**: restoring it is restoring the entire server's identity, so the download is Bearer-gated and served
`no-store`. The tar is written by the dependency-free **`TarGz`** writer (`src/IdNet.Server/Backup/TarGz.cs`, ustar
records, deterministic member order, no external `tar` binary).

With the opt-in **passphrase encryption** on (the config's `encryption` block — off by default), new archives are
**sealed**: `idnet-backup-<stamp>.tar.gz.idnetenc`, written by **`EncryptedBackupArchive`**
(`src/IdNet.Server/Backup/EncryptedBackupArchive.cs` — no new dependency, both primitives ship with .NET): a
57-byte header (magic `IDNETENC`, format version, KDF iterations, 32-byte salt, 12-byte nonce) followed by 64 KiB
ChaCha20-Poly1305 chunks (AAD = chunk index, the chunk nonce the archive nonce with the index XORed into its last 8
bytes) and an authenticated empty end marker — so truncation or reordering fails authentication — keyed by
PBKDF2-HMAC-SHA256 (floor 600 000 iterations, the OWASP 2023 baseline) over the passphrase + the archive's salt.
The manifest's sha-256 is over the archive bytes as written — the **ciphertext** bytes when sealed (the sealed writer
sits between the gzip stream and the hash tee). Plaintext archives stay valid byte-for-byte as before; the name's
suffix and the manifest's `encrypted` bit record the format per archive.

The **web UI is the only control surface** (there is no CLI backup command): configure (enabled / interval in
hours 1–8760 / retention 1–100 / optional target dir — the target dir must follow the [directory rules](#directory-rules)
/ the opt-in **encryption toggle** — "encrypt new archives with a passphrase"), **Create now** (the card's
create-only **passphrase** field rides the request when encryption is on — never part of the saved form, cleared
once the archive lands), and download/delete archives. The form
validates those bounds **inline before the PATCH** (whole numbers in range, directory empty or absolute — the number
inputs' min/max don't fire outside a `<form>`, so out-of-range values used to reach the service and come back as its
developer-toned 400. The
PATCH carries **only the fields that differ** from the
loaded snapshot (the server's partial body keeps the omitted ones — this page's `diffSettings()` is the named pattern), and an
unchanged form toasts **nothing to save** without a round trip. Endpoints
(`GET/PATCH /api/backups[/config]`, `POST /api/backups`, `GET/DELETE /api/backups/{fileName}`) — see
[web-api-contract.md](web-api-contract.md). Behavior:

- Settings persist to `<data>/backups.json` before the response; a scheduler loop creates a snapshot every
  `IntervalHours` while enabled (re-reading the config every 60 s while disabled) and prunes to the newest `Keep`.
- The **manifest** (`backups.json`) rows carry `fileName` / `createdAtUtc` / `sizeBytes` / `sha256` / **`encrypted`**
  (the archive's format — a manifest predating the setting reads false) and are
  **reconciled against the directory on load** — an archive deleted out-of-band drops out of the list, and an
  archive that exists but is not indexed (a restore of an older manifest) is **adopted** with its real size and a
  streamed SHA-256, the UTC stamp read from its name (the name's suffix records the format: `….tar.gz` plaintext,
  `….tar.gz.idnetenc` sealed), and counted by retention — sealed archives count like plaintext ones. The two name
  shapes live in one shared source — `BackupService.ArchiveSearchPatterns`, built from the service's own name
  constants — which this adoption, the kept-archive count and the install service's re-own selection
  ([install-service](../features/client-updates/install-service.md#server-install--update)) all enumerate, so a
  future shape extends that one place. A manifest that cannot be
  read is **quarantined** to `backups.json.corrupt` (the `SettingsStore` pattern — best effort, overwriting a stale
  `.corrupt`), the service runs on **defaults** with the archives re-indexed and one Warn naming the quarantine —
  it never takes the server down — and an out-of-range `intervalHours`/`keep` resets to its default with one Warn
  each instead of the old load-time `InvalidDataException`; the load-time rewrite is best effort too.
  Archives are newest-first in the listing.
- **Opt-in passphrase encryption.** The `encryption` block of `backups.json` (`enabled` — off by default — and
  `iterations`, the PBKDF2-HMAC-SHA256 count floored at 600 000, the OWASP 2023 baseline): a missing/null block
  reads the default row (off at the floor), and a persisted count below the floor resets to the floor with one Warn
  at load (the #412 normalize pattern — never a startup failure); the config route refuses a below-floor count with a
  400 before anything is applied. When enabled, every new run seals (the format above) under a passphrase that rides
  **only** the create request's `passphrase` field or the **`IDNET_BACKUP_PASSPHRASE`** env seam (`BackupService`
  reads it per run, so a restarted unit picks up a rotated value; the request's field wins when both are supplied) —
  never persisted (the setting carries only enabled + iterations), never logged, never argv. Scheduled runs live on
  the env seam — its persistent setup for the service (the drop-in / environment-file shapes, with their permission
  caution) is in [deploy-run](../guides/deploy-run.md). With neither supplied the run refuses **before any archive
  or `.part` is written** (`BackupPassphraseRequiredException` → `400` on create; a scheduled run logs it like any
  other failed run, with the #278 backoff) — an archive is never silently written unencrypted while the operator
  opted in. The download serves the sealed bytes (`application/octet-stream`
  by extension). **An encrypted archive is only as recoverable as its passphrase** — a lost passphrase makes it
  unrecoverable; there is no recovery path, by design.
- **Directory availability.** The default `<data>/backups` is always available and still created on demand;
  a **configured** directory is available only when it exists AND carries the `.idnet-backup-dir` marker — written
  when the directory is saved, and at load (upgrade rule) for a pre-marker directory that already holds an indexed
  archive or whose index is empty. The service **never creates a configured directory implicitly** (a missing
  directory would otherwise be created on the root filesystem when the backup disk is the one that is not
  mounted): `DirectoryProblem` returns the operator text (`<dir> does not exist — …` / `<dir> is missing the
  .idnet-backup-dir marker — the <n> indexed archive(s) are not adopted from it: check the disk is mounted and
  writable, or save the directory again to adopt the dir`), `List` offers nothing while
  it is set — the kept index survives untouched (an unmounted disk's archives drop out of nothing and list again
  once the disk is back; their downloads would only 404 in the meantime) — and a run
  is refused **before any archive or `.part` is written** with `BackupDirectoryRejectedException`
  (`backup dir unavailable: <problem>` — the 409 text of `POST /api/backups`, carried by the scheduler's Warn +
  backoff unchanged). Saving the directory is the one path that creates it (a dir that cannot be created is a
  plain 400) and adopts the archives already inside; the archives left behind in the previous directory stay where
  they are, named by one Info line. The startup banner, the download route and the `backup-part` temp-files source
  read the side-effect-free `EffectiveDirectoryPath` — none of them creates the directory.
- A write in progress goes to `<name>.part` (never looks like a finished archive) and is renamed into place on
  success; `running` in the config response is true while a snapshot is in flight (the UI keeps its button off —
  and a 409 "a backup is already running" from **Create now** keeps it off too, cleared only by the
  next `running:false` payload; any other failure re-enables the button).
- **Temporary-file reclamation (wired):** that crashed-write `<name>.part` and the data dir's abandoned atomic-write `*.tmp` siblings are the debris classes the server reclaims through `GET /api/temp` / `POST /api/temp/clean` ([contract](web-api-contract.md)): `Maintenance/TempFilesService(dataDir, backups)` composes the two sources with their owners' declarations (`backup-part` via `BackupService`, `data-tmp` with a 5-minute stale floor; the release-staging and downloads-dir `*.tmp` classes are gone with the downloads catalog) over the shared `IdNet.Core.Maintenance.TempFiles` scanner, and the Maintenance page's **Temporary files** card (kit `TempFilesPanel`, loaded on open and after a clean, never polled) shows and cleans the inventory. The scanner already shipped client-side: the Diagnostics → Storage inventory, delete-on-install and the 1 h `idnet-update-*` start sweep, alongside the manual update's two-step Download → Install ([client self-update](../features/client-updates/client-self-update.md)).
- The `Completed` event (result + optional error) drives the web UI's SSE toast; the UI refetches
  `GET /api/backups` after.

**Restore is a host-side operation, not a server API**: copy the archive to the host and run
`sudo idnet-server restore <archive>.tar.gz` — stop the unit, **safety-copy** the data dir to
`/var/lib/idnet.pre-restore-<stamp>`, extract the archive into it, fix ownership (the service user from the installed
unit), start. The start is verified, not best effort: the unit goes through the installer's shared health
check (`ServiceHealth` — active, then still `active/running` with the same `MainPID`/`NRestarts` across a 5 s settle
window), and a unit that does not stay running fails the restore with exit 1 and stderr naming the safety copy and a
`journalctl -u <unit>` hint, instead of reporting success over a down service. A **sealed** archive
(`….tar.gz.idnetenc`) must be **decrypted with the passphrase first** — `idnet-server restore` consumes a plaintext
`.tar.gz` (its read-only `tar -tzf` probe fails on a sealed file) — via the server's own reader
(`EncryptedBackupArchive.CreateReader`), then restore the decrypted tar.gz as above; the manifest's `encrypted` bit
and the name's suffix tell the formats apart so restore tooling can too. **An encrypted archive is only as
recoverable as its passphrase** — a lost passphrase makes it unrecoverable; there is no recovery path, by design.
Restoring an *older*
backup is supported (it is just a newer copy of an older state). The Backups page intro names the
command (`sudo idnet-server restore <archive>.tar.gz` with the effect spelled out) and the
sealed-archive decrypt step (a sealed `.tar.gz.idnetenc` must be decrypted with its passphrase first —
restore consumes the plaintext `.tar.gz`; the `restore` help names the step too) — the UI still
does not restore, it just stops leaving the operator guessing where restoring happens. See
[deploy-run.md](../guides/deploy-run.md).


## UDP loop: whoami + relay

```csharp
if (FindUdpSession(datagram, remote) is not (sender, env)) { dropped++; continue; } // no live session opens it: silent
if (env.SrcId != sender.NodeId) { dropped++; continue; }                              // anti-spoof
switch (env.Type) {
  case WhoAmI:   RecordObserved(sender, remote); reply sender.Tx.Seal(WhoAmIResp(EncodeEndpoint(remote))); break;
  default:       // any peer-directed frame → record sender, then re-seal for dstId
                 if (dstId.Length == 16) { RecordObserved(sender, remote); RelayTo(dstId, Wire.Encode(env)); }
}
```

**Session lookup** (`UdpRelay.FindUdpSession`): the session last seen at this source endpoint first (`ServerContext.UdpByEndpoint`, one AEAD open); on a miss a trial over the **active** sessions only (`ServerContext.ActiveUdp`, newest first), and a hit re-points the endpoint. A replay fails the session's 64-entry window exactly like a wrong key fails the tag — no reply either way. Each member's `UdpSession` holds its UDP plane (`udp-s2c` send / `udp-c2s` receive) and link plane (`link-*`), both rekeyable `DatagramPlane`s; it is installed at registration and closed on control EOF, re-registration, presence reap, eviction / revoke and shutdown (with any data-link bound to it). `RecordObserved` moves `ObservedUdp` only for the node's CURRENT session.

`UdpRelay.RelayTo` looks the destination up in the member table (under the registry gate) and hands the re-encoded envelope to `Deliver(target, envelope)`, which seals it under the **target's** session (its next seq): link keys onto the target's [data-link](#tcp-data-links) when one is bound (non-blocking enqueue), else udp keys to `target.ObservedUdp`. If the destination has no live session or neither transport, the frame is dropped and counted (`dropped=`; handshake retries and keepalives re-send once the destination's first `WhoAmI` arrives). Because relay also reveals the sender's address, `RecordObserved` runs on every relayed frame too. The minute heartbeat `udp: rx=… relayed=… dropped=…, members=…` (`UdpRelayedCount` for tests) grows for every client↔client frame. On Windows the UDP socket disables `SIO_UDP_CONNRESET`, so relaying to a closed client port (a client restarted before its next `WhoAmI`) cannot end the UDP loop with a `WSAECONNRESET` on the next receive.

### Per-client sessions (no shared key)
Every member — the embedded server node included — is sealed under its own session keys; there is no plain mode, no first-byte sniff and no shared box (the former network-PSK "stealth" layer was removed). Traffic accounting (`UdpRelay.AccountExitTraffic`, the ledger `Tap`) still counts the sender's datagram length as received. It runs on both relay paths, and its `ExitTraffic` read-modify-write (`GetOrAdd` of one exit-counter pair, then the re-write) runs under its own `ExitTrafficGate` (both on `ServerContext`): the UDP loop and a member's data-link loop relaying toward the **same** exit key can no longer interleave it and silently lose counts. Readers stay lock-free, and attribution and totals are unchanged for non-racing traffic. Cost: one extra AEAD seal per relayed frame, plus up to N opens for a datagram from an unknown endpoint (see [security-and-limitations.md](../core/security-and-limitations.md#residual-risks-of-the-session-layer)). Startup logs `server key : <hex> (minted now|loaded — server-key.json; …)` and `sessions : every client, its own embedded node included, runs a Noise IK handshake; control, UDP and data-link are sealed under its own session keys`.

## TCP data-links

A node running the **tcp** transport carries all its data-plane frames over a second TCP connection to the control port instead of UDP; the server relays them exactly like UDP datagrams. Wire format and refusal rules: [PROTOCOL.md](../core/PROTOCOL.md#tcp-data-link-optional-data-plane-transport); client side: [node-agent.md](../core/node-agent.md#data-plane-transport-udp--tcp-data-link).

- **Capability.** `OnRegister` mints `Member.DataToken` (32 random bytes) on every registration and sends it lowercase-hex in `Registered.DataToken`. The token is a required field of `Registered`; a node on the tcp transport always gets one.
- **Accept** (`ControlConnectionHandler.TryOpenDataLinkHello` + `DataLinkServer.AcceptDataLinkAsync`). A `DataLinkHello` is honoured only as the FIRST frame of a connection (inside a control session → close). The server trial-opens that frame under the `link-c2s` key of every active session, newest first — only when it is at most `DataLinkFraming.MaxOpening` = 4096 bytes (`OpenOpening` refuses a longer body before any decrypt); only a hello that opens counts. It then requires the session to still be the member's current one, the hello's node id to be that member and the token to match the current registration's (`CryptographicOperations.FixedTimeEquals`); anything else → diag `data-link: … refused — …` and close (no reply). Success → `DataLinkAccepted` sealed under the session's `link-s2c` key (`DataLinkFraming.SealOpening`), then the connection leaves the control loop.
- **Bind** (`DataLinkServer.DataLinkLoopAsync`). The link replaces (and closes) any previous link of that member and clears `ObservedUdp` (relay to a tcp member always goes over its link; nothing is re-broadcast). The member's `DataLink` object (the type rides `DataLinkServer.cs`) owns a bounded `Channel` (1024 frames, `DropOldest`, and additionally byte-capped at **8 MiB** per link — a queued-frame ledger drops oldest frames until the queue is back under budget, bounding the stalled-consumer memory a 64 KiB-frame flood could pin) and a single writer task (`DataLinkFraming.WriteAsync` on the raw socket) — enqueue never blocks, so a stalled consumer only loses its OWN oldest frames and never stalls relay to other members.
- **Read loop.** Raw `DataLinkFraming.ReadAsync` frames; each refreshes the member's liveness stamps (`Touch` — the monotonic `LastSeenTs` and the display-only `LastSeenUtc`); opened under the bound session's link key only (no trial — a UDP-keyed or foreign frame is dropped); a `srcId` other than the bound node → dropped (anti-spoof); `WhoAmI` ignored; everything else → `RelayTo` + `AccountExitTraffic` (+ the additive `TrafficLedger.Tap` byte counter — see [Dashboard](#dashboard-traffic--host-metrics)), i.e. the UDP default branch incl. the same-network check. EOF / protocol error / reset → unbind (only if still the current link).
- **Teardown.** `RemoveMember` (leave, presence reap, revoke/eviction), the end of the session the link is bound to (re-registration) and `DisposeAsync` close the member's link.
- **Visibility.** The per-minute stats diag gains `data-link: rx=… relayed=… dropped=… (open-failed=… spoofed=… queue=… relay-failed=…)` — `dropped=` is the SUM of the four stages, which name where the relay path lost the frame: `open-failed` (no live session key opened it — a stale rekey generation, a replay or a closed session; the server's receive/drain stage), `spoofed` (the anti-spoof check — a link speaks only for its bound node), `queue` (evicted from the member's relay send queue, drop-oldest by count or by the 8 MiB byte budget) and `relay-failed` (no route, the destination's session closed, or the destination's own data-link down at relay time); `MemberSnapshot.Transport` and the web API's `DeviceStatus.Transport` read `tcp` while a link is bound, else `udp` — the admin UI shows a `tcp` badge ([web-api-contract.md](web-api-contract.md#get-apiclients--configured-clients-iclientadmingetclients--live-presence)).
- **Load.** Every tcp node's traffic, exit traffic included, transits the server, with one extra TCP connection per tcp node — size VPS bandwidth/CPU accordingly ([deploy-run.md](../guides/deploy-run.md#tcp-data-plane-transport)).

## Concurrency & robustness notes
- Registry mutations take the registry gate (`ServerContext.Gate`); broadcasts (`SafeSendAsync`) swallow per-peer send failures (a vanished peer is cleaned up by its own read loop).
- The server holds no peer session keys — relayed bytes between members are opaque ciphertext. Its embedded node holds its OWN identity and opens nothing beyond its own traffic — except, with the gateway approval in place, the exit traffic a full-tunnel member sends it, which it decrypts and NATs as the mesh's built-in exit (external `--exit-node` hosts do the same on their own hosts, see [security-and-limitations.md](../core/security-and-limitations.md#exit-traffic-trust-the-built-in-exit-and-external-exit-nodes)).
- **Single instance; the member directory is in-memory**: the server key (`server-key.json`), client records
  and the handshake replay table (`replay-floor.json`) persist across restarts (the key and records are covered
  by [backups](#backups-data-dir-snapshot-web-ui-managed)), but the live member directory, sessions, observed
  endpoints and leases do not — a restart forces all nodes to re-register with a fresh handshake, while the replay
  window stays closed across it (see the replay residual in
  [security-and-limitations.md](../core/security-and-limitations.md#residual-risks-of-the-session-layer)).

## Presence notifications (`PresenceChanged`)

The server raises `event Action<MeshPresence>` on genuine membership transitions: `Joined=true` when a member is **first admitted** (not on reconnects), `false` when its control connection drops (`RemoveMember`). A `MeshPresence(NodeIdHex, Name, OverlayIp, Joined)` carries the member's **device name** as `Name`. `idnet-server` subscribes and prints `[mesh] + <name> joined (<ip>)` / `[mesh] - <name> left`, falling back to a short node id when no name is known. This is separate from the directory broadcasts (`PeerJoined` on registration and on a gateway-approval flip), which do **not** fire this event — so each join is announced exactly once.

## Device naming & the initial roster

A member's display name is its **device name** — the `name` from its web-UI config (sent in `Register.Hostname`) — stored on the server's `Member` and carried in every directory entry (`PeerEntry.Hostname`). It becomes the DNS label `<name>.default.idnet` (normalized, collisions suffixed with a short node id). When a node registers, the `Registered.Peers` snapshot lists all already-connected members (with names + overlay IPs), so a joining client can show the full current roster. A **rename** (`PATCH /api/clients/{id}`) changes only the persisted record's `Name` — the UI label and the DNS label the *next* registration projects — never the wire identity: the live session and the name the device currently answers under stay until it rejoins (see [web-api-contract](web-api-contract.md#patch-apiclientsclientid--rename--gateway-approval-iclientadminrenameclient--setapprovedgateway)).

