#!/usr/bin/env bash
# Test for the build/reuse decisions of scripts/deploy-client-node.sh and scripts/deploy-server.sh —
# spec #202: what gets rebuilt, what the reuse markers say, and exactly which bytes are uploaded.
#
#   bash scripts/tests/deploy-build.test.sh
#
# Every case runs in a fresh sandbox: a copy of the deploy scripts as a temp repo root (so the SUT's
# REPO_ROOT lands inside the sandbox), with scripts/build.sh replaced by a stub that logs its argv and
# emits call-unique bytes per product. PATH is PREPENDED with fakes: `git` (answers rev-parse/status
# from env, can simulate "no git"), `ssh` (answers the id/uname/systemd/health probes, logs the rest),
# `rsync` (logs uploads; copies uploaded binaries into remote/ so assertions read what arrived on the
# target). Real coreutils + jq stay on PATH; the server staging path needs jq (the scripts do too) —
# without it the server cases SKIP rather than fail. Prints PASS/FAIL per check; exits non-zero when
# any check fails.
#
# Cases: C1-C4 client-node reuse marker (dirty/no-git rebuild, clean reuse, RID mismatch, marker
# hygiene); S1-S5 server per-RID stash + honest pre-seed (arm64 target reuses pass B, narrowed
# CLIENT_RIDS never pre-seeds a wrong RID, x64 target reuses pass A, dirty rebuilds without markers,
# release stamp only for a clean key).

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
FAILS=0
CASE=0
REV=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa   # fake clean HEAD rev (40 hex)

# make_sandbox NAME — build an isolated repo root; prints its path.
make_sandbox() {
  CASE=$((CASE + 1))
  local W="$WORK/$1"
  mkdir -p "$W/bin" "$W/scripts" "$W/artifacts" "$W/remote"
  cp "$REPO_ROOT/scripts/deploy-client-node.sh" "$REPO_ROOT/scripts/deploy-server.sh" \
     "$REPO_ROOT/scripts/install-service-linux.sh" "$W/scripts/"

  cat > "$W/bin/ssh" <<'SSH'
#!/bin/sh
echo "ssh $*" >> "$FAKE_LOG"
for a in "$@"; do
  case "$a" in
    *"id -un"*) echo root; exit 0 ;;
    *"uname -m"*) echo "$FAKE_ARCH"; exit 0 ;;
    *"systemctl is-active"*) echo active; exit 0 ;;
  esac
done
exit 0
SSH

  cat > "$W/bin/rsync" <<'RSYNC'
#!/bin/sh
echo "rsync $*" >> "$FAKE_LOG"
case "$*" in *--version*) echo "rsync  version 3.2.7  protocol version 31"; exit 0 ;; esac
last=""
for a in "$@"; do last="$a"; done
case "$last" in
  *:*) for a in "$@"; do
         case "$a" in -*) continue ;; ssh) continue ;; *:*) continue ;; esac
         [ "$a" = "$last" ] && continue
         [ -f "$a" ] || continue
         case "$(basename "$a")" in
           idnet-server|idnet-client-linux*) cp "$a" "$FAKE_REMOTE/$(basename "$a")" ;;
         esac
       done ;;
esac
exit 0
RSYNC

  cat > "$W/bin/git" <<'GIT'
#!/bin/sh
[ -n "${FAKE_NOGIT:-}" ] && exit 1
case "$*" in
  *"rev-parse HEAD"*) echo "$FAKE_REV"; exit 0 ;;
  *"status --porcelain"*) [ -n "${FAKE_DIRTY:-}" ] && echo " M src/x.cs"; exit 0 ;;
esac
exit 0
GIT

  cat > "$W/scripts/build.sh" <<'BUILD'
#!/usr/bin/env bash
echo "build.sh $*" >> "$BUILD_LOG"
rid=linux-x64 out=""
while [ $# -gt 0 ]; do
  case "$1" in
    -r) rid="$2"; shift 2 ;;
    --out) out="$2"; shift 2 ;;
    *) shift ;;
  esac
