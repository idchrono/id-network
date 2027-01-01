#!/usr/bin/env bash
# Test for scripts/build.sh --release — the publishable release layout (spec #215 + the server artifact names of #234).
#
#   bash scripts/tests/build-release.test.sh
#
# Every case runs in a fresh sandbox: build.sh is copied to a fake repo root and PATH is prepended with a `dotnet`
# stub whose `publish` writes RID-stamped fake binaries into the -o dir, so the assertions cover the release layout
# without a real build — the canonical client AND server names, the surviving idnet-server (install-service keeps
# needing it), the .release-stamp RID set merged across the two Linux passes, and the OpenWrt
# client's per-arch rename. The Android cases (A1-A6, spec #405) add a fake SDK (platforms/android-36 + a scripted
# build-tools/36.0.0/apksigner) and drive the APK block: release-signing inputs, the versionCode derived from the stamp,
# the post-publish signer check, the debug-signed fallback, and A6's --sign-android without --android and no Android
# SDK -> fatal, no APK. Prints PASS/FAIL per check; exits non-zero when any
# check fails. CI runs it (with every other harness) through scripts/tests/run-all.sh.

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
FAILS=0
CASE=0
RC=0

pass() { echo "PASS  $*"; }
fail() { echo "FAIL  $*"; FAILS=$((FAILS + 1)); }
check() { if eval "$2"; then pass "$1"; else fail "$1"; fi; }

make_sandbox() {
  CASE=$((CASE + 1))
  local W="$WORK/case$CASE"
  mkdir -p "$W/scripts" "$W/bin" "$W/out"
  cp "$REPO_ROOT/scripts/build.sh" "$W/scripts/"
  : > "$W/log"

  cat > "$W/bin/dotnet" <<'STUB'
#!/bin/sh
# Fake dotnet: `publish <proj> … -o <out> … -r <rid>` writes a RID-stamped fake binary named for the project.
# `workload list` names the android workload; the Droid project's publish logs its arguments (and whether the env:
# passwords MSBuild would read are set — never their values) and writes a fake *-Signed.apk where the real one lands.
if [ "$1" = "workload" ] && [ "$2" = "list" ]; then
  echo "android                    36.1.2/10.0.100        SDK 10.0.100"
  exit 0
fi
[ "$1" = "publish" ] || exit 0
proj="$2"
case "$proj" in
  *IdNet.Client.Droid.csproj)
    echo "fake publish android args: $*" >> "${FAKE_LOG:-/dev/null}"
    if [ -n "${IDNET_ANDROID_KEYSTORE_PASS:-}" ] && [ "${IDNET_ANDROID_KEY_PASS:-}" = "$IDNET_ANDROID_KEYSTORE_PASS" ]; then
      echo "fake publish android env: key pass = store pass" >> "${FAKE_LOG:-/dev/null}"
    fi
    mkdir -p src/IdNet.Client.Droid/bin/Release/net10.0-android
    printf 'fake apk\n' > src/IdNet.Client.Droid/bin/Release/net10.0-android/network.idnet.app-Signed.apk
    exit 0 ;;
esac
shift 2
out=""
rid=""
while [ $# -gt 0 ]; do
  case "$1" in
    -o) out="$2"; shift 2 ;;
    -r) rid="$2"; shift 2 ;;
    *) shift ;;
  esac
done
[ -n "$out" ] || { echo "fake dotnet: publish without -o" >&2; exit 1; }
case "$proj" in
  *IdNet.Server.csproj)           name=idnet-server ;;
  *IdNet.Client.Linux.csproj)     name=idnet-client-linux ;;
  *IdNet.Client.Mac.csproj)       name=idnet-client-mac ;;
  *IdNet.Client.Windows.csproj)   name=idnet-client-win.exe ;;
  *IdNet.Client.OpenWrt.csproj)   name=idnet-client-openwrt ;;
  *) echo "fake dotnet: unexpected project '$proj'" >&2; exit 1 ;;
esac
printf 'fake %s rid=%s\n' "$name" "$rid" > "$out/$name"
echo "fake publish $name rid=$rid -> $out/$name" >> "${FAKE_LOG:-/dev/null}"
STUB
  chmod +x "$W/bin/dotnet"
}

run_build() { # $1 = case number, rest = build.sh args; the Linux passes alone — every cross-compiled client is off
  local n="$1"; shift
  local W="$WORK/case$n"
  env PATH="$W/bin:$PATH" FAKE_LOG="$W/log" \
    bash "$W/scripts/build.sh" --no-macos --no-windows --no-openwrt --no-android --version 2026.11.15.000000 --out "$W/out" "$@" > "$W/stdout" 2> "$W/stderr"
  RC=$?
}

# ---- C1: two Linux passes into one dir — server copies + stamp merge ------------------------------------
make_sandbox
OUT="$WORK/case$CASE/out"
run_build "$CASE" --release -r linux-x64
check "two passes: linux-x64 pass succeeds" '[ $RC -eq 0 ]'
run_build "$CASE" --release -r linux-arm64
check "two passes: linux-arm64 pass succeeds" '[ $RC -eq 0 ]'
check "two passes: canonical server copies next to the client names" '[ -f "$OUT/idnet-server-linux-x64" ] && [ -f "$OUT/idnet-server-linux-arm64" ] && [ -f "$OUT/idnet-client-linux-x64" ] && [ -f "$OUT/idnet-client-linux-arm64" ]'
check "two passes: the original idnet-server survives (install-service installs it)" '[ -f "$OUT/idnet-server" ]'
check "two passes: each server copy carries ITS pass RID, not the last-pass overwrite" 'grep -q "rid=linux-x64" "$OUT/idnet-server-linux-x64" && grep -q "rid=linux-arm64" "$OUT/idnet-server-linux-arm64"'
# shellcheck disable=SC2034 # read by the check's eval string below — shellcheck does not scan eval'd text
stamp="$(cut -d' ' -f1 "$OUT/.release-stamp")"
check "two passes: .release-stamp carries the pinned version" '[ "$stamp" = "2026.11.15.000000" ]'
check "two passes: .release-stamp merged the client + server-linux-* keys across the passes" '( for k in linux-x64 linux-arm64 server-linux-x64 server-linux-arm64; do [[ " $(cut -d" " -f2- "$OUT/.release-stamp") " == *" $k "* ]] || exit 1; done )'

