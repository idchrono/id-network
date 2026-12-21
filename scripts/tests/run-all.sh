#!/usr/bin/env bash
# Runs every scripts/tests/*.test.sh harness and fails when any of them fails — each harness runs even after an earlier
# one failed, so one report names every broken harness.
#
#   bash scripts/tests/run-all.sh
#
# The harnesses are hermetic (fakes on PATH, no network, no root) and target Linux bash — run them on Linux or in WSL;
# Git Bash on Windows lacks pieces some of them fake around. CI's script-tests job and the release gate both call this
# script, so a harness added under scripts/tests/ is picked up by both without a workflow edit.

set -uo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.." || exit 2

failed=()
for t in scripts/tests/*.test.sh; do
  if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::group::$t"; else echo "==> $t"; fi
  bash "$t" || failed+=("$t")
  if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::endgroup::"; fi
done

if [ "${#failed[@]}" -gt 0 ]; then
  for t in "${failed[@]}"; do
    if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::error file=$t::$t failed"; else echo "FAILED: $t"; fi
  done
  exit 1
fi

echo "all script harnesses passed"
