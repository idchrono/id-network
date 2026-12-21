#!/usr/bin/env bash
# Build the standalone idnet binaries: idnet-server (coordination + relay + web UI) and idnet-client-linux
# (the Linux client: local-web-UI desktop app, also a headless service) for Linux, plus idnet-client-mac (the
# macOS client, osx-arm64) and idnet-client-win.exe (the Windows 10/11 x64 client — ONE single file; wintun.dll is
# fetched from wintun.net at build time and embedded in the exe, self-extracted on first run), both of which
# cross-compile from any host.
# Output is self-contained single-file — no .NET install needed on target.
# The build version (YYYY.MM.DD.HHMMSS) is stamped inside each binary via InformationalVersion,
# not in the file name. Additionally builds the Android client APK when its toolchain is
# present (--android to require it).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-$(command -v dotnet || true)}"
SERVER_PROJ="src/IdNet.Server/IdNet.Server.csproj"              # -> idnet-server (coordination + relay + web UI)
DESKTOP_PROJ="src/IdNet.Client.Linux/IdNet.Client.Linux.csproj"  # -> idnet-client-linux (the Linux client: local web UI; also a headless service)
MAC_PROJ="src/IdNet.Client.Mac/IdNet.Client.Mac.csproj"           # -> idnet-client-mac (macOS client: utun + web UI; also a headless launchd service)
WIN_PROJ="src/IdNet.Client.Windows/IdNet.Client.Windows.csproj"   # -> idnet-client-win.exe (Windows 10/11 x64 client: Wintun TUN + web UI; one single file, wintun.dll embedded)
ANDROID_PROJ="src/IdNet.Client.Droid/IdNet.Client.Droid.csproj"
OPENWRT_PROJ="src/IdNet.Client.OpenWrt/IdNet.Client.OpenWrt.csproj"   # -> idnet-client-openwrt-arm64 / -x64 (musl, OpenWrt 24.10+)
CONFIG="Release"
OUT="$REPO_ROOT/artifacts"
VERSION=""                 # computed below if unset
SELF_CONTAINED=true        # default: fully standalone binary
TRIM=false                 # optional size reduction (see caveat)
COMPRESS=true              # single-file compression; disable with --no-compress (see .NET 10.0.13 AV fix, dotnet/runtime#132710)
RID="${RUNTIME_ID:-}"      # target platform; auto-detected when empty
ANDROID=auto               # auto | on | off
MACOS=on                   # on | off — cross-compile the macOS client (osx-arm64 only); needs no special toolchain
WINDOWS=on                 # on | off — cross-compile the Windows 10/11 x64 client; needs curl/wget + unzip to fetch wintun.dll
OPENWRT=on                 # on | off — cross-compile the OpenWrt client (linux-musl-arm64 + linux-musl-x64); needs no special toolchain
RELEASE=false              # --release: canonical artifact names + .release-stamp for `idnet-server publish-release`