# ---- C2: a single Linux pass — presence check adds only what the dir carries ------------------------------
make_sandbox
OUT="$WORK/case$CASE/out"
run_build "$CASE" --release -r linux-x64
check "single pass: succeeds" '[ $RC -eq 0 ]'
check "single pass: stamp lists linux-x64 + server-linux-x64 and nothing absent from the dir" '[[ "$(cut -d" " -f2- "$OUT/.release-stamp")" == "linux-x64 server-linux-x64" ]]'

# ---- C3: a foreign RID gets no canonical server copy and says so ------------------------------------------
make_sandbox
OUT="$WORK/case$CASE/out"
run_build "$CASE" --release -r osx-arm64
check "foreign RID: succeeds" '[ $RC -eq 0 ]'
check "foreign RID: no canonical server name minted, idnet-server stays" '[ ! -f "$OUT/idnet-server-osx-arm64" ] && [ -f "$OUT/idnet-server" ]'
check "foreign RID: says there is no canonical server name for the RID" 'grep -q "no canonical server name for RID .osx-arm64" "$WORK/case$CASE/stderr"'
check "foreign RID: stamp carries no server keys" '! grep -q "server-linux" "$OUT/.release-stamp"'

# ---- C4: the OpenWrt client rides a release pass (#380; arm64-only since #387) ----------------------------
# The musl publish lands as idnet-client-openwrt and is renamed to the per-arch name the manifest tool's canonical table
# expects; the stamp gains its key. run_build turns OpenWrt off, so this case calls build.sh with it left on.
make_sandbox
OUT="$WORK/case$CASE/out"
W="$WORK/case$CASE"
env PATH="$W/bin:$PATH" FAKE_LOG="$W/log" \
  bash "$W/scripts/build.sh" --no-macos --no-windows --no-android --version 2026.11.15.000000 --out "$OUT" --release -r linux-x64 \
  > "$W/stdout" 2> "$W/stderr"
RC=$?
check "openwrt: the pass succeeds" '[ $RC -eq 0 ]'
check "openwrt: the musl arm64 build carries its canonical per-arch name, not the project name" '[ -f "$OUT/idnet-client-openwrt-arm64" ] && [ ! -e "$OUT/idnet-client-openwrt" ] && grep -q "rid=linux-musl-arm64" "$OUT/idnet-client-openwrt-arm64"'
check "openwrt: the stamp carries the openwrt-arm64 key" '[[ " $(cut -d" " -f2- "$OUT/.release-stamp") " == *" openwrt-arm64 "* ]]'

# ---- wintun cases (spec #320): the Windows pass, offline — a `curl` stub serves $FAKE_ZIP_SRC (or junk bytes) ------
# Two cache tiers, one per run: with IDNET_WINTUN_CACHE_DIR set (the #652 host-persistent tier the workflows pin)
# build.sh checks <that dir>/wintun.dll and seeds it after a verified download; unset, it checks the in-tree
# <sandbox>/src/IdNet.Client.Windows/wintun.dll (build.sh resolves REPO_ROOT from its own copy). run_win pins the
# tier per run — in-tree by default, the env tier only where WIN_ENV says so — so a host-pinned variable never
# decides a case's tier. The pins are rewritten in the sandbox copy only, with sed — build.sh has no hook by design.

hash_of() { # $1 = file -> lowercase hex SHA-256 (the test's own tool; the "no hash tool" case narrows only build.sh's PATH)
  if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi
}

have_python() { command -v python3 >/dev/null 2>&1 && python3 -I -c 'import zipfile' >/dev/null 2>&1; }

have_unzip() { command -v unzip >/dev/null 2>&1; }

make_win_sandbox() { # make_sandbox + the cache dir + a curl stub that logs each fetch and serves $FAKE_ZIP_SRC
  make_sandbox
  local W="$WORK/case$CASE"
  mkdir -p "$W/src/IdNet.Client.Windows"
  cat > "$W/bin/curl" <<'STUB'
#!/bin/sh
# Fake curl: `-o <file> <url>` writes $FAKE_ZIP_SRC (or junk bytes when unset) to <file>; never touches the network.
out=""
while [ $# -gt 0 ]; do
  case "$1" in
    -o) out="$2"; shift 2 ;;
    *) shift ;;
  esac
done
echo "fake curl -> $out" >> "${FAKE_LOG:-/dev/null}"
if [ -n "${FAKE_ZIP_SRC:-}" ]; then cat "$FAKE_ZIP_SRC" > "$out"; else printf 'not the wintun zip\n' > "$out"; fi
STUB
  chmod +x "$W/bin/curl"
}

