#!/usr/bin/env bash
# Build the standalone idnet binaries: idnet-server (coordination + relay + web UI) and idnet-client-linux
# (the Linux client: web-UI/tray desktop app, also a headless service) for Linux, plus idnet-client-mac (the
# macOS client, osx-arm64) which cross-compiles from any host.
# Output is self-contained single-file — no .NET install needed on target.
# The build version (YYYY.MM.DD.HHMMSS) is stamped inside each binary via InformationalVersion,
# not in the file name. Additionally builds the Android client APK when its toolchain is
# present (--android to require it).

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-$(command -v dotnet || true)}"
SERVER_PROJ="src/IdNet.Server/IdNet.Server.csproj"              # -> idnet-server (coordination + relay + web UI)
DESKTOP_PROJ="src/IdNet.Client.Linux/IdNet.Client.Linux.csproj"  # -> idnet-client-linux (the Linux client: web UI + tray; also a headless service)
MAC_PROJ="src/IdNet.Client.Mac/IdNet.Client.Mac.csproj"           # -> idnet-client-mac (macOS client: utun + web UI; also a headless launchd service)
ANDROID_PROJ="src/IdNet.Droid/IdNet.Droid.csproj"
CONFIG="Release"
OUT="$REPO_ROOT/artifacts"
VERSION=""                 # computed below if unset
SELF_CONTAINED=true        # default: fully standalone binary
TRIM=false                 # optional size reduction (see caveat)
COMPRESS=true              # single-file compression; disable with --no-compress (see .NET 10.0.13 AV fix, dotnet/runtime#132710)
RID="${RUNTIME_ID:-}"      # target platform; auto-detected when empty
ANDROID=auto               # auto | on | off
MACOS=on                   # on | off — cross-compile the macOS client (osx-arm64 only); needs no special toolchain

usage() {
  cat <<'USAGE'
Build self-contained idnet binaries into ./artifacts/:
  idnet-server        — coordination + relay server + embedded web UI (VPS; `idnet-server --help`)
  idnet-client-linux       — the Linux mesh client: local web UI + tray, or a headless service (`idnet-client-linux --help`)
  idnet-client-mac           — the macOS (osx-arm64, Apple Silicon) mesh client: local web UI, or a headless launchd service (utun; `idnet-client-mac --help`)
Also builds the Android APK (artifacts/idnet-android.apk) when an android toolchain is detected;
use --android to make it mandatory, --no-android to skip even if available.

Usage: scripts/build.sh [options]
  --framework-dependent   Emit portable (smaller) output that needs .NET installed on the host.
  -r, --runtime RID       Target runtime identifier (default auto-detected for this machine).
  --trim                  IL-trim to shrink the binaries (CAUTION: verify at runtime; JSON/crypto may need testing).
  --no-compress           Disable single-file compression (workaround for the sporadic AccessViolation in
                          compressed single-file apps on Apple Silicon until the .NET 10.0.13 runtime is used).
  --no-macos              Skip the macOS client (idnet-client-mac, osx-arm64); built by default.
  --android               Also build the Android APK and fail if its toolchain is missing.
  --no-android            Skip the Android APK even when a toolchain exists.
  --out DIR               Output directory (default ./artifacts).
  --version V             Pin the version string instead of using the current date.
   -h, --help              Show this help.

Output files: ./artifacts/idnet-server, ./artifacts/idnet-client-linux, ./artifacts/idnet-client-mac  (version is stamped inside via
InformationalVersion; precedence --version > $BUILD_VERSION env > $(date +%Y.%m.%d.%H%M%S))
USAGE
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --framework-dependent) SELF_CONTAINED=false; shift ;;
    -r|--runtime)          RID="$2"; shift 2 ;;
    --trim)                TRIM=true; shift ;;
    --no-compress)         COMPRESS=false; shift ;;
    --no-macos)          MACOS=off; shift ;;
    --android)           ANDROID=on; shift ;;
    --no-android)        ANDROID=off; shift ;;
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
          -p:PublishSingleFile=true -p:EnableCompressionInSingleFile="$COMPRESS")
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
    mextra+=(--self-contained -r osx-arm64 -p:PublishSingleFile=true -p:EnableCompressionInSingleFile="$COMPRESS")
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

publish_one "$SERVER_PROJ" idnet-server
publish_one "$DESKTOP_PROJ" idnet-client-linux

# ---- macOS client (cross-compiles from any host; no extra toolchain needed) -------------
if [[ "$MACOS" == on ]]; then
  publish_mac
fi

echo "done."
if [[ "$SELF_CONTAINED" == true ]]; then echo "standalone binaries (no .NET required on target):"; else echo "portable binaries (.NET runtime required on target):"; fi
echo "  $OUT/idnet-server"
echo "  $OUT/idnet-client-linux"
if [[ "$MACOS" == on ]]; then echo "  $OUT/idnet-client-mac                  (macOS Apple Silicon, osx-arm64)"; fi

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
  echo "==> publishing $ANDROID_PROJ -> ${OUT}/idnet-android.apk (SDK: $sdk)"
  # Debug-signed output is fine for sideloading; replace the signing key before any distribution.
  # ApplicationDisplayVersion = the APK's versionName, kept identical to the desktop binary's stamped version.
  # The manifest generator caches aggressively and ignores global property changes, so drop the per-config obj dir first.
  rm -rf "src/IdNet.Droid/obj/$CONFIG"
  "$DOTNET" publish "$ANDROID_PROJ" -c "$CONFIG" --nologo \
    -p:AndroidSdkDirectory="$sdk" \
    -p:InformationalVersion="$VERSION" \
    -p:IncludeSourceRevisionInInformationalVersion=false \
    -p:ApplicationDisplayVersion="$VERSION" \
    -p:Version=1.0 >/dev/null   # Version stays valid for AssemblyVersion; versionName carries the full stamp
  # The bin-root APK is rewritten every build; the publish/ subdir copy can be stale with deterministic timestamps.
  apk="$(find "src/IdNet.Droid/bin/$CONFIG" -name '*-Signed.apk' -not -path '*/publish/*' | head -1)"
  [[ -n "$apk" ]] || { echo "error: APK not found after publish" >&2; exit 1; }
  cp "$apk" "$OUT/idnet-android.apk"
  echo "Android client (debug-signed, sideload via adb install -r): $OUT/idnet-android.apk"
fi

echo "run:   $OUT/idnet-client-linux --config FILE ...            (Linux)"
if [[ "$MACOS" == on ]]; then echo "       $OUT/idnet-client-mac --config FILE|URL ...        (macOS; xattr -d com.apple.quarantine it after copying)"; fi