usage() {
  cat <<'USAGE'
Build self-contained idnet binaries into ./artifacts/:
  idnet-server        — coordination + relay server + embedded web UI (VPS; `idnet-server --help`)
  idnet-client-linux       — the Linux mesh client: local web UI, or a headless service (`idnet-client-linux --help`)
  idnet-client-mac           — the macOS (osx-arm64, Apple Silicon) mesh client: local web UI, or a headless launchd service (utun; `idnet-client-mac --help`)
  idnet-client-win.exe       — the Windows 10/11 x64 mesh client as ONE single file (wintun.dll embedded, self-extracted at startup): local web UI, or a headless service (`idnet-client-win --help`, run elevated)
  idnet-client-openwrt-arm64 / -x64 — the OpenWrt 24.10+ mesh client (linux-musl): full-tunnel gateway for the home LAN, procd/UCI service + LuCI (`idnet-client-openwrt --help`)
Also builds the Android APK (artifacts/idnet-client-android.apk) when an android toolchain is detected;
use --android to make it mandatory, --no-android to skip even if available.

Usage: scripts/build.sh [options]
  --framework-dependent   Emit portable (smaller) output that needs .NET installed on the host.
  -r, --runtime RID       Target runtime identifier (default auto-detected for this machine).
  --trim                  IL-trim to shrink the binaries (CAUTION: verify at runtime; JSON/crypto may need testing).
  --no-compress           Disable single-file compression (workaround for the sporadic AccessViolation in
                          compressed single-file apps on Apple Silicon until the .NET 10.0.13 runtime is used).
  --no-macos              Skip the macOS client (idnet-client-mac, osx-arm64); built by default.
  --no-windows            Skip the Windows client (idnet-client-win.exe, win-x64); built by default.
  --no-openwrt            Skip the OpenWrt client (idnet-client-openwrt-arm64 / -x64, linux-musl); built by default.
  --android               Also build the Android APK and fail if its toolchain is missing.
  --no-android            Skip the Android APK even when a toolchain exists.
  --out DIR               Output directory (default ./artifacts).
  --release               Emit the publishable release layout: canonical artifact names (idnet-client-linux-x64 /
                          -linux-arm64 / idnet-client-mac / idnet-client-win.exe, plus the server copies
                          idnet-server-linux-x64 / -linux-arm64) and .release-stamp, ready for
                          `idnet-server publish-release <dir>`. The server binary is COPIED to its canonical name —
                          the original idnet-server stays for install-service. Two passes (one per Linux RID)
                          accumulate in the dir.
  --version V             Pin the version string instead of using the current date.
   -h, --help              Show this help.

Output files: ./artifacts/idnet-server, ./artifacts/idnet-client-linux, ./artifacts/idnet-client-mac,
./artifacts/idnet-client-win.exe  (version is stamped inside via InformationalVersion; precedence --version > $BUILD_VERSION env > $(date +%Y.%m.%d.%H%M%S))
USAGE
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --framework-dependent) SELF_CONTAINED=false; shift ;;
    -r|--runtime)          RID="$2"; shift 2 ;;
    --trim)                TRIM=true; shift ;;
    --no-compress)         COMPRESS=false; shift ;;
    --no-macos)          MACOS=off; shift ;;
    --no-windows)        WINDOWS=off; shift ;;
    --no-openwrt)        OPENWRT=off; shift ;;
    --android)           ANDROID=on; shift ;;
    --no-android)        ANDROID=off; shift ;;
    --release)           RELEASE=true; shift ;;
    --out)               OUT="$2"; shift 2 ;;
    --version)             VERSION="$2"; shift 2 ;;
    -h|--help)             usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

[[ -n "$DOTNET" ]] || { echo "error: 'dotnet' not found on PATH (set DOTNET=/path/to/dotnet)" >&2; exit 1; }
cd "$REPO_ROOT"

VERSION="${VERSION:-${BUILD_VERSION:-$(date +%Y.%m.%d.%H%M%S)}}"

# Auto-detect a Linux RID when self-contained and none was given.
if [[ -z "$RID" ]]; then
  case "$(uname -m)" in
    x86_64|amd64) RID="linux-x64" ;;
    aarch64|arm64) RID="linux-arm64" ;;
    *) echo "error: cannot auto-detect runtime id for '$(uname -m)'; pass --runtime <RID>" >&2; exit 1 ;;
  esac
fi

# Artifacts are named by each project's AssemblyName (idnet-server, idnet-client-linux, idnet-client-mac). The build version is
# still stamped inside the binary via InformationalVersion; it just isn't part of the file name.

extra=()
if [[ "$SELF_CONTAINED" == true ]]; then
  extra+=(--self-contained -r "$RID" \
          -p:PublishSingleFile=true -p:EnableCompressionInSingleFile="$COMPRESS" \
          -p:IncludeNativeLibrariesForSelfExtract=true)   # embeds native deps (e_sqlite3) -> single file
  [[ "$TRIM" == true ]] && extra+=(-p:PublishTrimmed=true)
else
  extra+=(--no-self-contained)
fi

