#!/usr/bin/env bash
# Spec #631: storm-equivalent repro harness for the Tcp relay frame loss. The loss is storm-specific — the
# busy-loop-only repro was negative (#628's evidence: 18 s/run vs 4 m 36 s under storm) — because it needs
# the full-suite storm shape: many parallel test classes competing for one process's thread pool AND host
# CPU contention. This harness burns CPU with N busy-loop spinners (the load-verify.sh shape) and runs the
# WHOLE configured test project per iteration, so the soak rides the same in-process parallelism it fails
# under in a full-suite run. The soak's failure tail carries BOTH sides' diag lines (#631), so a failing run
# names the losing stage from its per-stage drop counters alone.
#
#   bash scripts/tests/storm-verify.sh [runs] [busy-loops]
#
#   runs          how many times to run the project (default 3 — the no-loss acceptance is three consecutive runs)
#   busy-loops    CPU burners to hold under load (default: one per core, nproc)
#
# Environment overrides: STORM_VERIFY_RUNS, STORM_VERIFY_BUSY, STORM_VERIFY_PROJECT (test project path,
# default tests/IdNet.Core.Tests — the project that owns the soak), STORM_VERIFY_FILTER (a dotnet test
# --filter; default empty = the whole project, the faithful storm). Full per-run output lands under
# .tmp/storm-verify/ (scratch, never committed). Prints PASS/FAIL per run; exits non-zero when any run fails.

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$REPO_ROOT" || exit 2

RUNS="${1:-${STORM_VERIFY_RUNS:-3}}"
CORES="$(nproc 2>/dev/null || echo 8)"
BUSY="${2:-${STORM_VERIFY_BUSY:-$CORES}}"
PROJECT="${STORM_VERIFY_PROJECT:-tests/IdNet.Core.Tests}"
FILTER="${STORM_VERIFY_FILTER:-}"
LOG_DIR="$REPO_ROOT/.tmp/storm-verify"
mkdir -p "$LOG_DIR"

# ---- build once so every run measures the test, not the compile ------------------------------------
echo "==> building $PROJECT (Release)"
if ! dotnet build "$PROJECT" -c Release --nologo -v q; then
  echo "FAIL build"
  exit 2
fi

# ---- busy-loop CPU burners -------------------------------------------------------------------------
PIDS=()
cleanup() {
  for pid in "${PIDS[@]:-}"; do
    kill "$pid" 2>/dev/null || true
  done
  # reap so no zombie spinners outlive the harness
  for pid in "${PIDS[@]:-}"; do
    wait "$pid" 2>/dev/null || true
  done
}
trap cleanup EXIT INT TERM

echo "==> starting $BUSY busy-loop CPU burners on $CORES cores"
burner=1
while [ "$burner" -le "$BUSY" ]; do
  ( while :; do :; done ) & # burn a core until the trap kills it
  PIDS+=("$!")
  burner=$((burner + 1))
done

# ---- run the project under load -------------------------------------------------------------------
failed=0
run=1
while [ "$run" -le "$RUNS" ]; do
  echo "==> run $run/$RUNS under load ($PROJECT)"
  log="$LOG_DIR/run-$run.log"
  if [ -n "$FILTER" ]; then
    dotnet test "$PROJECT" -c Release --no-build --filter "$FILTER" >"$log" 2>&1
  else
    dotnet test "$PROJECT" -c Release --no-build >"$log" 2>&1
  fi
  code=$?
  tail -4 "$log"
  if [ "$code" -ne 0 ]; then
    echo "FAIL run $run (full output: $log)"
    # the failure message carries the diag tail — surface it, it names the losing stage
    grep -A 100 "Failed " "$log" | head -120 || true
    failed=$((failed + 1))
  else
    echo "PASS run $run"
  fi
  run=$((run + 1))
done

echo
if [ "$failed" -gt 0 ]; then
  echo "FAILED: $failed/$RUNS runs flaked under $BUSY busy-loop load"
  exit 1
fi
echo "all $RUNS runs passed under $BUSY busy-loop load"
