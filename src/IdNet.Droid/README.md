# idnet Android client (`IdNet.Droid`)

.NET for Android app reusing `IdNet.Core` verbatim (protocol, handshake, heartbeat/reconnect all live there).
**Not part of `IdNet.slnx`** — building it needs the Android toolchain; everything else stays SDK-free.

## Prerequisites (one-time)

1. JDK 17+ on PATH (`java -version`).
2. Android SDK: Platform-Tools + **Platform 35** + Build-Tools (Android Studio's SDK Manager, or `sdkmanager`), with `ANDROID_HOME` set and licenses accepted.
3. .NET workload: `dotnet workload install android`.

## Build & run

```bash
# debug APK -> bin/Release/net10.0-android/publish/*.apk
dotnet build src/IdNet.Droid -c Release          # compile check (no device needed)
dotnet publish src/IdNet.Droid -c Release        # signed-debug APK
adb install -r <the .apk>                        # or: dotnet build ... -t:Run for a connected device/emulator
```

If the workload complains about SDK/JDK paths, pass `-p:AndroidSdkDirectory=... -p:JavaSdkDirectory=...`.

## Using it

1. Run `idnet serve --exit-node` (or any mesh with an advertised gateway) and make sure **both TCP and UDP** 7443 are reachable — see knowledge-base/deploy-run.md for the classic "TCP forwarded, UDP isn't" trap.
2. Open the app: server IPv4 + ports, PSK hex (same value as `--psk-file` contents), tick full tunnel if wanted → Connect → accept the system VPN dialog.
3. The phone appears in the mesh directory by hostname; with full tunnel its egress IP is the exit node's.

## Notes / current limits

- Literal IPv4 server address only (no DNS name resolution yet).
- PSK stored as hex text in app-private SharedPreferences — fine for MVP, Keystore-wrapping is a later hardening step.
- Keys live at `files/key.json` inside the app sandbox (same JSON format as CLI keys; export/import not implemented).
- Aggressive OEM battery managers may kill the service despite its foreground notification; excluding the app from battery optimization keeps reconnects reliable overnight.