publish_one() { # $1 = project, $2 = expected output name
  echo "==> publishing $1 -> ${OUT}/$2 (v${VERSION})"
  # Version lives in InformationalVersion; we avoid -p:Version because its HHMMSS part exceeds the UInt16
  # limit enforced on AssemblyVersion/FileVersion. IncludeSourceRevisionInInformationalVersion=false keeps the
  # string EXACTLY YYYY.MM.DD.HHMMSS (no +<gitsha> suffix). DebugType=none drops .pdb files.
  "$DOTNET" publish "$1" -c "$CONFIG" -o "$OUT" --nologo \
    -p:InformationalVersion="$VERSION" \
    -p:IncludeSourceRevisionInInformationalVersion=false \
    -p:DebugType=none \
    "${extra[@]}"
}

publish_mac() { # -> $OUT/idnet-client-mac (osx-arm64 only; straight into the artifacts dir, no per-arch subdir)
  local mextra=()
  if [[ "$SELF_CONTAINED" == true ]]; then
    mextra+=(--self-contained -r osx-arm64 -p:PublishSingleFile=true -p:EnableCompressionInSingleFile="$COMPRESS" \
             -p:IncludeNativeLibrariesForSelfExtract=true)   # embeds native deps (libe_sqlite3.dylib) -> single file
    [[ "$TRIM" == true ]] && mextra+=(-p:PublishTrimmed=true)
  else
    mextra+=(--no-self-contained -r osx-arm64)
  fi
  echo "==> publishing $MAC_PROJ -> ${OUT}/idnet-client-mac (v${VERSION})"
  "$DOTNET" publish "$MAC_PROJ" -c "$CONFIG" -o "$OUT" --nologo \
    -p:InformationalVersion="$VERSION" \
    -p:IncludeSourceRevisionInInformationalVersion=false \
    -p:DebugType=none \
    "${mextra[@]}"
}

WINTUN_URL="https://www.wintun.net/builds/wintun-0.14.1.zip"  # official wintun builds (the GitHub repo carries no release assets)
# #279/#320: the zip is pinned (same value as scripts/build.ps1) and verified BEFORE unzip; the extracted DLL — and any
# cached copy from an earlier build — is pinned too, so an unverified cache never reaches the release exe. Bump both
# pins (here and in build.ps1) together with any wintun version change; the mismatch errors print both hashes.
WINTUN_ZIP_SHA256="07C256185D6EE3652E09FA55C0B673E2624B565E02C4B9091C79CA7D2F24EF51"
# SHA-256 of wintun/bin/amd64/wintun.dll inside that zip, computed once: download $WINTUN_URL to a scratch dir, check
# `sha256sum wintun-0.14.1.zip` equals WINTUN_ZIP_SHA256 FIRST, then `unzip` it and `sha256sum wintun/bin/amd64/wintun.dll`.
WINTUN_DLL_SHA256="E5DA8447DC2C320EDC0FC52FA01885C103DE8C118481F683643CACC3220DAFCE"

sha256_of() { # $1 = file -> lowercase hex SHA-256 on stdout; no hash tool -> exit 1 (fail closed, nothing trusted)
  local h
  if command -v sha256sum >/dev/null 2>&1; then
    h="$(sha256sum "$1" | cut -d' ' -f1)" || exit 1
  elif command -v shasum >/dev/null 2>&1; then
    h="$(shasum -a 256 "$1" | cut -d' ' -f1)" || exit 1
  else
    echo "error: neither sha256sum nor shasum is available to verify wintun.dll — install one of them" >&2; exit 1
  fi
  printf '%s\n' "$h" | tr '[:upper:]' '[:lower:]'
}

lower() { printf '%s\n' "$1" | tr '[:upper:]' '[:lower:]'; }

