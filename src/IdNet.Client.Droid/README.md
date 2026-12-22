# idnet Android client (`IdNet.Client.Droid`)

.NET for Android app that runs the **same shared stack as the desktop clients**: `IdNet.Client.Core` (Engine + DesktopApp + JSON stores + the endpoint registry) and `IdNet.Core` (protocol, handshake, heartbeat/reconnect), with the same React SPA rendered in a WebView.
**Not part of `IdNet.slnx`** — building it needs the Android toolchain; everything else stays SDK-free. Client.Core multi-targets `net10.0;net10.0-android`; the Kestrel/web-server side is compiled out of the android target.

## No-listener design

The UI arrives through **WebView request interception, not an HTTP server**: the shell loads the embedded SPA bundle under the virtual origin `https://idnet.local/`, and every `/api/*` call dispatches in-process onto the shared API registry from `ShouldInterceptRequest`. There is no socket, no port, no token — inside our own process the origin IS the trust boundary (`adb shell ss -ltn` while running shows no idnet listener). Live events cannot use SSE here (Chromium buffers intercepted response bodies until close), so they ride a JS bridge: `/__idnet/es-open|es-close` control requests + pushed `window.__idnetEsDeliver(...)` frames — see `EventBridge.cs` and `Web/ui/src/transport.ts`. Architecture write-up: `knowledge-base/clients/android-client.md`; device findings: `plans/archive/features/android-web-ui-parity.findings.md` (removed from the tree — see git a120a62).

## Prerequisites (one-time) — verified working combo here

1. JDK 17 (`java -version`).
2. Android SDK via cmdline-tools into `$HOME/Android` with **platforms;android-36** + build-tools 36 + platform-tools, licenses accepted. (.NET android workload 36.x only accepts target platforms >= 36 — building against API 35 is not offered.)
3. .NET: `dotnet workload install android`.

## Build & run (verified)

```bash
export ANDROID_HOME=$HOME/Android            # or pass -p:AndroidSdkDirectory=... per command
dotnet build   src/IdNet.Client.Droid -c Release    # compile check
dotnet publish src/IdNet.Client.Droid -c Release    # -> bin/Release/net10.0-android/publish/network.idnet.app-Signed.apk (DEBUG-signed: local only)
adb install -r <the .apk>                    # or: dotnet build ... -t:Run for a connected device/emulator
```

A local build is signed with this machine's SDK debug key — for your own device only. It cannot update a phone that runs a
release APK (Android refuses a different signing key, and uninstalling deletes the device's profile), nor can a release
update it. Published releases are signed with the persistent release key: `scripts/build.sh --android --sign-android`
with `IDNET_ANDROID_KEYSTORE`, `IDNET_ANDROID_KEY_ALIAS` and `IDNET_ANDROID_KEYSTORE_PASS` set (see `scripts/build.sh --help`),
which also derives the APK's versionCode from the version stamp.

Device soak / stress recipe (crash-signature monitor, text-only evidence): `scripts/android-shell-soak.sh --minutes N` — see its `--help`.

Gotcha: incremental publishes can silently reuse a stale packaged APK after source edits — on "my code never runs", `rm -rf src/IdNet.Client.Droid/{bin,obj}` and re-publish, and md5-check the installed APK before believing anything. For test iterations also prefer `adb uninstall network.idnet.app` over `-r` (stale assemblies survive `-r`).

No device yet? Emulator / real-phone setup, camera-less join and on-device diagnostics: `knowledge-base/guides/android-test-device.md`.

## Using it

The app window is the **shared seven-page SPA** — Connection, DNS, Routing, Firewall, Statistics, Updates, Logs — identical to the desktop web UI (dark mode follows the system). Profiles, settings, rules, stats all persist as JSON in the app-private files dir.

Primary flow — join a mesh whose server you manage (its web UI mints your device):

1. Make sure **both TCP and UDP** 7443 of the server are reachable from the phone — see knowledge-base/guides/deploy-run.md for the classic "TCP forwarded, UDP isn't" trap.
2. In the server's web UI, **Add device** (name only) → a **one-time join link** + **QR code** appear (single-use, 10-minute expiry).
3. On the phone: scan the QR with the camera → the join page opens in the browser → tap **"Open in idnet app"** → the app's `idnet://join` intent filter (`JoinActivity`) fetches the config (burning the link), imports it as the active profile and lands you on the SPA's Connection page with a toast → flip the Connect toggle → accept the system connection-request dialog when asked. The app connects with the imported node key, so the server admits it from its `clients.json` record (and "Revoke" later disables exactly this device).
   - Copy-paste or file instead? The Connection page's import modal takes a link URL or raw config JSON (textarea or `.json` file picker).
   - There is no other join flow — a profile without an imported config can't connect.

Everything else lives where desktops keep it: full-tunnel / mesh-only and the UDP|TCP transport selector on Connection, DNS modes on the DNS page, local subnets on Routing, devices on the Devices page (peer list), live stats and log search on their pages. Android extras: the **Apps card** (per-app allowlist — whose traffic enters the tunnel; applies at the next connect) on Connection, and working **Updates** (pre-downloads the announced APK over the protected socket, verifies its SHA-256, then opens the system installer — Play Protect may block installs of sideloaded builds; the offer survives either way).

## Notes / current limits

- Hostname servers are resolved by the Engine at connect time (like every platform); IPv4 literals always work.
- The device's node key (its private X25519 key) is stored as hex text in app-private `profiles.json` under the files dir, next to the server's public key (`serverPubHex`) — fine for MVP, Keystore-wrapping is a later hardening step.
- LAN-bypass carve-outs (Local subnets) do not take effect on device yet: `VpnService.Builder.ExcludeRoute` compiles but its Java counterpart is missing from the runtime binding, so each entry throws and is skipped with a warn line (pre-existing gap, see knowledge-base/clients/android-client.md#known-issues--platform-limitations).
- Aggressive OEM battery managers may kill the service despite its foreground notification; excluding the app from battery optimization keeps reconnects reliable overnight.
