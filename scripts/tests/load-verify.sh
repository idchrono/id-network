#!/usr/bin/env bash
# Spec #617 step 6: load-determinism verification for the timing families. The repo's recurring
# load-induced flakes (#474/#554/#560/#589/#602/#604/#605) were fixed-budget timing tests sampled against
# tight wall-clock bounds; #617 rebuilt them onto the shared Wait/TimingBudget policy with load-verified
# floors. This harness proves the rebuild holds under contention: it burns CPU with N busy-loop spinners
# (matching — and exceeding — the dotnet-tests job's share of an 8-core runner) and runs the timing
# families repeatedly, failing if any run flakes.
#
#   bash scripts/tests/load-verify.sh [runs] [busy-loops]
#
#   runs          how many times to run the families (default 5; the #617 acceptance runs 20)
#   busy-loops    CPU burners to hold under load (default: one per core, nproc)
#
# Environment overrides: LOAD_VERIFY_RUNS, LOAD_VERIFY_BUSY, LOAD_VERIFY_FILTER (the dotnet test
# --filter; defaults to the six rebuilt timing families), LOAD_VERIFY_PROJECTS (the space-separated test
# projects; defaults to the three the six families live in). Unlike the *.test.sh harnesses this is NOT
# hermetic and NOT part of run-all.sh — it runs the real suite under real load, so CI invokes it only
# where a load-determinism gate is wanted. Prints PASS/FAIL per run; exits non-zero when any run fails.

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$REPO_ROOT" || exit 2

RUNS="${1:-${LOAD_VERIFY_RUNS:-5}}"
CORES="$(nproc 2>/dev/null || echo 8)"
BUSY="${2:-${LOAD_VERIFY_BUSY:-$CORES}}"
FILTER="${LOAD_VERIFY_FILTER:-FullyQualifiedName~HeartbeatClock|FullyQualifiedName~BackupService|FullyQualifiedName~ControlLinkLossOverlay|FullyQualifiedName~DesiredConnectionSupervisor|FullyQualifiedName~EngineConnectFailure|FullyQualifiedName~MeshLiveness}"
# The six rebuilt timing families live in three test projects after the #621 per-project split: HeartbeatClock and
# MeshLiveness in IdNet.Core.Tests, BackupService in IdNet.Server.Tests, the rest in IdNet.Client.Core.Tests.
# LOAD_VERIFY_PROJECTS overrides the project list (space-separated) — issue #628's five observed flakes live in
# IdNet.Client.Linux.Tests and IdNet.Client.OpenWrt.Tests too, so verifying them under this harness names those projects.
read -ra PROJECTS <<< "${LOAD_VERIFY_PROJECTS:-tests/IdNet.Core.Tests tests/IdNet.Server.Tests tests/IdNet.Client.Core.Tests}"

# ---- build once so every run measures the test, not the compile ------------------------------------
for proj in "${PROJECTS[@]}"; do
  echo "==> building $proj (Release)"
  if ! dotnet build "$proj" -c Release --nologo -v q; then
    echo "FAIL build"
    exit 2
  fi
done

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

# ---- run the families under load -------------------------------------------------------------------
failed=0
run=1
while [ "$run" -le "$RUNS" ]; do
  echo "==> run $run/$RUNS under load"
  run_failed=0
  for proj in "${PROJECTS[@]}"; do
    out="$(dotnet test "$proj" -c Release --no-build --filter "$FILTER" 2>&1)"
    code=$?
    echo "$out" | tail -4
    if [ "$code" -ne 0 ]; then
      echo "FAIL run $run ($proj)"
      run_failed=1
    fi
  done
  if [ "$run_failed" -eq 0 ]; then
    echo "PASS run $run"
  else
    failed=$((failed + 1))
  fi
  run=$((run + 1))
done

echo
if [ "$failed" -gt 0 ]; then
  echo "FAILED: $failed/$RUNS runs flaked under $BUSY busy-loop load"
  exit 1
fi
echo "all $RUNS runs passed under $BUSY busy-loop load"