fetch_wintun() { # -> src/IdNet.Client.Windows/wintun.dll (amd64); cached — reused only while it matches WINTUN_DLL_SHA256
  local dll="$REPO_ROOT/src/IdNet.Client.Windows/wintun.dll"
  local want_zip want_dll actual
  want_zip="$(lower "$WINTUN_ZIP_SHA256")"
  want_dll="$(lower "$WINTUN_DLL_SHA256")"
  if [[ -f "$dll" ]]; then
    actual="$(sha256_of "$dll")" || exit 1
    [[ "$actual" == "$want_dll" ]] && return 0
    echo "note: cached $dll does not match the pinned SHA-256 (expected $want_dll, got $actual) — deleting it and re-fetching" >&2
    rm -f "$dll"
  fi
  command -v unzip >/dev/null || { echo "error: 'unzip' is needed to fetch wintun.dll (or drop it at $dll yourself)" >&2; exit 1; }
  local tmp src_dll
  tmp="$(mktemp -d)"
  if ! { command -v curl >/dev/null && curl -fsSL --connect-timeout 30 -o "$tmp/wintun.zip" "$WINTUN_URL"; } \
     && ! wget -qO "$tmp/wintun.zip" "$WINTUN_URL"; then
    rm -rf "$tmp"
    echo "error: failed to download $WINTUN_URL (needs curl or wget + network access)" >&2; exit 1
  fi
  actual="$(sha256_of "$tmp/wintun.zip")" || { rm -rf "$tmp"; exit 1; }
  if [[ "$actual" != "$want_zip" ]]; then
    rm -rf "$tmp"
    echo "error: wintun zip SHA-256 mismatch — expected $want_zip, got $actual ($WINTUN_URL); the download is corrupt or tampered, refusing to unpack it" >&2; exit 1
  fi
  unzip -qq "$tmp/wintun.zip" -d "$tmp/extract" || { rm -rf "$tmp"; echo "error: the wintun archive is corrupt — re-run to retry the download" >&2; exit 1; }
  # The archive is laid out bin/<arch>/wintun.dll; fall back to any amd64 wintun.dll if it ever changes.
  src_dll="$(find "$tmp/extract" -name 'wintun.dll' | grep '/amd64/' || true)"
  [[ -n "$src_dll" ]] || { rm -rf "$tmp"; echo "error: no bin/amd64/wintun.dll in the wintun archive — layout changed? check https://www.wintun.net/" >&2; exit 1; }
  cp "$src_dll" "$dll" && rm -rf "$tmp"
  actual="$(sha256_of "$dll")" || { rm -f "$dll"; exit 1; }
  if [[ "$actual" != "$want_dll" ]]; then
    rm -f "$dll"
    echo "error: wintun.dll SHA-256 mismatch — expected $want_dll, got $actual; the pinned zip and WINTUN_DLL_SHA256 disagree, refusing to embed it" >&2; exit 1
  fi
}

publish_win() { # -> $OUT/idnet-client-win.exe (win-x64, Windows 10/11 x64) — ONE file: wintun.dll + the ASP.NET in-process handler are embedded and self-extracted at startup
  local wextra=()
  if [[ "$SELF_CONTAINED" == true ]]; then
    wextra+=(--self-contained -r win-x64 \
             -p:PublishSingleFile=true -p:EnableCompressionInSingleFile="$COMPRESS" \
             -p:IncludeNativeLibrariesForSelfExtract=true)   # embeds the native deps (wintun.dll, aspnetcorev2_inprocess.dll) -> single file
    [[ "$TRIM" == true ]] && wextra+=(-p:PublishTrimmed=true)
  else
    wextra+=(--no-self-contained -r win-x64)   # no bundle then; wintun.dll simply sits next to the exe (Content copy), as before
  fi
  fetch_wintun
  echo "==> publishing $WIN_PROJ -> ${OUT}/idnet-client-win.exe (v${VERSION})"
  "$DOTNET" publish "$WIN_PROJ" -c "$CONFIG" -o "$OUT" --nologo \
    -p:InformationalVersion="$VERSION" \
    -p:IncludeSourceRevisionInInformationalVersion=false \
    -p:DebugType=none \
    "${wextra[@]}"
}