make_fake_zip() { # $1 = dir -> $1/wintun.zip laid out like the real one: wintun/bin/{amd64,arm64}/wintun.dll
  printf 'fake amd64 wintun dll\n' > "$1/amd64.dll"
  printf 'fake arm64 wintun dll\n' > "$1/arm64.dll"
  python3 -I -c '
import sys, zipfile
d = sys.argv[1]
with zipfile.ZipFile(d + "/wintun.zip", "w") as z:
    z.write(d + "/amd64.dll", "wintun/bin/amd64/wintun.dll")
    z.write(d + "/arm64.dll", "wintun/bin/arm64/wintun.dll")
' "$1"
}

pin_hashes() { # $1 = case number, $2 = zip sha256, $3 = dll sha256 -> rewrite both pins in the sandbox build.sh
  local f="$WORK/case$1/scripts/build.sh"
  sed -e "s/^WINTUN_ZIP_SHA256=.*/WINTUN_ZIP_SHA256=\"$2\"/" -e "s/^WINTUN_DLL_SHA256=.*/WINTUN_DLL_SHA256=\"$3\"/" "$f" > "$f.new" \
    && mv "$f.new" "$f"
}

WIN_ENV=()   # extra env for the Windows-pass runs (IDNET_WINTUN_CACHE_DIR=... for the #652 host-cache cases) — reset per case

run_win() { # $1 = case number; Windows on; $RUN_PATH overrides PATH (default: stubs first, then the host PATH)
  local n="$1"; shift
  local W="$WORK/case$n"
  # The cache tier is pinned per run, never inherited from the host: the empty assignment puts every case on the
  # in-tree tier unless WIN_ENV overrides it with its own IDNET_WINTUN_CACHE_DIR (the env-tier cases) — a
  # workflow-pinned host cache (#652) leaking in would short-circuit the download the cases exist to test.
  env PATH="${RUN_PATH:-$W/bin:$PATH}" FAKE_LOG="$W/log" FAKE_ZIP_SRC="${FAKE_ZIP_SRC:-}" \
    IDNET_WINTUN_CACHE_DIR= \
    ${WIN_ENV[@]+"${WIN_ENV[@]}"} \
    "$BASH" "$W/scripts/build.sh" --no-macos --no-openwrt --no-android -r linux-x64 --version 2026.11.15.000000 --out "$W/out" "$@" \
    > "$W/stdout" 2> "$W/stderr"
  RC=$?
}

# shellcheck disable=SC2034 # read by the W1 check's eval string below — shellcheck does not scan eval'd text
PIN_ZIP="$(sed -n 's/^WINTUN_ZIP_SHA256="\(.*\)"$/\1/p' "$REPO_ROOT/scripts/build.sh")"

# ---- W1: the download does not match the pin -> refused before unzip, nothing cached, no Windows publish ----
# build.sh checks for unzip before it downloads, so the case needs it on PATH even though the refusal precedes unzip.
if have_unzip; then
  make_win_sandbox
  W="$WORK/case$CASE"
  printf 'not the wintun zip\n' > "$W/junk"
  # shellcheck disable=SC2034 # read by the W1 check's eval string below — shellcheck does not scan eval'd text
  JUNK_SHA="$(hash_of "$W/junk")"
  FAKE_ZIP_SRC="" run_win "$CASE"
  check "wintun: hash mismatch refuses" '[ $RC -ne 0 ] && grep -q "fake curl" "$W/log"'
  check "wintun: hash mismatch refuses — stderr names the expected and the actual SHA-256" '[ -n "$PIN_ZIP" ] && grep -qi "$PIN_ZIP" "$W/stderr" && grep -qi "$JUNK_SHA" "$W/stderr"'
  check "wintun: hash mismatch refuses — no cache file, no Windows dotnet publish" '[ ! -e "$W/src/IdNet.Client.Windows/wintun.dll" ] && ! grep -q "idnet-client-win.exe" "$W/log"'
else
  echo "SKIP  wintun: hash mismatch refuses (unzip not found — build.sh requires it before the download)"
fi

# ---- W1b: a host-pinned IDNET_WINTUN_CACHE_DIR (#652) never leaks into the in-tree cases — run_win pins the ----
# tier per run, so a warm cache entry that matches the pin cannot short-circuit the download W1 exists to test. ----
if ! have_unzip; then
  echo "SKIP  wintun: host cache tier never leaks (unzip not found — build.sh requires it before the download)"
elif have_python; then
  make_win_sandbox
  W="$WORK/case$CASE"
  make_fake_zip "$W"
  pin_hashes "$CASE" "$(hash_of "$W/wintun.zip")" "$(hash_of "$W/amd64.dll")"
  mkdir -p "$W/hostcache"
  cp "$W/amd64.dll" "$W/hostcache/wintun.dll" # a "warm host" whose entry matches the pin — the leak's perfect storm
  export IDNET_WINTUN_CACHE_DIR="$W/hostcache" # what the release workflow's job-level pin leaves in the environment
  FAKE_ZIP_SRC="" run_win "$CASE"
  unset IDNET_WINTUN_CACHE_DIR
  check "wintun: a host-pinned cache never leaks into the in-tree cases" '[ $RC -ne 0 ] && grep -q "fake curl" "$W/log" && [ ! -e "$W/src/IdNet.Client.Windows/wintun.dll" ]'
else
  echo "SKIP  wintun: host cache tier never leaks (python3 not found — needed to build the fake zip)"
fi

# ---- W2: a zip matching the pin installs exactly its bin/amd64/wintun.dll ---------------------------------
if ! have_unzip; then
  echo "SKIP  wintun: verified zip installs the amd64 dll (unzip not found — needed to unpack the fake zip)"
