---
type: Usage
title: Android test device — emulator or real phone
description: Set up an Android emulator (AVD) or connect a real phone over USB / wireless adb, build and install the idnet APK, join it to a test mesh without a camera, and verify/diagnose the tunnel from the command line.
tags: [android, testing, guide, adb, emulator]
status: stable
generated: { by: agent/claude-opus-5-5, at: 2026-12-22T15:00:00+05:00 }
sources:
  - id: spec-405
    resource: https://github.com/idchrono/id-network/issues/405
    title: 'Release APKs are signed with one persistent release key; a local build is debug-signed, so the two refuse to update each other'
  - id: spec-388
    resource: https://github.com/idchrono/id-network/issues/388
    title: 'Rename the Android APK artifact to idnet-client-android.apk — the build + adb install lines and the build.sh source title carry the new name'
  - id: spec-334
    resource: https://github.com/idchrono/id-network/issues/334
    title: 'Server: restore the always-on embedded exit node — the egress check may now advertise the server''s built-in exit once approved'
  - id: spec-189
    resource: https://github.com/idchrono/id-network/issues/189
    title: "Strip the built-in internet exit: the server's embedded mesh node loses the gateway role (device exit-node → server)"
  - id: plan-jni-sigabrt
    resource: https://github.com/idchrono/id-network/issues/2
    title: 'Android: JNI SIGABRT in WebView request interceptor — this guide carries its regression stress recipe'
  - id: shell-soak-script
    resource: scripts/android-shell-soak.sh
    title: On-device crash-soak harness for network.idnet.app (churn families + detector + pid-death tracking)
  - id: plan-join-link-origin
    resource: https://github.com/idchrono/id-network/issues/13
    title: 'Server web: build the join-link URL from the request origin so it works behind Nginx Proxy Manager'
  - id: droid-readme
    resource: src/IdNet.Client.Droid/README.md
    title: Android toolchain + build commands (verified combo)
  - id: build-sh
    resource: scripts/build.sh
    title: APK publish step (--android, SDK discovery, artifacts/idnet-client-android.apk)
  - id: join
    resource: src/IdNet.Client.Droid/JoinActivity.cs
    title: idnet://join?url=… deep-link target (also accepts a raw http(s) config url)
  - id: applog
    resource: src/IdNet.Client.Droid/AppLog.cs
    title: App log mirrored to logcat under tag "idnet"
  - id: join-endpoints
    resource: src/IdNet.Server/Web/ClientsEndpoints.cs
    title: /join/{token} page + /join/{token}/config redemption (served by the admin web UI, loopback-bound by default)
---

# Android test device — emulator or real phone

Everything needed to get **one Android device you can drive from a terminal** for checking and testing the Android
client ([android-client.md](../clients/android-client.md)): either an emulator (fast, scriptable, disposable) or a
real phone (the only way to test real Wi-Fi↔LTE handover, OEM battery killers and real radio loss). Both end in the
same state — `adb devices` lists the device, the APK is installed, the device holds a profile of your test mesh.

