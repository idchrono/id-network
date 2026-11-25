#!/usr/bin/env bash
# Test for scripts/update-server.sh — the thin one-command transport that builds a release, copies it to the host and
# runs the product's `install-service` / `publish-release` there.
#
#   bash scripts/tests/update-server.test.sh
#
# Every case runs in a fresh sandbox: the SUT is copied to a temp repo root together with a stubbed scripts/build.sh,
# and PATH is prepended with fakes for `ssh` and `rsync`. The fakes log their argv (and the ssh stdin, for the token
# path), so the assertions cover the command contract — build flags per RID, the upload target, the remote
# install/publish commands and their order, the token never in argv, --no-clients and the dry run, and the spec #236
# post-publish prune (the staged top-level files are deleted on the host by explicit name, except idnet-server,
# idnet-server.prev and .release-stamp; the local artifacts/release-* dir is removed) with --keep-stage disabling both. Prints PASS/FAIL per check; exits non-zero when any check fails.

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
FAILS=0
CASE=0
LOG=""
STDIN_LOG=""
OUT=""
RC=0

pass() { echo "PASS  $*"; }
fail() { echo "FAIL  $*"; FAILS=$((FAILS + 1)); }
check() { if eval "$2"; then pass "$1"; else fail "$1"; fi; }

make_sandbox() {
  CASE=$((CASE + 1))
  local W="$WORK/case$CASE"
  mkdir -p "$W/scripts" "$W/bin" "$W/artifacts"
  cp "$REPO_ROOT/scripts/update-server.sh" "$W/scripts/"
  LOG="$W/log"
  STDIN_LOG="$W/stdin"
  : > "$LOG"
  : > "$STDIN_LOG"
  OUT="$W/artifacts/release-test"

  cat > "$W/scripts/build.sh" <<'BUILD'
#!/bin/sh
echo "build $*" >> "$FAKE_LOG"
out=""
while [ $# -gt 0 ]; do
  case "$1" in --out) out="$2"; shift 2 ;; *) shift ;; esac
done
mkdir -p "$out"
: > "$out/idnet-server"
: > "$out/idnet-client-linux-x64"
printf '%s linux-x64\n' "2026.11.15.000000" > "$out/.release-stamp"
# FAKE_STAGE_EXTRA: ':'-separated extra staged paths (relative to the staging dir) for the prune cases.
IFS=:
for p in ${FAKE_STAGE_EXTRA:-}; do
  mkdir -p "$out/$(dirname "$p")"
  : > "$out/$p"
done
BUILD
  chmod +x "$W/scripts/build.sh"

  cat > "$W/bin/ssh" <<'SSH'
#!/bin/sh
echo "ssh $*" >> "$FAKE_LOG"
case "$*" in
  *"id -un"*) echo "${FAKE_USER:-root}"; exit 0 ;;
  *"uname -m"*) echo "${FAKE_ARCH:-x86_64}"; exit 0 ;;
  *"command -v systemctl"*) exit 0 ;;
  *"sudo -n true"*) exit 0 ;;
  *"systemctl is-active"*) echo active; exit 0 ;;
esac
if [ ! -t 0 ]; then cat >> "$FAKE_STDIN_LOG"; fi
exit 0
SSH
  cat > "$W/bin/rsync" <<'RSYNC'
