---
type: Component
title: Android client (IdNet.Droid)
description: .NET for Android client reusing IdNet.Core with platform-specific TUN, DNS-over-HTTPS, and join-link flow.
tags: [android, client]
status: stable
generated: { by: agent/qwen3.8, at: 2026-09-22T00:00:00Z }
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
- **DNS**: without DoH, the profile's resolvers are declared with `Builder.AddDnsServer(...)` (full tunnel must, or name resolution leaks/dies once the default route is captured; MVP hardcodes 1.1.1.1). Split mode additionally declares a `/32` route per non-overlay resolver so its queries can ride the tunnel to the exit node.

## DNS-over-HTTPS (plan dns-over-https)

The profile's DoH checkbox (endpoint preset or custom + `direct`/`tunnel` route) makes the phone's DNS the tunnel's
business: `Builder.AddDnsServer("127.0.0.1")` (plus a `127.0.0.1/32` route in split mode — without the declared route
the queries never reach the tunnel) points the system resolver at the service, which answers it from the tunnel fd.
`AndroidTun` gets a `consume` callback: every incoming packet first goes to **`TunDnsResponder.Consume`** (Core) —
true means "that was the phone's DNS (IPv4 UDP → 127.0.0.1:53), the reply is on its way", false means ordinary mesh
traffic. The reply is built as a real IP packet (`TunIp` codec: IPv4 + UDP with computed checksums — the kernel
validates them on delivery) and written back to the same fd.

Resolution order per query (answered off the reader thread so a slow provider never stalls the tunnel):

1. `<device>.<network>.idnet` — from the live mesh peers via `MeshDeviceDirectory` (NXDOMAIN / NODATA / A, short TTL).
2. **The DoH provider's own host** — from a pinned cache (below), never through DoH.
3. Foreign names — over `DohClient` (RFC 8484), falling back to plain UDP against the profile's resolvers, then SERVFAIL.

**Recursion guard.** With the system resolver at 127.0.0.1 (full tunnel), the provider's hostname would resolve
*through this very responder* and recurse into the DoH request it serves. So the service pre-resolves the provider
host over the ordinary network **before** `Establish()` (overlapping the registration round-trip, 5 s cap) and pins
the result into the responder, which answers that host from the cache. A failed pre-resolve degrades DoH loudly
(provider host → SERVFAIL, so the DoH attempt fails fast) instead of storming. In split mode the app's own sockets
aren't captured, so the provider resolves through the normal network and no recursion is possible at all.

**Route semantics.** `direct` = the provider egress bypasses the tunnel — `DohClient`'s `protectSocket` seam calls
`VpnService.Protect` on Direct-route sockets before they connect (the same seam as `Options.ProtectSocket`).
`tunnel` = the egress rides the tunnel to the exit node — only meaningful in full-tunnel mode; in split mode the
app's sockets are already direct and the app logs that the route is direct in practice. DoH is N/A in proxy mode
(no VPN, nothing to intercept) — the UI keeps the fields, Connect just passes `Doh: null` and logs it.

The UI lives in `ProfileEditActivity` (provider preset spinner + endpoint + route spinner, enabled-gated, validated
as an absolute http(s) URL) and is validated again at Connect in `MainActivity` (refused loudly, like the other
fields). Profile fields: `DohEnabled` / `DohUrl` / `DohRoute`.

## Configuration storage (`ProfileStore`)

Multiple named profiles live as one JSON array in SharedPreferences; a spinner switches between them, New/Import/Edit/Delete manage the list, and the active index persists so an always-on restart reopens on the same profile. A config saved by a pre-profiles build (flat `host`/`tcp`/... keys) is imported once under its host name. The UI wraps everything in a ScrollView with `AdjustResize`; without it the soft keyboard pushes fields off-screen.
- Network handover: a `ConnectivityManager` default-network callback invokes `MeshNode.ForceReconnect()` — closes the control socket so Core's supervisor reconnects on the new network immediately instead of waiting out its 60 s dead-link deadline. Teardown cancels the node's CTS (server observes PeerLeft) and disposes through DeferredTun ownership.

## Joining a mesh (the one-time join link — the primary flow)

1. On the server's web UI, **Add device** (name, optional DNS/stealth) → a **one-time join link**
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

Toolchain, commands and current limits: see [`src/IdNet.Droid/README.md`](../src/IdNet.Droid/README.md). The project is intentionally outside `IdNet.slnx` so the Linux build stays SDK-free; Core changes it relies on (`ProtectSocket`, `DeferredTun`, `ForceReconnect`, `TunDnsResponder`/`TunIp`, `DohClient`, `MeshDeviceDirectory`) are covered by unit/integration tests in the main suite (`TunDnsResponderTests`, `DohClientTests`).

The byte-level contract both sides must honor lives in [PROTOCOL.md](./PROTOCOL.md), pinned by golden vectors in `tests/IdNet.Tests/ProtocolVectorsTests.cs`.