| | Emulator (AVD) | Real phone |
|---|---|---|
| Setup cost | SDK + system image (~2 GB), hardware acceleration | Developer options + USB driver (Windows) |
| Network | NAT behind the host (`10.0.2.2` = host loopback) | Its own Wi-Fi/LTE — the real thing |
| Good for | UI flows, join/import, connect/disconnect, DNS modes, regressions, CI-like loops | Handover, battery/Doze, OEM quirks, UDP loss on real networks |
| Known quirk | Some API 35/36 images race netd on a fresh tunnel interface — the "dead-on-arrival" path in [android-client.md](../clients/android-client.md#in-session-auto-reconnect) was found exactly here | OEMs (Xiaomi, Huawei, Samsung) add extra install/debug toggles and kill background services |

## 1. Toolchain (once per dev machine)

The same toolchain builds the APK and provides `adb`/`emulator`. Versions that are verified to work are pinned in
[`src/IdNet.Client.Droid/README.md`](../../src/IdNet.Client.Droid/README.md):

1. **JDK 17** — `java -version`.
2. **Android SDK** — either Android Studio (SDK Manager) or the bare *cmdline-tools*. Install:
   `platform-tools`, `platforms;android-36`, `build-tools;36.0.0`, and — for the emulator only — `emulator` plus one
   system image (section 2). Accept licenses.
3. **.NET android workload** — `dotnet workload install android` (it only accepts target platforms ≥ 36, hence API 36
   above; the app itself runs on Android 8+).
4. Point everything at the SDK and put the tools on `PATH`:

```bash
# Linux / macOS
export ANDROID_HOME=$HOME/Android                      # wherever the SDK lives (build.sh also probes $HOME/Android/Sdk)
export PATH=$ANDROID_HOME/platform-tools:$ANDROID_HOME/emulator:$ANDROID_HOME/cmdline-tools/latest/bin:$PATH
sdkmanager --licenses
sdkmanager "platform-tools" "platforms;android-36" "build-tools;36.0.0"
```

```powershell
# Windows (Android Studio's default SDK location)
$env:ANDROID_HOME = "$env:LOCALAPPDATA\Android\Sdk"
$env:PATH = "$env:ANDROID_HOME\platform-tools;$env:ANDROID_HOME\emulator;$env:ANDROID_HOME\cmdline-tools\latest\bin;$env:PATH"
sdkmanager --licenses
sdkmanager "platform-tools" "platforms;android-36" "build-tools;36.0.0"
```

Check: `adb version`, `dotnet workload list` shows `android`.

## 2. Option A — emulator

### Hardware acceleration (mandatory in practice)

- **Windows**: enable the *Windows Hypervisor Platform* feature (works alongside Hyper-V/WSL2/Docker):
  `Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform` (elevated), reboot.
  Check with `emulator -accel-check`.
- **Linux**: KVM — `/dev/kvm` must exist and your user must be in the `kvm` group (`sudo usermod -aG kvm $USER`,
  re-login). `emulator -accel-check` should print `KVM ... is installed and usable`.
- **macOS (Apple Silicon)**: use an `arm64-v8a` image instead of `x86_64`; acceleration is built in.

### Create and start the AVD

Use a **`google_apis`** image (not `google_apis_playstore`): it allows `adb root`, which makes `ip`, `tcpdump`-style
debugging and file pulls painless. API 35 (Android 15) is the platform the client is primarily tested on.

```bash
sdkmanager "emulator" "system-images;android-35;google_apis;x86_64"
avdmanager create avd -n idnet-35 -k "system-images;android-35;google_apis;x86_64" -d pixel_7
emulator -avd idnet-35 -no-snapshot-load                 # with a window
# headless (servers / CI-like runs):
emulator -avd idnet-35 -no-window -no-audio -no-boot-anim -gpu swiftshader_indirect -no-snapshot &
adb wait-for-device
adb shell 'while [ "$(getprop sys.boot_completed)" != "1" ]; do sleep 1; done'
```

`-no-snapshot-load` (cold boot) is worth it when chasing tunnel bugs — a restored snapshot carries over a stale
tunnel/netd state. `adb emu kill` stops a headless emulator.

### Emulator networking — what to know

- The emulator sits behind its own NAT. Outbound TCP **and UDP** to the internet work, so a VPS-hosted server is
  reachable as-is.
- **`10.0.2.2` is the host's `127.0.0.1`.** Anything listening on the host's loopback — including the server admin
  UI forwarded with `ssh -L 8787:127.0.0.1:8787 vps` — is reachable from the emulator at `http://10.0.2.2:8787`.
- The emulator's own clipboard is synced with the host's, which makes the SPA import modal (Connection page →
  import) a one-step paste of the config URL or raw JSON.
- `VpnService` works normally on the emulator (system consent dialog, foreground notification, Always-on VPN picker).

## 3. Option B — real phone

### Enable debugging on the phone

1. **Settings → About phone → tap "Build number" 7 times** → Developer options appear (Settings → System →
   Developer options on stock Android).
2. Turn on **USB debugging**.
3. OEM extras: Xiaomi/HyperOS also needs **"Install via USB"** and **"USB debugging (Security settings)"** (requires a
   SIM + Mi account); Huawei — "Allow ADB debugging in charge only mode"; Samsung — none usually, but switch the USB
   mode to *File transfer* if the device doesn't show up.
4. For long tunnel tests: **Settings → Apps → idnet → Battery → Unrestricted** (see the OEM-killer note in the
   [Droid README](../../src/IdNet.Client.Droid/README.md#notes--current-limits)).

### Connect over USB

- **Windows**: Pixel/Nexus need the *Google USB Driver* (`sdkmanager "extras;google;usb_driver"`, then update the
  driver in Device Manager from `%ANDROID_HOME%\extras\google\usb_driver`); other brands ship their own OEM driver
  (Samsung, Xiaomi, …). **Linux**: install the `android-udev-rules` package (or add a udev rule for the vendor id)
  so a non-root user can open the device. **macOS**: nothing.
- Plug in, run `adb devices`, confirm the **"Allow USB debugging?"** RSA prompt on the phone (tick *Always allow*).

| `adb devices` shows | Meaning / fix |
|---|---|
| nothing | cable is charge-only, USB mode, or missing driver (Windows) / udev rule (Linux) |
| `unauthorized` | confirm the RSA prompt on the phone; if it never appears: Developer options → *Revoke USB debugging authorizations*, replug |
| `offline` | `adb kill-server && adb start-server`, replug |

### Connect wirelessly (Android 11+)

Developer options → **Wireless debugging** → *Pair device with pairing code*, then:

```bash
adb pair  <phone-ip>:<pairing-port>   # enter the 6-digit code shown on the phone
adb connect <phone-ip>:<debug-port>   # the port shown on the Wireless debugging screen (differs from the pairing port)
```

**Caveat for tunnel tests:** wireless adb runs over the LAN. A **full-tunnel** connect routes the LAN into the mesh too,
so the adb session drops the moment the tunnel comes up — test full tunnels **over USB**. (The Routing page's
*Local subnets* carve-outs would be the fix on desktop, but they do not take effect on Android yet — the missing
`ExcludeRoute` binding gap in [android-client.md](../clients/android-client.md#known-issues--platform-limitations).)

## 4. Build and install the APK

```bash
dotnet publish src/IdNet.Client.Droid -c Release              # -> src/IdNet.Client.Droid/bin/Release/net10.0-android/*-Signed.apk
# or as part of the full build, version-stamped:
./scripts/build.sh --android                                  # -> artifacts/idnet-client-android.apk (fatal if the toolchain is missing)

adb install -r artifacts/idnet-client-android.apk             # -r keeps the app's data (profiles, settings)
# build + deploy + launch in one step on the only connected device:
dotnet build src/IdNet.Client.Droid -c Debug -t:Run
```

Notes:

- With several devices attached (emulator + phone), address one explicitly: `adb -s emulator-5554 …` /
  `adb -s <serial> …`, or `export ANDROID_SERIAL=<serial>` for the session (`dotnet build -t:Run` honours
  `-p:AdbTarget=-s <serial>`).
- `INSTALL_FAILED_UPDATE_INCOMPATIBLE` = the installed APK was signed with another key — another machine's debug
  key, or the release key of a published APK (spec [#405](https://github.com/idchrono/id-network/issues/405): releases
  are signed with the persistent release key, a local build with this machine's debug key). `adb uninstall
  network.idnet.app` first — this wipes profiles, so re-import afterwards. A phone that should keep updating from
  releases must run the release's own APK, never a local build ([APK release signing](deploy-run.md#apk-release-signing-spec-405)).
- **"My code never runs" after an incremental edit** = a silently stale packaged APK. `rm -rf src/IdNet.Client.Droid/{bin,obj}`
  then re-publish, and md5-compare the artifact against the one pulled off the device; for test iterations prefer
  `adb uninstall` over `-r` (stale assemblies survive `-r`).
- `scripts/build.ps1` has no Android step; on Windows use the `dotnet publish` line directly (or `build.sh` from
  Git Bash/WSL).
- Optional pre-grants that skip prompts in scripted runs (both are just the normal user-facing permissions):

```bash
adb shell pm grant network.idnet.app android.permission.POST_NOTIFICATIONS   # Android 13+ notification prompt
adb shell appops set network.idnet.app ACTIVATE_VPN allow                     # pre-accept the tunnel consent dialog
```

## 5. Join the device to a test mesh

You need a running server ([deploy-run.md](deploy-run.md)) whose control port **7443 is open for both TCP and
UDP** from where the device sits. The address baked into minted configs is the server's public IP (auto-detected;
pin it with env `IDNET_PUBLIC_IP` or the public-address field of the overview server access card (#236, live) — e.g. a host LAN IP for a server in a local VM).

The admin web UI binds the server's loopback by default (`127.0.0.1:8787`), and the join link follows the origin you opened
it on (`http://127.0.0.1:8787/join/<token>` through the tunnel below), so it is generally **not** reachable from the
device as printed. On a dev machine, forward it and hand the device the config URL directly — no camera, no QR:

```bash
ssh -L 8787:127.0.0.1:8787 vps            # skip if the server runs on this machine
# Web UI on http://127.0.0.1:8787 → Add device → copy the join link; take its token (last path segment)
```

- **Emulator** — reach the host's loopback via `10.0.2.2`:

```bash
adb shell am start -a android.intent.action.VIEW \
  -d "idnet://join?url=http://10.0.2.2:8787/join/<token>/config"
```

- **Real phone (USB or wireless adb)** — map the phone's `127.0.0.1:8787` to the host's:

```bash
adb reverse tcp:8787 tcp:8787
adb shell am start -a android.intent.action.VIEW \
  -d "idnet://join?url=http://127.0.0.1:8787/join/<token>/config"
```

`JoinActivity` fetches the config (this burns the single-use, 10-minute link), imports it as the device's ONE profile
(#351 — a re-join REPLACES the stored profile) and
lands the app's Connection page showing *"profile '<name>' imported — press Connect"* (a native toast only on import
failure). Only the join *fetch* goes through the forward; the tunnel itself connects to the address stored in the
config (hostnames are resolved by the Engine at connect time). Alternatives: open the SPA's **import modal** with the
same `…/config` URL or the raw config JSON from the join page's "Download config" (paste into the textarea); or paste
the link there directly. A burned or expired link is gone — mint a new device.

Then flip **Connect** on the Connection page (accept the tunnel consent dialog unless pre-granted).

## 6. Verify and diagnose from the terminal

```bash
adb logcat -s idnet                       # the app log (AppLog mirrors every line to logcat tag "idnet")
adb logcat -s idnet > .tmp/droid.log      # capture a run for incident analysis (scratch files go to .tmp/)
adb shell ip addr show tun0               # overlay address 100.64.x.y on the tunnel interface
adb shell dumpsys connectivity | grep -i -A3 vpn
adb shell ping -c 3 <peer-overlay-ip>     # mesh reachability (the shell uid uses the tunnel like any app — not when an app allowlist is set)
adb shell ping -c 3 1.1.1.1               # full tunnel: egress via an exit node — only if an approved gateway is advertised (the server's built-in exit appears once its `server` record is approved in Devices; else dropped)
adb exec-out screencap -p > .tmp/shot.png # screenshot of the current screen
```

Three logcat tags cover the app: `-s idnet:*` = the Droid shell/service/platform ring (notification texts double as
lines, `tun interface up in N ms …`, DNS carrier ladder, allowlist bake), `-s DOTNET:*` = the shared Client.Core
AppLog mirror — those are also the lines the SPA's **Logs page** console queries (and follows, ~2 s polling) over the bridge — and `-s idnet-ui:*` =
dispatcher/event-bridge/page-console. The effective transport shows in the Engine `mesh up:` line (`· tcp`, or
`· tcp→udp (server lacks data-link)` when the server has none); reconnect / pump-death / self-test lines are
described in [android-client.md](../clients/android-client.md#in-session-auto-reconnect). For transient on-page UI
(toasts) trust console-log lines under `idnet-ui` or a screenshot — uiautomator dumps miss idle WebView DOM changes.

Scenario knobs:

| Scenario | How |
|---|---|
| Network loss / handover | `adb shell svc wifi disable` / `enable`, `adb shell svc data disable` / `enable`; real phone: walk out of Wi-Fi |
| Airplane mode | `adb shell cmd connectivity airplane-mode enable` / `disable` (Android 11+) |
| Emulator link quality | `adb emu network speed edge` / `full`, `adb emu network delay gprs` / `none` |
| App killed by the system | `adb shell am kill network.idnet.app` (background kill) vs `am force-stop` (user-level stop — Always-on VPN restarts the service) |
| Doze | `adb shell dumpsys deviceidle force-idle`, later `dumpsys deviceidle unforce` |
| Fresh install state | `adb shell pm clear network.idnet.app` (wipes profiles + settings) |
| Server-side view | the server admin UI's Logs tab — see [incident-log-analysis.md](incident-log-analysis.md) |
| WebView-shell crash regression | `scripts/android-shell-soak.sh --minutes N` ×3 + idle gaps — the soak recipe below |

**Shell-crash soak (regression recipe for [#2])** — the Android shell keeps strict JNI reference-lifetime rules
([android-client.md](../clients/android-client.md#the-webview-shell-mainactivity)); changes around `MainActivity` /
`ApiDispatcher` / `EventBridge` should pass an on-device soak before shipping. The repeatable harness is
[`scripts/android-shell-soak.sh`](../../scripts/android-shell-soak.sh):

```bash
adb logcat -c -b main -b crash
scripts/android-shell-soak.sh --minutes 10        # ≥3 consecutive rounds, each followed by a ~5-min screen-off gap:
                                                  #   adb shell input keyevent 26 … sleep 300 … input keyevent 224 && input keyevent 82
adb logcat -d -b crash                            # tombstones after any death
scripts/android-shell-soak.sh --check-log FILE    # offline re-run of the detector over a saved capture; exit 1 on hit
```

- It interleaves random UI-churn families (focus-walks, taps, navigations, Routing saves, rotations, recreates, fg/bg flips; pin one with `SOAK_FORCE_FAMILY=<family>`) while watching logcat and tracking pid deaths. Exit 0 = clean; 1 = abort hits or process deaths, each listed. Settings it touches are restored on exit.
- Detector pattern: `JNI DETECTED ERROR|A/libc.*abort|Fatal signal 6|FATAL EXCEPTION`. For the interceptor race specifically also grep captures for `accessed deleted Global`, `attempt to use stale Global` and `attempt to remove stale Global` — all fired on pool threads (`ThreadPoolForeg`) pre-fix.
- **Recreate trick**: font-scale changes stay undeclared in the shell's `ConfigurationChanges` (everything else churn-related is declared), so `adb shell settings put system font_scale <alt>` forces a real Activity recreation — back-to-back toggles *without* settle delays were the pre-fix killer sequence ([#2](https://github.com/idchrono/id-network/issues/2)'s discriminator bisect used exactly this).
- Idle/screen-off gaps between rounds matter: one crash shape only fired at idle or during Doze.
- Teardown/session markers under tag `idnet-ui`: every recreation logs `shell destroy:` once and `bridge close-all drained=N remaining-sessions=0`; `bridge session open` / `bridge session closed` counts must stay balanced, with zero frames delivered to a dead view.

## Troubleshooting

| Symptom | Likely cause |
|---|---|
| Emulator: "x86_64 emulation currently requires hardware acceleration" | Windows Hypervisor Platform / KVM not enabled (section 2) |
| Emulator boots to a black screen headless | add `-gpu swiftshader_indirect`; cold boot with `-no-snapshot-load` |
| Join intent: "unable to resolve Intent" | APK not installed on *that* device (`adb -s`), or a typo in `idnet://join?url=` |
| Toast: link expired / used / 404 | the link was already redeemed (opening `/config` once burns it) or its 10 minutes ran out — since plan [#81](https://github.com/idchrono/id-network/issues/81) the join page states which; **regenerate join link** on the device's row in the server web ui — silently for a never-connected device, or (plan [#197](https://github.com/idchrono/id-network/issues/197)) after a confirm that replaces an already-connected device's config (the old one stops working and the device goes offline until it imports the new link) |
| Toast: offline / connection refused on the join fetch | forward missing: `ssh -L` not running, `adb reverse` not set (real phone), or `10.0.2.2` used on a real phone |
| Connected, but no traffic | UDP 7443 blocked between device and server — switch the transport selector to **TCP** on the Connection page to confirm, then fix the firewall ([deploy-run.md](deploy-run.md)) |
| Wireless adb drops at Connect | full tunnel captured the LAN — test over USB (Local-subnet carve-outs don't work on Android yet; section 3) |
| Service dies overnight on a real phone | battery optimisation — set the app to *Unrestricted* |
