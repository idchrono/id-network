# idnet Android client (`IdNet.Droid`)

.NET for Android app reusing `IdNet.Core` verbatim (protocol, handshake, heartbeat/reconnect all live there).
**Not part of `IdNet.slnx`** — building it needs the Android toolchain; everything else stays SDK-free.

## Prerequisites (one-time) — verified working combo here

1. JDK 17 (`java -version`).
2. Android SDK via cmdline-tools into `$HOME/Android` with **platforms;android-36** + build-tools 36 + platform-tools, licenses accepted. (.NET android workload 36.x only accepts target platforms >= 36 — building against API 35 is not offered.)
3. .NET: `dotnet workload install android`.

## Build & run (verified)

```bash
export ANDROID_HOME=$HOME/Android            # or pass -p:AndroidSdkDirectory=... per command
dotnet build   src/IdNet.Droid -c Release    # compile check
dotnet publish src/IdNet.Droid -c Release    # -> bin/Release/net10.0-android/publish/network.idnet.app-Signed.apk (~17 MB, debug-signed)
adb install -r <the .apk>                    # or: dotnet build ... -t:Run for a connected device/emulator
```

## Using it

Primary flow — join a mesh whose server you manage (its web UI mints your device):

1. Make sure **both TCP and UDP** 7443 of the server are reachable from the phone — see knowledge-base/deploy-run.md for the classic "TCP forwarded, UDP isn't" trap.
2. In the server's web UI, **Add device** (name, optional DNS/stealth) → get the one-time config (QR / copy / file).
3. On the phone: **Profiles → Import** → pick the config JSON → tap the new profile → **Connect** → accept the system VPN dialog. The app connects with the imported node key, so the server admits it from its `clients.json` record (and "Revoke" later disables exactly this device).

Legacy flow — a shared-PSK default network (no web-UI record): open the app and fill in the server IPv4 + ports + PSK
hex (the `--psk-file` value) yourself; the keypair is generated in the app on first connect.

With full tunnel ticked, the phone's egress IP is the mesh's advertised exit node's; it appears in the directory by its
config name (or hostname for legacy profiles).

## Notes / current limits

- Literal IPv4 server address only (no DNS name resolution yet).
- PSK stored as hex text in app-private SharedPreferences — fine for MVP, Keystore-wrapping is a later hardening step.
- Keys live at `files/key.json` inside the app sandbox (same JSON format as CLI keys; export/import not implemented).
- Aggressive OEM battery managers may kill the service despite its foreground notification; excluding the app from battery optimization keeps reconnects reliable overnight.
