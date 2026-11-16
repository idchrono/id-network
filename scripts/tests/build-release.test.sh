#!/usr/bin/env bash
# Test for scripts/build.sh --release — the publishable release layout (spec #215 + the server artifact names of #234).
#
#   bash scripts/tests/build-release.test.sh
#
# Every case runs in a fresh sandbox: build.sh is copied to a fake repo root and PATH is prepended with a `dotnet`
# stub whose `publish` writes RID-stamped fake binaries into the -o dir, so the assertions cover the release layout
# without a real build — the canonical client AND server names, the surviving idnet-server (update-server.sh and
# install-service keep needing it), and the .release-stamp RID set merged across the two Linux passes.
# Prints PASS/FAIL per check; exits non-zero when any check fails.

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
  *) echo "fake dotnet: unexpected project '$proj'" >&2; exit 1 ;;
esac
printf 'fake %s rid=%s\n' "$name" "$rid" > "$out/$name"
echo "fake publish $name rid=$rid -> $out/$name" >> "${FAKE_LOG:-/dev/null}"
STUB
  chmod +x "$W/bin/dotnet"
}

run_build() { # $1 = case number, rest = build.sh args
  local n="$1"; shift
  local W="$WORK/case$n"
  env PATH="$W/bin:$PATH" FAKE_LOG="$W/log" \
    bash "$W/scripts/build.sh" --no-macos --no-windows --no-android --version 2026.11.15.000000 --out "$W/out" "$@" > "$W/stdout" 2> "$W/stderr"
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
check "two passes: .release-stamp merged the client + server-linux-* keys across the passes" 'for k in linux-x64 linux-arm64 server-linux-x64 server-linux-arm64; do [[ " $(cut -d" " -f2- "$OUT/.release-stamp") " == *" $k "* ]] || exit 1; done'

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

echo
if [ "$FAILS" -eq 0 ]; then
  echo "all build-release checks passed ($CASE cases)"
  exit 0
fi

echo "$FAILS check(s) failed"
exit 1