publish_openwrt() { # -> $OUT/idnet-client-openwrt-arm64 + -x64 (linux-musl; cross-compiles from any host, no extra toolchain)
  local rid name oextra
  for rid in linux-musl-arm64 linux-musl-x64; do
    case "$rid" in
      linux-musl-arm64) name="idnet-client-openwrt-arm64" ;;
      linux-musl-x64)   name="idnet-client-openwrt-x64" ;;
    esac
    oextra=()
    if [[ "$SELF_CONTAINED" == true ]]; then
      oextra+=(--self-contained -r "$rid" -p:PublishSingleFile=true -p:EnableCompressionInSingleFile="$COMPRESS" \
               -p:IncludeNativeLibrariesForSelfExtract=true)   # embeds the musl native deps (e_sqlite3) -> single file
      [[ "$TRIM" == true ]] && oextra+=(-p:PublishTrimmed=true)
    else
      oextra+=(--no-self-contained -r "$rid")
    fi
    echo "==> publishing $OPENWRT_PROJ -> ${OUT}/$name (v${VERSION}, $rid)"
    "$DOTNET" publish "$OPENWRT_PROJ" -c "$CONFIG" -o "$OUT" --nologo \
      -p:InformationalVersion="$VERSION" \
      -p:IncludeSourceRevisionInInformationalVersion=false \
      -p:DebugType=none \
      "${oextra[@]}"
    mv -f "$OUT/idnet-client-openwrt" "$OUT/$name"   # the canonical per-arch release name (the whitelist expects it)
  done
}

publish_one "$SERVER_PROJ" idnet-server
publish_one "$DESKTOP_PROJ" idnet-client-linux

# ---- macOS client (cross-compiles from any host; no extra toolchain needed) -------------
if [[ "$MACOS" == on ]]; then
  publish_mac
fi

# ---- Windows client (cross-compiles from any host like macOS; wintun.dll fetched + embedded -> one file) --
if [[ "$WINDOWS" == on ]]; then
  publish_win
fi

# ---- OpenWrt client (cross-compiles from any host; musl aarch64/x86_64, self-contained single file) --------
if [[ "$OPENWRT" == on ]]; then
  publish_openwrt
fi

# ---- release layout (spec #215, server names spec #234) ---------------------------------
# The canonical names the server's publish-release / ReleasePublisher whitelist expects. The Linux binary is stamped
# per RID, so a --release pass renames it; the mac/win/android names are already canonical. The server binary is
# COPIED (not renamed) to its canonical name — scripts/update-server.sh and install-service keep needing idnet-server
# itself in the dir. .release-stamp carries the version and the RID set and is MERGED across passes (a linux-x64 pass
# + a linux-arm64 pass into one dir).
LINUX_BIN="$OUT/idnet-client-linux"
if [[ "$RELEASE" == true ]]; then
  case "$RID" in
    linux-x64)   cp "$OUT/idnet-client-linux" "$OUT/idnet-client-linux-x64";   rm -f "$OUT/idnet-client-linux"; LINUX_BIN="$OUT/idnet-client-linux-x64" ;;
    linux-arm64) cp "$OUT/idnet-client-linux" "$OUT/idnet-client-linux-arm64"; rm -f "$OUT/idnet-client-linux"; LINUX_BIN="$OUT/idnet-client-linux-arm64" ;;
    *)           echo "note: --release has no canonical name for RID '$RID' — the Linux client stays '$OUT/idnet-client-linux'" >&2 ;;
  esac
  case "$RID" in
    linux-x64)   cp "$OUT/idnet-server" "$OUT/idnet-server-linux-x64" ;;
    linux-arm64) cp "$OUT/idnet-server" "$OUT/idnet-server-linux-arm64" ;;
    *)           echo "note: --release has no canonical server name for RID '$RID' — only '$OUT/idnet-server' stays" >&2 ;;
  esac
  rids=""
  for pair in "linux-x64:idnet-client-linux-x64" "linux-arm64:idnet-client-linux-arm64" "osx-arm64:idnet-client-mac" "win-x64:idnet-client-win.exe" "openwrt-arm64:idnet-client-openwrt-arm64" "openwrt-x64:idnet-client-openwrt-x64" "server-linux-x64:idnet-server-linux-x64" "server-linux-arm64:idnet-server-linux-arm64"; do
    platform="${pair%%:*}"; name="${pair#*:}"
    [[ -f "$OUT/$name" ]] && rids="${rids:+$rids }$platform"
  done
  if [[ -f "$OUT/.release-stamp" ]]; then
    prev="$(cut -d' ' -f2- "$OUT/.release-stamp" 2>/dev/null || true)"
    for r in $prev; do [[ " $rids " == *" $r "* ]] || rids="${rids:+$rids }$r"; done
  fi
  printf '%s %s\n' "$VERSION" "$rids" > "$OUT/.release-stamp"
  echo "release layout : $OUT (v$VERSION, rids: ${rids:-none})"
  echo "                 publish with: idnet-server publish-release $OUT"
