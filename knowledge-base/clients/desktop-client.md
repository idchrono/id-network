---
type: Component
title: Linux desktop client (idnet-client-linux)
description: 'Linux desktop client: ONE profile per device (import-only, a re-import replaces it), embedded React web UI, service mode, full-tunnel connections over UDP or TCP, runtime exit-node selection, per-app routing by app assignment (cgroup v2) and the local DNS resolver.'
tags: [linux, desktop, client]
status: stable
generated: { by: agent/128-qwen4-35b-a3b, at: 2027-01-01T00:05:17+05:00 }
---

# Linux desktop client (`idnet-client-linux`) — architecture

One self-contained binary (**`idnet-client-linux`**, `src/IdNet.Client.Linux`) that
reuses `IdNet.Core` unchanged (same handshake, wire protocol, `MeshNode`, `LinuxTun`) and wraps it in one process
with three front doors. The **Android app shares this same core** (WebView shell
over the registry instead of Kestrel), so "the desktop stack" now covers every platform.

> **Project layout.** Everything described here that is not Linux-specific lives in **`src/IdNet.Client.Core`** —
> `ClientHost` (the program itself: one-shot commands, single instance, service mode, web UI, signals),
> `DesktopApp`, the `Engine` state machine, `ProfileStore`/`StatsStore`, the CLI and the web UI
> with its SPA. `src/IdNet.Client.Linux` is its **Linux platform layer** (namespace `IdNet.Client.Linux`): `LinuxPlatform` (TUN, `ip` routing, the
> `IDNETDNS` chain, exit-node NAT, the [per-app tunnel](#per-app-tunnel-linux) chains), plus the per-app helpers
> (`LinuxDesktopAppInventory`, `AppScopeName`, `LinuxAppScopeWatcher`, the `run` command). The
> macOS client ([macos-client.md](macos-client.md)) is the same core with a `MacPlatform`, so the two binaries
> only differ where the operating system does.

1. **Profiles + embedded local web UI** (Kestrel, the same token-gated pattern as the server's admin UI) — the
   primary way to manage the client: import a web-UI one-time join link (or a config file), connect/disconnect, watch devices and logs.
2. **Service mode** — `idnet-client-linux --config FILE|URL` bootstraps the FIRST boot: it imports the config (fetching
   the link over HTTP, burning it on the server) and connects immediately, only into an EMPTY profile store.
   Once `profiles.json` holds anything it is authoritative —
   later starts skip the fetch/import entirely (one Info line in the log), so the stored profile stays as it is across
   restarts and self-updates and a one-time link is burned once; reconnect from then on is the desired-state restore
   from the store, and the cleanup-routing drain still runs on every service start — it keys on the service shape (`--config` present at first
   boot, or a Unix parent PID of 1 = started by systemd; a container init counts), not on the `--config` argument, which is scrubbed after that first boot, and the drain itself never lifts the leak guard. The same binary then runs
   unattended as a systemd service with nothing else to configure.
3. **`idnet://` deep link** (URL scheme) — the join page's "Open in idnet app" button; single-instance via
   `~/.config/idnet/ctl.sock` (see below) — with nothing running to hand the link to it **refuses** (exit 2), it never
   starts a second instance to import into.

Running with **no arguments** is the plain start: the client launches with the default start options `CliOptions.Parse`
yields (web UI + its banner — a token this run generated is never printed, see [Command-line surface](#command-line-surface);
single-instance gate applied — the old bare-run "print Usage, exit 0" is gone;
`Usage` prints only for `-h`/`--help`).

No protocol code lives in this project; `Engine` is a state machine (`Idle → Connecting → Connected`) — a façade over single-responsibility collaborators (`EngineContext` the shared state behind its `Gate` lock, `DnsGate` the DNS plumbing, `ConnectionSupervisor` the auto-reconnect loop, `TeardownCoordinator` the teardown pair, `SessionPump` the post-install lifecycle, `RouteTracePass` the read-only projections) — that runs
exactly the lifecycle the CLI's `up` runs: TUN create → register → wait for overlay IP (15 s deadline) →
`ip addr/route` on the TUN → the policy routing of the session shape ([full tunnel](../features/exit-routing/full-tunnel.md)):
  - **Full tunnel** routes internet traffic in one fixed
    [rule order](../features/exit-routing/full-tunnel.md#the-rule-order-in-full-tunnel): an app assigned to a gateway →
    that gateway — the section's exit node, this device (direct), or the tunnel when it sits in the follow-target bucket
    ([Per-app tunnel](#per-app-tunnel-linux)); otherwise a matching per-domain exit rule (a node, or `local` = direct —
    [exit-node domain routing](../features/exit-routing/exit-node-domain-routing.md),
    [local exit node](../features/exit-routing/local-exit-node.md)); everything else → the target picked on the
    Connection page (auto, a node, or this device = direct).
  - An **exit-node** is not a routing consumer at all: it forwards other members' packets out its own WAN and must not route its host via
    the TUN, see [node-agent.md](../core/node-agent.md#exit-node--full-tunnel).
  - If the setup fails, the tunnel stays up with only mesh traffic routed — and the error line says so loudly AND names `cleanup-routing` as the remedy: this is the guard-armed / no-tunnel-default posture, never a silent one.

The session is **dual-stack**: beside the v4 address and route, `ConfigureInterface` installs the node's /128 overlay
IPv6 and the network's UULA /48 route (`NetConfig.OverlayV6Commands` — `ip -6 addr add <v6>/128 dev …` +
`ip -6 route replace <subnet> dev …`), and every routing step carries its v6 twin rows through the same session — the
full tunnel's overlay /48 + default into table 200, the marked-socket escape and the catch-all rule ride `ip -6 rule`
(`FullTunnelV6Commands`), the LOCAL base its own twins (`LocalExitBaseV6Commands`), and a live target flip moves the v6
catch-all with the v4 one. All of it is **best effort**: a kernel with the v6 stack disabled (`ipv6.disable=1`) keeps
its working v4 tunnel and logs one warning instead of failing the connect, and against an older (v4-only) server —
where `Registered` carries no v6 half — every v6 step is skipped and the v4 shape is byte-identical to before
([overlay addressing](../core/architecture.md#overlay-addressing)). The [leak guard](../features/exit-routing/leak-guard.md)'s
v6 block (`IDNETGUARD6`) already carried the tunnel-interface ACCEPT, so mesh v6 rides the intended path under it.

After the routing step the lifecycle continues: overlay-IP reassignment watch (a server restart resets its allocator; the
interface is reconfigured when the IP changes — the watch compares the /128 overlay IPv6 beside the v4 address, so a
restart re-sequences both) → teardown on stop (full-tunnel rules removed, TUN closed). Every one of those
install steps — and the `Connected` write that ends them — runs under the session's **install lock**, which the teardown takes
too, so a stop landing mid-setup waits for the step in progress and nothing installs after the removals
([Graceful shutdown](#graceful-shutdown)). The TUN/routing helpers were factored out of
the CLI into **`IdNet.Core/Net/NetConfig.cs`** so `idnet` and `idnet-client-linux` share one implementation (table 200,
`fwmark` 99, priority 100). The `Engine` itself never calls the kernel directly — it goes through
**`IClientPlatform`** (`CreateTun`, `ConfigureInterface`, `SetupFullTunnel`/`TeardownFullTunnel`,
`InstallDnsRedirect`/`RemoveDnsRedirect`, `SetupExitNodeNat`, `CleanupRouting`), of which `LinuxPlatform` is a thin
forwarder to exactly the helpers listed here. A platform that lacks a feature says so by name
(`ExitNodeUnsupported`) and the engine refuses that connect with the reason before touching anything; on Linux it
is supported.

## The Engine façade — settled end state

The `Engine` façade's shape is **final** — there is no fifth seam coming. `ConnectCore` (the session build,
~315 lines) stays on the façade: a fifth collaborator carrying it would need **15 ctor args** — the 13
delegate/hook seams its call sites reach for (the live exit-routing policy read, the `ProviderHostResolver` /
`DirectRoutesStatePath` test-seam reads, `DnsForwarderExempt`, `ForwardUpdateAnnouncement`, the five
node-event forwarders that keep exact-delegate identity around the connect-race loser path, `FireStateChanged`,
the `SessionStarted` fire and the pump's `PumpAsync` hook) plus `IClientPlatform` and `EngineContext` — past
the established collaborator ceiling (`SessionPump` 12 ctor args, `TeardownCoordinator` 10), and the
minimal-seam rule stops an extraction whose wiring grows beyond its budget: stop, keep the keep-list. The
full seam enumeration sits at the decision site above `ConnectCore` in `src/IdNet.Client.Core/Tunnel/Engine.cs`.

`Engine.cs` stays over the ~800-line soft target by its keep-list, and that keep-list **is** the accepted
end-state: the golden-pinned public surface (~290 lines), the reflection-pinned DNS-gate-thread infra (~90),
the nested session types (~107) and the records/events/seam wiring (~230) all stay put — even with
`ConnectCore`'s ~315 lines moved out the file would still stand near ~1030 lines, over the target.
`EngineDnsGate.cs` (850 lines, ~6% over the same soft target) is accepted as-is with this end-state.

## Configuration storage (`ProfileStore`)

The device's **one profile** persists as one JSON object at **`~/.config/idnet/profiles.json`**
(`{"profiles":[…],"active":"<id>"}` — the list holds at
most ONE entry and `active` is that entry's id, not a user choice) created **0600 atomically** (born 0600 via the shared secret writer, tightened on load if an older build left it loose — see [secrets at rest](../core/secrets-at-rest.md)) — a profile is credential material (it carries the device's
private key; the server's public key beside it is not secret). **Profiles are import-only**: a profile comes only from importing a
server-generated config, so the store seeds nothing — a missing, corrupt or empty file loads as an empty list with no
selection, and the UI points at "import config" (see [the empty state](#spa-architecture-webuisrc)). A stored
profile with neither a node key nor a host — the blank profile older builds seeded into an empty store — is dropped
on load. Unknown keys are ignored on load and dropped on the next save; there is no per-profile connect mode — every connection is a full tunnel unless the host runs the exit-node role.

**One profile per device**: the store never holds more than one. An import **replaces** the stored profile
(`DesktopApp`: an identity match — `ClientId` else `NodeKeyHex` — same device updates in place under a stable id; a
different identity replaces wholesale, and the replacement becomes the active one; a connect desire keyed to the
REPLACED identity dies with it instead of auto-connecting an unknown profile). A multi-profile file from an older build
migrates on load: the stored `Active` profile survives (else the first remaining), the rest are dropped and named in
one Info line — re-importing their configs is the documented way back. There is nothing to select (the one stored
profile IS the profile) and no rename or delete: the recovery path for a revoked or rotated device is a re-import. The selected exit-node gateway is **not** a profile field: the Full-tunnel target lives in `routing.json`'s table `Default` (missing = auto-pick on every start)
(Android behaves identically).

A profile carries no update key: the `updateSignPublicHex` pin (imported from the server's config, refreshed by registration) was removed with `Profile.UpdateSignPublicHex` — an older `profiles.json` that still has the key loads fine (the unknown key is ignored) and drops it on the next save; updates verify against the built-in release key only ([client self-update](../features/client-updates/client-self-update.md#retired-the-server-source-the-announcement-and-the-key-pin)).

Machine-local routing settings live in a separate file, **`~/.config/idnet/routing.json`** (`{"Rules":[…],"Default":…}`,
 0600) — owned by `RoutingSettings`, not the profile store. It is the **one ordered routing table**:
 app / domain / ip rows in match order plus the `Default` for unmatched traffic — the LAN bypass is the leading
 `ip → local` rows (a missing file seeds the one row `192.168.1.0/24 → local`; an explicit `"Rules": []` is respected
 as "route everything through the mesh"). None of it has server-side meaning, so it lives here and applies to **every**
 profile — as does the FIXED DNS egress (not a persisted choice: every non-exit session forwards foreign names through this device's detected resolver — `routing.json` carries no DNS keys any more, a stored `DnsMode`/`DnsProviders` is ignored on load and dropped by the next save; see
 [client DNS egress](../features/system-dns/client-dns-modes.md)) and the data-plane transport
 (`Transport` — `udp` default or `tcp`, the Connection page's transport selector, applied at the
 next connect; see [Data-plane transport](#data-plane-transport-udp--tcp)). `profiles.json` never feeds this file.
 The web UI edits it on the Routing page (`GET/PUT /api/routing`) and the `rules` CLI edits the same file; rows
 **hot-reload** into a live session (no reconnect — see [routing settings](../features/exit-routing/routing-settings.md)),
 while the transport applies at the next connect.

A `Profile` is one shared type for every platform plus a stable `Id` the API addresses it by (the per-app choice never
lived in it — they are `routing.json`'s `app` rows of the one routing table, shared by Android
and the Linux [per-app tunnel](#per-app-tunnel-linux) and edited in the same table on Routing → Traffic rules
(the browse picker stays capability-gated on `platform.apps`):

- **Connection**: `Name`, `Host`, `TcpPort`/`UdpPort` (default 7443), `ServerPubHex` (the server's X25519 public key,
  64 hex chars, from the config's `serverPubHex` — the static key the session handshake authenticates). **No sealing
  field** — every connection runs the per-client Noise IK session: a profile cannot opt out, and there is no
  shared network secret (a removed `PskHex` key in an old `profiles.json` is ignored on load and not written back). **No mode
  field** — every connection is a full tunnel (the exit-node role excepted), not per-profile configuration.
  No DNS fields: the mesh zone is answered from the live peer list by the client's own resolver and foreign-name
  egress is FIXED machine-wide (forwarding through this device's detected resolver; `routing.json`
  carries no DNS keys; see
  [the DNS section](#dns-fixed-egress) and [client DNS egress](../features/system-dns/client-dns-modes.md)).
  And no local-subnet field: LAN bypass is a machine-local routing setting (`routing.json`, above). Like any unknown
  key, such fields in a body or file are ignored on load and dropped on the next save.
- **Identity (import-only)**: `NodeKeyHex` (the server-minted private key), `ClientId` (revocation target in the
  server's `clients.json`), `Network` (hosted network id), `DeviceName` (the DNS label). A profile missing a node key
  or network cannot connect — Connect refuses it with a hint to re-import a fresh config; a missing or malformed
  `ServerPubHex` (a profile imported before) is refused with `profile '<name>': missing or malformed server key — import a
  fresh config from the server's web ui`.
- **No update origin**: the update origin is not part of a profile or a config — the
  single update source is the built-in official feed ([client self-update](../features/client-updates/client-self-update.md#update-source-the-official-feed));
  `update-settings.json` holds only `autoUpdate` and the `feedEpoch` marker.
  The legacy `Profile.DownloadsUrl` and its one-time migration are gone; a profile stored by an older build
  may still carry the key — it is unknown, ignored on load and dropped on the next save. Imports do not copy a
  config's `downloadsUrl` (the key is ignored, and servers do not stamp it). Not exposed through `ProfileView`.

The **only hand edit is the display name**: `DesktopApp.RenameProfile(id, name)` trims the name and makes it unique
among the other profiles; it touches nothing else. The server address, ports, server key and identity all come from an
import — to change the server, import a new config. There is no way to create a profile by hand (no create route,
no "+ new profile" button); `DesktopApp.AddProfile` is internal, for test fixtures.

**Import** comes in two shapes and both end in the same path: `POST /api/import` (raw body = a config JSON
verbatim) or `POST /api/import-link { "url": "http://…/join/…" }` (the one-time link — the server's web UI is the
primary path; the link is fetched via Core's `ClientConfig.FetchAsync`, which burns it on the server — a
plain-`http://` link to a non-private host is refused there before any request and the import surfaces the rejection
as `400`; the web UI offers no override). The config is
parsed via `ClientConfig.Parse` (same validation as the CLI — it must carry `server`, a 32-byte
`nodeKeyHex`, a 32-byte `serverPubHex` and a valid `network` id), copied, and the imported profile is made the active one. Re-importing the same
device — matched by `ClientId`, else by `NodeKeyHex` — **updates the existing profile in place** (same `Id`), so a
re-issued config for a device never accumulates duplicates. New names get `-2`, `-3`… suffixes on collision.
Deleting a profile that the live tunnel is using is refused (disconnect first). A 404 link fetch maps to
"join link is expired, already used, or unknown — generate a new one in the server web ui" (HTTP 400).

## The local web API (token-gated)

Embedded Kestrel, **127.0.0.1:8788** by default (`--web [PORT]`, `--web off`, `--web-host HOST`, `--web-token CODE`
— token precedence flag > env `IDNET_WEB_TOKEN` > the 0600 token file > generated, and a generated token is never
printed; see [Command-line surface](#command-line-surface)). The token file is born 0600 through the atomic secret writer and a
loose file from an older build is tightened on load; a `--web-token` **on argv** logs exactly one Warn (ps/proc visibility —
the message shape can never echo the value, and env supply never warns) ([secrets at rest](../core/secrets-at-rest.md)). Same
contract style as the server UI: Bearer token on `Authorization`, with a **`?token=` query fallback** because
`EventSource` cannot set headers (the SSE stream uses it). Null JSON properties are omitted. The
handlers themselves live in an OS-neutral route table (`Web/Api/*Api.cs`,
`ClientApiRegistry`) and this section is served through `AspNetApiAdapter` — the same registry the Android WebView
dispatcher resolves intercepted requests against, pinned byte-for-byte by golden contract tests
(`tests/IdNet.Client.Core.Tests/goldens`). The profile goldens pin the import-only contract: `profiles-empty` (no profile),
`profiles-idle` (one fixture profile), `profile-create-gone` (the desktop 405 for `POST /api/profiles`), the retired
routes' 405 — `selection-gone`, `profile-update-gone`, `profile-delete-gone` — and `connect-no-profile` (the 400) plus
`connect-stale-profile-id` (202 — a stale or unknown id resolves to the ONE profile);
the old create goldens (`profile-create-ok` / `profile-create-missing-fields`) are gone with the create route, and the
rename/delete/selection goldens (`profile-rename-ok`, `profile-update-forbidden-field`, `profile-update-empty-name`,
`profile-update-unknown`, `profile-delete-unknown`, `selection-unknown-profile`, `connect-unknown-profile`) are gone
with the routes they pinned.

| endpoint | what it does |
|---|---|
 | `GET /api/state` | `state` (`idle`/`connecting`/`connected`), `status`, `profile` (the **LIVE** session's profile label — `Engine.ProfileLabel`; omitted while idle, like every null — the hero's server chip and the Connect toggle read it), `leakGuard` (**bool**, [leak guard](../features/exit-routing/leak-guard.md): the desktop guard's lifecycle truth — armed from the Connect press (only when the opt-in is enabled — off by default) until Disconnect / an off-tunnel target switch, and the release is **verified**: an unverified removal keeps it standing until the kernel converges, never a silent restoration; `false` while not armed — the opt-in off included — and Android carries the seam and reports it like the desktops do — while it stands and no session holds, the projected `status` also replaces the engine's exhausted-budget "press Connect" text with "leak guard active — internet blocked, retrying"), `status` is likewise overlaid while a LIVE session's control link is down with "control link lost — reconnecting (attempt N)…" (see [control-link flap on the card](#control-link-flap-on-the-card)), `overlayIp`, `overlayIpv6` (the session's /128 overlay IPv6 — null-omitted while idle or against an older, v4-only server), `subnet`, `subnetIpv6` (the joined network's UULA /48 — null-omitted against an older server; [overlay addressing](../core/architecture.md#overlay-addressing)), `serverVersion`, `nodeId`, `appVersion`, `platform` (`name`, the `exitNode` and `localExit` capability booleans + their reason strings, and `apps` — true when `GET /api/apps` answers: Android, Linux on a cgroup v2 host, and macOS — plus `appsReason`, why the app rules are unavailable when the host knows (Linux cgroup v1 text; omitted otherwise), `appExitNodes` — true where an app can name its OWN exit node (Linux cgroup v2, Android 10+, macOS) — and `appExitNodesReason`, why not while `apps` holds (Android 8–9: "choosing an exit node per app needs Android 10 or newer"; null otherwise), `appExitNodeSlots` — how many SNAT port slots this host's data path gives one app session (`IClientPlatform.AppExitNodeSlots`: Linux cgroup v2 answers 15 = `Rt.AppSlots` − 1, while idle too — a capability, not a session state; null/omitted elsewhere, the per-flow gateways there consume no port slots) — and `appLocal` — true where an app may take "this device" (`apps` and `IClientPlatform.AppLocalUnsupported` null: Linux cgroup v2, Android; false on macOS until its local relay is verified) — and `appLocalReason`, why not while `apps` holds (macOS: "this device for app groups on macOS is awaiting verification on macOS 26"; null otherwise), and `appPaths` — true where an app id may be an absolute executable path (`apps` and `IClientPlatform.AppPaths`: macOS, for CLI tools); `routeTrace` + `routeTraceReason` — true where the platform implements `IClientDiagnostics` (the desktops), else false with `route trace is desktop-only` ([route trace](../features/observability/route-trace.md)), `networkReset` + `networkResetReason` — true on a desktop host that holds the privilege its teardown needs, else false with the platform's own sentence (`network settings reset is desktop-only — VpnService owns the tunnel routes` on Android; `network settings reset needs root — run the client as its service or with sudo` on an unprivileged Linux/macOS run, `… needs administrator rights — run the client as its service or elevated` on Windows) — the gate of the Diagnostics → Network settings card; `leakGuard` + `leakGuardReason` — true where the Leak-guard toggle renders (the desktops and OpenWrt), false with `the VPN itself is the block on this device` on Android (`IClientPlatform.LeakGuardAlwaysOn`: the block IS the blocking VpnService, so the toggle is hidden and Connect arms regardless); the SPA is shared with `idnet-client-mac`, so it asks the running platform what it can do), `peers[]` (`nodeId`,`name`,`overlayIp`,`overlayIpv6`,`gateway`,`version` — the v6 half null-omitted on a v4-only member), `gateways[]` (same shape — the advertised exit-nodes, live from `MeshNode.GetAvailableGateways()`), `activeGateway` (the node id currently routing traffic: preferred if set and alive, else auto-picked; null when none), `appSlotOverflow` (the node ids that got no port slot in the LIVE app session — `IClientPlatform.AppFlowSlotOverflow`, out of the slots' snapshot; null/omitted while idle, the Traffic page's overflow banner + per-row "no port slot" markers read it), `exitNode` (**bool**, the process's exit-node **role** — `DesktopApp.ExitNode`, set only at start by `--exit-node`/`IDNET_EXIT_NODE`, never toggled — reported in EVERY state, idle included, because it is a process fact, not a session fact), `exitNat` (`{ok, reason?}` — the outcome of the running/last exit-role session's `SetupExitNodeNat()` attempt, from `Engine.ExitNat`; omitted while no exit session has run; `reason` quotes the setup error verbatim) |
 | `GET /api/stats` | `{txBps, rxBps}` (6 s average), `session?` (live: `profile`,`host`,`network`,`fullTunnel` (true for every full-tunnel session — that is, every non-exit-node one),`startedUtc`,`uptimeSec`, `txBytes`/`rxBytes`/`txPackets`/`rxPackets` since session start, `udpTxBytes`/`udpRxBytes`, `drops`), `cumulative` (lifetime: same traffic fields + `udpTxBytes`/`udpRxBytes` + `controlDrops`, `sessions`, `drops`), `drops[]` (`atUtc`,`reason`,`detail`,`linkUptimeSec`,`downtimeSec?`,`reconnectAttempt`), `sessions[]` (history, ≤200: `…endReason`,`txBytes…`), plus the live-source status fields (`dns?` the effective DNS mode/observation indicators, `ping?` the control-link heartbeat RTT, `exitPing?` the exit-node RTT from the active ICMP probes — see [Live status sources](#traffic-and-link-statistics-statsstore)); null JSON properties are omitted, so an idle client answers none of them |
| `POST /api/stats/clear` | → 200 `{ok}` — resets the journal: zeroes the lifetime cumulative and empties drop/session history, in memory AND on disk (flushed immediately); a live session keeps its since-session-start counters and only post-clear deltas land in the new baseline. Pushes an immediate stats frame over SSE so the UI zeroes without waiting for the next tick |
  | `POST /api/connect` | `{profileId?}` → 202 when starting (a full tunnel — see `DesktopApp.ConnectAppsOnlyVpn` for the Android per-app shape); the body's `profileId` is ADVISORY — a missing, stale or unknown id resolves to the device's ONE stored profile (golden `connect-stale-profile-id` → 202), only an empty store refuses; **400** `no profile — import a config first` (`DesktopApp.NoProfileError`) when the store has no profile at all; **409** + `error` for every other refusal — a missing or malformed server key (`profile '<name>': missing or malformed server key — import a fresh config from the server's web ui`), no host, "already connected — disconnect first" |
| `POST /api/disconnect` | 202; teardown is async, the UI follows state via SSE — and every explicit disconnect DELIVERS a state frame, including the no-live-session branch that used to return silently (the frozen hero was the missing frame). Also the **abort** route of an in-flight attempt: pressing the hero `#toggle` while `state` is `connecting` rides this same call, and the engine tears the attempt down gracefully to `idle` / `disconnected` — never an `error:` line, no `ConnectFailed`, the leak guard released and the desire cleared. Optional body `{"keepLeakGuard":true}` — the reconnect banner's drop half: the [leak guard](../features/exit-routing/leak-guard.md) is NOT removed (the block stands through the gap until the follow-up Connect press re-arms it; on Android the VpnService also stays alive — its interface owns the hold). Absent/empty/garbage body = a plain Disconnect, today's bytes (the body is read raw, never a 415) |
 | `GET /api/profiles` | `{profiles:[≤1], activeId}` — the device's ONE profile: each entry is a `ProfileView`: the profile **without secrets** (no `nodeKeyHex`, no network secret; `serverPubHex` included); `activeId` is that profile's id (the store's `active` — there is no user selection to carry); with no profile the answer is `{profiles:[]}` (`activeId` null, so omitted) |
 | `POST /api/selection` · `PUT /api/profiles/{id}` · `DELETE /api/profiles/{id}` | **retired** — multi-profile management is gone: there is nothing to select (the store holds ONE profile), no rename (the recovery path is a re-import) and no delete. These paths get the host's unknown-route answer — desktop **405** with an empty body (goldens `selection-gone` / `profile-update-gone` / `profile-delete-gone`), Android **404** `no route <method> <path>`. The same answer covers `POST /api/profiles` (the create route never existed; golden `profile-create-gone`): profiles come only from `POST /api/import` / `/api/import-link` |
 | `GET /api/gateways` | `{gateways:[{nodeIdHex,name,overlayIp,overlayIpv6,version}], activeGateway}` — the exit-nodes currently advertised in the mesh (live snapshot; empty when disconnected or none present) and which one is routing traffic now; `overlayIpv6` is the gateway's /128 overlay IPv6, null-omitted on a v4-only member |
| `POST /api/diag/run` | runs the layered diagnostics suite synchronously (≤ ~20 s) against the live app → `{runId,startedUtc,durationMs,layers:[{layer,checks:[{id,title,status(pass\|warn\|fail\|skip),detail,hint?,durationMs}]}]}`; concurrent second run → **409**; completed checks stream as SSE `diag-progress {runId,checkId,status}` frames — the `runId` is the report's own, so the SPA drops the frames of a run whose report it has already rendered — [diagnostics ("doctor")](../features/observability/diagnostics-doctor.md) |
| `GET /api/diag/last` | the cached last report, or `{never:true}` before the first run |
| `POST /api/diag/trace` · `GET /api/diag/trace/report` | the [route trace](../features/observability/route-trace.md). The POST takes `{url}`, really requests that http(s) URL through the live session and answers the `RouteTrace` JSON: DNS, prediction, observed engine verdict, probe, hops and verdict `ok\|blocked\|problem`. A bad URL is **400**; not connected, an exit node, a trace already running or a host without the desktop diagnostics seam is **409**. Steps stream as SSE `trace-progress {step,status}`. The GET returns the last trace as the Markdown attachment `idnet-trace-<stamp>.md`, or **404** before the first trace |
| `POST /api/diag/reset-network` | the manual network-settings reset — the Diagnostics → Network settings card's action, running exactly the shared `NetworkReset.Run` sequence the CLI's `cleanup-routing` runs. **200** `{ok,leftovers,detail}` is the verified verdict after the drain: `ok` false + `leftovers` true still means the run happened, and `detail` is the sentence the card shows verbatim (`network settings reset — routes, firewall rules, the exit-node NAT and the DNS override were removed.` / `idnet network state is still present — the reset was not permitted (run the client with administrator rights).`). **409** `{error}` is a refusal that drained nothing: the tunnel is not idle (`disconnect first — network settings are reset only while the tunnel is down`), a connect desire stands (`the client is set to reconnect — press Disconnect first`), or the host cannot reset at all (its `platform.networkResetReason` verbatim, e.g. Android). The probe behind `ok` re-reads the kernel on Linux only, so on macOS/Windows `ok:true` is best effort (the platform's teardown contracts never throw and nothing is read back); the run also lifts a standing leak guard and pushes one state frame, so the hero stops claiming it stands. Token-gated like every client route; goldens `reset-network-ok` / `reset-network-unauthorized` |
| `POST /api/import` | raw body = one-time config JSON → 201 `{profile}` — a `ProfileView`, like `GET /api/profiles`: the imported config carries the device's private key, but the answer has no `nodeKeyHex` (pinned by `import-config-ok.json` — the `updateSignPublicHex` field it also kept out left the profile with); 400 on parse errors |
| `POST /api/import-link` | `{ "url": "http://…/join/…" }` → fetches the config (burning the link), imports → 201 `{profile}` as a `ProfileView` (same shape as `POST /api/import`); 400 with the fetch/parse error (404 link → "expired, already used, or unknown") |
 | `GET /api/logs` | no filter params and no `sort=newest` → `{lines}` — legacy ring buffer (500 lines) snapshot, mirrored to stderr (the journal). With any of `from`/`to` (inclusive UTC ISO), `level` (floor, `debug\|info\|warn\|error`), `levels` (comma set of the same tokens, wins over the floor; `levels=debug` = diagnostics only), `q`/`qnot` (substring match/exclusion, `ci=1` case-insensitive, `re=1` makes q a message-only regex) → `{entries:[{tsUtc,level,message}]}` — rows from `<config dir>/idnet.db` merged with the live ring, deduped, chronological, capped by `limit`; `sort=newest` answers newest-first pages `{entries,truncated[,nextCursor]}` (`cursor=<token>&sort=newest` resumes "load older"; works without other filters too); entries' `level` is `debug\|info\|warn\|error`; bad param → 400 with `bad '<param>' — …` (e.g. `expected debug\|info\|warn\|error`) — [logging](../features/observability/file-logging.md) |
| `GET /api/logs/download` | streams matching rendered lines as a `text/plain` attachment `idnet-client-<utcstamp>.log` (same filters; `sort/limit/cursor` ignored; ~64 MiB cap then a `[truncated at 64 MiB]` line; Android buffer-only still streams the ring part) ([logging](../features/observability/file-logging.md)) |
| `GET /api/logs/archive` | same content gzipped: `application/gzip`, attachment `logs-<utcstamp>.log.gz` (same filters). The Logs page's archive button sends exactly the committed Search filters (paging params never ride on an attachment) and saves it as `idnet-client-<stamp>.log.gz` |
| `GET /api/logs/level` · `PUT /api/logs/level` | `{level, source}` — effective token + deciding source (`flag` > `env` > `settings` > `default`); PUT `{"level":"debug\|info\|warn\|error"}` applies through the shared level switch immediately (ring + store), persists to `<config dir>/settings.json` when one is wired (not on Android — switch moves for the run only), answers the GET shape with `source:"settings"`; bad/malformed body → 400 `bad 'level' — expected debug\|info\|warn\|error`. A startup flag/env stays the hard override for this boot — the UI warns about it |
| `POST /api/logs/clean` | deletes stored rows strictly older than **7 days** (no body) → `{olderThanDays:7, deleted[, oldestUtc, newestUtc]}` (bounds of what was removed, null-omitted when nothing matched); no store attached (Android posture) → zero answer, never an error. The Logs page previews first (bounded query + confirm dialog) before POSTing |
| `GET/PUT /api/routing` | machine-local routing settings: `GET` returns the routing.json slots — `rules` (`[{id,kind,match,action,nodeId,enabled}]`, always in order, `local` rows leading) and `default` (`null`/`""` = auto, else a node id, `"local"` or `"block"`) — the ONE routing policy — plus `transport` (`"udp"`/`"tcp"`), `direct` (`"lan"`/`"off"` — the LAN-direct lane) and `leakGuard` (**bool**, the leak-guard opt-in — off by default) — and NO `observeDns` slot (the capture flag left the persisted shape — observation rides domain-row presence) — and NO DNS slots at all (the old `dnsMode`/`dnsProviders`/`systemDns` keys are gone: DNS egress is FIXED — forwarding through this device's detected resolver — there is no stored choice to mirror and no UI display left for the detected servers); `PUT` merges per key — present slot sets, absent keeps, an invalid value is a 400 with nothing saved — and answers **the whole GET body** (the editor re-keys its draft straight from it); `rules` is a wholesale table replace, `default` the same tri-state (present sets — null/`""` clears to auto; absent keeps); table rows go through ONE merged store call under the lock (`MergeRules` — row matrix: a gateway row names a node — an `ip` row may name one too — only a gateway row carries `nodeId`; unique ids; `local` rows first; a `block` row needs the tunnel default; one enabled row per app) and, for `app` rows, the host checks before that: `app → block` where flows cannot carry apps (`AppExitNodesUnsupported` — “and a “block” row for an app needs exactly that flow identity”), `app → local` where `AppLocalUnsupported` (the exact HostApps wording kept), a `/…` id where `AppPaths` is false, and every id stored in the platform's canonical form (`IClientPlatform.NormalizeAppId`: macOS resolves a path to its real path and refuses a missing one); `transport` shapes the NEXT connect only; a `transport` other than the string `udp`/`tcp` is a 400; a present non-boolean `leakGuard` is a 400 (`leakGuard must be a boolean`), present boolean sets the opt-in and absent keeps it; the retired `dnsMode`/`dnsProviders` keys are IGNORED WITHOUT ERROR (an old UI or script sending them changes nothing; the fixed forwarding behaviour needs no input), and so is a retired `observeDns` key (same contract, nothing left to set); unknown keys are ignored, with deliberate exceptions: present RETIRED routing keys 400 BY NAME naming the replacement (`localSubnets`, `exitNodes`, `internetFilter`, `appRulesEnabled`/`domainRulesEnabled`, `groups`/`appGroups` — the store drops those keys from files written by older builds, so an old SPA or script must learn the replacement, not silently lose its write), likewise the DoH keys (`dohProvider is retired — send dnsProviders…`, likewise `dohProviders`); the [route mode](../features/exit-routing/full-tunnel.md) `routeMode` key and the removed advertised-LAN slot still load as absent and vanish on the next save. Persisted to `routing.json` |
| `GET /api/apps` | `{apps:[{label,package}]}` — the per-app picker's candidates, answered only while the host registered an app inventory (`platform.apps` true): Linux lists the visible `.desktop` applications (`package` = the desktop-id), Android its launchable packages, macOS the `.app` bundles of the Applications folders (`package` = `CFBundleIdentifier`, [macOS client](macos-client.md#app-groups-app-identity-and-the-local-relay)); everywhere else (Windows, a cgroup v1 Linux host) a **404** `this platform has no app inventory`. Enumerates only — the selection lives in the routing table’s `app` rows (`PUT /api/routing`) |
 | `POST /api/routing/check` | the table's dry run, **nothing persisted**: body `{rules:[{id?,kind,match,action,nodeId?,enabled?}], default?, app?, domain?, ip?}` (the unsaved working set and the query to ask it — an `app` id, a `domain` name and/or an `ip`, they compose) → 200 `{errors:[{index,message}]}` — per-row problems from the SAME merged validation the save path runs (store matrix + host matrix, indexed into the draft as sent; a probe `ip` that is not an address answers `index:-1`) — and whenever a probe was asked also `match: {rowIndex,action,nodeId}` — the first valid ENABLED row the composed query hits in table order (disabled rows never match; an invalid row never matches), `rowIndex` into the draft, `null` when nothing answers; no probe → no `match` key. 400 on bad JSON |
| `GET /api/temp` · `POST /api/temp/clean` | the temporary-files inventory: GET answers `{totalBytes, totalCount, items:[{id, label, root, bytes, count}]}` over the three debris classes the client declares — **downloaded updates** (`idnet-update-*` in the effective temp dir, the `UpdateService`'s own names + live paths), **crashed-update binaries** (`<exe>.new`/`<exe>.old` next to the install), **abandoned settings writes** (state-dir `*.tmp`) — one shared `IdNet.Core.Maintenance.TempFiles` scanner with the start sweep (`SelfInstall.SweepUpdateArtifacts` reclaims `idnet-update-*` older than 1 h at every desktop start), live work (in-flight download, the staged artifact) never listed or deleted; POST clean deletes the report's exact selection → `{freedBytes, removed, failed:[{path, error}]}` — refusals (foreign `/tmp` files, the parked `<exe>.old`) report per entry, never throw. Both are pure disk walks behind the loopback token — the Storage sub-tab loads once and reloads after a clean, never polls. Rendered by `#/diagnostics/storage` (kit `TempFilesPanel`); goldens `temp-report.json` / `temp-clean.json` pin both bodies; the same wire shape is now also wired on the server (its own debris classes, Maintenance card) — [client self-update](../features/client-updates/client-self-update.md#temporary-files--size--clean) |
| `GET /api/events` | SSE: initial `state` snapshot (plus a `stats` snapshot when a session is live), then `state` on every transition, `presence` (`joined`/`name`/`overlayIp`) on joins/leaves, `log` on each new line (frame is now `{line, level?, tsUtc?}` — the legacy rendering plus the entry's severity token and canonical UTC stamp; an empty buffer still sends just `{ "line": "" }`), `stats` on every change worth showing (~1 Hz while a session is live — the frame is the same snapshot `GET /api/stats` serves, live-source fields included: a `ping` key appears once the heartbeat has round-tripped and an `exitPing` key once an exit probe has (each omitted while absent)), `update` whenever the self-update service's observable state moves (offer landed / error set-cleared / reset — the staged/downloading phase also flips, so the panel swaps its Download↔Install button off the pushed frame) carrying the current `GET /api/update` snapshot — the Updates panel (`UpdatePanel`) refetches on it instead of waiting for its 10 s poll, which stays as fallback while SSE is down; 15 s `: ping` keepalive |

The SPA is a **single generated file** — `Web/static/index.html`, a React 19 + TypeScript + Vite bundle (JS + CSS inlined
by `vite-plugin-singlefile`) built from sources under `src/IdNet.Client.Core/Web/ui/`; it replaced the hand-written vanilla
`app.js` + `style.css` in 2026-10 (a 1-for-1 behavior port that keeps every element id). It is served from **embedded resources**
through a flat catch-all route (no traversal) so the single-file publish stays intact; the token rides along as a `?token=`
query parameter, which the UI consumes on load. The page splits into **four views** behind a nav bar — **Connection**, **Traffic**, **Devices**, **Diagnostics** (`store.ts` `PAGES`; the six views minus Profiles — the Profiles page is retired, one profile per device, and the DNS page is retired (DNS egress is fixed — [client DNS egress](../features/system-dns/client-dns-modes.md)), landing the four-view shell; Statistics and Logs are Diagnostics sub-panels; the Traffic view keeps its original id `routing`, the Devices view was re-identified `firewall` → `devices` (the retired `#/firewall` lands on it), and `#/profiles` and `#/dns` redirect to `#/connection`, so old deep links stay live) —
**Connection** (the hero `ConnectionHero` — the state + the ONE `#toggle` primary action (`Connect with <stored>` on a re-import-mid-session switch), the metric tiles (Download / Upload / Ping / Overlay IP + the Exit-ping tile while an exit RTT is measurable), the rates spark, the `#hero-exit` route chain naming the exit target for any connected state and the `#hero-run-diagnostics` utility — and below it, the settings card `ConnectionSettings` carrying the machine-wide lines: the `#transport-select` UDP | TCP selector, applied at the next connect, and the Leak-guard Switch (`#leak-guard-switch`, off by default — "Blocks plain internet while the tunnel is the intended path — armed at the next connect, until Disconnect"; a toggle PUTs `{leakGuard}` and rides the reconnect banner's `leak guard` reason while connected; hidden on Android where `platform.leakGuard` is false); the "Exit node" `SettingRow` — the target picker for unmatched traffic (connected or not): "auto (first available)", the exit-nodes, and "this device (direct)" where the host can route per destination or per app, while `#gateway-status` / `#gateway-local-hint` / `#gateways-empty` stay dim hint lines in the same row with a collapsed "how it works" Hint — a one-liner ("The tunnel decides in a fixed order — app groups, then domain rules, then the target picked here — the whole explanation lives on Routing → Traffic rules") plus this pick's own apply sentence (the Traffic rules hint is the single owner of the full order) — with one exception: the exit-node target is named **once per screen**, so while the hero names the exit in its chain — the shared `utils.heroExitLine` rule: connected, non-empty `gatewayStatusLine` — the card's `#gateway-status` renders nothing, and it keeps its single copy only for what the hero cannot show: idle frames and connected frames whose exit line is empty; a pick PUTs the table `{default}` — the Traffic page toolbar's Default picker writes the same slot — and applies at the NEXT connect (the session's target is frozen at connect; a saved change while a session runs rides the shell's reconnect banner). There is no separate Exit Node card any more and no connect bar — then the device's one profile, the static ProfileCard (`#profile-card`: the name, `host:tcpPort`, the In use / Next connect / network / server-key badges and the `#reimport-cfg` "Re-import config" button — the only edit door — the Profiles page and the profile pick/rename/delete management are gone) and the always-visible Updates panel; at first run (zero profiles) the page is the onboarding block instead: the single "import config" CTA plus where the one-time JSON comes from (`#profiles-empty` / `#profiles-empty-import`), while the setting lines wait for the first profile (the import entry point is exactly once per state). The app assignments are `app` rows of the one table; its toolbar Default picker is the second face of this same target. The Routing page's table stays EDITABLE everywhere (the page-level `#routing-inert` banner is kept for the hosts without per-destination routing: on Android the `app` rows steer the tunnel, the `domain`/`ip` rows are kept and not applied), **DNS card** — GONE: DNS egress is FIXED (forwarding through this device's detected resolver), so the mode selector, the forwarder chain editor and the Connection card's DNS line left the SPA entirely — there is no DNS UI any more (the page the card lived on is already gone); see [client DNS egress](../features/system-dns/client-dns-modes.md), **Traffic** (view id `routing`; the ONE rules table — the DNS-observation sub-tab is retired with the capture surface, so the page has no sub-tabs any more; the local-subnets section is retired (its behavior is the seeded `ip → local` row); the inert-state notice is ONE page-level `#routing-inert` banner — see [SPA architecture](#spa-architecture-webuisrc)), **Devices** (view id `devices` — the retired `#/firewall` bookmark lands here through `store.ts` `LEGACY_PAGES`; a **pure peer list** — the Access rules and Port forwards cards and the row's block/unblock toggle are gone and every port to every peer is open (allow-all, no configurable exceptions, see [mesh-access](../guides/mesh-access.md)), and the page is the page head, the search box, the all/online chips, the "online first" sort and the peers table — no rule cards, no row actions, client-only choices kept in localStorage; the peers table names each device ONCE — display name with the dns name's part beyond it as a dim mono suffix, the full dns name instead when it is not an extension of the name, a nameless peer just its dns name or the short hex + `…`, and no separate "dns name" column (search still matches dns names at the data level); the **overlay ip** column fits a full IPv4 and its cell IS the copy control — the address as kit `CopyButton.copy-plain` text, click copies it and flips to "copied" ("—" stays plain when the peer has no address), and the old `ip` and `ssh`/`dns+ssh` copy buttons (with the `ssh user@…` command copy) are gone; the columns are **name / overlay ip / status** — the name cell carries the exit/LAN badges (the grey tcp badge) and the version, the status cell the online/offline badge; the rule's node cell and the add-rule modal's "all nodes" switch (the kit `Switch`) is gone with the Access rules card),
**Statistics** (Diagnostics sub-tab `#/diagnostics/stats`, its `#page-statistics` root id kept; the session's traffic counters — the live ↓/↑ rate is hero-only: the `#st-rx-rate`/`#st-tx-rate` pair left this screen, `.stats-speed` carries the `#st-uptime` alone; the page opens with totals — a live session's four tiles above the lifetime stack (the page's own duplicate rx/tx sparkline is gone — the hero
keeps the only one — the all-time totals as short labelled mono lines under `#cum-line` (one packed wall
before), the drop
history, plus a "clear" button that resets the persistent journal; while no session has ever run — stats frame arrived,
no live session, `cumulative.sessions` 0 — the four traffic tiles give way to the kit `EmptyState` `#stats-empty`
("no sessions yet — the traffic tiles fill in once the first session has run."); while a session runs its tiles open the page from the first live session on, and a DOWN tunnel opens with the lifetime stack instead of four "—" tiles — the dash tiles render no more while the session is over, the `#st-uptime` "tunnel down" line explaining the state), **Updates panel** (`pages/updates/UpdatePanel.tsx`, the always-visible `#updates-card` — the LAST panel on the Connection page: one state line (the live offer with Download → Install, "Up to date", or the error wording), ONE `#check-update` button (`POST /api/update/check`), the `#update-last-check` outcome line and the desktop-only auto-update switch; its 10 s `/api/update` poll and the SSE `update` refetch keep it fresh — the contract is in [client self-update](../features/client-updates/client-self-update.md). The `UpdatesCard` (collapsible summary state line, Update sources section) and the Connection nav "new" chip (`UpdateBadge` over a store `updateAvailable` mirror) are gone; the cross-tab hint that remains is the header's `older` flag (`StaleBuildFlag`))

**Storage** (Diagnostics sub-tab `#/diagnostics/storage`: the kit `TempFilesPanel` over `GET /api/temp` — the temporary-bytes total plus one row per debris class (downloaded updates · crashed-update binaries · abandoned settings writes) and a confirm-gated **Clean** (`POST /api/temp/clean`, a freed-size toast naming what refused); lazy-loads on the sub-tab's first open, reloads after a clean, never polled — [client self-update](../features/client-updates/client-self-update.md#temporary-files--size--clean)), and **Logs** (Diagnostics sub-tab `#/diagnostics/logs`, `pages/LogsPage.tsx` — the same shape as the server admin Logs tab; the kit `Card` rides the Diagnostics page: `#page-logs` keeps its card geometry while `.page` is the Diagnostics root): the shared management strip (`LogManagement`, `@idnet/ui`'s `src/logconsole/` P6) — log-level selector (`GET /api/logs/level` at mount, hidden when the read fails; PUT on change adopts the answer; `#logs-level-source` badge + flag/env re-assert warning), **download .log** / **download .gz** of the committed filters (`/api/logs/download` → `idnet-client-<stamp>.log`, `/api/logs/archive` → `idnet-client-<stamp>.log.gz`; the strip offers a `saveBlob` host hook that runs on the fetched blob first — this page wires it to the transport's `downloadBlob`, so on Android the bytes reach disk through the shell bridge and the anchor click the WebView drops is skipped; desktop/browser resolves false and the anchor path runs as before — [file logging](../features/observability/file-logging.md)) and clean-older-than-7-days (bounded preview query → accessible confirm dialog naming count + oldest doomed line → POST → deleted-count toast) — above ONE shared LogConsole against the client's own `/api/logs`: level facets, contains/exclude + ci/re filters, preset time chips, match highlighting with n-m navigation, newest-first pages (every request carries `sort=newest`) with load-older cursor paging, and a follow toggle polling every ~2 s with the console's committed search kept (`levels`/`q`/`qnot`/`ci`/`re`/`to`, `sort=newest`, `limit=200`) and `from=<newest ts>` advanced to the newest loaded row (no committed search → the plain `from=<newest ts>&sort=newest&limit=200`); a **committed** search whose loaded page comes back empty adds a
 dim `no entries match — relax the filters.` line (`.log-console-no-match`) — never together with the error line or the truncated notice, and
 never on an uncommitted empty load ([logging](../features/observability/file-logging.md)). The console lazy-mounts on the logs sub-tab's first visibility and then stays mounted across sub-tab and page switches; the retired `#/logs` / `#/logs/search` bookmarks still land here, rewritten in place with the `?…` query kept ([logging](../features/observability/file-logging.md)). All views share one SSE stream, so stats and peer
updates keep flowing while another page is shown; every page stays mounted and is only class-hidden, so form drafts survive
navigation.

**Network settings** (the checklist sub-panel `#/diagnostics/checks`: below the checklist Hint sits the `#diag-reset-panel` card — the manual remedy a stranded host needs (stale routes, a firewall rule or the exit-node NAT a killed process left behind, plus the system-DNS override) and the UI half of `cleanup-routing`, running the same shared `NetworkReset.Run`. Its danger button `#diag-reset-network` confirms first (kit `useConfirm`: the dialog names exactly what is drained — routing rules, firewall rules and the leak guard, the exit-node NAT, the DNS override — and what is kept: profiles, keys, logs, temporary files and the service), then POSTs `/api/diag/reset-network` once; the answer's `detail` lands in `#diag-reset-result` (`aria-live`) and toasts (a clean verdict appends "run the doctor again to verify", an `ok:false` verdict keeps its administrator-rights sentence verbatim). The card exists only where `/api/state.platform.networkReset` is true — a desktop host holding the privilege its teardown needs; Android answers false with its VpnService reason and an unprivileged desktop with its root/administrator sentence, so no card renders there. The button is live only while `state` is `idle` (otherwise the dim `#diag-reset-blocked` line says "disconnect first"), and the host itself also refuses a standing connect desire with its 409 — a drain under a wanted connection would tear down routing the desire still owns.

At ≥1200px **no view uses a two-column grid any more** — the grid's last user was the old Firewall page's
Access rules + Port forwards cards, and the grid rules came out of `style.css` with the page; the block's last
rule, the retired connect bar's sticky one, is gone, so the client's `style.css` carries no ≥1200px rules at all.
Connection, Traffic,
Devices, Logs, Statistics and Updates all keep one centred column (below 1200px everything was already single-column).
Tablets and phones get their own zones — see
[Responsive layout](#responsive-layout-phones-tablets-touch).

Canonical UI wordings (the glossary sweep, pinned by `__tests__/glossary-sweep.test.tsx`): pickers and mirrors read
**"this device (direct)"** and **"auto (first available)"** (exported once as `utils.ts` `LOCAL_OPTION_LABEL` /
`AUTO_OPTION_LABEL`), the Routing rules column and every related label say **"exit node"** (never "gateway" as a
visible word), the table’s add buttons say **"+ app row"** / **"+ domain row"** / **"+ ip row"** (never "+ pattern"), the app picker’s own title stays **"+ add app**", and the token gate's submit reads
**"Sign in"** (the gate authenticates, it connects nothing — the kit `TokenGate`, so in both SPAs).
A refused token reads **"token rejected — enter a valid token"** on the gate (`api.ts` `TOKEN_REJECTED`; a 401 throws that
wording as `TokenRejectedError`, never the raw `"unauthorized"`), and a candidate token — typed, or from a `?token=` link — reaches
`localStorage` (`idnet.client.token`) only once the host accepted it: a mistyped token or a stale link never overwrites
the token an earlier sign-in stored. The stored
token is forgotten **only on a 401**: `enter` splits
its catch on `TokenRejectedError` — the rejection forgets the stored copy only when it IS the candidate (the stored-token
boot path that just failed) and leaves a rejected new candidate to the user, while any other failure (a restarting host's
5xx, a dropped request) is not about the token at all — the stored copy stays, the gate reads
**"cannot reach the client — retrying (<reason>)"** (the host's failure text as the reason) and the same attempt runs
again on the live stream's own backoff ladder (1 s, doubled per failure, capped at 30 s — `SSE_RETRY_MIN_MS` /
`SSE_RETRY_MAX_MS`; the live-stream recovery paragraph below documents the same steps). A session that
landed resets the ladder and a rejection starts none — the next sign-in begins at the first step — and a gate submit,
logout or unmount cancels the pending retry.
**Live-stream recovery** (the server SPA's approach): `GET /api/events` rides the browser's own
`EventSource` reconnect, but a non-200 answer (a proxy 502 during a restart) makes the browser give up — `readyState`
`CLOSED`, no native retry. The shell then waits one backoff step (1 s, doubled per failure, capped at 30 s), probes the
token once with an authenticated `GET /api/state` (its frame re-baselines what the stream missed) and reopens the stream
only when the probe passes; a 401 probe bounces to the gate, any other failure waits the next step, and an open stream
resets the ladder — the header indicator goes back to "live" instead of saying "retrying" until a reload.

### SPA architecture (`Web/ui/src`)

> **Current shell:** four first-level views — Connection, Traffic, Devices, Diagnostics — with a two-column Connection page (settings left; Profile/Updates right), an always-visible inline Updates panel (state line + `check`, `Install` while an offer stands), no Capture/Advertised-LANs UI and no Profiles or DNS view: the device's ONE profile renders as a static ProfileCard on Connection (name + `Re-import config`), DNS egress is FIXED (forwarding through this device's detected resolver; nothing to configure), the Traffic page is the rules table only (the LAN-bypass `ip → local` rows are edited in that ONE table, whose save inherited the card's next-connect `subnets` signal — see [routing-settings](../features/exit-routing/routing-settings.md#behavior)), and the Devices view is a pure peer list (no access-rule or port-forward cards). The narrative below describes an older shell where it says four tabs, a profiles table, DNS/Updates cards on Connection, Capture/Advertised LANs, or a fixed connect dock; the current structure is documented in [control-center-shell](../features/client-web-ui/control-center-shell.md).

- **Shared kit (`@idnet/ui`; nav strips; full adoption).** The app is one of three
  npm workspaces of the root `package.json` (with the server SPA and `packages/ui`) — deps install once at the repo
  root (`npm ci`, single root lockfile). `packages/ui` (`@idnet/ui`, source-only) is the **only** home of web-UI
  primitives: `themes.css` (the one token home — dark `:root` default, OS light via `prefers-color-scheme`, `data-theme`
  pins any subtree; the spacing/type/radius scales and `--w-card: 480px`), `ui.css` (every shared component
  rule, zoned base/type · token gate · header + `.net-head` · table · card/modal · toasts · nav strip + compact ☰ menu ·
  Sparkline · P1 atoms · forms · P3 status · P4 containers · P5 overlays (the shell renders off the gate/header rules)), `responsive.css` (the compact/medium/touch layer) and `components/` + `logconsole/` +
  `format.ts`. The primitives arrive by family: **atoms** (`TableWrap`, `Text`, `Hint`, `Icon`/`IconButton` + the icon
  set, `CopyButton` + `copyText`/`useCopyText`, `MonoBlock`, `ChipGroup`, `Spinner`, `ModalFooter`, `EmptyState`, plus —
  **`ShaCell`**, the sha-256 table cell: a 16-char mono
  prefix + `…` and a **copy** button titled "copy the full sha-256" that puts the whole 64-char hash on the clipboard
  through kit `copyText` (`execCommand` fallback included) while the full hash is never rendered as text; with `onCopied`
  the button stays quiet and the callback fires only once the write actually landed (the admin Backups table's
  `sha-256 copied` toast — the Downloads table and the public `/downloads/` page that also used it are gone),
  without it the label flips to "copied" for 1500 ms itself. It replaces three inline copies — the two admin tables and the public page's `CopySha` — and `CopyButton` also has the kit ui.css variant **`copy-plain`**, rendering it as plain copyable text (borderless, no padding, dotted dim underline, solid on hover/focus) — the devices peer overlay-IP cell),
  **forms** (`Select`, `Textarea`, `Checkbox`, `FieldRow`, `SettingLine`, `ReadOnlyLine`, wider `Field` — the kit owns the
  select/textarea control box at element level, so no app stylesheet carries an id- or bare-element sizing rule for them), **status** (`Badge`
  flat with the `neutral|accent|warn|err` tones, `ApplyBadge`, `Dot` + `ConnState` CSS discs, `StatTile`),
  **containers** (`Card` — with the `page` variant and `element="form"`, `Section`/`Section.inset`, `SectionHead`, and
  the table family `Table`/`Th`/`Tr`/`Td`/`TrSection`, which **emit the compact-card contract themselves** —
  `class="rt"`, the ARIA roles and `td[data-label]` — so no app file writes those attributes by hand), plus — **`RowsGrid`/`RowGrid`/`RowSpan`** and **`GridToolbar`** (the layout grid, see its contract below), **overlays**
  (the canonical `Modal` with the client's a11y set, `ConfirmProvider` + `useConfirm`, `Toasts` + `useToasts`,
  `Overlay`, `Banner`) and **shell** (`AppHeader`, `TokenGate`) — plus `NavBar`, `Button`/`Input`/`Field` and
  `Sparkline`, which both apps' own rate and history charts now render through (the client's store-bound
  `components/Sparkline.tsx` and the server's hand-rolled `Spark` are gone). Every divergence resolves to one
  look — the 480 px card behind `--w-card`, flat badges, frameless tables (`th`/`td` on spacing tokens, no `th`
  background, the server tabs wrapped in `Card page`), the client's `.net-head`/`header` token metrics, the client's
  toast behaviour for both apps (4.2 s info, `×N` folding, sticky errors, `aria-live`) and light-aware `join`
  page (its `downloads` twin is gone). Three kit rules both apps inherit: `.mono` (and every `td .mono` cell) carries
  `overflow-wrap: anywhere`, so a raw hex, a 64-char key or a connection string wraps inside its cell instead of widening
  it; the token gate is `min-height: 100%`, not `height` — a card taller than the viewport (640×360 landscape with the 2FA
  keyboard open) now stretches the gate and scrolls, so the centred top is never unreachable; and the coarse-pointer tap
  sizing extended to every `details > summary` (not just `details.hint`) plus plain `a[download]` / `a.ghost` anchors
  (see [Touch sizing](#responsive-layout-phones-tablets-touch)). `main.tsx` imports `@idnet/ui/themes.css` → `@idnet/ui/ui.css` → `@idnet/ui/responsive.css` (the LogConsole
  family carries its own component-local `LogConsole.css`) → `style.css`, which keeps page layout plus client-only
  extras (`button.big`, the hero, statistics, diagnostics, the id-specific compact block)
  and shares **zero** byte-identical rules with the kit sheets — the surviving same-selector rules are documented host
  margins/gaps (`.sparkline`, `.row-actions button`). `@shared` (`src/IdNet.WebShared`) is **gone**: its folder, its
  Vite/tsconfig alias and its wiring test were deleted when the LogConsole family moved into the kit. One
  **local Storybook** renders the kit at the repo root (`npm run storybook`, :6006) with **exactly one `ui/<Name>` entry
  per primitive — 44 titles**, every state checked under both toolbar themes, no Client/Server twin entries — not
  published, no CI. The rule that keeps it that way (and the migration recipe) is in `packages/ui/README.md`: one
  primitive renders one look, a difference is a variant in `ui.css` or it does not exist, app-side geometry overrides of
  a kit component are forbidden, and the shared class hooks (`btns`, `rt`, `btn-label`, `data-label`, `.chips`/`.chip`,
  `#modal`/`#modal-card`, `#confirm-*`) rename only together with `responsive.css` and both sweep tests.
- **Layout-grid contract — one rhythm, one row grid, one footer.** Both apps were audited control-by-control and every labelled row, control toolbar, table action column and modal footer now rides a kit contract. **Rhythm:** the only spacing is the type scale's sibling `--s1…--s6` (4/8/12/16/20/24 px) — each app's `__tests__/layout-grid-sweep.test.tsx` fails on any raw-px `margin`/`padding`/`gap` in `ui.css`/`responsive.css`/app `style.css` unless the value is `calc()`-documented; the audit's ~93 raw values are tokenized and **both allow-lists are empty** (the array stays so a future one-off is a named, reviewable entry), and the rules the migration rests on are pinned by text (jsdom has no layout). **Width scale** (`themes.css`): `--w-field: 560px` caps a stacked form, `--w-control-min: 220px` … `--w-control: 340px` bound an inline control via the kit `width: clamp(min, 100%, max)` rule — form-context controls (inside `.field`, a `.check` line) escape it, and the grid tracks it sat in were tightened to `minmax(0, 1fr)` so the clamp resolves against the track, not the viewport. **Labelled rows:** the kit `RowsGrid`/`RowGrid`/`RowSpan` render `.rows-grid` — a `max-content minmax(0, 1fr)` label/control pair (cells `row-label`/`row-cell`, `row-span` for full-width notes) collapsing to stacked lines in the compact zone; a raw `<label>`+control pairing OUTSIDE a contract wrapper (`.rows-grid`, kit `.field`/`.check`, `.grid-toolbar`, or the Exit-node setting's `.conn-setting` line) is a sweep failure — the client sweep walks the rendered Connection/Routing/Devices screens for exactly this. **Control toolbars** (a filter + fixed controls, a count + pager): kit `GridToolbar` — one stretching cell marked `.gt-fill` on the single 1fr track, every fixed control its own `max-content` cell, `.gt-center` for centered count rows — so a longer input value or wider option never drags the neighbours (the drift class). **Table action columns:** `td.row-actions` is the kit's right-anchored `grid-auto-flow: column; grid-auto-columns: max-content` track — buttons AND row-level `<a>`s direct cells, no per-app spacing; compact converts it to the card action bar. **Modal footers:** kit `ModalFooter` renders the `.btns` contract — the PRIMARY action is the last button, the error `<p>` (props `error`/`errorId`, paired with `aria-describedby` on the action that owns it) is pinned to the row's left via `order: -1` though it is written last — enforced across the proxy/security/backups/add-device/rename footers (the downloads footer is gone). `.net-head` centers (`align-items: center`, not baseline) so bordered button boxes share the title's line. The server twin of the sweep pins the same rule texts plus the `MeshStatusView` URL row and the `#clients-page` toolbar markup.
- **Nav strips (`NavBar`).** One dumb presentational component, `App.tsx` rendering the single
  `<NavBar items={NAV} … menu menuInto={headerEl}>` whose canonical strip is
  `nav.tab-bar > button.tab[.active][aria-current=page]` (the old `nav#navbar` markup and the `TabBar` vocabulary props
  are gone, the class names stay as styling/test hooks, the `data-page` attrs ride via per-item `attrs`, the Routing
  `UnsavedDot` badge via `badge`), the Routing AND Diagnostics sub-tab strips being the same component in `role="tablist"` mode (Checklist | Statistics | Logs over `#diag-panel-<sub>`; the fourth tab **Storage**)
  (`tag="div" className="subtabs"`, buttons `role="tab"` + `aria-selected`, no `aria-current`), and `menu`/`menuInto`
  adding the compact ☰ toggle + backdrop + sheet portaled into the `<header>`; the host keeps page + hash wiring (the
  page menu is covered under [Responsive layout](#responsive-layout-phones-tablets-touch)); in the 600–820 px medium zone the strip scrolls horizontally instead of clipping the 8-item client nav (`overflow-x: auto` on `.tab-bar`, `flex: none` on the tabs, in the kit `ui.css`).
- **Selector store, no whole-app re-render.** The state lives OUTSIDE React state: `store.ts` `createStore(reducer, init)`
  (synchronous `dispatch`, subscribers notified only when the reducer returns a new state object) and
  `useStore(selector, isEqual = Object.is)` on `useSyncExternalStore` — each component subscribes to exactly the slices it
renders, objects compared with `shallowEqual`. A 1 Hz stats frame re-renders the sparklines, the rate counters and the
   ping / exit-ping tiles (the hero's tiny subscribers), not the hero itself, the traffic-rules table, the settings
   card or the profile card; a state frame re-renders the exit-node picker, not the settings card or the profile
   card; a log line re-renders only Logs.
  `__tests__/render-isolation.test.tsx` pins this against the LIVE components — the hero (`ConnectionHero`, the
   "hero" counter) and the settings card (`ConnectionSettings`, "connCard") count their OWN renders and every zero is
   preceded by a mounted check, so a counter that never ran can never pass silently (the counters used to wrap
   the never-mounted `StatusHero` and never registered the settings card at all). The shell (`App.tsx`) subscribes
   only to auth/page/connection-liveness/version.
- **Stable context.** `ClientCtx` (`client.tsx`) carries only identity-stable members — `api`, `d` (dispatch), `getState()`, `toast` and
  the thunks (`refreshRoutingSettings`, `saveTrafficRules`, `doConnect`, `reconnect`, `copyText`, …) — so providing it never
  re-renders consumers; thunks read the current state through `getState()` at call time instead of closing over it.
- **Export save seam (`transport.ts` `downloadBlob`).** Every SPA-generated file — the Logs strip's **.log**/**.gz**, the Capture tab's export, the Diagnostics page's report — hands its bytes to one seam, `downloadBlob(fileName, mimeType, data: Blob | ArrayBuffer): Promise<boolean>`: it resolves **false in browser mode** (`__IDNET_NATIVE__` absent — desktop, vitest) which is the contract's signal for the caller to run its ordinary object-URL `<a download>` click, **untouched from before** — the desktop download path never changed. In the Android WebView (where anchor taps on `blob:` URLs are silently dropped) it streams the bytes to the shell over the intercepted `__idnet/dl-*` chunked GETs and resolves true only once the shell saved them; a mid-sequence failure aborts the half-saved session and rejects into the caller's existing `download failed: …` toast. The kit `LogManagement` gained the matching optional **`saveBlob?(fileName, mimeType, data): Promise<boolean>`** host prop — the client LogsPage wires it to `downloadBlob`, the server admin host passes nothing and keeps the anchor path; a hook resolving true skips the strip's anchor click entirely. Bridge contract + SAF save target: [Android client](android-client.md#download-bridge-saving-generated-files-on-android).
- **Page / card layout.** Each page file under `pages/` is a thin composition of self-subscribing cards:
  `pages/connection/` — the live composition is
  `ConnectionHero` + `ConnectionSettings` + `ProfileCard` + `UpdatePanel` (the full surface is in
  [control-center-shell](../features/client-web-ui/control-center-shell.md)): `ConnectionHero` (`#status-hero`, the
  mock's single hero surface, one small subscriber per data slice so a 1 Hz stats frame never re-renders the hero
  itself) — the state pulse + large `#status` ("Connected" / "Connecting…" / "Connection lost" / "Not connected"), a
  `Leak guard active` err badge while the guard blocks, `#chip-mode` — the `EXIT NODE` accent badge ONLY while
  `st.exitNode` (the process role; **no mode chip** otherwise — the `Full tunnel` badge is retired) — and the transport
  badge (UDP/TCP); the profile line (the live session's label while connected, else the stored profile's name) id'd
  `#chip-server` ONLY while the live session belongs to a **different** config than the device's one stored profile
  (the "different profile" case is a session that survived a re-import which REPLACED the
  stored profile) — in every other state the ProfileCard is the screen's single render of the server address — with
  the `host:tcpPort` server line under it ("import a config to get started" with none); the `#hero-facts` truth line
  — while `st.leakGuard` is set and the session is not connected the canonical blocked truth ("connection lost —
  internet stays blocked by the leak guard (LAN only); retries continue, press Disconnect to restore") INSTEAD of the
  raw engine line, silent while connected, while a saved Default `block` runs the session
  "internet blocked — LAN only" (felt-truth pattern), else the refused/error line; the session uptime and
  the ONE primary action `#toggle` — the exported `utils.primaryToggle` contract: connected `Disconnect` / a connect attempt in flight an
  ACTIVE `Disconnect` aborting it / the abort executing a disabled `Disconnecting…` / idle `Retry now`|`Connect`,
  reading `Connect with <stored>` while a re-import REPLACED the stored profile mid-session (its click
  connects the stored profile instead of hiding a switch behind a plain "Disconnect"), plus an err-state
  "Disconnect & restore internet" ghost button; while connected the metric-tile row (the kit `.metrics` auto-fit grid
  — Download ↓, Upload ↑, Ping `#hero-ping`, Overlay IP `#hero-ip` + copy, and the Exit-ping tile `#hero-exit-ping`
  appearing ONLY while an exit RTT is measurable — a missing RTT is an honest absence, not a dash), the rates sparkline + legend, and the **route chain**
  (`RouteChain #hero-exit` — "This device → Routing table → Exit node → Internet", naming the exit target for ANY
  connected state: the active gateway's name + overlay ip, "this device · direct" on a local target, the first
  available node on auto) — the hero is where the live target is named, and the card's
  mirror defers to the shared `heroExitLine(st)` rule (`utils.ts`: connected + non-empty `gatewayStatusLine` — moved
  there from the dead `StatusHero` with); the idle/connecting/error shapes say the honest absence ("Direct
  internet — not protected by the mesh", "Negotiating — control link + TUN", "LAN only — internet blocked by the
  leak guard"). The `#hero-run-diagnostics` utility button rides the chain's row in every state: it
  navigates to `#/diagnostics` and hands the run over through the one-shot store flag (`diag-run-requested` →
  `diagRunRequested`, cleared first, then run by `DiagnosticsPage` when it becomes visible — the SSE machinery is not
  duplicated). A refused `POST /api/connect` decodes through `connectErrors.ts` (only the two stable refusal texts
  map — the `no profile` prefix and the server-key clause) and the `#hero-connect-error` line shows the decoded
  one-liner (the store's `connectError` slice, recorded by `App.doConnect`, clears on the next attempt and on a
  `connected` state frame; the toast stays as before); while idle and not connecting the note reads "Live throughput,
  latency and your overlay IP appear here after you connect." `ConnectionSettings` (`#settings-card`, the kit `Panel`
  "Connection settings · machine-wide") — the machine-wide setting lines from kit controls: the Transport
  `#transport-select` UDP | TCP `SegmentedControl` + static next-connect `ApplyBadge` (applies at the next
  connect); the Leak-guard Switch `#leak-guard-switch` (off by default — "Blocks plain internet while the tunnel is
  the intended path — armed at the next connect, until Disconnect"; a toggle PUTs `{leakGuard}` and rides the
  reconnect banner's `leak guard` reason while connected; hidden on Android where `platform.leakGuard` is false);
  the "Exit node" `SettingRow` — its `?` help is the canonical TITLE "Where unmatched traffic goes —
  traffic no row of the routing table claims" (the `TITLE` import, restoring what the dead ConnectBar once showed) —
  carrying `ExitNodeSetting part="control"`, the target picker for unmatched traffic (connected or not): "auto (first
  available)", the exit-nodes, and "this device (direct)" where the host can route per destination or per app, with
  the static next-connect `ApplyBadge` — and `part="status"` as the row's description: `#gateway-status` /
  `#gateway-local-hint` / `#gateways-empty` hint lines + the collapsed "how it works" Hint (a one-liner
   — the Traffic rules hint is the single owner of the full
  order). One component split by its required `part: "status" | "control"` prop (the old `"picker"` part — the label
  row that rode the ConnectBar — left with that bar), each mount keeping the same store subscription (the state
  frame) and memo'd by its host, so a state frame never re-renders the card (the render-isolation test's "connCard"
  counter pins this); the whole row drops under the exit role (the role forwards, never selects,
  `ExitNodeSetting` returning null for every part). The exit-node target is named **once per screen**: while `heroExitLine(st)` prints the hero's chain the card's `#gateway-status` renders nothing, keeping
  its single copy only for what the hero cannot show — idle frames and connected frames whose exit line is empty; a
  pick PUTs the table `{default}` — the Traffic page toolbar's Default picker writes the same slot — and applies at
  the NEXT connect (the session's target is frozen at connect; a saved change while a session runs rides the
  shell's reconnect banner). There is no separate Exit Node card any more, and the card closes with the apply-semantics `InlineNotice` ("transport, the
  exit-node target and the leak guard all apply at the next connect — a change saved while a session runs raises the
  shell's reconnect banner") over the machine-wide footer. The device's one profile is `ProfileCard` — a
  static Panel (`#profile-card`, reusing the `.profile-select-card` geometry): the name (`#profile-name`),
  `host:tcpPort`, the In use / Next connect / network / server-key badges, the re-import note and the `#reimport-cfg`
  "Re-import config" action — the only edit door (the Profiles page, `ProfilesTable`, `useSelectProfile` and
  `ProfileModal` — the rename modal that sent `PUT /api/profiles/{id}` — are retired); `UpdatePanel`
  (`pages/updates/UpdatePanel.tsx`) mounts beside it (the DNS card that used to mount here is gone); `ImportModal` — "Import device": paste a one-time join link (or raw config JSON in the details row); while a
  `POST /api/import-link` is in flight the modal latches — the import button reads `importing…` and both buttons are
  disabled, so a second click sends nothing while the one-time link burns — and backdrop click / Escape do
  not close it while any field is non-empty (the kit `Modal`'s `closeOnBackdrop`/`closeOnEscape` opt-outs; an empty
  dialog still closes). **Zero-profile state**: the settings card is NOT rendered — the page shows
  `#profiles-empty`, the **single first-run onboarding block** ("No profile yet" + where the one-time config comes
  from) and its one `#profiles-empty-import` "import config" CTA opening the same `ImportModal` (the
  import entry point is exactly once per state); the hero's `#toggle` stays disabled until a profile exists
  (`primaryToggle`'s `none` gate) — a live session can still be disconnected — and the UI demo shows the block with
  `IDNET_UI_DEMO_PROFILES=none`. The old `StatusHero`/`ConnectBar`/`ConnectionCard` composition these cards replaced
  is gone for good: the files (`StatusHero.tsx`, `ConnectBar.tsx`, `hooks/useConnectBarHeight.ts`) and
  `ExitNodeSetting`'s `"picker"` part were dead since the control-center rebuild and deleted with
   — the render-isolation test used to count the
  never-mounted `StatusHero` as the "hero" and never registered the settings card at all); `pages/routing/` is the
  ONE rules-table page —
  **Traffic rules** (`TrafficRulesPanel`) only; the **Local network** card that rode below it is gone, the DNS-observation sub-tab
  (`DnsObservationPanel`) left with the capture surface, and the retired `#/routing/apps` / `#/routing/capture` /
  `#/routing/dns` / `#/routing/rules` hashes still parse and land on the table. The whole policy is ONE
  surface: the panel's toolbar leads with the table|text toggle (`#rules-mode` — the pick persists per browser
  in localStorage `idnet.client.rulesTextMode`, default table; in text mode the row-add buttons and the Default
  picker step aside and a textarea (`#rules-text`) shows the whole draft as grouped plain text — grammar
  `pages/routing/routingText.ts`, per-line errors under the box (`#rules-text-errors`), Save disabled while the text
  has errors, the table toggle blocked until it parses, Discard re-serializing the text from the saved snapshot),
  then — in table mode — the row-add buttons (`+ app row` / `+ domain row` / `+ ip row` — `#add-rule-app|domain|ip` —)
  and the Default picker `#routing-default-select`, the always-mounted test box (mounted in BOTH modes)
  (`#rules-test`: the domain `#test-domain` and/or ip `#test-ip` probes debounced 300 ms into `POST /api/routing/check`
  over the DRAFT, a `row #N → …` verdict in `#test-result` plus inline advisory errors keyed by the client row uid —
  advisory only, the save is never blocked), then — the table view, which the text mode swaps for the textarea — the table `#routing-table`, rendered as labeled BANDS: one kit `RuleGroup` per contiguous section of the flat order, derived at render time by `utils.ts` `sectionize(rules)` — display-only, the rows keep their table order (the order IS the match priority; a node used in two separate runs renders two bands, rows are never merged or reordered). The pinned Direct `RuleGroup`
  (`#rules-direct` — the leading `local` rows) keeps its place; a band per exit node wears the node's display name (`gatewayLabel` — its 12-char short form while the node is offline/unknown; "Exit node" while no node is picked, meta "no node picked yet — it chooses at connect"), the picked ones the meta "through exit node"; one Block band ("traffic matching these rows is refused"). Every band — the Direct one included — folds away behind its head chevron and unfolds again (the kit `RuleGroup`'s own toggle — the user-directed extension of): the collapse pick is ephemeral per-band view state, keyed by the band's leading-row uid (two runs of one node keep two picks), never in the store, `routing.json` or the wire and never dirtying the draft, while the head switch stays rendered but disabled — every row carries its own switch. Rows are kit `RuleMember`s on shared grid tracks
  (switch | kind | match | “→” | action | node | move/delete,
  `rule-row-<uid>`); the move pair swaps a row with its neighbour ACROSS band boundaries — the disabled state rides the GLOBAL order (the panel's moves memo), only the whole-table ends and the Direct boundary are dead stops. `#rules-empty` when nothing is saved, the add buttons under the
  table and the Save / Discard bar (kit confirm on discard). The Default picker is part of that draft too
  (tri-state: node / `local` / `block` set, “auto” clears); the draft is saved by `saveTrafficRules` as
  `PUT /api/routing {rules: wireRules(draft)}` plus `default` only when the select moved (the
  Connection-page target still PUTs that same value
  straight), and re-keyed to the server-minted ids from the 200 body. What is gone: `ExitRulesEditor`,
  `AppGroupsEditor`, `InternetFilterCard`, `CidrListCard`, `LocalSubnetsCard`, `SectionHeaderRow` and the
  section/`#*-rules-enabled` switches — the LAN bypass the CIDR cards managed is the seeded `ip → local` row, the
  filter is `block` rows, the per-section switches became row switches. Card heads are unified under one
  `.net-head` pattern (title left, actions right) rendered by the kit `SectionHead` P4.
  Shared pieces: `hooks/useRoutingPut.ts` (PUT `/api/routing` → patch → toast), and the
  two page-level components the app still owns — `components/UnsavedDot.tsx` and
  `components/StaleBuildFlag.tsx` (the header's `older` flag — its own subscriber on the `/api/state` versions, so the
  shell re-renders on a boolean flip only; the `UpdateBadge` is gone).
  Everything else shared is a kit primitive: the `Modal` (`role="dialog"`, focus trap, Escape/backdrop close — both
  opt-outable via `closeOnEscape`/`closeOnBackdrop`, default true — focus restore; every open `Modal` registers on the kit's dialog
  stack (`components/dialogStack.ts`) and only the TOPMOST one handles Tab and Escape, so a confirm opened over another
  dialog keeps the keyboard and its Escape never reaches the outer close handler),
  `useConfirm()` instead of `window.confirm`, the `Toasts` stack (identical repeats folded to `×N`, errors sticky until
  dismissed), `TableWrap`, the collapsible `Hint`, the `Overlay` the restart flow shows after `POST /api/update/run` and
  the `Banner` the reconnect strip renders. Exit-rule rows carry a
  client-only `uid` (React key, never sent — `utils.ts` `wireExitNodes` builds the wire body). The Devices peer list has
  search, all/online chips (kit `ChipGroup`; the `blocked` chip left with the rule layer) and an "online first" sort (kept in `localStorage`); the light theme
  is the `prefers-color-scheme` block of `@idnet/ui`'s `themes.css` (the token home).
- **The ping badge (tiny subscriber).** The hero's Ping metric tile — `#hero-ping`, one of the hero's small stats
  subscribers (`HeroMetrics` reads the `stats` slice, `shallowEqual`): the tiles, the spark and the route chain follow
  a 1 Hz frame while `ConnectionHero` itself never re-renders — isolation pinned by
  `__tests__/render-isolation.test.tsx` against the LIVE hero counter, alongside the rates case (the
  pre-rebuild `StatusHero`'s `HeroPing` is gone). Mono value `42 ms` while only the last sample exists,
  the `avg 45 ms · ±3 ms` sub-line once the average/jitter exist (≥2 heartbeat samples), "awaiting first pong" before
  the first; the whole tile row renders only while connected. The Exit-ping tile beside it (`#hero-exit-ping`)
  carries the "ICMP round trip to exit node <name> — measured Ns ago" tooltip and hides entirely without a sample.
  Since heartbeats fire every 15 s regardless of inbound control traffic, the sample stays fresh even on a
  session busy with constant traffic.
- **Apply semantics.** Every setting shows WHEN it takes effect as a quiet icon from the kit `ApplyBadge` (`@idnet/ui` P3; `data-apply` + per-kind classes stay as CSS/test hooks) — one SVG glyph per kind (bolt = live, rotate = next connect, floppy = on save, radio waves = re-registration) whose `title` tooltip explains the timing and whose explicit `aria-label` ("applies: …") keeps the wording for screen readers: `live` (auto-update), `next connect` (transport, and — static
   — the Connection page's Exit node picker: the target saves and
  applies at the next connect), `on save` (the Traffic rules draft — the ordered `rules` rows AND the toolbar's Default select, folded into the one Save: a Save PUT carries `default` only when the select moved, mirroring `routing-settings.md`; the Connection page's target picker PUTs `{default}` on the spot, but the live session keeps its FROZEN target until the next connect — the rows stay hot, the default slot does not move mid-session)). Saving a next-connect setting while connected
  records a reconnect reason; the `ReconnectBanner` in `App.tsx` — the kit `Banner` strip (`role="status"`) plus the app's reasons and action — then shows "settings changed — reconnect to apply (…)" listing
  the reasons in a fixed order (`DNS`, `exit node`, `local subnets`, `transport` — `subnets` raised by the rules table's save when the EFFECTIVE `ip → local` row set moved — the LAN bypass; the Local network card that raised it until then is retired, the table's save inherited the signal) with a **Reconnect** button (`reconnect.ts`: disconnect → wait for idle →
  connect, ~20 s deadline); the banner renders only while connected and clears when the next session connects.
- **Unsaved traffic rules.** `isTrafficDirty` (memoized) compares the working table draft — the `rules` rows and the
  toolbar's Default select — with the last loaded/saved snapshot `exitSaved` (a moved select dirties the bar;
  a Default the Connection page wrote on the spot lands via `routing-default-persisted` and is never drift) — uid-blind,
  content AND order (the rows are the whole draft: no assignments, no off-lists, no section switches to diff). While dirty the Traffic
  rules bar's `#save-traffic-rules` is highlighted (it is disabled while nothing is dirty), its **discard**
  (`#discard-traffic-rules`, kit confirm) restores the snapshot whole (`discard-exit-edits` re-keys fresh uids),
  `components/UnsavedDot.tsx` puts a `•` ("unsaved traffic rules") on the Traffic nav button and a `beforeunload`
  guard warns before leaving the page. The rules-table draft is the ONE draft the guard tracks: card-local
  draft registry is gone — the DNS card and the Local network card are gone, and with them the store's `draftDirty` registry, the
  `draft-dirty` action, `DraftDirtyKey` and `utils.ts` `isAnyRoutingDraftDirty`; `isTrafficDirty` alone drives the dot
  and the guard, the dot names only "traffic rules", and `beforeunload` stays registered in exactly one place
  (`UnsavedDot`). The Save bar's save (`saveTrafficRules`) PUTs the draft —
  `{rules: wireRules(draft)}` (ids kept, client uids stripped, the row's own `enabled` flag) plus `default` only when the
  select moved (AC4's fold, matching `routing-settings.md`) — and on success re-keys the draft to the server-minted ids from the 200 body; a save the server rejects
  (a law the client did not pre-check, a host refusal) surfaces its message in a toast and keeps the draft. While
  connected, a save whose EFFECTIVE `ip → local` row set moved (the enabled rows compared as a SET of matches — a
  reorder among them moves no carve-out and stays silent) ALSO raises reconnect-pending `subnets` (the inherited
  next-connect signal — the kernel carve-out freezes at connect; the Default-move check is its pattern, the reducer
  counts only while connected); the toast stays `trafficSavedMessage`, the banner is the channel.
  [full tunnel](../features/exit-routing/full-tunnel.md) has the apply rules. The Capture card's add-only "add selected to
  the table" path (`addSelectedToRules` + `rules-add-saved`) is gone with its unmounted card — the Save bar is the table's one write path ([routing settings](../features/exit-routing/routing-settings.md)).
- **The rules table.** Each row is a kit `RuleMember` on shared grid tracks — enabled switch, kind select
  (`app`/`domain`/`ip`), match input (an `app` id gets the `#browse-app` picker wherever `platform.apps` offers an
  inventory — `AddAppModal`, 200-candidate render cap), the action select (the list reads the matrix: every kind
  offers `gateway` and `block`, `local` only where offered, and an action stored from a host that allowed it stays
  renderable), the node select for `gateway` rows (advertised gateways, offline tail included), ↑/↓ inside the
  table — swapping with the neighbour ACROSS band boundaries (only the whole-table ends and the Direct
  boundary are dead stops, the disabled state computed from the global order, not the band) — and delete, the
  icon look with visible-in-compact `.btn-label`s. Table order IS match priority: first enabled match
  wins, the `local` rows are
  pinned first in `#rules-direct`, and the client keeps new `local` rows inside that band while the server holds
  the law (a draft with a misplaced or law-breaking row still saves-checks: `hooks/useRoutingCheck.ts` posts the
  working set to `POST /api/routing/check` 300 ms after the last edit, outlines rows with a server-side error
  inline, and the always-mounted test box (`#test-domain`/`#test-ip`) answers "which row would win this probe"
  from the same endpoint — advisory, the save button never lies about what the server will say).
  "+ ip row" opens a fresh `local` row at the end of the pinned Direct band; "+ app/domain row" opens a gateway row
  with no node picked — it lands at the table's end, under the "Exit node" (unpicked) band — the debounced
  check validates the new row like any other; the `ip` match placeholder carries the seeded LAN example
  (`192.168.1.0/24`).
- **URL-hash tabs.** The open page is mirrored into `location.hash` as `#/<page>` (`connection`, `routing`, `devices`,
  `diagnostics` — `store.ts` `PAGES`/`pageFromHash`/`pageHash`; the retired `firewall` id still parses onto Devices via `LEGACY_PAGES`): a reload reopens the same tab, Back/Forward switch
  tabs (`hashchange`), an unknown hash falls back to Connection, and the `?token=` strip and a re-entry after a 401 keep the
  tab. The active nav button carries `aria-current="page"`. Routing has NO sub-tabs (the DNS-observation panel left
  with the capture surface) — its canonical hash is bare `#/routing`; the retired second segments (`rules`, `apps`,
  `capture`, `dns` — `RETIRED_ROUTING_SUBS`) still parse and land on the table (no dead Back step); an unknown or misplaced second segment parses like an unknown page — back to Connection. Diagnostics mirrors its own sub-tabs the same way — Checklist | Route trace | Statistics | Logs | Storage as
  `#/diagnostics/<sub>` (`checks` | `trace` | `stats` | `logs` | `storage` — Route trace only while `/api/state.platform.routeTrace` is true, so a `#/diagnostics/trace` bookmark on Android lands on the checklist; store field `diagSub`) — a bare `#/diagnostics` opens the checks checklist,
  exactly like the old tab bookmark; the retired bookmarks (`#/dns`, `#/updates` → `#/connection`; `#/statistics` →
  `#/diagnostics/stats`; `#/logs`, `#/logs/search` → `#/diagnostics/logs`, the `?…` tail carried over) land via an IN-PLACE
  `replaceState` rewrite — same view, no dead Back step.

### Responsive layout (phones, tablets, touch)

The same bundle serves desktop browsers, phone/tablet browsers on the LAN and the [Android](android-client.md) WebView. The
width-dependent rules live in a layer **shared with the server admin SPA** — `@idnet/ui/responsive.css`
(`packages/ui/src/responsive.css`, the kit P0), imported in `main.tsx` right after `ui.css` and before the app
stylesheet so an app rule of equal specificity wins; overrides of app base rules are
lifted with a leading `:root`, never `!important` — plus an id-specific compact block at the end of the client's `style.css`.
the compact ☰ menu and the compact nav-strip hiding rules are no longer in that layer but in the kit's
`packages/ui/src/ui.css`, next to the components they style; the hiding rule is
`:root .tab-bar, header > h1, header #ver, header #logout { display: none }` (one strip class for both apps' navbars).

| Zone | Media query | What changes |
| --- | --- | --- |
| compact | `max-width: 599.98px` (phones, designed for ≥400 px) | ☰ NavBar compact form instead of the nav strip; card tables; modals become full-screen sheets; control rows wrap; tighter page gutters (`--s3`); full-width toasts |
| medium | `600px … 1199.98px` (tablets, narrow windows) | tables stay tables with tighter cell padding (wide ones scroll inside `TableWrap`); **action-bearing tables (`.rt.wide`) form a sub-zone** — compact-style cards up to <840 px, and 840–1199.98 the table with its actions column pinned at the scroller's right edge behind an edge shadow; everything else as on desktop, single column |
| wide | `≥1200px` | untouched by the shared layer — and the client's `style.css` carries no wide rules of its own either (the Firewall two-column grid and the retired connect bar's sticky rule are gone, so no view uses the zone any more) |

- **Action-bearing tables never hide their row actions behind a blind scroll.** The 600–1199 audit found the client Firewall peers' `block / ip / dns+ssh` (and the server devices' `details / traffic / rename / revoke`) fully off-screen inside `.table-wrap` — the medium zone's "tighter padding fits more columns" premise fails once the actions column is 150+ px wide. The convention: such a table passes `className="wide"` (the kit `Table` merges it after `rt`), and `responsive.css` answers with a sub-zone — the compact card conversion mirrored for `.rt.wide` up to `< 840 px` (every field a label/value card line, the actions a wrapping bar), and in the `840–1199.98` band the actions column (`th:last-child` + `td.row-actions`) pinned `position: sticky; right: 0` at the scroller's edge, painted over `var(--panel)` with a `var(--shadow)` left-edge seam announcing the columns that continue. Marked today: client `#peers`, server `#clients`; both `responsive-conventions.test.tsx` sweeps pin the class and the rule text (jsdom has no layout), physical check the demo fixture at 601/768/900 px. The client `#peers` action column was block/unblock alone — the audit's `ip`/`dns+ssh` copy buttons are gone (the overlay IP cell copies on click) — and it is out entirely (the table is name / overlay ip / status now; `.wide` stays because the name+ip columns still clip at 768 px) — and the overlay-ip column widened to fit a full IPv4.
- **One profile per screen; the live rate is hero-only; an error leads with one CTA; a single-card page titles once.** (1) The Connection screen names the device's ONE profile exactly once — the static `ProfileCard`; the hero's profile line LABELS it as static text ("no profile yet" placeholder with zero profiles); the pick/rename/delete controls are retired, and no selection control may be re-added. (2) The live ↓/↑ rate renders only in the hero (`#hero-rates`); the Statistics page opens with totals — a live session's tiles, the lifetime `#cum-line` stack while down — and shows each rendered value exactly once (no tile reprints a header value). (3) A connect error that decodes through `connectErrors.ts` shows its one-liner in the hero (`#hero-connect-error`) — the import door stays the ProfileCard's `#reimport-cfg` (or the empty state's CTA when no profile exists); controls stay visible and clickable mid-error (hiding them reads as a bug). (4) The single-title rule: a single-card page names itself ONCE through the nav (or the sub-tab strip), so its card carries no inner `SectionHead` title (the Statistics and Logs sub-panels, like the single-card pages before them); a multi-card page keeps its card titles as anchors, which is why the DNS and Updates cards on the Connection page stay untitled heads. `__tests__/single-title.test.tsx` sweeps the rule over the rendered pages.
- **Touch sizing** is orthogonal to the zones: only under `@media (pointer: coarse)` buttons, chips, sub-tabs, nav buttons,
  inputs and selects get ≥40 px tap targets (primary/big actions such as Connect and Save ≥44 px, icon-only row actions
  40×40), inputs/selects/textareas a 16 px font (smaller makes iOS Safari zoom on focus), every `details > summary` a taller
  row (the rule reaches beyond `.hint`, so the bare disclosures — revoked / older lists, the routing cards — get
  the tap size too), and plain `a[download]` / `a.ghost` anchors the same ~40 px inline-flex box the buttons get (the admin
  Backups "download" link, which carries the class but no `download` attr; the Downloads rows are gone).
  Mouse users keep the desktop sizes at every width.
- **☰ compact NavBar form.** The ☰ toggle + backdrop + sheet are no longer a separate component (`PageMenu` is
  gone, folded into `NavBar` at `packages/ui/src/components/NavBar.tsx`): the app's single `<NavBar menu
  menuInto={headerEl}>` call renders them through `createPortal` into the `<header>` — at the DOM position the old
  `PageMenu` had — while `headerEl` (a `ref` callback on `<header>`) is its portal target; until it resolves, only the
  strip renders, so the compact parts never appear at the wrong DOM position. In medium/wide all its parts are
  `display:none` (that line and the whole `.page-menu*` CSS live in the kit's `ui.css`), in compact the strip
  itself is hidden (`:root .tab-bar` in the rule above) and the header turns sticky (z 30:
  under modals 40, toasts 50, the restart overlay 60). The toggle names the current page; the open panel lists the eight
  pages (`data-menu-page` — never `data-page`/`.tab`, those belong to the strip — the current one `aria-current="page"`)
  with a footer holding the version string and, outside
  native mode, the **change token** button. Selecting an item only dispatches the page change — the menu adds no history
  entry of its own (the page's `#/<page>` hash still does). It closes on select, backdrop tap, Escape and whenever the page
  changes from elsewhere (Back/Forward); focus moves to the current item on open and back to the toggle on close. Unsaved
  traffic rules show the `•` on the Routing item (the `NAV` badge) and, while another page is open, on the toggle itself
  (`menu.dirty`).
- **Card tables.** Every `<table>` is a `table.rt` with explicit ARIA roles (`table`/`rowgroup`/`row`/`columnheader`/`cell` —
  compact sets `display:block`, which drops native table semantics). P4 no app file writes any of that by
  hand: the kit table family (`Table`/`Th`/`Tr`/`Td`/`TrSection`) emits `class="rt"`, the roles and the labels itself
  (`ui/Table › Emitted Contract` shows the HTML), and `TrSection` adds the `.rt-section` group band. Each `td` carries `data-label` = its column's header
  text (`""` for header-less action/checkbox columns); compact hides the `thead` visually (kept for assistive tech) and turns
  each row into a card of "LABEL … value" lines drawn from `data-label`. Group/family header rows (exit-node sections, capture
  families) are `tr.rt-section` and render as bold section headings between the cards. Icon-only buttons carry a
  `.btn-label` text twin: screen-reader-only at every width, shown as text in the compact card's `td.row-actions` bar.
  `src/__tests__/responsive-conventions.test.tsx` sweeps every page with seeded data and
  fails on a table without `rt`/roles, a `td` whose `data-label` does not match its column header, or a button with no
  visible text and neither a `.btn-label` nor an `aria-label` — new tables and icon buttons must follow the convention.
- **Modals / sheets.** At every width a modal card (the kit `Modal`, `#modal`/`#modal-card`) is capped at the viewport height (`100dvh`, `100vh` fallback) and
  scrolls inside, so a long form or an open soft keyboard never pushes it off-screen. In compact the card becomes a
  full-screen sheet whose `.btns` action row is `position: sticky` at the sheet bottom. The kit `TokenGate` and the kit `Overlay` (restart) are not modals and keep their floating card.
- **Compact Connect bar — retired, its rules deleted.** The bar is GONE:
  `ConnectBar.tsx` and its measuring hook `hooks/useConnectBarHeight.ts` are deleted (the hero's `#toggle` is the ONE primary action), and the
  `ResizeObserver` measurement of the bar that the
  hook fed died with it (the observed content height + 2 × the bar's vertical padding — deliberately NOT the
  border-box height, which already contains the safe-area padding and would inflate the bar's own `min-height` in a
  device-pixel feedback loop). The CSS that styled
  and reserved room for the bar: the ≥1200px sticky rule, the fixed compact bar with its `--connect-bar-h` fallback
  (the 60 px = the 44 px coarse-pointer Connect + 2 × `--s2` value, measured — safe-area excluded, every formula re-adding `env(safe-area-inset-bottom)` itself), the
  shrinkable-item + select-appearance trio, the `.conn-primary`/`.profile-label` row bases, the `#page-connection`
  bottom padding and the toast lift — so `style.css` names no `#connect-bar`, `--connect-bar-h`, `.conn-primary` or
  `.profile-label` any more, keeps the page's own `#page-connection { padding-bottom: var(--s5); }` bottom spacing,
  and `responsive-conventions.test.tsx` pins that absence; the `layout-grid-sweep.test.tsx` `.conn-setting`
  whitelist stays — the class is the Exit-node setting's labelled-line idiom, not the bar's.
- **Capture filter row.** The Routing page's Capture filter / sort / group row (`.capture-bar`) is `flex-wrap: wrap` at the
  **base** of the client stylesheet: with the kit select's 220 px minimum width the row overflowed its card through
  the whole 600–1199 px zone, where the compact wrap rules do not apply; the filter input takes `min-width: 0` so it shrinks
  to the line's remainder and the selects wrap below instead of widening the page.

**Developer workflow** (in `src/IdNet.Client.Core/Web/ui`, Node.js 20+; the app is an npm workspace of the root
`package.json`, so dependencies install ONCE at the repo root — `npm ci` from the single root lockfile): `npm test` runs the Vitest suite
(jsdom; `src/__tests__/*.test.ts(x)` — reducer/utils units plus component tests against a fake fetch/EventSource in
`__tests__/fakeServer.ts`), `npm run lint` runs ESLint (`eslint.config.js`: `@eslint/js` + typescript-eslint + react-hooks
recommended, unused disable directives are errors), `npm run build` type-checks (`tsc`) and bundles; `npm run dev` serves
the sources with Vite. To check a build without touching the tracked bundle, pass a scratch dir:
`npm run build -- --outDir "$TMP/idnet-ui-build" --emptyOutDir`.

**Demo mode** (layout work without a running client): `npm run dev:demo` (any Vite CLI args pass through after `--`, e.g.
`npm run dev:demo -- --port 5199 --strictPort`), then open `http://localhost:5173/?token=demo`. `demo/dev.mjs` sets
`IDNET_UI_DEMO=1` in-process and starts Vite; only then does `vite.config.ts` import `demo/plugin.ts`, a middleware that
answers `/api/*` from `demo/fixtures.ts` and streams `/api/events` (one `state` frame, `stats` at 1 Hz, a `log` line every
5 s). Any non-empty token passes, none gets the real 401 gate; mutations change an in-memory copy that resets on restart.
`IDNET_UI_DEMO_PLATFORM=linux|android|android9|macos|linux-v1|windows` (default `linux`, `DEMO_PLATFORMS` in `demo/fixtures.ts`)
picks the host the demo pretends to be, so the table's capability-gated states can be laid out: apps with a node
per app and `block` rows (linux, android10+), no flow identity so `app → block` answers its 400 (android9), rows by
bundle id and path with `local` for apps refused by its reason (macos: `appLocal: false`, `appPaths: true`), no app
rows at all (linux-v1, windows). The table itself
is switchable — `IDNET_UI_DEMO_TABLE=empty|blacklist|whitelist` (default `blacklist`): an empty table (every
connection leaves through the Default, `#rules-empty`), a blacklist (seeded LAN `ip → local` row + domain block rows +
an app row) and a whitelist (local rows leading, the Default on `block`). The demo plugin answers `GET/PUT
/api/routing` like the real one — replaces the table wholesale, mints ids, validates the row matrix, the local-rows-
first law, the block-needs-the-tunnel default and the unique ids with the server's `rule #N:` / row-index wordings —
and the retired keys (`exitNodes`, `localSubnets`, `internetFilter`, the switches, the groups) answer 400 BY NAME with
the endpoint's messages verbatim; `POST /api/routing/check` mirrors the endpoint (composed app/domain/ip probes, the
first-valid-enabled-row verdict, the `-1` bad-ip index). The demo still serves `GET /api/apps` and the host checks
(`local` refused where `appLocal === false`, path ids refused without `appPaths`).
`IDNET_UI_DEMO_TRACE=ok|mismatch|unreachable` (default `ok`) picks what Diagnostics → Route trace answers for any URL, with scripted `trace-progress` frames and a downloadable last-trace report ([route trace](../features/observability/route-trace.md)). The sub-tab is absent on the android platforms.
The doctor run is scripted too: `POST /api/diag/run` streams `diag-progress {runId,checkId,status}` frames for a fixture report (`demoDiagReport()` in `demo/fixtures.ts` — a healthy run of the real suite, one warn row whose hint must not render) and answers the report itself, with the LAST frame landing 300 ms AFTER the answer ON PURPOSE — a scripted reproduction of the race (the real host writes frames fire-and-forget behind a per-connection lock, so a late frame can reach the browser after the POST answer; the SPA drops it because the frame carries the run id) — and `GET /api/diag/last` answers the last report, or `{"never": true}` before any run. The demo run is single-flight like the host's `DiagRunner`: while a demo run is in flight a second concurrent `POST /api/diag/run` answers **409** `{error: "a diagnostics run is already in progress"}` — `DiagApi.RunAsync`'s busy wording verbatim — and the flight ends with the run's last frame (300 ms after the answer), so a later run is accepted again.
`IDNET_UI_DEMO_RESET=ok|leftovers` (default `ok`) picks what `POST /api/diag/reset-network` answers on an idle, reset-capable host: `ok` the verified clean verdict (the state frame drops the leak guard), `leftovers` the still-present verdict naming the administrator-rights remedy; the two `detail` sentences are the host's own. The android demo hosts answer `platform.networkReset` false, so no card renders there; the demo boots connected, so the card is blocked until `IDNET_UI_DEMO_PROFILES=none` leaves an idle host.
`IDNET_UI_DEMO_BOOT=unavailable` (default off) simulates the restarting host — every `GET /api/state` answers `503 {"error":"demo: the client is restarting"}` — so the sign-in's first probe fails with a non-401: a stored token survives, the gate shows its **"cannot reach the client — retrying"** line while the ladder climbs, and the app signs in by itself once the switch is off and the host answers (the review surface for the retry; without the switch the same `?token=demo` boot signs in as usual). The Storybook composite "Sign-in — host unreachable (retrying)" (`ClientComposites`) renders the same gate state.
`IDNET_UI_DEMO_LOST=guard|plain` boots the hero's lost-connection state instead of the connected baseline: `guard` the standing OS block — the idle frame carries the host's projected "leak guard active — internet blocked, retrying" status with `leakGuard: true`, so the hero shows the badge, the "Disconnect & restore internet" button and the LAN-only route — and `plain` a guard-less host whose reconnect budget is exhausted — the engine's raw "error: reconnect failed after 20 attempts — press Connect" with `leakGuard: false`, so the hero reads as lost with a plain "Disconnect" and the direct route. An explicit `POST /api/disconnect` lifts `leakGuard` in both, like the host, so the button press in `guard` lands on a guard-lifted idle hero.
Not emulated: the Android native bridge (`/__idnet/*`), self-update, the tunnel itself. `npm run build` and `npm test`
never load `demo/` (outside `tsc`'s include too), so the bundle carries no demo code.

**The bundle** `Web/static/index.html` is generated from these sources by `scripts/ui-build.sh` (one root `npm ci`
when `node_modules/` is missing + `npm run build --workspace @idnet/client-ui|@idnet/server-ui`) as a **separate step** — source changes under `Web/ui` do not touch
it. dotnet builds never invoke Node and embed whatever bundle is in the tree, so binaries ship the UI as of the last
regeneration. The build is deterministic (unchanged sources → byte-identical dist); deps hoist into the git-ignored
root `node_modules/`.

## DNS (fixed egress)

The desktop client's DNS is entirely client-side — the server neither serves nor advertises DNS ([client DNS egress](../features/system-dns/client-dns-modes.md)). Every live session runs Core's `DnsServer` on **`127.0.0.1:15353`**
(`Engine.LocalDnsPort`, loopback only, torn down **before** the node on stop; deliberately not 5353 — that port is
commonly taken, e.g. by Chrome/mDNS on macOS) answering **`<device>.<network>.idnet` from the live mesh peer list**
(Core's `MeshDeviceDirectory` — a client has no server registry to read, so only the peers we can actually reach
resolve; names matched through `DnsServer.NormalizeName` on both sides, network-strict; a peer without an overlay IP
doesn't resolve). What happens to every OTHER name is **FIXED**:
the session forwards foreign names out **this machine's own connection through this device's detected DNS servers** —
the `system` chain alias alone, expanded at connect (the alias mechanism) into plain forwarders (ordered failover,
per-entry breaker + response cache, the whole walk inside one total per-query deadline; plain entries ride their own
UDP/TCP transport — the list IS the policy, never an *automatic* plaintext fallback) — and the platform's system-DNS
redirection is **always armed** for the session
(Linux `IDNETDNS` chain, macOS active-service DNS override with the resolver on loopback:53, Windows adapter-DNS
override), so `*.idnet` resolves system-wide too. Every failure (detection answering nothing, resolver bind, redirect
install after retries) degrades the session to the engine-internal `system` shape with a loud log line — names keep
resolving as ordinary tunnel traffic; reconnect to retry.

There is no mode to pick and nothing stored: DNS egress left `routing.json` entirely (a stored `DnsMode`/
`DnsProviders` is ignored on load with ONE Warn naming the drop and vanishes on the next save; `GET /api/routing`
emits no DNS slots and a `PUT` naming `dnsMode`/`dnsProviders` is ignored WITHOUT error), the DNS page is gone from
the SPA and `RoutingSettings.DnsMode`/`DnsProviders` are fixed projections (`dns-forwarding` / `["system"]`) the
connect params read. An exit-node session still forces the `system` shape at connect (an engine fact); the connect
log prints the effective one (`· dns system` / `· dns dns-forwarding`). Everything DNS is
**best effort** — the tunnel never comes down over DNS.

## Exit-node selection

Any mesh member can advertise itself as an exit-node (`--exit-node` on this client, see [node-agent.md](../core/node-agent.md));
full-tunnel clients then choose which one to route through — and **switch at runtime without reconnecting**. The
server stays a pure relay; the selection is per-client state:

### The exit role is a process fact

`--exit-node` (or `IDNET_EXIT_NODE=1`, see [Command-line surface](#command-line-surface)) sets `DesktopApp.ExitNode` once
at process start — **there is no toggle**, in the SPA or over the API; leaving the role means restarting without the flag.
`/api/state` reports it in every state (`exitNode` + the `exitNat {ok, reason?}` NAT outcome, see the state row above); the
SPA keys its whole exit-role honesty off that one field (gated Traffic/DNS pages, hidden picker, `EXIT NODE` hero chip —
see [control-center shell](../features/client-web-ui/control-center-shell.md)). On Linux the connect installs
`ip_forward=1` + the `IDNET` nat + `IDFWD` filter chains (`LinuxPlatform.SetupExitNodeNat`) and the session's end tears them down again (`platform.TeardownExitNodeNat` → `ExitNode.TeardownNat`), observed by the doctor's
[`exit-nat` check](../features/observability/diagnostics-doctor.md) and deployed headlessly by
`install-service --exit-node` ([install and update](../features/client-updates/install-service.md)). Desire-restore reconnects a stored desire **as** an exit
node while the role stands.

- **Discovery** — gateways arrive with `PeerJoined`/peer refreshes (`Register.Gateway` flag); Core keeps them in
  `_gateways`, exposed as `MeshNode.GetAvailableGateways()` (node id, hostname, overlay IP, client version) and
  surfaced by the Engine to `/api/state` + `/api/gateways`. The web UI's "Exit node" picker (a line of the Connection
  settings card; its status/hint lines stay in the same card, where `#gateway-status` yields to the hero's `#hero-exit` line
  whenever that line prints at all — any target (the target is named exactly once per screen) is shaped by the
  [full tunnel](../features/exit-routing/full-tunnel.md):
  - It is the target for unmatched traffic: "auto (first available)", one entry per
    gateway, and "this device (direct)" where the host can route per destination (`platform.localExit`) or per app
    (`platform.apps`), plus a status line and a static next-connect `ApplyBadge`. A pick persists the table
    `Default` (`PUT /api/routing`, auto = null — the same slot the Routing toolbar's Default picker writes) and applies at
    the NEXT connect: the session's target is frozen at connect, so a change saved while a session runs rides the
    shell's reconnect banner instead of switching anything live (the runtime live-select HTTP route is gone).
- **Routing** — `MeshNode.PickExitPeer()` resolves internet-bound traffic as *preferred* (set at connect time only —
  `ConnectParams.PreferredExitNodeId` → `Options.PreferredGatewayNodeId`, the dormant machinery the wire `SelectGateway`
  record still serves) → anchored gateway → first available → none. In a full-tunnel session an app assignment's gateway
  and the matched domain rules come first, per flow and per destination
  ([engine gating](../features/exit-routing/full-tunnel.md#engine-gating)). There is no runtime switch: the
  `SetPreferredGateway` setter and the `SelectGateway` control message left with the live pick — the target saves through
  `PUT /api/routing` and lands at the next connect.
- **Fallback** — if the preferred gateway leaves, `_preferredGatewayNodeId` is cleared on its `PeerLeft`, traffic
  re-picks (anchor → first available) and the UI's status line reflects it; a single-gateway mesh behaves exactly
  as before when no preference is set. The pick is not stored in `profiles.json`; the Connection picker stores the
  Full-tunnel target as `routing.json`'s `ExitNodes.Default` (missing = auto). DNS does not
  follow the selection — foreign-name egress is the client's own fixed [DNS egress](#dns-fixed-egress), not an
  exit-node property.

## Per-app tunnel (Linux)

Linux has the same app choice Android has, folded into the ONE table: an app's choice is simply an **`app` row** (`app → gateway:<node>` through that
node, `app → local` out this device; the row's own switch off keeps it stored and inert). The user manages them in the
**Traffic rules** table (`#/routing`: "+ app row" opens a searchable picker over `/api/apps`; `app → block` where the
host carries flow identity — the row's verdict rides the same pick). Stored as `rules` rows in `routing.json`
([routing settings](../features/exit-routing/routing-settings.md)). In a Full-tunnel session the **new connections** of an
app whose row is enabled take **the table**: the first enabled row that matches the flow — the app row itself, or any
domain/ip row sitting ABOVE it — decides, table order being the priority (the fixed app-first layer is gone: move the
block row above the app row and the domain wins, below and the app does):
- `app → gateway:<node>` → through the tunnel to that node (the SNAT port-range slot below tells the engine
  which); while that node is offline the walk falls to the next matching row, then the Default and the tail;
- `app → local` → straight out of the physical interface, while the mesh stays reachable;
- `app → block` → the refusal answers the flow's first packet (TCP RST / ICMP admin-prohibited), mechanics in
  [full tunnel](../features/exit-routing/full-tunnel.md).
Every other app (and every flow whose app the host cannot name) follows the rows from the top: matching domain/ip rows,
then the Default and the tail.
- With no `app` row in the table no app carve exists anywhere; routing is exactly the domain/ip rows + Default.
- Exit-node sessions ignore the table entirely, and the client emits exactly the non-app commands.
  Nothing moves processes between cgroups. The client tags the connections of the assigned apps' **systemd scopes** with
  iptables' `-m cgroup --path` and routes the marks.

**Capability.** `LinuxPlatform` implements `IAppSplitTunnel` and `IAppFlowGateways` (`HostCapabilities.cs`) next to
`IClientPlatform`. (macOS implements the same two plus `IAppLocalEgress` with a socket-owner lookup instead of cgroups —
[macOS client](macos-client.md#app-groups-app-identity-and-the-local-relay); the `IClientPlatform` defaults
`AppLocalUnsupported` null, `AppPaths` false and `NormalizeAppId` unchanged keep Linux and Android as they were.)
- The feature is usable when `/sys/fs/cgroup/cgroup.controllers` exists, i.e. the unified cgroup v2 hierarchy.
  `AppExitNodesUnsupported` = `AppSplitUnsupported`, so `/api/state.platform.appExitNodes` is true exactly there: a group
  can name its own node wherever apps can be selected at all. The same host answers `AppExitNodeSlots` = 15
  (`Rt.AppSlots` − 1 — the SNAT port-slot ceiling), mirrored to `/api/state.platform.appExitNodeSlots` while idle
  too, and the LIVE session's slotless node ids ride `AppFlowSlotOverflow` out to `/api/state.appSlotOverflow`; the
  ceiling is advisory — nothing in the table caps the node count and the save is never gated ([full tunnel](../features/exit-routing/full-tunnel.md#linux-ip-rule-and-snat-slots)).
- A cgroup v1 or hybrid host is unsupported. `ClientHost.WireAppSplitTunnel` then logs
  `per-app tunnel selection unavailable: …` and registers no inventory, so `GET /api/apps` answers 404,
  `/api/state.platform.apps` is false, and "+ app row" falls back to a bare manual id field — a row like that can never
  win here, since nothing on this host names a flow's app. The reason is also stored as `DesktopApp.AppsUnsupported` and shown as
  `/api/state.platform.appsReason`, the text of that line. Full tunnel then applies only the domain/ip rows and the Default.
- WSL with systemd has cgroup v2 and therefore counts as supported. The mechanism was proven there.
- Matching also needs a running **systemd user manager** (`user@<uid>.service`): desktop sessions have one, and the `run`
  helper refuses without one. A host where apps do not run under a user manager (no login session, bare `su`) has no scopes to match.

**Inventory** (`LinuxDesktopAppInventory`). It lists every visible `.desktop` application:
- Sources, highest precedence first: the service's own data home, every `/home/*/.local/share` (plus its Flatpak exports),
  `$XDG_DATA_DIRS` (default `/usr/local/share:/usr/share`), the system Flatpak exports and `/var/lib/snapd/desktop`.
- Only `Type=Application` entries with a `Name` are listed. `NoDisplay`/`Hidden` hide the id, and the first data dir holding an id wins.
- The label is the unlocalized `Name`. The desktop-id is the path under `applications/` with `/`→`-`, minus `.desktop`
  (`org.mozilla.firefox`, `firefox_firefox` for snaps).
- Order: label (case-insensitive), then id. The files are re-read on every call.
The desktop-id is the stored identity (`/api/apps` `package`).

**Session mode** (fixed per session). Both bases — `SetupFullTunnel` (TUN, target auto/node) and `SetupLocalExitBase`
(LOCAL, target "this device") — start with `BeginAppSession`, which reads the app routes fresh through
`IAppSplitTunnel.AppRoutesProvider`. `ClientHost` wires that provider to `DesktopApp.SessionAppRoutes`, which returns the
routes — the tunnel apps (`gateway`- and `block`-row apps) with their gateway node id (`""` for rows without one — a `block` app rides the tunnel and the rows/Default answer it), and the `local`-row apps — only while the LIVE
session is live and not an exit node, and `AppRoutes.Empty` otherwise. A stored rules edit
mid-session therefore never flips a live session.
- **App mode** needs a Full-tunnel session whose routes name at least one app — through the tunnel OR on this device — on a
  supported host. The log says
  `app groups ON: N apps through the tunnel (ids) · M apps on this device (ids) — only their new connections follow their group`,
  and `ClientHost`'s connect note (logged right after the engine's `connect:` line) counts the apps per gateway:
  `app groups: 2 apps via node <id>, 1 app via the Connection page target (no node chosen) · 1 app on this device`.
- On an unsupported host the platform ignores the app routes with a warning
  (`app groups ignored: <reason> — every app is routed this session`).
- App mode needs the overlay IP (the SNAT source). Without it the setup throws before installing anything; like any routing
  setup failure the Engine logs `could not enable full-tunnel routing: … (the tunnel stays up without it — only mesh traffic is
  routed; …)` and keeps the session on plain mesh routing.
- The IPv6 half is decided **once per app session**, before any app rule installs: `StartAppMode` asks the leak guard's own
  availability probe — `LeakGuard.Ip6TablesAvailable()` (the same bounded probe pair the guard runs). On a host
  WITHOUT a usable ip6tables the setup skips the whole IPv6 half — no `IDNETAPP6` chain, no OUTPUT hook into it, no
  `ip6tables-restore` in the scope watcher — and logs one warning
  (`app groups: ip6tables is unavailable — the tunnel apps' IPv6 is not rejected this session (on a host with IPv6
  connectivity it leaves outside the tunnel)`): the posture the guard itself takes on such a host.
- Setup order on either base: the base itself (TUN: table 200 + `fwmark 0x4944` escape + LAN bypass at 96 + the prio-100
  catch-all; LOCAL: table 200 + the escape, no catch-all), then `SetupAppMode` (the app chains with the SNAT slots), then
  `InstallAppTunnelDefault` (LAN bypass at 96 + the masked tunnel-app rule at 97), then `InstallAppLocalRule` (every
  `0x4946` rule a killed or older run left is drained, then the "this device" rule at 98), then the scope watcher —
  all before any scope is marked, so no marked connection ever meets
  a missing rule.
- App mode and the [local exit node](../features/exit-routing/local-exit-node.md) coexist: the app rules are independent
  of the base. A live target flip runs `InstallGlobalTunnelDefault` / `RemoveGlobalTunnelDefault`, which toggle only the
  prio-100 catch-all (in an app session the LAN bypass stays on a TUN → LOCAL flip) and never touch the app rules. The
  per-destination members (`AddDirectRoute` / `AddTunnelRoute`) carry no app selector — the tunnel-app rule at 97 simply
  wins first, and the "this device" rule at 98 comes before the catch-all and the into-tunnel rules at 100.
  `NetConfig.AddAppTunnelRoute` and the fwmark-scoped /32s stay removed.
- Exit-node sessions never reach these paths. `AnnounceConnect` runs before the session exists, so the
  provider answers from the stored settings. It logs one line,
  `app groups ignored: N apps in app groups, but an exit-node session never routes this host's own internet traffic by app`,
  when the assignments name apps but the session cannot use them.

Chains (all from `NetConfig`, created only in app mode; marks next to idnet's own socket mark `0x4944`: tunnel slot k →
`0x4945 | k << 16`, slot 0 = `Rt.AppMark` `0x4945`; "this device" → `Rt.AppLocalMark` `0x4946`):

| table / hook | chain | rules |
|---|---|---|
| mangle `OUTPUT` (inserted at position 1, check-then-insert) | `IDNETAPP` | `-m mark ! --mark 0 -j RETURN` (idnet's own SO_MARK sockets are never re-marked) → `-p tcp ! --syn -m conntrack --ctstate NEW -j RETURN` (a flow conntrack only picks up mid-stream is never re-tagged and broken) → `-j IDNETAPPS` → seventeen exact restores `-m connmark --mark V -j MARK --set-mark V`, one per value (the sixteen slot marks + `0x4946`; every packet of a tagged connection) — never a bare `--restore-mark`, which would clobber `0x4944` |
| (sub-chain) | `IDNETAPPS` | one rule per running scope an assigned app routes: `-m conntrack --ctstate NEW -m cgroup --path <path> -j CONNMARK --set-mark <its gateway's mark>` — only NEW connections are tagged |
| nat `POSTROUTING` (inserted at position 1 — the exit node's `POSTROUTING` rule is a jump (`-j IDNET`) that returns instead of terminating the chain, but its rules may translate traffic the app-tunnel wants to claim first, so position 1 keeps the app rules evaluating before the exit chain) | `IDNETAPPNAT` | static for the session: per slot k `-o <tun> -p tcp -m mark --mark <slot k mark> -j SNAT --to-source <overlay IP>:<range k>` and its `-p udp` twin; `-o <tun> -m mark --mark 0x4945/0xffff -j SNAT --to-source <overlay IP>` (a tunnel app's other protocols — port ranges need tcp / udp); the non-app catch-all `-o <tun> -p tcp` (and `-p udp`) `-m mark --mark 0 ! -d 100.64.0.0/10 -j SNAT --to-source <overlay IP>:1024-5055`; `! -o <tun> -s <overlay IP> ! -d <overlay IP> -m mark --mark 0x4946 -j MASQUERADE` |
| ip6tables filter `OUTPUT` — only where the host's ip6tables is usable, decided once per session by the leak guard's probe | `IDNETAPP6` | per TUNNEL-app scope `-p tcp … -j REJECT --reject-with tcp-reset`, then `-j REJECT` for the rest; per "this device" scope one non-terminating `-m mark --mark 0 -m cgroup --path <path> -j MARK --set-mark 0x4946` — the [leak guard](../features/exit-routing/leak-guard.md) exempts that exact mark, so those apps' IPv6 leaves direct like their IPv4 instead of meeting the guard's catch-all. `--mark 0` never re-marks an already-marked packet (`IDNETAPP`'s rule) and a MARK in filter OUTPUT changes no route — no IPv6 rule reads `0x4946`. On a host without a usable ip6tables the whole IPv6 half is skipped for the session — no chain, no hook, no `ip6tables-restore` in the watcher |
| sysctl | — | `net.ipv4.conf.<tun>.rp_filter=2` (replies to the SNATed source arrive on the TUN) |

- **Why SNAT.** A socket's first route lookup runs unmarked (the cgroup mark comes later, in mangle OUTPUT), so a rerouted
  tunnel-app socket keeps the physical source and must be rewritten to the overlay IP — into its slot's port range, which
  is how the app's node reaches the engine. Non-app connections are confined to range 0, or their ephemeral ports would
  be mistaken for an app slot (mesh traffic keeps its ports). The MASQUERADE is the mirror case: where the unmarked lookup
  said "tunnel" (the TUN base's catch-all, a LOCAL-base into-tunnel /32), a "this device" socket took the overlay IP as
  its source, and the re-route out the physical interface needs that interface's own address (loopback to our own overlay
  IP and connections that already have the physical source are untouched).
- **Slots and the read-back.** `AppGatewaySlots` (one per session, updated by the scope watcher before it marks anything)
  gives slots 1–15 to the distinct nodes of the routes in group order, sticky for the session; a sixteenth node (only a
  hand-edited file gets there — nothing in the table caps the node count) rides slot 0 with one warning, and the
  slotless ids ride the session's snapshot (`OverflowNodes`) out to `/api/state.appSlotOverflow` — the Traffic page's
  overflow banner and row markers. `LinuxPlatform.GatewayFor(flow)` (the engine's `KernelRouteFor` echo) answers the node of the slot whose
  range holds the source port of a TCP/UDP flow from the session's overlay IP to a destination outside the overlay space —
  lock-free; slot 0 and everything else have no opinion. The slot table, its reuse rules and the port ranges:
  [full tunnel](../features/exit-routing/full-tunnel.md#linux-ip-rule-and-snat-slots).

Rule priorities of a Full-tunnel session (`Rt` in `NetConfig`; slots 96–98 re-slotted,
the app rules masked and the "this device" rules added):

| prio | rule | present |
|---|---|---|
| 96 | LAN bypass `to <cidr> lookup main` (`Rt.PrioLanBypass`, all apps) | TUN base; app sessions on both bases |
| 97 | `fwmark 0x4945/0xffff lookup 200` — the tunnel apps, every slot (`Rt.PrioAppTunnel`) | app sessions; every add/delete carries the `fwmark` selector |
| 98 | `to <ip>/32 lookup main` — direct carve-outs of `local` rules (`Rt.PrioDirect`); `fwmark 0x4946/0xffff lookup main` — the "this device" apps | carve-outs: TUN base, from the local-exit router; the "this device" rule: app sessions |
| 99 | `fwmark 0x4944 lookup main` (idnet's own sockets) | always |
| 100 | catch-all `lookup 200` (TUN base) / per-destination into-tunnel routes (LOCAL base): `/32`s for observed IPs and prefix rules for `ip → gateway` CIDRs | per base |

LAN bypass beats the app rules (the LAN stays physical for every app), the tunnel-app rule beats the direct carve-outs (a
node or not-chosen app enters the tunnel even for a `local` domain), and the "this device" rule beats the catch-all and
the into-tunnel rules. The overlay subnet route stays in `main`, so mesh peers stay reachable from every app, "this device"
apps included.

**Scope watcher** (`LinuxAppScopeWatcher`). It keeps `IDNETAPPS` / `IDNETAPP6` equal to "running app units an app assignment
routes, each with its gateway's mark" — in `IDNETAPPS` a CONNMARK set, in `IDNETAPP6` the scope's verdict (the reject pair
for a tunnel app, the `0x4946` MARK for a "this device" one). A watcher built with `ipv6: false` (the
session's one `LeakGuard.Ip6TablesAvailable()` answer) keeps `IDNETAPPS` alone: every rewrite and the stop flush run the
IPv4 restore only.
- It scans every `/sys/fs/cgroup/user.slice/user-*.slice/user@*.service/` subtree, descending through slices, so `app.slice`
  and nested slices are covered.
- `AppScopeName.TryParse` maps a unit name to a desktop-id. It knows the XDG convention
  `app[-gnome|-kde|-flatpak|-idnet]-<id>-<rand>.scope` and `app[-…]-<id>[@<rand>].service`, and snap scopes
  `snap.<snap>.<app>-<uuid>.scope` → `<snap>_<app>`, with `\xNN` unescaping. Other units (`session-N.scope`, `run-r….scope`) are ignored.
- App ids match with or without a trailing `.desktop`.
- Every tick reads the routes fresh, updates the port slots (`AppGatewaySlots.Update` — first, so a node's slot answers the
  flow hook before any connection carries its mark) and diffs path → mark against what is installed
  (`Diff` → `Added` / `Removed` / `Remarked`): a group whose gateway changed remarks its running scopes.
- It uses inotify on every scanned directory: any create/delete/move or queue overflow triggers a full rescan. A **5 s
  safety rescan** also re-reads the routes. When inotify cannot be initialised it falls back to a 500 ms poll.
- The first scan and apply run synchronously at connect, so apps already running are tagged before setup returns.
- **Atomic whole-chain rewrites.** Each change rewrites the sub-chains through `iptables-restore --noflush` /
  `ip6tables-restore --noflush` (flush + one rule per current scope in `IDNETAPPS`, the scope's verdict lines in
  `IDNETAPP6` + `COMMIT`), never per-rule add/delete. An `ipv6: false` watcher emits exactly ONE command — the
  IPv4 restore; the `ip6tables-restore` twin is skipped whole on every refresh and on the stop flush.
  - Why: under **iptables-legacy**, a rule whose cgroup directory has vanished (the scope exited) makes every later edit of
    that table fail with EINVAL, including `-D` of another rule. nft tolerates it.
  - A restore that names a path which vanished meanwhile fails as a whole and keeps the old content. The watcher warns once per
    streak and rewrites on the next tick.
  - Empty paths are dropped, because `--path ""` would match the root cgroup, i.e. every process. Paths with control characters are dropped too.

**Apply rules.**
- Entering or leaving app mode (any ENABLED `app` row ↔ none; disabled rows count as absent, `AppRoutes.FromRules` skips them)
  takes effect at the **next connect**, as on Android. Switching the last app row off mid-session is leaving its
  marking rules in place until then; while other enabled app rows remain it is the same as removing that app — live.
- Changing app rows during a Full-tunnel session with app mode on — a row added or removed, an app moved to another
  gateway (the store swaps one row's target; one enabled row per app) — applies **live** to the
  affected apps' new connections, within ~5 s (the safety rescan; no settings
  event reaches the platform layer). Removing every app mid-session leaves app mode on with no marked scopes until the next
  connect.
- Already-open connections are never moved either way: tagging is NEW-only, and a tagged flow keeps its connmark — its old
  slot, its old node.
- The Traffic rules card carries ONE apply badge on Linux (the panel head's `on-save` badge — rows save into a live session, the app-mode boundary is the next connect), and the Traffic rules hint names
  `idnet-client-linux run`.

**Teardown & crash recovery.**
- `TeardownFullTunnel` first stops the flow hook and the watcher, which flushes its per-scope rules. It then runs
  `NetConfig.TeardownAppMode` (flush `IDNETAPPS` and `IDNETAPP6` **first** — legacy iptables again — then unhook, flush and
  delete every chain, delete the tunnel-app rule at 97 by its masked `fwmark 0x4945/0xffff` selector, and drain every
  `fwmark 0x4946/0xffff` rule at 98 and 97 until none is left), then the full-tunnel teardown (LAN bypass at 96).
- `cleanup-routing` (systemd `ExecStopPost … --keep-leak-guard`, after `kill -9` — the stop hook keeps the
  guard's chains, a restart must not fail open) runs the same app-mode teardown first on Linux, then drains
  every rule at 96 and 98 with selector-less deletes (no CIDR or IP is known after a crash). It is all best effort and
  idempotent.
- The fwmark-scoped /32s are removed by the ordinary `RemoveTunnelRoute` delete form and the local-exit leftover cleanup.
- The doctor's routing probe reports the "this device" rules as current ([diagnostics doctor](../features/observability/diagnostics-doctor.md)).

**`run` helper — for terminal launches.**
- Usage: `idnet-client-linux run <desktop-id> [-- cmd args]`, as the desktop user (no root, no sudo; dispatched before the
  update-leftover cleanup).
- Without a command it starts the entry's `Exec` with field codes stripped, under the entry's canonical id. With `-- cmd` it
  runs that command tagged under the given id.
- It runs `systemd-run --user --scope --quiet --unit=app-idnet-<escaped id>-<8 hex>.scope -- <cmd>`, so the watcher
  recognises the scope. The id is systemd-escaped (`-` → `\x2d`; `/` → `\x2f` so it round-trips). The app's exit code is passed through.
- It fails clearly when `XDG_RUNTIME_DIR` is unset, when no user manager is reachable, or when `systemd-run` is missing.
- A launched app is routed if and only if its id is assigned to a gateway.

**Limits.**
- **Race window at app start.** Connections opened between scope creation and rule insertion stay direct. That is usually
  milliseconds with inotify and up to ~500 ms with polling. They are never broken, but this is not a hard no-leak guarantee.
- **Coverage gaps.** Apps started from a terminal, or by a WM that creates no app scope, are only caught through `run`. A
  second launch handed off to an already-running instance follows that instance's scope. Unit naming may change across DE releases.
- **cgroup v1 / hybrid** hosts are unsupported.
- **IPv6** of the tunnel apps is rejected so they fall back to IPv4 at once (the tunnel is IPv4) — but ONLY where the
  host's ip6tables is usable: the once-per-session `LeakGuard.Ip6TablesAvailable()` probe decides before any app
  rule installs, and a host without a usable ip6tables runs app mode WITHOUT the IPv6 half (one warning at start — the
  posture the [leak guard](../features/exit-routing/leak-guard.md) takes there), so there the tunnel apps' IPv6 is
  neither rejected nor exempted and, on a dual-stack host, leaves outside the tunnel. Where ip6tables IS usable: every other
  app's IPv6 is untouched, the "this device" apps' excepted — `IDNETAPP6` marks their scopes `0x4946` so the [leak guard](../features/exit-routing/leak-guard.md)
  lets them out direct while a tunnel-target guard stands, exactly like their IPv4 (before that the guard's v6
  catch-all dropped them, and a dual-stack destination waited for the client's own fallback).
- **Only TCP/UDP carries a node.** A tunnel-assigned app's ICMP and other protocols enter the tunnel without a slot and follow the
  table walk — rows top to bottom, then the `Default`; the fragments of a pinned UDP datagram follow its first fragment.
- **Ports.** During an app session every new non-app TCP/UDP connection leaving through the TUN gets a source port in
  1024–5055 (4 032 concurrent connections per destination address / port / protocol); a slot reused after more than 15
  nodes in one session re-points its surviving connections.
- **DNS is not per-app.** The assigned apps' lookups follow the session's fixed [DNS egress](#dns-fixed-egress) like everyone else's.
- Verified so far in WSL (Ubuntu 24.04, nft and legacy backends) with `systemd-run` scopes for the original single-mark
  design. Still to check on a desktop host at deployment time: real GNOME/KDE/Flatpak/Snap unit names, the exit node
  accepting the SNATed source, each node's exit IP, "this device" apps (host IP, MASQUERADE, the host's default
  `rp_filter`, the mesh reachable), open connections staying on their old node, large UDP datagrams of a
  pinned app, and a clean `ip rule` / iptables state after disconnect and after `kill -9` + `cleanup-routing`.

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
- **Clearing** (`StatsStore.Clear`, behind `POST /api/stats/clear`) — the Statistics page's "clear" button resets the journal: zeroes the lifetime cumulative and empties drop/session history, in memory AND on disk (flushed immediately). A live session is untouched — its counters are since-session-start and keep flowing; accounting is delta-based, so only post-clear deltas land in the new baseline.
- **Live status sources** — besides the counters, the sampler folds three engine status probes into every frame via source setters wired in `DesktopApp` (`Stats.SetDnsSource(() => Engine.DnsStatus)`, `Stats.SetPingSource(() => Engine.ControlRtt)`, `Stats.SetExitPingSource(() => Engine.ExitRtt)`), carried as optional trailing `StatsSnapshot` fields that the wire simply omits while null — no endpoint change for `GET /api/stats` or the SSE `stats` event:
  - `DNS` — the DNS-observation verification indicators behind the Routing page's panel, plus the session's effective DNS mode/provider/pins ([client DNS egress](../features/system-dns/client-dns-modes.md));
  - `Ping` — the control-link RTT to the server: `Engine.ControlRtt` reads the live session's `MeshNode` heartbeat-pong measurement — `lastMs`, then `avgMs`/`jitterMs` once ≥2 samples exist, plus `atUtc` (when the last sample landed); null while idle or before the first pong. Feeds the connection hero's ping badge below.
  - `ExitPing` — the RTT to the **effective exit node**: `Engine.ExitRtt` reads the live session's `MeshNode` active ICMP-probe measurement ([node-agent.md](../core/node-agent.md)) — the same `lastMs`/`avgMs`/`jitterMs`/`atUtc` shape plus `nodeId` naming the measured node; null while idle, while the exit target is "this device" (nothing to echo), with no advertising gateway, or before the first probe answer. The hero renders it as an Exit-ping metric tile next to Ping — hidden entirely while null, no placeholder dash.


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
  fabricate `read-error` events. Each failed
  attempt ALSO reaches the log journal at Info — `control reconnect attempt #N failed — <reason>; retrying in
  <backoff>s` (`Engine.ForwardControlLinkReconnectFailed`, off `MeshNode.ControlLinkReconnectFailed`) — so a
  journal-only reader gets the Warn loss → Info failures → Info restore sandwich instead of a hole where the
  failures are; the stats still grow no rows for them.

## In-session auto-reconnect

A TUN device can die mid-session (fd read error, interface reset): the pump task exits and — before this was added — nobody observed it, so the engine kept reporting Connected over a dead tunnel. `Engine`'s `ConnectionSupervisor` collaborator now supervises every session:

- **Detection** — each session's TUN pump is exposed as `MeshNode.TunPump`;
  `WatchForTunnelDeath` arms on the task and fires when it exits without cancellation — but a session a stop
  orphaned never re-arms the loop: `ArmReconnect`'s arm-time install-epoch check refuses it, so nothing is
  armed after the stop (see "The swap honours every stop" below).
- **Re-establishment** (`ConnectionSupervisor.ReconnectAsync`) — captures the dying session's immutable params first, tears it down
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
- **The swap honours every stop** — the disarm alone used to be only a promise: a Disconnect or a service stop
  landing while the loop was tearing the dead session down or dialing found no session and returned, and the loop then
  built a brand-new session that reached Connected with nothing left to stop it — the debris class coming back
  (the full-tunnel default route and the DNS redirect re-installed after "Disconnect & restore internet", or the
  process exiting while they install). `Engine` now records every stop where the session swap can see it: a **stop
  epoch** (`EngineContext.StopEpoch`, under the context's `Gate` lock — the former `_gate`) bumped by `DisconnectAsync` and `Shutdown()` before they read the context's session slot;
  every `ConnectCore` build carries the epoch its caller captured (`Connect` before its disarm, `ArmReconnect`
  together with the loop's `CancellationTokenSource`), and the swap refuses a stale epoch, a reconnect attempt whose
  token is no longer the context's `ReconCts`, or anything after `Shutdown()` — through the loser path that disposes everything the
  attempt built, error "connect superseded — a disconnect or shutdown came first". A user Connect parked in the
  platform's `CreateTun` when a Disconnect lands comes back superseded too; two quick Connect presses keep today's
  outcome (the first swap wins, the second gets "already connected or connecting") — only a Disconnect or Shutdown
  bumps the epoch. The epoch guards the arm side too: the swap records the install epoch (`EngineContext.SessionEpoch`,
  under the same lock) next to the session slot, and `ArmReconnect` refuses to arm when it no longer matches `StopEpoch` — a
  session a stop orphaned (a pump death landing between `DisconnectAsync`'s disarm and its teardown clearing
  the session slot) never re-arms the loop, since a loop armed there would carry the post-stop epoch, pass the swap and
  install a session after the stop. Every stop tears the session it orphans down, so the refusal never blocks a
  legitimate arm.
- **A stopped engine settles Idle** — `ReconnectAsync` re-checks its token between the teardown and the connect
  (a stop landed mid-teardown builds nothing), and its `finally` settles a stopped engine to Idle / "disconnected"
  with one frame — whether or not it still owned the loop slot — so a Disconnect during the backoff never leaves the
  UI on "reconnecting… (attempt n/10)". The same one frame can flicker transiently Idle when a user Connect supersedes
  the loop during backoff — the disarmed loop settles before the user's build installs its session milliseconds later
  — harmless by design. A `DisconnectAsync` that finds no session and no teardown in flight settles
  Idle the same way, still exactly one frame. Covered by `EngineReconnectCancellationTests`.

Unchanged: control-link flaps still ride Core's supervisor (`LinkLost`/`LinkRestored` in stats), and overlay-IP
reassignment (a server restart resets its allocator) still uses the interface-reconfigure path inside the session pump (`SessionPump.PumpAsync`).
The engine's own bounded loop keeps `MeshNode.ReconnectBackoff` (1 s → **30 s** capped, 10 attempts); the
two loops that run unbounded — the desired-state supervisor's curve and Core's control-link redial — run to 300 s.

## Control-link flap on the card

A session whose **control link** dies keeps its tunnel and its peers installed — only the link is gone — and the card shows the outage instead of freezing on `connected`. The handling is entirely in the OS-neutral layers (so Android inherits it — the SPA renders `status` verbatim):

- **The fact is announced.** `ControlPlaneLink.ReconnectAttempt(N)` (Core) → `MeshNode.ControlLinkReconnectAttempt` →
  `Engine.ControlLinkReconnecting` + the scalar `Engine.ControlLinkReconnectAttempt` (0 after a restore, the last attempt
  number while down). See [node-agent.md](../core/node-agent.md#heartbeat--reconnect-control-channel).
- **The card shows it.** `DesktopApp` subscribes alongside the stats store: `LinkLost` opens the outage, each
  `ControlLinkReconnecting` climbs, `LinkRestored` closes it — and **each edge raises `StateChanged`**, which is the SSE
  `state` frame source (`Web/Api/EventStreams`), so the restore is also the re-baseline frame the frozen UI never got.
- **The outage lives and dies with its session.** A session torn down WHILE its link is down never sees `LinkRestored` — the
  redial loop leaves by cancellation, and the next session's first registration is "a fresh start, not a restore" (Core's
  deliberate semantics). So the card clears the overlay at the **next** `SessionStarted` (`ClearLinkLossOverlay`), and the engine's
  `ControlLinkReconnectAttempt` scalar is zeroed both when a session installs and when it tears down — without this, Disconnect
  during a flap (the hero's Disconnect is always clickable) left a frozen false overlay on the next, healthy session.
- **The wording** rides the existing `status` field — no new field, no new frame type, no SPA change:
  `"control link lost — reconnecting (attempt N)…"` while `state == connected` and the link is down, otherwise exactly the
  engine's own line. It sits before the leak-guard overlay; the two never overlap (the guard's needs `state != connected`).
  The card numbers redials **per outage** — Core numbers them per node life, so the second flap of one session would
  otherwise open at "attempt 3".
- **Pacing**: the redial ladder behind the number runs 1→2→4…→**300 s** (`ControlPlaneLink.LinkReconnectMaxBackoff`), and
  a network change / `WakeReconnect` / `ForceReconnect` still skips straight to the next dial. Recovery after a long outage
  is therefore up to 5 minutes out unless the user or the platform wakes it — the accepted trade-off of the specification.

`ControlLinkLossOverlayTests` pins the whole shape end to end: real session → server killed → the overlay with attempt 1 and
a frame, attempt 2 with another frame, the server back on its own ports → back to `connected — <ip>` with the restore frame;
plus that a second flap in the same session numbers its redials from 1 again, and that the overlay never survives a session —
Disconnect during a flap, then a fresh connect, renders the honest `connected — <ip>` with no inherited outage.

## Graceful shutdown

Every stop entry point — SIGINT (the unit's `KillSignal=SIGINT`) / SIGTERM, Ctrl+C, the Windows SCM stop token — lands on the same
idempotent `ClientHost` `Shutdown()` closure, and its sequence is **bounded-synchronous**: the old fire-and-forget raced the process
exit, the teardown's child `ip`/`iptables`/`netsh` died mid-list and the host stayed half-configured (stale DNS redirect, half-deleted
rules, a surviving Windows block).

- **Completion seam** — `Engine.Shutdown()` claims the shutdown once (a second call is a no-op) and captures its teardown as
  `ShutdownCompleted` / `WaitForShutdownCompletion(cap)`; a shutdown that finds neither a live session nor an in-flight teardown has the
  signal completed at once.
- **Single-flight teardown** — the first `TeardownCoordinator.TeardownAsync` caller owns the kernel work and publishes `Session.TeardownCompleted`; later
  callers *await the owner* instead of returning at once, so the shutdown signal never rides a race loser (the classic one:
  `Shutdown()`'s `Cts.Cancel()` wakes the pump's `finally`, which reaches `TornDown` first). The owner always completes its signal from
  a `finally` — nobody hangs on it. The flip itself happens under the session's install lock (next bullet).
- **Setup and teardown share the session's install lock** — every pump setup step (the interface address, the
  exit-node NAT, the whole routing block, the overlay-IP reconfigure inside the reassignment watch) and
  the **Connected publication itself** run under the per-session `Session.InstallLock` through `SessionPump.RunInstallStep`, and
  `TeardownAsync`'s single-flight entry takes the same lock to flip `TornDown` — nothing else locks the session object. A
  stop landing mid-setup therefore waits for the step in progress instead of removing beside it, and every later step sees
  the flip (or the session's cancelled CTS) and is skipped: no route or NAT lands after the removals, and no `StateChanged`
  frame observes Connected after the Idle one. The **DNS bring-up** is the exception: its blocking half (`DnsGate.EnsureLocalDns`
  — install/proof/teardown, which can block for seconds: proof budgets, 2 s retry delays, a synchronous uci + dnsmasq
  restart) is enqueued to the engine's **dedicated DNS-gate thread** (`idnet-dns-gate`) and awaited by the pump OUTSIDE
  the install lock — the step under the lock only flips `DnsRoutingReady` — so a starved or slow platform command never
  occupies a pool thread nor the session's teardown lock; the gate thread takes `_dnsGate` itself and never takes
  `InstallLock`, so a pump awaiting a gate item cannot deadlock with teardown. Lock order
  is `InstallLock` → `_dnsGate` → the engine's gate lock (`EngineContext.Gate`, the former `_gate`; the frame a gate item
  fires runs handlers that read it); `TeardownAsync` takes `InstallLock` while holding nothing else, no code takes
  `InstallLock` while holding the gate lock or `_dnsGate`, and the Connected frame fires **after** the lock is released so its handlers never
  run under it. The trade-off: a wedged platform command inside a (non-DNS) step now holds that session's teardown until it returns —
  the bounded wait below still caps the stop, and each command keeps its own bounds; a wedged DNS-gate item holds the gate
  thread and every DNS-gate item queued behind it (teardown's removal is awaited through the queue), but never a pool
  thread. Covered by
  `EngineSetupCancellationTests` (a recording platform parks `ConfigureInterface` / `SetupFullTunnel` /
  `SetupExitNodeNat` on a test-controlled gate while a real session runs against a live in-process server; the three facts
  fail on `f4a65376`).
- **Bounded wait** — `ClientHost` blocks on the seam for `ClientHost.TeardownGrace` (**20 s**, under the Windows SCM ~30 s stop timeout,
  with room left for the SCM round-trip) **before** the stats `FinalFlush`, the app/single-instance dispose and `AppLog.DetachStore()` —
  so every final teardown line reaches the log store. A teardown wedged past the grace is logged `Error` and the exit proceeds; never a
  hang (on the service paths `ExecStopPost` / the start drain retry what the wedge left behind — an interactive run needs
  `cleanup-routing`).
- **Ride-over the in-flight teardown** — the teardown owner clears the session slot *before* the kernel removals, so a stop racing a
  `DisconnectAsync` can find the session gone while the route/DNS removal is mid-list; the engine tracks the owner's signal as
  `EngineContext.TeardownInFlight` and a no-session `Shutdown()` rides it — the exit never walks out mid-teardown.
- **Nothing installs after the stop** — `Shutdown()` bumps the stop epoch (see [In-session auto-reconnect](#in-session-auto-reconnect))
  before it reads the context's session slot, so a connect build still resolving — or the armed loop's next attempt — is refused at the session swap
  ("connect superseded — a disconnect or shutdown came first") and the stopped loop settles the engine to Idle from its `finally`:
  nothing installs behind the process exit.
- **The [hang watchdog](../features/observability/hang-watchdog.md) stands down for the teardown** — `ClientHost` runs the
  watchdog for the whole run (a dedicated monitor thread sampling the resolver's DNS query counter + thread-pool latency
  probes) and stops it at the TOP of this shutdown closure: a stall mid-shutdown is the exit's business, not a restart's.

Covered by `ShutdownTeardownCompletionTests` (gated recording platform proves the signal against the real teardown order, plus the
parked-wedge cap behavior and the ride-over, no root); the live Ctrl+C / SCM host checks are deployment-time verification per the issue.

## Data-plane transport (UDP / TCP)

A machine-wide, manual choice of how this device's mesh traffic travels — `udp` (default:
UDP to the coordination server, which relays every frame) or `tcp` (every frame over ONE TCP data-link to the
coordination server — for networks where UDP is lossy, policed or blocked). Either way the relay carries the traffic; the [LAN-direct lane](../core/PROTOCOL.md#lan-direct-data-plane) exists only for udp-transport clients on a shared LAN. Mechanics:
[node-agent.md](../core/node-agent.md#data-plane-transport-udp--tcp-data-link); when to use it and the TCP-over-TCP caveat:
[deploy-run.md](../guides/deploy-run.md#tcp-data-plane-transport).

- **Setting.** `routing.json` `Transport` (absent = udp; [routing settings](../features/exit-routing/routing-settings.md)),
  edited through the Connection page's `#transport-select` (UDP | TCP, `next connect` apply badge; optimistic PUT
  `{transport}`, reverted with a toast on failure; a change while connected adds `transport` to the reconnect banner).
- **CLI.** `--transport udp|tcp` overrides the file for this run only (`DesktopApp.TransportOverride`, like
  `--auto-update`) — any role, including `--exit-node`; the file keeps its own value.
- **Connect.** `DesktopApp.RequestConnect` passes `TransportOverride ?? Routing.Transport` as `ConnectParams.Transport`
  → `MeshNode.Options.Transport`. The `connect:` log line appends `· tcp` when tcp was REQUESTED; the post-registration
  `mesh up:` line reports the EFFECTIVE one: `· tcp`, or `· tcp→udp (server lacks data-link)` when the server offered no
  data-link (`SessionPump.TransportToken`). udp sessions add nothing to either line. Not part of `SessionInfo`/stats.
- **Escape routes.** The data-link dials the same server address as the control channel, so Linux full tunnel marks it
  (`SO_MARK`) and the macOS (`route add -host <server>`) / Windows (`<server>/32`) escape host routes — destination-only,
  no protocol selector — cover it exactly like control TCP and UDP (real-host verification remains a deployment item).
- An exit node may run with tcp; its clients' exit traffic transits the server either way (relayed by definition — an exit client is not a LAN-direct candidate).

## Command-line surface

One binary, one dispatch table (`ClientHost.RunAsync`), and a **generated** help table:
`Cli/CliUsage.For(binary, tagline, includeRun)` builds the `-h`/`--help` text beside the commands it documents
(one row per dispatched command, the invocation name per binary, the Linux-only `run` row toggled per platform),
so help and dispatch cannot drift the way the hand-maintained `Usage` consts did (`port-forwards` went missing,
deleted command names outlived their removal). The Linux binary passes it; macOS/Windows keep hand-written
text until they adopt it.

* **`-h`/`--help` short-circuits every subcommand** — `peers`, `doctor`, `status`, `connect`, `disconnect`,
  `rules` each print their one-line usage and exit **0** doing
  nothing; top-level `-h` prints the whole table.
* **`CliOptions.Parse` is strict**: an unknown option is `error: unknown option: <arg>` + usage, exit **2**;
  `--web <value>` always consumes the following non-flag argument — a non-`off`, non-numeric one is
  `error: bad --web port '<v>'` exit 2 (`--web abc` used to read as bare `--web` and swallow `abc` as the config
  path); `--web` followed by another flag stays bare (default port).
* **`-v`/`--version`** prints the one line it always printed; a trailing `--verbose` appends the environment block
  (`App/VersionInfo.cs`): `config dir`, `uid` (`geteuid`, `n/a` on Windows), `cgroup v2: yes|no`
  (`/sys/fs/cgroup/cgroup.controllers` marker) and `transport` (routing.json's answer for the next connect) — a
  field report quoting the process's whole picture.

### The web token — precedence, file, banner

At start the token resolves **`--web-token` flag > env `IDNET_WEB_TOKEN` > the token file > generated**
(`ClientHost.ResolveWebToken`). A token this run generated persists to **`<config dir>/web-token`** (Linux/macOS
`~/.config/idnet/web-token`) with shape **`{url}\n{token}`, mode 0600** (`File.SetUnixFileMode` on Unix — also
tightening an existing file a restart rewrites; Windows keeps the installer's ACL-restricted `web-token.txt` beside
the exe, Android passes no file). The one content contract (`ClientHost.TokenFileToken`, shared with the CLI
readers): the token is the file's **last non-empty line**, so a bare token-only file reads identically; every read
failure (absent, empty, unreadable) reads as unset and falls through to generating. The next start **reads the file
back**, so the token — and every one-shot command's auth plus any open browser session — survives restarts instead
of minting a new secret. The file is **deleted** when the run doesn't own the token: `--web off`, an
operator-supplied token, or a failed web start (`TokenFileActionFor`).

**stdout honesty:** a token this run generated (or reused from the file) is never printed — the banner says
`web ui : <url>   token file: <path> (0600) — this run generated the token, so it lives there instead of on stdout`
plus `open : <url>/?token=<token read from <path>>` (`FormatWebUiBanner`), so journals and scrollback carry no
secret. An operator-supplied token is their own value and keeps the ready-to-open lines with it.

### One-shot commands against the running instance

`status`, `connect [profile-name]` and `disconnect` join `peers`/`doctor` and drive the **running
instance's web API** through the shared `Cli/OneShotClient` — Bearer auth, 5 s timeout. The **target** resolves
(`OneShotClient.ResolveBaseUrl`): host `--web-host IP` (an IP literal, the daemon flag's rule and wording) >
the token file's URL line > `127.0.0.1`; port `--web-port N` > the URL line's port > 8788. The URL line counts only
in the writer's `{url}\n{token}` shape — two or more non-empty lines, a one-line file is a bare token — and only as
`http://<IP literal>:<port>` with an explicit port and no path; anything else is ignored and the loopback default
stands. An unspecified bind reads as loopback (`0.0.0.0` → `127.0.0.1`, `::` → `::1`), so a client bound to a LAN
address (OpenWrt's `uci idnet.main.web_host`, a desktop `--web-host IP`) stays reachable with no flag — the bind
address the client recorded next to the token is enough, and `--web-host` corrects a stale file in one step.
Unreachability is `error: cannot reach the running <binary> web ui at <host>:<port>: … — start the client first (or
pass --web-host IP / --web-port PORT)` on stderr, exit 1 — the host and port actually tried, not a hard-coded
loopback. Token resolution is **`--web-token` > `$IDNET_WEB_TOKEN` > the token file** for all five one-shots — the
file fallback lets every one authenticate on the machine that started the client with no explicit token. The
file-editing command (`rules`) needs no token at all. A 401 from
any of them exits 1 with the `pass --web-token TOKEN … or set IDNET_WEB_TOKEN` guidance.

| Command | What it does | Exit codes |
|---|---|---|
| `status [--web-port N] [--web-host IP] [--web-token T]` | pure **echo** of `GET /api/state` — `state`, `profile`, `overlay IP`, `gateway` (the active gateway's name + id from `gateways[]`), `web ui` URL (the resolved target); absent fields echo `—`. The state echo; `doctor` is the active checklist suite | 0 echoed · 1 unreachable/unauthorized/malformed body · 2 usage |
| `connect [profile-name] [--web-port N] [--web-host IP] [--web-token T]` | `POST /api/connect`. The client keeps ONE profile, so the name argument is accepted for compatibility — it resolves to an id through `GET /api/profiles` when it matches the stored name, and anything else (an unmatched name, a raw id, no argument) rides along and the server resolves it to the one profile; a bare connect, a stale id and the stored name all land on the same profile. On 202 prints `connect requested — follow it in the web ui at …` (the resolved target) | 0 accepted · 1 unreachable/unauthorized · 2 usage **or server refusal** (400/409 messages echoed verbatim: nothing imported, bad key — an unknown target is never a refusal any more) |
| `disconnect [--web-port N] [--web-host IP] [--web-token T]` | `POST /api/disconnect` — the session teardown runs server-side (the web UI follows it over SSE); the app and its web UI keep running | 0 accepted · 1 unreachable/unauthorized · 2 usage |

### Start warnings and TUN errors

`App/StartupWarnings.cs` prints at most two lines, once per start, on **stderr** beside the banner: a TUN-capability
probe runs before the web plane comes up (euid 0, or effective `CAP_NET_ADMIN` via `capget` on Linux; Windows reads
as capable) and a "no" while the UI serves gives `web UI will run but connect needs root or CAP_NET_ADMIN — sudo or
setcap` (the run continues — UI and file commands work; connect would die on EPERM); a non-loopback `--web-host`
bind (anything but 127.0.0.0/8 or `::1`) gives `web UI is exposed on the network (bound to <host>) — the token
guards it`. TUN open failures translate their errno instead of a blanket hint — `EPERM`/`EACCES` name root or
CAP_NET_ADMIN, `ENOENT`/`ENODEV` say `try: sudo modprobe tun` (`LinuxTun.Describe`;
[node-agent](../core/node-agent.md)) — and `LinuxPlatform.CreateTun` appends nothing on top.

## Service mode (headless)

```
idnet-client-linux --config /etc/idnet/office.json [--web off] [--transport udp|tcp]
idnet-client-linux --config 'https://admin.example.com/join/AbC…'   # the one-time join link
```

`--config FILE|URL` (a bare positional path/url works too) is the whole setup: it imports the profile, connects in
a full tunnel — all of this host's
traffic routes through the mesh's advertised exit node, shaped by the ONE table in `routing.json` (the CLI is `rules
enable|disable <ruleId>`, live, no reconnect) — and on a
failed initial connect **stays up**: the web UI can import a fresh config (outdated server key, revoked device) and retry without restarting the
service. A `http://`/`https://` value is a join link, fetched (and thereby consumed) over HTTP; anything else is a
config file. The `cleanup-routing` subcommand = crash recovery for leftover full-tunnel rules, including the
[per-app tunnel](#per-app-tunnel-linux) chains and rules (the tunnel-app rule at 97, the "this device" rules at 98 / 97),
and **also the lift of a standing leak-guard block**.
The command runs the ONE shared `NetworkReset.Run`
sequence — the same one the web UI's Diagnostics → Network settings action runs ([above](#the-local-web-api-token-gated)),
so the two surfaces cannot drift: `CleanupRouting()` (which never touches the guard: every automatic drain — the service
start's, the stop hook's — runs only that half), then `CleanupLeakGuardDebris()`, then `TeardownExitNodeNat()`, then the
probe. `--keep-leak-guard` drains the routing, skips the guard debris lift and keeps the block, which is the shape of the
systemd `ExecStopPost` (`ExecStopPost="<binary>" cleanup-routing
--keep-leak-guard`; a unit installed by an older build gets that one line rewritten by the running service at its next
start) — but the **exit-node NAT leaves in BOTH modes**: it is crash debris (state a killed session or a lost exit role left
behind), not routing state a standing connect desire owns, so a host that crashed out of the exit role is cleaned even by
the stop hook. The command **verifies afterwards**: the
Linux platform probes read-only (`ip rule show`, `iptables -t nat/-t mangle -S`, `ip6tables -S`) and
`NetConfig.RoutingLeftoversPresent` flags any rule left in idnet's own priority slots 96–100 or any of its named chains
(the exit-node `IDNET`/`IDFWD` chains never count as leftovers — the reset tears that NAT down before the probe; the leak-guard chains count as
markers only when the run was allowed to lift them, i.e. without `--keep-leak-guard`; a probe that cannot run reads clean, other
platforms default clean — the probe is Linux-only, so `ok` on macOS/Windows is best effort); leftovers → exit **1** + a `re-run with sudo: sudo idnet-client-linux cleanup-routing` hint instead of
the "…left behind removed." success line — an unprivileged run can no longer claim a removal it was not permitted to do.
The routing/DNS drain (guard half never included)
also runs **automatically once at every service start, before the auto-connect** — keyed on the
**service shape** (`--config` still present at first boot, or a parent PID of 1: systemd started us; an interactive or
`sudo` run from a terminal never drains a live service's state) rather than on the `--config` argument, which is scrubbed after the first boot (best effort, after the single-instance guard, so it can never touch a
live instance's rules) — container/headless runs and any unclean stop (even before `ExecStopPost` ran) no longer connect on
top of a killed run's debris, which is what the deploy docs always promised. `--log-level debug|info|warn|error` sets the minimum kept in the ring, the log store and the web
UI log (env `IDNET_LOG_LEVEL` when the flag is absent, then `<config dir>/settings.json`, then the default `debug`
during trial operation; invalid value = usage error, exit 2); the stderr mirror — the journal for a service — always
starts at info, so debug lines are read from the Logs page / `idnet.db`. The same level can be changed live from the
Logs page, which persists to that settings file without a restart ([logging](../features/observability/file-logging.md#levels),
[deploy-run](../guides/deploy-run.md#log-level)).
Diagnostics are plain `AppLog.Debug` lines (no `[diag]` prefix). Every connection runs the per-client session, so there
is no sealing option; an unknown option is a usage error. A handshake the server drops (revoked device, outdated config
or changed server key) surfaces once as `the server did not accept the connection — the device may be revoked, or the
config is outdated / the server key changed; import a new config` and is not retried.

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
- A **self-update re-exec** child is the one second process that waits instead of refusing: the old process
  announces its PID in `IDNET_REEXEC_PARENT_PID` (`SelfInstall.ReexecStartInfo`) before it spawns the new binary and
  exits, and the child — `SelfInstall.WaitForReexecParent` in `ClientHost`, right before the bind — waits a bounded
  time (`ClientHost.TeardownGrace` + 10 s) for that process to release the socket, consuming the announcement so
  nothing the client launches later inherits it; on expiry it binds anyway. The hand-over lives in
  [client self-update](../features/client-updates/client-self-update.md).
- A **bare** `idnet://` argument is marked a deep link (`StartOptions.ConfigFromDeepLink` — an explicit `--config FILE|URL`
  never sets it). When no running instance was reachable to take the hand-off, the process **stops where it stands**: stderr
  `error: no running client instance — start it first …`, **exit 2**, before any TUN/port/web-port work (the old
  "fresh instance imports and auto-connects" path died with it: starting a full client from a scheme click looked like
  nothing had happened once the unprivileged bind failed far from here). Service mode's `--config URL` import-and-connect on
  a machine with nothing running is unchanged — that flag IS the instance.
- The socket is unlinked on shutdown.

**URL-scheme registration (Linux)** — `scripts/url-scheme.sh`: writes
`~/.local/share/applications/idnet.desktop` (`Exec=idnet-client-linux %u`, `MimeType=x-scheme-handler/idnet;`,
`NoDisplay=true`), then `update-desktop-database` + `xdg-mime default`. `--remove` unregisters. After that, a
browser link tap routes straight to the running client — with none running it gets the honest exit-2 refusal above,
never a silent doomed second start.

The client installs itself: `idnet-client-linux install-service [--join URL|FILE]` (or the one command from
[`INSTALL.md`](../../INSTALL.md)) copies the binary to `/usr/local/bin/idnet-client-linux` and writes unit
`idnet-client-linux.service` — `User=root` (TUN + routing need `CAP_NET_ADMIN`; `setcap cap_net_admin+ep` on the
binary is the unprivileged alternative for interactive use), `Restart=always`, `KillSignal=SIGINT` (graceful
teardown), `TimeoutStopSec=30` (over
`ClientHost.TeardownGrace`'s 20 s — at the old 10 s a slow teardown was SIGKILLed before the bounded-exit path
could run, the last log lines lost with `DetachStore` never reaching the store; the server unit keeps 10),
`ExecStopPost="<binary>" cleanup-routing --keep-leak-guard` (quoted like `ExecStart`; the stop hook drains
the routing but keeps the leak guard, and legacy units are migrated at service start), and the `tun` module load at boot (`/etc/modules-load.d/idnet.conf`). A
re-run updates the binary and restarts the service **without rewriting the unit**, so a pinned `--web`/`--exit-node`/
`--config` survives; `--exit-node` also persists `net.ipv4.ip_forward=1` in `/etc/sysctl.d/90-idnet.conf`;
`uninstall-service [--purge-data]` removes it — after `disable --now` it drains the routing/DNS state and removes the
leak-guard chains with the service, and it removes the exit role's host state with it (the drop-in, whose removal also reverts `ip_forward`, plus the `IDNET`/`IDFWD` chains). See [install and update](../features/client-updates/install-service.md). The generated UI token lives in the service user's **`~/.config/idnet/web-token`**
(0600) and never reaches the journal — `journalctl -u idnet-client-linux | grep 'token file'` only names the path;
read the token with e.g. `sudo cat ~root/.config/idnet/web-token` (the installer prints the same hint). A token
pinned via `--web-token` / `IDNET_WEB_TOKEN` in the service environment stays operator-only and the file is removed.
The unit's optional environment file is the client's **own** `EnvironmentFile=-/etc/idnet-client/web.env` (put
`IDNET_WEB_TOKEN=…` there, 0600, to pin a token; absent = nothing read and the generated `web-token` applies) — never
the server's `/etc/idnet/web.env`, so on a host running both the client does not pick up the server's admin token, and
`uninstall-service --purge-data` removes only `/etc/idnet-client` and the config dir, leaving `/etc/idnet` to the
server. The install output names the file. A unit installed by an older build keeps its old
`EnvironmentFile=` line (an update never rewrites the unit) until it is reinstalled: `uninstall-service`, then
`install-service`.

## MVP limits

- One tunnel at a time (one `Engine`); membership of different servers = multiple profiles, not concurrent sessions.
- No tray icon or native GUI — the embedded web UI (or CLI) is the whole interface. No polkit agent yet — non-root interactive use means pre-granted `CAP_NET_ADMIN`.
- The `IDNETDNS` redirection (see above) needs root/CAP_NET_ADMIN like the rest of the client; without it the local
  resolver still answers on `127.0.0.1:15353` but the host has to point its resolver at it manually. Android's
  `VpnService` bakes a resolver pointing into its tunnel in dns-forwarding mode instead — 127.0.0.1, or an unowned
  overlay address on devices whose `VpnService.check` rejects loopback DNS servers
  ([android-client.md](android-client.md#dns-fixed-egress)).
