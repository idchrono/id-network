---
type: Component
title: Android client (IdNet.Client.Droid)
description: .NET for Android client reusing IdNet.Core with platform-specific TUN, in-tunnel DNS answering (per-device direct-doh/system modes via TunDnsResponder), exit-node selection, a UDP/TCP data-plane transport switch, and the one-time join-link flow.
tags: [android, client]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-24T14:39:02Z }
sources:
  - id: dns-plan
    resource: plans/features/dns-two-mode-unification.md
    title: Feature plan (two DNS modes on every client; TunDnsResponder resurrect)
  - id: settings
    resource: src/IdNet.Client.Droid/ProfileStore.cs
    title: ConnectionSettings (FullTunnel, AllowedApps, PreferredExitNodeId, Transport, DnsMode, DohProvider)
  - id: responder
    resource: src/IdNet.Core/Dns/TunDnsResponder.cs
    title: TunDnsResponder + TunIp — the in-tunnel DNS answering (zone, pinned host, protected DoH, no UDP fallback)
  - id: service
    resource: src/IdNet.Client.Droid/IdNetVpnService.cs
    title: AddDnsServer + responder wiring, provider pre-resolve before Establish()
  - id: applog
    resource: src/IdNet.Client.Droid/AppLog.cs
    title: AppLog — Debug/Info/Warn/Error ring (500) + Serilog logcat sink (tag idnet, d/i/w/e), level fixed by the release default
  - id: logactivity
    resource: src/IdNet.Client.Droid/LogActivity.cs
    title: log panel — D/I/W/E marker column + per-level colour
---

# Android client (IdNet.Client.Droid) — architecture

.NET for Android (`net10.0-android`, built against API 36 — the minimum the .NET android workload accepts; runs on Android 8+, including 15) app that reuses `IdNet.Core` unchanged: the same control-plane JSON framing, UDP wire protocol, handshake, heartbeat supervisor and full-tunnel routing logic run inside the phone process. Only platform plumbing is new — three pieces plus a plain code-built UI (`MainActivity`).

## The two seams into Core

- **`ITun` → `AndroidTun`**: Android hands out an already-configured tunnel fd from `VpnService.Builder.Establish()` (no `/dev/net/tun`, no root). Reads block for packets apps send; writes deliver decrypted mesh frames into the stack.
- **`Options.ProtectSocket`** (`Func<Socket,bool>?`): called on every idnet socket — UDP data plane at construction, TCP control before connect, and (tcp transport) the TCP data-link before connect. Android passes `VpnService.Protect((int)socket.Handle)` so idnet's own traffic bypasses its tunnel (loop avoidance). On Linux the hook stays null and SO_MARK policy routing does the job instead; Core guards that path with `OperatingSystem.IsLinux()`.

## Chicken-and-egg: IP before establish, establish needs IP