elif have_python; then
  make_win_sandbox
  W="$WORK/case$CASE"
  make_fake_zip "$W"
  pin_hashes "$CASE" "$(hash_of "$W/wintun.zip")" "$(hash_of "$W/amd64.dll")"
  FAKE_ZIP_SRC="$W/wintun.zip" run_win "$CASE"
  check "wintun: verified zip installs the amd64 dll" '[ $RC -eq 0 ] && cmp -s "$W/amd64.dll" "$W/src/IdNet.Client.Windows/wintun.dll"'
  check "wintun: verified zip installs the amd64 dll — then the Windows client is published" 'grep -q "fake publish idnet-client-win.exe rid=win-x64" "$W/log"'
else
  echo "SKIP  wintun: verified zip installs the amd64 dll (python3 not found — needed to build the fake zip)"
fi

# ---- W3: a cache that does not match the DLL pin is deleted and re-fetched; a matching one is reused --------
if ! have_unzip; then
  echo "SKIP  wintun: stale cache is re-fetched (unzip not found — needed to unpack the fake zip)"
elif have_python; then
  make_win_sandbox
  W="$WORK/case$CASE"
  make_fake_zip "$W"
  pin_hashes "$CASE" "$(hash_of "$W/wintun.zip")" "$(hash_of "$W/amd64.dll")"
  printf 'stale unverified wintun dll\n' > "$W/src/IdNet.Client.Windows/wintun.dll"
  FAKE_ZIP_SRC="$W/wintun.zip" run_win "$CASE"
  check "wintun: stale cache is re-fetched" '[ $RC -eq 0 ] && grep -q "does not match the pinned SHA-256" "$W/stderr" && [ "$(grep -c "fake curl" "$W/log")" -eq 1 ] && cmp -s "$W/amd64.dll" "$W/src/IdNet.Client.Windows/wintun.dll"'
  FAKE_ZIP_SRC="$W/wintun.zip" run_win "$CASE"
  check "wintun: stale cache is re-fetched — the now-verified cache is reused without a download" '[ $RC -eq 0 ] && [ "$(grep -c "fake curl" "$W/log")" -eq 1 ]'
else
  echo "SKIP  wintun: stale cache is re-fetched (python3 not found — needed to build the fake zip)"
fi

# ---- W3b (#652): the env-pinned cache tier — a stale entry is deleted and never reused, re-fetched exactly once, ----
# the verified re-fetch seeds the cache dir, and the next run reuses it with no download.
if ! have_unzip; then
  echo "SKIP  wintun: stale env cache is re-fetched (unzip not found — needed to unpack the fake zip)"
elif have_python; then
  make_win_sandbox
  W="$WORK/case$CASE"
  make_fake_zip "$W"
  pin_hashes "$CASE" "$(hash_of "$W/wintun.zip")" "$(hash_of "$W/amd64.dll")"
  mkdir -p "$W/cache"
  printf 'stale unverified wintun dll\n' > "$W/cache/wintun.dll"
  WIN_ENV=(IDNET_WINTUN_CACHE_DIR="$W/cache")
  FAKE_ZIP_SRC="$W/wintun.zip" run_win "$CASE"
  check "wintun: stale env cache is deleted, never reused, and re-fetched exactly once" '[ $RC -eq 0 ] && grep -q "does not match the pinned SHA-256" "$W/stderr" && [ "$(grep -c "fake curl" "$W/log")" -eq 1 ] && cmp -s "$W/amd64.dll" "$W/src/IdNet.Client.Windows/wintun.dll"'
  check "wintun: stale env cache is re-fetched — the verified re-fetch seeds the cache dir" '[ -f "$W/cache/wintun.dll" ] && cmp -s "$W/amd64.dll" "$W/cache/wintun.dll"'
  FAKE_ZIP_SRC="$W/wintun.zip" run_win "$CASE"
  check "wintun: stale env cache is re-fetched — the now-verified cache is reused without a download" '[ $RC -eq 0 ] && [ "$(grep -c "fake curl" "$W/log")" -eq 1 ]'
  WIN_ENV=()
else
  echo "SKIP  wintun: stale env cache is re-fetched (python3 not found — needed to build the fake zip)"
fi

# ---- W7 (#652): IDNET_WINTUN_CACHE_DIR pointing at a populated, hash-matching cache -> zero downloads, cached DLL ----
if ! have_unzip; then
  echo "SKIP  wintun: populated env cache fetches nothing (unzip not found — needed to unpack the fake zip)"
elif have_python; then
  make_win_sandbox
  W="$WORK/case$CASE"
  make_fake_zip "$W"
  pin_hashes "$CASE" "$(hash_of "$W/wintun.zip")" "$(hash_of "$W/amd64.dll")"
  mkdir -p "$W/cache"
  cp "$W/amd64.dll" "$W/cache/wintun.dll"
  WIN_ENV=(IDNET_WINTUN_CACHE_DIR="$W/cache")
  FAKE_ZIP_SRC="$W/wintun.zip" run_win "$CASE"
  check "wintun: populated env cache — zero downloads (the fake-curl log carries no fetch)" '[ $RC -eq 0 ] && ! grep -q "fake curl" "$W/log"'
  check "wintun: populated env cache — the cached, verified DLL is installed and the Windows client published" 'cmp -s "$W/amd64.dll" "$W/src/IdNet.Client.Windows/wintun.dll" && grep -q "fake publish idnet-client-win.exe rid=win-x64" "$W/log"'
  WIN_ENV=()
