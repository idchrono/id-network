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

1. Run `idnet serve --exit-node` (or any mesh with an advertised gateway) and make sure **both TCP and UDP** 7443 are reachable — see knowledge-base/deploy-run.md for the classic "TCP forwarded, UDP isn't" trap.
2. Open the app: server IPv4 + ports, PSK hex (same value as `--psk-file` contents), tick full tunnel if wanted → Connect → accept the system VPN dialog.
3. The phone appears in the mesh directory by hostname; with full tunnel its egress IP is the exit node's.

## Notes / current limits

- Literal IPv4 server address only (no DNS name resolution yet).
- PSK stored as hex text in app-private SharedPreferences — fine for MVP, Keystore-wrapping is a later hardening step.
- Keys live at `files/key.json` inside the app sandbox (same JSON format as CLI keys; export/import not implemented).
- Aggressive OEM battery managers may kill the service despite its foreground notification; excluding the app from battery optimization keeps reconnects reliable overnight.