fi

echo "done."
if [[ "$SELF_CONTAINED" == true ]]; then echo "standalone binaries (no .NET required on target):"; else echo "portable binaries (.NET runtime required on target):"; fi
echo "  $OUT/idnet-server"
echo "  $LINUX_BIN"
if [[ "$MACOS" == on ]]; then echo "  $OUT/idnet-client-mac                  (macOS Apple Silicon, osx-arm64)"; fi
if [[ "$WINDOWS" == on ]]; then echo "  $OUT/idnet-client-win.exe             (Windows 10/11 x64 — single file, wintun.dll embedded)"; fi
if [[ "$OPENWRT" == on ]]; then echo "  $OUT/idnet-client-openwrt-arm64        (OpenWrt 24.10+ aarch64, linux-musl-arm64)"; echo "  $OUT/idnet-client-openwrt-x64          (OpenWrt 24.10+ x86_64, linux-musl-x64)"; fi

# ---- Android APK ---------------------------------------------------------------------
# Needs: `dotnet workload install android`, JDK 17, an SDK root containing platforms/android-*.
# Auto mode skips silently (with a note) when any piece is missing; --android makes it fatal.
find_android_sdk() {
  local cand
  for cand in "${ANDROID_HOME:-}" "${ANDROID_SDK_ROOT:-}" "$HOME/Android" "$HOME/Android/Sdk"; do
    [[ -n "$cand" && -d "$cand/platforms" ]] || continue
    compgen -G "$cand/platforms/android-*" >/dev/null && { echo "$cand"; return 0; }
  done
  return 1
}

build_apk=false
if [[ "$ANDROID" != off ]]; then
  if "$DOTNET" workload list 2>/dev/null | grep -q '^android' && sdk="$(find_android_sdk)"; then
    build_apk=true
  elif [[ "$ANDROID" == on ]]; then
    echo "error: --android requested but toolchain missing (dotnet android workload / SDK with platforms/android-*)." >&2; exit 1
  else
    echo "note: Android APK skipped — install the 'android' workload + SDK platform to build it."
  fi
fi

if [[ "$build_apk" == true ]]; then
  echo "==> publishing $ANDROID_PROJ -> ${OUT}/idnet-client-android.apk (SDK: $sdk)"
  # Debug-signed output is fine for sideloading; replace the signing key before any distribution.
  # ApplicationDisplayVersion = the APK's versionName, kept identical to the desktop binary's stamped version.
  # The manifest generator caches aggressively and ignores global property changes, so drop the per-config obj dir first.
  rm -rf "src/IdNet.Client.Droid/obj/$CONFIG"
  "$DOTNET" publish "$ANDROID_PROJ" -c "$CONFIG" --nologo \
    -p:AndroidSdkDirectory="$sdk" \
    -p:InformationalVersion="$VERSION" \
    -p:IncludeSourceRevisionInInformationalVersion=false \
    -p:ApplicationDisplayVersion="$VERSION" \
    -p:Version=1.0   # Version stays valid for AssemblyVersion; versionName carries the full stamp
  # The bin-root APK is rewritten every build; the publish/ subdir copy can be stale with deterministic timestamps.
  apk="$(find "src/IdNet.Client.Droid/bin/$CONFIG" -name '*-Signed.apk' -not -path '*/publish/*' | head -1)"
  [[ -n "$apk" ]] || { echo "error: APK not found after publish" >&2; exit 1; }
  cp "$apk" "$OUT/idnet-client-android.apk"
  echo "Android client (debug-signed, sideload via adb install -r): $OUT/idnet-client-android.apk"
fi

echo "run:   $LINUX_BIN --config FILE ...            (Linux)"
if [[ "$MACOS" == on ]]; then echo "       $OUT/idnet-client-mac --config FILE|URL ...        (macOS; xattr -d com.apple.quarantine it after copying)"; fi
if [[ "$WINDOWS" == on ]]; then echo "       idnet-client-win.exe --config FILE|URL ...      (Win10/11, elevated — or `idnet-client-win.exe install-service`)"; fi
