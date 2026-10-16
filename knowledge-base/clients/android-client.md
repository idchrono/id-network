---
type: Component
title: Android client (IdNet.Client.Droid)
description: .NET for Android client reusing IdNet.Core with platform-specific TUN, server-controlled DNS via in-place VpnService rebuilds, exit-node selection, a UDP/TCP data-plane transport switch, a DNS-steering switch ("DNS through the exit node"), and the one-time join-link flow.
tags: [android, client]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-10-16T12:00:00Z }
sources:
  - id: system-dns-plan
    resource: plans/features/client-dns-system-mode.md
    title: Feature plan (DNS mode system — the "DNS through the exit node" checkbox, MeshNode.Options.SteerDns)
  - id: settings
    resource: src/IdNet.Client.Droid/ProfileStore.cs
    title: ConnectionSettings (FullTunnel, AllowedApps, PreferredExitNodeId, Transport, DnsMode)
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
  message, so the server pushes this client a per-client `DnsPolicy` pointing at the chosen gateway's overlay IP.
  The phone resolver follows it through the existing in-place VPN rebuild on `DnsPolicyChanged`.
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

## DNS (plan server-controlled-dns)

The app has **no resolver settings** — the server is the mesh's DNS authority (the one DNS switch, "DNS through the
exit node", only turns the full tunnel's :53 steering off — see [Connection settings](#connection-settings-global-not-per-profile)). `MeshNode` receives the endpoint
(gateway overlay IP + port) in `Registered` (and as a `DnsPolicy` frame on change), and the service reads
`node.Dns` **after registration, before `Establish()`** — no race: the endpoint is already in hand when the VPN
is configured:

- **Endpoint delivered** → `Builder.AddDnsServer(<ip>)`: the phone's resolver points at the gateway. Its overlay IP
  is covered by the `100.64.0.0/16` route; a non-overlay endpoint gets a `/32` route in split mode. The mesh zone
  *and* upstream forwarding (DoH on the server) are then answered through the tunnel.
- **No endpoint** (server without DNS, or no gateway registered) → no `AddDnsServer` at all: the phone keeps its
  normal DNS, as with an empty profile.

**Port caveat.** Android's `AddDnsServer` only takes an address — the platform resolver queries **UDP/53** on it.
So the server's DNS port should be 53 for full-tunnel phones (it is the default; it needs root on the server). A
non-53 port is still delivered and logged, but names will not resolve on the device.

**Hot changes.** An Android VPN's DNS is fixed at `Establish()` time, so on `DnsPolicyChanged` the service
**rebuilds the VPN interface in place** (`RebuildTunnelForDnsAsync`: re-`Establish()` with the new or cleared
`AddDnsServer`, same address and routes) — serialized by a gate (a rebuild already running is skipped) and logged.

## Configuration storage (`ProfileStore`)

Multiple named profiles live as one JSON array in SharedPreferences; a spinner switches between them, New/Import/Edit/Delete manage the list, and the active index persists so an always-on restart reopens on the same profile. A config saved by a pre-profiles build (flat `host`/`tcp`/... keys) is imported once under its host name. The UI wraps everything in a ScrollView with `AdjustResize`; without it the soft keyboard pushes fields off-screen.
- Network handover: a `ConnectivityManager` default-network callback invokes `MeshNode.ForceReconnect()` — closes the control socket so Core's supervisor reconnects on the new network immediately instead of waiting out its 60 s dead-link deadline. Teardown cancels the node's CTS (server observes PeerLeft) and disposes through DeferredTun ownership.

## Joining a mesh (the one-time join link — the primary flow)

1. On the server's web UI, **Add device** (name, optional stealth) → a **one-time join link**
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
The main screen shows a **Full tunnel** checkbox, a **DNS through the exit node** checkbox, a **TCP transport** checkbox under them, an **Apps** label/button that opens the app picker, and (while connected)
the **Exit node** spinner; the ⚙ Settings screen (`ProfileSettingsActivity`) carries the profile list plus a **Local subnets** field — comma-separated CIDRs saved with one button. All of it applies to whichever profile is currently selected. `ProfileEditActivity` no longer carries these
fields — it edits only connection identity (name, host, ports, stealth).
The `ProfileStore` persists the settings as one JSON blob (`connection_settings_json`) in SharedPreferences alongside the active profile index, so they survive restarts independently of any single profile; a saved value without the newer key deserializes to its default.

**TCP transport** (plan tcp-data-transport) — `ConnectionSettings.Transport` (`"udp"` default, `"tcp"`; a missing key, null or any other value reads as udp through the `[JsonIgnore] EffectiveTransport` property, normalized locally because Droid only references `IdNet.Core`). Ticking the checkbox ("TCP transport (relay all traffic over TCP; for networks where UDP is lossy or blocked)") saves immediately and applies at the **next connect**: `MainActivity.Connect` puts `EffectiveTransport` into `ConnectionConfig.Transport`, `IdNetVpnService` passes it as `MeshNode.Options.Transport` (reconnects reuse the same config), and the connect log line shows `transport=tcp|udp`. In tcp mode the phone sends no UDP at all — every frame rides one protected TCP data-link to the server (relay-only); a server without data-link support leaves it on UDP with the diag line `transport: server has no tcp data-link — using udp` in the app log. Mechanics: [node-agent.md](../core/node-agent.md#data-plane-transport-udp--tcp-data-link).

**DNS through the exit node** (plan [client-dns-system-mode](../../plans/features/client-dns-system-mode.md)) — `ConnectionSettings.DnsMode` (`"gateway"` default, `"system"`; a missing key, null or any other value reads as gateway through the `[JsonIgnore] SteerDns` property — false only for `"system"`). The checkbox ("DNS through the exit node (off = phone's own resolvers, not forwarded)") is checked by default (= the pre-feature behavior), saves immediately and applies at the **next connect**: `MainActivity.Connect` puts `SteerDns` into `ConnectionConfig.SteerDns`, `IdNetVpnService` passes it as `MeshNode.Options.SteerDns`. Unchecked, the full tunnel's :53 queries are no longer rewritten to the Dns-capable exit node — they ride the tunnel as ordinary packets to the phone's resolvers as addressed (`DnsSteered` stays 0) and the app log says `dns: system — lookups use the phone's resolvers as-is (not steered)`. The phone never had idnet-set resolvers to undo; this is the Android counterpart of the desktop `system` DNS mode ([client DNS modes](../features/system-dns/client-dns-modes.md)). Split mode is unaffected (no steering there anyway).

In full-tunnel mode each configured subnet becomes a **disallowed route** on `VpnService.Builder` (both the initial establish and the DNS-policy rebuild), so traffic to it stays on the phone's physical interface — Android's equivalent of the desktop client's LAN-bypass routes (`routing.json`). A bad CIDR is logged and skipped per entry instead of failing the tunnel; split mode ignores the list entirely.

## Build & usage

Toolchain, commands and current limits: see [`src/IdNet.Client.Droid/README.md`](../../src/IdNet.Client.Droid/README.md). The project is intentionally outside `IdNet.slnx` so the Linux build stays SDK-free; Core changes it relies on (`ProtectSocket`, `DeferredTun`, `ForceReconnect`, `MeshNode.Dns`/`DnsPolicyChanged`) are covered by unit/integration tests in the main suite.

The byte-level contract both sides must honor lives in [PROTOCOL.md](../core/PROTOCOL.md), pinned by golden vectors in `tests/IdNet.Tests/ProtocolVectorsTests.cs`.

