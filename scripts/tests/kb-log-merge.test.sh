#!/usr/bin/env bash
# Test for knowledge-base/log.md's merge=union attribute (spec #550): concurrent branches adding entries under
# the same day heading (or creating new day headings) merge locally without conflict markers, keeping every
# entry; and the repository carries the matching .gitattributes rule and AGENTS.md workflow note.
#
#   bash scripts/tests/kb-log-merge.test.sh
#
# Every scenario git-inits a throwaway repo (identity from GIT_AUTHOR_*/GIT_COMMITTER_* env vars, no global
# config is touched), copies this repository's real .gitattributes into it and seeds knowledge-base/log.md.
# Prints PASS/FAIL per check; exits non-zero when any check fails. CI runs it (with every other harness)
# through scripts/tests/run-all.sh.

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

export GIT_AUTHOR_NAME=Sandbox GIT_AUTHOR_EMAIL=sandbox@example.invalid
export GIT_COMMITTER_NAME=Sandbox GIT_COMMITTER_EMAIL=sandbox@example.invalid

FAILS=0
D=""
RC=0
OUT=""
ERR=""

# check NAME COMMAND... — PASS when COMMAND succeeds.
check() {
  local name="$1"; shift
  if "$@"; then echo "PASS  $name"; else echo "FAIL  $name"; FAILS=$((FAILS + 1)); dump; fi
}

dump() {
  echo "      rc=$RC"
  echo "      --- stdout"; sed 's/^/      | /' "$OUT"
  echo "      --- stderr"; sed 's/^/      | /' "$ERR"
  if [ -f "$D/knowledge-base/log.md" ]; then
    echo "      --- log.md"; sed 's/^/      | /' "$D/knowledge-base/log.md"
  fi
}

# make_repo NAME — a fresh repo with the real .gitattributes and a seeded log.md on branch main.
make_repo() {
  D="$WORK/$1"
  mkdir -p "$D/knowledge-base"
  cp "$REPO_ROOT/.gitattributes" "$D/.gitattributes"
  cat > "$D/knowledge-base/log.md" <<'EOF'
# Knowledge base log

Newest first. One bullet per change under the day heading.

## 2026-12-25
- baseline entry

## 2026-12-24
- older entry
EOF
  git -C "$D" init -q -b main
  git -C "$D" add -A
  git -C "$D" commit -qm baseline
  OUT="$D/out"
  ERR="$D/err"
  RC=0
}

# set_log — write stdin to the current sandbox's knowledge-base/log.md.
set_log() { cat > "$D/knowledge-base/log.md"; }

# merge_b — merge branch b into the checked-out branch; sets RC/OUT/ERR.
merge_b() {
  git -C "$D" merge --no-edit b > "$OUT" 2> "$ERR"
  RC=$?
}

log_has_no_markers() { ! grep -qE '^(<<<<<<<|=======|>>>>>>>)' "$D/knowledge-base/log.md"; }
log_count() { grep -cF -- "$1" "$D/knowledge-base/log.md"; }

# ---- (a) both branches add a bullet under the same existing day heading ---------------------------
make_repo same-day
git -C "$D" checkout -q -b a
set_log <<'EOF'
# Knowledge base log

Newest first. One bullet per change under the day heading.

## 2026-12-25
- branch a entry
- baseline entry

## 2026-12-24
- older entry
EOF
git -C "$D" commit -qam a
git -C "$D" checkout -q -b b main
set_log <<'EOF'
# Knowledge base log

Newest first. One bullet per change under the day heading.

## 2026-12-25
- branch b entry
- baseline entry

## 2026-12-24
- older entry
EOF
git -C "$D" commit -qam b
git -C "$D" checkout -q a
merge_b
check "a: same existing heading merges with exit 0" test "$RC" -eq 0
check "a: no conflict markers" log_has_no_markers
check "a: branch a bullet kept once" test "$(log_count '- branch a entry')" -eq 1
check "a: branch b bullet kept once" test "$(log_count '- branch b entry')" -eq 1
check "a: baseline bullet kept once" test "$(log_count '- baseline entry')" -eq 1
check "a: older bullet kept once" test "$(log_count '- older entry')" -eq 1
check "a: one heading for the day" test "$(log_count '## 2026-12-25')" -eq 1

# ---- (b) both branches create the same new day heading -------------------------------------------
make_repo same-new-day
git -C "$D" checkout -q -b a
set_log <<'EOF'
# Knowledge base log

Newest first. One bullet per change under the day heading.

## 2026-12-26
- new day a

## 2026-12-25
- baseline entry

## 2026-12-24
- older entry
EOF
git -C "$D" commit -qam a
git -C "$D" checkout -q -b b main
set_log <<'EOF'
# Knowledge base log

