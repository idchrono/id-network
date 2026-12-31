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
OPENWRT_PROJ="src/IdNet.Client.OpenWrt/IdNet.Client.OpenWrt.csproj"   # -> idnet-client-openwrt-arm64 (musl, OpenWrt 24.10+)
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
OPENWRT=on                 # on | off — cross-compile the OpenWrt client (linux-musl-arm64); needs no special toolchain
RELEASE=false              # --release: canonical artifact names + .release-stamp (the GitHub Release layout)
SIGN_ANDROID=false         # --sign-android: the APK MUST be release-signed (IDNET_ANDROID_* inputs) and pass the signer check

usage() {
  cat <<'USAGE'
Build self-contained idnet binaries into ./artifacts/:
  idnet-server        — coordination + relay server + embedded web UI (VPS; `idnet-server --help`)
  idnet-client-linux       — the Linux mesh client: local web UI, or a headless service (`idnet-client-linux --help`)
  idnet-client-mac           — the macOS (osx-arm64, Apple Silicon) mesh client: local web UI, or a headless launchd service (utun; `idnet-client-mac --help`)
  idnet-client-win.exe       — the Windows 10/11 x64 mesh client as ONE single file (wintun.dll embedded, self-extracted at startup): local web UI, or a headless service (`idnet-client-win --help`, run elevated)
  idnet-client-openwrt-arm64 — the OpenWrt 24.10+ mesh client (linux-musl, aarch64): full-tunnel gateway for the home LAN, procd/UCI service (`idnet-client-openwrt --help`)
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
  --no-openwrt            Skip the OpenWrt client (idnet-client-openwrt-arm64, linux-musl); built by default.
  --android               Also build the Android APK and fail if its toolchain is missing.
  --no-android            Skip the Android APK even when a toolchain exists.
  --sign-android          Make APK release signing mandatory (release.yml); implies --android, so a missing Android
                          toolchain is fatal. Refuse to build without every signing input below or with a version
                          that is no YYYY.MM.DD.HHMM[SS] stamp, and refuse an APK that
                          `apksigner verify --print-certs` shows debug-signed or signed by a certificate other than
                          IDNET_ANDROID_CERT_SHA256. Without the flag the APK is release-signed when all three required
                          inputs are set, else debug-signed (local sideloading only — not for distribution).
                            IDNET_ANDROID_KEYSTORE       path to the release keystore (PKCS12)
                            IDNET_ANDROID_KEY_ALIAS      the key's alias in it
                            IDNET_ANDROID_KEYSTORE_PASS  the keystore password (reaches MSBuild only as env:)
                            IDNET_ANDROID_KEY_PASS       optional key password (default: the keystore password)
                            IDNET_ANDROID_CERT_SHA256    optional pinned signer certificate SHA-256 (hex, colons ok)
  --out DIR               Output directory (default ./artifacts).
  --release               Emit the publishable release layout: canonical artifact names (idnet-client-linux-x64 /
                          -linux-arm64 / idnet-client-mac / idnet-client-win.exe, plus the server copies
                          idnet-server-linux-x64 / -linux-arm64) and .release-stamp — the GitHub Release asset
                          layout (release.yml). The server binary is COPIED to its canonical name —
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
    --sign-android)      SIGN_ANDROID=true; shift ;;
    --release)           RELEASE=true; shift ;;
    --out)               OUT="$2"; shift 2 ;;
    --version)             VERSION="$2"; shift 2 ;;
    -h|--help)             usage; exit 0 ;;
    *) echo "unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

[[ -n "$DOTNET" ]] || { echo "error: 'dotnet' not found on PATH (set DOTNET=/path/to/dotnet)" >&2; exit 1; }
CALLER_PWD="$PWD"   # a relative IDNET_ANDROID_KEYSTORE is the caller's, not the repo root's
cd "$REPO_ROOT"

VERSION="${VERSION:-${BUILD_VERSION:-$(date +%Y.%m.%d.%H%M%S)}}"