else
  echo "SKIP  wintun: populated env cache fetches nothing (python3 not found — needed to build the fake zip)"
fi

# ---- W8 (#652): populate-then-reuse end to end — a fresh verified download seeds the (not-yet-existing) cache dir, ----
# and a second build run in the same sandbox fetches nothing.
if ! have_unzip; then
  echo "SKIP  wintun: populate-then-reuse (unzip not found — needed to unpack the fake zip)"
elif have_python; then
  make_win_sandbox
  W="$WORK/case$CASE"
  make_fake_zip "$W"
  pin_hashes "$CASE" "$(hash_of "$W/wintun.zip")" "$(hash_of "$W/amd64.dll")"
  WIN_ENV=(IDNET_WINTUN_CACHE_DIR="$W/cache")   # the dir does not exist yet — build.sh creates it after the download
  FAKE_ZIP_SRC="$W/wintun.zip" run_win "$CASE"
  check "wintun: fresh verified download seeds the cache dir with the verified DLL" '[ $RC -eq 0 ] && [ "$(grep -c "fake curl" "$W/log")" -eq 1 ] && [ -f "$W/cache/wintun.dll" ] && cmp -s "$W/amd64.dll" "$W/cache/wintun.dll"'
  FAKE_ZIP_SRC="$W/wintun.zip" run_win "$CASE"
  check "wintun: populate-then-reuse — the second run fetches nothing" '[ $RC -eq 0 ] && [ "$(grep -c "fake curl" "$W/log")" -eq 1 ]'
  check "wintun: populate-then-reuse — the second run still installs the verified DLL" 'cmp -s "$W/amd64.dll" "$W/src/IdNet.Client.Windows/wintun.dll"'
  WIN_ENV=()
else
  echo "SKIP  wintun: populate-then-reuse (python3 not found — needed to build the fake zip)"
fi

# ---- W4: no sha256sum and no shasum on PATH -> the fetch fails closed --------------------------------------
# PATH = only the sandbox bin: the stubs plus wrappers exec'ing the host tools build.sh uses — never a hash tool.
# build.sh only checks that unzip is present (it fails closed on hashing before running it), so a host without unzip
# gets a stub that fails if it is ever invoked, and the case still runs.
make_win_sandbox
W="$WORK/case$CASE"
for tool in dirname mktemp find grep cp rm cut tr cat; do
  path="$(command -v "$tool")" || { fail "wintun: no hash tool fails closed — host lacks '$tool'"; continue; }
  printf '#!/bin/sh\nexec "%s" "$@"\n' "$path" > "$W/bin/$tool"
  chmod +x "$W/bin/$tool"
done
if have_unzip; then
  printf '#!/bin/sh\nexec "%s" "$@"\n' "$(command -v unzip)" > "$W/bin/unzip"
else
  printf '#!/bin/sh\necho "unzip stub: not expected to run" >&2\nexit 1\n' > "$W/bin/unzip"
fi
chmod +x "$W/bin/unzip"
FAKE_ZIP_SRC="" RUN_PATH="$W/bin" run_win "$CASE"
check "wintun: no hash tool fails closed" '[ $RC -ne 0 ] && grep -q "sha256sum" "$W/stderr" && grep -q "shasum" "$W/stderr"'
check "wintun: no hash tool fails closed — no cache file, no Windows dotnet publish" '[ ! -e "$W/src/IdNet.Client.Windows/wintun.dll" ] && ! grep -q "idnet-client-win.exe" "$W/log"'

# ---- W5/W6 (spec #575): the wget fallback — bounded invocation, verified install, and fail-closed --------------
# PATH = only the sandbox bin: the stubs plus wrappers exec'ing the host tools build.sh needs, and never a real
# `curl` — the `command -v curl` probe fails and the wget fallback runs. build.sh checks for unzip before it
# downloads, so the wrapper set needs the host's unzip and a hash tool for the success path.
make_wget_sandbox() { # make_win_sandbox with the curl stub removed, host-tool wrappers added, and a logging wget stub
  make_win_sandbox
  local W="$WORK/case$CASE"
  rm -f "$W/bin/curl"
  local tool path
  for tool in dirname mktemp find grep cp rm mv cut tr cat sed sha256sum shasum unzip; do
    path="$(command -v "$tool")" || continue
    printf '#!/bin/sh\nexec "%s" "$@"\n' "$path" > "$W/bin/$tool"
    chmod +x "$W/bin/$tool"
  done
  cat > "$W/bin/wget" <<'STUB'
#!/bin/sh
# Fake wget: logs every argument; `-O <file> <url>` writes $FAKE_ZIP_SRC (or junk bytes when unset) to <file>;
# IDNET_FAKE_WGET_FAIL=1 exits 1 first — what a wget whose timeouts elapsed does. Never touches the network.
echo "fake wget $*" >> "${FAKE_LOG:-/dev/null}"
[ -n "${IDNET_FAKE_WGET_FAIL:-}" ] && exit 1
out=""
while [ $# -gt 0 ]; do
  case "$1" in
    -O) out="$2"; shift 2 ;;
    *) shift ;;
  esac
done
if [ -n "${FAKE_ZIP_SRC:-}" ]; then cat "$FAKE_ZIP_SRC" > "$out"; else printf 'not the wintun zip\n' > "$out"; fi
STUB
  chmod +x "$W/bin/wget"
}

# ---- W5: no curl on PATH, wget serves the fake verified zip -> the fallback installs the amd64 dll, with bounds ----
if ! have_unzip; then
  echo "SKIP  wintun: wget fallback installs the verified zip (unzip not found — build.sh requires it before the download)"