Newest first. One bullet per change under the day heading.

## 2026-12-26
- new day b

## 2026-12-25
- baseline entry

## 2026-12-24
- older entry
EOF
git -C "$D" commit -qam b
git -C "$D" checkout -q a
merge_b
check "b: same new heading merges with exit 0" test "$RC" -eq 0
check "b: no conflict markers" log_has_no_markers
check "b: exactly one new day heading" test "$(log_count '## 2026-12-26')" -eq 1
check "b: branch a bullet kept once" test "$(log_count '- new day a')" -eq 1
check "b: branch b bullet kept once" test "$(log_count '- new day b')" -eq 1
check "b: baseline bullet kept once" test "$(log_count '- baseline entry')" -eq 1

# ---- (c) branches create different new day headings ----------------------------------------------
make_repo different-new-day
git -C "$D" checkout -q -b a
set_log <<'EOF'
# Knowledge base log

Newest first. One bullet per change under the day heading.

## 2026-12-26
- day 26 bullet

## 2026-12-25
- baseline entry

## 2026-12-24
- older entry
EOF
git -C "$D" commit -qam a
git -C "$D" checkout -q -b b main
set_log <<'EOF'
# Knowledge base log

Newest first. One bullet per change under the day heading.

## 2026-12-27
- day 27 bullet

## 2026-12-25
- baseline entry

## 2026-12-24
- older entry
EOF
git -C "$D" commit -qam b
git -C "$D" checkout -q a
merge_b
check "c: different new headings merge with exit 0" test "$RC" -eq 0
check "c: no conflict markers" log_has_no_markers
check "c: heading 2026-12-26 kept once" test "$(log_count '## 2026-12-26')" -eq 1
check "c: heading 2026-12-27 kept once" test "$(log_count '## 2026-12-27')" -eq 1
check "c: day 26 bullet kept once" test "$(log_count '- day 26 bullet')" -eq 1
check "c: day 27 bullet kept once" test "$(log_count '- day 27 bullet')" -eq 1

# ---- (d) repo contract: .gitattributes marks log.md merge=union ----------------------------------
attr_contract_ok() { git -C "$1" check-attr merge -- knowledge-base/log.md | grep -qF 'merge: union'; }
attr_contract_fails() { ! attr_contract_ok "$1"; }
check "contract: real repo reports merge: union" attr_contract_ok "$REPO_ROOT"

mkdir -p "$WORK/attr-removed" "$WORK/attr-changed"
grep -v '^knowledge-base/log.md merge=union$' "$REPO_ROOT/.gitattributes" > "$WORK/attr-removed/.gitattributes"
git -C "$WORK/attr-removed" init -q -b main
sed 's/^knowledge-base\/log.md merge=union$/knowledge-base\/log.md merge=text/' \
  "$REPO_ROOT/.gitattributes" > "$WORK/attr-changed/.gitattributes"
git -C "$WORK/attr-changed" init -q -b main
check "contract: rule removed fails the attr check" attr_contract_fails "$WORK/attr-removed"
check "contract: rule changed fails the attr check" attr_contract_fails "$WORK/attr-changed"

# ---- (e) repo contract: AGENTS.md records the local-merge recovery --------------------------------
docs_contract_ok() {
  local f="$1"
  grep -qF 'knowledge-base/log.md' "$f" &&
    grep -qF 'merge=union' "$f" &&
    grep -qF 'git merge origin/develop' "$f"
}
docs_contract_fails() { ! docs_contract_ok "$1"; }
check "contract: AGENTS.md records the local-merge recovery" docs_contract_ok "$REPO_ROOT/AGENTS.md"

sed 's/merge=union/merge=text/g' "$REPO_ROOT/AGENTS.md" > "$WORK/AGENTS-no-merge-attr.md"
sed 's/git merge origin\/develop/git pull/g' "$REPO_ROOT/AGENTS.md" > "$WORK/AGENTS-no-local-merge.md"
sed 's#knowledge-base/log.md#knowledge-base/log.txt#g' "$REPO_ROOT/AGENTS.md" > "$WORK/AGENTS-no-log-path.md"
check "contract: AGENTS.md without merge=union fails the docs check" docs_contract_fails "$WORK/AGENTS-no-merge-attr.md"
check "contract: AGENTS.md without git merge origin/develop fails the docs check" docs_contract_fails "$WORK/AGENTS-no-local-merge.md"
check "contract: AGENTS.md without knowledge-base/log.md fails the docs check" docs_contract_fails "$WORK/AGENTS-no-log-path.md"

echo
if [ "$FAILS" -eq 0 ]; then echo "ALL PASS"; else echo "$FAILS check(s) FAILED"; exit 1; fi
