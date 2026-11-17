#!/usr/bin/env bash
# Test for the server-rendered unix bootstraps src/IdNet.Server/Web/installers/install.sh (spec #215) and
# install-server.sh (spec #234).
#
#   bash scripts/tests/install-bootstrap.test.sh
#
# Each template is rendered here the way the endpoint renders it (base + OFFER_* assignments), then executed with a
# PATH prepended by fakes: uname/id/curl/sha256sum. The "artifact" is a tiny script that records how it was invoked, so
# the assertions cover the whole bootstrap contract: a matching sha256 hands over to `install-service` (with the caller's
# arguments), while a mismatch, an unsupported platform, a missing offer and a non-root run all abort before executing
# anything. The server suite mirrors it for the server template (macOS refuses — there is no server binary for it).
# Prints PASS/FAIL per check; exits non-zero when any check fails.

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
TEMPLATE="$REPO_ROOT/src/IdNet.Server/Web/installers/install.sh"
SERVER_TEMPLATE="$REPO_ROOT/src/IdNet.Server/Web/installers/install-server.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
REAL_SHA256SUM="$(command -v sha256sum)"   # resolved before the fakes shadow the name on PATH

FAILS=0
CASE=0
MARKER=""
FAKE_DIR="$WORK/fake"
mkdir -p "$FAKE_DIR"

pass() { echo "PASS  $*"; }
fail() { echo "FAIL  $*"; FAILS=$((FAILS + 1)); }
check() { if eval "$2"; then pass "$1"; else fail "$1"; fi; }

new_case() {
  CASE=$((CASE + 1))
  MARKER="$WORK/marker-$CASE"
  : > "$MARKER"
}

# ---- fakes ---------------------------------------------------------------------------------
cat > "$FAKE_DIR/uname" <<'SH'
#!/bin/sh
case "${1:-}" in
  -s) echo "${FAKE_OS:-Linux}" ;;
  -m) echo "${FAKE_ARCH:-x86_64}" ;;
  *)  echo "unknown" ;;
esac
SH
cat > "$FAKE_DIR/id" <<'SH'
#!/bin/sh
echo "${FAKE_UID:-0}"
SH
cat > "$FAKE_DIR/curl" <<'SH'
#!/bin/sh
out=""
while [ $# -gt 0 ]; do
  case "$1" in
    -o) out="$2"; shift 2 ;;
    *)  shift ;;
  esac
