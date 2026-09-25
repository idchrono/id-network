---
type: Component
title: Android client (IdNet.Droid)
description: .NET for Android client reusing IdNet.Core with platform-specific TUN, DNS-over-HTTPS, and join-link flow.
tags: [android, client]
status: stable
generated: { by: agent/qwen3.8, at: 2026-09-25T12:17:53Z }
---

# Android client (IdNet.Droid) — architecture

.NET for Android (`net10.0-android`, built against API 36 — the minimum the .NET android workload accepts; runs on Android 8+, including 15) app that reuses `IdNet.Core` unchanged: the same control-plane JSON framing, UDP wire protocol, handshake, heartbeat supervisor and full-tunnel routing logic run inside the phone process. Only platform plumbing is new — three pieces plus a plain code-built UI (`MainActivity`).

## The two seams into Core

- **`ITun` → `AndroidTun`**: Android hands out an already-configured tunnel fd from `VpnService.Builder.Establish()` (no `/dev/net/tun`, no root). Reads block for packets apps send; writes deliver decrypted mesh frames into the stack.
- **`Options.ProtectSocket`** (`Func<Socket,bool>?`): called on both sockets — UDP data plane at construction, TCP control before connect. Android passes `VpnService.Protect((int)socket.Handle)` so idnet's own traffic bypasses its tunnel (loop avoidance). On Linux the hook stays null and SO_MARK policy routing does the job instead; Core guards that path with `OperatingSystem.IsLinux()`.

## Chicken-and-egg: IP before establish, establish needs IP

`Builder.AddAddress()` requires the overlay IP, but MeshNode only receives it after registering — which wants a TUN. **`DeferredTun`** (Core) closes the loop: registration runs against it while writes buffer (bounded, drop-oldest); once `OverlayIp` arrives the service configures routes (`100.64.0.0/16`, plus default when full-tunneling), calls `Establish()`, and `Attach(AndroidTun)` flushes everything in order.

## Service lifecycle (`IdNetVpnService`)

- Started foreground with type **specialUse** (subtype "vpn" property) — mandatory FGS typing on Android 14+; ongoing notification, tap returns to MainActivity.
- Manifest: service exported under `BIND_VPN_SERVICE` + intent filter `android.net.VpnService`, which also surfaces it in the system's *Always-on VPN* picker; settings persist in SharedPreferences so unattended restarts work.
- Consent flow: first launch goes through `VpnService.Prepare()` → system dialog (`OnActivityResult`) before `StartForegroundService`.

## Chain connection (2 hops)

A `ChainProfile` (a name + exactly 2 existing profile ids, persisted by `ProfileStore` alongside the profiles,
active-chain index included) connects the phone through two servers. Android allows only **one** `VpnService`
tunnel, so `ConnectChainAsync` runs hop 0 the normal way (real `VpnService` fd via the DeferredTun flow) and hop 1
over a **`LoopbackTun` pair**: a drain task forwards `tunB`'s packets and hop 1's `MeshNode` gets
`ProtectSocket: _ => true` (no-op — its traffic is captured by hop 0's VPN and enters hop 0's mesh), so all app
traffic exits through the second server. Details:

- Hop 1 registers after hop 0 has its overlay IP; the phone's resolver is pointed at **hop 1's mesh DNS**
  (falling back to hop 0's) via `Builder.AddDnsServer`, plus a `/32` route for it in split mode. That endpoint is
  also registered on hop 0's `MeshNode` (`AddDnsServers`, a74e6df) — otherwise hop 0 would drop the phone's DNS
  packets for it as unroutable — and hop 0's `DnsPolicyChanged` is subscribed so a policy change rebuilds the VPN
  and re-propagates it.
- Full-tunnel and the apps allowlist come from the **global connection settings** (see below) — the chain's
  `Builder` applies `hop1.FullTunnel` for the default route and `hop0.AllowedApps` for `AddAllowedApplication`.
- Teardown is cascading and idempotent (hop 1 first, then hop 0); a default-network change force-reconnects the
  chain exactly like a single connection (`ForceReconnect`); any hop failure tears the whole chain down.
- UI: `ProfileSettingsActivity` has **New Chain / Edit Chain** (name + hop pickers dialog) and Delete;
  `MainActivity`'s spinner lists profiles and chains together (`⛓ Name` prefix) and the summary line shows
  `chain: {hop0} → {hop1}`. Notifications: "idnet chain: connecting hop 1/2…" / "hop 2/2" / "connected — {ip1}".
- There is **no MTU adjustment** for the inner hop (no `Builder.SetMtu` call) — the nesting overhead is absorbed
  by the default MTUs.

**Proxy mode is gone** — the no-VPN `IdNetProxyService` (LoopbackTun + `DrainTunAsync`, no VPN icon) was deleted
with this work: `ProxyMode` is no longer a field of `Profile` or `ConnectionConfig` and there is no proxy UI;
only split (apps allowlist) and full tunnel remain.

## In-session auto-reconnect

The tunnel can die while the service runs — most commonly when Android tears the VPN down itself (Wi-Fi↔LTE handover, airplane mode): `AndroidTun`'s read loop hits EOF and exits with no observer, leaving a node "running" on a dead fd. An overlay-IP reassignment after a server restart breaks it too: the VpnService address is fixed at `Establish()` time, so the phone keeps holding a stale one. `IdNetVpnService` now supervises both (single and chain):

- **Pump-death detection** — Core exposes its TUN pump task as `MeshNode.TunPump`; right after connect,
  `WatchForTunnelDeath` arms on it (chain: either hop) and fires when the task exits without cancellation.
- **IP-reassignment watch** — a 5 s poll compares each live node's `OverlayIp` against the address baked into the
  VpnService at Establish time; a mismatch tears down and re-establishes (the only way to change an Android VPN's
  address in place).
- **Re-establishment loop** (`ReestablishLoopAsync`, its own CTS) — teardown + full reconnect with the same
  `_activeCfg`/`_activeChainCfg`: up to `MeshNode.MaxReconnectAttempts` (10) attempts at `MeshNode.ReconnectBackoff`
  backoff (1 s → 30 s capped, ≈3 minutes). The notification shows "reconnecting…" then the usual connected line; on
  exhaustion — state down + "idnet: reconnect failed after 10 attempts — press Connect". Loop-initiated failures do
  not post user-facing "failed" notifications.
- **Counter resets** — when a session reaches Connected, and while the loop is armed also when a new default network
  becomes available (`NetworkCallback.OnAvailable` resets it and pokes the loop) — so outages longer than the ≈3-minute
  budget can still recover. A first-time connect failure never arms the loop (in-session scope only).
- **User intent wins** — Stop/Disconnect cancels the loop immediately; a new Connect supersedes it (the "connection
  already active — restarting" path); `OnDestroy` also cancels.

Control-link flaps are unchanged: Core's supervisor reconnects those (unbounded), and network handover still calls
`ForceReconnect()` as before.

## DNS (plan server-controlled-dns)

The app has **no DNS settings** — the server is the mesh's DNS authority. `MeshNode` receives the endpoint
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

Full-tunnel mode and per-app selection are **global connection settings** on `MainActivity`, not per-profile fields.
The main screen shows a **Full tunnel** checkbox and an **Apps** label/button that opens the app picker; both apply to
whichever profile **or chain** is currently selected. `ProfileEditActivity` no longer carries these fields — it edits only
connection identity (name, host, ports, stealth). `ProfileSettingsActivity` handles chain editing for the
chain-connection feature. The `ProfileStore` persists `fullTunnel` and `selectedApps` as top-level keys in
SharedPreferences alongside the active profile index, so they survive restarts independently of any single profile.

## Build & usage

Toolchain, commands and current limits: see [`src/IdNet.Droid/README.md`](../src/IdNet.Droid/README.md). The project is intentionally outside `IdNet.slnx` so the Linux build stays SDK-free; Core changes it relies on (`ProtectSocket`, `DeferredTun`, `ForceReconnect`, `MeshNode.Dns`/`DnsPolicyChanged`) are covered by unit/integration tests in the main suite.

The byte-level contract both sides must honor lives in [PROTOCOL.md](./PROTOCOL.md), pinned by golden vectors in `tests/IdNet.Tests/ProtocolVectorsTests.cs`.