elif have_python; then
  make_wget_sandbox
  W="$WORK/case$CASE"
  make_fake_zip "$W"
  pin_hashes "$CASE" "$(hash_of "$W/wintun.zip")" "$(hash_of "$W/amd64.dll")"
  FAKE_ZIP_SRC="$W/wintun.zip" RUN_PATH="$W/bin" run_win "$CASE"
  check "wintun: wget fallback (no curl on PATH) installs the amd64 dll" '[ $RC -eq 0 ] && cmp -s "$W/amd64.dll" "$W/src/IdNet.Client.Windows/wintun.dll"'
  check "wintun: wget fallback carries the bounds — --connect-timeout=30 --read-timeout=30 --tries=2" 'grep -q "fake wget -q --connect-timeout=30 --read-timeout=30 --tries=2 " "$W/log"'
  check "wintun: wget fallback — then the Windows client is published" 'grep -q "fake publish idnet-client-win.exe rid=win-x64" "$W/log"'
else
  echo "SKIP  wintun: wget fallback installs the verified zip (python3 not found — needed to build the fake zip)"
fi

# ---- W6: no curl on PATH, the wget stub exits non-zero -> the build fails closed with the download error ----------
if ! have_unzip; then
  echo "SKIP  wintun: wget failure fails closed (unzip not found — build.sh requires it before the download)"
else
  make_wget_sandbox
  W="$WORK/case$CASE"
  export IDNET_FAKE_WGET_FAIL=1   # run_win's env passes the exported variable through to the stub
  FAKE_ZIP_SRC="" RUN_PATH="$W/bin" run_win "$CASE"
  unset IDNET_FAKE_WGET_FAIL
  check "wintun: wget failure fails closed with the download error" '[ $RC -ne 0 ] && grep -q "failed to download" "$W/stderr"'
  check "wintun: wget failure — no cache file, no Windows dotnet publish" '[ ! -e "$W/src/IdNet.Client.Windows/wintun.dll" ] && ! grep -q "idnet-client-win.exe" "$W/log"'
fi

# ---- Android cases (spec #405): release signing, versionCode, the signer check, the debug fallback ------------------
# A fake SDK under the sandbox (ANDROID_HOME) holds platforms/android-36 and a scripted build-tools/36.0.0/apksigner
# whose `verify --print-certs` reports the release certificate (FAKE_CERT=release, default) or the SDK debug one
# (FAKE_CERT=debug). Every run starts from a clean signing environment: the host's IDNET_ANDROID_* never leak in.

RELEASE_SHA="3f1c0de5a7b9e2d4c6f8a0b1c2d3e4f5a6b7c8d9e0f1a2b3c4d5e6f7a8b9c0d1"
OTHER_SHA="0000000000000000000000000000000000000000000000000000000000000001"
RELEASE_SHA_COLONS="$(printf '%s' "$RELEASE_SHA" | tr 'a-f' 'A-F' | sed 's/../&:/g; s/:$//')"   # keytool's own spelling
SECRET="s3cr3t-Pa55-405-never-printed"

make_android_sandbox() { # make_sandbox + the fake SDK + a keystore file (its bytes are never read: the fake dotnet signs)
  make_sandbox
  local W="$WORK/case$CASE"
  mkdir -p "$W/sdk/platforms/android-36" "$W/sdk/build-tools/36.0.0"
  cat > "$W/sdk/build-tools/36.0.0/apksigner" <<STUB
#!/bin/sh
# Fake apksigner: \`verify --print-certs <apk>\` prints the signer FAKE_CERT names — release (default), debug, or
# v3release: build-tools 37.0.0's spelling ("V3.0 Signer:" lines, no Verifies/Number-of-signers block).
echo "fake apksigner \$*" >> "\${FAKE_LOG:-/dev/null}"
if [ "\${FAKE_CERT:-release}" = v3release ]; then
  echo "V3.0 Signer: certificate DN: CN=idnet release"
  echo "V3.0 Signer: certificate SHA-256 digest: $RELEASE_SHA"
  echo "V3.0 Signer: certificate SHA-1 digest: 0123456789abcdef0123456789abcdef01234567"
  exit 0
fi
if [ "\${FAKE_CERT:-release}" = debug ]; then
  echo "Signer #1 certificate DN: CN=Android Debug, O=Android, C=US"
  echo "Signer #1 certificate SHA-256 digest: 6bb0dff90c1e2d3f4a5b6c7d8e9f0a1b2c3d4e5f6a7b8c9d0e1f2a3bdea771af"
else
  echo "Signer #1 certificate DN: CN=idnet release"
  echo "Signer #1 certificate SHA-256 digest: $RELEASE_SHA"
fi
echo "Signer #1 certificate SHA-1 digest: 0123456789abcdef0123456789abcdef01234567"
STUB
  chmod +x "$W/sdk/build-tools/36.0.0/apksigner"
  printf 'fake keystore\n' > "$W/idnet-release.p12"
}

