#!/usr/bin/env bash
# Test for scripts/build.sh --release — the publishable release layout (spec #215 + the server artifact names of #234).
#
#   bash scripts/tests/build-release.test.sh
#
# Every case runs in a fresh sandbox: build.sh is copied to a fake repo root and PATH is prepended with a `dotnet`
# stub whose `publish` writes RID-stamped fake binaries into the -o dir, so the assertions cover the release layout
# without a real build — the canonical client AND server names, the surviving idnet-server (update-server.sh and
# install-service keep needing it), the .release-stamp RID set merged across the two Linux passes, and the OpenWrt
# client's per-arch rename. Prints PASS/FAIL per check; exits non-zero when any check fails. CI runs it (with every
# other harness) through scripts/tests/run-all.sh.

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
[ "$1" = "publish" ] || exit 0
proj="$2"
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
check "two passes: the original idnet-server survives (update-server.sh installs it)" '[ -f "$OUT/idnet-server" ]'
check "two passes: each server copy carries ITS pass RID, not the last-pass overwrite" 'grep -q "rid=linux-x64" "$OUT/idnet-server-linux-x64" && grep -q "rid=linux-arm64" "$OUT/idnet-server-linux-arm64"'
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
# The cache lives at <sandbox>/src/IdNet.Client.Windows/wintun.dll (build.sh resolves REPO_ROOT from its own copy).
# The pins are rewritten in the sandbox copy only, with sed — build.sh has no override hook by design.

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

run_win() { # $1 = case number; Windows on; $RUN_PATH overrides PATH (default: stubs first, then the host PATH)
  local n="$1"; shift
  local W="$WORK/case$n"
  env PATH="${RUN_PATH:-$W/bin:$PATH}" FAKE_LOG="$W/log" FAKE_ZIP_SRC="${FAKE_ZIP_SRC:-}" \
    "$BASH" "$W/scripts/build.sh" --no-macos --no-openwrt --no-android -r linux-x64 --version 2026.11.15.000000 --out "$W/out" "$@" \
    > "$W/stdout" 2> "$W/stderr"
  RC=$?
}

PIN_ZIP="$(sed -n 's/^WINTUN_ZIP_SHA256="\(.*\)"$/\1/p' "$REPO_ROOT/scripts/build.sh")"

# ---- W1: the download does not match the pin -> refused before unzip, nothing cached, no Windows publish ----
# build.sh checks for unzip before it downloads, so the case needs it on PATH even though the refusal precedes unzip.
if have_unzip; then
  make_win_sandbox
  W="$WORK/case$CASE"
  printf 'not the wintun zip\n' > "$W/junk"
  JUNK_SHA="$(hash_of "$W/junk")"
  FAKE_ZIP_SRC="" run_win "$CASE"
  check "wintun: hash mismatch refuses" '[ $RC -ne 0 ] && grep -q "fake curl" "$W/log"'
  check "wintun: hash mismatch refuses — stderr names the expected and the actual SHA-256" '[ -n "$PIN_ZIP" ] && grep -qi "$PIN_ZIP" "$W/stderr" && grep -qi "$JUNK_SHA" "$W/stderr"'
  check "wintun: hash mismatch refuses — no cache file, no Windows dotnet publish" '[ ! -e "$W/src/IdNet.Client.Windows/wintun.dll" ] && ! grep -q "idnet-client-win.exe" "$W/log"'
else
  echo "SKIP  wintun: hash mismatch refuses (unzip not found — build.sh requires it before the download)"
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

echo
if [ "$FAILS" -eq 0 ]; then
  echo "all build-release checks passed ($CASE cases)"
  exit 0
fi

echo "$FAILS check(s) failed"
exit 1
