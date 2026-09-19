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
2. In the app, open **Profiles → Import** and point the system document picker at the config JSON file (transferred however you like — file share, email, download). The app parses it (`ClientConfig.Parse`) and creates a profile carrying `Host`/ports/PSK/stealth/DNS **plus the per-client identity** `NodeKeyHex`/`ClientId`/`Network`/`DeviceName`.
3. Tap the profile to make it active, then **Connect** → accept the system VPN dialog. The app connects with the imported node key, so the server admits it from its `clients.json` record (and "Revoke" later disables exactly this device).

The imported profile's node key is **not editable** in the profile editor (it is the per-client identity the server minted); the PSK field is shown as "from imported config". There is no other join flow: a profile without an imported config (no node key / network) cannot connect — Connect refuses it with a hint to import a fresh config. (The removed legacy form — manual `Host` + `PSK` + a locally generated keypair — is no longer accepted by the server.)

## In-band self-update (plan SELF-UPDATE)

The server can push a newer APK to a connected phone without any extra port: the admin uploads the build to the
server's web UI (client updates section), and every phone that reports `platform: android` in `register` and a
`clientVersion` older than the uploaded build gets a `latestUpdate` offer in its `registered` reply. Tapping **Update**
in the app sends `upd-req` down the already-authenticated control channel and receives the APK as `upd-data` chunks
(128 KiB each, base64, under the 1 MiB frame cap) until `upd-end`; the app verifies `size` + `sha256` over the
reassembled bytes before trusting anything (a failed download deletes the partial file).

- The APK lands in the app's external files dir (`idnet-update.apk`); a verified file stays on disk after a disconnect
  and can be installed offline.
- **Install** hands the file to the system package installer as a `content://` URI via `IdnetUpdateProvider` — a
  minimal in-house `ContentProvider` (the project stays AndroidX-free) that serves exactly that one file. `file://`
  URIs are rejected by Android 7+, and the installer needs a URI with granted read permission.
- The manifest carries `REQUEST_INSTALL_PACKAGES`; on Android 11+ the package installer shows its own
  "install apps from this source" consent screen when the per-app permission is missing (the .NET binding does not
  expose `Settings.CanInstallPackages`, and no AndroidX is added for it).
- **Signature check still applies**: an update only installs if it is signed with the SAME key as the installed APK —
  a differently-signed build fails with `INSTALL_FAILED_UPDATE_INCOMPATIBLE` (uninstall + install needed instead).
- The offer is re-sent on every (re)registration until the client catches up; the app re-checks
  `AppVersion.Compare(offer, current) > 0` locally, so dev builds (`"dev"` sorts above any numeric stamp) never
  auto-suggest an update, and a mis-stamped older upload can't trigger one.

## Build & usage

Toolchain, commands and current limits: see [`src/IdNet.Droid/README.md`](../src/IdNet.Droid/README.md). The project is intentionally outside `IdNet.slnx` so the Linux build stays SDK-free; Core changes it relies on (`ProtectSocket`, `DeferredTun`, `ForceReconnect`) are covered by integration tests in the main suite.

The byte-level contract both sides must honor lives in [PROTOCOL.md](./PROTOCOL.md), pinned by golden vectors in `tests/IdNet.Tests/ProtocolVectorsTests.cs`.