ANDROID_ENV=()
run_android() { # $1 = case number, rest = build.sh args; ANDROID_ENV = the signing inputs (NAME=value words) for this run
  local n="$1"; shift
  local W="$WORK/case$n"
  env -u IDNET_ANDROID_KEYSTORE -u IDNET_ANDROID_KEY_ALIAS -u IDNET_ANDROID_KEYSTORE_PASS -u IDNET_ANDROID_KEY_PASS \
      -u IDNET_ANDROID_CERT_SHA256 -u ANDROID_SDK_ROOT \
      PATH="$W/bin:$PATH" FAKE_LOG="$W/log" ANDROID_HOME="$W/sdk" ${ANDROID_ENV[@]+"${ANDROID_ENV[@]}"} \
    bash "$W/scripts/build.sh" --no-macos --no-windows --no-openwrt --release -r linux-x64 --out "$W/out" "$@" \
    > "$W/stdout" 2> "$W/stderr"
  # shellcheck disable=SC2034 # RC is the global the A-case checks read in their eval strings
  RC=$?
}

signing_env() { # $1 = case dir -> ANDROID_ENV = every signing input, the pin in keytool's colon/uppercase spelling
  ANDROID_ENV=(IDNET_ANDROID_KEYSTORE="$1/idnet-release.p12" IDNET_ANDROID_KEY_ALIAS=idnet-release
               IDNET_ANDROID_KEYSTORE_PASS="$SECRET" IDNET_ANDROID_CERT_SHA256="$RELEASE_SHA_COLONS")
}

has_arg() { grep "fake publish android args:" "$1/log" | grep -qF -- " $2"; }   # $1 = case dir, $2 = one exact argument
no_publish() { ! grep -q "fake publish" "$1/log"; }                              # nothing at all was published
version_code() { sed -n 's/.*-p:ApplicationVersion=\([0-9][0-9]*\).*/\1/p' "$1/log" | tail -1; }

# ---- A1: every signing input + --sign-android -> the MSBuild signing properties, versionCode, no password anywhere ---
make_android_sandbox
W="$WORK/case$CASE"
signing_env "$W"
run_android "$CASE" --android --sign-android --version 2026.12.21.0620
check "A1 signed: the release build succeeds and the APK lands in --out" '[ $RC -eq 0 ] && [ -f "$W/out/idnet-client-android.apk" ]'
check "A1 signed: the Droid publish gets the keystore, alias and env: password properties" 'has_arg "$W" "-p:AndroidKeyStore=true" && has_arg "$W" "-p:AndroidSigningKeyStore=$W/idnet-release.p12" && has_arg "$W" "-p:AndroidSigningKeyAlias=idnet-release" && has_arg "$W" "-p:AndroidSigningStorePass=env:IDNET_ANDROID_KEYSTORE_PASS" && has_arg "$W" "-p:AndroidSigningKeyPass=env:IDNET_ANDROID_KEY_PASS"'
check "A1 signed: apk package format and versionCode 1591580 from the stamp" 'has_arg "$W" "-p:AndroidPackageFormats=apk" && has_arg "$W" "-p:ApplicationVersion=1591580"'
check "A1 signed: the key password defaults to the keystore password (exported for MSBuild)" 'grep -q "fake publish android env: key pass = store pass" "$W/log"'
check "A1 signed: the password value is in none of stdout, stderr or the logged arguments" '! grep -qF "$SECRET" "$W/stdout" && ! grep -qF "$SECRET" "$W/stderr" && ! grep -qF "$SECRET" "$W/log"'
check "A1 signed: the signer check ran and the output says release-signed" 'grep -q "fake apksigner verify --print-certs" "$W/log" && grep -q "release-signed" "$W/stdout"'

# ---- A2: --sign-android with an input missing, or a keystore that is no readable file -> refused before any publish --
make_android_sandbox
W="$WORK/case$CASE"
ANDROID_ENV=()
run_android "$CASE" --android --sign-android --version 2026.12.21.0620
check "A2 missing: no signing input at all is refused, naming every missing one, nothing published" '[ $RC -ne 0 ] && grep -q "IDNET_ANDROID_KEYSTORE " "$W/stderr" && grep -q "IDNET_ANDROID_KEY_ALIAS" "$W/stderr" && grep -q "IDNET_ANDROID_KEYSTORE_PASS" "$W/stderr" && no_publish "$W"'
signing_env "$W"
ANDROID_ENV=("${ANDROID_ENV[0]}" "${ANDROID_ENV[2]}")   # the alias left out
: > "$W/log"
run_android "$CASE" --android --sign-android --version 2026.12.21.0620
check "A2 missing: a missing alias is refused, naming it, nothing published" '[ $RC -ne 0 ] && grep -q "missing: IDNET_ANDROID_KEY_ALIAS" "$W/stderr" && no_publish "$W"'
: > "$W/log"
run_android "$CASE" --android --version 2026.12.21.0620
check "A2 missing: some but not all inputs are refused even without --sign-android, nothing published" '[ $RC -ne 0 ] && grep -q "missing: IDNET_ANDROID_KEY_ALIAS" "$W/stderr" && no_publish "$W"'
signing_env "$W"
ANDROID_ENV[0]="IDNET_ANDROID_KEYSTORE=$W/no-such.p12"
: > "$W/log"
run_android "$CASE" --android --sign-android --version 2026.12.21.0620
check "A2 missing: a keystore path that does not exist is refused, nothing published" '[ $RC -ne 0 ] && grep -q "IDNET_ANDROID_KEYSTORE .*no-such.p12.* is not a readable file" "$W/stderr" && no_publish "$W"'
mkdir -p "$W/a-dir.p12"
ANDROID_ENV[0]="IDNET_ANDROID_KEYSTORE=$W/a-dir.p12"
: > "$W/log"
run_android "$CASE" --android --sign-android --version 2026.12.21.0620
check "A2 missing: a keystore path that is a directory is refused, nothing published" '[ $RC -ne 0 ] && grep -q "is not a readable file" "$W/stderr" && no_publish "$W"'