# ---- Android versionCode + release signing inputs (#405) — resolved BEFORE any publish, so a refusal builds nothing ----
# versionCode: the version stamp read as a mixed-radix number — ((((Y-2024)*12 + (M-1))*31 + (D-1))*24 + H)*60 + Min,
# seconds dropped. Every digit stays below its radix (M 1-12, D 1-31, H 0-23, Min 0-59), so the code grows with the
# stamp without calendar arithmetic (no `date`, which differs between GNU and BSD). 2026.12.21.0620 -> 1591580.
android_version_code() { # $1 = YYYY.MM.DD.HHMM or YYYY.MM.DD.HHMMSS -> versionCode on stdout; return 1 when it is no such stamp
  local y m d h mi code
  [[ "$1" =~ ^([0-9]{4})\.([0-9]{2})\.([0-9]{2})\.([0-9]{2})([0-9]{2})([0-9]{2})?$ ]] || return 1
  y=$((10#${BASH_REMATCH[1]})); m=$((10#${BASH_REMATCH[2]})); d=$((10#${BASH_REMATCH[3]}))
  h=$((10#${BASH_REMATCH[4]})); mi=$((10#${BASH_REMATCH[5]}))
  (( y >= 2024 && m >= 1 && m <= 12 && d >= 1 && d <= 31 && h <= 23 && mi <= 59 )) || return 1
  code=$(( ((((y - 2024) * 12 + (m - 1)) * 31 + (d - 1)) * 24 + h) * 60 + mi ))
  (( code >= 1 && code <= 2100000000 )) || return 1   # Android's versionCode ceiling is 2,100,000,000
  echo "$code"
}

if [[ "$SIGN_ANDROID" == true && "$ANDROID" == off ]]; then
  echo "error: --sign-android signs the Android APK, but --no-android skips it — drop one of them" >&2; exit 1
fi
if [[ "$SIGN_ANDROID" == true ]]; then ANDROID=on; fi   # a mandatory signed APK is a required APK: no silent auto-skip

APK_VERSION_CODE=1
APK_VERSION_NOTE=""
if [[ "$ANDROID" != off ]]; then
  if APK_VERSION_CODE="$(android_version_code "$VERSION")"; then
    :
  elif [[ "$SIGN_ANDROID" == true ]]; then
    echo "error: --sign-android needs a YYYY.MM.DD.HHMM[SS] version stamp for the APK's versionCode, got '$VERSION' — pass --version <stamp>" >&2; exit 1
  else
    APK_VERSION_CODE=1
    APK_VERSION_NOTE="note: version '$VERSION' is no YYYY.MM.DD.HHMM[SS] stamp (or lies outside the versionCode range) — the APK gets versionCode 1, so Android cannot order it against other builds"
  fi
fi

# Signing inputs: all three required ones set -> release-signed; none -> debug-signed (refused under --sign-android);
# some but not all -> refused (a half-configured signer must not silently fall back to the debug key). An empty value
# counts as unset. The passwords never appear on a command line: MSBuild reads them through its env: form.
APK_SIGN=false
if [[ "$ANDROID" != off ]]; then
  missing=()
  [[ -n "${IDNET_ANDROID_KEYSTORE:-}" ]]      || missing+=(IDNET_ANDROID_KEYSTORE)
  [[ -n "${IDNET_ANDROID_KEY_ALIAS:-}" ]]     || missing+=(IDNET_ANDROID_KEY_ALIAS)
  [[ -n "${IDNET_ANDROID_KEYSTORE_PASS:-}" ]] || missing+=(IDNET_ANDROID_KEYSTORE_PASS)
  if [[ ${#missing[@]} -eq 0 ]]; then
    APK_SIGN=true
  elif [[ "$SIGN_ANDROID" == true || ${#missing[@]} -lt 3 ]]; then
    echo "error: Android release signing input missing: ${missing[*]} (needs IDNET_ANDROID_KEYSTORE, IDNET_ANDROID_KEY_ALIAS and IDNET_ANDROID_KEYSTORE_PASS; unset all three for a debug-signed local build without --sign-android)" >&2; exit 1
  fi
fi
if [[ "$APK_SIGN" == true ]]; then
  case "$IDNET_ANDROID_KEYSTORE" in
    /*) APK_KEYSTORE="$IDNET_ANDROID_KEYSTORE" ;;
    *)  APK_KEYSTORE="$CALLER_PWD/$IDNET_ANDROID_KEYSTORE" ;;
  esac
  if [[ ! -f "$APK_KEYSTORE" || ! -r "$APK_KEYSTORE" ]]; then
    echo "error: IDNET_ANDROID_KEYSTORE '$IDNET_ANDROID_KEYSTORE' is not a readable file" >&2; exit 1
  fi
  export IDNET_ANDROID_KEYSTORE_PASS
  if [[ -z "${IDNET_ANDROID_KEY_PASS:-}" ]]; then IDNET_ANDROID_KEY_PASS="$IDNET_ANDROID_KEYSTORE_PASS"; fi   # PKCS12 has one password
  export IDNET_ANDROID_KEY_PASS
fi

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
  # Host-persistent cache tier (#652): IDNET_WINTUN_CACHE_DIR (pinned by the workflows to
  # ${RUNNER_WORKSPACE}/.cache/wintun) outlives the checkout the runner wipes between jobs, so a warm host's
  # Windows pass fetches nothing. The entry is verified exactly like a fresh download — a mismatch is deleted,
  # never reused — and a fresh verified download seeds it. Unset: the in-tree cache below, behavior unchanged.
  if [[ -n "${IDNET_WINTUN_CACHE_DIR:-}" ]]; then
    local cache_dll="$IDNET_WINTUN_CACHE_DIR/wintun.dll"
    if [[ -f "$cache_dll" ]]; then
      actual="$(sha256_of "$cache_dll")" || exit 1
      if [[ "$actual" == "$want_dll" ]]; then
        cp "$cache_dll" "$dll"
        return 0
      fi
      echo "note: cached $cache_dll does not match the pinned SHA-256 (expected $want_dll, got $actual) — deleting it and re-fetching" >&2
      rm -f "$cache_dll"
    fi
  elif [[ -f "$dll" ]]; then
    actual="$(sha256_of "$dll")" || exit 1
    [[ "$actual" == "$want_dll" ]] && return 0
    echo "note: cached $dll does not match the pinned SHA-256 (expected $want_dll, got $actual) — deleting it and re-fetching" >&2
    rm -f "$dll"
  fi
  command -v unzip >/dev/null || { echo "error: 'unzip' is needed to fetch wintun.dll (or drop it at $dll yourself)" >&2; exit 1; }
  local tmp src_dll
  tmp="$(mktemp -d)"
  # The wget fallback carries its own bounds (#575): --connect-timeout mirrors the curl side's 30 s connect bound,
  # --read-timeout kills an open-then-stalled connection (the 2026-12-25 incident mode) and --tries=2 gives one
  # retry for a transient reset — a stalled download fails the build in bounded wall-clock, not at the job timeout.
  if ! { command -v curl >/dev/null && curl -fsSL --connect-timeout 30 --max-time 120 -o "$tmp/wintun.zip" "$WINTUN_URL"; } \
     && ! wget -q --connect-timeout=30 --read-timeout=30 --tries=2 -O "$tmp/wintun.zip" "$WINTUN_URL"; then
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
  # Seed the host-persistent cache with the verified DLL (#652) — the next build on this host reuses it with
  # no download. Only after the check above: an unverified DLL never reaches the cache.
  if [[ -n "${IDNET_WINTUN_CACHE_DIR:-}" ]]; then
    mkdir -p "$IDNET_WINTUN_CACHE_DIR"
    cp "$dll" "$IDNET_WINTUN_CACHE_DIR/wintun.dll"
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

publish_openwrt() { # -> $OUT/idnet-client-openwrt-arm64 (linux-musl; cross-compiles from any host, no extra toolchain)
  local rid name oextra
  # shellcheck disable=SC2043 # one RID on purpose — OpenWrt is arm64-only (#387); the loop keeps the per-arch structure for future RIDs
  for rid in linux-musl-arm64; do
    case "$rid" in
      linux-musl-arm64) name="idnet-client-openwrt-arm64" ;;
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

# ---- OpenWrt client (cross-compiles from any host; musl aarch64, self-contained single file) --------
if [[ "$OPENWRT" == on ]]; then
  publish_openwrt
fi

# ---- release layout (spec #215, server names spec #234) ---------------------------------
# The canonical asset names the official feed's manifest (tools/IdNet.ReleaseManifest) lists. The Linux binary is stamped
# per RID, so a --release pass renames it; the mac/win/android names are already canonical. The server binary is
# COPIED (not renamed) to its canonical name — install-service keeps needing idnet-server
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
  for pair in "linux-x64:idnet-client-linux-x64" "linux-arm64:idnet-client-linux-arm64" "osx-arm64:idnet-client-mac" "win-x64:idnet-client-win.exe" "openwrt-arm64:idnet-client-openwrt-arm64" "server-linux-x64:idnet-server-linux-x64" "server-linux-arm64:idnet-server-linux-arm64"; do
    platform="${pair%%:*}"; name="${pair#*:}"
    [[ -f "$OUT/$name" ]] && rids="${rids:+$rids }$platform"
  done
  if [[ -f "$OUT/.release-stamp" ]]; then
    prev="$(cut -d' ' -f2- "$OUT/.release-stamp" 2>/dev/null || true)"
    for r in $prev; do [[ " $rids " == *" $r "* ]] || rids="${rids:+$rids }$r"; done
  fi
  printf '%s %s\n' "$VERSION" "$rids" > "$OUT/.release-stamp"
  echo "release layout : $OUT (v$VERSION, rids: ${rids:-none})"
fi

echo "done."
if [[ "$SELF_CONTAINED" == true ]]; then echo "standalone binaries (no .NET required on target):"; else echo "portable binaries (.NET runtime required on target):"; fi
echo "  $OUT/idnet-server"
echo "  $LINUX_BIN"
if [[ "$MACOS" == on ]]; then echo "  $OUT/idnet-client-mac                  (macOS Apple Silicon, osx-arm64)"; fi
if [[ "$WINDOWS" == on ]]; then echo "  $OUT/idnet-client-win.exe             (Windows 10/11 x64 — single file, wintun.dll embedded)"; fi
if [[ "$OPENWRT" == on ]]; then echo "  $OUT/idnet-client-openwrt-arm64        (OpenWrt 24.10+ aarch64, linux-musl-arm64)"; fi

# ---- Android APK ---------------------------------------------------------------------
# Needs: `dotnet workload install android`, JDK 17, an SDK root containing platforms/android-*.
# Auto mode skips silently (with a note) when any piece is missing; --android (or --sign-android) makes it fatal.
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
    echo "error: --android/--sign-android requested but toolchain missing (dotnet android workload / SDK with platforms/android-*)." >&2; exit 1
  else
    echo "note: Android APK skipped — install the 'android' workload + SDK platform to build it."
  fi
fi

# The newest $sdk/build-tools/<ver>/apksigner (numeric sort per dotted field — `sort -V` is not on every BSD/macOS).
find_apksigner() { # $1 = SDK root -> apksigner path on stdout; return 1 when none
  local ver
  ver="$(for d in "$1"/build-tools/*/; do if [[ -x "${d}apksigner" ]]; then basename "$d"; fi; done | sort -t. -k1,1n -k2,2n -k3,3n | tail -1)"
  [[ -n "$ver" ]] || return 1
  echo "$1/build-tools/$ver/apksigner"
}

dump_signer_diagnostics() { # $1 = refused APK, $2 = apksigner path, $3 = its verify output — a bare 'none' digest is undebuggable from CI logs without what the check actually saw
  local apk="$1" signer="$2" certs="$3" unaligned
  echo "--- signer diagnostics (refused APK: $apk, $(wc -c <"$apk") bytes) ---" >&2
  echo "apksigner: $signer ($("$signer" --version 2>&1 | head -1 || echo 'version check failed'))" >&2
  echo "java: $(java -version 2>&1 | head -1 || echo 'java not on PATH')" >&2
  echo "build-tools candidates under $sdk:" >&2
  ls -d "$sdk"/build-tools/*/ >&2 || echo "  (none)" >&2
  echo "apksigner verify --print-certs output:" >&2
  printf '%s\n' "$certs" >&2
  echo "APK files next to the refused one:" >&2
  ls -la "$(dirname "$apk")"/*.apk >&2 || true
  if command -v unzip >/dev/null 2>&1; then
    echo "signature entries in $apk:" >&2
    unzip -l "$apk" 2>/dev/null | grep -iE 'META-INF|AndroidManifest' | head -15 >&2 || echo "  (not a readable zip)" >&2
  fi
  unaligned="${apk%-Signed.apk}-Signed-Unaligned.apk"
  if [[ "$unaligned" != "$apk" && -f "$unaligned" ]]; then
    echo "pre-zipalign sibling $unaligned ($(wc -c <"$unaligned") bytes), its verify output:" >&2
    "$signer" verify --print-certs "$unaligned" 2>&1 | head -10 >&2 || true
  fi
}

verify_apk_signer() { # $1 = APK -> refuse (exit 1) a debug certificate or one other than IDNET_ANDROID_CERT_SHA256
  local signer certs want got
  signer="$(find_apksigner "$sdk")" || { echo "error: no apksigner under $sdk/build-tools/*/ — cannot verify the APK's signer (install build-tools)" >&2; return 1; }
  certs="$("$signer" verify --print-certs "$1" 2>&1)" || { printf '%s\n' "$certs" >&2; echo "error: apksigner verify rejected $1" >&2; return 1; }
  if grep -q 'CN=Android Debug' <<<"$certs"; then
    echo "error: $1 is signed with the Android DEBUG key (CN=Android Debug) although release signing was requested — refusing it" >&2
    dump_signer_diagnostics "$1" "$signer" "$certs"
    return 1
  fi
  if [[ -n "${IDNET_ANDROID_CERT_SHA256:-}" ]]; then
    want="$(printf '%s' "$IDNET_ANDROID_CERT_SHA256" | tr -d ': \t\r\n' | tr '[:upper:]' '[:lower:]')"
    # Not anchored on the "Signer #1" prefix: apksigner's own label for the line changed with build-tools 37
    # ("V3.0 Signer: certificate SHA-256 digest:" there, "Signer #1 certificate SHA-256 digest:" before), and a
    # correctly release-signed APK was refused as 'none' on a runner whose newest build-tools won the pick above.
    # The digest is what is pinned, so match the label's tail instead. "public key SHA-256 digest" stays out: it
    # names no certificate, and head -1 takes the signer's own line when both appear.
    got="$(sed -n 's/^.*certificate SHA-256 digest: *//p' <<<"$certs" | head -1 | tr -d ': \t\r\n' | tr '[:upper:]' '[:lower:]')"
    if [[ "$got" != "$want" ]]; then
      echo "error: $1 signer certificate SHA-256 is '${got:-none}', not the pinned IDNET_ANDROID_CERT_SHA256 '$want' — wrong keystore? refusing it" >&2
      dump_signer_diagnostics "$1" "$signer" "$certs"
      return 1
    fi
  fi
}

if [[ "$build_apk" == true ]]; then
  echo "==> publishing $ANDROID_PROJ -> ${OUT}/idnet-client-android.apk (SDK: $sdk, versionCode $APK_VERSION_CODE)"
  [[ -z "$APK_VERSION_NOTE" ]] || echo "$APK_VERSION_NOTE" >&2
  # Release signing (#405): every published APK must carry the ONE persistent release key, or Android refuses the next
  # update in place (STATUS_FAILURE_CONFLICT) — and uninstalling deletes the device's profile. Without the signing
  # inputs the SDK debug key signs it: fine for local sideloading, never for distribution. The passwords travel as
  # env:NAME (MSBuild reads the variable itself), which only the apk format supports — hence AndroidPackageFormats=apk.
  aextra=()
  if [[ "$APK_SIGN" == true ]]; then
    echo "    release-signed: key '$IDNET_ANDROID_KEY_ALIAS' from $APK_KEYSTORE"
    aextra+=(-p:AndroidKeyStore=true \
             -p:AndroidSigningKeyStore="$APK_KEYSTORE" \
             -p:AndroidSigningKeyAlias="$IDNET_ANDROID_KEY_ALIAS" \
             -p:AndroidSigningStorePass=env:IDNET_ANDROID_KEYSTORE_PASS \
             -p:AndroidSigningKeyPass=env:IDNET_ANDROID_KEY_PASS \
             -p:AndroidPackageFormats=apk)
  fi
  # ApplicationDisplayVersion = the APK's versionName, kept identical to the desktop binary's stamped version;
  # ApplicationVersion = its versionCode, derived from that stamp (the csproj's 1 is only the IDE default). Version=1.0
  # stays valid for AssemblyVersion; versionName carries the full stamp.
  # The manifest generator caches aggressively and ignores global property changes, so drop the per-config obj dir first.
  rm -rf "src/IdNet.Client.Droid/obj/$CONFIG"
  "$DOTNET" publish "$ANDROID_PROJ" -c "$CONFIG" --nologo \
    -p:AndroidSdkDirectory="$sdk" \
    -p:InformationalVersion="$VERSION" \
    -p:IncludeSourceRevisionInInformationalVersion=false \
    -p:ApplicationDisplayVersion="$VERSION" \
    -p:ApplicationVersion="$APK_VERSION_CODE" \
    -p:Version=1.0 \
    ${aextra[@]+"${aextra[@]}"}
  # The bin-root APK is rewritten every build; the publish/ subdir copy can be stale with deterministic timestamps.
  apk="$(find "src/IdNet.Client.Droid/bin/$CONFIG" -name '*-Signed.apk' -not -path '*/publish/*' | head -1)"
  [[ -n "$apk" ]] || { echo "error: APK not found after publish" >&2; exit 1; }
  if [[ "$APK_SIGN" == true ]]; then
    # Checked BEFORE the copy: a refused APK never reaches --out (and an older copy there is removed, not left behind).
    verify_apk_signer "$apk" || { rm -f "$OUT/idnet-client-android.apk"; exit 1; }
    cp "$apk" "$OUT/idnet-client-android.apk"
    echo "Android client (release-signed with '$IDNET_ANDROID_KEY_ALIAS', versionCode $APK_VERSION_CODE; installs update in place): $OUT/idnet-client-android.apk"
  else
    cp "$apk" "$OUT/idnet-client-android.apk"
    echo "Android client (DEBUG-signed, versionCode $APK_VERSION_CODE — not for distribution: sideload locally via adb install -r; a release-signed install refuses it as an update): $OUT/idnet-client-android.apk"
  fi
fi

echo "run:   $LINUX_BIN --config FILE ...            (Linux)"
if [[ "$MACOS" == on ]]; then echo "       $OUT/idnet-client-mac --config FILE|URL ...        (macOS; xattr -d com.apple.quarantine it after copying)"; fi
if [[ "$WINDOWS" == on ]]; then echo "       idnet-client-win.exe --config FILE|URL ...      (Win10/11, elevated — or `idnet-client-win.exe install-service`)"; fi