done
[ -n "$out" ] || { echo "fake curl: no -o" >&2; exit 2; }
cp "${FAKE_ARTIFACT:?}" "$out"
SH
cat > "$FAKE_DIR/sha256sum" <<'SH'
#!/bin/sh
echo "${FAKE_HASH:?}  $1"
SH
chmod +x "$FAKE_DIR"/*
PATH="$FAKE_DIR:$PATH"

# ---- artifact + renderer -------------------------------------------------------------------
ARTIFACT="$WORK/idnet-client"
cat > "$ARTIFACT" <<'SH'
#!/bin/sh
printf '%s\n' "$*" >> "${MARKER:?}"
exit 0
SH
chmod +x "$ARTIFACT"
ARTIFACT_HASH="$("$REAL_SHA256SUM" "$ARTIFACT" | cut -d' ' -f1)"

# render BASE + OFFERS into a runnable script (the endpoint's substitution)
render() { # $1 = output, $2 = OFFERS block, $3 = base
  local out="$1" offers="$2" base="$3" line
  local base_q="'$base'"
  : > "$out"
  while IFS= read -r line; do
    case "$line" in
      *'{{BASE}}'*) line="${line//\{\{BASE\}\}/$base_q}" ;;
      '{{OFFERS}}') line="$offers" ;;
    esac
    printf '%s\n' "$line" >> "$out"
  done < "$TEMPLATE"
}

offer_linux() { # $1 = version, $2 = url, $3 = sha
  cat <<EOF
OFFER_LINUX_X64_VERSION='$1'
OFFER_LINUX_X64_URL='$2'
OFFER_LINUX_X64_SHA256='$3'
EOF
}

offer_server() { # $1 = version, $2 = url, $3 = sha (x64 only — the arm64 offer stays at the template default)
  cat <<EOF
OFFER_SERVER_LINUX_X64_VERSION='$1'
OFFER_SERVER_LINUX_X64_URL='$2'
OFFER_SERVER_LINUX_X64_SHA256='$3'
EOF
}

run_script() { # $1 = rendered, rest = arguments; sets OUT/ERR/RC
  OUT="$(MARKER="$MARKER" FAKE_ARTIFACT="$ARTIFACT" FAKE_HASH="$FAKE_HASH" FAKE_OS="$FAKE_OS" FAKE_ARCH="$FAKE_ARCH" FAKE_UID="$FAKE_UID" \
        sh "$1" "${@:2}" 2>"$WORK/stderr")"
  RC=$?
  ERR="$(cat "$WORK/stderr")"
}

# ---- cases ---------------------------------------------------------------------------------
new_case
FAKE_HASH="$ARTIFACT_HASH" FAKE_OS=Linux FAKE_ARCH=x86_64 FAKE_UID=0
render "$WORK/ok.sh" "$(offer_linux '2026.11.15.160000' 'https://vpn.example.com/downloads/2026.11.15.160000/idnet-client-linux-x64' "$ARTIFACT_HASH")" "https://vpn.example.com/downloads/"
run_script "$WORK/ok.sh" --join 'https://vpn.example.com/join/abc'
check "matching sha256 runs install-service with the caller's arguments" '[ $RC -eq 0 ] && grep -qx "install-service --join https://vpn.example.com/join/abc" "$MARKER"'
check "a successful run reports the version and platform" 'printf "%s" "$OUT" | grep -q "installing idnet v2026.11.15.160000 for linux-x64"'

new_case
FAKE_HASH="$(printf '0%.0s' $(seq 1 64))" FAKE_OS=Linux FAKE_ARCH=x86_64 FAKE_UID=0
render "$WORK/mismatch.sh" "$(offer_linux '2026.11.15.160000' 'https://vpn.example.com/downloads/2026.11.15.160000/idnet-client-linux-x64' "$ARTIFACT_HASH")" "https://vpn.example.com/downloads/"
run_script "$WORK/mismatch.sh"
check "a sha256 mismatch aborts before executing anything" '[ $RC -ne 0 ] && [ ! -s "$MARKER" ] && printf "%s" "$ERR" | grep -q "checksum mismatch"'

new_case
FAKE_HASH="$ARTIFACT_HASH" FAKE_OS=FreeBSD FAKE_ARCH=amd64 FAKE_UID=0
render "$WORK/unsupported.sh" "$(offer_linux '2026.11.15.160000' 'https://x/downloads/v/f' "$ARTIFACT_HASH")" "https://x/downloads/"
run_script "$WORK/unsupported.sh"
check "an unsupported OS aborts" '[ $RC -ne 0 ] && [ ! -s "$MARKER" ] && printf "%s" "$ERR" | grep -q "not supported"'

new_case
FAKE_HASH="$ARTIFACT_HASH" FAKE_OS=Linux FAKE_ARCH=aarch64 FAKE_UID=0
render "$WORK/nooffer.sh" "$(offer_linux '2026.11.15.160000' 'https://x/downloads/v/f' "$ARTIFACT_HASH")" "https://x/downloads/"
run_script "$WORK/nooffer.sh"
check "a platform with no published offer aborts" '[ $RC -ne 0 ] && [ ! -s "$MARKER" ] && printf "%s" "$ERR" | grep -q "no idnet client is published"'

new_case
FAKE_HASH="$ARTIFACT_HASH" FAKE_OS=Linux FAKE_ARCH=x86_64 FAKE_UID=1000
render "$WORK/nonroot.sh" "$(offer_linux '2026.11.15.160000' 'https://x/downloads/v/f' "$ARTIFACT_HASH")" "https://x/downloads/"
run_script "$WORK/nonroot.sh"
check "a non-root run aborts before downloading anything" '[ $RC -ne 0 ] && [ ! -s "$MARKER" ] && printf "%s" "$ERR" | grep -q "needs root"'

# ---- second suite: the server bootstrap (spec #234) ---------------------------------------------------------
TEMPLATE="$SERVER_TEMPLATE"

new_case
FAKE_HASH="$ARTIFACT_HASH" FAKE_OS=Linux FAKE_ARCH=x86_64 FAKE_UID=0
render "$WORK/srv_ok.sh" "$(offer_server '2026.11.15.160000' 'https://vpn.example.com/downloads/2026.11.15.160000/idnet-server-linux-x64' "$ARTIFACT_HASH")" "https://vpn.example.com/downloads/"
run_script "$WORK/srv_ok.sh" --web-port 8753 --dry-run
check "server: matching sha256 hands over to install-service with the caller's arguments" '[ $RC -eq 0 ] && grep -qx "install-service --web-port 8753 --dry-run" "$MARKER"'
check "server: a successful run reports the version and platform" 'printf "%s" "$OUT" | grep -q "installing idnet server v2026.11.15.160000 for server-linux-x64"'

new_case
FAKE_HASH="$(printf '0%.0s' $(seq 1 64))" FAKE_OS=Linux FAKE_ARCH=x86_64 FAKE_UID=0
render "$WORK/srv_mismatch.sh" "$(offer_server '2026.11.15.160000' 'https://vpn.example.com/downloads/2026.11.15.160000/idnet-server-linux-x64' "$ARTIFACT_HASH")" "https://vpn.example.com/downloads/"
run_script "$WORK/srv_mismatch.sh"
check "server: a sha256 mismatch aborts before executing anything" '[ $RC -ne 0 ] && [ ! -s "$MARKER" ] && printf "%s" "$ERR" | grep -q "checksum mismatch"'

new_case
FAKE_HASH="$ARTIFACT_HASH" FAKE_OS=Darwin FAKE_ARCH=arm64 FAKE_UID=0
render "$WORK/srv_macos.sh" "$(offer_server '2026.11.15.160000' 'https://x/downloads/v/f' "$ARTIFACT_HASH")" "https://x/downloads/"
run_script "$WORK/srv_macos.sh"
check "server: macOS aborts with a manual-install pointer" '[ $RC -ne 0 ] && [ ! -s "$MARKER" ] && printf "%s" "$ERR" | grep -q "not supported" && printf "%s" "$ERR" | grep -q "https://x/downloads/"'

new_case
FAKE_HASH="$ARTIFACT_HASH" FAKE_OS=Linux FAKE_ARCH=aarch64 FAKE_UID=0
render "$WORK/srv_nooffer.sh" "$(offer_server '2026.11.15.160000' 'https://x/downloads/v/f' "$ARTIFACT_HASH")" "https://x/downloads/"
run_script "$WORK/srv_nooffer.sh"
check "server: a platform with no published offer aborts" '[ $RC -ne 0 ] && [ ! -s "$MARKER" ] && printf "%s" "$ERR" | grep -q "no idnet server is published"'

new_case
FAKE_HASH="$ARTIFACT_HASH" FAKE_OS=Linux FAKE_ARCH=x86_64 FAKE_UID=1000
render "$WORK/srv_nonroot.sh" "$(offer_server '2026.11.15.160000' 'https://x/downloads/v/f' "$ARTIFACT_HASH")" "https://x/downloads/"
run_script "$WORK/srv_nonroot.sh"
check "server: a non-root run aborts before downloading anything" '[ $RC -ne 0 ] && [ ! -s "$MARKER" ] && printf "%s" "$ERR" | grep -q "needs root"'

echo
if [ "$FAILS" -eq 0 ]; then
  echo "all bootstrap checks passed ($CASE cases)"
  exit 0
fi

echo "$FAILS check(s) failed"
exit 1
