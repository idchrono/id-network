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
- **DNS**: full tunnel must call `Builder.AddDnsServer(...)` or name resolution leaks/dies once the default route is captured (MVP hardcodes 1.1.1.1).

## Configuration storage (`ProfileStore`)

Multiple named profiles live as one JSON array in SharedPreferences; a spinner switches between them, New/Import/Edit/Delete manage the list, and the active index persists so an always-on restart reopens on the same profile. A config saved by a pre-profiles build (flat `host`/`tcp`/... keys) is imported once under its host name. The UI wraps everything in a ScrollView with `AdjustResize`; without it the soft keyboard pushes fields off-screen.
- Network handover: a `ConnectivityManager` default-network callback invokes `MeshNode.ForceReconnect()` — closes the control socket so Core's supervisor reconnects on the new network immediately instead of waiting out its 60 s dead-link deadline. Teardown cancels the node's CTS (server observes PeerLeft) and disposes through DeferredTun ownership.

## Joining a mesh (web-UI config import — the primary flow)

1. On the server's web UI, **Add device** (name, optional DNS/stealth) → the one-time config is shown with a **QR code** (or copy / file download).
2. In the app, open **Profiles → Import** and point the system document picker at the config JSON file (transferred however you like — file share, email, download). The app parses it (`ClientConfig.Parse`) and creates a profile carrying `Host`/ports/PSK/stealth/DNS **plus the per-client identity** `NodeKeyHex`/`ClientId`/`Network`/`DeviceName` (empty in legacy configs).
3. Tap the profile to make it active, then **Connect** → accept the system VPN dialog. The app connects with the imported node key, so the server admits it from its `clients.json` record (and "Revoke" later disables exactly this device).

The imported profile's node key is **not editable** in the profile editor (it is the per-client identity the server minted); the PSK field is shown as "from imported config". Legacy profiles (manual `Host` + `PSK` + a locally generated key) still work against the default network — the keypair is generated in the app on first connect if none exists.

## Build & usage

Toolchain, commands and current limits: see [`src/IdNet.Droid/README.md`](../src/IdNet.Droid/README.md). The project is intentionally outside `IdNet.slnx` so the Linux build stays SDK-free; Core changes it relies on (`ProtectSocket`, `DeferredTun`, `ForceReconnect`) are covered by integration tests in the main suite.

The byte-level contract both sides must honor lives in [PROTOCOL.md](./PROTOCOL.md), pinned by golden vectors in `tests/IdNet.Tests/ProtocolVectorsTests.cs`.

