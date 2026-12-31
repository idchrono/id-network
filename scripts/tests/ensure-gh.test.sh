#!/usr/bin/env bash
# Test for scripts/ensure-gh.sh — the release workflow's pinned gh install, hermetic: a fake `curl` on PATH, no
# network, no root, seconds in total.
#
#   bash scripts/tests/ensure-gh.test.sh
#
# Every case runs in a fresh sandbox: ensure-gh.sh is copied in, PATH carries the sandbox bin alone (a host gh —
# this dev box has one — and a host curl can never leak in; every tool the script and its stubs invoke gets a
# wrapper exec'ing the host's), and GH_CACHE_DIR / RUNNER_TEMP / GITHUB_PATH point inside the sandbox. The fake
# tarball is laid out like the real gh 2.108.0 one (gh_<version>_linux_amd64/bin/gh) and the sandbox copy's
# GH_TARBALL_SHA256 is rewritten to its hash with sed — the script has no override hook by design. Cases: a host
# carrying gh skips the step untouched; a cache hit verifies against the pin and installs with zero downloads; a
# mismatched cache entry fails red and is deleted, never reused; a fresh download verifies before extraction and
# seeds the cache; a mismatched or failed download fails closed; a missing RUNNER_TEMP/GITHUB_PATH (no runner)
# is refused with a clear error. Prints PASS/FAIL per check; exits non-zero when
# any check fails. CI runs it (with every other harness) through scripts/tests/run-all.sh.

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

hash_of() { # $1 = file -> lowercase hex SHA-256 (the test's own tool)
  if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi
}

make_sandbox() {
  CASE=$((CASE + 1))
  local W="$WORK/case$CASE"
  mkdir -p "$W/bin" "$W/runner-temp" "$W/cache"
  : > "$W/log"
  : > "$W/github-path"
  cp "$REPO_ROOT/scripts/ensure-gh.sh" "$W/ensure-gh.sh"

  # The sandbox bin alone goes on PATH: wrappers for every external tool the script and the stubs invoke (gzip
  # rides along — tar execs it as a child), plus the fake curl. No gh wrapper unless a case adds one —
  # `command -v gh` must only ever find a case's stub.
  local tool path
  for tool in mktemp sha256sum cut tar gzip mkdir cp mv rm head cat; do
    path="$(command -v "$tool")" || { fail "ensure-gh: host lacks '$tool' for the sandbox wrappers"; continue; }
    printf '#!/bin/sh\nexec "%s" "$@"\n' "$path" > "$W/bin/$tool"
    chmod +x "$W/bin/$tool"
  done
  cat > "$W/bin/curl" <<'STUB'
#!/bin/sh
# Fake curl: `-o <file> <url>` writes $FAKE_TARBALL_SRC (junk bytes when unset) to <file>; FAKE_CURL_FAIL=1 exits 1
# first — what an unreachable download does. Logs every invocation; never touches the network.
echo "fake curl $*" >> "${FAKE_LOG:-/dev/null}"
[ -n "${FAKE_CURL_FAIL:-}" ] && exit 1
out=""
while [ $# -gt 0 ]; do
  case "$1" in
    -o) out="$2"; shift 2 ;;
    *) shift ;;
  esac
done
if [ -n "${FAKE_TARBALL_SRC:-}" ]; then cat "$FAKE_TARBALL_SRC" > "$out"; else printf 'not the gh tarball\n' > "$out"; fi
STUB
  chmod +x "$W/bin/curl"
}

gh_tarball_name() { # $1 = sandbox dir -> the pinned tarball's file name, derived from the script's own GH_VERSION
  local ver
  ver="$(sed -n 's/^GH_VERSION="\(.*\)"$/\1/p' "$1/ensure-gh.sh")"
  printf 'gh_%s_linux_amd64.tar.gz\n' "$ver"
}