`Builder.AddAddress()` requires the overlay IP, but MeshNode only receives it after registering — which wants a TUN. **`DeferredTun`** (Core) closes the loop: registration runs against it while writes buffer (bounded, drop-oldest); once `OverlayIp` arrives the service configures routes (`100.64.0.0/16`, plus default when full-tunneling — with the configured local subnets carved out as disallowed routes), calls `Establish()`, and attaches an **`AndroidTun` wrapped in `TunSelfTest`** (Core) which flushes everything in order. The wrapper is transparent for mesh traffic but can inject liveness probes into the tunnel and swallow their kernel-generated replies before routing — see [In-session auto-reconnect](#in-session-auto-reconnect).

## Service lifecycle (`IdNetVpnService`)

- Started foreground with type **specialUse** (subtype "vpn" property) — mandatory FGS typing on Android 14+; ongoing notification, tap returns to MainActivity.
- Manifest: service exported under `BIND_VPN_SERVICE` + intent filter `android.net.VpnService`, which also surfaces it in the system's *Always-on VPN* picker; settings persist in SharedPreferences so unattended restarts work.
- Consent flow: first launch goes through `VpnService.Prepare()` → system dialog (`OnActivityResult`) before `StartForegroundService`.

## Exit-node selection

The phone **consumes** exit-nodes advertised by other mesh members (the server's always-on embedded exit node — see
[server.md](../server/server.md#embedded-exit-node-embeddedexitnode) — plus Linux clients running `--exit-node`, see
[node-agent.md](../core/node-agent.md)); it cannot advertise one itself
(NAT from a phone is not supported). The chain-connection feature that preceded this was removed in its place: there are no more
multi-hop profiles, and only split (apps allowlist) and full tunnel remain.

- **Discovery** — gateways arrive with peer updates (`Register.Gateway` flag); `MeshNode.GetAvailableGateways()`
  is the live snapshot. While connected and at least one gateway exists, `MainActivity` shows an **"Exit node"**
  row: a label ("auto" or the first 8 hex of the chosen id) plus a spinner — "auto (first available)" followed by
  one entry per gateway (`<nodeIdHex> (<name>, <overlayIp>)`). The list is rebuilt on every state refresh and the
  persisted choice re-selected when it still exists.
- **Selection** — picking an item persists `PreferredExitNodeId` in the global connection settings (see below)
  and applies it immediately via `MeshNode.SetPreferredGateway(nodeIdHex)` — no reconnect: Core re-picks the exit
  peer for internet-bound traffic (`preferred → anchor → first available`) and sends a `SelectGateway` control
  message, so the server stores the preference for that client. DNS does not follow the selection — foreign-name
  egress is the phone's own [DNS mode](#dns-two-modes-direct-doh-system).
- **At connect time** — the persisted choice rides into `ConnectionConfig.PreferredExitNodeId` →
  `MeshNode.Options.PreferredGatewayNodeId`, so an always-on restart resumes with the same exit-node. If that
  gateway is gone, Core falls back to auto-pick (the preference clears on its `PeerLeft`).

**Proxy mode is long gone** — the no-VPN `IdNetProxyService` was deleted earlier: `ProxyMode` is not a field of
`Profile` or `ConnectionConfig` and there is no proxy UI.

## In-session auto-reconnect

The tunnel can die while the service runs — most commonly when Android tears the VPN down itself (Wi-Fi↔LTE handover, airplane mode): `AndroidTun`'s read loop hits EOF and exits with no observer, leaving a node "running" on a dead fd. An overlay-IP reassignment after a server restart breaks it too: the VpnService address is fixed at `Establish()` time, so the phone keeps holding a stale one. Worse, some Android builds (observed on an API 35/36 emulator) race netd's wiring of the fresh interface — `Establish()` returns an fd whose read loop dies within milliseconds ("No such device"), or never reads at all: the app sits "connected" with tx=0 forever and no log trace. `IdNetVpnService` supervises every session against all three failure shapes:

- **Dead-on-arrival check** — a non-null pfd is not proof the tunnel works. After attach, connect waits up to 1 s for
  the pump task (`MeshNode.TunPump`) to exit; if it does, the attempt fails with `TunnelDeadOnArrivalException` and a
  fresh `Establish()` gets another try — automatically via the loop below when the failure came from a user Connect.
- **Pump-death detection** — once past that window, `WatchForTunnelDeath` arms on the pump task and fires when it exits without cancellation; an already-running reconnect loop is logged ("deferring to it"), never swallowed silently (the unlogged swallow was how sessions reached "connected" over a dead data plane with no trace).
- **IP-reassignment watch** — a 5 s poll compares each live node's `OverlayIp` against the address baked into the
  VpnService at Establish time; a mismatch tears down and re-establishes (the only way to change an Android VPN's
  address in place).
- **TUN self-test** (`StartTunSelfTest`, every 30 s, skipped when an app allowlist is set — with one the kernel does not divert its own generated traffic into the tunnel) — covers the reader that never exits but also never reads: `TunSelfTest.ProbeAsync` injects an ICMP echo request addressed to our own overlay IP; the local stack answers it and routes the reply out via the `100.64/16 dev tun` route, so only a live reader sees it (the wrapper swallows such replies by their magic id/seq before mesh routing). Two consecutive misses re-arm the loop; one success resets the count.
- **Re-establishment loop** (`ReestablishLoopAsync`, its own CTS) — each attempt is one atomic gate-serialized transition: every session change (fresh/superseding user Connect, loop attempts, Stop's teardown) runs through `TransitionAsync` under `_transitionGate`, so a user Connect can never interleave with an in-flight reconnect attempt on the shared session fields. Teardown + full reconnect with the captured config: up to `MeshNode.MaxReconnectAttempts` (10) attempts at `MeshNode.ReconnectBackoff` backoff (1 s → 30 s capped, ≈3 minutes). The notification shows "reconnecting…" then the usual connected line; on exhaustion — state down + "idnet: reconnect failed after 10 attempts — press Connect". Loop-initiated failures do not post user-facing "failed" notifications.
- **Counter resets** — when a session reaches Connected, and while the loop is armed also when a new default network
  becomes available (`NetworkCallback.OnAvailable` resets it and pokes the loop) — so outages longer than the ≈3-minute
  budget can still recover. A first-time connect failure arms the loop only for the transient dead-on-arrival case; other registration failures (server refusal, PSK mismatch) still end in a visible "failed" notification without retrying.
- **User intent wins** — Stop/Disconnect cancels the loop immediately; a new Connect supersedes it (the "connection
  already active — restarting" path); `OnDestroy` also cancels and takes the transition gate best-effort (2 s) so its teardown doesn't race an in-flight connect.

Control-link flaps are unchanged: Core's supervisor reconnects those (unbounded), and network handover still calls
`ForceReconnect()` as before.

## DNS (two modes: direct-doh | system)

DNS is a client-side choice, mirroring the desktop's two-mode story ([client DNS modes](../features/system-dns/client-dns-modes.md)):
the server neither serves nor advertises DNS, and the phone never steers its :53 anywhere. The per-device choice lives
in the global connection settings (`ConnectionSettings.DnsMode`, default `system`; a stored `"gateway"` from the
steering era — or any unrecognized value — reads as `system` through `EffectiveDnsMode`):

- **`system` (default)** — idnet touches nothing: no `AddDnsServer`, no responder, no resolver. The phone keeps its
  normal resolvers and their :53 rides the tunnel as ordinary traffic; `*.idnet` names are reached by overlay IP.
- **`direct-doh`** — the phone's DNS is answered on the tunnel fd:
  1. **Pre-resolve before `Establish()`** — the provider host (from `ConnectionSettings.DohProvider`: a preset
     `cloudflare`/`google`/`adguard` or a custom https URL, through the shared `DohProviders` table) is resolved over
     the ordinary network while the VPN is not yet up (bounded, kicked off to overlap registration; on failure the
     provider's own name answers SERVFAIL until reconnect, everything else works).
  2. **`builder.AddDnsServer("127.0.0.1")`** — the platform resolver sends its queries to loopback, which lands inside
     the VPN as ordinary packets on the tunnel fd (UDP/53 to 127.0.0.1:53).
  3. **`TunDnsResponder`** (`src/IdNet.Core/Dns/TunDnsResponder.cs`, resurrected from the archived
     android-dns-over-https design) consumes those packets off the tunnel's read loop and answers as raw IPv4/UDP
     packets (the `TunIp` codec computes correct IPv4 + UDP checksums — the kernel validates them on delivery):
     `<device>.<network>.idnet` from the live member directory (same normalization as the desktop resolver), the
     pinned provider host from the pre-resolved cache (recursion guard — its name never reaches DoH), and foreign
     names over `DohClient` on **protected sockets** (`VpnService.protect` — direct egress outside the VPN).
     **No plain-UDP fallback**: a DoH failure answers SERVFAIL, the same posture as the desktop resolver.
  4. The responder is disposed **before** the node at teardown (its directory reads the node's peers).

Unlike an Android VPN's `AddDnsServer` of old there is no in-place VPN rebuild for DNS — the tunnel address is fixed
per session and the responder needs no changes mid-session (the provider pin is refreshed by the pre-resolve at every
connect). The old "DNS through the exit node" steering switch (and `MeshNode.Options.SteerDns`, which no longer
exists) is gone entirely — split mode is unaffected, as it always was.

## Configuration storage (`ProfileStore`)

Multiple named profiles live as one JSON array in SharedPreferences; a spinner switches between them, New/Import/Edit/Delete manage the list, and the active index persists so an always-on restart reopens on the same profile. A config saved by a pre-profiles build (flat `host`/`tcp`/... keys) is imported once under its host name. The UI wraps everything in a ScrollView with `AdjustResize`; without it the soft keyboard pushes fields off-screen.
- Network handover: a `ConnectivityManager` default-network callback invokes `MeshNode.ForceReconnect()` — closes the control socket so Core's supervisor reconnects on the new network immediately instead of waiting out its 60 s dead-link deadline. Teardown cancels the node's CTS (server observes PeerLeft) and disposes through DeferredTun ownership.

## Joining a mesh (the one-time join link — the primary flow)

1. On the server's web UI, **Add device** (name only — every minted config is stealth-by-default; the legacy
   `stealth` body field is still accepted but ignored) → a **one-time join link**
   (`http://<server>:<web-port>/join/<token>`) is shown with a **QR code** and a live expiry countdown
   (single-use, 10 minutes — the first import burns it; the admin UI never sees the key itself).
2. **Scan the QR** (phone camera → browser → the join page) and tap **"Open in idnet app"**. The browser fires
   `idnet://join?url=<…/join/<token>/config>`, which the app's intent filter routes to **`JoinActivity`**
   (`AndroidManifest`: `VIEW` + `BROWSABLE`/`DEFAULT` + `scheme=idnet host=join`): a near-transparent activity that
   fetches the config on a worker thread (Core's `ClientConfig.FetchAsync` — this is what consumes the token),
   imports it, toasts "profile '<name>' imported — press Connect", and hands the user back to the main screen.
   Every outcome (imported / expired / used / offline) ends in a toast + main screen.
3. **Connect** → accept the system VPN dialog. The app connects with the imported node key, so the server admits it
   from its `clients.json` record (and "Revoke" later disables exactly this device — and kills any unspent link of it).

Copy-paste twin: **Profiles → Paste** opens a dialog pre-filled from the clipboard for a link or a raw config JSON
(links are fetched + burned, JSON parsed in place). File fallback: **Profiles → Import** points the system document
picker at a config JSON (the join page also offers "Download config (.json)") — for old servers, offline transfer or
headless channels. All three paths share **`ProfileImport`**: unique name, the per-client identity
`NodeKeyHex`/`ClientId`/`Network`/`DeviceName` carried verbatim, and a **hostname fix** — the phone connects by IPv4
literal only, so a config whose `server` is a hostname is resolved (first A record) at import and the IP stored; an
unresolvable host fails the import with "cannot resolve '<host>' — enter the IPv4 address in ⚙ Settings → Edit"
instead of saving a profile that could never connect.

The imported profile's node key is **not editable** in the profile editor (it is the per-client identity the server
minted); the PSK field is shown as "from imported config". There is no other join flow: a profile without an
imported config (no node key / network) cannot connect — Connect refuses it with a hint to import a fresh config.
(The removed legacy form — manual `Host` + `PSK` + a locally generated keypair — is no longer accepted by the server.)

## Connection settings (global, not per-profile)

Full-tunnel mode, per-app selection, the preferred exit-node, the **data-plane transport**, the **DNS mode** and the **local subnets** are **global connection settings**, not per-profile fields — LAN bypass has no server-side meaning, so it is configured only on this device.
The main screen shows a **Full tunnel** checkbox, a **Resolve names over DoH** checkbox, a **TCP transport** checkbox
under them, an **Apps** label/button that opens the app picker, and (while connected)
the **Exit node** spinner; the ⚙ Settings screen (`ProfileSettingsActivity`) carries the profile list plus a **Local subnets** field — comma-separated CIDRs saved with one button. All of it applies to whichever profile is currently selected. `ProfileEditActivity` no longer carries these
fields — it edits only connection identity (name, host, ports). Sealing is unconditional in current builds — there is
no stealth checkbox or profile field anymore (`ProfileStore.Profile` has no `Stealth`; old profiles carrying one are
ignored on load and dropped on the next save), and the connect log line prints `stealth=always`.
The `ProfileStore` persists the settings as one JSON blob (`connection_settings_json`) in SharedPreferences alongside the active profile index, so they survive restarts independently of any single profile; a saved value without the newer key deserializes to its default.

**TCP transport** (plan tcp-data-transport) — `ConnectionSettings.Transport` (`"udp"` default, `"tcp"`; a missing key, null or any other value reads as udp through the `[JsonIgnore] EffectiveTransport` property, normalized locally because Droid only references `IdNet.Core`). Ticking the checkbox ("TCP transport (relay all traffic over TCP; for networks where UDP is lossy or blocked)") saves immediately and applies at the **next connect**: `MainActivity.Connect` puts `EffectiveTransport` into `ConnectionConfig.Transport`, `IdNetVpnService` passes it as `MeshNode.Options.Transport` (reconnects reuse the same config), and the connect log line shows `transport=tcp|udp`. In tcp mode the phone sends no UDP at all — every frame rides one protected TCP data-link to the server (relay-only); a server without data-link support leaves it on UDP with the diag line `transport: server has no tcp data-link — using udp` in the app log. Mechanics: [node-agent.md](../core/node-agent.md#data-plane-transport-udp--tcp-data-link).

**Resolve names over DoH** (plan [dns-two-mode-unification](../../plans/features/dns-two-mode-unification.md)) —
`ConnectionSettings.DnsMode` (`"system"` default, `"direct-doh"`; a missing key, a stored `"gateway"` from the
steering era or any other value reads as system through `EffectiveDnsMode`). The checkbox ("Resolve names over DoH
(direct — from this phone's own connection). Off = system DNS (don't touch)") saves immediately and applies at the
**next connect**: checked, `MainActivity.Connect` puts the provider (`ConnectionSettings.DohProvider`, through
`SafeDohProvider`) into `ConnectionConfig.DohUrl` and the service runs the [in-tunnel DNS
responder](#dns-two-modes-direct-doh-system) described above; unchecked, the phone's resolvers are left exactly as
they are. Ticking the checkbox reveals the **provider editor**: a preset spinner (cloudflare / google / adguard /
custom) plus a free-text URL field for the custom slot — the same `DohProviders` table the desktop DNS card uses.
This is the Android counterpart of the desktop DNS card's two modes ([client DNS
modes](../features/system-dns/client-dns-modes.md)).

In full-tunnel mode each configured subnet becomes a **disallowed route** on `VpnService.Builder` (at the initial
establish), so traffic to it stays on the phone's physical interface — Android's equivalent of the desktop client's
LAN-bypass routes (`routing.json`). A bad CIDR is logged and skipped per entry instead of failing the tunnel; split
mode ignores the list entirely.

## Logging

Buffer-only by design — no day files, no web API. `AppLog.Debug/Info/Warn/Error` feed a 500-line ring and logcat
(tag `idnet`, priorities `d`/`i`/`w`/`e`, through a Serilog logger with one logcat sink; messages are literal text).
The in-app log panel (`LogActivity`) shows each line with a `D`/`I`/`W`/`E` marker and colour (debug dimmed grey, warn
amber, error red); **copy** still exports the unmarked legacy text. Diagnostics (MeshNode, DNS/DoH, port-forward) are
debug lines. The level comes from `IdNetLogging.DefaultLevel` (`debug` during trial operation) — there is no flag or
env on Android; it only changes with a release. See [file logging](../features/logging/file-logging.md#android-srcidnetclientdroidapplogcs).

## Build & usage

Toolchain, commands and current limits: see [`src/IdNet.Client.Droid/README.md`](../../src/IdNet.Client.Droid/README.md). Setting up an emulator or a real phone for checks and tests (adb, camera-less join, logcat, scenario knobs): [android-test-device.md](../guides/android-test-device.md). The project is intentionally outside `IdNet.slnx` so the Linux build stays SDK-free; Core changes it relies on (`ProtectSocket`, `DeferredTun`, `ForceReconnect`, `TunDnsResponder`) are covered by unit/integration tests in the main suite.

The byte-level contract both sides must honor lives in [PROTOCOL.md](../core/PROTOCOL.md), pinned by golden vectors in `tests/IdNet.Tests/ProtocolVectorsTests.cs`.