# ---- A3: versionCode from the stamp — monotonic across a year end, seconds dropped, a non-stamp only unsigned --------
make_android_sandbox
W="$WORK/case$CASE"
ANDROID_ENV=()
run_android "$CASE" --android --version 2026.12.31.2359
# shellcheck disable=SC2034 # read by the A3 check's eval string below — shellcheck does not scan eval'd text
code_a="$(version_code "$W")"
: > "$W/log"
run_android "$CASE" --android --version 2027.01.01.0000
# shellcheck disable=SC2034 # read by the A3 check's eval string below — shellcheck does not scan eval'd text
code_b="$(version_code "$W")"
check "A3 versionCode: 2026.12.31.2359 is lower than 2027.01.01.0000" '[ -n "$code_a" ] && [ -n "$code_b" ] && [ "$code_a" -lt "$code_b" ]'
: > "$W/log"
run_android "$CASE" --android --version 2026.12.21.062059
check "A3 versionCode: the local stamp 2026.12.21.062059 yields 1591580 (seconds dropped)" '[ $RC -eq 0 ] && [ "$(version_code "$W")" = 1591580 ]'
signing_env "$W"
: > "$W/log"
run_android "$CASE" --android --sign-android --version dev
check "A3 versionCode: --version dev with --sign-android is refused before any publish" '[ $RC -ne 0 ] && grep -q "dev" "$W/stderr" && no_publish "$W"'
ANDROID_ENV=()
: > "$W/log"
run_android "$CASE" --android --version dev
check "A3 versionCode: --version dev without --sign-android builds with versionCode 1 and a note" '[ $RC -eq 0 ] && [ "$(version_code "$W")" = 1 ] && grep -q "versionCode 1" "$W/stderr"'

# ---- A4: the signer check — a debug certificate or a digest other than the pin -> refused, no APK in --out ----------
make_android_sandbox
W="$WORK/case$CASE"
signing_env "$W"
ANDROID_ENV+=(FAKE_CERT=debug)
run_android "$CASE" --android --sign-android --version 2026.12.21.0620
check "A4 signer: a CN=Android Debug signer is refused and leaves no APK in --out" '[ $RC -ne 0 ] && grep -q "CN=Android Debug" "$W/stderr" && [ ! -e "$W/out/idnet-client-android.apk" ]'
signing_env "$W"
ANDROID_ENV[3]="IDNET_ANDROID_CERT_SHA256=$OTHER_SHA"
printf 'stale apk from an earlier run\n' > "$W/out/idnet-client-android.apk"
: > "$W/log"
run_android "$CASE" --android --sign-android --version 2026.12.21.0620
check "A4 signer: a SHA-256 other than the pin is refused and leaves no APK in --out (an older one removed)" '[ $RC -ne 0 ] && grep -q "$RELEASE_SHA" "$W/stderr" && grep -q "$OTHER_SHA" "$W/stderr" && [ ! -e "$W/out/idnet-client-android.apk" ]'

# ---- A4b: build-tools 37.0.0 spells the signer lines "V3.0 Signer:" and omits the Verifies block — the pin check ----
# reads the digest by its label tail, so a release-signed APK passes on the new apksigner too (the runner image's
# newest build-tools wins find_apksigner, and the old "Signer #1"-anchored parse refused a correctly signed APK).
make_android_sandbox
W="$WORK/case$CASE"
signing_env "$W"
ANDROID_ENV+=(FAKE_CERT=v3release)
run_android "$CASE" --android --sign-android --version 2026.12.21.0620
check "A4b v3.0-format signer: the build succeeds and the APK lands in --out" '[ $RC -eq 0 ] && [ -f "$W/out/idnet-client-android.apk" ] && grep -q "release-signed" "$W/stdout"'

# ---- A5: no signing inputs (the PR release-build job, local builds) -> a debug-signed APK that says so --------------
make_android_sandbox
W="$WORK/case$CASE"
ANDROID_ENV=()
run_android "$CASE" --android --version 2026.12.21.0620
check "A5 debug: the build succeeds with the APK in --out" '[ $RC -eq 0 ] && [ -f "$W/out/idnet-client-android.apk" ]'
check "A5 debug: no signing properties, still the stamp versionCode" '! has_arg "$W" "-p:AndroidKeyStore=true" && ! grep -q "AndroidSigning" "$W/log" && has_arg "$W" "-p:ApplicationVersion=1591580"'
check "A5 debug: it prints that the APK is debug-signed and not for distribution" 'grep -q "DEBUG-signed" "$W/stdout" && grep -q "not for distribution" "$W/stdout"'

# ---- A6: --sign-android without --android and no Android toolchain -> fatal, not an auto-mode skip -----------------
# The SDK's platforms/ is removed and HOME points into the sandbox, so no host SDK ($HOME/Android…) is found either.
make_android_sandbox
W="$WORK/case$CASE"
rm -rf "$W/sdk/platforms"
signing_env "$W"
ANDROID_ENV+=(HOME="$W")
run_android "$CASE" --sign-android --version 2026.12.21.0620
check "A6 no toolchain: --sign-android alone exits non-zero naming the missing toolchain, no APK published" '[ $RC -ne 0 ] && grep -q "toolchain missing" "$W/stderr" && ! grep -q "fake publish android" "$W/log" && [ ! -e "$W/out/idnet-client-android.apk" ]'

echo
if [ "$FAILS" -eq 0 ]; then
  echo "all build-release checks passed ($CASE cases)"
  exit 0
fi

echo "$FAILS check(s) failed"
exit 1