make_fake_tarball() { # $1 = sandbox dir -> $1/gh.tar.gz laid out like the real one: gh_<version>_linux_amd64/bin/gh
  local d="$1" ver
  ver="$(sed -n 's/^GH_VERSION="\(.*\)"$/\1/p' "$d/ensure-gh.sh")"
  mkdir -p "$d/gh_${ver}_linux_amd64/bin"
  printf '#!/bin/sh\nif [ "$1" = "--version" ]; then echo "gh version %s (fake installed)"; fi\n' "$ver" \
    > "$d/gh_${ver}_linux_amd64/bin/gh"
  chmod +x "$d/gh_${ver}_linux_amd64/bin/gh"
  tar -czf "$d/gh.tar.gz" -C "$d" "gh_${ver}_linux_amd64"
}

pin_tarball() { # $1 = case number, $2 = tarball sha256 -> rewrite the pin in the sandbox copy
  local f="$WORK/case$1/ensure-gh.sh"
  sed -e "s/^GH_TARBALL_SHA256=.*/GH_TARBALL_SHA256=\"$2\"/" "$f" > "$f.new" && mv "$f.new" "$f"
}

run_ensure_gh() { # $1 = case number; the script runs with the sandbox bin alone on PATH and every path it
                 # writes sandboxed; FAKE_TARBALL_SRC / FAKE_CURL_FAIL drive the fake curl for this run
  local n="$1"
  local W="$WORK/case$n"
  env -i PATH="$W/bin" FAKE_LOG="$W/log" FAKE_TARBALL_SRC="${FAKE_TARBALL_SRC:-}" FAKE_CURL_FAIL="${FAKE_CURL_FAIL:-}" \
    GH_CACHE_DIR="$W/cache" RUNNER_TEMP="$W/runner-temp" GITHUB_PATH="$W/github-path" \
    "$BASH" "$W/ensure-gh.sh" > "$W/stdout" 2> "$W/stderr"
  # shellcheck disable=SC2034 # RC is the global the checks read in their eval strings
  RC=$?
}

# ---- G1: a host carrying gh skips the step untouched --------------------------------------------------------------
make_sandbox
W="$WORK/case$CASE"
printf '#!/bin/sh\nif [ "$1" = "--version" ]; then echo "gh version 2.108.0 (fake, already on PATH)"; fi\n' > "$W/bin/gh"
chmod +x "$W/bin/gh"
run_ensure_gh "$CASE"
check "gh on PATH: the step skips with success, saying gh is already there" '[ $RC -eq 0 ] && grep -q "already on PATH" "$W/stdout"'
check "gh on PATH: nothing downloaded, nothing installed, GITHUB_PATH untouched" '! grep -q "fake curl" "$W/log" && [ ! -e "$W/runner-temp/gh" ] && [ ! -s "$W/github-path" ]'

# ---- G2: a cache hit verifies the tarball against the pin, then installs — zero downloads ----------------------------
make_sandbox
W="$WORK/case$CASE"
make_fake_tarball "$W"
pin_tarball "$CASE" "$(hash_of "$W/gh.tar.gz")"
cp "$W/gh.tar.gz" "$W/cache/$(gh_tarball_name "$W")"
run_ensure_gh "$CASE"
check "cache hit: zero downloads (the fake-curl log carries no fetch)" '[ $RC -eq 0 ] && ! grep -q "fake curl" "$W/log"'
check "cache hit: the verified tarball is installed into RUNNER_TEMP/gh and rides GITHUB_PATH" '[ -x "$W/runner-temp/gh/gh" ] && grep -qx "$W/runner-temp/gh" "$W/github-path"'
check "cache hit: the installed gh's version prints" 'grep -q "gh version .* (fake installed)" "$W/stdout"'

# ---- G3: a mismatched cache entry fails red and is deleted — never reused ----------------------------------------------
make_sandbox
W="$WORK/case$CASE"
make_fake_tarball "$W"
pin_tarball "$CASE" "$(hash_of "$W/gh.tar.gz")"
printf 'not the gh tarball\n' > "$W/cache/$(gh_tarball_name "$W")"
run_ensure_gh "$CASE"
check "cache mismatch: the run fails red naming the expected and the actual SHA-256" '[ $RC -ne 0 ] && grep -q "SHA-256 mismatch" "$W/stderr"'
check "cache mismatch: the bad entry is deleted, nothing installed, and nothing downloaded this run" '[ ! -e "$W/cache/$(gh_tarball_name "$W")" ] && ! grep -q "fake curl" "$W/log" && [ ! -e "$W/runner-temp/gh" ]'
FAKE_TARBALL_SRC="$W/gh.tar.gz" run_ensure_gh "$CASE"
check "cache mismatch: the next run downloads fresh and seeds the cache — the bad entry never comes back" '[ $RC -eq 0 ] && [ "$(grep -c "fake curl" "$W/log")" -eq 1 ] && cmp -s "$W/gh.tar.gz" "$W/cache/$(gh_tarball_name "$W")"'

