# idnet Android client (`IdNet.Client.Droid`)

.NET for Android app reusing `IdNet.Core` verbatim (protocol, handshake, heartbeat/reconnect all live there).
**Not part of `IdNet.slnx`** — building it needs the Android toolchain; everything else stays SDK-free.

## Prerequisites (one-time) — verified working combo here

1. JDK 17 (`java -version`).
2. Android SDK via cmdline-tools into `$HOME/Android` with **platforms;android-36** + build-tools 36 + platform-tools, licenses accepted. (.NET android workload 36.x only accepts target platforms >= 36 — building against API 35 is not offered.)
3. .NET: `dotnet workload install android`.

## Build & run (verified)

```bash
export ANDROID_HOME=$HOME/Android            # or pass -p:AndroidSdkDirectory=... per command
dotnet build   src/IdNet.Client.Droid -c Release    # compile check
dotnet publish src/IdNet.Client.Droid -c Release    # -> bin/Release/net10.0-android/publish/network.idnet.app-Signed.apk (~17 MB, debug-signed)
adb install -r <the .apk>                    # or: dotnet build ... -t:Run for a connected device/emulator
```

No device yet? Emulator / real-phone setup, camera-less join and on-device diagnostics: `knowledge-base/guides/android-test-device.md`.

## Using it

Primary flow — join a mesh whose server you manage (its web UI mints your device):

1. Make sure **both TCP and UDP** 7443 of the server are reachable from the phone — see knowledge-base/guides/deploy-run.md for the classic "TCP forwarded, UDP isn't" trap.
2. In the server's web UI, **Add device** (name, optional stealth) → a **one-time join link** + **QR code** appear (single-use, 10-minute expiry).
3. On the phone: scan the QR with the camera → the join page opens in the browser → tap **"Open in idnet app"** → the app's `idnet://join` intent filter (`JoinActivity`) fetches the config (burning the link), imports a profile, and you're back on the main screen → **Connect** → accept the system VPN dialog. The app connects with the imported node key, so the server admits it from its `clients.json` record (and "Revoke" later disables exactly this device).
   - Copy-paste instead? **⚙ Profiles → Paste** takes a link or raw config JSON from the clipboard. File fallback: **Profiles → Import** (document picker) for a saved config JSON — old servers / offline.
   - There is no other join flow — a profile without an imported config can't connect.

With full tunnel ticked, the phone's egress IP is the mesh's advertised exit node's; it appears in the directory by its
config name. **⚙ Settings → Local subnets** (comma-separated CIDRs) keeps those networks on the phone's own interface
even in full-tunnel mode — a device setting that applies to every profile, not part of any server config.

## Notes / current limits

- The tunnel connects by literal IPv4 only. A config whose `server` is a hostname is resolved to its first A record **at import time** and the IP is stored (an unresolvable host fails the import with a hint to set the IPv4 in Settings).
- PSK stored as hex text in app-private SharedPreferences — fine for MVP, Keystore-wrapping is a later hardening step.
- Aggressive OEM battery managers may kill the service despite its foreground notification; excluding the app from battery optimization keeps reconnects reliable overnight.
