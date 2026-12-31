#!/usr/bin/env bash
# Bring the GitHub CLI (gh) onto PATH for release.yml's publish step when the runner lacks it.
#
#   bash scripts/ensure-gh.sh
#
# The self-hosted fleet does not guarantee gh on PATH — runner registrations drift and a fleet image can ship
# without it (the 2026.12.25.2110 run built every artifact and signed the manifest, then died at `gh release
# create` with `gh: command not found`). This is the same fail-closed install the workflow's inline step used:
# the pinned tarball's sha256 is checked BEFORE use, the transfer is bounded, and a host that already carries
# gh skips the step untouched. The verified tarball is cached in a host-persistent directory (GH_CACHE_DIR,
# pinned by release.yml to ${RUNNER_WORKSPACE}/.cache/gh) so a warm host fetches nothing — a cache entry is
# verified exactly like a fresh download, and a mismatched one is deleted, never reused.
#
# Environment (a runner sets all three; the hermetic harness scripts/tests/ensure-gh.test.sh sandboxes them):
#   GH_CACHE_DIR  host-persistent cache dir for the verified tarball (unset: no cache — every run downloads)
#   RUNNER_TEMP   where the CLI is installed ($RUNNER_TEMP/gh, appended to GITHUB_PATH for the job's steps)
#   GITHUB_PATH   the file the install dir is appended to
#
# Bump GH_VERSION together with a recomputed GH_TARBALL_SHA256. The cache keys on the tarball's versioned
# name, so a bump simply misses the old entry and downloads the new one.

set -euo pipefail

GH_VERSION="2.108.0"
GH_TARBALL_SHA256="09e70fd99387e52be0194131aafbac111d3404970ccc0a936f77654bba5f691e"

if command -v gh >/dev/null 2>&1; then
  echo "gh already on PATH ($(gh --version | head -1)) — skipping the pinned install"
  exit 0
fi

: "${RUNNER_TEMP:?RUNNER_TEMP must be set — a GitHub Actions runner always exports it}"
: "${GITHUB_PATH:?GITHUB_PATH must be set — a GitHub Actions runner always exports it}"

tarball="gh_${GH_VERSION}_linux_amd64.tar.gz"
url="https://github.com/cli/cli/releases/download/v${GH_VERSION}/${tarball}"

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

verify_tarball() { # $1 = tarball -> 0 when its sha256 is the pin; else names both hashes on stderr and returns 1
  local actual
  actual="$(sha256sum "$1" | cut -d' ' -f1)" || {
    echo "::error::could not hash $1 — refusing to install an unverifiable gh tarball" >&2
    return 1
  }
  if [[ "$actual" != "$GH_TARBALL_SHA256" ]]; then
    echo "::error::gh CLI tarball SHA-256 mismatch — expected $GH_TARBALL_SHA256, got $actual; refusing to install it" >&2
    return 1
  fi
}

if [[ -n "${GH_CACHE_DIR:-}" && -f "$GH_CACHE_DIR/$tarball" ]]; then
  # Cache hit: verified exactly like a fresh download before it is used. A mismatched entry is deleted — never
  # reused — and the run stays red; the next run downloads fresh.
  if ! verify_tarball "$GH_CACHE_DIR/$tarball"; then
    rm -f "$GH_CACHE_DIR/$tarball"
    exit 1
  fi
  cp "$GH_CACHE_DIR/$tarball" "$tmp/$tarball"
else
  curl -fsSL --connect-timeout 30 --max-time 300 -o "$tmp/$tarball" "$url" || {
    echo "::error::failed to download $url (needs network access)" >&2
    exit 1
  }
  verify_tarball "$tmp/$tarball" || exit 1
  if [[ -n "${GH_CACHE_DIR:-}" ]]; then
    mkdir -p "$GH_CACHE_DIR"
    cp "$tmp/$tarball" "$GH_CACHE_DIR/$tarball"
  fi
fi

tar -xzf "$tmp/$tarball" -C "$tmp"
mkdir -p "$RUNNER_TEMP/gh"
mv "$tmp"/gh_*_linux_amd64/bin/gh "$RUNNER_TEMP/gh/gh"
echo "$RUNNER_TEMP/gh" >> "$GITHUB_PATH"
"$RUNNER_TEMP/gh/gh" --version | head -1