# ---- G4: a fresh verified download installs and seeds the cache; the seeded cache then serves a second run --------------
make_sandbox
W="$WORK/case$CASE"
make_fake_tarball "$W"
pin_tarball "$CASE" "$(hash_of "$W/gh.tar.gz")"
FAKE_TARBALL_SRC="$W/gh.tar.gz" run_ensure_gh "$CASE"
check "fresh download: verified before extraction, installed, and the cache holds the verified tarball" '[ $RC -eq 0 ] && [ "$(grep -c "fake curl" "$W/log")" -eq 1 ] && [ -x "$W/runner-temp/gh/gh" ] && cmp -s "$W/gh.tar.gz" "$W/cache/$(gh_tarball_name "$W")"'
FAKE_TARBALL_SRC="$W/gh.tar.gz" run_ensure_gh "$CASE"
check "fresh download: the seeded cache serves a second run with zero further downloads" '[ $RC -eq 0 ] && [ "$(grep -c "fake curl" "$W/log")" -eq 1 ]'

# ---- G5: a fresh download whose bytes do not match the pin fails closed — nothing installed, cache not seeded -----------
make_sandbox
W="$WORK/case$CASE"
make_fake_tarball "$W"
pin_tarball "$CASE" "$(hash_of "$W/gh.tar.gz")"
run_ensure_gh "$CASE"   # no FAKE_TARBALL_SRC: the stub serves junk bytes
check "download mismatch: the run fails red naming the mismatch, nothing installed, cache not seeded" '[ $RC -ne 0 ] && grep -q "SHA-256 mismatch" "$W/stderr" && [ ! -e "$W/runner-temp/gh" ] && [ ! -e "$W/cache/$(gh_tarball_name "$W")" ]'

# ---- G6: the download itself fails -> red with the download error, nothing installed -----------------------------------
make_sandbox
W="$WORK/case$CASE"
make_fake_tarball "$W"
pin_tarball "$CASE" "$(hash_of "$W/gh.tar.gz")"
FAKE_CURL_FAIL=1
run_ensure_gh "$CASE"
FAKE_CURL_FAIL=
check "download failure: the run fails red with the download error, nothing installed" '[ $RC -ne 0 ] && grep -q "failed to download" "$W/stderr" && [ ! -e "$W/runner-temp/gh" ]'

# ---- G7: the runner env contract — RUNNER_TEMP/GITHUB_PATH unset (no runner) -> a clear refusal, nothing done -----------
make_sandbox
W="$WORK/case$CASE"
make_fake_tarball "$W"
pin_tarball "$CASE" "$(hash_of "$W/gh.tar.gz")"
env -i PATH="$W/bin" FAKE_LOG="$W/log" FAKE_TARBALL_SRC="$W/gh.tar.gz" GH_CACHE_DIR="$W/cache" \
  "$BASH" "$W/ensure-gh.sh" > "$W/stdout" 2> "$W/stderr"
# shellcheck disable=SC2034 # RC is the global the check below reads in its eval string
RC=$?
check "runner env contract: a missing RUNNER_TEMP is refused with a clear error, nothing downloaded or installed" '[ $RC -ne 0 ] && grep -q "RUNNER_TEMP must be set" "$W/stderr" && ! grep -q "fake curl" "$W/log" && [ ! -e "$W/runner-temp/gh" ]'

echo
if [ "$FAILS" -eq 0 ]; then
  echo "all ensure-gh checks passed ($CASE cases)"
  exit 0
fi

echo "$FAILS check(s) failed"
exit 1