done
[ -n "$out" ] || out="$(cd "$(dirname "$0")/.." && pwd)/artifacts"
mkdir -p "$out"
n=$(( $(wc -l < "$BUILD_LOG") ))
printf 'build#%s rid=%s server\n' "$n" "$rid" > "$out/idnet-server"
printf 'build#%s rid=%s client\n' "$n" "$rid" > "$out/idnet-client-linux"
case "$*" in *--no-macos*)   ;; *) printf mac > "$out/idnet-client-mac" ;; esac
case "$*" in *--no-windows*) ;; *) printf win > "$out/idnet-client-win.exe" ;; esac
exit 0
BUILD

  chmod +x "$W"/bin/* "$W"/scripts/*.sh
  echo "$W"
}

# run_sut W SCRIPT ARGS... — deploy script under the fakes; CASE_* env selects git/rids state.
run_sut() {
  local W="$1" script="$2"; shift 2
  BUILD_LOG="$W/build.log" FAKE_LOG="$W/ssh.log" FAKE_REMOTE="$W/remote" \
  FAKE_ARCH="$CASE_ARCH" FAKE_REV="$CASE_REV" FAKE_DIRTY="$CASE_DIRTY" FAKE_NOGIT="$CASE_NOGIT" \
  CLIENT_RIDS="$CASE_RIDS" \
  PATH="$W/bin:$PATH" bash "$W/scripts/$script" "$@" > "$W/out" 2> "$W/err"
}

check() {
  local id="$1" msg="$2"; shift 2
  if "$@" >/dev/null 2>&1; then
    echo "PASS  $id $msg"
  else
    echo "FAIL  $id $msg"
    FAILS=$((FAILS + 1))
  fi
}

# default per-case knobs (each run_sut call inherits until changed)
CASE_ARCH=x86_64 CASE_REV="$REV" CASE_DIRTY="" CASE_NOGIT="" CASE_RIDS=""

# ---- C: deploy-client-node.sh ----------------------------------------------------------

# C1 dirty tree + stale binary, host arch == target RID → rebuild target-only, no marker
CASE_ARCH=x86_64 CASE_DIRTY=" M x"
W=$(make_sandbox c1); echo STALE > "$W/artifacts/idnet-client-linux"
run_sut "$W" deploy-client-node.sh testhost
check C1 rebuild-once        test "$(grep -c '^build.sh' "$W/build.log")" = 1
check C1 target-only-flags   grep -q -- '-r linux-x64 --no-macos --no-windows --no-android' "$W/build.log"
check C1 fresh-bytes-shipped test "$(cat "$W/remote/idnet-client-linux")" = "build#1 rid=linux-x64 client"
check C1 no-marker-dirty     test ! -e "$W/artifacts/.idnet-client.built"

# C2 clean HEAD, matching marker → reuse, zero builds, seeded bytes uploaded
CASE_DIRTY=""
W=$(make_sandbox c2)
echo OLD > "$W/artifacts/idnet-client-linux"
printf 'linux-x64 %s\n' "$CASE_REV" > "$W/artifacts/.idnet-client.built"
run_sut "$W" deploy-client-node.sh testhost
check C2 no-build            test ! -e "$W/build.log"
check C2 reuse-line          grep -q -- '-- reusing idnet-client-linux binary for linux-x64' "$W/out"
check C2 seeded-bytes-shipped test "$(cat "$W/remote/idnet-client-linux")" = OLD

# C3 marker RID ≠ target RID (stale cross-RID binary) → rebuild for the target, marker rewritten
W=$(make_sandbox c3)
echo OLD > "$W/artifacts/idnet-client-linux"
printf 'linux-arm64 %s\n' "$CASE_REV" > "$W/artifacts/.idnet-client.built"
run_sut "$W" deploy-client-node.sh testhost
check C3 rebuild             test "$(grep -c '^build.sh' "$W/build.log")" = 1
check C3 marker-rewritten    test "$(cat "$W/artifacts/.idnet-client.built")" = "linux-x64 $CASE_REV"
check C3 fresh-bytes-shipped test "$(cat "$W/remote/idnet-client-linux")" = "build#1 rid=linux-x64 client"

# C4 no git at all → build, never write a marker
CASE_NOGIT=1 CASE_REV=""
W=$(make_sandbox c4); echo OLD > "$W/artifacts/idnet-client-linux"
run_sut "$W" deploy-client-node.sh testhost
check C4 builds-without-git  test "$(grep -c '^build.sh' "$W/build.log")" = 1
check C4 no-marker           test ! -e "$W/artifacts/.idnet-client.built"
CASE_NOGIT="" CASE_REV="$REV"

# ---- S: deploy-server.sh (staging path needs jq) ----------------------------------------

if ! command -v jq >/dev/null 2>&1; then
  echo "SKIP  S1-S5 (jq not installed — the deploy scripts require it too)"
else
  # S1 aarch64 target, clean, default CLIENT_RIDS → pass A + pass B only; pass B's server reused
  CASE_ARCH=aarch64
  W=$(make_sandbox s1)
  run_sut "$W" deploy-server.sh testhost
  check S1 two-builds-only     test "$(wc -l < "$W/build.log")" = 2
  check S1 passA-keeps-mac-win bash -c "! head -1 '$W/build.log' | grep -q -- --no-macos"
  check S1 passB-arm64         bash -c "sed -n 2p '$W/build.log' | grep -q -- '-r linux-arm64 --no-macos --no-windows'"
  check S1 per-rid-stashes     bash -c "ls '$W'/artifacts/release-*/.server.linux-x64 '$W'/artifacts/release-*/.server.linux-arm64 >/dev/null"
  check S1 marker-is-arm64     bash -c "grep -q '^linux-arm64 $CASE_REV$' '$W/artifacts/.idnet-server.built'"
  check S1 deploy-reuses-arm64 grep -q -- '-- reusing idnet-server binary for linux-arm64' "$W/out"
  check S1 server-B-bytes      test "$(cat "$W/remote/idnet-server")" = "build#2 rid=linux-arm64 server"
  CASE_ARCH=x86_64

  # S2 CLIENT_RIDS=linux-arm64, x86_64 target, clean → NO wrong-RID pre-seed; deploy builds x64
  CASE_RIDS="linux-arm64"
  W=$(make_sandbox s2)
  run_sut "$W" deploy-server.sh testhost
  check S2 staging-is-passB    bash -c "head -1 '$W/build.log' | grep -q -- '-r linux-arm64 --no-macos --no-windows'"
  check S2 deploy-builds-x64   bash -c "tail -1 '$W/build.log' | grep -q -- '-r linux-x64 --no-macos --no-windows --no-android'"
  check S2 deploy-build-plain  bash -c "! tail -1 '$W/build.log' | grep -q -- --out"
  check S2 no-reuse-line       bash -c "! grep -q -- '-- reusing idnet-server' '$W/out'"
  check S2 server-x64-bytes    test "$(cat "$W/remote/idnet-server")" = "build#2 rid=linux-x64 server"
  CASE_RIDS=""

  # S3 x86_64 target, clean, default CLIENT_RIDS → pass A's stash pre-seeded, no third build
  W=$(make_sandbox s3)
  run_sut "$W" deploy-server.sh testhost
  check S3 two-builds-only     test "$(wc -l < "$W/build.log")" = 2
  check S3 reuses-linux-x64    grep -q -- '-- reusing idnet-server binary for linux-x64' "$W/out"
  check S3 server-A-bytes      test "$(cat "$W/remote/idnet-server")" = "build#1 rid=linux-x64 server"

  # S4 dirty → no pre-seed, deploy rebuilds, no markers/stamp written
  CASE_DIRTY=" M x"
  W=$(make_sandbox s4)
  run_sut "$W" deploy-server.sh testhost
  check S4 three-builds        test "$(wc -l < "$W/build.log")" = 3
  check S4 deploy-target-only  bash -c "tail -1 '$W/build.log' | grep -q -- '-r linux-x64 --no-macos --no-windows --no-android'"
  check S4 no-reuse-line       bash -c "! grep -q -- '-- reusing idnet-server' '$W/out'"
  check S4 no-server-marker    test ! -e "$W/artifacts/.idnet-server.built"
  check S4 no-release-stamp    test ! -e "$W/artifacts/.release-stamp"
  CASE_DIRTY=""

  # S5 clean → the release stamp IS recorded (the reuse-happy path stays intact)
  W=$(make_sandbox s5)
  run_sut "$W" deploy-server.sh testhost
  check S5 stamp-recorded      test -e "$W/artifacts/.release-stamp"
fi

echo
if [[ $FAILS -gt 0 ]]; then echo "$FAILS CHECK(S) FAILED"; else echo "ALL PASS"; fi
exit $((FAILS > 0))