#!/bin/sh
echo "rsync $*" >> "$FAKE_LOG"
exit 0
RSYNC
  chmod +x "$W/bin"/*
}

# run_sut [env assignments] -- script args are passed after the first four: case number then args
run_sut() { # $1 = case number, $2 = extra env (possibly empty), rest = script args
  local n="$1" env="$2"; shift 2
  local W="$WORK/case$n"
  OUT="$W/artifacts/release-test"
  # shellcheck disable=SC2086
  env $env PATH="$W/bin:$PATH" FAKE_LOG="$LOG" FAKE_STDIN_LOG="$STDIN_LOG" \
    bash "$W/scripts/update-server.sh" --version 2026.11.15.000000 --out "$OUT" "$@" > "$W/stdout" 2> "$W/stderr"
  RC=$?
}

# ---- C1: dry run prints the plan and changes nothing ------------------------------------------
make_sandbox
run_sut "$CASE" "" -n root@vps
check "dry run: succeeds" '[ $RC -eq 0 ]'
check "dry run: prints install-service and publish-release" 'grep -q "install-service" "$WORK/case$CASE/stdout" && grep -q "publish-release" "$WORK/case$CASE/stdout"'
check "dry run: builds nothing" '! grep -q "^build " "$LOG"'
check "dry run: copies nothing" '! grep -q "^rsync " "$LOG"'
check "dry run: prints the exact-name prune it would run" "grep -qF \"+ ssh root@vps cd '/opt/idnet' && rm -f -- <each staged top-level file except idnet-server, idnet-server.prev, .release-stamp>\" '$WORK/case$CASE/stdout'"

# ---- C2: happy path — build, upload, install, publish ----------------------------------------
make_sandbox
run_sut "$CASE" "" root@vps
check "happy: succeeds" '[ $RC -eq 0 ]'
check "happy: build uses --release for the target RID" 'grep -q "^build -r linux-x64 .*--release.*--version 2026.11.15.000000" "$LOG"'
check "happy: uploads the staging dir to /opt/idnet" "grep -q '^rsync .*${OUT}/\. root@vps:/opt/idnet/' '$LOG'"
check "happy: backs up the installed binary before the update" 'grep -q "cp -f /usr/local/bin/idnet-server" "$LOG"'
check "happy: runs install-service from the staging dir" "grep -q \"cd '/opt/idnet' && ./idnet-server install-service\" '$LOG'"
check "happy: publishes the release" "grep -q \"cd '/opt/idnet' && ./idnet-server publish-release '/opt/idnet'\" '$LOG'"
check "happy: install runs before publish" "[ \"\$(grep -n 'install-service' '$LOG' | head -1 | cut -d: -f1)\" -lt \"\$(grep -n 'publish-release' '$LOG' | head -1 | cut -d: -f1)\" ]"

# ---- C3: --no-clients skips the publish and the cross builds ---------------------------------
make_sandbox
run_sut "$CASE" "" root@vps --no-clients
check "no-clients: succeeds" '[ $RC -eq 0 ]'
check "no-clients: builds without the macOS/Windows cross artifacts" 'grep -q "^build .*--no-windows" "$LOG"'
check "no-clients: never publishes" '! grep -q "publish-release" "$LOG"'
check "no-clients: says it skipped" 'grep -q "skipping publish-release" "$WORK/case$CASE/stdout"'
check "no-clients: no publish means no remote prune" '! grep -qF "rm -f --" "$LOG"'
check "no-clients: keeps the local staging dir" '[ -d "$OUT" ]'

# ---- C4: --force + install flags reach the remote command ------------------------------------
make_sandbox
run_sut "$CASE" "" root@vps --force --web-port 8787 --trust-proxy 10.0.0.0/8
check "force: install-service gets --force and the flags" "grep -q \"install-service --force --web-port 8787 --trust-proxy 10.0.0.0/8\" '$LOG'"

# ---- C5: the token travels over ssh stdin, never in the remote argv ---------------------------
make_sandbox
run_sut "$CASE" "" root@vps --web-token tok-9f3a
check "token: asks install-service to read stdin" 'grep -q "install-service --web-token-stdin" "$LOG"'
check "token: the value never appears in an argv line" '! grep -q "9f3a" "$LOG"'
check "token: the value arrives on stdin" 'grep -qx "tok-9f3a" "$STDIN_LOG"'

# ---- C6: an arm64 host builds and installs the arm64 server ----------------------------------
make_sandbox
run_sut "$CASE" "FAKE_ARCH=aarch64" root@vps
check "arm64: succeeds" '[ $RC -eq 0 ]'
check "arm64: builds the linux-arm64 server" 'grep -q "^build -r linux-arm64 .*--release" "$LOG"'

# ---- C7: usage errors ------------------------------------------------------------------------
make_sandbox
bash "$WORK/case$CASE/scripts/update-server.sh" --bogus vps >/dev/null 2>&1; rc_bad=$?
bash "$WORK/case$CASE/scripts/update-server.sh" >/dev/null 2>&1; rc_missing=$?
check "usage: unknown option exits 2" '[ "$rc_bad" -eq 2 ]'
check "usage: missing target exits 2" '[ "$rc_missing" -eq 2 ]'
bash "$WORK/case$CASE/scripts/update-server.sh" --dry-run >/dev/null 2> "$WORK/case$CASE/stderr"; rc_dry=$?
check "usage: --dry-run without a target exits 2 naming the target" '[ "$rc_dry" -eq 2 ] && grep -qF "the target (user@host or an ssh alias) is required" "$WORK/case$CASE/stderr" && ! grep -q "command not found" "$WORK/case$CASE/stderr"'
run_sut "$CASE" "" root@vps --web-host 0.0.0.0
check "usage: --web-host is gone from the CLI" '[ $RC -eq 2 ] && grep -qE "unknown option .*--web-host" "$WORK/case$CASE/stderr"'

# ---- C8: post-publish prune — exactly the staged top-level files go, by name; the local release dir goes --
# The staging dir also holds a subdirectory (sub/nested.bin): not a top-level file, so neither name may be sent.
make_sandbox
run_sut "$CASE" "FAKE_STAGE_EXTRA=manifest.json:.hidden-artifact:sub/nested.bin" root@vps
check "prune: succeeds" '[ $RC -eq 0 ]'
check "prune: removes exactly the staged top-level files except the kept three, each by name" "grep -qxF \"ssh root@vps cd '/opt/idnet' && rm -f -- 'idnet-client-linux-x64' 'manifest.json' '.hidden-artifact'\" '$LOG'"
check "prune: no wildcard find -delete is sent" '! grep -qE "find .*-delete" "$LOG"'
check "prune: a name that is not a staged top-level file never appears" '! grep -qE "nested\.bin|'"'sub'"'" "$LOG"'
check "prune: the prune runs after the publish" "[ \"\$(grep -n 'publish-release' '$LOG' | head -1 | cut -d: -f1)\" -lt \"\$(grep -n 'rm -f --' '$LOG' | head -1 | cut -d: -f1)\" ]"
check "prune: the local release dir is removed" '[ ! -d "$OUT" ]'

# ---- C9: --keep-stage keeps BOTH copies ---------------------------------------------------------
make_sandbox
run_sut "$CASE" "" root@vps --keep-stage
check "keep-stage: succeeds" '[ $RC -eq 0 ]'
check "keep-stage: no remote prune command" '! grep -qF "rm -f --" "$LOG"'
check "keep-stage: the local release dir stays" '[ -d "$OUT" ]'
check "keep-stage: publish still ran" "grep -q \"publish-release\" '$LOG'"

# ---- C10: a staged name holding a quote is refused, never sent to the host ---------------------
make_sandbox
run_sut "$CASE" "FAKE_STAGE_EXTRA=it's.bin" root@vps
check "quote: the deploy still succeeds" '[ $RC -eq 0 ]'
check "quote: no prune command is sent" '! grep -qF "rm -f --" "$LOG"'
check "quote: warns that the prune was skipped" 'grep -q "WARN: not pruning" "$WORK/case$CASE/stdout"'

if [ "$FAILS" -eq 0 ]; then
  echo "all update-server checks passed ($CASE cases)"
  exit 0
fi

echo "$FAILS check(s) failed"
exit 1
